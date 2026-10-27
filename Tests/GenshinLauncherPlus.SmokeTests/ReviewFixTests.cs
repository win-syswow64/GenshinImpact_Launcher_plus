using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.Community;
using GenShin_Launcher_Plus.Service.Shell;
using Newtonsoft.Json;

internal static class ReviewFixTests
{
    public static async Task RunAsync(Action<string, bool> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "glp-review-fix-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "MixedCaseGame");
            var a = new GameInstallCoordinator();
            var b = new GameInstallCoordinator();
            var identity = new GameInstallIdentity("genshin_cn", path, null, null, GameDownloadMode.Chunk, Array.Empty<string>());
            using (var first = await a.AcquireAsync(identity))
            {
                var probeStart = new System.Diagnostics.ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden };
                probeStart.ArgumentList.Add(typeof(ReviewFixTests).Assembly.Location);
                probeStart.ArgumentList.Add("--review-lock-probe");
                probeStart.ArgumentList.Add(path.ToUpperInvariant());
                using var probe = System.Diagnostics.Process.Start(probeStart)!;
                using var probeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await probe.WaitForExitAsync(probeDeadline.Token);
                check("C01 actual second process cannot acquire case alias", probe.ExitCode == 0);
                using var deadline = new CancellationTokenSource(300);
                try
                {
                    using var second = await b.AcquireAsync(identity with { InstallPath = path.ToUpperInvariant() }, deadline.Token);
                    check("C01 mixed case path shares ownership", false);
                }
                catch (OperationCanceledException) { check("C01 mixed case path shares ownership", true); }
            }
            using (var deadline = new CancellationTokenSource(2000))
            using (var released = await b.AcquireAsync(identity with { InstallPath = path.ToUpperInvariant() }, deadline.Token))
                check("C01 cancelled waiter does not leak ownership", released != null);

            var ownerStart = new System.Diagnostics.ProcessStartInfo("dotnet") {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
            };
            ownerStart.ArgumentList.Add(typeof(ReviewFixTests).Assembly.Location);
            ownerStart.ArgumentList.Add("--review-lock-owner");
            ownerStart.ArgumentList.Add(path);
            using (var owner = System.Diagnostics.Process.Start(ownerStart)!)
            {
                try
                {
                    using var startupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    check("Review child owns install lock", await owner.StandardOutput.ReadLineAsync(startupDeadline.Token) == "acquired");
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var waiting = b.AcquireAsync(identity, deadline.Token);
                    check("Review live owner excludes waiting installer", !waiting.IsCompleted);
                    owner.Kill();
                    await owner.WaitForExitAsync(startupDeadline.Token);
                    try
                    {
                        using var recovered = await waiting;
                        check("Review installer recovers lock after owner termination", true);
                    }
                    catch (OperationCanceledException) { check("Review installer recovers lock after owner termination", false); }
                }
                finally { if (!owner.HasExited) { owner.Kill(); await owner.WaitForExitAsync(); } }
            }

            var duplicateArchive = """
                {"info":{"version":"v4.2"},"hk4e":[
                  {"uid":"123","timezone":8,"list":[{"id":"1","time":"2026-01-01 12:00:00","gacha_type":"301","rank_type":"3"}]},
                  {"uid":"123","timezone":9,"list":[{"id":"1","time":"2026-01-01 12:00:00","gacha_type":"301","rank_type":"3"}]}
                ]}
                """;
            try
            {
                GenShin_Launcher_Plus.Service.Library.GachaArchiveService.Parse(duplicateArchive);
                check("Review conflicting duplicate timezones are rejected", false);
            }
            catch (InvalidDataException) { check("Review conflicting duplicate timezones are rejected", true); }
            var identicalArchive = duplicateArchive.Replace("\"timezone\":9", "\"timezone\":8", StringComparison.Ordinal);
            var archivePath = Path.Combine(root, "gacha.json");
            var archiveService = new GenShin_Launcher_Plus.Service.Library.GachaArchiveService(archivePath);
            check("Review identical duplicate records still import once", archiveService.Import(identicalArchive) == 1);
            var savedArchive = File.ReadAllText(archivePath);
            try { archiveService.Import(duplicateArchive); }
            catch (InvalidDataException) { }
            check("Review rejected timezone conflict preserves saved archive", File.ReadAllText(archivePath) == savedArchive);

            using var handler = new LoginHandler();
            using var client = new HttpClient(handler);
            var accountsRoot = Path.Combine(root, "accounts");
            var auth = new CommunityAuthService(client, accountsRoot);
            var session = auth.BeginLogin(CommunityRegion.China);
            handler.Block = true;
            var pending = auth.CompleteLoginAsync(session.Id, "ltuid=42; ltoken=fake");
            await handler.Entered.Task;
            auth.CancelLogin(session.Id);
            handler.Release.SetResult(true);
            try { await pending; check("C05 late login rejects cancelled session", false); }
            catch (OperationCanceledException) { check("C05 late login rejects cancelled session", true); }
            check("C05 cancelled credentials never persisted", auth.GetAccounts().Count == 0 && !File.Exists(Path.Combine(accountsRoot, "accounts.json")));
            handler.Block = false;
            var china = await auth.CompleteLoginAsync(auth.BeginLogin(CommunityRegion.China).Id, "ltuid=42; ltoken=china");
            var global = await auth.CompleteLoginAsync(auth.BeginLogin(CommunityRegion.Global).Id, "ltuid=42; ltoken=global");
            check("C06 same numeric ID remains region scoped", china.Id != global.Id && auth.GetAccounts().Count == 2);
            var reloaded = new CommunityAuthService(client, accountsRoot);
            check("C06 regional identities survive restart", reloaded.GetAccounts().Count == 2);
            try
            {
                await reloaded.GetJsonAsync(china.Id, new Uri("https://bbs-api-os.hoyolab.com/user/wapi/getUserFullInfo"), CommunityRegion.Global);
                check("C06 rejects cross-region credential use", false);
            }
            catch (InvalidOperationException) { check("C06 rejects cross-region credential use", true); }
            reloaded.RemoveAccount(china.Id);
            check("C06 remove does not erase other region", reloaded.GetAccounts().Single().Id == global.Id);
            // Simulate a v1 numeric account ID and preserve its encrypted payload.
            var json = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine(accountsRoot, "accounts.json")));
            json["version"] = 1;
            json["accounts"]![0]!["id"] = "42";
            File.WriteAllText(Path.Combine(accountsRoot, "accounts.json"), json.ToString());
            check("C06 legacy account receives regional key", new CommunityAuthService(client, accountsRoot).GetAccounts().Single().Id == global.Id);

            var source = Path.Combine(root, "old");
            var target = Path.Combine(root, "new");
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "records.json"), "old");
            var pointer = Path.Combine(root, "pointer.json");
            var journal = Path.Combine(root, "migration.json");
            UserDataLocation.WritePointer(pointer, source);
            var migration = new UserDataMigrationService(pointer, journal);
            migration.Schedule(source, target);
            UserDataLocation.TryReadPointer(pointer, out var before, out _);
            check("C02 live scheduling preserves root and data", before == source && !Directory.Exists(target) && File.Exists(journal + ".pending"));
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "records.json"), "old");
            UserDataLocation.WritePointer(pointer, target);
            File.WriteAllText(journal, JsonConvert.SerializeObject(new UserDataMigrationJournal(UserDataMigrationPhase.Staging, source, target, target + ".migrating", DateTimeOffset.Now)));
            var result = migration.Recover();
            UserDataLocation.TryReadPointer(pointer, out var actual, out _);
            check("C03 interrupted committed pointer completes recovery", result?.Success == true && !result.RolledBack && actual == target);
            check("C03 recovery is idempotent", migration.Recover() == null);
            UserDataLocation.WritePointer(pointer, source);
            File.WriteAllText(journal, JsonConvert.SerializeObject(new UserDataMigrationJournal(UserDataMigrationPhase.Staging, source, target, target + ".migrating", DateTimeOffset.Now)));
            check("C03 precommit interruption rolls back", migration.Recover()?.RolledBack == true);

            var configRoot = Path.Combine(root, "migration-bootstrap");
            var bootSource = Path.Combine(root, "boot-old");
            var bootTarget = Path.Combine(root, "boot-new");
            Directory.CreateDirectory(bootSource);
            File.WriteAllText(Path.Combine(bootSource, "records.json"), "before");
            var bootPointer = Path.Combine(configRoot, UserDataLocation.PointerFileName);
            var bootJournal = Path.Combine(configRoot, "UserDataMigration.journal.json");
            using (var liveReader = UserDataMigrationService.PrepareProcessDataAccess(configRoot))
            {
                UserDataLocation.WritePointer(bootPointer, bootSource);
                new UserDataMigrationService(bootPointer, bootJournal).Schedule(bootSource, bootTarget);
                using var otherReader = UserDataMigrationService.PrepareProcessDataAccess(configRoot);
                UserDataLocation.TryReadPointer(bootPointer, out var stillOld, out _);
                check("C02 active readers defer scheduled migration", stillOld == bootSource && !Directory.Exists(bootTarget));
                File.WriteAllText(Path.Combine(bootSource, "records.json"), "after");
            }
            using (var restarted = UserDataMigrationService.PrepareProcessDataAccess(configRoot))
            {
                UserDataLocation.TryReadPointer(bootPointer, out var nowNew, out _);
                check("C02 restart migrates latest writes before services load", nowNew == bootTarget && File.ReadAllText(Path.Combine(bootTarget, "records.json")) == "after");
            }
            // Simulate a crash after pointer commit, before the pending request
            // was removed. Bootstrap must not retry into a populated target.
            File.WriteAllText(bootJournal + ".pending", JsonConvert.SerializeObject(new { Source = bootSource, Target = bootTarget, RemoveSource = false }));
            File.WriteAllText(bootJournal, JsonConvert.SerializeObject(new UserDataMigrationJournal(UserDataMigrationPhase.Staging, bootSource, bootTarget, bootTarget + ".migrating", DateTimeOffset.Now)));
            using (var recovered = UserDataMigrationService.PrepareProcessDataAccess(configRoot))
                check("C03 bootstrap clears a committed pending migration", !File.Exists(bootJournal + ".pending"));

            // Exercise the production process handoff without contacting a server:
            // an unknown game is rejected by the child before metadata downloads.
            var data = new DataModel(Path.Combine(root, "Setting.ini"));
            var service = new GameInstallService(new LauncherSession(data), new GameInstallCoordinator(), useWorker: true);
            using var workerDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await service.InstallGameAsync("invalid_cn", Path.Combine(root, "invalid-game"), workerDeadline.Token);
            check("C07 launches an actual separate installer process", service.LastWorkerProcessId is int pid && pid != Environment.ProcessId);
            check("C07 child failure reaches parent explicitly", service.State == GameInstallState.Error && !string.IsNullOrWhiteSpace(service.ErrorText));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private sealed class LoginHandler : HttpMessageHandler
    {
        public bool Block;
        public TaskCompletionSource<bool> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Block) { Entered.TrySetResult(true); await Release.Task.WaitAsync(ct); }
            return new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent("{\"retcode\":0,\"data\":{\"user\":{\"uid\":\"42\",\"nickname\":\"fixture\"}}}")
            };
        }
    }
}
