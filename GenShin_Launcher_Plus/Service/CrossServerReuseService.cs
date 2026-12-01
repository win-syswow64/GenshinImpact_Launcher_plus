using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service;

/// <summary>Reuse verified files without modifying another installation's contents.</summary>
internal static class CrossServerReuseService
{
    internal sealed record Result(int LinkedFiles, long SavedDownloadBytes);

    public static async Task<Result> ReuseAsync(ChunkDownloadPlan plan, IEnumerable<string> sourceRoots,
        Action<string>? status, CancellationToken ct, bool includeFinished = true)
    {
        var targets = plan.Files.Where(f => (includeFinished || !f.IsFinished) &&
            string.IsNullOrEmpty(f.HardLinkTarget) && IsResource(f.RelativePath) && IsMd5(f.MD5)).ToList();
        var roots = sourceRoots.Select(Path.GetFullPath)
            .Where(p => !SamePath(p, plan.InstallPath)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (targets.Count == 0 || roots.Count == 0) { ct.ThrowIfCancellationRequested(); return new Result(0, 0); }
        int linked = 0;
        int checkedExact = 0;
        long saved = 0;
        foreach (var file in targets)
        {
            await Runtime.ResourceWork.WaitAsync(ct).ConfigureAwait(false);
            foreach (string root in roots)
            {
                var source = HoYoPlayApiService.ResolveSafeChildPath(root, file.RelativePath);
                if (source == null || !File.Exists(source)) continue;
                if (await LinkVerifiedAsync(plan.InstallPath, file, root, source, ct).ConfigureAwait(false))
                {
                    MarkLinked(file, source);
                    break;
                }
            }
            checkedExact++;
            if (checkedExact == 1 || checkedExact % 100 == 0 || checkedExact == targets.Count)
                status?.Invoke($"正在匹配跨区服同路径文件：{checkedExact}/{targets.Count}，已链接 {linked}");
        }
        targets.RemoveAll(file => !string.IsNullOrEmpty(file.HardLinkTarget));
        if (targets.Count == 0) return new Result(linked, saved);

        var sizes = targets.Select(f => f.Size).ToHashSet();
        var bySize = new Dictionary<long, List<(string Root, string Path)>>();
        await Task.Run(() =>
        {
            foreach (var root in roots)
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(root) || !IsSafePath(root, root)) continue;
                foreach (var path in Directory.EnumerateFiles(root, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                }))
                {
                    Runtime.ResourceWork.Wait(ct);
                    if (!IsResource(Path.GetRelativePath(root, path))) continue;
                    try
                    {
                        var length = new FileInfo(path).Length;
                        if (!sizes.Contains(length)) continue;
                        if (!bySize.TryGetValue(length, out var candidates))
                            bySize[length] = candidates = new();
                        candidates.Add((root, path));
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }, ct);

        // Cache mismatches for the discovery pass. A matching file stays open
        // while the new directory entry is created.
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int checkedFiles = 0;
        foreach (var file in targets)
        {
            ct.ThrowIfCancellationRequested();
            checkedFiles++;
            if (checkedFiles == 1 || checkedFiles % 100 == 0 || checkedFiles == targets.Count)
            {
                status?.Invoke($"正在复用其他区服资源：{checkedFiles}/{targets.Count}，已链接 {linked}");
                await Task.Yield();
            }
            if (!bySize.TryGetValue(file.Size, out var candidates)) continue;
            var ordered = candidates.OrderByDescending(p =>
                string.Equals(Path.GetFileName(p.Path), Path.GetFileName(file.RelativePath), StringComparison.OrdinalIgnoreCase));
            foreach (var (sourceRoot, source) in ordered)
            {
                ct.ThrowIfCancellationRequested();
                if (SamePath(source, file.FullPath)) continue;
                try
                {
                    if (hashes.TryGetValue(source, out var known) && !known.Equals(file.MD5, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!IsLinkPathSafe(plan.InstallPath, file, sourceRoot, source)) continue;
                    await using var stream = OpenCandidate(source);
                    if (stream.Length != file.Size) continue;
                    var hash = await HashCandidateAsync(stream, ct).ConfigureAwait(false);
                    hashes[source] = hash;
                    if (!hash.Equals(file.MD5, StringComparison.OrdinalIgnoreCase) ||
                        !CreateVerifiedLink(file.FullPath, source, ct)) continue;
                    MarkLinked(file, source);
                    break;
                }
                catch (IOException ex) { Logger.Debug($"Cannot reuse resource: {ex.Message}", "Reuse"); }
                catch (UnauthorizedAccessException ex) { Logger.Debug($"Cannot reuse resource: {ex.Message}", "Reuse"); }
            }
        }
        return new Result(linked, saved);

        void MarkLinked(ChunkDownloadFile file, string source)
        {
            if (!file.IsFinished) saved += file.Chunks.Sum(c => c.CompressedSize);
            file.IsFinished = true;
            file.HardLinkTarget = source;
            linked++;
        }
    }

    internal static async Task<bool> LinkVerifiedAsync(string targetRoot, ChunkDownloadFile target,
        string sourceRoot, string source, CancellationToken ct)
    {
        try
        {
            if (!IsMd5(target.MD5) || !IsResource(target.RelativePath) ||
                !IsLinkPathSafe(targetRoot, target, sourceRoot, source)) return false;
            await using var input = OpenCandidate(source);
            return input.Length == target.Size &&
                (await HashCandidateAsync(input, ct).ConfigureAwait(false)).Equals(target.MD5, StringComparison.OrdinalIgnoreCase)
                && CreateVerifiedLink(target.FullPath, source, ct);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool IsLinkPathSafe(string targetRoot, ChunkDownloadFile target, string sourceRoot, string source)
        => !SamePath(target.FullPath, source) && IsChild(targetRoot, target.FullPath) && IsChild(sourceRoot, source)
           && IsSafePath(sourceRoot, source) && IsSafePath(targetRoot, target.FullPath);

    private static FileStream OpenCandidate(string source)
        => new(source, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<string> HashCandidateAsync(Stream input, CancellationToken ct)
        => Convert.ToHexString(await Runtime.ResourceWork.HashAsync(input, HashAlgorithmName.MD5, ct).ConfigureAwait(false));

    private static bool CreateVerifiedLink(string target, string source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".link";
        try
        {
            if (!CreateHardLink(temporary, source, IntPtr.Zero)) return false;
            ct.ThrowIfCancellationRequested();
            // Replace the directory entry, never truncate an existing shared file.
            File.Move(temporary, target, true);
            return true;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static bool IsMd5(string? value) => value?.Length == 32 && value.All(Uri.IsHexDigit);

    internal static bool IsResource(string relative)
    {
        var parts = relative.Replace('\\', '/').Split('/');
        var name = parts[^1];
        return !parts.Any(p => p.Equals("UserData", StringComparison.OrdinalIgnoreCase)
            || p.Equals("ScreenShot", StringComparison.OrdinalIgnoreCase)
            || p.Equals("Config", StringComparison.OrdinalIgnoreCase))
            && !parts.Any(p => p.Equals("chunk", StringComparison.OrdinalIgnoreCase) || p.Equals("ldiff", StringComparison.OrdinalIgnoreCase))
            && !name.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith("_tmp", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(".link", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsChild(string root, string path) =>
        Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static bool SamePath(string left, string right) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);

    internal static bool IsSafePath(string root, string path)
    {
        if (!SamePath(root, path) && !IsChild(root, path)) return false;
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        }
        return true;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newName, string existingName, IntPtr security);
}
