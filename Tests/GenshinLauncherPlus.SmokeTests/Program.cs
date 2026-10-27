using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading;
using Google.Protobuf;
using GenShin_Launcher_Plus.Models.Sophon;
using ZstdSharp;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Service;

var failures = new List<string>();
if (args.Length == 2 && args[0] == "--desktop-host")
    return DesktopInteractionHost.Run(args[1]);
var checks = 0;
if (args.Length == 2 && args[0] == "--gacha-cache")
    return await GachaCacheVerification.RunAsync(args[1]);
if (args.Length >= 2 && args[0] == "--browser-windows")
    return BrowserWindowVerification.Run(args[1], args.Length > 2 ? args[2] : null, args.Length > 3 ? args[3] : null);
if (args.Length == 2 && args[0] == "--ui-runtime")
    return RuntimeUiVerification.Run(args[1]);
if (args.Length == 2 && args[0] == "--account-verification")
    return AccountVerification.Run(args[1]);
if (args.Length == 2 && args[0] == "--community-records")
    return await AccountVerification.VerifyRecordsAsync(args[1]);
if (args.Length == 2 && args[0] == "--live-download")
    return await LiveDownloadVerification.RunAsync(args[1]);
var checkResults = new List<object>();
if (args.Length == 2 && args[0] == "--review-lock-owner")
{
    using var lease = await new GameInstallCoordinator().AcquireAsync(new GameInstallIdentity(
        "genshin_cn", args[1], null, null, GameDownloadMode.Chunk, Array.Empty<string>()));
    Console.WriteLine("acquired");
    await System.Threading.Tasks.Task.Delay(Timeout.Infinite);
    return 0;
}
if (args.Length == 2 && args[0] == "--ui-preview")
    return UiPreview.Run(args[1]);
if (args.Length == 2 && args[0] == "--ui-map")
{
    Console.WriteLine("Wrote " + UiFeatureMap.Write(args[1]));
    return 0;
}
if (args.Length >= 2 && args[0] == "--ui-layout")
{
    int width = args.Length > 2 && int.TryParse(args[2], out int w) ? w : 1280;
    int height = args.Length > 3 && int.TryParse(args[3], out int h) ? h : 800;
    int depth = args.Length > 4 && int.TryParse(args[4], out int d) ? d : 3;
    return UiLayoutDump.Run(args[1], width, height, depth);
}
if (args.Length == 2 && args[0] == "--review-lock-probe")
{
    using var deadline = new CancellationTokenSource(500);
    try
    {
        using var lease = await new GameInstallCoordinator().AcquireAsync(new GameInstallIdentity(
            "genshin_cn", args[1], null, null, GameDownloadMode.Chunk, Array.Empty<string>()), deadline.Token);
        return 1;
    }
    catch (OperationCanceledException) { return 0; }
}

void RejectsInvalidManifest(string name, byte[] bytes, SophonDownloadUrl url, SophonManifestFileInfo info)
{
    try
    {
        HoYoPlayApiService.DecodeManifest(bytes, url, info);
        failures.Add(name);
    }
    catch (InvalidDataException) { }
}

void Check(string name, bool condition)
{
    checks++;
    checkResults.Add(new { name, passed = condition });
    if (!condition) failures.Add(name);
}

var genshinGlobal = new GameBiz("genshin_global");
var signedUrl = new SophonDownloadUrl { UrlPrefix = "https://example.com/chunks/", UrlSuffix = "token=a%2Bb&expires=123" };
Check("Sophon preserves signed URL suffix", signedUrl.BuildUrl("file") == "https://example.com/chunks/file?token=a%2Bb&expires=123");
signedUrl.UrlSuffix = "";
Check("Sophon escapes file identifiers", signedUrl.BuildUrl("file #1") == "https://example.com/chunks/file%20%231");

var manifestBytes = new SophonChunkManifest
{
    Chuncks = { new SophonChunkFile { File = "game.exe", Size = 3 } },
}.ToByteArray();
using var compressor = new Compressor();
var compressed = compressor.Wrap(manifestBytes).ToArray();
var manifestUrl = new SophonDownloadUrl { Compression = 1 };
var manifestInfo = new SophonManifestFileInfo
{
    CompressedSize = compressed.Length, UncompressedSize = manifestBytes.Length,
    Checksum = Convert.ToHexString(MD5.HashData(manifestBytes)),
};
Check("Sophon validates and parses compressed manifest",
    HoYoPlayApiService.DecodeManifest(compressed, manifestUrl, manifestInfo).Chuncks[0].File == "game.exe");
manifestInfo.Checksum = new string('0', 32);
RejectsInvalidManifest("Reject checksum mismatch", compressed, manifestUrl, manifestInfo);
manifestInfo.Checksum = Convert.ToHexString(MD5.HashData(manifestBytes));
manifestInfo.UncompressedSize--;
RejectsInvalidManifest("Reject oversized decompression", compressed, manifestUrl, manifestInfo);
manifestInfo.UncompressedSize++;
manifestInfo.CompressedSize++;
RejectsInvalidManifest("Reject truncated download", compressed, manifestUrl, manifestInfo);
manifestInfo.CompressedSize = manifestBytes.Length;
manifestUrl.Compression = 0;
Check("Sophon supports uncompressed manifest",
    HoYoPlayApiService.DecodeManifest(manifestBytes, manifestUrl, manifestInfo).Chuncks.Count == 1);

var pathRoot = Path.Combine(Path.GetTempPath(), "glp-path-check");
Check("Manifest rejects parent traversal", HoYoPlayApiService.ResolveSafeChildPath(pathRoot, "../outside") == null);
Check("Manifest rejects alternate data streams", HoYoPlayApiService.ResolveSafeChildPath(pathRoot, "game.exe:payload") == null);
Check("Manifest accepts nested resource", HoYoPlayApiService.ResolveSafeChildPath(pathRoot, "data/resource") == Path.Combine(pathRoot, "data", "resource"));
var configFixture = JsonSerializer.Deserialize<HoYoApiResponse<GameConfigResponse>>(
    """{"retcode":0,"data":{"launch_configs":[{"game":{"id":"test"},"game_screenshot_dir":"data/screenshots","audio_pkg_scan_dir":"audio.txt"}]}}""");
Check("Game config parses screenshot directory", configFixture?.Data?.LaunchConfigs?[0].ScreenshotDirectory == "data/screenshots");
Check("GameBiz parses game", genshinGlobal.Game == "genshin");
Check("GameBiz parses server", genshinGlobal.Server == "global");
Check("GameBiz identifies global", genshinGlobal.IsGlobalServer());
Check("GameBiz identifies known value", genshinGlobal.IsKnown());
Check("GameBiz rejects unknown value", !new GameBiz("unknown_cn").IsKnown());

Check("IP region recognizes China", ApiRegionService.IsChinaCountry("\u4e2d\u56fd"));
Check("IP region rejects non-China", !ApiRegionService.IsChinaCountry("United States"));
Check("CN game selects mihoyo metadata API", HoYoPlayGameMap.GetApiBaseUrl("genshin_cn").Contains("mihoyo.com", StringComparison.Ordinal));
Check("Global game selects hoyoverse metadata API", HoYoPlayGameMap.GetApiBaseUrl("genshin_global").Contains("hoyoverse.com", StringComparison.Ordinal));
Check("Global game selects hoyoverse downloader", HoYoPlayGameMap.GetSophonBaseUrl("starrail_global").Contains("hoyoverse.com", StringComparison.Ordinal));
Check("China IP selects mihoyo artwork API", HoYoPlayGameMap.GetRegionalArtworkApiBaseUrl(true).Contains("mihoyo.com", StringComparison.Ordinal));
Check("Overseas IP selects hoyoverse artwork API", HoYoPlayGameMap.GetRegionalArtworkApiBaseUrl(false).Contains("hoyoverse.com", StringComparison.Ordinal));
Check("China artwork uses matching CN game ids", HoYoPlayGameMap.GetRegionalArtworkGameBiz("genshin_global", true) == "genshin_cn");
Check("Overseas artwork uses matching global game ids", HoYoPlayGameMap.GetRegionalArtworkGameBiz("genshin_cn", false) == "genshin_global");
Check("HoYoPlay biz maps to app biz", HoYoPlayGameMap.ToAppBiz("hk4e_global") == "genshin_global");
Check("API routing normalizes game biz casing", HoYoPlayGameMap.GetApiBaseUrl("Genshin_Global").Contains("hoyoverse.com", StringComparison.Ordinal));

foreach (var game in new[] { "genshin", "starrail", "zzz", "honkai3" })
{
    var cnBiz = $"{game}_cn";
    var globalBiz = $"{game}_global";
    Check($"{game} CN metadata stays on mihoyo", HoYoPlayGameMap.GetApiBaseUrl(cnBiz).Contains("mihoyo.com", StringComparison.Ordinal));
    Check($"{game} global metadata stays on hoyoverse", HoYoPlayGameMap.GetApiBaseUrl(globalBiz).Contains("hoyoverse.com", StringComparison.Ordinal));
    Check($"{game} global Sophon stays on hoyoverse", HoYoPlayGameMap.GetSophonBaseUrl(globalBiz).Contains("hoyoverse.com", StringComparison.Ordinal));
    Check($"{game} CN launcher id matches artwork host", HoYoPlayGameMap.GetLauncherId(cnBiz) == "jGHBHlcOq1");
    Check($"{game} global launcher id matches artwork host", HoYoPlayGameMap.GetLauncherId(globalBiz) == "VYTpXlbWo8");
    Check($"{game} API ids are mapped", !string.IsNullOrWhiteSpace(HoYoPlayGameMap.GetApiGameId(cnBiz)) && !string.IsNullOrWhiteSpace(HoYoPlayGameMap.GetApiGameId(globalBiz)));
}

const string globalContentFixture = """
{"retcode":0,"message":"OK","data":{"content":{"banners":[{"image":{"url":"https://example.com/banner.jpg","link":"https://example.com/event"}}],"posts":[{"id":"1","type":"POST_TYPE_ACTIVITY","title":"Global post","link":"https://example.com/post","date":"2026-08-20"}]}}}
""";
var parsedContent = JsonSerializer.Deserialize<HoYoApiResponse<GameContentResponse>>(globalContentFixture);
Check("Global content fixture parses banner", parsedContent?.Data?.Content?.Banners?[0].Image?.Url?.EndsWith("banner.jpg", StringComparison.Ordinal) == true);
Check("Global content fixture parses post", parsedContent?.Data?.Content?.Posts?[0].Title == "Global post");

const string globalBranchFixture = """
{"retcode":0,"message":"OK","data":{"game_branches":[{"game":{"id":"gopR6Cufr3","biz":"hk4e_global"},"main":{"package_id":"pkg","branch":"main","password":"secret","tag":"7.0.0","diff_tags":[],"categories":[]}}]}}
""";
var parsedBranch = JsonSerializer.Deserialize<HoYoApiResponse<GameBranchResponse>>(globalBranchFixture);
Check("Global branch fixture parses version", parsedBranch?.Data?.GameBranches?[0].Main?.Tag == "7.0.0");

var searchFixtureRoot = Path.Combine(Path.GetTempPath(), "glp-search-smoke-" + Guid.NewGuid().ToString("N"));
try
{
    var profile = GameProfiles.FindById("starrail")!;
    var unknownPath = Path.Combine(searchFixtureRoot, "Star Rail copy");
    Directory.CreateDirectory(unknownPath);
    File.WriteAllBytes(Path.Combine(unknownPath, profile.CnExeName), new byte[] { 0 });
    var slicePath = Path.Combine(searchFixtureRoot, "resume.tmp");
    File.WriteAllBytes(slicePath, new byte[] { 0, 1, 2, 3, 4 });
    var sliceHash = Convert.ToHexString(MD5.HashData(new byte[] { 1, 2, 3 }));
    Check("Resume accepts verified slice", await GameInstallService.VerifyFileSliceMD5Async(slicePath, 1, 3, sliceHash, CancellationToken.None));
    File.WriteAllBytes(slicePath, new byte[] { 0, 1, 9, 3, 4 });
    Check("Resume rejects same-length corruption", !await GameInstallService.VerifyFileSliceMD5Async(slicePath, 1, 3, sliceHash, CancellationToken.None));
    Check("Resume rejects missing checksum", !await GameInstallService.VerifyFileSliceMD5Async(slicePath, 1, 3, "", CancellationToken.None));
    Check("Resume rejects truncated slice", !await GameInstallService.VerifyFileSliceMD5Async(slicePath, 3, 3, sliceHash, CancellationToken.None));
    Check("Resume rejects overflowing range", !await GameInstallService.VerifyFileSliceMD5Async(slicePath, long.MaxValue, 3, sliceHash, CancellationToken.None));
    var completeBytes = new byte[] { 1, 2, 3, 4, 5 };
    var completeHash = Convert.ToHexString(MD5.HashData(completeBytes));
    var completeChunk = compressor.Wrap(completeBytes).ToArray();
    using var retryHandler = new RetryHandler(compressor.Wrap(new byte[] { 1, 2 }).ToArray(), completeChunk);
    using var fakeClient = new System.Net.Http.HttpClient(retryHandler);
    var targetFile = new ChunkDownloadFile
    {
        FullPath = Path.Combine(searchFixtureRoot, "download.bin"), RelativePath = "download.bin",
        InstallPath = searchFixtureRoot, Size = completeBytes.Length, MD5 = completeHash,
        Chunks = { new ChunkInfo
        {
            Id = "fixture", Url = "https://example.com/fixture", Offset = 0,
            UncompressedSize = completeBytes.Length, CompressedSize = completeChunk.Length,
            UncompressedMD5 = completeHash,
        } },
    };
    File.WriteAllBytes(targetFile.FullPath + "_tmp", new byte[] { 9, 9, 9, 9, 9 });
    // This isolated download path does not access session/configuration state.
    var installService = new GameInstallService(null!);
    await installService.DownloadChunksToFileAsync(fakeClient, targetFile, CancellationToken.None);
    Check("Download retries incomplete chunk", retryHandler.Requests == 2);
    Check("Retry overwrites partial bytes at original offset",
        Convert.ToHexString(MD5.HashData(File.ReadAllBytes(targetFile.FullPath))) == completeHash);
    Check("Same-name exe without server evidence is not auto-registered",
        !GameStateService.IsGameInstalled(unknownPath, profile, new GameBiz("starrail_global")));
    Check("Explicit same-name hard-link path remains usable",
        GameStateService.IsGameInstalled(
            unknownPath,
            profile,
            new GameBiz("starrail_global"),
            trustExplicitPath: true));

    File.WriteAllText(Path.Combine(unknownPath, "config.ini"), "game_biz=hkrpg_global\n");
    Check("game_biz identifies global client", GameSearchService.DetectServerFromConfig(unknownPath) == "global");
    Check("Identified same-name global client is accepted",
        GameStateService.IsGameInstalled(unknownPath, profile, new GameBiz("starrail_global")));

    var suffixPath = Path.Combine(searchFixtureRoot, "Star Rail (cn)");
    Directory.CreateDirectory(suffixPath);
    File.WriteAllBytes(Path.Combine(suffixPath, profile.CnExeName), new byte[] { 0 });
    Check("Launcher directory suffix identifies CN client", GameSearchService.DetectServerFromConfig(suffixPath) == "cn");
}
finally
{
    try { if (Directory.Exists(searchFixtureRoot)) Directory.Delete(searchFixtureRoot, recursive: true); } catch { }
}

var commandLine = new CommandLineBuilder()
    .AppendIf("-popupwindow", true)
    .Append("-screen-width", 1920)
    .Append("-screen-height", 1080)
    .AppendIf("-unused", false)
    .Build();

Check("CommandLineBuilder includes enabled flags", commandLine.Contains("-popupwindow", StringComparison.Ordinal));
Check("CommandLineBuilder includes values", commandLine.Contains("-screen-width 1920", StringComparison.Ordinal));
Check("CommandLineBuilder excludes disabled flags", !commandLine.Contains("-unused", StringComparison.Ordinal));

Check("Install operation exposes pre-download", GameInstallOperation.PreDownload.ToString() == "PreDownload");
Check("Install operation exposes integrity verification", GameInstallOperation.Verify.ToString() == "Verify");
Check("Install operation exposes repair", GameInstallOperation.Repair.ToString() == "Repair");

var healthyVerification = new GameResourceVerificationResult { TotalFiles = 3, ValidFiles = 3 };
Check("Verification result reports healthy resources", healthyVerification.IsHealthy);
var brokenVerification = new GameResourceVerificationResult { TotalFiles = 3, ValidFiles = 1, MissingFiles = 1, InvalidFiles = 1 };
Check("Verification result reports missing or invalid resources", !brokenVerification.IsHealthy);

await ReuseTests.RunAsync(Check);
await B1Tests.RunAsync(Check);
await B2Tests.RunAsync(Check);
await B3Tests.RunAsync(Check);
await B4Tests.RunAsync(Check);
await AuthTests.RunAsync(Check);
await NoticesTests.RunAsync(Check);
await GachaPlusTests.RunAsync(Check);
await WishImageTests.RunAsync(Check);
await LauncherRegressionTests.RunAsync(Check);
await BeyondTests.RunAsync(Check);
await TimePlusTests.RunAsync(Check);
await PlayTimeStatisticsTests.RunAsync(Check);
AccountInfoTests.Run(Check);
await GraphicsTests.RunAsync(Check);
await BackgroundTasksTests.RunAsync(Check);
await B5Tests.RunAsync(Check);
await B6Tests.RunAsync(Check);
await B7Tests.RunAsync(Check);
await B8Tests.RunAsync(Check);
await ReviewFixTests.RunAsync(Check);
InstallProtocolTests.Run(Check);
await LibraryTests.RunAsync(Check);
ReservationTests.Run(Check);
FeatureCatalogTests.Run(Check);
FeaturePreviewTests.Run(Check);

if (args.Length == 2 && args[0] == "--report")
{
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[1]))!);
    File.WriteAllText(args[1], JsonSerializer.Serialize(new { timestamp = DateTimeOffset.UtcNow, checks, failures, results = checkResults }, new JsonSerializerOptions { WriteIndented = true }));
}
if (failures.Count == 0)
{
    Console.WriteLine($"Smoke tests passed ({checks} checks).");
    return 0;
}

Console.Error.WriteLine("Smoke test failures: " + string.Join(", ", failures));
return 1;
