using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Library;

/// <summary>Endpoint and pool mapping follows the local Starward.Core Gacha clients.</summary>
public sealed class GachaSyncService
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(30) };
    private readonly HttpClient _client;
    public GachaSyncService(HttpClient? client = null) => _client = client ?? Client;

    internal static int GetTimezone(string game, string uid, string? region) => game == "nap" ? 0 : region switch
    {
        "os_usa" or "prod_official_usa" => -5,
        "os_euro" or "prod_official_eur" => 1,
        _ => uid.FirstOrDefault() switch { '6' => -5, '7' => 1, _ => 8 }
    };

    internal static (string Game, string Endpoint, int[] Types) GetConfiguration(GameBiz biz)
    {
        var (game, path, types) = biz.Game switch
        {
            "genshin" => ("hk4e", "gacha_info", new[] { 100, 200, 301, 302, 500 }),
            "starrail" => ("hkrpg", "common/hkrpg_gacha_record", new[] { 1, 2, 11, 12, 21, 22 }),
            "zzz" => ("nap", "common/gacha_record", new[] { 1, 2, 3, 5, 102, 103 }),
            _ => throw new NotSupportedException("此游戏暂不支持抽卡链接同步。")
        };
        string host = $"public-operation-{game}" + (biz.IsGlobalServer() ? "-sg.hoyoverse.com" : ".mihoyo.com");
        return (game, $"https://{host}/{path}/api/getGachaLog", types);
    }

    internal static Dictionary<string, string> ParseAuthorization(string input, GameBiz biz)
    {
        var configuration = GetConfiguration(biz);
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            (uri.Host != new Uri(configuration.Endpoint).Host && uri.Host != (biz.IsGlobalServer() ? "gs.hoyoverse.com" : "webstatic.mihoyo.com")))
            throw new InvalidDataException("请提供当前区服的官方抽卡记录链接。");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        // Copy only authentication/API parameters; never persist the link or follow its host.
        var allowed = new HashSet<string> { "authkey", "authkey_ver", "sign_type", "lang", "region", "game_biz", "auth_appid" };
        foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            string key = Uri.UnescapeDataString(pair[0]);
            if (pair.Length == 2 && allowed.Contains(key)) fields[key] = Uri.UnescapeDataString(pair[1].Replace("+", " "));
        }
        if (!fields.TryGetValue("authkey", out string? auth) || string.IsNullOrWhiteSpace(auth))
            throw new InvalidDataException("链接中没有 authkey，请在游戏中重新打开记录页面。");
        return fields;
    }

    public async Task<List<GachaRow>> FetchAsync(GameBiz biz, string link, IProgress<string>? progress, CancellationToken ct)
    {
        var config = GetConfiguration(biz);
        var auth = ParseAuthorization(link, biz);
        string query = string.Join("&", auth.Select(x => Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(x.Value)));
        var result = new List<GachaRow>();
        string? account = null;
        foreach (int type in config.Types)
        {
            string endpoint = biz.Game == "starrail" && type is 21 or 22
                ? config.Endpoint.Replace("getGachaLog", "getLdGachaLog") : config.Endpoint;
            string end = "0";
            var seen = new HashSet<string>();
            for (int page = 1; ; page++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"正在读取卡池 {type}，第 {page} 页…");
                await Task.Delay(300, ct);
                string parameter = biz.Game == "zzz" ? "real_gacha_type" : "gacha_type";
                string url = $"{endpoint}?{query}&{parameter}={type}&page={page}&size=20&end_id={end}";
                JObject response;
                try
                {
                    using var message = await _client.GetAsync(url, ct);
                    if (!message.IsSuccessStatusCode) throw new InvalidDataException($"抽卡服务器返回 HTTP {(int)message.StatusCode}。");
                    response = JObject.Parse(await message.Content.ReadAsStringAsync(ct));
                }
                catch (HttpRequestException) { throw new InvalidDataException("抽卡服务器连接失败，请检查网络后重试。"); }
                if (response["retcode"] == null || (int)response["retcode"]! != 0)
                    throw new InvalidDataException($"抽卡接口返回错误码 {response["retcode"]}。链接可能已过期，请重新获取。");
                if (response["data"]?["list"] is not JArray list) throw new InvalidDataException("抽卡接口缺少记录列表。");
                if (list.Count == 0) break;
                foreach (var token in list)
                {
                    if (token is not JObject item) throw new InvalidDataException("抽卡接口返回了无效记录。");
                    string uid = (string?)item["uid"] ?? "";
                    if (account != null && account != uid) throw new InvalidDataException("抽卡接口返回了不同账号，操作已取消。");
                    account = uid;
                    string id = (string?)item["id"] ?? "";
                    if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long recordId) || recordId <= 0 ||
                        !seen.Add(id)) throw new InvalidDataException("抽卡分页没有前进，操作已取消。");
                    var copy = (JObject)item.DeepClone();
                    // ZZZ's API identifies the actual pool using real_gacha_type.
                    if (biz.Game == "zzz" && copy["real_gacha_type"] != null) copy["gacha_type"] = copy["real_gacha_type"]!.DeepClone();
                    int timezone = GetTimezone(config.Game, uid, auth.GetValueOrDefault("region"));
                    result.Add(new(config.Game, uid, timezone, copy));
                }
                string next = (string?)list.Last!["id"] ?? "";
                if (end != "0" && long.Parse(next, CultureInfo.InvariantCulture) >= long.Parse(end, CultureInfo.InvariantCulture))
                    throw new InvalidDataException("抽卡分页游标无效。");
                end = next;
                if (page >= 10000) throw new InvalidDataException("记录页数超出限制。");
            }
        }
        // Full validation before the caller merges, including UID and record IDs.
        return GachaArchiveService.Parse(GachaArchiveService.Export(result));
    }
}
