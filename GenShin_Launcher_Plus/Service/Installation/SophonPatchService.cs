using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Models.Sophon;
using GenShin_Launcher_Plus.ThirdParty.SnapHPatch;
using Microsoft.Win32.SafeHandles;

namespace GenShin_Launcher_Plus.Service;

internal static class SophonPatchService
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(10) };
    internal sealed record PatchCacheEntry(string RelativePath, long Size, string MD5);
    private sealed record Candidate(ChunkDownloadFile Target, PatchResource Patch, SophonDownloadUrl Download, bool IsCompressed);
    internal sealed record PredownloadItem(PatchResource Patch, string Url, string CachePath, bool IsCached);
    internal sealed record PredownloadPlan(List<PredownloadItem> Items, List<PatchCacheEntry> VerifiedTargets)
    {
        public IEnumerable<PredownloadCacheEntry> GetCacheEntries(string root) => Items.Select(item => new PredownloadCacheEntry
        {
            RelativePath = Path.GetRelativePath(root, item.CachePath).Replace('\\', '/'),
            Size = item.Patch.Size,
            MD5 = item.Patch.MD5,
        }).Concat(VerifiedTargets.Select(file => new PredownloadCacheEntry
        {
            RelativePath = file.RelativePath,
            Size = file.Size,
            MD5 = file.MD5,
        })).DistinctBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase);
    }
    internal sealed record UpdateResult(List<PatchTarget> ObsoleteFiles, HashSet<string> ConsumedContainers);

    public static async Task<PredownloadPlan> PlanPredownloadAsync(string gameBiz, string root, GameBranchPackageInfo branch,
        string localVersion, SophonResourceSelection selection, IReadOnlySet<string> audioFields,
        IReadOnlyList<string> blacklist, Action<string> status, CancellationToken ct)
    {
        var build = await HoYoPlayApiService.GetSophonPatchBuildAsync(gameBiz, branch, ct);
        if (build == null || build.Tag != branch.Tag || build.Manifests.Count == 0)
            throw new IOException("无法获取对应版本的预下载差分清单，请重试。");

        var manifests = build.Manifests.Where(m => selection.Includes(
            m.CategoryId, m.MatchingField, audioFields.Count > 0, audioFields)).ToList();
        if (manifests.Count == 0) throw new IOException("没有符合本机资源配置的预下载差分清单。");

        // Resolve the entire transfer before downloading. A container may cover multiple files.
        var required = new Dictionary<string, (PatchResource Patch, string Url)>(StringComparer.OrdinalIgnoreCase);
        var verifiedTargets = new List<PatchCacheEntry>();
        var parsed = new PatchManifest[manifests.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, manifests.Count), new ParallelOptions
        {
            MaxDegreeOfParallelism = 8,
            CancellationToken = ct,
        }, async (index, token) =>
        {
            parsed[index] = await HoYoPlayApiService.GetPatchManifestAsync(manifests[index], token);
        });

        status("正在比对本机资源与差分清单…");
        for (int index = 0; index < manifests.Count; index++)
        {
            var descriptor = manifests[index];
            var manifest = parsed[index];
            if (descriptor.DiffDownload.Encryption != 0 || manifest.PatchMode is < 0 or > 2)
                throw new IOException("此预下载差分格式暂不受支持。");
            foreach (var target in manifest.Files)
            {
                ct.ThrowIfCancellationRequested();
                if (!target.Patches.TryGetValue(localVersion, out var patch) ||
                    ResourceBlacklistService.IsBlacklisted(target.Name, blacklist)) continue;
                var targetPath = HoYoPlayApiService.ResolveSafeChildPath(root, target.Name);
                if (targetPath == null || !IsContainerId(patch.Id) || !ValidPatch(patch))
                    throw new IOException("预下载差分清单包含无效文件。");
                if (selection.IsRemoved(target.Name, targetPath)) continue;
                if (CrossServerReuseService.IsSafePath(root, targetPath) &&
                    await MatchesAsync(targetPath, target.Size, target.MD5, ct))
                {
                    verifiedTargets.Add(new(target.Name, target.Size, target.MD5));
                    continue;
                }

                var url = descriptor.DiffDownload.BuildUrl(patch.Id);
                if (required.TryGetValue(patch.Id, out var known) && (patch.Size != known.Patch.Size ||
                    !patch.MD5.Equals(known.Patch.MD5, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("预下载差分清单的容器校验信息不一致。");
                required.TryAdd(patch.Id, (patch, url));
            }
        }

        status("正在检查已有预下载缓存…");
        var markerCache = GetMarkerCache(root, gameBiz, localVersion, branch.Tag, required.Values.Select(item => item.Patch));
        var items = new List<PredownloadItem>(required.Count);
        foreach (var (patch, url) in required.Values)
        {
            var cache = GetContainerCachePath(root, patch);
            var ready = await PrepareCachedContainerAsync(root, patch, markerCache, ct);
            items.Add(new(patch, url, cache, ready));
        }
        return new(items, verifiedTargets);
    }

    public static Task DownloadPredownloadItemAsync(PredownloadItem item, CancellationToken ct,
        Action<long> progress, Action<long>? reusedProgress = null)
        => ResumableDownloadService.DownloadAsync(Client, item.Url, item.CachePath, item.Patch.Size,
            item.Patch.MD5, ct, progress, DownloadLimiter.Shared, reusedProgress: reusedProgress);

    public static async Task<UpdateResult> RunAsync(string gameBiz, GameBranchPackageInfo branch,
        string localVersion, ChunkDownloadPlan plan, SophonResourceSelection selection, Action<string> status, CancellationToken ct,
        Action<long, long>? progress = null)
    {
        var result = new UpdateResult([], new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(localVersion) || branch.DiffTags?.Contains(localVersion) != true) return result;
        try
        {
            var build = await HoYoPlayApiService.GetSophonPatchBuildAsync(gameBiz, branch, ct);
            if (build == null || build.Tag != plan.Version) return result;
            var targets = plan.Files.Where(f => !f.IsFinished)
                .DistinctBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
            var candidates = new List<Candidate>();
            var fields = plan.Files.Select(f => f.ManifestField).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var manifest in build.Manifests.Where(m =>
                fields.Contains(selection.GetMatchingField(m.CategoryId, m.MatchingField) ?? "")))
            {
                if (manifest.DiffDownload.Encryption != 0) continue;
                status("正在获取差分更新清单...");
                var patchManifest = await HoYoPlayApiService.GetPatchManifestAsync(manifest, ct);
                if (patchManifest.Deletes.TryGetValue(localVersion, out var deletes)) result.ObsoleteFiles.AddRange(deletes);
                // Modes 0 and 1 copy new files directly. Mode 2 contains HDIFF13 data.
                if (patchManifest.PatchMode is < 0 or > 2) continue;
                foreach (var file in patchManifest.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!targets.TryGetValue(file.Name, out var target) || file.Size != target.Size ||
                        !string.Equals(file.MD5, target.MD5, StringComparison.OrdinalIgnoreCase) ||
                        !file.Patches.TryGetValue(localVersion, out var patch) ||
                        !IsContainerId(patch.Id) || !ValidPatch(patch)) continue;
                    if (!await OriginalIsValidAsync(plan.InstallPath, patch, ct)) continue;
                    candidates.Add(new(target, patch, manifest.DiffDownload, patchManifest.PatchMode == 2));
                }
            }
            var markerCache = GetMarkerCache(plan.InstallPath, gameBiz, localVersion, plan.Version,
                candidates.Select(candidate => candidate.Patch));
            // One downloaded container can contain slices for several files.
            var groups = candidates.GroupBy(c => c.Download.BuildUrl(c.Patch.Id))
                .Where(group => group.All(c => c.Patch.Size == group.First().Patch.Size && c.Patch.MD5 == group.First().Patch.MD5))
                .Where(group => HasContainerBySize(plan.InstallPath, group.First().Patch, markerCache) ||
                    group.First().Patch.Size < group.Sum(c => c.Target.Chunks.Sum(chunk => chunk.CompressedSize))).ToList();
            long completedBytes = 0, totalBytes = groups.Sum(group => group.First().Patch.Size);
            int cachedContainers = 0, downloadedContainers = 0, appliedFiles = 0;
            foreach (var group in groups)
            {
                ct.ThrowIfCancellationRequested();
                var first = group.First();
                try
                {
                    var ready = await PrepareCachedContainerAsync(plan.InstallPath, first.Patch, markerCache, ct);
                    if (!ready && first.Patch.Size >= group.Sum(c => c.Target.Chunks.Sum(chunk => chunk.CompressedSize))) continue;
                    InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(plan.InstallPath, ready ? 0 : first.Patch.Size,
                        group.Max(candidate => candidate.Target.Size)));
                    var cache = GetContainerCachePath(plan.InstallPath, first.Patch);
                    void Report(long bytes) { completedBytes += bytes; progress?.Invoke(completedBytes, totalBytes); }
                    if (!ready)
                    {
                        status("正在下载缺少的差分资源…");
                        await DownloadPredownloadItemAsync(new(first.Patch, group.Key, cache, false), ct, Report);
                        downloadedContainers++;
                    }
                    else
                    {
                        cachedContainers++;
                        Report(first.Patch.Size);
                    }
                    status("正在应用本地差分资源…");
                    using var cacheLock = new FileStream(cache, FileMode.Open, FileAccess.Read, FileShare.Read);
                    foreach (var candidate in group)
                    {
                        if (await ApplyVerifiedAsync(plan.InstallPath, candidate.Target, candidate.Patch,
                            candidate.IsCompressed, cache, ct))
                        {
                            candidate.Target.IsFinished = true;
                            result.ConsumedContainers.Add(cache);
                            appliedFiles++;
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { Logger.Warn($"Patch failed, falling back to chunks: {ex.Message}", "Patch"); }
            }
            Logger.Info($"Sophon update {plan.Version}: cached containers={cachedContainers}, downloaded containers={downloadedContainers}, applied files={appliedFiles}", "Patch");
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
        return file.Length == size && Convert.ToHexString(await Runtime.ResourceWork.HashAsync(file, HashAlgorithmName.MD5, ct))
            .Equals(md5, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsContainerId(string id)
        => id.Length is > 0 and <= 200 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') &&
            id.ToUpperInvariant() is not ("CON" or "PRN" or "AUX" or "NUL") &&
            !(id.Length == 4 && char.IsAsciiDigit(id[3]) &&
                (id.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || id.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)));

    private static string GetContainerCachePath(string root, PatchResource patch)
    {
        var cache = IsContainerId(patch.Id) ? HoYoPlayApiService.ResolveSafeChildPath(root, "ldiff/" + patch.Id) : null;
        if (cache == null || !CrossServerReuseService.IsSafePath(root, cache))
            throw new IOException("差分缓存文件名或路径无效。");
        return cache;
    }

    private static ILookup<string, string> GetMarkerCache(string root, string gameBiz, string source, string target,
        IEnumerable<PatchResource> patches)
    {
        var paths = patches.DistinctBy(patch => patch.Id, StringComparer.OrdinalIgnoreCase)
            .Select(patch => (patch.MD5, Path.Combine(root, "ldiff", patch.Id)));
        var marker = PredownloadMarkerService.TryRead(root);
        if (marker is { Schema: 1, Mode: GameDownloadMode.Patch, Entries: not null } &&
            string.Equals(marker.GameBiz, gameBiz, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(marker.LocalVersion, source, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(marker.TargetVersion, target, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(marker.InstallPath, GameInstallCoordinator.NormalizePath(root), StringComparison.OrdinalIgnoreCase))
        {
            paths = paths.Concat(marker.Entries
                .Where(entry => CrossServerReuseService.IsMd5(entry.MD5) && IsPatchCacheEntry(entry.RelativePath))
                .Select(entry => (entry.MD5!, Path.Combine(root, entry.RelativePath))));
        }
        return paths.ToLookup(pair => pair.MD5, pair => pair.Item2, StringComparer.OrdinalIgnoreCase);
    }

    internal static bool IsPatchCacheEntry(string? relativePath)
        => relativePath?.StartsWith("ldiff/", StringComparison.OrdinalIgnoreCase) == true && IsContainerId(relativePath[6..]);

    private static string GetLegacyCachePath(string root, PatchResource patch)
        => Path.Combine(root, "ldiff", patch.MD5.ToLowerInvariant());

    private static IEnumerable<string> GetOtherCachePaths(string root, PatchResource patch, ILookup<string, string>? markerCache)
    {
        yield return GetLegacyCachePath(root, patch);
        if (markerCache == null) yield break;
        foreach (var path in markerCache[patch.MD5]) yield return path;
    }

    private static bool HasContainerBySize(string root, PatchResource patch, ILookup<string, string>? markerCache)
        => GetOtherCachePaths(root, patch, markerCache).Prepend(GetContainerCachePath(root, patch))
            .Any(path => File.Exists(path) && new FileInfo(path).Length == patch.Size);

    internal static async Task<bool> PrepareCachedContainerAsync(string root, PatchResource patch,
        ILookup<string, string>? markerCache, CancellationToken ct)
    {
        if (!ValidPatch(patch)) throw new IOException("差分缓存校验信息无效。");
        var official = GetContainerCachePath(root, patch);
        var legacy = GetLegacyCachePath(root, patch);
        if (File.Exists(official))
        {
            await using var current = OpenCacheForMigration(official);
            if (await MatchesContainerAsync(current, patch, ct))
            {
                var identity = GetCacheFileIdentity(current);
                if (identity is { NumberOfLinks: 1 } || identity is { NumberOfLinks: 2 } known &&
                    TryRemoveLegacyAlias(root, official, legacy, known, ct))
                    return true;

                await CopyIndependentCacheAsync(root, current, official, patch.Size, ct);
                return true;
            }
        }
        foreach (var existing in GetOtherCachePaths(root, patch, markerCache).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (string.Equals(existing, official, StringComparison.OrdinalIgnoreCase) || !File.Exists(existing) ||
                !CrossServerReuseService.IsSafePath(root, existing)) continue;
            await using var input = OpenCacheForMigration(existing);
            if (!await MatchesContainerAsync(input, patch, ct)) continue;

            if (string.Equals(existing, legacy, StringComparison.OrdinalIgnoreCase) &&
                GetCacheFileIdentity(input) is { NumberOfLinks: 1 })
            {
                ct.ThrowIfCancellationRequested();
                try { File.Move(existing, official, true); return true; }
                catch (IOException ex) { Logger.Debug($"Cache rename failed: {ex.Message}", "Patch"); }
            }

            await CopyIndependentCacheAsync(root, input, official, patch.Size, ct);
            return true;
        }
        return false;
    }

    private static FileStream OpenCacheForMigration(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 524288,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<bool> MatchesContainerAsync(FileStream input, PatchResource patch, CancellationToken ct)
        => input.Length == patch.Size && Convert.ToHexString(await Runtime.ResourceWork.HashAsync(input, HashAlgorithmName.MD5, ct))
            .Equals(patch.MD5, StringComparison.OrdinalIgnoreCase);

    private static bool TryRemoveLegacyAlias(string root, string official, string legacy, CacheFileIdentity identity,
        CancellationToken ct)
    {
        if (string.Equals(official, legacy, StringComparison.OrdinalIgnoreCase) || !File.Exists(legacy) ||
            !CrossServerReuseService.IsSafePath(root, legacy)) return false;
        try
        {
            using var other = OpenCacheForMigration(legacy);
            if (GetCacheFileIdentity(other) != identity) return false;
            ct.ThrowIfCancellationRequested();
            File.Delete(legacy);
            return true;
        }
        catch (IOException ex) { Logger.Debug($"Cannot remove legacy cache alias: {ex.Message}", "Patch"); }
        catch (UnauthorizedAccessException ex) { Logger.Debug($"Cannot remove legacy cache alias: {ex.Message}", "Patch"); }
        return false;
    }

    private static async Task CopyIndependentCacheAsync(string root, FileStream input, string destination, long size,
        CancellationToken ct)
    {
        InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(root, 0, 0, cacheBytes: size, predownloadOnly: true));
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            input.Position = 0;
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await Runtime.ResourceWork.CopyAsync(input, output, ct);
            await input.DisposeAsync();
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private readonly record struct CacheFileIdentity(uint Volume, ulong FileIndex, uint NumberOfLinks);

    private static CacheFileIdentity? GetCacheFileIdentity(FileStream stream)
        => GetFileInformationByHandle(stream.SafeFileHandle, out var info)
            ? new(info.VolumeSerialNumber, (ulong)info.FileIndexHigh << 32 | info.FileIndexLow, info.NumberOfLinks)
            : null;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileHandleInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileHandleInfo
    {
        public uint Attributes;
        public FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    internal static void RemoveConsumedContainers(string root, IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            try
            {
                if (!IsPatchCacheEntry(Path.GetRelativePath(root, path).Replace('\\', '/')) ||
                    !CrossServerReuseService.IsSafePath(root, path)) continue;
                File.Delete(path);
            }
            catch (IOException ex) { Logger.Warn($"Cannot remove consumed patch cache: {ex.Message}", "Patch"); }
            catch (UnauthorizedAccessException ex) { Logger.Warn($"Cannot remove consumed patch cache: {ex.Message}", "Patch"); }
        }
    }

    internal static async Task<bool> ApplyAsync(string root, ChunkDownloadFile target, PatchResource patch,
        bool compression, string cache, CancellationToken ct)
        => ValidPatch(patch) && await MatchesAsync(cache, patch.Size, patch.MD5, ct) &&
            await ApplyVerifiedAsync(root, target, patch, compression, cache, ct);

    private static async Task<bool> ApplyVerifiedAsync(string root, ChunkDownloadFile target, PatchResource patch,
        bool compression, string cache, CancellationToken ct)
    {
        if (!CrossServerReuseService.IsChild(root, target.FullPath) ||
            !CrossServerReuseService.IsSafePath(root, target.FullPath)) return false;
        var originalPath = string.IsNullOrWhiteSpace(patch.OriginalName) ? null :
            HoYoPlayApiService.ResolveSafeChildPath(root, patch.OriginalName);
        if (!string.IsNullOrWhiteSpace(patch.OriginalName) &&
            (originalPath == null || !CrossServerReuseService.IsSafePath(root, originalPath))) return false;
        using var original = originalPath == null ? null :
            new FileStream(originalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (original != null)
        {
            if (original.Length != patch.OriginalSize || !CrossServerReuseService.IsMd5(patch.OriginalMD5) ||
                !Convert.ToHexString(await Runtime.ResourceWork.HashAsync(original, HashAlgorithmName.MD5, ct))
                    .Equals(patch.OriginalMD5, StringComparison.OrdinalIgnoreCase)) return false;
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
                    using var cancelSource = original == null ? null : new Runtime.ResourceWorkStream(original, ct);
                    using var cancelDiff = new Runtime.ResourceWorkStream(slice, ct);
                    using var cancelOutput = new Runtime.ResourceWorkStream(output, ct);
                    var applied = await Task.Run(() => HPatch.PatchZstandard(cancelSource, cancelDiff, cancelOutput, target.Size), ct);
                    ct.ThrowIfCancellationRequested();
                    if (!applied) return false;
                }
                else
                {
                    if (slice.Length != target.Size) return false;
                    await Runtime.ResourceWork.CopyAsync(slice, output, ct);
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

}
