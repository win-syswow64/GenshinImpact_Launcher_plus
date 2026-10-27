using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.Community;
using GenShin_Launcher_Plus.Service.Library;
using Newtonsoft.Json.Linq;

internal static class B4Tests
{
    public static async Task RunAsync(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "glp-b4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var handler = new B4Handler();
        using var client = new HttpClient(handler);
        try
        {
            var auth = new CommunityAuthService(client, root, TimeSpan.FromMinutes(5));
            var session = auth.BeginLogin(CommunityRegion.China);
            check("B4 login session uses the official regional host", session.LoginUri.Host == "user.miyoushe.com" && session.State == CommunityAuthState.Pending);
            var globalSession = auth.BeginLogin(CommunityRegion.Global);
            check("B4 selects the official global login host", globalSession.LoginUri.Host == "www.hoyolab.com");
            var cancelledSession = auth.BeginLogin(CommunityRegion.China);
            auth.CancelLogin(cancelledSession.Id);
            try { await auth.CompleteLoginAsync(cancelledSession.Id, "ltuid=9002; ltoken=cancelled"); check("B4 refuses a cancelled login session", false); }
            catch (InvalidOperationException) { check("B4 refuses a cancelled login session", true); }
            var expiredAuth = new CommunityAuthService(client, Path.Combine(root, "expired"), TimeSpan.Zero);
            var expiredSession = expiredAuth.BeginLogin(CommunityRegion.China);
            try { await expiredAuth.CompleteLoginAsync(expiredSession.Id, "ltuid=9003; ltoken=expired"); check("B4 expires a login session before callback", false); }
            catch (TimeoutException) { check("B4 expires a login session before callback", true); }
            check("B4 rejects a foreign WebBridge source", !CommunityAuthService.IsOfficialWebBridgeSource(CommunityRegion.China, new Uri("https://attacker.invalid/callback")));
            try
            {
                await auth.CompleteWebBridgeMessageAsync(session.Id, new Uri("https://attacker.invalid/callback"), "ltuid=9001; ltoken=secret-cookie");
                check("B4 refuses foreign WebBridge completion", false);
            }
            catch (InvalidDataException) { check("B4 refuses foreign WebBridge completion", true); }

            var account = await auth.CompleteWebBridgeMessageAsync(session.Id, new Uri("https://user.miyoushe.com/callback"), "ltuid=9001; ltoken=secret-cookie; ignored=drop");
            check("B4 completes verified community login", account.Id == "China:9001" && account.Nickname == "测试账号");
            string accountFile = Path.Combine(root, "accounts.json");
            check("B4 protects cookies at rest", File.Exists(accountFile) && !File.ReadAllText(accountFile).Contains("secret-cookie", StringComparison.Ordinal));

            var reloaded = new CommunityAuthService(client, root);
            check("B4 reloads the account profile without exposing its cookie", reloaded.GetAccounts().Count == 1 && reloaded.GetAccounts()[0].Id == "China:9001");
            var roles = await reloaded.GetRolesAsync(reloaded.GetAccounts()[0], "genshin");
            check("B4 lists roles scoped to the selected account and game", roles.Count == 2 && roles.All(x => x.AccountId == "China:9001" && x.GameBiz == "hk4e_cn"));

            var records = new CommunityRecordService(reloaded, Path.Combine(root, "cache"));
            var firstRole = roles[0];
            var secondRole = roles[1];
            var abyss = await records.GetGenshinSpiralAbyssAsync(firstRole);
            check("B4 fetches a typed Genshin record page", abyss.Kind == CommunityPageKind.GenshinSpiralAbyss && abyss.Items.Count == 1 && abyss.Items[0].Value == "36");
            var secondAbyss = await records.GetGenshinSpiralAbyssAsync(secondRole);
            check("B4 keeps record cache keys isolated by role", secondAbyss.Items.Count == 1 && secondAbyss.Items[0].Raw["uid"]?.ToString() == secondRole.Uid);
            var note = await records.GetDailyNoteAsync(firstRole);
            check("B4 parses daily note recovery fields", note.CurrentResin == 120 && note.MaxResin == 160 && note.DailyTaskFinished == 3);
            var recordsVm = new GenShin_Launcher_Plus.ViewModels.CommunityRecordsViewModel("records", "genshin", reloaded, records);
            check("Community shell exposes only game-scoped records and notes", recordsVm.Pages.Count == 5 && recordsVm.Pages.All(x => x.Kind == CommunityPageKind.DailyNote || x.Kind.ToString().StartsWith("Genshin", StringComparison.Ordinal)));
            recordsVm.SelectedPage = recordsVm.Pages.Single(x => x.Kind == CommunityPageKind.GenshinSpiralAbyss);
            // ComboBox rebuilding its ItemsSource can clear SelectedItem during notification.
            recordsVm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(recordsVm.Roles)) recordsVm.SelectedRole = null;
                if (e.PropertyName == nameof(recordsVm.Accounts)) recordsVm.SelectedAccount = null;
            };
            await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)recordsVm.RefreshCommand).ExecuteAsync(null);
            check("Community selector rebuild does not cancel its own refresh", recordsVm.Items.Count == 1 && recordsVm.Items.Single().PageTitle.Contains("深境螺旋", StringComparison.Ordinal) && recordsVm.ErrorText == "");
            recordsVm.SelectedRole = recordsVm.Roles[1];
            check("Community role selection clears previous role results", !recordsVm.HasItems);
            await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)recordsVm.RefreshCommand).ExecuteAsync(null);
            check("Community refresh preserves the manually selected role", recordsVm.SelectedRole?.Uid == "100000002" && recordsVm.HasItems);
            handler.BlockRecord = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingRefresh = ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)recordsVm.RefreshCommand).ExecuteAsync(null);
            await handler.BlockRecord.Task.WaitAsync(TimeSpan.FromSeconds(5));
            recordsVm.SelectedPage = recordsVm.Pages.Single(x => x.Kind == CommunityPageKind.DailyNote);
            await pendingRefresh;
            check("Community category switch cancels stale in-flight results", !recordsVm.HasItems && !recordsVm.IsBusy && recordsVm.SelectedPage.Kind == CommunityPageKind.DailyNote);
            handler.BlockRecord = null;
            await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)recordsVm.RefreshCommand).ExecuteAsync(null);
            check("Community notes load separately from combat records", recordsVm.HasItems && recordsVm.Items.All(x => x.PageTitle == "实时便笺"));
            handler.FailRecordRequests = true;
            var cached = await records.GetGenshinSpiralAbyssAsync(firstRole, 1, forceRefresh: true);
            check("B4 falls back to the same role cache after an offline refresh", cached.FromCache && cached.Warning != null && cached.Items[0].Raw["uid"]?.ToString() == firstRole.Uid);

            var railRole = new CommunityRole("9001", "hkrpg_cn", "800000001", "prod_gf_cn", "星穹账号", 70, "天空岛");
            var zzzRole = new CommunityRole("9001", "nap_global", "130000001", "prod_gf_us", "绳网账号", 60, "America");
            check("B4 maps all Genshin record endpoints", CommunityEndpointCatalog.BuildRecordUri(firstRole, CommunityPageKind.GenshinSpiralAbyss, "1").AbsolutePath.Contains("spiralAbyss", StringComparison.Ordinal) &&
                CommunityEndpointCatalog.BuildRecordUri(firstRole, CommunityPageKind.GenshinTravelersDiary, "202609").Host == "hk4e-api.mihoyo.com");
            check("B4 maps all Star Rail record endpoints", CommunityEndpointCatalog.BuildRecordUri(railRole, CommunityPageKind.StarRailSimulatedUniverse, "detail").AbsolutePath.Contains("/rogue", StringComparison.Ordinal) &&
                CommunityEndpointCatalog.BuildRecordUri(railRole, CommunityPageKind.StarRailTrailblazeCalendar, "202609").AbsolutePath.Contains("month_info", StringComparison.Ordinal));
            check("B4 maps all ZZZ record endpoints", CommunityEndpointCatalog.BuildRecordUri(zzzRole, CommunityPageKind.ZzzDeadlyAssault, "1").AbsolutePath.Contains("hadal_mem_detail_v2", StringComparison.Ordinal) &&
                CommunityEndpointCatalog.BuildRecordUri(zzzRole, CommunityPageKind.ZzzInterKnotMonthlyReport, "202609").AbsolutePath.Contains("month_info", StringComparison.Ordinal));

            var selfQuery = new CommunitySelfQueryService(client, TimeSpan.FromMinutes(5));
            var selfSession = selfQuery.Initialize("https://webstatic.mihoyo.com/event/user-game-search/hk4e/index.html?authkey=fixture-token", new GameBizParts("hk4e_cn"));
            check("B4 accepts only the official self-query link", selfSession.Region == CommunityRegion.China && selfSession.SafeUri.Query.Length == 0);
            var selfUser = await selfQuery.GetUserInfoAsync();
            var query = await selfQuery.FetchAllAsync(CommunityQueryType.GenshinPrimogem, size: 2);
            check("B4 self-query reads user identity and paginates", selfUser.Uid == 100000001 && query.Items.Count == 3 && query.AddedTotal == 150 && query.ConsumedTotal == -20);
            try
            {
                await selfQuery.FetchAllAsync(CommunityQueryType.GenshinPrimogem, maxPages: 1, size: 2);
                check("B4 self-query enforces the pagination safety limit", false);
            }
            catch (InvalidDataException) { check("B4 self-query enforces the pagination safety limit", true); }
            try
            {
                selfQuery.Initialize("https://attacker.invalid/event/user-game-search/hk4e/index.html?authkey=x", new GameBizParts("hk4e_cn"));
                check("B4 rejects a forged self-query link", false);
            }
            catch (InvalidDataException) { check("B4 rejects a forged self-query link", true); }
            using var rateLimitClient = new HttpClient(new RateLimitHandler());
            var rateLimitedQuery = new CommunitySelfQueryService(rateLimitClient);
            rateLimitedQuery.Initialize("https://webstatic.mihoyo.com/event/user-game-search/hk4e/index.html?authkey=rate-limit", new GameBizParts("hk4e_cn"));
            try { await rateLimitedQuery.GetUserInfoAsync(); check("B4 surfaces self-query rate limiting", false); }
            catch (CommunityRateLimitException) { check("B4 surfaces self-query rate limiting", true); }

            var archive = new GachaArchiveService(Path.Combine(root, "gacha.json"));
            var gacha = new CommunityGachaSyncService(reloaded);
            check("B4 imports community gacha for the selected role", gacha.MergeRows(archive, zzzRole, new[]
            {
                new JObject { ["id"] = "901", ["uid"] = zzzRole.Uid, ["gacha_type"] = "1", ["rank_type"] = "4", ["time"] = "2026-09-20 12:00:00", ["name"] = "代理人" }
            }) == 1);
            var zzzRole2 = zzzRole with { Uid = "130000002" };
            check("B4 keeps community gacha records separated by role", gacha.MergeRows(archive, zzzRole2, new[]
            {
                new JObject { ["id"] = "902", ["uid"] = zzzRole2.Uid, ["gacha_type"] = "1", ["rank_type"] = "5", ["time"] = "2026-09-20 12:01:00", ["name"] = "限定代理人" }
            }) == 1 && archive.Read().Select(x => x.Uid).Distinct().Count() == 2);
            try
            {
                gacha.MergeRows(archive, zzzRole, new[]
                {
                    new JObject { ["id"] = "903", ["uid"] = zzzRole2.Uid, ["gacha_type"] = "1", ["rank_type"] = "4", ["time"] = "2026-09-20 12:02:00" }
                });
                check("B4 rejects gacha records from another role", false);
            }
            catch (InvalidDataException) { check("B4 rejects gacha records from another role", true); }

            using var ticketClient = new HttpClient(new TicketHandler());
            var ticketService = new GameAuthTicketService(ticketClient);
            var ticket = await ticketService.CreateAsync(new GameBizParts("genshin_cn"), new GameAuthCredential("stoken-fixture", "mid-fixture"));
            check("B4 creates a short-lived game auth ticket", ticket.Ticket == "ticket-fixture" && ticketService.TryGetLaunchArgument("genshin_cn", DateTimeOffset.UtcNow)?.Contains("ticket-fixture", StringComparison.Ordinal) == true);
            try { new GameAuthTicket("genshin_cn", "expired", DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddMinutes(-1)).BuildLaunchArgument(DateTimeOffset.UtcNow); check("B4 refuses expired game tickets", false); }
            catch (InvalidOperationException) { check("B4 refuses expired game tickets", true); }
            ticketService.Cancel();
            check("B4 cancellation clears the launch ticket", ticketService.Current == null && ticketService.TryGetLaunchArgument("genshin_cn", DateTimeOffset.UtcNow) == null);

            var launchArgument = new GameAuthTicket("genshin_cn", "safe-ticket", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5)).BuildLaunchArgument(DateTimeOffset.UtcNow);
            check("B4 ticket output is a launch argument and not a URL", launchArgument == "login_auth_ticket=safe-ticket" && !launchArgument.Contains("http", StringComparison.OrdinalIgnoreCase));
            string logArguments = GameLaunchService.RedactSensitiveArguments("-screen-width 1920 login_auth_ticket=safe-ticket authkey=secret");
            check("B4 redacts ticket and authkey values from launch logs", !logArguments.Contains("safe-ticket", StringComparison.Ordinal) && !logArguments.Contains("secret", StringComparison.Ordinal) && logArguments.Contains("<redacted>", StringComparison.Ordinal));
            check("B4 exposes distinct page routes instead of a reserved card", LauncherFeatureCatalog.All.Where(x => x.Id is "community" or "daily" or "genshin-battle" or "rail-battle" or "zzz-battle" or "monthly" or "self-query").All(x => x.IsAvailable));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    private sealed class B4Handler : HttpMessageHandler
    {
        public bool FailRecordRequests { get; set; }
        public TaskCompletionSource<bool>? BlockRecord { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (BlockRecord != null && url.Contains("spiralAbyss", StringComparison.Ordinal))
            {
                BlockRecord.TrySetResult(true);
                return WaitForCancellationAsync(cancellationToken);
            }
            if (url.Contains("getUserFullInfo", StringComparison.Ordinal))
                return Task.FromResult(Json("{\"retcode\":0,\"data\":{\"user\":{\"uid\":\"9001\",\"nickname\":\"测试账号\"}}}"));
            if (url.Contains("getUserGameRolesByCookie", StringComparison.Ordinal))
                return Task.FromResult(Json("{\"retcode\":0,\"data\":{\"list\":[{\"game_biz\":\"hk4e_cn\",\"game_uid\":\"100000001\",\"region\":\"cn_gf01\",\"nickname\":\"原神一号\",\"level\":60,\"region_name\":\"天空岛\"},{\"game_biz\":\"hk4e_cn\",\"game_uid\":\"100000002\",\"region\":\"cn_gf02\",\"nickname\":\"原神二号\",\"level\":55,\"region_name\":\"世界树\"}]}}"));
            if (FailRecordRequests && (url.Contains("spiralAbyss", StringComparison.Ordinal) || url.Contains("dailyNote", StringComparison.Ordinal)))
                return Task.FromException<HttpResponseMessage>(new HttpRequestException("offline fixture"));
            if (url.Contains("dailyNote", StringComparison.Ordinal))
                return Task.FromResult(Json("{\"retcode\":0,\"data\":{\"current_resin\":120,\"max_resin\":160,\"resin_recovery_time\":3600,\"finished_task_num\":3,\"total_task_num\":4,\"expeditions\":[{\"status\":1},{\"status\":0}]}}"));
            if (url.Contains("spiralAbyss", StringComparison.Ordinal))
            {
                string uid = url.Contains("100000002", StringComparison.Ordinal) ? "100000002" : "100000001";
                return Task.FromResult(Json($"{{\"retcode\":0,\"data\":{{\"list\":[{{\"id\":\"42\",\"uid\":\"{uid}\",\"schedule_id\":\"42\",\"score\":\"36\"}}]}}}}"));
            }
            if (url.Contains("GetUserInfo", StringComparison.Ordinal) && url.Contains("hk4e_self_help_query", StringComparison.Ordinal))
                return Task.FromResult(Json("{\"retcode\":0,\"data\":{\"uid\":\"100000001\",\"nickname\":\"查询账号\",\"region\":\"cn_gf01\"}}"));
            if (url.Contains("GetPrimogemLog", StringComparison.Ordinal))
            {
                bool first = !url.Contains("end_id=2", StringComparison.Ordinal);
                return Task.FromResult(first
                    ? Json("{\"retcode\":0,\"data\":{\"list\":[{\"id\":\"3\",\"add_num\":\"100\",\"reason\":\"活动\"},{\"id\":\"2\",\"add_num\":\"50\",\"reason\":\"任务\"}]}}")
                    : Json("{\"retcode\":0,\"data\":{\"list\":[{\"id\":\"1\",\"add_num\":\"-20\",\"reason\":\"兑换\"}]}}"));
            }
            return Task.FromResult(Json("{\"retcode\":0,\"data\":{}}"));
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        private static async Task<HttpResponseMessage> WaitForCancellationAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Cancellation fixture must never return a response.");
        }
    }

    private sealed class TicketHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(request.RequestUri?.AbsoluteUri.Contains("ma-cn-session", StringComparison.Ordinal) == true
                ? Json("{\"retcode\":0,\"data\":{\"user_info\":{\"aid\":\"9001\"}}}")
                : Json("{\"retcode\":0,\"data\":{\"ticket\":\"ticket-fixture\"}}"));

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    private sealed class RateLimitHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
    }
}
