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

    private static string? GetTicketGameBiz(string game) => Models.GameProfiles.FindById(game)?.Account.SupportsChinaLaunchTicket == true
        ? Models.GameProfiles.FindChannel($"{game}_cn")?.HoYoPlayBiz : null;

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
