using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Community;

/// <summary>Community-account gacha import.  The upstream role API currently
/// exposes the cursor endpoint for ZZZ; other games continue through the
/// existing official authkey importer until their community endpoint is
/// available.</summary>
public sealed class CommunityGachaSyncService
{
    private readonly CommunityAuthService _auth;

    public CommunityGachaSyncService(CommunityAuthService auth) => _auth = auth ?? throw new ArgumentNullException(nameof(auth));

    public async Task<CommunityGachaSyncResult> SyncAsync(
        CommunityRole role,
        GachaArchiveService archive,
        string? language = null,
        int maxPagesPerPool = 10_000,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(role.Game.Game, "zzz", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Community gacha synchronization is currently supported by the upstream role API for ZZZ only; use the official URL importer for other games.");
        if (maxPagesPerPool is < 1 or > 100_000) throw new ArgumentOutOfRangeException(nameof(maxPagesPerPool));

        var all = new List<GachaRow>();
        bool stopped = false;
        var archivedIds = archive.Read().Where(x => x.Game == "nap" && x.Uid == role.Uid)
            .Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        foreach (int type in new[] { 1, 2, 3, 5, 102, 103 })
        {
            string? endId = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int page = 1; ; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (page > maxPagesPerPool) throw new InvalidDataException("Community gacha page count exceeded the safety limit.");
                Uri endpoint = CommunityGachaEndpointCatalog.Build(role, type, endId, language);
                JObject data = await _auth.GetJsonAsync(role.AccountId, endpoint, GetRegion(role), cancellationToken).ConfigureAwait(false);
                var list = (data["gacha_item_list"] as JArray)?.OfType<JObject>().ToList()
                    ?? (data["list"] as JArray)?.OfType<JObject>().ToList()
                    ?? new List<JObject>();
                if (list.Count == 0) break;
                bool reachedArchive = false;
                foreach (var item in list)
                {
                    string uid = Text(item["uid"] ?? item["game_uid"]);
                    if (!string.IsNullOrWhiteSpace(uid) && uid != role.Uid)
                        throw new InvalidDataException("Community gacha response belongs to another role.");
                    string id = Text(item["id"] ?? item["record_id"]);
                    if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0 || !seen.Add(id))
                        throw new InvalidDataException("Community gacha pagination did not advance.");
                    if (archivedIds.Contains(id))
                    {
                        reachedArchive = true;
                        continue;
                    }
                    all.Add(ToRow(role, type, item, language));
                }
                stopped |= reachedArchive;
                bool hasMore = data["has_more"]?.Type == JTokenType.Boolean
                    ? data["has_more"]!.Value<bool>() : list.Count >= 20;
                if (reachedArchive || !hasMore) break;
                string next = Text(list[^1]["id"] ?? list[^1]["record_id"]);
                if (string.IsNullOrWhiteSpace(next) || string.Equals(next, endId, StringComparison.Ordinal))
                    throw new InvalidDataException("Community gacha cursor did not advance.");
                endId = next;
            }
        }
        int added = all.Count == 0 ? 0 : archive.Merge(all);
        return new CommunityGachaSyncResult(role, all, added, stopped);
    }

    /// <summary>Validates and merges a controlled page, used by the offline acceptance fixtures and by future game adapters.</summary>
    public int MergeRows(GachaArchiveService archive, CommunityRole role, IEnumerable<JObject> records, string? language = null)
    {
        if (archive is null) throw new ArgumentNullException(nameof(archive));
        var rows = records.Select((x, index) => ToRow(role, Int(x["gacha_type"] ?? x["real_gacha_type"]), x, language)).ToList();
        return archive.Merge(rows);
    }

    private static GachaRow ToRow(CommunityRole role, int type, JObject source, string? language)
    {
        var copy = (JObject)source.DeepClone();
        string sourceUid = Text(copy["uid"] ?? copy["game_uid"]);
        if (!string.IsNullOrWhiteSpace(sourceUid) && !string.Equals(sourceUid, role.Uid, StringComparison.Ordinal))
            throw new InvalidDataException("Community gacha response belongs to another role.");
        string id = Text(copy["id"] ?? copy["record_id"]);
        JToken? timestamp = copy["time"] ?? copy["created_at"] ?? copy["date"];
        string time = timestamp is JObject date
            ? FormattableString.Invariant($"{Int(date["year"]):0000}-{Int(date["month"]):00}-{Int(date["day"]):00} {Int(date["hour"]):00}:{Int(date["minute"]):00}:{Int(date["second"]):00}")
            : Text(timestamp);
        string itemName = Text(copy["item_name"] ?? copy["name"]);
        string rank = Text(copy["rank_type"] ?? copy["rarity"] ?? copy["rank"]).ToUpperInvariant() switch
        {
            "S" => "4",
            "A" => "3",
            "B" => "2",
            var value => value,
        };
        if (string.IsNullOrWhiteSpace(id) || !long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var idNumber) || idNumber <= 0)
            throw new InvalidDataException("Community gacha record has no valid ID.");
        if (!DateTime.TryParseExact(time, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new InvalidDataException("Community gacha record has no valid timestamp.");
        if (!int.TryParse(rank, NumberStyles.None, CultureInfo.InvariantCulture, out var rankNumber) || rankNumber is < 1 or > 5)
            throw new InvalidDataException("Community gacha record has no valid rarity.");
        copy["id"] = id;
        copy["uid"] = role.Uid;
        copy["gacha_type"] = Text(copy["gacha_type"] ?? copy["real_gacha_type"]) is { Length: > 0 } pool ? pool : type.ToString(CultureInfo.InvariantCulture);
        copy["rank_type"] = rank;
        copy["time"] = time;
        if (itemName.Length > 0) copy["name"] = itemName;
        if (!string.IsNullOrWhiteSpace(language)) copy["lang"] = language;
        int timezone = role.Game.Server is "global" or "os" or "jp" or "kr" or "asia" ? 0 : 8;
        return new GachaRow("nap", role.Uid, timezone, copy) { Language = language ?? TextOrNull(copy["lang"]) };
    }

    private static CommunityRegion GetRegion(CommunityRole role)
        => role.Game.Server is "global" or "os" or "jp" or "kr" or "asia" ? CommunityRegion.Global : CommunityRegion.China;

    private static int Int(JToken? token) => token != null && int.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;
    private static string Text(JToken? token) => token == null || token.Type is JTokenType.Null or JTokenType.Undefined ? string.Empty : token.Type == JTokenType.String ? token.Value<string>() ?? string.Empty : token.ToString();
    private static string? TextOrNull(JToken? token) => string.IsNullOrWhiteSpace(Text(token)) ? null : Text(token);
}

public static class CommunityGachaEndpointCatalog
{
    public static Uri Build(CommunityRole role, int gachaType, string? endId, string? language)
    {
        string host = role.Game.Server is "global" or "os" or "jp" or "kr" or "asia"
            ? CommunityEndpointCatalog.GlobalRecordHost : CommunityEndpointCatalog.ChinaRecordHost;
        string query = $"uid={Uri.EscapeDataString(role.Uid)}&region={Uri.EscapeDataString(role.Region)}&gacha_type={gachaType.ToString(CultureInfo.InvariantCulture)}";
        if (!string.IsNullOrWhiteSpace(endId)) query += "&end_id=" + Uri.EscapeDataString(endId);
        if (!string.IsNullOrWhiteSpace(language)) query += "&lang=" + Uri.EscapeDataString(language);
        return new Uri($"https://{host}/event/game_record_zzz/api/zzz/gacha_record?{query}");
    }
}

/// <summary>Official CN game-login ticket flow.  Tickets stay in memory and
/// are appended only to the explicit launch request; they are never logged or
/// persisted.</summary>
public sealed class GameAuthTicketService
{
    private static readonly HttpClient SharedClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(5),
    };
    private readonly HttpClient _client;
    private readonly object _gate = new();
    private GameAuthTicket? _current;

    public GameAuthTicketService(HttpClient? client = null) => _client = client ?? SharedClient;

    public GameAuthTicket? Current
    {
        get { lock (_gate) return _current; }
    }

    public static bool SupportsGame(GameBizParts biz) => biz.Server == "cn" && GetTicketGameBiz(biz.Game) != null;

    private static string? GetTicketGameBiz(string game) => game switch
    {
        "genshin" => "hk4e_cn",
        "starrail" => "hkrpg_cn",
        "zzz" => "nap_cn",
        "honkai3" => "bh3_cn",
        _ => null,
    };

    public async Task<GameAuthTicket> CreateAsync(
        GameBizParts biz,
        GameAuthCredential credential,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(biz.Server, "cn", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("游戏登录票据目前仅开放米游社国服官方流程。");
        string gameBiz = GetTicketGameBiz(biz.Game) ?? throw new NotSupportedException($"游戏登录票据不支持 {biz.Game}。");
        if (string.IsNullOrWhiteSpace(credential.Stoken) || string.IsNullOrWhiteSpace(credential.Mid))
            throw new CommunityCredentialExpiredException(-100, "游戏登录凭据不完整。");

        long aid = credential.Aid ?? await VerifyAsync(credential, cancellationToken).ConfigureAwait(false);
        var body = new JObject { ["game_biz"] = gameBiz, ["stoken"] = credential.Stoken, ["uid"] = aid, ["mid"] = credential.Mid };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://passport-api.mihoyo.com/account/ma-cn-verifier/app/createAuthTicketByGameBiz")
        {
            Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("x-rpc-app_id", "ddxf5dufpuyo");
        request.Headers.TryAddWithoutValidation("x-rpc-client_type", "3");
        request.Headers.TryAddWithoutValidation("x-rpc-game_biz", "hyp_cn");
        JObject response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        string ticket = Text(response["ticket"] ?? response["auth_ticket"]);
        if (string.IsNullOrWhiteSpace(ticket)) throw new InvalidDataException("游戏登录服务没有返回票据。");
        var result = new GameAuthTicket(biz.Value, ticket, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5));
        lock (_gate) _current = result;
        return result;
    }

    public void Cancel() { lock (_gate) _current = null; }

    public string? TryGetLaunchArgument(string gameBiz, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_current is null || _current.IsExpired(now) || !string.Equals(_current.GameBiz, gameBiz, StringComparison.OrdinalIgnoreCase)) return null;
            return _current.BuildLaunchArgument(now);
        }
    }

    private async Task<long> VerifyAsync(GameAuthCredential credential, CancellationToken ct)
    {
        var body = new JObject
        {
            ["token"] = new JObject { ["token_type"] = 1, ["token"] = credential.Stoken },
            ["refresh"] = true,
            ["mid"] = credential.Mid,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://passport-api.mihoyo.com/account/ma-cn-session/app/verify")
        {
            Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("x-rpc-app_id", "ddxf5dufpuyo");
        request.Headers.TryAddWithoutValidation("x-rpc-client_type", "3");
        request.Headers.TryAddWithoutValidation("x-rpc-game_biz", "hyp_cn");
        JObject response = await SendAsync(request, ct).ConfigureAwait(false);
        long.TryParse(Text(response["user_info"]?["aid"] ?? response["aid"]), NumberStyles.None, CultureInfo.InvariantCulture, out long aid);
        if (aid <= 0) throw new CommunityCredentialExpiredException(-100, "游戏登录凭据验证未返回账号。");
        return aid;
    }

    private async Task<JObject> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        string text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new InvalidDataException($"游戏登录服务返回 HTTP {(int)response.StatusCode}。");
        JObject root;
        try { root = JObject.Parse(text); } catch (Exception ex) { throw new InvalidDataException("游戏登录服务返回无效 JSON。", ex); }
        int retcode = Int(root["retcode"]);
        if (retcode != 0) throw new CommunityCredentialExpiredException(retcode, Text(root["message"] ?? root["msg"]));
        return (root["data"] as JObject) ?? root;
    }

    private static int Int(JToken? token) => token != null && int.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;
    private static string Text(JToken? token) => token == null || token.Type is JTokenType.Null or JTokenType.Undefined ? string.Empty : token.Type == JTokenType.String ? token.Value<string>() ?? string.Empty : token.ToString();
}
