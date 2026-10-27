using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Service.Shell;

namespace GenShin_Launcher_Plus.Service.Update;

/// <summary>
/// Content hashes of the current installation. The index is what makes the update
/// diff based: a release file whose content already exists here is copied locally
/// instead of downloaded.
/// </summary>
public sealed class LocalFileIndex
{
    private readonly Dictionary<string, string> _byHash = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _byHash.Count;

    public IReadOnlyList<string> Errors { get; }

    private LocalFileIndex(IReadOnlyList<string> errors) => Errors = errors;

    /// <summary>Files under user data, configuration and logs are user state and are
    /// never candidates for reuse or replacement.</summary>
    public static async Task<LocalFileIndex> BuildAsync(
        string installRoot,
        string userDataRoot,
        Action<string>? onWarning = null,
        CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();
        var index = new LocalFileIndex(errors);
        if (!Directory.Exists(installRoot)) return index;

        foreach (string file in Directory.EnumerateFiles(installRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(installRoot, file);
            if (UpdatePaths.IsProtectedRelativePath(relative, userDataRoot)) continue;
            try
            {
                string hash = await UpdateHashes.ComputeFileAsync(file, cancellationToken).ConfigureAwait(false);
                if (!index._byHash.ContainsKey(hash)) index._byHash[hash] = file;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                string message = $"{relative}（{ex.GetType().Name}）";
                errors.Add(message);
                onWarning?.Invoke(message);
            }
        }
        return index;
    }

    public string? Find(string? hash)
        => string.IsNullOrWhiteSpace(hash) ? null : (_byHash.TryGetValue(hash!, out string? path) ? path : null);
}

public static class UpdatePlanner
{
    /// <summary>
    /// Builds the update plan for one installation. The plan always describes the
    /// complete result, so nothing is touched on disk before it is verified.
    /// </summary>
    public static UpdatePlan Build(
        LauncherReleaseManifest manifest,
        string installRoot,
        string userDataRoot,
        Architecture architecture,
        LauncherInstallType installType,
        LocalFileIndex localIndex)
    {
        string? manifestError = ReleaseClient.Validate(manifest);
        if (manifestError is not null) return UpdatePlan.Blocked(manifest.Version ?? "", manifestError);

        if (!string.IsNullOrWhiteSpace(manifest.Architecture)
            && !string.Equals(manifest.Architecture, architecture.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            return UpdatePlan.Blocked(manifest.Version,
                $"发布清单面向 {manifest.Architecture}，当前进程是 {architecture}，已拒绝。");
        }
        if (!string.IsNullOrWhiteSpace(manifest.InstallType)
            && !string.Equals(manifest.InstallType, installType.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            return UpdatePlan.Blocked(manifest.Version,
                $"发布清单面向 {manifest.InstallType} 安装，当前是 {installType}，已拒绝。");
        }

        var download = new List<UpdateFilePlan>();
        var reuse = new List<UpdateFilePlan>();
        foreach (var file in manifest.Files)
        {
            if (UpdatePaths.IsProtectedRelativePath(file.Path, userDataRoot))
                return UpdatePlan.Blocked(manifest.Version, $"发布清单试图覆盖受保护的用户目录：{file.Path}。");

            string url = manifest.UrlPrefix.TrimEnd('/') + "/" + file.Id + (file.UrlSuffix ?? manifest.UrlSuffix ?? "");
            string? local = file.Compressed ? null : localIndex.Find(file.Hash);
            var planFile = new UpdateFilePlan(file.Id, file.Path, file.Size, file.Hash, url, file.Compressed, local,
                file.CompressedSize, file.CompressedHash);
            if (local is null) download.Add(planFile);
            else reuse.Add(planFile);
        }

        var deletions = new List<string>();
        foreach (string path in manifest.DeleteFiles)
        {
            if (!UpdatePaths.IsSafeRelativePath(path)) continue;
            if (UpdatePaths.IsProtectedRelativePath(path, userDataRoot)) continue;
            deletions.Add(path);
        }

        // A compressed blob is downloaded in its compressed size; when the feed does
        // not state it, the uncompressed size is used as an upper bound.
        long downloadBytes = download.Sum(item =>
        {
            var source = manifest.Files.FirstOrDefault(x => string.Equals(x.Id, item.Id, StringComparison.OrdinalIgnoreCase));
            return source is { Compressed: true, CompressedSize: > 0 } ? source.CompressedSize : item.Size;
        });
        long installBytes = manifest.Files.Sum(x => x.Size);
        string message = $"目标版本 {manifest.Version}：{manifest.Files.Count} 个文件，"
                         + $"需要下载 {download.Count} 个（{CacheCleanupResult.FormatSize(downloadBytes)}），"
                         + $"复用本地 {reuse.Count} 个，删除 {deletions.Count} 个。";

        return new UpdatePlan(true, manifest.Version, message, download, reuse, deletions, downloadBytes, installBytes);
    }
}
