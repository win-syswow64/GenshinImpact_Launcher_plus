using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.Update;
using Newtonsoft.Json;

internal static class B8Tests
{
    public static async Task RunAsync(Action<string, bool> check)
    {
        await RunVersionAndFeedChecksAsync(check);
        await RunStagingChecksAsync(check);
        await RunApplierChecksAsync(check);
        await RunPackageAndAgentChecksAsync(check);
        await RunInstallChecksAsync(check);
        await RunFeedbackChecksAsync(check);
        RunReleaseAudits(check);
    }

    // === B8-01 version, feed and planning ===

    private static async Task RunVersionAndFeedChecksAsync(Action<string, bool> check)
    {
        check("B8 compares versions numerically",
            LauncherVersion.IsNewer("1.6.2.0", "1.6.1.5")
            && !LauncherVersion.IsNewer("1.6.1.5", "1.6.1.5")
            && !LauncherVersion.IsNewer("1.6.0.9", "1.6.1.5")
            && LauncherVersion.IsNewer("2.0", "1.9.9.9"));
        check("B8 refuses to update on an unparsable version",
            !LauncherVersion.IsNewer("nightly", "1.6.1.5")
            && !LauncherVersion.IsNewer("1.7.0", "unknown")
            && LauncherVersion.TryParse("v1.6.1.5-beta") is { Major: 1, Minor: 6, Build: 1, Revision: 5 });

        var root = NewTemp("glp-b8-feed");
        try
        {
            var userData = Path.Combine(root, "UserData");
            Directory.CreateDirectory(userData);
            string newer = """{"Version":"1.9.0.0","Title":"1.9","Content":"新版本","DownloadUrl":"https://example.invalid/glp.zip","RequisiteUpdate":false}""";
            var service = new UpdateService(
                feed: new StaticLauncherUpdateFeed(newer),
                installRoot: () => root,
                userDataRoot: () => userData,
                currentVersion: () => "1.6.1.5");

            var result = await service.CheckAsync();
            check("B8 reports a newer version from the published channel",
                result.Available && result.LatestVersion == "1.9.0.0" && result.Title == "1.9"
                && result.PackageUrl == "https://example.invalid/glp.zip" && result.Message.Contains("发现新版本", StringComparison.Ordinal));

            var same = new UpdateService(
                feed: new StaticLauncherUpdateFeed("""{"Version":"1.6.1.5","Title":"","Content":"","DownloadUrl":"https://example.invalid/glp.zip"}"""),
                installRoot: () => root, userDataRoot: () => userData, currentVersion: () => "1.6.1.5");
            check("B8 reports up to date without offering an update",
                !(await same.CheckAsync()).Available);

            var broken = new UpdateService(
                feed: new StaticLauncherUpdateFeed("not json at all"),
                installRoot: () => root, userDataRoot: () => userData, currentVersion: () => "1.6.1.5");
            var brokenResult = await broken.CheckAsync();
            check("B8 survives a malformed feed without offering an update",
                !brokenResult.Available && brokenResult.Message.Length > 0);

            var unsafeManifest = """
                {"version":"1.9.0.0","architecture":"x64","install_type":"Portable","url_prefix":"https://example.invalid/b",
                 "files":[{"id":"AA","path":"../escape.exe","size":1,"hash":"AA"}],"delete_files":[]}
                """;
            var client = new ReleaseClient(new StaticTextFeed(unsafeManifest), "manifest.json");
            var (unsafeParsed, unsafeMessage) = await client.GetManifestAsync("manifest.json");
            check("B8 rejects a manifest that would write outside the installation",
                unsafeParsed is null && unsafeMessage.Contains("不安全路径", StringComparison.Ordinal));

            var mismatchedId = """
                {"version":"1.9.0.0","architecture":"x64","install_type":"Portable","url_prefix":"https://example.invalid/b",
                 "files":[{"id":"AAAA","path":"app.exe","size":1,"hash":"BBBB"}],"delete_files":[]}
                """;
            var client2 = new ReleaseClient(new StaticTextFeed(mismatchedId), "manifest.json");
            check("B8 rejects a manifest whose id is not the content hash",
                (await client2.GetManifestAsync("manifest.json")).Manifest is null);
        }
        finally { TryDelete(root); }

        await Task.CompletedTask;
    }

    private static async Task RunPlanningChecksAsync(Action<string, bool> check, string root, string userData)
    {
        string oldFile = Path.Combine(root, "shared.dll");
        File.WriteAllText(oldFile, "shared-content");
        string hash = await UpdateHashes.ComputeFileAsync(oldFile);

        var manifest = new LauncherReleaseManifest
        {
            Version = "2.0.0.0",
            Architecture = "x64",
            InstallType = "Portable",
            UrlPrefix = "https://example.invalid/blobs",
            Files =
            {
                new LauncherReleaseFile { Id = hash, Path = "shared.dll", Size = new FileInfo(oldFile).Length, Hash = hash },
                new LauncherReleaseFile { Id = "NEWHASH", Path = "new/app.exe", Size = 10, Hash = "NEWHASH" },
            },
            DeleteFiles = { "stale.txt", "Config/Setting.ini" },
        };

        var index = await LocalFileIndex.BuildAsync(root, userData);
        var plan = UpdatePlanner.Build(manifest, root, userData, Architecture.X64, LauncherInstallType.Portable, index);
        check("B8 reuses files that already exist and downloads only the rest",
            plan.CanApply && plan.Reuse.Count == 1 && plan.Download.Count == 1
            && plan.Reuse[0].LocalSourcePath == oldFile
            && plan.Download[0].Url.StartsWith("https://example.invalid/blobs/NEWHASH", StringComparison.Ordinal));
        check("B8 keeps user state out of the delete list",
            plan.Deletions.Count == 1 && plan.Deletions[0] == "stale.txt");

        // An unsafe delete path invalidates the whole manifest instead of being
        // silently dropped: a feed that asks to delete outside the installation is
        // not partially trusted.
        var unsafeDelete = new LauncherReleaseManifest
        {
            Version = "2.0.0.0",
            UrlPrefix = "https://example.invalid/blobs",
            Files = { new LauncherReleaseFile { Id = "H", Path = "app.exe", Size = 1, Hash = "H" } },
            DeleteFiles = { "../escape.txt" },
        };
        check("B8 rejects a manifest with an unsafe delete path",
            !UpdatePlanner.Build(unsafeDelete, root, userData, Architecture.X64, LauncherInstallType.Portable, index).CanApply);

        var protectedManifest = new LauncherReleaseManifest
        {
            Version = "2.0.0.0",
            UrlPrefix = "https://example.invalid/blobs",
            Files = { new LauncherReleaseFile { Id = "H", Path = "UserData/Library/gacha.json", Size = 1, Hash = "H" } },
        };
        var blocked = UpdatePlanner.Build(protectedManifest, root, userData, Architecture.X64, LauncherInstallType.Portable, index);
        check("B8 refuses a manifest that would overwrite user data",
            !blocked.CanApply && blocked.Message.Contains("受保护", StringComparison.Ordinal));

        var wrongPlatform = new LauncherReleaseManifest
        {
            Version = "2.0.0.0",
            Architecture = "Arm64",
            InstallType = "Portable",
            UrlPrefix = "https://example.invalid/blobs",
            Files = { new LauncherReleaseFile { Id = "H", Path = "app.exe", Size = 1, Hash = "H" } },
        };
        check("B8 refuses a package for another architecture",
            !UpdatePlanner.Build(wrongPlatform, root, userData, Architecture.X64, LauncherInstallType.Portable, index).CanApply);
    }

    // === B8-01 staging ===

    private static async Task RunStagingChecksAsync(Action<string, bool> check)
    {
        string root = NewTemp("glp-b8-stage");
        string blobs = NewTemp("glp-b8-blobs");
        try
        {
            string userData = Path.Combine(root, "UserData");
            Directory.CreateDirectory(userData);
            await RunPlanningChecksAsync(check, root, userData);

            // A real feed: manifest plus blobs on disk, no network involved.
            string newPayload = "new-application-binary";
            string newHash = UpdateHashes.ComputeBytes(Encoding.UTF8.GetBytes(newPayload));
            string blobPath = Path.Combine(blobs, newHash);
            File.WriteAllText(blobPath, newPayload);
            File.WriteAllText(Path.Combine(root, "app.exe"), "old-application-binary");

            string manifestJson = JsonConvert.SerializeObject(new
            {
                version = "2.0.0.0",
                architecture = "x64",
                install_type = "Portable",
                url_prefix = "https://example.invalid/blobs",
                files = new[]
                {
                    new { id = newHash, path = "app.exe", size = newPayload.Length, hash = newHash },
                },
                delete_files = new[] { "stale.txt" },
            });
            File.WriteAllText(Path.Combine(blobs, "manifest.json"), manifestJson);
            File.WriteAllText(Path.Combine(root, "stale.txt"), "old");

            var service = new UpdateService(
                feed: new StaticLauncherUpdateFeed(
                    """{"Version":"2.0.0.0","Title":"2.0","Content":"","DownloadUrl":"","ManifestUrl":"manifest.json"}"""),
                manifestClient: new ReleaseClient(new DirectoryReleaseFeed(blobs), "release.json"),
                blobSource: new DirectoryBlobSource(blobs),
                installRoot: () => root,
                userDataRoot: () => userData,
                currentVersion: () => "1.6.1.5");

            var check1 = await service.CheckAsync();
            check("B8 exposes the manifest channel when the feed declares one", check1.Detail is not null);

            var staged = await service.StageAsync(check1);
            check("B8 stages and verifies the new version before touching the installation",
                staged.Success && staged.StagingDirectory is not null
                && File.Exists(Path.Combine(staged.StagingDirectory!, "app.exe"))
                && File.ReadAllText(Path.Combine(root, "app.exe")) == "old-application-binary"
                && File.ReadAllText(Path.Combine(staged.StagingDirectory!, "app.exe")) == newPayload);

            var journal = UpdateJournal.Read(UpdateJournal.PathFor(root));
            check("B8 records the staged plan in a journal",
                journal is { Phase: "Prepared" } && journal!.Files.Count == 1
                && journal.Files[0].Path == "app.exe" && journal.Deletions.Count == 1);

            // A staging directory must disappear completely when one blob is bad,
            // leaving the installation untouched.
            var badBlobs = NewTemp("glp-b8-badblobs");
            try
            {
                // A later version on purpose: the verified copy above is still in the
                // blob cache of 2.0.0.0, and a cached blob is a legitimate reason for a
                // second attempt to succeed.
                File.WriteAllText(Path.Combine(badBlobs, newHash), "tampered-payload");
                File.WriteAllText(Path.Combine(badBlobs, "manifest.json"),
                    manifestJson.Replace("\"version\":\"2.0.0.0\"", "\"version\":\"2.0.0.1\""));
                var badService = new UpdateService(
                    feed: new StaticLauncherUpdateFeed(
                        """{"Version":"2.0.0.1","Title":"","Content":"","ManifestUrl":"manifest.json"}"""),
                    manifestClient: new ReleaseClient(new DirectoryReleaseFeed(badBlobs), "release.json"),
                    blobSource: new DirectoryBlobSource(badBlobs),
                    installRoot: () => root, userDataRoot: () => userData, currentVersion: () => "1.6.1.5");

                var badCheck = await badService.CheckAsync();
                var badStage = await badService.StageAsync(badCheck);
                check("B8 discards a staging copy that fails verification",
                    !badStage.Success && badCheck.Available
                    && (badStage.StagingDirectory is null || !Directory.Exists(badStage.StagingDirectory))
                    && File.ReadAllText(Path.Combine(root, "app.exe")) == "old-application-binary");
            }
            finally { TryDelete(badBlobs); }
        }
        finally
        {
            TryDelete(root);
            TryDelete(blobs);
        }
    }

    // === B8-01 apply, rollback and recovery ===

    private static async Task RunApplierChecksAsync(Action<string, bool> check)
    {
        string root = NewTemp("glp-b8-apply");
        try
        {
            string userData = Path.Combine(root, "UserData");
            string staging = Path.Combine(root, "Config", "Update", "2.0.0.0", "staging");
            Directory.CreateDirectory(userData);
            Directory.CreateDirectory(staging);
            Directory.CreateDirectory(Path.Combine(root, "Logs"));
            File.WriteAllText(Path.Combine(userData, "gacha.json"), "user-records");
            File.WriteAllText(Path.Combine(root, "Logs", "2026-09-20.log"), "log-line");
            File.WriteAllText(Path.Combine(root, "Config", "Setting.ini"), "user-setting");
            File.WriteAllText(Path.Combine(root, "app.exe"), "old-app");
            File.WriteAllText(Path.Combine(root, "remove-me.txt"), "obsolete");

            string newPayload = "new-app-content";
            File.WriteAllText(Path.Combine(staging, "app.exe"), newPayload);
            File.WriteAllText(Path.Combine(staging, "added.dll"), "added");

            var journal = new UpdateJournalEntry
            {
                Version = "2.0.0.0",
                Phase = nameof(UpdateJournalPhase.Prepared),
                InstallRoot = root,
                StagingDirectory = staging,
                BackupDirectory = Path.Combine(root, "Config", "Update", "backup", "2.0.0.0"),
                Files =
                {
                    new UpdatePlanFileEntry { Path = "app.exe", Size = newPayload.Length, Hash = UpdateHashes.ComputeBytes(Encoding.UTF8.GetBytes(newPayload)) },
                    new UpdatePlanFileEntry { Path = "added.dll", Size = 5, Hash = UpdateHashes.ComputeBytes(Encoding.UTF8.GetBytes("added")) },
                },
                Deletions = { "remove-me.txt" },
            };
            UpdateJournal.Write(UpdateJournal.PathFor(root), journal);

            var applier = new UpdateApplier(root, userData);
            var (stagingOk, _) = await applier.VerifyStagingAsync(journal);
            check("B8 verifies the staging copy before switching", stagingOk);

            var result = await applier.ApplyAsync(journal);
            check("B8 applies the staged files and removes obsolete ones",
                result.Applied && File.ReadAllText(Path.Combine(root, "app.exe")) == newPayload
                && File.Exists(Path.Combine(root, "added.dll")) && !File.Exists(Path.Combine(root, "remove-me.txt")));
            check("B8 never touches user data, configuration or logs while updating",
                File.ReadAllText(Path.Combine(userData, "gacha.json")) == "user-records"
                && File.ReadAllText(Path.Combine(root, "Config", "Setting.ini")) == "user-setting"
                && File.ReadAllText(Path.Combine(root, "Logs", "2026-09-20.log")) == "log-line");

            var applied = UpdateJournal.Read(UpdateJournal.PathFor(root));
            check("B8 records the applied update and reports it on the next start",
                applied is { Phase: "Applied" }
                && (await new UpdateRecoveryService(root, userData).RecoverAsync()).Message.Contains("已完成", StringComparison.Ordinal)
                && UpdateJournal.Read(UpdateJournal.PathFor(root)) is null);

            // A staged file that no longer matches its recorded hash must roll back.
            // Confirming the finished update above removed the staging copy, so this
            // fixture prepares its own.
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(root, "app.exe"), "previous-version");
            File.WriteAllText(Path.Combine(staging, "app.exe"), "tampered-after-staging");
            var failing = new UpdateJournalEntry
            {
                Version = "2.0.0.0",
                Phase = nameof(UpdateJournalPhase.Prepared),
                InstallRoot = root,
                StagingDirectory = staging,
                BackupDirectory = Path.Combine(root, "Config", "Update", "backup", "2.0.0.0"),
                Files =
                {
                    new UpdatePlanFileEntry { Path = "app.exe", Size = newPayload.Length, Hash = UpdateHashes.ComputeBytes(Encoding.UTF8.GetBytes(newPayload)) },
                },
                Deletions = { "remove-me.txt" },
            };
            UpdateJournal.Write(UpdateJournal.PathFor(root), failing);
            var failed = await applier.ApplyAsync(failing);
            check("B8 rolls back to a runnable version when verification fails",
                !failed.Applied && failed.Restored
                && File.ReadAllText(Path.Combine(root, "app.exe")) == "previous-version"
                && !File.Exists(Path.Combine(root, "remove-me.txt"))
                && UpdateJournal.Read(UpdateJournal.PathFor(root)) is { Phase: "RolledBack" });

            // A journal left in the switching phase means the process died mid-switch.
            File.WriteAllText(Path.Combine(root, "app.exe"), "half-written");
            var interrupted = new UpdateJournalEntry
            {
                Version = "2.0.0.0",
                Phase = nameof(UpdateJournalPhase.Applying),
                InstallRoot = root,
                StagingDirectory = staging,
                BackupDirectory = Path.Combine(root, "Config", "Update", "backup", "2.0.0.0"),
                Files =
                {
                    new UpdatePlanFileEntry { Path = "app.exe", Size = newPayload.Length, Hash = UpdateHashes.ComputeBytes(Encoding.UTF8.GetBytes(newPayload)) },
                },
            };
            UpdateJournal.Write(UpdateJournal.PathFor(root), interrupted);
            var recovery = await new UpdateRecoveryService(root, userData).RecoverAsync();
            check("B8 restores the previous files after an interrupted switch",
                recovery.Handled && recovery.RolledBack
                && File.ReadAllText(Path.Combine(root, "app.exe")) == "previous-version"
                && UpdateJournal.Read(UpdateJournal.PathFor(root)) is { Phase: "RolledBack" });

            // The same journal with a consistent installation is confirmed instead.
            File.WriteAllText(Path.Combine(root, "app.exe"), newPayload);
            UpdateJournal.Write(UpdateJournal.PathFor(root), interrupted);
            var confirmed = await new UpdateRecoveryService(root, userData).RecoverAsync();
            check("B8 confirms an interrupted update that actually finished",
                confirmed.Handled && !confirmed.RolledBack
                && UpdateJournal.Read(UpdateJournal.PathFor(root)) is null);
        }
        finally { TryDelete(root); }
    }

    // === B8-01 package and agent ===

    private static async Task RunPackageAndAgentChecksAsync(Action<string, bool> check)
    {
        string root = NewTemp("glp-b8-package");
        try
        {
            string package = Path.Combine(root, "package.zip");
            // Two escaping shapes are attempted so the guard is always exercised: a
            // parent traversal and a drive-qualified name. Both are rejected by the
            // extractor, and a zip library that refuses to store either of them must
            // not abort the whole run.
            bool unsafeEntryBuilt = false;
            using (var archive = ZipFile.Open(package, ZipArchiveMode.Create))
            {
                WriteEntry(archive, "app.exe", "packaged-app");
                WriteEntry(archive, "Config/Setting.ini", "packaged-setting");
                unsafeEntryBuilt |= TryWriteEntry(archive, "../escape.txt", "escape");
                unsafeEntryBuilt |= TryWriteEntry(archive, "C:/escape.txt", "escape");
            }

            var unsafeResult = await UpdatePackage.ExtractAsync(package, Path.Combine(root, "staging-unsafe"), Path.Combine(root, "UserData"));
            check("B8 rejects a package entry that escapes the target directory",
                unsafeEntryBuilt && !unsafeResult.Success && !Directory.Exists(Path.Combine(root, "staging-unsafe")));

            string safePackage = Path.Combine(root, "safe.zip");
            using (var archive = ZipFile.Open(safePackage, ZipArchiveMode.Create))
            {
                WriteEntry(archive, "app.exe", "packaged-app");
                WriteEntry(archive, "Config/Setting.ini", "packaged-setting");
            }
            var safe = await UpdatePackage.ExtractAsync(safePackage, Path.Combine(root, "staging"), Path.Combine(root, "UserData"));
            check("B8 extracts a package, verifies it and skips protected paths",
                safe.Success && safe.Files.Count == 1 && safe.Files[0].Path == "app.exe"
                && safe.Message.Contains("跳过", StringComparison.Ordinal));

            var options = new UpdateAgentOptions(@"C:\Games\GLP", @"C:\Games\GLP\Config\Update\2\staging", "2.0.0.0", 4321, true, @"C:\Users\me\AppData\Roaming\GLP", "GenshinLauncherPlus.exe");
            bool parsed = UpdateAgentOptions.TryParse(SplitArguments(UpdateAgentOptions.BuildCommandLine(options)), out var roundTrip, out _);
            check("B8 builds and parses the agent command line",
                parsed && roundTrip is not null
                && roundTrip.InstallRoot == options.InstallRoot
                && roundTrip.StagingDirectory == options.StagingDirectory
                && roundTrip.ProcessId == 4321 && roundTrip.Relaunch);

            check("B8 rejects an agent call with relative paths or unknown switches",
                !UpdateAgentOptions.TryParse(new[] { "--apply-update", "--install", "relative", "--staging", @"C:\s", "--version", "2" }, out _, out _)
                && !UpdateAgentOptions.TryParse(new[] { "--apply-update", "--install", @"C:\i", "--staging", @"C:\s", "--version", "2", "--nuke" }, out _, out _)
                && !UninstallAgentOptions.TryParse(new[] { "--uninstall", "--install", @"C:\i", "--remove-data" }, out _, out _));

            check("B8 refuses to apply a staged update whose journal is missing",
                !(await UpdateAgent.ApplyAsync(new UpdateAgentOptions(root, Path.Combine(root, "staging"), "2.0.0.0", 0, false))).Applied);
        }
        finally { TryDelete(root); }

        await Task.CompletedTask;
    }

    // === B8-02 install, portable layout and uninstall ===

    private static async Task RunInstallChecksAsync(Action<string, bool> check)
    {
        string root = NewTemp("glp-b8-install");
        try
        {
            string source = Path.Combine(root, "portable");
            string gameDirectory = Path.Combine(root, "games", "Genshin Impact");
            string target = Path.Combine(root, "Programs", "GLP");
            string userData = Path.Combine(source, "UserData");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(gameDirectory);
            Directory.CreateDirectory(userData);
            Directory.CreateDirectory(Path.Combine(source, "Config", "Update"));
            Directory.CreateDirectory(Path.Combine(source, "Logs"));
            File.WriteAllText(Path.Combine(source, "GenshinLauncherPlus.exe"), "app");
            File.WriteAllText(Path.Combine(source, "helper.dll"), "helper");
            File.WriteAllText(Path.Combine(source, "UserData", "gacha.json"), "user-records");
            File.WriteAllText(Path.Combine(source, "Logs", "old.log"), "log");
            File.WriteAllText(Path.Combine(source, "Config", "Update", "package.zip"), "cache");
            File.WriteAllText(Path.Combine(gameDirectory, "GenshinImpact.exe"), "game");

            var registry = new MemoryInstallRegistry();
            var shortcuts = new MemoryShortcutStore();
            var service = new InstallService(registry, shortcuts, new[] { gameDirectory, userData }, "GenshinLauncherPlus.exe");

            var installation = LauncherInstallLayout.Detect(source, "GenshinLauncherPlus.exe", "1.6.1.5");
            check("B8 detects a portable layout when no install marker exists",
                installation.Type == LauncherInstallType.Portable && installation.TypeReason.Contains("安装标记", StringComparison.Ordinal));

            check("B8 refuses to install into a game directory",
                !service.Plan(new InstallRequest(source, gameDirectory), userData).CanInstall
                && !service.Plan(new InstallRequest(source, source), userData).CanInstall);

            var request = new InstallRequest(source, target, LauncherInstallType.Setup, StartMenuShortcut: true, DesktopShortcut: false);
            var plan = service.Plan(request, userData);
            check("B8 plans an install and keeps user data out of it",
                plan.CanInstall && plan.UserDataInsideSource && plan.FileCount == 2
                && plan.Warnings.Any(x => x.Contains("用户数据", StringComparison.Ordinal)));

            check("B8 refuses to delete the source while user data lives in it",
                !service.Plan(new InstallRequest(source, target, RemoveSourceAfterInstall: true), userData).CanInstall);

            var installed = await service.InstallAsync(plan, request);
            check("B8 installs the application without copying user data or the update cache",
                installed.Success
                && File.Exists(Path.Combine(target, "GenshinLauncherPlus.exe"))
                && File.Exists(Path.Combine(target, "helper.dll"))
                && !Directory.Exists(Path.Combine(target, "UserData"))
                && !File.Exists(Path.Combine(target, "Config", "Update", "package.zip"))
                && File.ReadAllText(Path.Combine(source, "UserData", "gacha.json")) == "user-records");
            check("B8 points the new installation at the existing user data",
                UserDataLocationPointerMatches(target, userData));
            check("B8 writes the install marker and uninstall information",
                File.Exists(LauncherInstallMarker.PathFor(target))
                && registry.GetValue("InstallLocation") == target
                && registry.GetValue("UninstallString")!.Contains("--uninstall", StringComparison.Ordinal)
                && shortcuts.Created.Count == 1);
            check("B8 reports the installed layout as setup afterwards",
                LauncherInstallLayout.Detect(target, "GenshinLauncherPlus.exe", "1.6.1.5").Type == LauncherInstallType.Setup);

            // Uninstall keeps the game directory and the user data.
            var uninstallRegistry = new MemoryInstallRegistry();
            var uninstallShortcuts = new MemoryShortcutStore();
            var uninstall = new UninstallService(uninstallRegistry, uninstallShortcuts, new[] { gameDirectory });
            var uninstallRequest = new UninstallRequest(target, userData);
            var uninstallPlan = uninstall.Plan(uninstallRequest);
            check("B8 keeps user data that lives outside the installation out of an uninstall",
                uninstallPlan.CanUninstall && !uninstallPlan.UserDataWillBeRemoved
                && uninstallPlan.Message.Contains("安装目录之外", StringComparison.Ordinal));

            var uninstalled = uninstall.Uninstall(uninstallRequest, uninstallPlan);
            check("B8 removes the application, shortcuts and uninstall entry but not the game",
                uninstalled.Success && !File.Exists(Path.Combine(target, "GenshinLauncherPlus.exe"))
                && File.Exists(Path.Combine(gameDirectory, "GenshinImpact.exe"))
                && File.ReadAllText(Path.Combine(source, "UserData", "gacha.json")) == "user-records"
                && uninstallRegistry.Deletes == 1);
        }
        finally { TryDelete(root); }

        await Task.CompletedTask;
    }

    // === B8-03 log feedback ===

    private static async Task RunFeedbackChecksAsync(Action<string, bool> check)
    {
        string root = NewTemp("glp-b8-feedback");
        try
        {
            string logs = Path.Combine(root, "Logs");
            Directory.CreateDirectory(logs);
            string logPath = Path.Combine(logs, "2026-09-20.log");
            File.WriteAllText(logPath,
                "[2026-09-20 10:00:00] [INFO] login authkey=AbCd1234EfGh5678 done\n"
                + "{\"uid\":\"100\", \"cookie_token\":\"VerySecretToken123\"}\n"
                + "Cookie: ltoken=SecretValue; ltuid=123456\n"
                + @"loading C:\Users\realuser\AppData\Local\GLP\Config\Setting.ini"
                + "\npassword: hunter2secret\n");

            var redactor = new LogRedactor();
            var (redacted, count) = redactor.Redact(File.ReadAllText(logPath));
            check("B8 hides credentials, cookies and account paths",
                count >= 4
                && !redacted.Contains("AbCd1234EfGh5678", StringComparison.Ordinal)
                && !redacted.Contains("VerySecretToken123", StringComparison.Ordinal)
                && !redacted.Contains("SecretValue", StringComparison.Ordinal)
                && !redacted.Contains("hunter2secret", StringComparison.Ordinal)
                && !redacted.Contains("realuser", StringComparison.Ordinal)
                && redacted.Contains("C:\\Users\\<user>", StringComparison.Ordinal));

            var service = new LogFeedbackService(logs,
                () => LogFeedbackService.DescribeEnvironment(@"C:\Users\realuser\GLP", @"C:\Users\realuser\GLP\UserData", "Portable"),
                "原神启动器Plus", "1.6.1.5");
            var bundle = service.Collect();
            check("B8 only previews a redacted bundle",
                bundle.Files.Count == 1 && bundle.RedactedItems >= 4
                && !bundle.Preview.Contains("VerySecretToken123", StringComparison.Ordinal)
                && bundle.Preview.Contains("反馈包", StringComparison.Ordinal)
                && bundle.Summary.Contains("已隐藏", StringComparison.Ordinal));

            string textTarget = Path.Combine(root, "export.txt");
            check("B8 refuses to export to a relative path",
                !service.Export(bundle, "export.txt").Success);
            var textExport = service.Export(bundle, textTarget);
            check("B8 exports a preview only when the user chooses a path",
                textExport.Success && File.Exists(textTarget)
                && !File.ReadAllText(textTarget).Contains("VerySecretToken123", StringComparison.Ordinal));

            string zipTarget = Path.Combine(root, "export.zip");
            var zipExport = service.Export(bundle, zipTarget);
            bool zipIsClean = false;
            if (zipExport.Success)
            {
                using var archive = ZipFile.OpenRead(zipTarget);
                var logEntry = archive.GetEntry("logs/2026-09-20.log");
                if (logEntry is not null)
                {
                    using var reader = new StreamReader(logEntry.Open());
                    string content = reader.ReadToEnd();
                    zipIsClean = !content.Contains("VerySecretToken123", StringComparison.Ordinal)
                                 && !content.Contains("AbCd1234EfGh5678", StringComparison.Ordinal);
                }
            }
            check("B8 redacts the exported log files as well", zipExport.Success && zipIsClean);

            var members = typeof(LogFeedbackService)
                .GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .Select(x => x.Name)
                .ToArray();
            bool hasHttpField = typeof(LogFeedbackService)
                .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .Any(x => x.FieldType == typeof(HttpClient));
            check("B8 never uploads a feedback bundle by itself",
                !hasHttpField
                && !members.Any(name => name.Contains("Upload", StringComparison.OrdinalIgnoreCase)
                                        || name.Contains("Submit", StringComparison.OrdinalIgnoreCase)
                                        || name.Contains("Post", StringComparison.Ordinal)));
        }
        finally { TryDelete(root); }

        await Task.CompletedTask;
    }

    // === B8-04 and B8-05 release audits ===

    private static void RunReleaseAudits(Action<string, bool> check)
    {
        string? workspace = FindWorkspaceRoot();
        check("B8 locates the workspace for the release audits", workspace is not null);
        if (workspace is null) return;

        var platform = PlatformMatrix.Audit(workspace, AppContext.BaseDirectory);
        check("B8 platform matrix keeps unverified targets declared, not supported",
            platform.Healthy
            && PlatformMatrix.Targets.Count(x => x.State == PlatformState.Verified) == 1
            && PlatformMatrix.Targets.Single(x => x.State == PlatformState.Verified).Rid == PlatformMatrix.PrimaryRid
            && PlatformMatrix.Targets.Where(x => x.State == PlatformState.Declared).All(x => x.Evidence.Length > 0));
        check("B8 native components ship a license or a declared package",
            platform.Entries.Where(x => x.Subject.Contains("许可证", StringComparison.Ordinal)).All(x => x.Severity != AuditEntry.Error));
        check("B8 release script covers every promised target",
            platform.Entries.Where(x => x.Subject.StartsWith("目标声明", StringComparison.Ordinal)).All(x => x.Severity != AuditEntry.Error)
            && File.Exists(Path.Combine(workspace, "Tools", "Build-Release.ps1"))
            && File.Exists(Path.Combine(workspace, "Tools", "Pack-Release.ps1")));

        var port = PortEquivalenceAudit.Audit(workspace);
        check("B8 equivalence audit covers the declared stable IDs",
            port.ExpectedIds >= 80 && port.DocumentedIds == port.ExpectedIds
            && PortEquivalenceAudit.ExpectedIds.Contains("B8-05")
            && PortEquivalenceAudit.ExpectedIds.Contains("R09"));
        check("B8 equivalence audit resolves landing points and routes",
            port.Healthy
            && port.Entries.Where(x => x.Subject is "入口对照" or "功能路由" or "源码映射").All(x => x.Severity != AuditEntry.Error));

        var tokens = PortEquivalenceAudit.ParseLandingTokens(File.ReadAllText(Path.Combine(workspace, "docs", "STARWARD_FUNCTION_GAP_INVENTORY.md")));
        check("B8 equivalence audit reads the documented landing points",
            tokens.Count >= 40 && tokens.Any(x => x.EndsWith("UpdateService.cs", StringComparison.OrdinalIgnoreCase)));
    }

    // === helpers ===

    private sealed class StaticTextFeed : IReleaseFeed
    {
        private readonly string _text;
        public StaticTextFeed(string text) => _text = text;
        public Task<string> GetTextAsync(string location, CancellationToken cancellationToken = default) => Task.FromResult(_text);
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    /// <summary>Adds an entry that a zip library may legitimately refuse to store.</summary>
    private static bool TryWriteEntry(ZipArchive archive, string name, string content)
    {
        try
        {
            WriteEntry(archive, name, content);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    private static bool UserDataLocationPointerMatches(string installRoot, string expectedRoot)
    {
        string pointer = Path.Combine(installRoot, "Config", "UserDataLocation.json");
        if (!File.Exists(pointer)) return false;
        var record = JsonConvert.DeserializeObject<Dictionary<string, object>>(File.ReadAllText(pointer));
        return record is not null
               && record.TryGetValue("Root", out object? value)
               && string.Equals(value?.ToString(), Path.GetFullPath(expectedRoot), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Splits a command line the way the agent receives it again.</summary>
    private static string[] SplitArguments(string commandLine)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool quoted = false;
        foreach (char character in commandLine)
        {
            if (character == '"') { quoted = !quoted; continue; }
            if (character == ' ' && !quoted)
            {
                if (current.Length > 0) { result.Add(current.ToString()); current.Clear(); }
                continue;
            }
            current.Append(character);
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result.ToArray();
    }

    internal static string? FindWorkspaceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "GenShin_Launcher_Plus.sln"))) return directory.FullName;
            directory = directory.Parent;
        }
        return null;
    }

    private static string NewTemp(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch { }
    }
}
