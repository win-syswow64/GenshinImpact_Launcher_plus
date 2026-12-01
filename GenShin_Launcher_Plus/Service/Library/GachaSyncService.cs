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

/// <summary>抽卡同步复用分页、重试和去重流程，接口与卡池由各游戏配置提供。</summary>
public sealed class GachaSyncService
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(30) };
    private readonly HttpClient _client;
    public GachaSyncService(HttpClient? client = null) => _client = client ?? Client;

    internal static int GetTimezone(string game, string uid, string? region) => GameProfiles.FindByServiceId(game)?.Gacha?.FixedTimezone ?? (region switch
    {
        "os_usa" or "prod_official_usa" => -5,
        "os_euro" or "prod_official_eur" => 1,
        _ => uid.FirstOrDefault() switch { '6' => -5, '7' => 1, _ => 8 }
    });

    internal static (string Game, string Endpoint, int[] Types) GetConfiguration(GameBiz biz)
    {
        var profile = GetProfile(biz);
        return (profile.ArchiveId, profile.GetEndpoint(biz), profile.PoolTypes.ToArray());
    }

    internal static Games.Features.GameGachaProfile GetProfile(GameBiz biz) => GameProfiles.FindById(biz.Game)?.Gacha
        ?? throw new NotSupportedException("当前游戏尚未接入抽卡同步。");

    internal static Dictionary<string, string> ParseAuthorization(string input, GameBiz biz)
    {
        var configuration = GetConfiguration(biz);
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            (uri.Host != new Uri(configuration.Endpoint).Host && uri.Host != (biz.IsGlobalServer() ? "gs.hoyoverse.com" : "webstatic.mihoyo.com")))
            throw new InvalidDataException("Please provide the official gacha URL for the current server.");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var allowed = new HashSet<string> { "authkey", "authkey_ver", "sign_type", "lang", "region", "game_biz", "auth_appid" };
        foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            string key = Uri.UnescapeDataString(pair[0]);
            if (pair.Length == 2 && allowed.Contains(key)) fields[key] = Uri.UnescapeDataString(pair[1].Replace("+", " "));
        }
        if (!fields.TryGetValue("authkey", out string? auth) || string.IsNullOrWhiteSpace(auth))
            throw new InvalidDataException("The gacha URL does not contain authkey.");
        return fields;
    }

    public Task<List<GachaRow>> FetchAsync(GameBiz biz, string link, IProgress<string>? progress, CancellationToken ct)
        => FetchAsync(biz, link, new GachaSyncOptions(), progress, ct);

    public async Task<List<GachaRow>> FetchAsync(
        GameBiz biz,
        string link,
        GachaSyncOptions options,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        if (options.MaxPagesPerPool is < 1 or > 100_000) throw new ArgumentOutOfRangeException(nameof(options.MaxPagesPerPool));
        var profile = GetProfile(biz);
        var auth = ParseAuthorization(link, biz);
        if (!string.IsNullOrWhiteSpace(options.Language)) auth["lang"] = options.Language!;
        string query = string.Join("&", auth.Select(x => Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(x.Value)));
        var result = new List<GachaRow>();
        string? account = options.AccountUid;

        foreach (int type in profile.PoolTypes)
        {
            string endpoint = profile.GetEndpoint(biz, type);
            string end = "0";
            var seen = new HashSet<string>();
            for (int page = 1; ; page++)
            {
                ct.ThrowIfCancellationRequested();
                if (page > options.MaxPagesPerPool) throw new InvalidDataException("Gacha page count exceeded the safety limit.");
                progress?.Report($"Reading gacha pool {type}, page {page}...");
                if (options.RequestDelayMilliseconds > 0)
                    await Task.Delay(options.RequestDelayMilliseconds, ct).ConfigureAwait(false);
                string parameter = profile.PoolQueryParameter;
                string url = $"{endpoint}?{query}&{parameter}={type}&page={page}&size=20&end_id={end}";
                JObject response;
                try
                {
                    using var message = await _client.GetAsync(url, ct).ConfigureAwait(false);
                    if (!message.IsSuccessStatusCode) throw new InvalidDataException($"Gacha service returned HTTP {(int)message.StatusCode}.");
                    response = JObject.Parse(await message.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                }
                catch (HttpRequestException ex) { throw new InvalidDataException("Could not connect to the gacha service.", ex); }
                if (response["retcode"] == null || (int)response["retcode"]! != 0)
                    throw new InvalidDataException((int?)response["retcode"] == -101
                        ? "抽卡记录授权已过期（retcode -101）。请在游戏中重新打开抽卡历史页面，再读取缓存；手动同步请重新获取链接。"
                        : $"抽卡记录服务返回错误（retcode {response["retcode"]}）。请在游戏中确认历史记录能正常打开，并刷新链接后重试。");
                if (response["data"]?["list"] is not JArray list) throw new InvalidDataException("Gacha response has no record list.");
                if (list.Count == 0) break;
                bool pageReachedExisting = false;
                foreach (var token in list)
                {
                    if (token is not JObject item) throw new InvalidDataException("Gacha response contains an invalid record.");
                    string uid = Text(item["uid"]);
                    if (string.IsNullOrWhiteSpace(uid)) throw new InvalidDataException("Gacha response contains no UID.");
                    if (account != null && account != uid) throw new InvalidDataException("Gacha response contains another account.");
                    account ??= uid;
                    string id = Text(item["id"]);
                    if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long recordId) || recordId <= 0 || !seen.Add(id))
                        throw new InvalidDataException("Gacha pagination did not advance.");
                    long knownId = options.FullSync || options.ExistingRows is null ? 0 : options.ExistingRows
                        .Where(x => x.Game == profile.ArchiveId && x.Uid == uid && x.Pool == type.ToString(CultureInfo.InvariantCulture))
                        .Select(x => long.TryParse(x.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var known) ? known : 0)
                        .DefaultIfEmpty(0).Max();
                    if (!options.FullSync && knownId > 0 && recordId <= knownId)
                    {
                        pageReachedExisting = true;
                        continue;
                    }
                    var copy = (JObject)item.DeepClone();
                    if (parameter != "gacha_type" && copy[parameter] is { } actualPool)
                        copy["gacha_type"] = actualPool.DeepClone();
                    if (copy["lang"] is null && auth.GetValueOrDefault("lang") is { } responseLanguage)
                        copy["lang"] = responseLanguage;
                    int timezone = GetTimezone(profile.ArchiveId, uid, auth.GetValueOrDefault("region"));
                    result.Add(new GachaRow(profile.ArchiveId, uid, timezone, copy) { Language = Text(copy["lang"]) ?? auth.GetValueOrDefault("lang") });
                }
                if (pageReachedExisting) break;
                string next = Text(list.Last!["id"]);
                if (end != "0" && long.Parse(next, CultureInfo.InvariantCulture) >= long.Parse(end, CultureInfo.InvariantCulture))
                    throw new InvalidDataException("Gacha pagination cursor did not advance.");
                end = next;
                if (list.Count < 20 && !options.FullSync) break;
            }
        }

        if (result.Count == 0 && account is null)
            throw new InvalidDataException("The gacha service returned no account records.");
        return GachaArchiveService.Parse(GachaArchiveService.Export(result));
    }

    public Task<List<GachaRow>> FetchIncrementalAsync(
        GameBiz biz,
        string link,
        IReadOnlyCollection<GachaRow> existing,
        string? accountUid,
        IProgress<string>? progress,
        CancellationToken ct)
        => FetchAsync(biz, link, new GachaSyncOptions(false, accountUid, null, 10_000, 300, existing), progress, ct);

    public async Task<GachaSyncResult> SyncAsync(
        GachaArchiveService archive,
        GameBiz biz,
        string link,
        GachaSyncOptions options,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var rows = await FetchAsync(biz, link, options, progress, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        int added = archive.Merge(rows);
        string account = options.AccountUid ?? rows.FirstOrDefault()?.Uid ?? "";
        return new GachaSyncResult(rows, added, account, !options.FullSync, !options.FullSync && options.ExistingRows is not null);
    }

    private static string Text(JToken? token)
    {
        if (token is null || token.Type is JTokenType.Null or JTokenType.Undefined) return "";
        return token.Type == JTokenType.String ? token.Value<string>() ?? "" : token.ToString();
    }
}
