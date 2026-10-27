using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Community;

/// <summary>Implements the official self-query links without persisting their auth query.</summary>
public sealed class CommunitySelfQueryService
{
    private static readonly HttpClient SharedClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    private readonly HttpClient _client;
    private readonly TimeSpan _sessionLifetime;
    private readonly object _gate = new();
    private SelfQueryState? _state;

    public CommunitySelfQueryService(HttpClient? client = null, TimeSpan? sessionLifetime = null)
    {
        _client = client ?? SharedClient;
        _sessionLifetime = sessionLifetime ?? TimeSpan.FromMinutes(20);
    }

    public CommunitySelfQuerySession Initialize(string url, GameBizParts gameBiz)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("资源查询链接必须是 HTTPS 官方链接。");
        CommunityRegion region = gameBiz.Server is "global" or "os" or "jp" or "kr" or "asia" ? CommunityRegion.Global : CommunityRegion.China;
        if (!IsOfficialSelfQueryUri(uri, gameBiz.Game, region) || string.IsNullOrWhiteSpace(uri.Query))
            throw new InvalidDataException("资源查询链接不是当前游戏和区域的官方链接。");
        var now = DateTimeOffset.UtcNow;
        var session = new CommunitySelfQuerySession(
            Guid.NewGuid().ToString("N"), gameBiz.Value, region,
            new UriBuilder(uri) { Query = string.Empty }.Uri, now + _sessionLifetime);
        lock (_gate) _state = new SelfQueryState(session, uri.Query);
        return session;
    }

    public void Clear()
    {
        lock (_gate) _state = null;
    }

    public CommunitySelfQuerySession? CurrentSession
    {
        get { lock (_gate) return _state?.Session; }
    }

    public async Task<CommunityQueryUserInfo> GetUserInfoAsync(CancellationToken cancellationToken = default)
    {
        var state = GetState();
        JObject data = await SendAsync(state, GetUserInfoPath(state.Session.GameBiz), string.Empty, cancellationToken).ConfigureAwait(false);
        string uidText = Text(data["uid"] ?? data["game_uid"] ?? data["user_id"]);
        if (!long.TryParse(uidText, NumberStyles.None, CultureInfo.InvariantCulture, out long uid) || uid <= 0)
            throw new InvalidDataException("资源查询用户信息缺少有效 UID。");
        state.UserUid = uid;
        return new CommunityQueryUserInfo(
            state.Session.GameBiz,
            uid,
            Text(data["nickname"] ?? data["name"]),
            Text(data["region"] ?? data["server"]),
            TextOrNull(data["avatar_url"] ?? data["avatar"]));
    }

    public async Task<CommunityQueryResult> FetchPageAsync(
        CommunityQueryType type,
        long endId = 0,
        int size = 20,
        DateTimeOffset? beginTime = null,
        DateTimeOffset? endTime = null,
        CancellationToken cancellationToken = default)
    {
        if (size is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(size));
        var state = GetState();
        var definition = CommunityQueryCatalog.Resolve(type, state.Session.GameBiz);
        string extra = definition.ExtraQuery +
            $"&end_id={endId.ToString(CultureInfo.InvariantCulture)}&size={size.ToString(CultureInfo.InvariantCulture)}" +
            $"&begin_time={Uri.EscapeDataString(beginTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty)}" +
            $"&end_time={Uri.EscapeDataString(endTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty)}";
        JObject data = await SendAsync(state, definition.Path, extra, cancellationToken).ConfigureAwait(false);
        var list = (data["list"] as JArray)?.OfType<JObject>().Select(x => ToItem(type, x)).ToList() ?? new List<CommunityQueryItem>();
        long? next = list.Count == 0 ? null : list[^1].Id;
        return new CommunityQueryResult(type, state.Session.GameBiz, state.UserUid, list, list.Count >= size, next,
            list.Where(x => x.Amount > 0).Sum(x => x.Amount), list.Where(x => x.Amount < 0).Sum(x => x.Amount), DateTimeOffset.UtcNow);
    }

    public async Task<CommunityQueryResult> FetchAllAsync(
        CommunityQueryType type,
        int maxPages = 1000,
        int size = 20,
        DateTimeOffset? beginTime = null,
        DateTimeOffset? endTime = null,
        CancellationToken cancellationToken = default)
    {
        if (maxPages is < 1 or > 100_000) throw new ArgumentOutOfRangeException(nameof(maxPages));
        var all = new List<CommunityQueryItem>();
        var ids = new HashSet<long>();
        long endId = 0;
        long uid = 0;
        bool hasMore = false;
        bool completed = false;
        long add = 0, sub = 0;
        for (int page = 1; page <= maxPages; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = await FetchPageAsync(type, endId, size, beginTime, endTime, cancellationToken).ConfigureAwait(false);
            uid = current.Uid;
            foreach (var item in current.Items)
            {
                if (!ids.Add(item.Id)) throw new InvalidDataException("资源查询分页返回了重复记录。");
                all.Add(item);
            }
            add += current.AddedTotal;
            sub += current.ConsumedTotal;
            hasMore = current.HasMore;
            if (!current.HasMore || current.NextEndId is null)
            {
                completed = true;
                break;
            }
            long next = current.NextEndId.Value;
            if (endId != 0 && next >= endId) throw new InvalidDataException("资源查询分页游标没有前进。");
            endId = next;
        }
        if (!completed)
            throw new InvalidDataException("资源查询超过安全分页上限。");
        var finalState = GetState();
        return new CommunityQueryResult(type, finalState.Session.GameBiz, finalState.UserUid, all, hasMore, endId == 0 ? null : endId, add, sub, DateTimeOffset.UtcNow);
    }

    private async Task<JObject> SendAsync(SelfQueryState state, string path, string extra, CancellationToken ct)
    {
        if (state.Session.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new TimeoutException("资源查询授权链接已过期。");
        string url = CommunityQueryCatalog.GetBaseUrl(state.Session.GameBiz, state.Session.Region) + path + state.Query + extra;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "GenshinLauncherPlus/Community");
        request.Headers.TryAddWithoutValidation("Referer", state.Session.SafeUri.AbsoluteUri);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new CommunityRateLimitException(429, "资源查询服务正在限流。");
        if (!response.IsSuccessStatusCode)
            throw new InvalidDataException($"资源查询服务返回 HTTP {(int)response.StatusCode}。");
        JObject root;
        try { root = JObject.Parse(body); }
        catch (Exception ex) { throw new InvalidDataException("资源查询服务返回无效 JSON。", ex); }
        int retcode = Int(root["retcode"]);
        if (retcode != 0) throw new CommunityApiException(retcode, Text(root["message"] ?? root["msg"]));
        return (root["data"] as JObject) ?? root;
    }

    private SelfQueryState GetState()
    {
        lock (_gate)
        {
            return _state ?? throw new InvalidOperationException("请先使用官方资源查询链接初始化。");
        }
    }

    private static CommunityQueryItem ToItem(CommunityQueryType type, JObject item)
    {
        long.TryParse(Text(item["id"] ?? item["record_id"]), NumberStyles.Integer, CultureInfo.InvariantCulture, out long id);
        long.TryParse(Text(item["add_num"] ?? item["num"] ?? item["count"] ?? item["value"]), NumberStyles.Integer, CultureInfo.InvariantCulture, out long amount);
        DateTimeOffset? time = DateTimeOffset.TryParse(Text(item["time"] ?? item["date"] ?? item["datetime"]), out var parsed) ? parsed : null;
        return new CommunityQueryItem(id, type, Text(item["action"] ?? item["reason"] ?? item["type"]), amount,
            time, Text(item["name"] ?? item["item_name"] ?? item["resource_name"]), (JObject)item.DeepClone());
    }

    private static string GetUserInfoPath(string gameBiz) => new GameBizParts(gameBiz).Game switch
    {
        "genshin" => "/common/hk4e_self_help_query/User/GetUserInfo",
        "starrail" => "/common/hkrpg_self_help_inquiry/UserInfo/GetUserInfo",
        "zzz" => "/common/nap_self_help_query/UserInfo/GetUserInfo",
        _ => throw new NotSupportedException($"Self query is not supported for {gameBiz}."),
    };

    private static bool IsOfficialSelfQueryUri(Uri uri, string game, CommunityRegion region)
    {
        string host = uri.Host.TrimEnd('.').ToLowerInvariant();
        bool hostAllowed = region == CommunityRegion.China ? host == "webstatic.mihoyo.com" : host == "cs.hoyoverse.com";
        if (!hostAllowed) return false;
        string path = uri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
        return game.ToLowerInvariant() switch
        {
            "genshin" => path.EndsWith("/event/user-game-search/hk4e/index.html", StringComparison.Ordinal),
            "starrail" => path.EndsWith("/hkrpg/event/self-help-query/index.html", StringComparison.Ordinal),
            "zzz" => path.EndsWith("/static/nap-self-help-query-fe/index.html", StringComparison.Ordinal),
            _ => false,
        };
    }

    private static int Int(JToken? token) => token != null && int.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;
    private static string Text(JToken? token) => token == null || token.Type is JTokenType.Null or JTokenType.Undefined ? string.Empty : token.Type == JTokenType.String ? token.Value<string>() ?? string.Empty : token.ToString();
    private static string? TextOrNull(JToken? token) => string.IsNullOrWhiteSpace(Text(token)) ? null : Text(token);

    private sealed class SelfQueryState
    {
        public SelfQueryState(CommunitySelfQuerySession session, string query)
        {
            Session = session;
            Query = query;
        }

        public CommunitySelfQuerySession Session { get; }
        public string Query { get; }
        public long UserUid { get; set; }
    }
}

public static class CommunityQueryCatalog
{
    public static string GetBaseUrl(string gameBiz, CommunityRegion region)
    {
        string game = new GameBizParts(gameBiz).Game;
        return (game, region) switch
        {
            ("genshin", CommunityRegion.China) => "https://public-operation-hk4e.mihoyo.com",
            ("genshin", CommunityRegion.Global) => "https://public-operation-hk4e-sg.hoyoverse.com",
            ("starrail", CommunityRegion.China) => "https://api-takumi.mihoyo.com",
            ("starrail", CommunityRegion.Global) => "https://public-operation-hkrpg-sg.hoyoverse.com",
            ("zzz", CommunityRegion.China) => "https://public-operation-nap.mihoyo.com",
            ("zzz", CommunityRegion.Global) => "https://public-operation-nap-sg.hoyoverse.com",
            _ => throw new NotSupportedException($"Self query is not supported for {gameBiz}.")
        };
    }

    public static (string Path, string ExtraQuery) Resolve(CommunityQueryType type, string gameBiz)
    {
        string game = new GameBizParts(gameBiz).Game;
        return type switch
        {
            CommunityQueryType.GenshinPrimogem when game == "genshin" => ("/common/hk4e_self_help_query/User/GetPrimogemLog", "&selfquery_type=1"),
            CommunityQueryType.GenshinCrystal when game == "genshin" => ("/common/hk4e_self_help_query/User/GetCrystalLog", "&selfquery_type=1"),
            CommunityQueryType.GenshinResin when game == "genshin" => ("/common/hk4e_self_help_query/User/GetResinLog", "&selfquery_type=4"),
            CommunityQueryType.GenshinArtifact when game == "genshin" => ("/common/hk4e_self_help_query/User/GetArtifactLog", "&selfquery_type=2"),
            CommunityQueryType.GenshinWeapon when game == "genshin" => ("/common/hk4e_self_help_query/User/GetWeaponLog", "&selfquery_type=4"),
            CommunityQueryType.GenshinBeyondCrystal when game == "genshin" => ("/common/hk4e_self_help_query/User/GetBeyondCrystalLog", "&selfquery_type=4"),
            CommunityQueryType.GenshinBeyondGachaCoin when game == "genshin" => ("/common/hk4e_self_help_query/User/GetBeyondGachaCoin", "&selfquery_type=4"),
            CommunityQueryType.StarRailStellar when game == "starrail" => ("/common/hkrpg_self_help_inquiry/Stellar/GetList", string.Empty),
            CommunityQueryType.StarRailDreams when game == "starrail" => ("/common/hkrpg_self_help_inquiry/Dreams/GetList", string.Empty),
            CommunityQueryType.StarRailRelic when game == "starrail" => ("/common/hkrpg_self_help_inquiry/Relic/GetList", string.Empty),
            CommunityQueryType.StarRailLightCone when game == "starrail" => ("/common/hkrpg_self_help_inquiry/Cone/GetList", string.Empty),
            CommunityQueryType.StarRailPower when game == "starrail" => ("/common/hkrpg_self_help_inquiry/Power/GetList", string.Empty),
            CommunityQueryType.ZzzMonochrome when game == "zzz" => ("/common/nap_self_help_query/Coin/GetList", "&coin_type=monochrome_film"),
            CommunityQueryType.ZzzPolychrome when game == "zzz" => ("/common/nap_self_help_query/Coin/GetList", "&coin_type=film"),
            CommunityQueryType.ZzzPurchaseGift when game == "zzz" => ("/common/nap_self_help_query/Coin/GetList", "&coin_type=purchase_gift"),
            CommunityQueryType.ZzzBattery when game == "zzz" => ("/common/nap_self_help_query/Battery/GetList", string.Empty),
            CommunityQueryType.ZzzEngine when game == "zzz" => ("/common/nap_self_help_query/Engine/GetList", string.Empty),
            CommunityQueryType.ZzzDisk when game == "zzz" => ("/common/nap_self_help_query/Disk/GetList", string.Empty),
            CommunityQueryType.ZzzBattlePass when game == "zzz" => ("/common/nap_self_help_query/Coin/GetList", "&coin_type=battle_pass"),
            _ => throw new ArgumentException($"{type} does not belong to {gameBiz}.", nameof(type)),
        };
    }
}
