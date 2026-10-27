using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Models.Sophon;
using GenShin_Launcher_Plus.ThirdParty.SnapHPatch;

namespace GenShin_Launcher_Plus.Service;

internal static class SophonPatchService
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(10) };
    internal sealed record PatchCacheEntry(string RelativePath, long Size, string MD5);
    internal sealed record Result(HashSet<string> CachedFiles, List<PatchTarget> Deletes)
    {
        public List<PatchCacheEntry> CachedPatches { get; } = new();
    }
    private sealed record Candidate(ChunkDownloadFile Target, PatchResource Patch, SophonDownloadUrl Download);

    public static async Task<Result> RunAsync(string gameBiz, GameBranchPackageInfo branch,
        string localVersion, ChunkDownloadPlan plan, bool predownload, Action<string> status, CancellationToken ct,
        Action<long, long>? progress = null)
    {
        var result = new Result(new(StringComparer.OrdinalIgnoreCase), new());
        if (string.IsNullOrEmpty(localVersion) || branch.DiffTags?.Contains(localVersion) != true) return result;
        try
        {
            var build = await HoYoPlayApiService.GetSophonPatchBuildAsync(gameBiz, branch, ct);
            if (build == null || build.Tag != plan.Version) return result;
            var targets = plan.Files.Where(f => !f.IsFinished).ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
            var candidates = new List<Candidate>();
            foreach (var manifest in build.Manifests.Where(m => plan.Files.Any(f => f.ManifestField == m.MatchingField)))
            {
                if (manifest.DiffDownload.Encryption != 0) continue;
                status("正在获取差分更新清单...");
                var patchManifest = await HoYoPlayApiService.GetPatchManifestAsync(manifest, ct);
                if (patchManifest.Deletes.TryGetValue(localVersion, out var deletes)) result.Deletes.AddRange(deletes);
                foreach (var file in patchManifest.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!targets.TryGetValue(file.Name, out var target) || file.Size != target.Size ||
                        !string.Equals(file.MD5, target.MD5, StringComparison.OrdinalIgnoreCase) ||
                        !file.Patches.TryGetValue(localVersion, out var patch) || !ValidPatch(patch)) continue;
                    if (!await OriginalIsValidAsync(plan.InstallPath, patch, ct)) continue;
                    candidates.Add(new(target, patch, manifest.DiffDownload));
                }
            }
            // One downloaded container can contain slices for several files.
            var groups = candidates.GroupBy(c => c.Download.BuildUrl(c.Patch.Id))
                .Where(group => group.All(c => c.Patch.Size == group.First().Patch.Size && c.Patch.MD5 == group.First().Patch.MD5))
                .Where(group => group.First().Patch.Size < group.Sum(c => c.Target.Chunks.Sum(chunk => chunk.CompressedSize))).ToList();
            long completedBytes = 0, totalBytes = groups.Sum(group => group.First().Patch.Size);
            foreach (var group in groups)
            {
                ct.ThrowIfCancellationRequested();
                var first = group.First();
                if (group.Any(c => c.Patch.Size != first.Patch.Size || c.Patch.MD5 != first.Patch.MD5)) continue;
                if (first.Patch.Size >= group.Sum(c => c.Target.Chunks.Sum(chunk => chunk.CompressedSize))) continue;
                try
                {
                    status(predownload ? "正在预下载差分资源..." : "正在应用差分更新...");
                    var cache = await DownloadContainerAsync(Client, plan.InstallPath, first.Patch, group.Key, ct,
                        bytes => { completedBytes += bytes; progress?.Invoke(completedBytes, totalBytes); });
                    var relativeCache = Path.GetRelativePath(plan.InstallPath, cache)
                        .Replace(Path.DirectorySeparatorChar, '/');
                    result.CachedPatches.Add(new PatchCacheEntry(relativeCache, first.Patch.Size, first.Patch.MD5));
                    foreach (var candidate in group)
                    {
                        if (predownload)
                            result.CachedFiles.Add(candidate.Target.RelativePath);
                        else if (await ApplyAsync(plan.InstallPath, candidate.Target, candidate.Patch,
                            candidate.Download.Compression != 0, cache, ct))
                            candidate.Target.IsFinished = true;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { Logger.Warn($"Patch failed, falling back to chunks: {ex.Message}", "Patch"); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Logger.Warn($"Patch unavailable, falling back to chunks: {ex.Message}", "Patch"); }
        return result;
    }

    internal static bool ValidPatch(PatchResource patch) =>
        CrossServerReuseService.IsMd5(patch.MD5) && patch.Size > 0 &&
        patch.Offset >= 0 && patch.Length > 0 && patch.Offset <= patch.Size - patch.Length;

    private static async Task<bool> OriginalIsValidAsync(string root, PatchResource patch, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(patch.OriginalName)) return true;
        var original = HoYoPlayApiService.ResolveSafeChildPath(root, patch.OriginalName);
        return original != null && CrossServerReuseService.IsSafePath(root, original) &&
            await MatchesAsync(original, patch.OriginalSize, patch.OriginalMD5, ct);
    }

    internal static async Task<bool> MatchesAsync(string path, long size, string md5, CancellationToken ct)
    {
        if (!CrossServerReuseService.IsMd5(md5) || !File.Exists(path)) return false;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            524288, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return file.Length == size && Convert.ToHexString(await MD5.HashDataAsync(file, ct)).Equals(md5, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> DownloadContainerAsync(HttpClient client, string root, PatchResource patch, string url,
        CancellationToken ct, Action<long> progress)
    {
        var cache = Path.Combine(root, "ldiff", patch.MD5.ToLowerInvariant());
        if (!CrossServerReuseService.IsSafePath(root, cache)) throw new IOException("Unsafe patch cache path.");
        if (await MatchesAsync(cache, patch.Size, patch.MD5, ct)) { progress(patch.Size); return cache; }
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        var temporary = cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using (var output = File.Create(temporary))
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            {
                var buffer = new byte[65536];
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    if (output.Length + read > patch.Size) throw new InvalidDataException("Patch download exceeds expected size.");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    progress(read);
                }
            }
            if (!await MatchesAsync(temporary, patch.Size, patch.MD5, ct)) throw new InvalidDataException("Patch checksum mismatch.");
            File.Move(temporary, cache, true);
            return cache;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static async Task<bool> ApplyAsync(string root, ChunkDownloadFile target, PatchResource patch,
        bool compression, string cache, CancellationToken ct)
    {
        if (!ValidPatch(patch) || !CrossServerReuseService.IsChild(root, target.FullPath) ||
            !CrossServerReuseService.IsSafePath(root, target.FullPath) ||
            !await MatchesAsync(cache, patch.Size, patch.MD5, ct)) return false;
        var originalPath = string.IsNullOrWhiteSpace(patch.OriginalName) ? null :
            HoYoPlayApiService.ResolveSafeChildPath(root, patch.OriginalName);
        if (!string.IsNullOrWhiteSpace(patch.OriginalName) &&
            (originalPath == null || !CrossServerReuseService.IsSafePath(root, originalPath))) return false;
        using var original = originalPath == null ? null :
            new FileStream(originalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (original != null)
        {
            if (original.Length != patch.OriginalSize || !CrossServerReuseService.IsMd5(patch.OriginalMD5) ||
                !Convert.ToHexString(await MD5.HashDataAsync(original, ct)).Equals(patch.OriginalMD5, StringComparison.OrdinalIgnoreCase)) return false;
            original.Position = 0;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target.FullPath)!);
        var temporary = target.FullPath + "." + Guid.NewGuid().ToString("N") + ".patch";
        try
        {
            using (var slice = new FileSliceStream(cache, patch.Offset, patch.Length))
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                if (original != null || compression)
                {
                    using var cancelSource = original == null ? null : new CancellationStream(original, ct);
                    using var cancelDiff = new CancellationStream(slice, ct);
                    using var cancelOutput = new CancellationStream(output, ct);
                    var applied = await Task.Run(() => HPatch.PatchZstandard(cancelSource, cancelDiff, cancelOutput, target.Size), ct);
                    ct.ThrowIfCancellationRequested();
                    if (!applied) return false;
                }
                else
                {
                    if (slice.Length != target.Size) return false;
                    await slice.CopyToAsync(output, ct);
                }
            }
            ct.ThrowIfCancellationRequested();
            if (!await MatchesAsync(temporary, target.Size, target.MD5, ct)) return false;
            // Release the read lock before replacing the old directory entry.
            original?.Dispose();
            File.Move(temporary, target.FullPath, true);
            return true;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // Native callbacks convert these cancellation exceptions into a failed
    // read/write. The caller then propagates cancellation, retaining old files.
    private sealed class CancellationStream(Stream inner, CancellationToken token) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set { token.ThrowIfCancellationRequested(); inner.Position = value; } }
        public override int Read(byte[] buffer, int offset, int count) { token.ThrowIfCancellationRequested(); return inner.Read(buffer, offset, count); }
        public override int Read(Span<byte> buffer) { token.ThrowIfCancellationRequested(); return inner.Read(buffer); }
        public override void Write(byte[] buffer, int offset, int count) { token.ThrowIfCancellationRequested(); inner.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { token.ThrowIfCancellationRequested(); inner.Write(buffer); }
        public override long Seek(long offset, SeekOrigin origin) { token.ThrowIfCancellationRequested(); return inner.Seek(offset, origin); }
        public override void SetLength(long value) { token.ThrowIfCancellationRequested(); inner.SetLength(value); }
        public override void Flush() => inner.Flush();
    }
}
