using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Shell;
using GenShin_Launcher_Plus.ViewModels;
using Newtonsoft.Json;

internal static class B7Tests
{
    private sealed class MemoryProtocolRegistry : IProtocolRegistry
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
        public int DeleteCount { get; private set; }

        public string? GetValue(string relativeKey, string name)
            => _values.TryGetValue(relativeKey + "|" + name, out string? value) ? value : null;

        public void SetValue(string relativeKey, string name, string value)
            => _values[relativeKey + "|" + name] = value;

        public void DeleteTree()
        {
            DeleteCount++;
            _values.Clear();
        }

        public IReadOnlyDictionary<string, string> Values => _values;
    }

    private sealed class FakeBackgroundSource : IBackgroundSource
    {
        public List<string> Cached { get; } = new();
        public IReadOnlyList<BackgroundGalleryEntry> Entries { get; set; } = Array.Empty<BackgroundGalleryEntry>();

        public Task<IReadOnlyList<BackgroundGalleryEntry>> LoadAsync(GameProfile profile, string gameBiz, CancellationToken ct)
            => Task.FromResult(Entries);

        public Task<string?> CacheAsync(string url, string gameId, CancellationToken ct)
        {
            Cached.Add(url);
            return Task.FromResult<string?>(Path.Combine(Path.GetTempPath(), "glp-b7-" + Math.Abs(url.GetHashCode()) + ".jpg"));
        }

        public Task<string?> PrepareVideoAsync(string cachedPath, string gameId, string? sourceUrl, CancellationToken ct)
            => Task.FromResult<string?>(cachedPath);
    }

    private sealed class FakePresenter : IBackgroundPresenter
    {
        public List<string> Calls { get; } = new();
        public BackgroundPlaybackState Playback { get; } = new();
        public void ApplyImage(string? path)
        {
            Calls.Add("image:" + path);
            Playback.DetachVideo();
        }

        public void ApplyVideo(string videoPath, string? overlayImagePath, string? fallbackImagePath)
        {
            Calls.Add("video:" + videoPath);
            Playback.AttachVideo(videoPath);
        }
        public void ApplyResource(string uriString) => Calls.Add("resource:" + uriString);
        public void ApplyAudioState() => Calls.Add("audio");
        public void SetPaused(bool paused) => Calls.Add("paused:" + paused);
        public void ReportFailure(string message) => Calls.Add("failure:" + message);
    }

    private sealed class FakePreferences : IShellPreferences
    {
        public bool ShowTrayIcon { get; set; } = true;
        public int CloseBehavior { get; set; } = 1;
        public bool TrayNotifications { get; set; } = true;
        public string DataRoot { get; set; } = "";
        public string BaseDirectory { get; set; } = "";
        public string? AccentColor { get; set; }
        public List<string> Applied { get; } = new();
        public void ApplyTray() => Applied.Add("tray");
        public void ApplyAccent(string hex) { Applied.Add("accent:" + hex); AccentColor = hex; }
    }

    public static async Task RunAsync(Action<string, bool> check)
    {
        await RunUserDataChecksAsync(check);
        RunCacheChecks(check);
        await RunProtocolChecksAsync(check);
        RunCloseBehaviorChecks(check);
        RunToolboxChecks(check);
        RunSettingCatalogChecks(check);
        RunStartupHealthChecks(check);
        RunBackgroundChecks(check);
        await RunGalleryChecksAsync(check);
    }

    private static async Task RunUserDataChecksAsync(Action<string, bool> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "glp-b7-data-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string pointer = Path.Combine(root, "UserDataLocation.json");
            string fallback = Path.Combine(root, "default");
            string moved = Path.Combine(root, "moved");

            check("B7 uses the default root without a pointer",
                UserDataLocation.PathsEqual(UserDataLocation.Resolve(fallback, pointer, out _), fallback));

            UserDataLocation.WritePointer(pointer, moved);
            check("B7 follows a valid pointer",
                UserDataLocation.PathsEqual(UserDataLocation.Resolve(fallback, pointer, out _), moved)
                && UserDataLocation.TryReadPointer(pointer, out string? read, out _)
                && UserDataLocation.PathsEqual(read, moved));

            File.WriteAllText(pointer, "{\"root\":\"relative\\not-allowed\"}");
            string resolved = UserDataLocation.Resolve(fallback, pointer, out string? warning);
            check("B7 rejects an invalid pointer and keeps the default root",
                UserDataLocation.PathsEqual(resolved, fallback) && warning is not null);

            File.WriteAllText(pointer, "{not json");
            UserDataLocation.Resolve(fallback, pointer, out string? brokenWarning);
            check("B7 survives a corrupt pointer file", brokenWarning is not null);

            check("B7 rejects a non-absolute data root",
                UserDataLocation.Normalize("relative\\path") is null && UserDataLocation.Normalize(null) is null);

            UserDataLocation.ClearPointer(pointer);
            check("B7 clears the pointer", !File.Exists(pointer));
        }
        finally
        {
            TryDelete(root);
        }

        // Migration plan rules
        string source = Path.Combine(Path.GetTempPath(), "glp-b7-src");
        string target = Path.Combine(Path.GetTempPath(), "glp-b7-dst");
        check("B7 refuses to migrate onto the current directory",
            !UserDataMigrationService.BuildPlan(source, source, 0, 0, long.MaxValue, false).CanMigrate);
        check("B7 refuses a target inside the source",
            !UserDataMigrationService.BuildPlan(source, Path.Combine(source, "child"), 0, 0, long.MaxValue, false).CanMigrate);
        check("B7 refuses a source inside the target",
            !UserDataMigrationService.BuildPlan(Path.Combine(target, "child"), target, 0, 0, long.MaxValue, false).CanMigrate);
        check("B7 refuses a target that already has content",
            !UserDataMigrationService.BuildPlan(source, target, 0, 0, long.MaxValue, true).CanMigrate);
        check("B7 refuses a target without enough free space",
            !UserDataMigrationService.BuildPlan(source, target, 1000, 1, 1000, false).CanMigrate);
        check("B7 accepts an empty target with enough space",
            UserDataMigrationService.BuildPlan(source, target, 1000, 1, 1000 + UserDataMigrationService.HeadroomBytes, false).CanMigrate);
        check("B7 refuses a relative target",
            !UserDataMigrationService.BuildPlan(source, "relative\\target", 0, 0, long.MaxValue, false).CanMigrate);

        // Real migration with journal, rollback and recovery
        var work = Path.Combine(Path.GetTempPath(), "glp-b7-migrate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            string dataSource = Path.Combine(work, "UserData");
            string dataTarget = Path.Combine(work, "newroot", "UserData");
            string dataPointer = Path.Combine(work, "Config", "UserDataLocation.json");
            string journal = Path.Combine(work, "Config", "migration.journal.json");
            Directory.CreateDirectory(Path.Combine(dataSource, "Library", "PlayTime"));
            File.WriteAllText(Path.Combine(dataSource, "Library", "gacha.json"), new string('g', 100));
            File.WriteAllText(Path.Combine(dataSource, "Library", "PlayTime", "session.json"), new string('s', 50));
            File.WriteAllText(Path.Combine(dataSource, "account_a"), new string('a', 20));

            var service = new UserDataMigrationService(dataPointer, journal, _ => long.MaxValue);
            var plan = service.Plan(dataSource, dataTarget);
            check("B7 plans a migration for the current data",
                plan.CanMigrate && plan.SourceFiles == 3 && plan.SourceBytes == 170);

            var blocked = service.Migrate(dataSource, Path.Combine(dataSource, "inner"));
            check("B7 refuses an invalid migration without touching the data",
                !blocked.Success && !blocked.RolledBack && File.Exists(Path.Combine(dataSource, "Library", "gacha.json")));

            var result = service.Migrate(dataSource, dataTarget);
            check("B7 copies, verifies and switches the pointer",
                result.Success && result.FileCount == 3 && result.BytesCopied == 170
                && File.Exists(Path.Combine(dataTarget, "Library", "gacha.json"))
                && UserDataLocation.TryReadPointer(dataPointer, out string? newRoot, out _)
                && UserDataLocation.PathsEqual(newRoot, dataTarget)
                && !File.Exists(journal));
            check("B7 keeps the original directory as a rollback by default",
                File.Exists(Path.Combine(dataSource, "Library", "gacha.json")));

            UserDataLocation.ClearPointer(dataPointer);
            var removeResult = service.Migrate(dataSource, Path.Combine(work, "second", "UserData"), removeSource: true);
            check("B7 can remove the source only after a successful commit",
                removeResult.Success && !Directory.Exists(dataSource));

            // Failure inside the copy must roll back and leave the pointer alone
            string failingSource = Path.Combine(work, "failing");
            Directory.CreateDirectory(failingSource);
            File.WriteAllText(Path.Combine(failingSource, "kept.json"), "keep");
            var failing = new UserDataMigrationService(
                Path.Combine(work, "Config", "fail.json"),
                Path.Combine(work, "Config", "fail.journal.json"),
                _ => long.MaxValue);
            string lockedTarget = Path.Combine(work, "locked", "UserData");
            Directory.CreateDirectory(lockedTarget);
            File.WriteAllText(Path.Combine(lockedTarget, "existing.json"), "exists");
            var lockedResult = failing.Migrate(failingSource, lockedTarget);
            check("B7 refuses a non-empty target without starting a copy",
                !lockedResult.Success && !lockedResult.RolledBack
                && File.Exists(Path.Combine(failingSource, "kept.json"))
                && File.Exists(Path.Combine(lockedTarget, "existing.json"))
                && !File.Exists(Path.Combine(work, "Config", "fail.json")));
            check("B7 leaves no journal after a refused migration",
                !File.Exists(Path.Combine(work, "Config", "fail.journal.json")));

            // Recovery of an interrupted staging migration
            string staging = Path.Combine(work, "half", "UserData");
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging, "partial.json"), "partial");
            var recovery = new UserDataMigrationService(
                Path.Combine(work, "Config", "recover.json"),
                Path.Combine(work, "Config", "recover.journal.json"),
                _ => long.MaxValue);
            AtomicProbe.WriteJournal(Path.Combine(work, "Config", "recover.journal.json"), UserDataMigrationPhase.Staging, failingSource, Path.Combine(work, "half"), staging);
            var recovered = recovery.Recover();
            check("B7 rolls back an unfinished staging migration",
                recovered is { RolledBack: true } && !Directory.Exists(staging)
                && !File.Exists(Path.Combine(work, "Config", "recover.journal.json")));

            // Recovery of a committed migration whose pointer was lost
            string committedTarget = Path.Combine(work, "committed", "UserData");
            Directory.CreateDirectory(committedTarget);
            string commitPointer = Path.Combine(work, "Config", "commit.json");
            var commit = new UserDataMigrationService(commitPointer, Path.Combine(work, "Config", "commit.journal.json"), _ => long.MaxValue);
            AtomicProbe.WriteJournal(Path.Combine(work, "Config", "commit.journal.json"), UserDataMigrationPhase.Committed, failingSource, committedTarget, "");
            var committed = commit.Recover();
            check("B7 restores the pointer of a committed migration",
                committed is { Success: true }
                && UserDataLocation.TryReadPointer(commitPointer, out string? restored, out _)
                && UserDataLocation.PathsEqual(restored, committedTarget));

            check("B7 reports no recovery work when there is no journal", commit.Recover() is null);
        }
        finally
        {
            TryDelete(work);
        }

        await Task.CompletedTask;
    }

    private static void RunCacheChecks(Action<string, bool> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "glp-b7-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string backgroundFolder = Path.Combine(root, "Config", "Backgrounds", "genshin");
            string videoCache = Path.Combine(backgroundFolder, "VideoCache");
            string apiCache = Path.Combine(root, "Config", "Cache");
            string logFolder = Path.Combine(root, "Logs");
            string library = Path.Combine(root, "UserData", "Library");
            Directory.CreateDirectory(videoCache);
            Directory.CreateDirectory(apiCache);
            Directory.CreateDirectory(logFolder);
            Directory.CreateDirectory(library);

            string currentBackground = Path.Combine(backgroundFolder, "current.jpg");
            File.WriteAllText(currentBackground, new string('c', 200));
            File.WriteAllText(currentBackground + ".meta.json", "{}");
            File.WriteAllText(Path.Combine(videoCache, "current.mp4"), new string('v', 300));
            File.WriteAllText(Path.Combine(videoCache, "current.mp4.json"), "{\"source_path\":\"" + currentBackground.Replace("\\", "\\\\") + "\"}");
            File.WriteAllText(Path.Combine(backgroundFolder, "stale.jpg"), new string('s', 400));
            File.WriteAllText(Path.Combine(apiCache, "manifest.json"), new string('m', 500));
            for (int i = 0; i < 5; i++)
            {
                string log = Path.Combine(logFolder, $"2026-09-2{i}.log");
                File.WriteAllText(log, new string('l', 10));
                File.SetLastWriteTimeUtc(log, DateTime.UtcNow.AddMinutes(-10 + i));
            }
            string oldTemp = Path.Combine(root, "leftover.tmp");
            File.WriteAllText(oldTemp, "temp");
            File.SetLastWriteTimeUtc(oldTemp, DateTime.UtcNow.AddHours(-1));
            string freshTemp = Path.Combine(root, "fresh.tmp");
            File.WriteAllText(freshTemp, "temp");
            string userData = Path.Combine(library, "gacha.json");
            File.WriteAllText(userData, new string('u', 1000));

            bool installActive = true;
            var cleanup = CacheCleanupService.CreateDefault(
                isInstallActive: () => installActive,
                currentBackgroundFiles: () => new string?[] { currentBackground },
                keepLogFiles: () => 2,
                baseDirectory: root);

            var scan = cleanup.Scan();
            var apiRow = scan.First(x => x.Category.Id == "api-cache");
            var backgroundRow = scan.First(x => x.Category.Id == "background-cache");
            var logRow = scan.First(x => x.Category.Id == "logs");
            check("B7 reports cache size and use state",
                apiRow.Bytes == 500 && apiRow.IsInUse && apiRow.StatusText.Contains("正在", StringComparison.Ordinal)
                && backgroundRow.Bytes >= 900 && backgroundRow.FileCount >= 4 && !backgroundRow.IsInUse
                && logRow.FileCount == 5);

            var skipped = cleanup.Clean(new[] { "api-cache" });
            check("B7 skips caches that belong to a running task",
                skipped.DeletedFiles == 0 && File.Exists(Path.Combine(apiCache, "manifest.json"))
                && skipped.Skipped.Any(x => x.Contains("下载", StringComparison.Ordinal)));

            var backgroundClean = cleanup.Clean(new[] { "background-cache" });
            check("B7 keeps the background in use and removes the rest",
                File.Exists(currentBackground) && File.Exists(Path.Combine(videoCache, "current.mp4"))
                && File.Exists(Path.Combine(videoCache, "current.mp4.json"))
                && !File.Exists(Path.Combine(backgroundFolder, "stale.jpg"))
                && backgroundClean.ReclaimedBytes == 400);

            var logClean = cleanup.Clean(new[] { "logs" });
            check("B7 keeps only the newest log files",
                Directory.GetFiles(logFolder).Length == 2 && logClean.DeletedFiles == 3);

            installActive = false;
            var tempClean = cleanup.Clean(new[] { "temp-files" });
            check("B7 removes only old temporary files",
                tempClean.DeletedFiles == 1 && !File.Exists(oldTemp) && File.Exists(freshTemp));

            var userDataCategory = new CacheCategory("user-data", "用户数据", library);
            var guarded = new CacheCleanupService(new[] { userDataCategory }, root).Clean();
            check("B7 protects user data even for a custom category",
                guarded.DeletedFiles == 0 && File.Exists(userData));

            var protectedCategory = new CacheCategory("screenshots", "截图", Path.Combine(root, "UserData", "Screenshots"));
            Directory.CreateDirectory(protectedCategory.Path);
            File.WriteAllText(Path.Combine(protectedCategory.Path, "shot.png"), "png");
            var protectedResult = new CacheCleanupService(new[] { protectedCategory }, root).Clean();
            check("B7 protects user screenshots",
                protectedResult.DeletedFiles == 0 && File.Exists(Path.Combine(protectedCategory.Path, "shot.png")));

            check("B7 formats sizes for the UI",
                CacheCleanupResult.FormatSize(512) == "512 B"
                && CacheCleanupResult.FormatSize(2048) == "2.0 KB"
                && CacheCleanupResult.FormatSize(5L * 1024 * 1024) == "5.0 MB");
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task RunProtocolChecksAsync(Action<string, bool> check)
    {
        var destinations = LauncherFeatureCatalog.All
            .Where(x => x.Destination is not null)
            .Select(x => x.Destination!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var start = ShellActionParser.Parse("genshinlauncherplus://startgame/genshin_cn?install_path=C%3A%5CGames%5Fcn", destinations);
        check("B7 parses a start-game link",
            start.Accepted && start.Action is { Kind: ShellActionKind.StartGame, GameBiz: "genshin_cn" }
            && start.Action.InstallPath == @"C:\Games_cn");

        var time = ShellActionParser.Parse("genshinlauncherplus://time/genshin_global?pid=4321", destinations);
        check("B7 parses a playtime link",
            time.Accepted && time.Action is { Kind: ShellActionKind.TrackPlaytime, ProcessId: 4321 });

        var open = ShellActionParser.Parse("genshinlauncherplus://open/tray", destinations);
        check("B7 parses a route link", open.Accepted && open.Action is { Kind: ShellActionKind.OpenFeature, Destination: "tray" });

        check("B7 rejects foreign schemes and hosts",
            !ShellActionParser.Parse("https://example.com/startgame/genshin_cn", destinations).Accepted
            && !ShellActionParser.Parse("genshinlauncherplus://delete/everything", destinations).Accepted);
        check("B7 rejects unknown games, routes and parameters",
            !ShellActionParser.Parse("genshinlauncherplus://startgame/unknown_cn", destinations).Accepted
            && !ShellActionParser.Parse("genshinlauncherplus://open/not-a-route", destinations).Accepted
            && !ShellActionParser.Parse("genshinlauncherplus://startgame/genshin_cn?authkey=secret", destinations).Accepted);
        check("B7 rejects invalid payloads",
            !ShellActionParser.Parse("genshinlauncherplus://time/genshin_cn?pid=abc", destinations).Accepted
            && !ShellActionParser.Parse("genshinlauncherplus://startgame/genshin_cn?install_path=relative", destinations).Accepted
            && !ShellActionParser.Parse(null, destinations).Accepted);
        check("B7 refuses an over-long link",
            !ShellActionParser.Parse(ShellActionParser.ProtocolPrefix + "open/" + new string('a', 3000), destinations).Accepted);
        check("B7 samples stay valid",
            ShellActionParser.BuildSamples("genshin_cn").All(x => ShellActionParser.Parse(x, destinations).Accepted));

        // The service refuses to register an executable that is not on disk, so the
        // fixture creates the file it pretends to be registered for. Leftovers from
        // an earlier run are removed first: they would make IsRegistered() report a
        // stale success before anything was registered.
        string protocolRoot = Path.Combine(Path.GetTempPath(), "glp-b7-protocol");
        TryDelete(protocolRoot);
        Directory.CreateDirectory(protocolRoot);
        string executable = Path.Combine(protocolRoot, "GLP.exe");
        File.WriteAllText(executable, "");
        string absentExecutable = Path.Combine(protocolRoot, "missing.exe");

        var registry = new MemoryProtocolRegistry();
        var protocol = new UrlProtocolService(registry, () => executable);
        check("B7 reports an unregistered protocol", !protocol.IsRegistered());

        bool registered = protocol.Register(out string registerMessage);
        check("B7 registers the protocol for the current executable",
            registered && protocol.IsRegistered()
            && registry.Values.TryGetValue(@"Shell\Open\Command|", out string? command)
            && command.Contains(executable, StringComparison.Ordinal) && command.Contains("%1", StringComparison.Ordinal)
            && registry.Values.TryGetValue("|", out string? description) && description.Contains("URL:", StringComparison.Ordinal)
            && registry.Values.ContainsKey("|URL Protocol")
            && registerMessage.Contains("已注册", StringComparison.Ordinal));

        protocol.Unregister();
        check("B7 unregisters the protocol", !protocol.IsRegistered() && registry.DeleteCount == 2);

        var missing = new UrlProtocolService(registry, () => absentExecutable);
        check("B7 refuses to register a missing executable", !missing.Register(out string missingMessage) && missingMessage.Contains("可执行文件", StringComparison.Ordinal));

        TryDelete(protocolRoot);

        // Single instance hand-off over a real pipe
        string pipeName = SingleInstanceChannel.BuildPipeName("GLPTest-" + Guid.NewGuid().ToString("N")[..8]);
        using var received = new SemaphoreSlim(0, 1);
        SingleInstanceMessage? captured = null;
        using (var server = new SingleInstanceChannel.Server(pipeName, message =>
        {
            captured = message;
            received.Release();
        }))
        {
            server.Start();
            await Task.Delay(200);
            bool sent = await SingleInstanceChannel.TrySendAsync(
                pipeName,
                new SingleInstanceMessage(SingleInstanceMessage.KindArguments, "genshinlauncherplus://open/tray"),
                TimeSpan.FromSeconds(3));
            bool delivered = await received.WaitAsync(TimeSpan.FromSeconds(3));
            check("B7 hands a second launch's arguments to the running instance",
                sent && delivered && captured?.Payload == "genshinlauncherplus://open/tray");
        }

        check("B7 encodes and decodes messages", RoundTrips());
        check("B7 rejects malformed single instance messages",
            !SingleInstanceChannel.TryDecode("not json", out _)
            && !SingleInstanceChannel.TryDecode("{\"Kind\":\"unknown\",\"Payload\":\"x\"}", out _)
            && !SingleInstanceChannel.TryDecode("{\"Kind\":\"args\",\"Payload\":\"" + new string('x', SingleInstanceChannel.MaxPayloadLength + 1) + "\"}", out _)
            && !SingleInstanceChannel.TryDecode(null, out _));
        check("B7 cannot deliver to a listener that is not running",
            !await SingleInstanceChannel.TrySendAsync(
                SingleInstanceChannel.BuildPipeName("GLPNone-" + Guid.NewGuid().ToString("N")[..8]),
                new SingleInstanceMessage(SingleInstanceMessage.KindActivate, ""),
                TimeSpan.FromMilliseconds(200)));
    }

    private static bool RoundTrips()
    {
        var message = new SingleInstanceMessage(SingleInstanceMessage.KindActivate, "payload");
        string encoded = SingleInstanceChannel.Encode(message);
        return SingleInstanceChannel.TryDecode(encoded, out var decoded)
            && decoded?.Kind == message.Kind && decoded.Payload == message.Payload;
    }

    private static void RunCloseBehaviorChecks(Action<string, bool> check)
    {
        var exit = CloseBehaviorPolicy.Decide(CloseBehavior.MinimizeToTray, true, false);
        check("B7 distinguishes hiding from exiting", exit.Action == WindowCloseAction.Exit);

        var exitWithTask = CloseBehaviorPolicy.Decide(CloseBehavior.Exit, false, true);
        check("B7 warns that exiting stops the running install task",
            exitWithTask.Action == WindowCloseAction.Exit && exitWithTask.Warning is not null);

        check("B7 hides to tray when configured",
            CloseBehaviorPolicy.Decide(CloseBehavior.MinimizeToTray, false, false).Action == WindowCloseAction.HideToTray);
        check("B7 minimizes to the taskbar by default",
            CloseBehaviorPolicy.Decide(CloseBehavior.MinimizeToTaskbar, false, false).Action == WindowCloseAction.MinimizeToTaskbar);

        check("B7 explains that hiding does not interrupt work",
            CloseBehaviorPolicy.Describe(true, 0).Contains("不会中断", StringComparison.Ordinal)
            && CloseBehaviorPolicy.Describe(false, 1).Contains("不会关闭游戏", StringComparison.Ordinal)
            && CloseBehaviorPolicy.Describe(false, 0).Contains("后台运行", StringComparison.Ordinal));
        check("B7 builds a tray tooltip with the running count",
            CloseBehaviorPolicy.BuildTooltip("原神", 2).Contains("2 个游戏运行中", StringComparison.Ordinal)
            && CloseBehaviorPolicy.BuildTooltip(null, 0) == "原神启动器Plus");
    }

    private static void RunToolboxChecks(Action<string, bool> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "glp-b7-toolbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "Toolbox.json");
            var toolbox = new ToolboxSettingsService(path);
            check("B7 shows every tool by default", toolbox.IsToolVisible("tray") && toolbox.HiddenToolIds.Count == 0);

            check("B7 hides a tool and persists it",
                toolbox.SetToolVisible("gacha", false)
                && !toolbox.IsToolVisible("gacha")
                && toolbox.HiddenToolIds.Contains("gacha")
                && !new ToolboxSettingsService(path).IsToolVisible("gacha"));

            check("B7 re-shows a hidden tool",
                toolbox.SetToolVisible("gacha", true) && new ToolboxSettingsService(path).IsToolVisible("gacha"));

            toolbox.SetParameter("background", ToolboxSettingsService.BackgroundVolumeKey, "45");
            check("B7 reads a valid integer parameter",
                toolbox.GetInt("background", ToolboxSettingsService.BackgroundVolumeKey, 60, 0, 100) == 45);

            toolbox.SetParameter("background", ToolboxSettingsService.BackgroundVolumeKey, "999");
            int clamped = toolbox.GetInt("background", ToolboxSettingsService.BackgroundVolumeKey, 60, 0, 100, out string? rangeWarning);
            check("B7 falls back with a warning for an out-of-range parameter",
                clamped == 60 && rangeWarning is not null && rangeWarning.Contains("默认值 60", StringComparison.Ordinal));

            toolbox.SetParameter("background", ToolboxSettingsService.BackgroundVolumeKey, "abc");
            int parsed = toolbox.GetInt("background", ToolboxSettingsService.BackgroundVolumeKey, 60, 0, 100, out string? parseWarning);
            check("B7 falls back with a warning for a non-numeric parameter",
                parsed == 60 && parseWarning is not null && parseWarning.Contains("不是整数", StringComparison.Ordinal));

            toolbox.SetParameter("tray", ToolboxSettingsService.TrayNotificationKey, "yes");
            bool flag = toolbox.GetBool("tray", ToolboxSettingsService.TrayNotificationKey, true, out string? boolWarning);
            check("B7 falls back with a warning for a non-boolean parameter",
                flag && boolWarning is not null && boolWarning.Contains("不是布尔值", StringComparison.Ordinal));

            toolbox.SetParameter("tray", ToolboxSettingsService.TrayNotificationKey, null);
            check("B7 treats an empty parameter as the default",
                toolbox.GetParameter("tray", ToolboxSettingsService.TrayNotificationKey) is null
                && toolbox.GetBool("tray", ToolboxSettingsService.TrayNotificationKey, true, out string? clearedWarning)
                && clearedWarning is null);

            // The hub must actually lose the hidden tool
            toolbox.SetToolVisible("tray", false);
            var hub = new FeatureHubViewModel(new GameBiz("genshin_cn"), "原神", "all", _ => { }, toolbox.IsToolVisible);
            check("B7 hides the tool in the feature hub",
                !hub.Groups.SelectMany(x => x.Items).Any(x => x.Id == "tray"));
            var allHub = new FeatureHubViewModel(new GameBiz("genshin_cn"), "原神", "all", _ => { });
            check("B7 keeps the tool visible without the filter",
                allHub.Groups.SelectMany(x => x.Items).Any(x => x.Id == "tray"));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static void RunSettingCatalogChecks(Action<string, bool> check)
    {
        var assembly = typeof(LauncherFeatureCatalog).Assembly;
        check("B7 keeps setting identifiers unique",
            SettingCatalog.All.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() == SettingCatalog.All.Count);
        check("B7 assigns every row a category and a reference setting",
            SettingCatalog.All.All(x => !string.IsNullOrWhiteSpace(x.Category) && !string.IsNullOrWhiteSpace(x.ReferenceSetting))
            && SettingCatalog.Categories.Count() >= 5);

        var missingConsumers = SettingCatalog.All
            .Where(x => x.Status == SettingStatus.Consumed)
            .Where(x => !ConsumerExists(assembly, x.ConsumerMember))
            .Select(x => x.Id)
            .ToArray();
        check("B7 verifies every consumed setting really has a consumer", missingConsumers.Length == 0);

        check("B7 marks unported settings as planned with a reason",
            SettingCatalog.All.Where(x => x.Status == SettingStatus.Planned)
                .All(x => x.ConsumerMember is null && !string.IsNullOrWhiteSpace(x.Note)));
        check("B7 counts consumed and planned rows",
            SettingCatalog.ConsumedCount + SettingCatalog.PlannedCount == SettingCatalog.All.Count
            && SettingCatalog.For("背景").Any());
    }

    private static bool ConsumerExists(Assembly assembly, string? consumerMember)
    {
        if (string.IsNullOrWhiteSpace(consumerMember)) return false;
        int lastDot = consumerMember!.LastIndexOf('.');
        if (lastDot <= 0) return false;
        string typeName = consumerMember[..lastDot];
        string memberName = consumerMember[(lastDot + 1)..];
        var type = assembly.GetType(typeName);
        if (type is null) return false;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        return type.GetMember(memberName, flags).Length > 0;
    }

    private static void RunStartupHealthChecks(Action<string, bool> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "glp-b7-health-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string baseDirectory = Path.Combine(root, "app");
            Directory.CreateDirectory(baseDirectory);
            string userData = Path.Combine(baseDirectory, "UserData");
            var health = new StartupHealthService(baseDirectory, _ => null, () => false, userData);

            check("B7 detects a first run", health.IsFirstRun);
            check("B7 creates default directories and the first-run marker",
                health.EnsureDefaults() && !health.IsFirstRun
                && Directory.Exists(Path.Combine(baseDirectory, "Config"))
                && Directory.Exists(Path.Combine(userData, "Library"))
                && File.Exists(health.FirstRunMarkerPath));
            check("B7 reports a healthy start",
                !health.Evaluate().HasBlockingProblem
                && health.Evaluate().Checks.Any(x => x.Id == "first-run" && x.Severity == HealthSeverity.Info));

            var missingDrive = new StartupHealthService(
                baseDirectory,
                biz => biz.Value == "genshin_cn" ? @"Z:\glp-missing-drive\Genshin" : null,
                () => true,
                userData);
            var report = missingDrive.Evaluate();
            check("B7 reports a configured game path on an unattached location",
                report.Checks.Any(x => x.Id == "game-path-genshin_cn" && x.Severity == HealthSeverity.Warning)
                && !report.HasBlockingProblem);
            check("B7 reports the protocol state without changing it",
                report.Checks.Any(x => x.Id == "protocol" && x.Message.Contains("已注册", StringComparison.Ordinal)));

            // A file where the config directory should be makes the probe fail
            string blockedBase = Path.Combine(root, "blocked");
            Directory.CreateDirectory(blockedBase);
            string blockedFile = Path.Combine(blockedBase, "Config");
            File.WriteAllText(blockedFile, "not a directory");
            var blocked = new StartupHealthService(blockedBase, _ => null, null, Path.Combine(blockedBase, "UserData"));
            var blockedReport = blocked.Evaluate();
            check("B7 reports a non-writable configuration directory as blocking",
                blockedReport.HasBlockingProblem
                && blockedReport.Checks.Any(x => x.Id == "config-writable" && x.Severity == HealthSeverity.Error)
                && blockedReport.Summary.Contains("不可写", StringComparison.Ordinal));
            check("B7 does not clear configuration when a check fails", File.Exists(blockedFile));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static void RunBackgroundChecks(Action<string, bool> check)
    {
        var palette = BackgroundColorTheme.FromAccent("#4B7BEC");
        check("B7 derives the accent palette from one colour",
            palette.Accent == "#FF4B7BEC" && palette.Light == "#FF87B7FF" && palette.Dark == "#FF3C62BC");
        check("B7 falls back for an invalid accent colour",
            BackgroundColorTheme.FromAccent("not-a-colour").Accent == "#FF60CDFF"
            && BackgroundColorTheme.Parse("not-a-colour") is null);

        var state = new BackgroundPlaybackState();
        check("B7 starts muted with a bounded volume",
            state.IsMuted && state.Volume == BackgroundPlaybackState.DefaultVolume
            && state.SetVolume(500) == 100 && state.SetVolume(-5) == 0 && state.SetVolume(40) == 40);
        check("B7 reports a static background without video",
            !state.HasVideo && state.StatusText.Contains("静态", StringComparison.Ordinal));

        state.AttachVideo(@"C:\bg.mp4");
        check("B7 tracks play and pause", state.IsPlaying && state.HasVideo);
        state.Pause();
        check("B7 pauses without dropping the source", !state.IsPlaying && state.HasVideo);
        state.SetMuted(false);
        check("B7 reports volume and mute in the status",
            state.StatusText.Contains("已暂停", StringComparison.Ordinal) && state.StatusText.Contains("音量 40%", StringComparison.Ordinal));

        state.ReportDeviceError("设备丢失");
        check("B7 keeps the failure reason and stops playback",
            !state.IsPlaying && state.UsedFallback && state.StatusText == "设备丢失");
        state.DetachVideo();
        check("B7 forgets the failure once the video is detached", !state.HasVideo && state.LastError is null);

        check("B7 chooses a fallback instead of an empty window",
            BackgroundFallbackPolicy.Decide(false, true, false, false) == BackgroundFallback.Video
            && BackgroundFallbackPolicy.Decide(true, true, true, true) == BackgroundFallback.OverlayOnly
            && BackgroundFallbackPolicy.Decide(true, true, false, true) == BackgroundFallback.StaticImage
            && BackgroundFallbackPolicy.Decide(true, true, false, false) == BackgroundFallback.SolidColor
            && BackgroundFallbackPolicy.Decide(false, false, false, true) == BackgroundFallback.StaticImage);
    }

    private static async Task RunGalleryChecksAsync(Action<string, bool> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "glp-b7-gallery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = new FakeBackgroundSource
            {
                Entries = new[]
                {
                    new BackgroundGalleryEntry("img-1", "图片 1", "https://example.com/1.jpg", null, "https://example.com/1.jpg", false, null),
                    new BackgroundGalleryEntry("vid-1", "视频 1", "https://example.com/2.jpg", "https://example.com/2.mp4", "https://example.com/2.jpg", true, "https://example.com/2-theme.png"),
                },
            };
            var presenter = new FakePresenter();
            string toolboxPath = Path.Combine(root, "Toolbox.json");
            var toolbox = new ToolboxSettingsService(toolboxPath);
            var preferences = new FakePreferences { AccentColor = "#22C55E" };
            var profile = GameProfiles.Genshin;
            var vm = new BackgroundGalleryPageViewModel(source, presenter, toolbox, preferences, () => profile, () => "genshin_cn");

            check("B7 gallery starts empty and reports it",
                !vm.HasItems && vm.PreviewStatus.Contains("选择", StringComparison.Ordinal));

            await vm.LoadAsync();
            check("B7 gallery loads entries", vm.HasItems && vm.Items.Count == 2 && vm.StatusText.Contains("2 个背景", StringComparison.Ordinal));

            vm.SelectedIndex = 1;
            await Task.Delay(50);
            check("B7 gallery previews a video entry with a note",
                vm.PreviewStatus.Contains("视频背景", StringComparison.Ordinal) && source.Cached.Count > 0);

            await vm.ApplySelectedAsync();
            check("B7 gallery applies a video background through the window",
                presenter.Calls.Any(x => x.StartsWith("video:", StringComparison.Ordinal))
                && presenter.Playback.HasVideo
                && source.Cached.Contains("https://example.com/2.mp4")
                && source.Cached.Contains("https://example.com/2-theme.png")
                && source.Cached.Contains("https://example.com/2.jpg"));

            vm.SelectedIndex = 0;
            await Task.Delay(50);
            await vm.ApplySelectedAsync();
            check("B7 gallery applies an image background",
                presenter.Calls.Any(x => x.StartsWith("image:", StringComparison.Ordinal)));

            vm.ApplyCustom(Path.Combine(root, "custom.png"));
            check("B7 gallery applies a custom file and clears the video",
                presenter.Calls.Contains("image:" + Path.Combine(root, "custom.png"))
                && !presenter.Playback.HasVideo);

            vm.ClearBackground();
            check("B7 gallery restores the default background",
                presenter.Calls.Any(x => x.StartsWith("resource:", StringComparison.Ordinal)));

            vm.Volume = 35;
            vm.IsMuted = false;
            check("B7 gallery persists audio settings",
                presenter.Calls.Contains("audio")
                && toolbox.GetInt("background", ToolboxSettingsService.BackgroundVolumeKey, 60, 0, 100) == 35
                && !toolbox.GetBool("background", ToolboxSettingsService.BackgroundMuteKey, true));

            vm.AccentColorIndex = 1;
            vm.ApplyAccent();
            check("B7 gallery applies an accent colour",
                preferences.Applied.Any(x => x.StartsWith("accent:", StringComparison.Ordinal))
                && preferences.AccentColor == vm.AccentColors[1]);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch { }
    }

    /// <summary>Writes a migration journal the way the service does, for recovery fixtures.</summary>
    private static class AtomicProbe
    {
        public static void WriteJournal(string path, UserDataMigrationPhase phase, string source, string target, string staging)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonConvert.SerializeObject(
                new UserDataMigrationJournal(phase, source, target, staging, DateTimeOffset.Now)));
        }
    }
}
