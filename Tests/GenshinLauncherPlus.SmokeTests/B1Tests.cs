using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Service;

internal static class B1Tests
{
    public static async Task RunAsync(Action<string, bool> check)
    {
        check("Download mode parses official chunk value",
            GameDownloadModeResolver.Parse("DOWNLOAD_MODE_CHUNK") == GameDownloadMode.Chunk);
        check("Download mode parses official ldiff value",
            GameDownloadModeResolver.Parse("DOWNLOAD_MODE_LDIFF") == GameDownloadMode.Patch);
        check("Download mode falls back when patch is unavailable",
            GameDownloadModeResolver.Resolve(GameDownloadMode.Patch, null,
                hasChunk: true, hasPatch: false, hasPackage: true, hasSingleFile: true).Mode
            == GameDownloadMode.Chunk);
        check("Download mode keeps an available single-file preference",
            GameDownloadModeResolver.Resolve(GameDownloadMode.SingleFile, null,
                hasChunk: true, hasPatch: true, hasPackage: true, hasSingleFile: true).Mode
            == GameDownloadMode.SingleFile);
        var packageSelection = GameInstallService.SelectPackageResource(new GamePackageInfo
        {
            Main = new GamePackageVersionInfo
            {
                Major = new GamePackageResourceInfo { Version = "6.0.0" },
                Patches = new List<GamePackageResourceInfo>
                {
                    new() { Version = "5.9.0" },
                },
            },
        }, predownload: false, localVersion: "5.9.0");
        check("Package mode selects the N-1 patch resource", packageSelection?.Resource.Version == "5.9.0");
        check("Package mode commits the major target version", packageSelection?.TargetVersion == "6.0.0");

        var root = Path.Combine(Path.GetTempPath(), "glp-b1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var install = Path.Combine(root, "game");
            Directory.CreateDirectory(install);
            var blacklist = Path.Combine(root, "blacklist.txt");
            await File.WriteAllTextAsync(blacklist, "data/*.bin\r\n# comment\r\n");
            var patterns = ResourceBlacklistService.ReadPatterns(new ResourceBlacklistOptions
            {
                Enabled = true,
                FilePath = blacklist,
            });
            check("Resource blacklist matches wildcard paths",
                ResourceBlacklistService.IsBlacklisted("data/skip.bin", patterns));
            check("Resource blacklist leaves unrelated paths",
                !ResourceBlacklistService.IsBlacklisted("data/keep.pak", patterns));

            var officialBlacklist = Path.Combine(root, "official-blacklist.txt");
            await File.WriteAllTextAsync(officialBlacklist,
                "{\"fileName\":\"data/official.bin\"}\r\n{\"fileName\":\"audio/old.pak\"}\r\n");
            var officialPatterns = ResourceBlacklistService.Read(new ResourceBlacklistOptions
            {
                Enabled = true,
                FilePath = officialBlacklist,
            });
            check("Official JSON-lines blacklist is parsed by fileName",
                officialPatterns.Patterns.Contains("data/official.bin", StringComparer.OrdinalIgnoreCase));
            check("Official JSON-lines blacklist matches resource paths",
                ResourceBlacklistService.IsBlacklisted("audio/old.pak", officialPatterns.Patterns));

            await File.WriteAllTextAsync(Path.Combine(install, "config.ini"), "[General]\r\n");
            var cache = Path.Combine(install, ".glp-package-cache", "chunk.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            var bytes = new byte[] { 1, 2, 3, 4 };
            await File.WriteAllBytesAsync(cache, bytes);
            PredownloadMarkerService.Commit(new PredownloadMarker
            {
                GameBiz = "genshin_global",
                InstallPath = install,
                LocalVersion = "5.9.0",
                TargetVersion = "6.0.0",
                Mode = GameDownloadMode.CompressedPackage,
                Entries =
                {
                    new PredownloadCacheEntry
                    {
                        RelativePath = ".glp-package-cache/chunk.bin",
                        Size = bytes.Length,
                        MD5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(bytes)),
                    },
                },
            });
            check("Predownload marker commits atomically",
                File.Exists(PredownloadMarkerService.GetMarkerPath(install)));
            check("Predownload marker validates cache and identity",
                await PredownloadMarkerService.IsCompleteAsync(
                    install, "genshin_global", "5.9.0", "6.0.0"));
            check("Predownload marker rejects a language mismatch",
                !await PredownloadMarkerService.IsCompleteAsync(
                    install, "genshin_global", "5.9.0", "6.0.0", new[] { "en-us" }));
            await File.WriteAllBytesAsync(cache, new byte[] { 9, 9, 9, 9 });
            check("Predownload marker rejects corrupted cache",
                !await PredownloadMarkerService.IsCompleteAsync(
                    install, "genshin_global", "5.9.0", "6.0.0"));
            PredownloadMarkerService.Clear(install);
            check("Predownload clear removes marker", !File.Exists(PredownloadMarkerService.GetMarkerPath(install)));

            var other = Path.Combine(root, "other");
            check("Install path policy rejects nested server roots",
                !GameInstallPathPolicy.Validate(install, new[] { other, install }, out _));
            check("Install path policy rejects a drive root",
                !GameInstallPathPolicy.TryNormalize(Path.GetPathRoot(install)!, out _, out _));

            var coordinator = new GameInstallCoordinator();
            var identity = new GameInstallIdentity(
                "genshin_global", install, null, "6.0.0", GameDownloadMode.Chunk,
                Array.Empty<string>(), "global");
            using var first = await coordinator.AcquireAsync(identity);
            var queuedTask = coordinator.AcquireAsync(identity with { GameBiz = "genshin_cn", SourceServer = "cn" });
            await Task.Delay(40);
            check("Install coordinator queues the same path", !queuedTask.IsCompleted && coordinator.IsPathBusy(install));
            first.Dispose();
            using var second = await queuedTask;
            check("Install coordinator releases the path to the next task", second is not null);
            var secondTaskId = second?.TaskId;
            second?.Dispose();
            check("Install coordinator has no busy task after release", !coordinator.IsPathBusy(install));
            check("Install coordinator keeps terminal status observable",
                secondTaskId is Guid id && coordinator.Tasks.Any(x => x.TaskId == id && x.State == CoordinatedTaskState.Completed));

            var crossPath = Path.Combine(root, "cross-process");
            var crossIdentity = identity with { InstallPath = crossPath, GameBiz = "genshin_global" };
            var coordinatorA = new GameInstallCoordinator();
            var coordinatorB = new GameInstallCoordinator();
            using var crossFirst = await coordinatorA.AcquireAsync(crossIdentity);
            var crossQueued = coordinatorB.AcquireAsync(crossIdentity with { GameBiz = "genshin_cn" });
            await Task.Delay(40);
            check("Named path lock serializes independent coordinator instances",
                !crossQueued.IsCompleted && coordinatorB.IsPathBusy(crossPath));
            crossFirst.Dispose();
            using var crossSecond = await crossQueued;
            check("Product task lookup matches GameBiz server identities",
                coordinatorB.HasActiveTaskForProduct("genshin"));
            crossSecond.Dispose();

            check("Space estimate includes predownload cache bytes",
                InstallSpaceService.Estimate(install, 10, 0, cacheBytes: 20, predownloadOnly: true,
                    reservedBytes: 3).RequiredBytes == 23);
            var reusePlan = new ChunkDownloadPlan { InstallPath = install, Files = new()
            {
                new() { Size = 200, IsFinished = true, Chunks = new() { new() { CompressedSize = 80 } } },
                new() { Size = 100, Chunks = new() { new() { CompressedSize = 30 } } },
            } };
            var remaining = InstallSpaceService.EstimateChunkRemainder(reusePlan);
            check("Verified hardlinks are excluded from installation space", remaining.DownloadBytes == 30 && remaining.UncompressedBytes == 100 && remaining.RequiredBytes == remaining.ReservedBytes + 130);
            reusePlan.Files[0].IsFinished = false;
            var unlinked = InstallSpaceService.EstimateChunkRemainder(reusePlan);
            check("Failed or unverified reuse still requires disk space", unlinked.RequiredBytes == unlinked.ReservedBytes + 410);
            reusePlan.Files.ForEach(x => x.IsFinished = true);
            var allReused = InstallSpaceService.EstimateChunkRemainder(reusePlan);
            check("Fully reused installation reserves only operational headroom", allReused.RequiredBytes == allReused.ReservedBytes);

            await RunResumableDownloadFixturesAsync(root, check);
            await RunArchiveFixturesAsync(root, check);
            await RunIpcFixturesAsync(root, check);
            await RunUninstallFixturesAsync(root, check);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static async Task RunResumableDownloadFixturesAsync(string root, Action<string, bool> check)
    {
        var data = Encoding.UTF8.GetBytes("resumable-download-fixture");
        var hash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(data));
        var url = "https://fixture.invalid/resource.bin";

        async Task Run(string name, Func<HttpRequestMessage, int, HttpResponseMessage> responseFactory,
            Action<string>? prepare = null, int maxRetries = 0)
        {
            var target = Path.Combine(root, name + ".bin");
            prepare?.Invoke(target);
            using var handler = new FixtureHttpHandler(responseFactory);
            using var client = new HttpClient(handler);
            try
            {
                await ResumableDownloadService.DownloadAsync(client, url, target, data.Length, hash,
                    progress: null, limiter: new DownloadRateLimiter(), maxRetries: maxRetries);
                check(name, File.ReadAllBytes(target).SequenceEqual(data));
            }
            catch
            {
                check(name, false);
            }
        }

        await Run("HTTP 206 resumes a validated partial", (request, _) =>
        {
            var start = request.Headers.Range?.Ranges.FirstOrDefault()?.From ?? 0;
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data[(int)start..]),
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, data.Length - 1, data.Length);
            return response;
        }, target =>
        {
            var part = target + ".part";
            File.WriteAllBytes(part, data[..5]);
            File.WriteAllText(part + ".json", $"{{\"url\":\"{url}\",\"expectedLength\":{data.Length}}}");
        });

        await Run("HTTP 200 restarts a server that ignores Range", (_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }, target =>
        {
            File.WriteAllBytes(target + ".part", data[..4]);
            File.WriteAllText(target + ".part.json", $"{{\"url\":\"{url}\",\"expectedLength\":{data.Length}}}");
        });

        var rangeAttempts = 0;
        await Run("HTTP 416 discards an invalid partial and retries", (_, _) =>
        {
            rangeAttempts++;
            return rangeAttempts == 1
                ? new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        }, target =>
        {
            File.WriteAllBytes(target + ".part", data[..3]);
            File.WriteAllText(target + ".part.json", $"{{\"url\":\"{url}\",\"expectedLength\":{data.Length}}}");
        }, maxRetries: 1);

        var changedAttempts = 0;
        await Run("Remote ETag change restarts from byte zero", (request, _) =>
        {
            changedAttempts++;
            if (changedAttempts == 1)
            {
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(data[3..]),
                };
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(3, data.Length - 1, data.Length);
                response.Headers.ETag = new EntityTagHeaderValue("\"new\"");
                return response;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        }, target =>
        {
            File.WriteAllBytes(target + ".part", data[..3]);
            File.WriteAllText(target + ".part.json",
                $"{{\"url\":\"{url}\",\"expectedLength\":{data.Length},\"eTag\":\"old\"}}");
        }, maxRetries: 1);

        var badTarget = Path.Combine(root, "bad-hash.bin");
        using (var handler = new FixtureHttpHandler((_, _) =>
                   new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }))
        using (var client = new HttpClient(handler))
        {
            try
            {
                await ResumableDownloadService.DownloadAsync(client, url, badTarget, data.Length,
                    new string('0', 32), limiter: new DownloadRateLimiter(), maxRetries: 0);
                check("Bad hash is rejected", false);
            }
            catch (IOException)
            {
                check("Bad hash is rejected", !File.Exists(badTarget) && !File.Exists(badTarget + ".part"));
            }
        }
    }

    private static async Task RunArchiveFixturesAsync(string root, Action<string, bool> check)
    {
        var archiveRoot = Path.Combine(root, "archives");
        Directory.CreateDirectory(archiveRoot);
        var source = new byte[] { 1, 2, 3, 4, 5 };
        var expected = new byte[] { 1, 2, 9, 4, 5 };
        var delta = Encoding.ASCII.GetBytes("HDIFF13&\0")
            .Concat(new byte[] { 5, 5, 1, 3, 0, 3, 0, 1, 0, 0, 0, 0, 0, 5, 1, 192, 1, 6 }).ToArray();
        var diffRoot = Path.Combine(archiveRoot, "diff");
        Directory.CreateDirectory(diffRoot);
        var diffZip = Path.Combine(archiveRoot, "diff.zip");
        var map = JsonSerializer.Serialize(new
        {
            diff_map = new[]
            {
                new
                {
                    source_file_name = "data/source.bin",
                    source_file_md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(source)),
                    source_file_size = source.Length,
                    target_file_name = "data/result.bin",
                    target_file_md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(expected)),
                    target_file_size = expected.Length,
                    patch_file_name = "data/result.bin.hdiff",
                    patch_file_md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(delta)),
                    patch_file_size = delta.Length,
                },
            },
        });
        WriteZip(diffZip, new Dictionary<string, byte[]>
        {
            ["data/source.bin"] = source,
            ["data/result.bin.hdiff"] = delta,
            ["hdiffmap.json"] = Encoding.UTF8.GetBytes(map),
        });
        await ArchiveInstallService.ExtractAsync(new[] { diffZip }, diffRoot, default);
        check("Official snake_case hdiff map applies a real patch",
            File.ReadAllBytes(Path.Combine(diffRoot, "data/result.bin")).SequenceEqual(expected));
        check("Successful hdiff map is removed only after validation",
            !File.Exists(Path.Combine(diffRoot, "hdiffmap.json")));

        var badRoot = Path.Combine(archiveRoot, "bad-diff");
        Directory.CreateDirectory(badRoot);
        var badZip = Path.Combine(archiveRoot, "bad-diff.zip");
        WriteZip(badZip, new Dictionary<string, byte[]>
        {
            ["data/source.bin"] = source,
            ["hdiffmap.json"] = Encoding.UTF8.GetBytes("{\"diff_map\":[]}"),
        });
        try
        {
            await ArchiveInstallService.ExtractAsync(new[] { badZip }, badRoot, default);
            check("Empty hdiff map is rejected", false);
        }
        catch (InvalidDataException)
        {
            check("Empty hdiff map is rejected", File.Exists(Path.Combine(badRoot, "hdiffmap.json")));
        }

        var tarRoot = Path.Combine(archiveRoot, "tar");
        Directory.CreateDirectory(tarRoot);
        var tarPath = Path.Combine(archiveRoot, "fixture.tar");
        await using (var stream = File.Create(tarPath))
        {
            using var writer = new TarWriter(stream, leaveOpen: true);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "nested/tar.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("tar fixture")),
            };
            writer.WriteEntry(entry);
        }
        await ArchiveInstallService.ExtractAsync(new[] { tarPath }, tarRoot, default);
        check("TAR extraction closes the temporary output before promotion",
            File.ReadAllText(Path.Combine(tarRoot, "nested/tar.txt")) == "tar fixture");
    }

    private static async Task RunIpcFixturesAsync(string root, Action<string, bool> check)
    {
        var coordinator = new GameInstallCoordinator();
        var pipeName = "glp-b1-" + Guid.NewGuid().ToString("N");
        await using var server = new GameInstallIpcServer(coordinator, pipeName, Environment.ProcessId);
        server.Start();
        var identity = new GameInstallIdentity("genshin_global", Path.Combine(root, "ipc"), null, "6.0.0",
            GameDownloadMode.Chunk, Array.Empty<string>(), "global");
        using var lease = await coordinator.AcquireAsync(identity);
        lease.SetController(async command =>
        {
            if (command.Equals("continue", StringComparison.OrdinalIgnoreCase))
                await Task.Delay(350);
            return new GameInstallControlResult(true);
        });
        await Task.Delay(60);
        var continueTask = GameInstallIpcClient.SendCommandAsync(lease.TaskId, "continue", pipeName,
            Environment.ProcessId);
        await Task.Delay(40);
        var queryStarted = DateTime.UtcNow;
        GameInstallTaskSnapshot[]? tasks = null;
        try
        {
            tasks = await GameInstallIpcClient.GetTasksAsync(pipeName, Environment.ProcessId)
                .WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }
        var queryTime = DateTime.UtcNow - queryStarted;
        check("IPC status remains responsive while a control command is running",
            tasks?.Any(x => x.TaskId == lease.TaskId) == true && queryTime < TimeSpan.FromMilliseconds(250));
        var control = await continueTask;
        check("IPC control returns a successful result", control?.Success == true);
        var rejected = await GameInstallIpcClient.GetTasksAsync(pipeName, Environment.ProcessId - 1);
        check("IPC rejects an unbound parent identity", rejected == null);
    }

    private static async Task RunUninstallFixturesAsync(string root, Action<string, bool> check)
    {
        var install = Path.Combine(root, "uninstall-game");
        Directory.CreateDirectory(Path.Combine(install, "Screenshots"));
        Directory.CreateDirectory(Path.Combine(install, "UserData"));
        File.WriteAllBytes(Path.Combine(install, "YuanShen.exe"), new byte[] { 1 });
        File.WriteAllText(Path.Combine(install, "Screenshots", "shot.png"), "shot");
        File.WriteAllText(Path.Combine(install, "UserData", "profile.dat"), "profile");

        var oldDirectory = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(root);
            var data = new DataModel();
            data.SetGamePath("genshin_cn", install);
            var session = new LauncherSession(data);
            var coordinator = new GameInstallCoordinator();
            var service = new GameUninstallService(session, coordinator);

            var unknown = Path.Combine(root, "unregistered");
            Directory.CreateDirectory(unknown);
            try
            {
                await service.UninstallAsync("genshin_cn", unknown);
                check("Uninstall rejects an unregistered path", false);
            }
            catch (InvalidOperationException) { check("Uninstall rejects an unregistered path", Directory.Exists(unknown)); }

            var nested = Path.Combine(install, "nested-server");
            Directory.CreateDirectory(nested);
            data.SetGamePath("genshin_global", nested);
            try
            {
                await service.UninstallAsync("genshin_cn", install);
                check("Uninstall rejects nested server ownership", false);
            }
            catch (InvalidOperationException) { check("Uninstall rejects nested server ownership", Directory.Exists(install)); }
            data.SetGamePath("genshin_global", string.Empty);

            data.SetGamePath("genshin_cn", install);
            var identity = new GameInstallIdentity("genshin_cn", install, null, null, GameDownloadMode.Auto,
                Array.Empty<string>(), "cn");
            using var busy = await coordinator.AcquireAsync(identity);
            try
            {
                await service.UninstallAsync("genshin_cn", install);
                check("Uninstall refuses an active install task", false);
            }
            catch (InvalidOperationException) { check("Uninstall refuses an active install task", Directory.Exists(install)); }
            busy.Dispose();

            var backupFailurePath = Path.Combine(root, "backup-failure");
            File.WriteAllText(backupFailurePath, "not a directory");
            var failingService = new GameUninstallService(session, coordinator, _ => backupFailurePath);
            try
            {
                await failingService.UninstallAsync("genshin_cn", install,
                    new GameUninstallOptions(BackupScreenshots: true, RemoveUserData: false));
                check("Backup failure prevents recursive deletion", false);
            }
            catch (IOException) { check("Backup failure prevents recursive deletion", Directory.Exists(install)); }

            var result = await service.UninstallAsync("genshin_cn", install,
                new GameUninstallOptions(BackupScreenshots: true, RemoveUserData: false));
            check("Uninstall removes only the registered install root", !Directory.Exists(install));
            check("Uninstall reports a backup when preserved data exists",
                result.ScreenshotBackupPath != null && Directory.Exists(result.ScreenshotBackupPath));
        }
        finally
        {
            Directory.SetCurrentDirectory(oldDirectory);
        }
    }

    private static void WriteZip(string path, IReadOnlyDictionary<string, byte[]> entries)
    {
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, bytes) in entries)
        {
            using var output = archive.CreateEntry(name).Open();
            output.Write(bytes);
        }
    }

    private sealed class FixtureHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _factory;
        private int _requests;

        public FixtureHttpHandler(Func<HttpRequestMessage, int, HttpResponseMessage> factory) => _factory = factory;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            var requestNumber = System.Threading.Interlocked.Increment(ref _requests);
            return Task.FromResult(_factory(request, requestNumber));
        }
    }
}
