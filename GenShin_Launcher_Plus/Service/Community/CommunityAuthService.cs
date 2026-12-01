using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Community;

/// <summary>
/// Owns the community login lifecycle. Browser callbacks require official hosts;
/// manually imported credentials are verified by official APIs and stored with Windows user DPAPI; they
/// never appear in logs, exports, view-model properties, or cache files.
/// </summary>
public sealed class CommunityAuthService
{
    private static readonly HttpClient SharedClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    private static readonly HashSet<string> CookieNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ltuid", "ltuid_v2", "ltoken", "ltoken_v2", "cookie_token", "cookie_token_v2",
        "account_id", "account_id_v2", "ltmid", "ltmid_v2", "mi18nLang",
        "stuid", "stuid_v2", "stoken", "stoken_v2", "mid",
    };

    private readonly HttpClient _client;
    private readonly string _root;
    private readonly string _accountFile;
    private readonly TimeSpan _sessionLifetime;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, CommunityLoginSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StoredAccount> _stored = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _credentials = new(StringComparer.Ordinal);

    public CommunityAuthService(HttpClient? client = null, string? root = null, TimeSpan? sessionLifetime = null)
    {
        _client = client ?? SharedClient;
        _root = root ?? Path.Combine(Service.Shell.UserDataLocation.Resolve(), "Community");
        _accountFile = Path.Combine(_root, "accounts.json");
        _sessionLifetime = sessionLifetime ?? TimeSpan.FromMinutes(10);
        Load();
    }

    public static Uri GetLoginUri(CommunityRegion region) => region == CommunityRegion.China
        ? new Uri("https://user.miyoushe.com/")
        : new Uri("https://www.hoyolab.com/");

    public static string GetHost(CommunityRegion region) => region == CommunityRegion.China
        ? "bbs-api.miyoushe.com"
        : "bbs-api-os.hoyolab.com";

    public static string GetGameRoleHost(CommunityRegion region) => region == CommunityRegion.China
        ? "api-takumi.mihoyo.com"
        : "api-account-os.hoyolab.com";

    public static bool IsOfficialWebBridgeSource(CommunityRegion region, Uri source)
    {
        if (source.Scheme != Uri.UriSchemeHttps) return false;
        string host = source.Host.TrimEnd('.').ToLowerInvariant();
        return region == CommunityRegion.China
            ? host is "user.miyoushe.com" or "www.miyoushe.com" or "bbs.miyoushe.com"
            : host is "www.hoyolab.com" or "hoyolab.com" or "account.hoyolab.com";
    }

    public CommunityLoginSession BeginLogin(CommunityRegion region)
    {
        var now = DateTimeOffset.UtcNow;
        var session = new CommunityLoginSession(
            Guid.NewGuid().ToString("N"), region, GetLoginUri(region), now, now + _sessionLifetime);
        _sessions[session.Id] = session;
        return session;
    }

    public bool CancelLogin(string sessionId)
    {
        lock (_gate)
        {
        if (!_sessions.TryGetValue(sessionId, out var session)) return false;
        if (session.State != CommunityAuthState.Pending) return false;
        _sessions[sessionId] = session with { State = CommunityAuthState.Cancelled };
        return true;
        }
    }

    public async Task<CommunityAccount> CompleteLoginAsync(
        string sessionId,
        string cookieHeader,
        CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            throw new InvalidOperationException("The community login session does not exist.");
        if (session.IsExpired(DateTimeOffset.UtcNow))
        {
            _sessions[sessionId] = session with { State = CommunityAuthState.Expired };
            throw new TimeoutException("The community login session has expired.");
        }
        if (session.State != CommunityAuthState.Pending)
            throw new InvalidOperationException($"The community login session is {session.State}.");

        string normalized = NormalizeCookie(cookieHeader);
        if (string.IsNullOrWhiteSpace(normalized))
            throw new InvalidDataException("The community login callback did not contain a supported cookie.");

        JObject profile = await GetUserProfileAsync(session.Region, normalized, cancellationToken).ConfigureAwait(false);
        JObject user = profile["user"] as JObject ?? profile["user_info"] as JObject ?? profile;
        string id = Text(user["uid"] ?? user["user_id"] ?? user["id"]);
        string? cookieId = ReadCookie(normalized, "ltuid_v2") ?? ReadCookie(normalized, "ltuid")
            ?? ReadCookie(normalized, "account_id_v2") ?? ReadCookie(normalized, "account_id");
        if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(cookieId) && id != cookieId)
            throw new InvalidDataException("社区账号与导入凭据的账号不一致，请检查输入。");
        if (string.IsNullOrWhiteSpace(id))
            id = cookieId ?? string.Empty;
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidDataException("The community account response did not contain an account id.");

        var now = DateTimeOffset.UtcNow;
        id = AccountKey(session.Region, id);
        var account = new CommunityAccount(
            id,
            session.Region,
            Text(user["nickname"] ?? user["name"]) is { Length: > 0 } nickname ? nickname : id,
            TextOrNull(user["avatar_url"] ?? user["avatar"]),
            now,
            now,
            true);
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_sessions.TryGetValue(sessionId, out var current) ||
                current.State != CommunityAuthState.Pending || current.IsExpired(DateTimeOffset.UtcNow))
                throw new OperationCanceledException("The login session was cancelled, expired or already completed.");
            _stored[id] = new StoredAccount
            {
                Id = account.Id,
                Region = account.Region.ToString(),
                Nickname = account.Nickname,
                AvatarUrl = account.AvatarUrl,
                CreatedAt = _stored.TryGetValue(id, out var old) ? old.CreatedAt : account.CreatedAt,
                LastVerified = account.LastVerified,
                ProtectedCookie = CommunitySecretProtector.Protect(normalized),
            };
            _credentials[id] = normalized;
            SaveLocked();
            _sessions[sessionId] = session with { State = CommunityAuthState.Completed };
        }
        return account;
    }

    public Task<CommunityAccount> CompleteWebBridgeMessageAsync(
        string sessionId,
        Uri source,
        string cookieHeader,
        CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            throw new InvalidOperationException("The community login session does not exist.");
        if (!IsOfficialWebBridgeSource(session.Region, source))
            throw new InvalidDataException("The community WebBridge message source is not official.");
        return CompleteLoginAsync(sessionId, cookieHeader, cancellationToken);
    }

    /// <summary>
    /// Imports a cookie header that the user supplied manually.  It follows the
    /// same normalization and official profile verification path as the embedded
    /// browser, but deliberately does not expose the cookie to the caller.
    /// </summary>
    public async Task<CommunityAccount> ImportCookieAsync(
        CommunityRegion region,
        string cookieHeader,
        CancellationToken cancellationToken = default)
    {
        var session = BeginLogin(region);
        try
        {
            return await CompleteLoginAsync(session.Id, cookieHeader, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sessions.TryRemove(session.Id, out _);
        }
    }

    /// <summary>Imports browser cookies or exchanges a China SToken for record credentials.
    /// Tokens travel in request headers only; only verified, derived cookies are persisted.</summary>
    public async Task<CommunityAccount> ImportCredentialsAsync(CommunityRegion region, string cookieHeader,
        string stoken = "", string accountId = "", string mid = "", CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string cookie = NormalizeCookie(cookieHeader);
        if (string.IsNullOrWhiteSpace(stoken) && new[] { "ltoken", "ltoken_v2", "cookie_token", "cookie_token_v2" }
            .Any(name => ReadCookie(cookie, name) != null))
            return await ImportCookieAsync(region, cookie, cancellationToken).ConfigureAwait(false);

        string tokenHeader = NormalizeCookie(stoken);
        stoken = ReadCookie(tokenHeader, "stoken_v2") ?? ReadCookie(tokenHeader, "stoken")
            ?? (string.IsNullOrWhiteSpace(stoken) ? ReadCookie(cookie, "stoken_v2") ?? ReadCookie(cookie, "stoken") ?? "" : stoken.Trim());
        accountId = string.IsNullOrWhiteSpace(accountId)
            ? ReadCookie(tokenHeader, "stuid") ?? ReadCookie(tokenHeader, "stuid_v2") ?? ReadCookie(tokenHeader, "ltuid_v2")
              ?? ReadCookie(tokenHeader, "ltuid") ?? ReadCookie(tokenHeader, "account_id_v2") ?? ReadCookie(tokenHeader, "account_id") ?? ReadCookie(cookie, "stuid")
              ?? ReadCookie(cookie, "stuid_v2") ?? ReadCookie(cookie, "ltuid_v2") ?? ReadCookie(cookie, "ltuid")
              ?? ReadCookie(cookie, "account_id_v2") ?? ReadCookie(cookie, "account_id") ?? ""
            : accountId.Trim();
        mid = string.IsNullOrWhiteSpace(mid)
            ? ReadCookie(tokenHeader, "mid") ?? ReadCookie(tokenHeader, "ltmid_v2") ?? ReadCookie(tokenHeader, "ltmid") ?? ReadCookie(cookie, "mid")
              ?? ReadCookie(cookie, "ltmid_v2") ?? ReadCookie(cookie, "ltmid") ?? "" : mid.Trim();
        if (stoken.Length == 0) throw new InvalidDataException("请输入完整 Cookie 或 stoken。");
        if (region != CommunityRegion.China) throw new NotSupportedException("HoYoLAB 请使用 Cookie 导入或网页登录。");
        ValidateCookieValue(stoken); ValidateCookieValue(mid);
        if (accountId.Length > 0 && !accountId.All(char.IsAsciiDigit))
            throw new InvalidDataException("社区账号 ID 应为数字，请勿填写游戏 UID。");
        if (!stoken.StartsWith("v2_", StringComparison.Ordinal))
        {
            if (accountId.Length == 0) throw new InvalidDataException("旧版 stoken 需要社区账号 ID（stuid）。");
            JObject upgraded = await SendJsonAsync(new Uri("https://passport-api.mihoyo.com/account/ma-cn-session/app/getTokenBySToken"),
                $"stoken={stoken}; stuid={accountId}", region, cancellationToken, HttpMethod.Post).ConfigureAwait(false);
            string verifiedId = Text(upgraded["user_info"]?["aid"]);
            if (verifiedId != accountId) throw new InvalidDataException("stoken 与社区账号 ID 不一致。");
            stoken = Text(upgraded["token"]?["token"]);
            mid = Text(upgraded["user_info"]?["mid"]);
            if (!stoken.StartsWith("v2_", StringComparison.Ordinal)) throw new InvalidDataException("未能换取新版 stoken。");
            ValidateCookieValue(stoken); ValidateCookieValue(mid);
        }
        if (mid.Length == 0) throw new InvalidDataException("新版 stoken 需要对应的 MID，可从 Cookie 的 mid 或 ltmid_v2 获取。");
        string exchangeCookie = $"stoken={stoken}; mid={mid}";
        JObject cookieResult = await SendJsonAsync(new Uri("https://passport-api.mihoyo.com/account/auth/api/getCookieAccountInfoBySToken"),
            exchangeCookie, region, cancellationToken).ConfigureAwait(false);
        string aid = Text(cookieResult["uid"] ?? cookieResult["account_id"]);
        string cookieToken = Text(cookieResult["cookie_token_v2"] ?? cookieResult["cookie_token"]);
        if (aid.Length == 0 || !aid.All(char.IsAsciiDigit) || cookieToken.Length == 0)
            throw new InvalidDataException("未能通过 stoken 获取社区凭据。");
        if (accountId.Length > 0 && aid != accountId) throw new InvalidDataException("stoken 与社区账号 ID 不一致。");
        JObject ltokenResult = await SendJsonAsync(new Uri("https://passport-api.mihoyo.com/account/auth/api/getLTokenBySToken"),
            exchangeCookie, region, cancellationToken).ConfigureAwait(false);
        string ltoken = Text(ltokenResult["ltoken_v2"] ?? ltokenResult["ltoken"]);
        if (ltoken.Length == 0) throw new InvalidDataException("未能通过 stoken 获取社区登录凭据。");
        ValidateCookieValue(cookieToken); ValidateCookieValue(ltoken);
        bool cookieV2 = cookieResult["cookie_token_v2"] != null || cookieToken.StartsWith("v2_", StringComparison.Ordinal);
        bool ltokenV2 = ltokenResult["ltoken_v2"] != null || ltoken.StartsWith("v2_", StringComparison.Ordinal);
        string derivedCookie = $"{(cookieV2 ? "account_id_v2" : "account_id")}={aid}; {(cookieV2 ? "cookie_token_v2" : "cookie_token")}={cookieToken}; "
            + $"{(ltokenV2 ? "ltuid_v2" : "ltuid")}={aid}; {(ltokenV2 ? "ltoken_v2" : "ltoken")}={ltoken}; ltmid_v2={mid}";
        return await ImportCookieAsync(region, derivedCookie, cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateCookieValue(string value)
    {
        if (value.Any(c => char.IsControl(c) || c is ';' or ' '))
            throw new InvalidDataException("凭据包含无效字符，请重新复制。");
    }

    public IReadOnlyList<CommunityAccount> GetAccounts()
    {
        lock (_gate)
        {
            return _stored.Values
                .Select(x => new CommunityAccount(x.Id, ParseRegion(x.Region), x.Nickname, x.AvatarUrl,
                    x.CreatedAt, x.LastVerified, !string.IsNullOrWhiteSpace(x.ProtectedCookie)))
                .OrderBy(x => x.Nickname, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public bool RemoveAccount(string accountId)
    {
        lock (_gate)
        {
            bool removed = _stored.Remove(accountId);
            _credentials.Remove(accountId);
            if (removed) SaveLocked();
            return removed;
        }
    }

    public async Task<IReadOnlyList<CommunityRole>> GetRolesAsync(
        CommunityAccount account,
        string launcherGame,
        CancellationToken cancellationToken = default)
    {
        if (account is null) throw new ArgumentNullException(nameof(account));
        var game = new GameBizParts(launcherGame).Game.ToLowerInvariant();
        string gameBiz = BuildGameBiz(game, account.Region);
        string cookie = GetCookie(account.Id);
        bool useChinaPassport = Models.GameProfiles.FindById(game)?.Community?.UsesChinaPassportRoleLookup == true && account.Region == CommunityRegion.China &&
            (ReadCookie(cookie, "cookie_token_v2") != null || ReadCookie(cookie, "cookie_token") != null);
        string host = useChinaPassport ? "passport-api.mihoyo.com" : GetGameRoleHost(account.Region);
        string endpoint = $"https://{host}/binding/api/" +
            (account.Region == CommunityRegion.Global || useChinaPassport ? "getUserGameRolesByCookieToken" : "getUserGameRolesByCookie") +
            $"?game_biz={Uri.EscapeDataString(gameBiz)}";
        JObject response = await SendJsonAsync(new Uri(endpoint), cookie, account.Region, cancellationToken).ConfigureAwait(false);
        var roles = response["list"] as JArray ?? response["roles"] as JArray ?? (response["data"] as JObject)?["list"] as JArray;
        if (roles == null) return Array.Empty<CommunityRole>();
        return roles.OfType<JObject>().Select(x => new CommunityRole(
            account.Id,
            Text(x["game_biz"] ?? x["gamebiz"]) is { Length: > 0 } actualBiz ? actualBiz : gameBiz,
            Text(x["game_uid"] ?? x["uid"] ?? x["role_id"]),
            Text(x["region"] ?? x["server"]),
            Text(x["nickname"] ?? x["name"]),
            Int(x["level"]),
            Text(x["region_name"] ?? x["regionName"]),
            TextOrNull(x["head_icon"] ?? x["avatar_url"])))
            .Where(x => !string.IsNullOrWhiteSpace(x.Uid) && string.Equals(x.Game.Game, game, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>Used by the record/query clients; it never returns a cookie.</summary>
    public Task<JObject> GetJsonAsync(
        string accountId,
        Uri uri,
        CommunityRegion region,
        CancellationToken cancellationToken = default)
    {
        if (!accountId.StartsWith(region.ToString() + ":", StringComparison.Ordinal))
            throw new InvalidOperationException("Community account and request region do not match.");
        return SendJsonAsync(uri, GetCookie(accountId), region, cancellationToken);
    }

    public string GetCookieForRequest(string accountId) => GetCookie(accountId);

    private async Task<JObject> GetUserProfileAsync(CommunityRegion region, string cookie, CancellationToken ct)
    {
        string endpoint = region == CommunityRegion.China
            ? "https://bbs-api.miyoushe.com/user/wapi/getUserFullInfo"
            : "https://bbs-api-os.hoyolab.com/user/wapi/getUserFullInfo";
        return await SendJsonAsync(new Uri(endpoint), cookie, region, ct).ConfigureAwait(false);
    }

    private async Task<JObject> SendJsonAsync(Uri uri, string cookie, CommunityRegion region, CancellationToken ct, HttpMethod? method = null)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !IsAllowedApiHost(region, uri.Host))
            throw new InvalidDataException("Community request host is not on the official allowlist.");
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, uri);
        if (method == HttpMethod.Post)
        {
            request.Headers.TryAddWithoutValidation("x-rpc-app_id", "bll8iq97cem8");
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.TryAddWithoutValidation("User-Agent", "GenshinLauncherPlus/Community");
        request.Headers.TryAddWithoutValidation("Referer", GetLoginUri(region).AbsoluteUri);
        ApplyGameRecordHeaders(request, uri);
        using HttpResponseMessage response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new CommunityCredentialExpiredException((int)response.StatusCode, "The community credential has expired.");
        if (response.StatusCode == (HttpStatusCode)429)
            throw new CommunityRateLimitException(429, "The community service is rate limiting requests.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidDataException($"Community service returned HTTP {(int)response.StatusCode}.");
        JObject root;
        try { root = JObject.Parse(body); }
        catch (Exception ex) { throw new InvalidDataException("Community service returned invalid JSON.", ex); }
        int retcode = Int(root["retcode"]);
        if (retcode != 0)
        {
            string message = Text(root["message"] ?? root["msg"]);
            if (retcode is -100 or -101 or -10001 or -5003)
                throw new CommunityCredentialExpiredException(retcode, message);
            if (retcode is -110 or -5004 or -1_000_003)
                throw new CommunityRateLimitException(retcode, message);
            throw new CommunityApiException(retcode, message);
        }
        return (root["data"] as JObject) ?? root;
    }

    private string GetCookie(string accountId)
    {
        lock (_gate)
        {
            if (_credentials.TryGetValue(accountId, out var cookie)) return cookie;
            if (!_stored.TryGetValue(accountId, out var stored) || string.IsNullOrWhiteSpace(stored.ProtectedCookie))
                throw new CommunityCredentialExpiredException(-100, "No community credential is stored for this account.");
            try
            {
                cookie = CommunitySecretProtector.Unprotect(stored.ProtectedCookie);
                _credentials[accountId] = cookie;
                return cookie;
            }
            catch (Exception)
            {
                throw new CommunityCredentialExpiredException(-100, "The stored community credential cannot be opened.");
            }
        }
    }

    private void Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_accountFile)) return;
            try
            {
                var root = JObject.Parse(File.ReadAllText(_accountFile));
                if (root["accounts"] is not JArray accounts) return;
                foreach (var token in accounts.OfType<JObject>())
                {
                    var stored = new StoredAccount
                    {
                        Id = Text(token["id"]),
                        Region = Text(token["region"]),
                        Nickname = Text(token["nickname"]),
                        AvatarUrl = TextOrNull(token["avatar_url"]),
                        CreatedAt = DateTimeOffset.TryParse(Text(token["created_at"]), out var created) ? created : DateTimeOffset.UtcNow,
                        LastVerified = DateTimeOffset.TryParse(Text(token["last_verified"]), out var verified) ? verified : DateTimeOffset.UtcNow,
                        ProtectedCookie = Text(token["protected_cookie"]),
                    };
                    if (!string.IsNullOrWhiteSpace(stored.Id) && !string.IsNullOrWhiteSpace(stored.ProtectedCookie))
                    {
                        stored.Id = AccountKey(ParseRegion(stored.Region), stored.Id);
                        _stored[stored.Id] = stored;
                    }
                }
            }
            catch (Exception) { _stored.Clear(); }
        }
    }

    private void SaveLocked()
    {
        var root = new JObject
        {
            ["version"] = 2,
            ["accounts"] = new JArray(_stored.Values.Select(x => new JObject
            {
                ["id"] = x.Id,
                ["region"] = x.Region,
                ["nickname"] = x.Nickname,
                ["avatar_url"] = x.AvatarUrl,
                ["created_at"] = x.CreatedAt,
                ["last_verified"] = x.LastVerified,
                ["protected_cookie"] = x.ProtectedCookie,
            })),
        };
        Directory.CreateDirectory(_root);
        string tmp = _accountFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, root.ToString(Newtonsoft.Json.Formatting.Indented));
            File.Move(tmp, _accountFile, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private static string BuildGameBiz(string game, CommunityRegion region)
    {
        var profile = Models.GameProfiles.FindById(game);
        var server = region == CommunityRegion.China ? "cn" : "global";
        var channel = profile?.Channels.FirstOrDefault(item => item.Biz.Server == server);
        return profile?.Community != null && channel != null
            ? channel.HoYoPlayBiz : throw new NotSupportedException($"{game} 尚未接入社区角色 API。");
    }

    public static string AccountKey(CommunityRegion region, string id)
    {
        var prefix = region.ToString() + ":";
        return id.StartsWith(prefix, StringComparison.Ordinal) ? id : prefix + id;
    }

    private static bool IsAllowedApiHost(CommunityRegion region, string host)
    {
        host = host.TrimEnd('.').ToLowerInvariant();
        if (region == CommunityRegion.China)
            return host is "bbs-api.miyoushe.com" or "passport-api.mihoyo.com" or "api-takumi.mihoyo.com" or "api-takumi-record.mihoyo.com" or "hk4e-api.mihoyo.com" or "public-operation-hk4e.mihoyo.com" or "public-operation-nap.mihoyo.com";
        return host is "bbs-api-os.hoyolab.com" or "api-account-os.hoyolab.com" or "sg-public-api.hoyolab.com"
            or CommunityEndpointCatalog.GlobalRecordHost or CommunityEndpointCatalog.GlobalGenshinLedgerHost
            or "public-operation-hk4e-sg.hoyoverse.com" or "public-operation-hkrpg-sg.hoyoverse.com" or "public-operation-nap-sg.hoyoverse.com";
    }

    private static void ApplyGameRecordHeaders(HttpRequestMessage request, Uri uri)
    {
        string path = uri.AbsolutePath;
        if (path == "/binding/api/getUserGameRolesByCookieToken")
        {
            if (uri.Host == "passport-api.mihoyo.com" && uri.Query == "?game_biz=nap_cn")
                request.Headers.Referrer = new Uri("https://act.mihoyo.com/");
            else if (uri.Host == "api-account-os.hoyolab.com" && uri.Query == "?game_biz=nap_global")
            {
                request.Headers.Referrer = new Uri("https://act.hoyolab.com/");
                request.Headers.TryAddWithoutValidation("X-Requested-With", "com.mihoyo.hoyolab");
            }
            return;
        }

        bool isGlobal = uri.Host == CommunityEndpointCatalog.GlobalRecordHost;
        bool isChina = uri.Host == CommunityEndpointCatalog.ChinaRecordHost;
        bool isGenshinLedger = (uri.Host is "hk4e-api.mihoyo.com" or CommunityEndpointCatalog.GlobalGenshinLedgerHost)
            && (path.StartsWith("/event/ys_ledger/", StringComparison.Ordinal)
                || path.StartsWith("/event/ysledgeros/", StringComparison.Ordinal));
        bool isLedger = isGenshinLedger || ((isGlobal || uri.Host == "api-takumi.mihoyo.com")
            && (path.StartsWith("/event/srledger/", StringComparison.Ordinal)
                || path.StartsWith("/event/nap_ledger/", StringComparison.Ordinal)));
        bool isGenshinOrStarRail = (isChina && path.StartsWith("/game_record/app/", StringComparison.Ordinal)
            || isGlobal && path.StartsWith("/event/game_record/app/", StringComparison.Ordinal))
            && (path.Contains("/genshin/api/", StringComparison.Ordinal) || path.Contains("/hkrpg/api/", StringComparison.Ordinal));
        bool isZzz = (isChina || isGlobal) && path.StartsWith("/event/game_record_zzz/api/zzz/", StringComparison.Ordinal);
        if (!isLedger && !isGenshinOrStarRail && !isZzz) return;

        bool overseas = isGlobal || uri.Host == CommunityEndpointCatalog.GlobalGenshinLedgerHost;
        request.Headers.Referrer = new Uri(overseas ? "https://act.hoyolab.com/" : "https://webstatic.mihoyo.com/");
        request.Headers.TryAddWithoutValidation("X-Requested-With", overseas ? "com.mihoyo.hoyolab" : "com.mihoyo.hyperion");
        request.Headers.TryAddWithoutValidation("x-rpc-channel", overseas ? "google" : "miyousheluodi");
        if (overseas)
        {
            request.Headers.TryAddWithoutValidation("x-rpc-lang", "zh-cn");
            request.Headers.TryAddWithoutValidation("x-rpc-language", "zh-cn");
        }
        if (isGenshinOrStarRail || isZzz)
            request.Headers.TryAddWithoutValidation("x-rpc-app_version", overseas ? "4.24.0" : "2.119.2");
        if (isGenshinOrStarRail)
            request.Headers.TryAddWithoutValidation("x-rpc-client_type", "5");
        if ((isChina && isGenshinOrStarRail) || (isGlobal &&
            (isGenshinOrStarRail && path.Contains("/hkrpg/api/", StringComparison.Ordinal)
                || path.StartsWith("/event/srledger/", StringComparison.Ordinal))))
        {
            // Starward 0.19.2 Web DS v2 for game-record GET requests.
            string salt = overseas ? "h4c1d6ywfq5bsbnbhm1bzq7bxzzv6srt" : "xV8v4Qu54lUKrEYFZkJhB8cuOh9Asafs";
            long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            int nonce = RandomNumberGenerator.GetInt32(100_000, 200_001);
            string query = string.Join("&", uri.Query.TrimStart('?').Split('&').OrderBy(x => x, StringComparer.Ordinal));
            string payload = FormattableString.Invariant($"salt={salt}&t={timestamp}&r={nonce}&b=&q={query}");
            string digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
            request.Headers.TryAddWithoutValidation("DS", FormattableString.Invariant($"{timestamp},{nonce},{digest}"));
        }
    }

    private static string NormalizeCookie(string value)
    {
        value = value.Trim();
        if (value.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) value = value[7..].Trim();
        if (value.Any(c => char.IsControl(c))) throw new InvalidDataException("凭据包含换行或控制字符，请重新复制。");
        var parts = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<string>();
        foreach (var part in parts)
        {
            int separator = part.IndexOf('=');
            if (separator <= 0) continue;
            string name = part[..separator].Trim();
            string cookieValue = part[(separator + 1)..].Trim();
            if (CookieNames.Contains(name) && cookieValue.Length > 0 && !cookieValue.Contains('\r') && !cookieValue.Contains('\n'))
                result.Add(name + "=" + cookieValue);
        }
        return string.Join("; ", result.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static string? ReadCookie(string header, string name)
        => header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.Split('=', 2))
            .Where(x => x.Length == 2 && string.Equals(x[0], name, StringComparison.OrdinalIgnoreCase))
            .Select(x => x[1]).FirstOrDefault();

    private static CommunityRegion ParseRegion(string value)
        => Enum.TryParse<CommunityRegion>(value, true, out var region) ? region : CommunityRegion.China;

    private static int Int(JToken? token)
        => token != null && int.TryParse(token.ToString(), out var value) ? value : 0;

    private static string Text(JToken? token)
        => token == null || token.Type is JTokenType.Null or JTokenType.Undefined ? string.Empty : token.Type == JTokenType.String ? token.Value<string>() ?? string.Empty : token.ToString();

    private static string? TextOrNull(JToken? token)
        => string.IsNullOrWhiteSpace(Text(token)) ? null : Text(token);

    private sealed class StoredAccount
    {
        public string Id { get; set; } = string.Empty;
        public string Region { get; set; } = nameof(CommunityRegion.China);
        public string Nickname { get; set; } = string.Empty;
        public string? AvatarUrl { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset LastVerified { get; set; }
        public string ProtectedCookie { get; set; } = string.Empty;
    }
}

internal static class CommunitySecretProtector
{
    public static string Protect(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        return Convert.ToBase64String(Protect(bytes));
    }

    public static string Unprotect(string value)
        => Encoding.UTF8.GetString(Unprotect(Convert.FromBase64String(value)));

    private static byte[] Protect(byte[] bytes)
    {
        var input = CreateBlob(bytes);
        DATA_BLOB output = default;
        try
        {
            if (!CryptProtectData(ref input, null, IntPtr.Zero, null, IntPtr.Zero, 0, ref output))
                throw new InvalidOperationException("Windows user credential protection failed.");
            return ReadBlob(output);
        }
        finally { FreeInputBlob(input); FreeOutputBlob(output); }
    }

    private static byte[] Unprotect(byte[] bytes)
    {
        var input = CreateBlob(bytes);
        DATA_BLOB output = default;
        try
        {
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref output))
                throw new InvalidOperationException("Windows user credential unprotection failed.");
            return ReadBlob(output);
        }
        finally { FreeInputBlob(input); FreeOutputBlob(output); }
    }

    private static DATA_BLOB CreateBlob(byte[] bytes)
    {
        var blob = new DATA_BLOB { cbData = bytes.Length, pbData = Marshal.AllocHGlobal(bytes.Length) };
        Marshal.Copy(bytes, 0, blob.pbData, bytes.Length);
        return blob;
    }

    private static byte[] ReadBlob(DATA_BLOB blob)
    {
        var result = new byte[blob.cbData];
        Marshal.Copy(blob.pbData, result, 0, result.Length);
        return result;
    }

    private static void FreeInputBlob(DATA_BLOB blob)
    {
        if (blob.pbData == IntPtr.Zero) return;
        Marshal.FreeHGlobal(blob.pbData);
    }

    private static void FreeOutputBlob(DATA_BLOB blob)
    {
        if (blob.pbData != IntPtr.Zero) LocalFree(blob.pbData);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
        string? szPromptStruct, IntPtr pvReserved, int dwFlags, ref DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
