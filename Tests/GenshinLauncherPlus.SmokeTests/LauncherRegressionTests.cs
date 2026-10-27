using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.ViewModels;
using Newtonsoft.Json.Linq;

internal static class LauncherRegressionTests
{
    public static async Task RunAsync(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "glp-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var data = new DataModel(Path.Combine(root, "settings.ini"));
            foreach (bool worker in new[] { false, true })
            foreach (var state in new[] { GameInstallState.Error, GameInstallState.Paused })
            {
                var installer = new GameInstallService(new LauncherSession(data), new GameInstallCoordinator(), useWorker: worker);
                var cancelledPath = Path.Combine(root, $"cancel-{worker}-{state}");
                Directory.CreateDirectory(Path.Combine(cancelledPath, ".glp-package-cache"));
                File.WriteAllText(Path.Combine(cancelledPath, ".glp-package-cache", "download.zip.part"), "partial");
                File.WriteAllText(Path.Combine(cancelledPath, "installed.exe"), "installed");
                typeof(GameInstallService).GetMethod("BeginOperation", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(installer, new object[] { GameInstallOperation.Install, "genshin_cn", cancelledPath });
                installer.State = state;
                installer.ErrorText = "insufficient disk space";
                if (worker) await installer.ControlWorkerAsync("stop");
                else installer.Stop();
                check($"Cancel inactive task ({worker}/{state}) releases the visible task", installer.State == GameInstallState.Stopped && !installer.IsTaskVisible && !installer.CanContinue && installer.ErrorText == "");
                check($"Cancel inactive task ({worker}/{state}) removes cache and keeps installed files", !Directory.Exists(Path.Combine(cancelledPath, ".glp-package-cache")) && File.ReadAllText(Path.Combine(cancelledPath, "installed.exe")) == "installed");
            }
            var cleanupPath = Path.Combine(root, "cleanup");
            Directory.CreateDirectory(Path.Combine(cleanupPath, "data"));
            foreach (var cache in new[] { "chunk", "ldiff", ".glp-singlefile-cache", ".glp-package-cache" })
            {
                Directory.CreateDirectory(Path.Combine(cleanupPath, cache, "nested"));
                File.WriteAllText(Path.Combine(cleanupPath, cache, "nested", "cached"), "cache");
            }
            var intermediates = new[] { "data/file_tmp", "data/file.0123456789abcdef0123456789abcdef.extract", "data/file.0123456789abcdef0123456789abcdef.patch", ".glp-predownload.json", "data/file.part", "data/file.part.json", "data/orphan.part.json" };
            foreach (var file in intermediates) File.WriteAllText(Path.Combine(cleanupPath, file), "partial");
            File.WriteAllText(Path.Combine(cleanupPath, "data/file.part.json"), "{\"url\":\"https://example.com/file\",\"expectedLength\":10}");
            File.WriteAllText(Path.Combine(cleanupPath, "data/orphan.part.json"), "{\"Url\":\"https://example.com/file\",\"ExpectedLength\":10}");
            File.WriteAllText(Path.Combine(cleanupPath, "data/keep.part"), "user file");
            File.WriteAllText(Path.Combine(cleanupPath, "data/keep.part.json"), "{}");
            File.WriteAllText(Path.Combine(cleanupPath, "config.ini"), "installed config");
            check("Cancellation cleanup handles all intermediate formats without errors", CancelledDownloadCleanup.Clean(cleanupPath).Count == 0);
            check("Cancellation cleanup removes chunks, patches and partial files", intermediates.All(x => !File.Exists(Path.Combine(cleanupPath, x))) && !Directory.Exists(Path.Combine(cleanupPath, "chunk")) && !Directory.Exists(Path.Combine(cleanupPath, "ldiff")));
            check("Cancellation cleanup preserves installed configuration and unrelated files", File.Exists(Path.Combine(cleanupPath, "config.ini")) && File.Exists(Path.Combine(cleanupPath, "data/keep.part")) && File.Exists(Path.Combine(cleanupPath, "data/keep.part.json")));
            var coordinator = new GameInstallCoordinator();
            var identity = new GameInstallIdentity("genshin_cn", Path.Combine(root, "task"), null, null, GameDownloadMode.Chunk, Array.Empty<string>());
            var lease = await coordinator.AcquireAsync(identity);
            check("Active task records cannot be deleted", !coordinator.RemoveFinishedTask(lease.TaskId));
            Directory.CreateDirectory(identity.InstallPath);
            File.WriteAllText(Path.Combine(identity.InstallPath, "locked_tmp"), "in progress");
            check("Cleanup cannot race an active writer", coordinator.CleanupCancelledFiles(identity.InstallPath).Count > 0 && File.Exists(Path.Combine(identity.InstallPath, "locked_tmp")));
            lease.SetState(CoordinatedTaskState.Failed, "insufficient disk space");
            lease.Dispose();
            check("Failed task without a controller can be cancelled", (await coordinator.ControlAsync(lease.TaskId, "stop")).Success && coordinator.Tasks.Single().State == CoordinatedTaskState.Cancelled);
            check("Cancelled records can be removed without deleting files", coordinator.RemoveFinishedTask(lease.TaskId) && coordinator.Tasks.Count == 0);
            data.ActiveGameBiz = "genshin_cn";
            data.Width = "1920"; data.Height = "1080"; data.FullSize = 1; data.IsPopup = true;
            data.ActiveGameBiz = "starrail_cn";
            check("Display options are scoped to the selected game", data.Width == "1600" && data.Height == "900" && !data.IsPopup);
            data.Width = "1280"; data.Height = "720"; data.FullSize = 0;
            data.ActiveGameBiz = "genshin_cn";
            check("Returning to a game restores its display options", data.Width == "1920" && data.Height == "1080" && data.FullSize == 1 && data.IsPopup);
            data.ActiveGameBiz = "genshin_global";
            check("Display options do not leak between servers", data.Width == "1600" && !data.IsPopup);
            data.SaveDataToFile();
            var reloaded = new DataModel(Path.Combine(root, "settings.ini"));
            check("Scoped display options survive reload", reloaded.GetLaunchWidth("genshin_cn") == "1920" && reloaded.GetLaunchHeight("starrail_cn") == "720");
            foreach (string biz in new[] { "genshin_cn", "genshin_global", "starrail_cn", "starrail_global", "zzz_cn" })
                check("Unconfigured exact path is empty: " + biz, data.GetExactGamePath(biz) == string.Empty);
            foreach (string? path in new[] { null, "", " ", Path.Combine(root, "missing") })
            {
                check("Missing path has no local version: " + (path ?? "null"),
                    await GameStateService.GetLocalVersionAsync("genshin_cn", path) == null);
                var state = GameStateService.DetectLocalGameState("genshin_cn", path);
                check("Missing path is immediately not installed: " + (path ?? "null"),
                    !state.IsInstalled && state.State == GameState.NotInstalled);
            }
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            bool cancelledCorrectly = false;
            try { await GameStateService.GetLocalVersionAsync("genshin_cn", null, cancelled.Token); }
            catch (OperationCanceledException) { cancelledCorrectly = true; }
            check("Missing path still honors cancellation", cancelledCorrectly);
            string installedPath = Path.Combine(root, "installed");
            Directory.CreateDirectory(installedPath);
            File.WriteAllText(Path.Combine(installedPath, GameProfiles.FindById("starrail")!.GetExeName(new GameBiz("starrail_cn"))), "");
            File.WriteAllText(Path.Combine(installedPath, "config.ini"), "[General]\ngame_version=4.6.0\n");
            var installedState = GameStateService.DetectLocalGameState("starrail_cn", installedPath);
            check("Installed client is ready before any network request", installedState.IsInstalled &&
                installedState.State == GameState.Ready && installedState.LocalVersion == new Version("4.6.0"));
            var launch = new GameLaunchService(new LauncherSession(data)).BuildRequest(new GameBiz("starrail_cn"), installedPath, null, out var launchError);
            check("Launch request reads target game options instead of active game", launchError == null && launch != null &&
                launch.Arguments.Contains("-screen-width 1280", StringComparison.Ordinal) && launch.Arguments.Contains("-screen-height 720", StringComparison.Ordinal));

            var archive = new GachaArchiveService(Path.Combine(root, "gacha.json"));
            GachaRow Row(string game, string id, string pool) => new(game, "10001", 8, new JObject
            { ["id"] = id, ["uid"] = "10001", ["time"] = "2026-09-20 10:00:00",
                ["gacha_type"] = pool, ["rank_type"] = "4", ["name"] = "测试物品" });
            archive.Merge(new[] { Row("hk4e", "1", "301"), Row("hk4e", "2", "400"),
                Row("hk4e", "3", "302"), Row("hk4e", "4", "200"), Row("hk4e", "5", "100"),
                Row("hkrpg", "1", "11"), Row("hkrpg", "2", "12"), Row("nap", "1", "2") });
            foreach (var (biz, game, count) in new[] { ("genshin_cn", "hk4e", 5), ("starrail_cn", "hkrpg", 2), ("zzz_cn", "nap", 1) })
            {
                var vm = new LibraryPageViewModel(new GameBiz(biz), "测试", "", archive,
                    new PlayTimeService(Path.Combine(root, "time")), new GachaMetadataService(Path.Combine(root, "metadata.json")));
                await vm.LoadAsync();
                check("Library isolates current game: " + biz, vm.Records.Count == count && vm.Records.All(x => x.Game == game));
                check("Library statistics isolate current game: " + biz, vm.Statistics.All(x => x.Statistics.Game == game));
                foreach (var pool in vm.Pools.Where(x => !x.IsAll))
                {
                    vm.SelectedPool = pool;
                    check("Library filters records and statistics: " + biz + "/" + pool.Id,
                        vm.Records.Count > 0 && vm.Records.All(x => x.Pool == pool.Id) && vm.Statistics.All(x => x.Statistics.Pool == pool.Id));
                }
                if (game == "hk4e")
                {
                    vm.SelectedPool = vm.Pools.Single(x => x.Id == "301");
                    check("Character wishes share 301/400 history", vm.Records.Count == 2);
                    await vm.LoadAsync();
                    check("Library refresh preserves selected pool", vm.SelectedPool?.Id == "301" && vm.Records.Count == 2);
                }
            }
            foreach (var (pool, name) in new[] { ("100", "新手祈愿"), ("200", "常驻祈愿"),
                ("301", "角色活动祈愿"), ("400", "角色活动祈愿"), ("302", "武器活动祈愿"), ("500", "集录祈愿") })
                check("Genshin pool display name: " + pool, GachaPlusNames.PoolName("hk4e", pool) == name);
            check("Library viewing does not modify other archives", archive.Read().Count == 8);
        }
        finally { Directory.Delete(root, true); }
    }
}
