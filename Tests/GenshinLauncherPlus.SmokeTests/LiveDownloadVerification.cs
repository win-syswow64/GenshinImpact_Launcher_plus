using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;

// Explicit opt-in integration check. Never installs or runs the downloaded game.
internal static class LiveDownloadVerification
{
    private sealed record Result(string Game, string Stage, string Status, string Detail);

    public static async Task<int> RunAsync(string output)
    {
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        var results = new List<Result>();
        void Record(string game, string stage, bool passed, string detail)
        {
            results.Add(new(game, stage, passed ? "PASS" : "FAIL", detail));
            Console.WriteLine($"{game} {stage}: {(passed ? "PASS" : "FAIL")} {detail}");
            File.WriteAllText(Path.Combine(output, "live-download.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        }
        using var handler = new CountingHandler();
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        foreach (var biz in GameProfiles.All.SelectMany(x => x.GetSupportedServers()).Distinct())
        {
            string stage = "metadata";
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
                var ct = deadline.Token;
                var configTask = HoYoPlayApiService.GetGameConfigAsync(biz.Value, ct);
                var packageTask = HoYoPlayApiService.GetGamePackageAsync(biz.Value, ct);
                var branchTask = HoYoPlayApiService.GetGameBranchAsync(biz.Value, ct);
                await Task.WhenAll(configTask, packageTask, branchTask);
                var config = await configTask;
                var package = await packageTask;
                var branch = await branchTask;
                Record(biz.Value, stage, config != null && (package?.Main?.Major != null || branch?.Main != null),
                    $"config={config != null}, package={package?.Main?.Major?.Version ?? "none"}, branch={branch?.Main?.Tag ?? "none"}");
                if (branch?.Main == null)
                {
                    stage = "package-range";
                    var resource = package?.Main?.Major?.GamePackages?.FirstOrDefault(x => x.Size > 65536);
                    if (resource == null) { Record(biz.Value, stage, false, "No downloadable package"); continue; }
                    using var request = new HttpRequestMessage(HttpMethod.Get, resource.Url);
                    request.Headers.Range = new RangeHeaderValue(0, 65535);
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                    response.EnsureSuccessStatusCode();
                    await using var stream = await response.Content.ReadAsStreamAsync(ct);
                    var sample = new byte[65536];
                    await stream.ReadExactlyAsync(sample, ct);
                    await File.WriteAllBytesAsync(Path.Combine(output, biz.Value + "-package-prefix.bin"), sample, ct);
                    Record(biz.Value, stage, response.StatusCode == HttpStatusCode.PartialContent, "Read 65536 bytes; full package checksum/install not tested");
                    continue;
                }
                stage = "manifest";
                var build = await HoYoPlayApiService.GetSophonChunkBuildAsync(biz.Value, branch.Main, ct: ct);
                var manifestInfo = build?.Manifests?.Where(x => x.Manifest.CompressedSize <= 32 * 1024 * 1024)
                    .OrderBy(x => x.Manifest.CompressedSize).FirstOrDefault();
                if (manifestInfo == null) { Record(biz.Value, stage, false, "No manifest within 32 MiB verification limit"); continue; }
                var manifest = await HoYoPlayApiService.DownloadChunkManifestAsync(manifestInfo.ManifestDownload, manifestInfo.Manifest, ct);
                if (manifest == null) { Record(biz.Value, stage, false, "Manifest download/validation failed"); continue; }
                Record(biz.Value, stage, true, $"Decoded {manifest.Chuncks.Count} entries; manifest compressed bytes={manifestInfo.Manifest.CompressedSize}");
                var sampleFile = manifest.Chuncks.Where(x => !x.IsFolder && x.Size > 0 && x.Size <= 2 * 1024 * 1024 && x.Chunks.Count > 0)
                    .OrderByDescending(x => x.Size >= 128 * 1024).ThenBy(x => x.Size).FirstOrDefault();
                if (sampleFile == null) { Record(biz.Value, "chunk", false, "No complete file within 2 MiB verification limit"); continue; }
                string gameRoot = Path.Combine(output, biz.Value);
                Directory.CreateDirectory(gameRoot);
                var file = new ChunkDownloadFile {
                    InstallPath = gameRoot, RelativePath = "sample.bin", FullPath = Path.Combine(gameRoot, "sample.bin"),
                    Size = sampleFile.Size, MD5 = sampleFile.Md5,
                    Chunks = sampleFile.Chunks.Select(x => new ChunkInfo {
                        Id = x.Id, Url = manifestInfo.ChunkDownload.BuildUrl(x.Id), Offset = x.Offset,
                        CompressedSize = x.CompressedSize, UncompressedSize = x.UncompressedSize,
                        CompressedMD5 = x.CompressedMd5, UncompressedMD5 = x.UncompressedMd5
                    }).ToList()
                };
                stage = "chunk";
                var installer = new GameInstallService(null!);
                await installer.DownloadChunksToFileAsync(client, file, ct);
                Record(biz.Value, stage, Matches(file.FullPath, file.Size, file.MD5), $"Complete official file, {file.Size} bytes; MD5 verified");
                stage = "repair";
                await File.WriteAllBytesAsync(file.FullPath, new byte[] { 0 }, ct);
                file.IsFinished = false;
                await installer.DownloadChunksToFileAsync(client, file, ct);
                Record(biz.Value, stage, Matches(file.FullPath, file.Size, file.MD5), "Replaced corrupted sample and verified MD5");
                var chunk = file.Chunks.OrderByDescending(x => x.CompressedSize).First();
                if (chunk.CompressedSize <= 65536)
                {
                    results.Add(new(biz.Value, "resume", "NOT_TESTED", "Sample chunk too small for interruption"));
                    continue;
                }
                stage = "resume";
                string resumed = Path.Combine(gameRoot, "resumed.chunk");
                // A unique name ensures this run interrupts real network I/O.
                resumed += "." + Guid.NewGuid().ToString("N");
                using (var pause = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    try
                    {
                        await ResumableDownloadService.DownloadAsync(client, chunk.Url, resumed, chunk.CompressedSize,
                            chunk.CompressedMD5, pause.Token, count => { if (count > 0) pause.Cancel(); }, maxRetries: 0);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                }
                long partial = File.Exists(resumed + ".part") ? new FileInfo(resumed + ".part").Length : 0;
                int before = handler.RangeRequests;
                await ResumableDownloadService.DownloadAsync(client, chunk.Url, resumed, chunk.CompressedSize, chunk.CompressedMD5, ct, maxRetries: 1);
                Record(biz.Value, stage, partial > 0 && partial < chunk.CompressedSize && handler.RangeRequests > before &&
                    Matches(resumed, chunk.CompressedSize, chunk.CompressedMD5), $"Retained {partial} bytes; Range sent={handler.RangeRequests > before}; final MD5 verified");
            }
            catch (Exception ex) { Record(biz.Value, stage, false, ex.GetType().Name); }
        }
        File.WriteAllText(Path.Combine(output, "live-download.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        return results.Any(x => x.Status == "FAIL") ? 1 : 0;
    }

    private static bool Matches(string path, long length, string md5) => !string.IsNullOrWhiteSpace(md5) &&
        File.Exists(path) && new FileInfo(path).Length == length &&
        Convert.ToHexString(MD5.HashData(File.ReadAllBytes(path))).Equals(md5, StringComparison.OrdinalIgnoreCase);

    private sealed class CountingHandler : DelegatingHandler
    {
        public int RangeRequests;
        public CountingHandler() : base(new HttpClientHandler()) { }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.Range != null) RangeRequests++;
            return base.SendAsync(request, ct);
        }
    }
}
