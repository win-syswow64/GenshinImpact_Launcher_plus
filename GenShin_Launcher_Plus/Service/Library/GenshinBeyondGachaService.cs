using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Library;

/// <summary>Dedicated 千星奇域 (hk4e_ugc) client and archive adapter.</summary>
public sealed class GenshinBeyondGachaService
{
    private static readonly HttpClient DefaultClient = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(30) };
    private readonly HttpClient _client;

    public GenshinBeyondGachaService(HttpClient? client = null) => _client = client ?? DefaultClient;

    public static Dictionary<string, string> ParseAuthorization(string input)
    {
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https")
            throw new InvalidDataException("The Beyond gacha URL must use HTTPS.");
        if (uri.Host is not ("webstatic.mihoyo.com" or "gs.hoyoverse.com" or "public-operation-hk4e.mihoyo.com" or "public-operation-hk4e-sg.hoyoverse.com"))
            throw new InvalidDataException("The Beyond gacha URL host is not official.");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var allowed = new HashSet<string> { "authkey", "authkey_ver", "sign_type", "lang", "region", "game_biz", "auth_appid" };
        foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            string key = Uri.UnescapeDataString(pair[0]);
            if (pair.Length == 2 && allowed.Contains(key)) fields[key] = Uri.UnescapeDataString(pair[1].Replace("+", " "));
        }
        if (!fields.TryGetValue("authkey", out string? auth) || string.IsNullOrWhiteSpace(auth))
            throw new InvalidDataException("The Beyond gacha URL does not contain authkey.");
        return fields;
    }

    public async Task<List<GachaRow>> FetchAsync(
        string link,
        string? accountUid = null,
        bool fullSync = true,
        IReadOnlyCollection<GachaRow>? existingRows = null,
        string? language = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        int requestDelayMilliseconds = 300)
    {
        var auth = ParseAuthorization(link);
        if (!string.IsNullOrWhiteSpace(language)) auth["lang"] = language!;
        string endpoint = Endpoint(new Uri(link).Host);
        string query = string.Join("&", auth.Select(x => Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(x.Value)));
        string? uid = accountUid;
        var result = new List<GachaRow>();
        foreach (int pool in new[] { 1000, 2000 })
        {
            string end = "0";
            var seen = new HashSet<string>();
            for (int page = 1; ; page++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"Reading Beyond pool {pool}, page {page}...");
                if (requestDelayMilliseconds > 0) await Task.Delay(requestDelayMilliseconds, ct).ConfigureAwait(false);
                string url = $"{endpoint}?{query}&gacha_type={pool}&page={page}&size=5&end_id={end}";
                using var responseMessage = await _client.GetAsync(url, ct).ConfigureAwait(false);
                if (!responseMessage.IsSuccessStatusCode)
                    throw new InvalidDataException($"Beyond gacha service returned HTTP {(int)responseMessage.StatusCode}.");
                var response = JObject.Parse(await responseMessage.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                if (response["retcode"]?.Value<int>() != 0)
                    throw new InvalidDataException($"Beyond gacha service returned retcode {response["retcode"]}.");
                if (response["data"]?["list"] is not JArray list) throw new InvalidDataException("Beyond response has no record list.");
                if (list.Count == 0) break;
                bool reachedExisting = false;
                foreach (var token in list)
                {
                    if (token is not JObject item) throw new InvalidDataException("Beyond response contains an invalid record.");
                    string itemUid = Text(item["uid"]);
                    string id = Text(item["id"]);
                    if (!long.TryParse(itemUid, NumberStyles.None, CultureInfo.InvariantCulture, out var uidNumber) || uidNumber <= 0 ||
                        !long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var recordId) || recordId <= 0 || !seen.Add(id))
                        throw new InvalidDataException("Beyond response contains an invalid or repeated record ID.");
                    if (uid is not null && uid != itemUid) throw new InvalidDataException("Beyond response contains another account.");
                    uid ??= itemUid;
                    long knownId = fullSync || existingRows is null ? 0 : existingRows
                        .Where(x => x.Game == "hk4e_ugc" && x.Uid == itemUid && x.Pool == pool.ToString(CultureInfo.InvariantCulture))
                        .Select(x => long.TryParse(x.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var known) ? known : 0)
                        .DefaultIfEmpty(0).Max();
                    if (!fullSync && knownId > 0 && recordId <= knownId) { reachedExisting = true; continue; }
                    var copy = (JObject)item.DeepClone();
                    copy["op_gacha_type"] ??= pool;
                    if (copy["item_name"] is null && copy["name"] is not null) copy["item_name"] = copy["name"]!.DeepClone();
                    if (copy["lang"] is null && auth.GetValueOrDefault("lang") is { } responseLanguage)
                        copy["lang"] = responseLanguage;
                    if (copy["rank_type"] is null) throw new InvalidDataException("Beyond record has no rarity.");
                    int timezone = GachaSyncService.GetTimezone("hk4e", itemUid, auth.GetValueOrDefault("region"));
                    result.Add(new GachaRow("hk4e_ugc", itemUid, timezone, copy) { Language = Text(copy["lang"]) ?? auth.GetValueOrDefault("lang") });
                }
                if (reachedExisting) break;
                string next = Text(list.Last!["id"]);
                if (end != "0" && long.Parse(next, CultureInfo.InvariantCulture) >= long.Parse(end, CultureInfo.InvariantCulture))
                    throw new InvalidDataException("Beyond pagination cursor did not advance.");
                end = next;
                if (list.Count < 5) break;
            }
        }
        if (result.Count == 0 && uid is null) return new List<GachaRow>();
        return GachaArchiveService.Parse(GachaArchiveService.Export(result));
    }

    public async Task<GachaSyncResult> SyncAsync(
        GachaArchiveService archive,
        string link,
        bool fullSync,
        IReadOnlyCollection<GachaRow>? existingRows,
        string? accountUid,
        IProgress<string>? progress,
        CancellationToken ct = default)
    {
        var rows = await FetchAsync(link, accountUid, fullSync, existingRows, null, progress, ct).ConfigureAwait(false);
        int added = archive.Merge(rows);
        return new GachaSyncResult(rows, added, accountUid ?? rows.FirstOrDefault()?.Uid ?? "", !fullSync, !fullSync && existingRows is not null);
    }

    public static IReadOnlyList<BeyondGachaStatistics> ComputeStatistics(IEnumerable<GachaRow> rows)
    {
        return rows.Where(x => x.Game == "hk4e_ugc").GroupBy(x => (x.Uid, x.Pool)).Select(group =>
        {
            var ordered = group.OrderBy(x => long.TryParse(x.Id, out var id) ? id : long.MaxValue).ToList();
            int highest = 0, since = 0, up = 0, nonUp = 0, unknown = 0;
            string highestRank = group.Key.Pool == "1000" ? "4" : "5";
            foreach (var row in ordered)
            {
                since++;
                if (row.Rank == highestRank) { highest++; since = 0; }
                bool? isUp = GachaAnalyticsService.GetIsUp(row.Data);
                if (isUp == true) up++; else if (isUp == false) nonUp++; else unknown++;
            }
            return new BeyondGachaStatistics(group.Key.Uid, group.Key.Pool, ordered.Count, highest, since, up, nonUp, unknown,
                ordered.Count == 0 ? null : ordered.Min(x => x.Timestamp), ordered.Count == 0 ? null : ordered.Max(x => x.Timestamp));
        }).ToList();
    }

    private static string Endpoint(string host) => host switch
    {
        "webstatic.mihoyo.com" or "public-operation-hk4e.mihoyo.com" => "https://public-operation-hk4e.mihoyo.com/gacha_info/api/getBeyondGachaLog",
        "gs.hoyoverse.com" or "public-operation-hk4e-sg.hoyoverse.com" => "https://public-operation-hk4e-sg.hoyoverse.com/gacha_info/api/getBeyondGachaLog",
        _ => throw new InvalidDataException("The Beyond gacha host is not official.")
    };

    private static string Text(JToken? token) => token is null || token.Type is JTokenType.Null or JTokenType.Undefined
        ? "" : token.Type == JTokenType.String ? token.Value<string>() ?? "" : token.ToString();
}
