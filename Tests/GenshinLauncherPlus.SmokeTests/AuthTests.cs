using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Service.Community;

internal static class AuthTests
{
    public static async Task RunAsync(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "glp-auth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string stoken = "stoken-auth-fixture";
            const string mid = "mid-auth-fixture";
            const string cookie = "ltuid=9009; ltmid_v2=mid-auth-fixture; ltoken=community-cookie; stoken=stoken-auth-fixture";

            check("Auth parser derives mid and aid from cookie", GameAuthCredentialParser.TryCreate(
                stoken, string.Empty, "ltmid_v2=mid-auth-fixture; ltuid_v2=9009", out var parsed, out _) &&
                parsed.Mid == mid && parsed.Aid == 9009);

            var store = new GameAuthCredentialStore(Path.Combine(root, "game-auth.json"));
            store.Save(new GameAuthCredential(stoken, mid, 9009));
            string storedText = File.ReadAllText(store.StoragePath);
            check("Auth credential file does not contain plaintext secrets",
                !storedText.Contains(stoken, StringComparison.Ordinal) && !storedText.Contains(mid, StringComparison.Ordinal));

            var reloaded = new GameAuthCredentialStore(store.StoragePath);
            check("Auth credential reloads through Windows user protection",
                reloaded.TryGet(out var loaded) && loaded.Stoken == stoken && loaded.Mid == mid && loaded.Aid == 9009);
            reloaded.Clear();
            check("Auth credential clear removes the local credential", !reloaded.HasCredential && !File.Exists(store.StoragePath));

            using var client = new HttpClient(new AuthHandler());
            var auth = new CommunityAuthService(client, Path.Combine(root, "community"));
            var account = await auth.ImportCookieAsync(CommunityRegion.China, cookie);
            check("Auth manual cookie import verifies the official profile", account.Id == "China:9009" && account.Nickname == "手动账号");
            string accountFile = Path.Combine(root, "community", "accounts.json");
            check("Auth manual cookie import protects the stored cookie", File.Exists(accountFile) &&
                !File.ReadAllText(accountFile).Contains("community-cookie", StringComparison.Ordinal));

            await VerifyCommunityImportAsync(root, check);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    private sealed class AuthHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsoluteUri.Contains("getUserFullInfo", StringComparison.Ordinal) == true)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"retcode\":0,\"data\":{\"user\":{\"uid\":\"9009\",\"nickname\":\"手动账号\"}}}"),
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{}"),
            });
        }
    }

    private static async Task VerifyCommunityImportAsync(string root, Action<string, bool> check)
    {
        using var handler = new CommunityImportHandler();
        using var client = new HttpClient(handler);
        string directory = Path.Combine(root, "stoken-community");
        var auth = new CommunityAuthService(client, directory);
        var account = await auth.ImportCredentialsAsync(CommunityRegion.China, "", "v2_fixture-secret", "9009", "fixture-mid");
        check("Community v2 stoken exchanges both record cookies before profile verification",
            handler.Paths.Select(x => x.Path).SequenceEqual(new[] { "/account/auth/api/getCookieAccountInfoBySToken", "/account/auth/api/getLTokenBySToken", "/user/wapi/getUserFullInfo" }) && account.Id == "China:9009");
        check("Community stoken travels in headers and never URLs", handler.Paths.All(x => !x.Uri.Contains("fixture-secret") && !x.Uri.Contains("fixture-mid")) &&
            handler.Paths[0].Cookie == "stoken=v2_fixture-secret; mid=fixture-mid");
        string saved = File.ReadAllText(Path.Combine(directory, "accounts.json"));
        string derived = new CommunityAuthService(client, directory).GetCookieForRequest(account.Id);
        check("Community stoken stores only protected derived cookies", !saved.Contains("fixture-secret") && !saved.Contains("fixture-mid") && !saved.Contains("fixture-cookie") &&
            !derived.Contains("stoken=") && derived.Contains("cookie_token=fixture-cookie") && derived.Contains("ltoken_v2=v2_fixture-ltoken"));
        handler.Paths.Clear();
        await auth.ImportCredentialsAsync(CommunityRegion.China, "Cookie: stoken_v2=v2_fixture-secret; ltmid_v2=fixture-mid; ltuid_v2=9009");
        check("Community Cookie field accepts stoken-only cookie headers", handler.Paths.Count == 3);
        handler.Paths.Clear();
        await auth.ImportCredentialsAsync(CommunityRegion.China, "", "stoken=legacy-fixture; stuid=9009");
        check("Community legacy stoken upgrades before exchange", handler.Paths.Count == 4 && handler.Paths[0].Method == HttpMethod.Post && handler.UpgradeAppId == "bll8iq97cem8");
        handler.Paths.Clear();
        await auth.ImportCredentialsAsync(CommunityRegion.Global, "Cookie: ltuid_v2=9009; ltoken_v2=v2_global-fixture");
        check("Community HoYoLAB Cookie uses its regional profile API", handler.Paths.Count == 1 && handler.Paths[0].Uri.StartsWith("https://bbs-api-os.hoyolab.com/"));

        async Task Reject(string name, Func<Task> action, Func<bool> extra)
        {
            bool rejected = false;
            try { await action(); } catch (Exception) { rejected = true; }
            check(name, rejected && extra());
        }
        handler.Paths.Clear();
        await Reject("Community rejects missing MID before any request", () => auth.ImportCredentialsAsync(CommunityRegion.China, "", "v2_fixture-secret"), () => handler.Paths.Count == 0);
        await Reject("Community rejects missing legacy account before any request", () => auth.ImportCredentialsAsync(CommunityRegion.China, "", "legacy-fixture"), () => handler.Paths.Count == 0);
        await Reject("Community rejects cross-region stoken without a request", () => auth.ImportCredentialsAsync(CommunityRegion.Global, "", "v2_fixture-secret", "", "fixture-mid"), () => handler.Paths.Count == 0);
        await Reject("Community rejects credential header injection", () => auth.ImportCredentialsAsync(CommunityRegion.China, "", "v2_fixture-secret\r\nAuthorization: invalid", "", "fixture-mid"), () => handler.Paths.Count == 0);
        handler.Paths.Clear();
        string beforeMismatch = File.ReadAllText(Path.Combine(directory, "accounts.json"));
        await Reject("Community rejects stoken account mismatch without changing account store", () => auth.ImportCredentialsAsync(CommunityRegion.China, "", "v2_fixture-secret", "8888", "fixture-mid"),
            () => handler.Paths.Count == 1 && File.ReadAllText(Path.Combine(directory, "accounts.json")) == beforeMismatch);
        handler.Paths.Clear();
        await Reject("Community rejects Cookie account mismatch", () => auth.ImportCredentialsAsync(CommunityRegion.China, "ltuid=8888; ltoken=fixture-cookie"), () => !auth.GetAccounts().Any(x => x.Id.EndsWith(":8888")));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel(); handler.Paths.Clear();
        await Reject("Community cancelled import performs no requests", () => auth.ImportCredentialsAsync(CommunityRegion.China, "", "v2_fixture-secret", "", "fixture-mid", cancelled.Token), () => handler.Paths.Count == 0);
        handler.FailExchange = true;
        string beforeFailure = File.ReadAllText(Path.Combine(directory, "accounts.json"));
        await Reject("Community failed exchange preserves existing verified accounts", () => auth.ImportCredentialsAsync(CommunityRegion.China, "", "v2_fixture-secret", "", "fixture-mid"),
            () => File.ReadAllText(Path.Combine(directory, "accounts.json")) == beforeFailure);
    }

    internal sealed class CommunityImportHandler : HttpMessageHandler
    {
        public List<(string Path, string Uri, HttpMethod Method, string Cookie)> Paths { get; } = new();
        public bool FailExchange { get; set; }
        public bool DelayProfile { get; set; }
        public bool ProfileCancelled { get; private set; }
        public string? UpgradeAppId { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            Paths.Add((path, request.RequestUri.AbsoluteUri, request.Method, request.Headers.TryGetValues("Cookie", out var values) ? string.Join("; ", values) : ""));
            if (DelayProfile && path.Contains("getUserFullInfo"))
            {
                try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                catch (OperationCanceledException) { ProfileCancelled = true; throw; }
            }
            string data = path switch
            {
                "/account/ma-cn-session/app/getTokenBySToken" => "{\"token\":{\"token\":\"v2_fixture-secret\"},\"user_info\":{\"aid\":\"9009\",\"mid\":\"fixture-mid\"}}",
                "/account/auth/api/getCookieAccountInfoBySToken" => "{\"uid\":\"9009\",\"cookie_token\":\"fixture-cookie\"}",
                "/account/auth/api/getLTokenBySToken" => "{\"ltoken\":\"v2_fixture-ltoken\"}",
                "/user/wapi/getUserFullInfo" => "{\"user\":{\"uid\":\"9009\",\"nickname\":\"Imported fixture\"}}",
                "/binding/api/getUserGameRolesByCookie" => "{\"list\":[{\"game_biz\":\"hk4e_cn\",\"game_uid\":\"100000001\",\"region\":\"cn_gf01\",\"nickname\":\"Fixture role\"}]}",
                _ => "{}"
            };
            if (request.Headers.TryGetValues("x-rpc-app_id", out var appIds)) UpgradeAppId = appIds.First();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(FailExchange && path.Contains("BySToken")
                ? "{\"retcode\":-100,\"message\":\"expired fixture-secret\"}" : "{\"retcode\":0,\"data\":" + data + "}") };
        }
    }
}
