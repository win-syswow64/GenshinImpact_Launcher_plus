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

/// <summary>统一处理官方资源自助查询的授权、分页和错误，不将授权参数写入磁盘。</summary>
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

    private static string GetUserInfoPath(string gameBiz)
    {
        var profile = CommunityQueryCatalog.GetProfile(gameBiz);
        return profile.ApiPrefix + profile.UserInfoPath;
    }

    private static bool IsOfficialSelfQueryUri(Uri uri, string game, CommunityRegion region)
    {
        string host = uri.Host.TrimEnd('.').ToLowerInvariant();
        bool hostAllowed = region == CommunityRegion.China ? host == "webstatic.mihoyo.com" : host == "cs.hoyoverse.com";
        if (!hostAllowed) return false;
        var profile = Models.GameProfiles.FindById(game)?.Community?.SelfQuery;
        return profile != null && uri.AbsolutePath.TrimEnd('/').EndsWith(profile.OfficialPagePath, StringComparison.OrdinalIgnoreCase);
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
    internal static Games.Features.GameSelfQueryProfile GetProfile(string gameBiz)
        => Models.GameProfiles.FindById(new GameBizParts(gameBiz).Game)?.Community?.SelfQuery
            ?? throw new NotSupportedException($"{gameBiz} 尚未接入资源自助查询。");

    public static string GetBaseUrl(string gameBiz, CommunityRegion region)
    {
        var profile = GetProfile(gameBiz);
        return region == CommunityRegion.Global ? profile.GlobalBaseUrl : profile.ChinaBaseUrl;
    }

    public static (string Path, string ExtraQuery) Resolve(CommunityQueryType type, string gameBiz)
    {
        var profile = GetProfile(gameBiz);
        var route = profile.Routes.FirstOrDefault(item => item.Type == type)
            ?? throw new ArgumentException($"{type} 不属于 {gameBiz}。", nameof(type));
        return (profile.ApiPrefix + route.Path, route.ExtraQuery);
    }
}
