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
        Action<string>? status, CancellationToken ct)
    {
        var targets = plan.Files.Where(f => IsResource(f.RelativePath) && IsMd5(f.MD5)).ToList();
        var sizes = targets.Select(f => f.Size).ToHashSet();
        var roots = sourceRoots.Select(Path.GetFullPath)
            .Where(p => !SamePath(p, plan.InstallPath)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (targets.Count == 0 || roots.Count == 0) { ct.ThrowIfCancellationRequested(); return new Result(0, 0); }
        var bySize = new Dictionary<long, List<string>>();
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
                    ct.ThrowIfCancellationRequested();
                    if (!IsResource(Path.GetRelativePath(root, path))) continue;
                    try
                    {
                        var length = new FileInfo(path).Length;
                        if (!sizes.Contains(length)) continue;
                        if (!bySize.TryGetValue(length, out var candidates))
                            bySize[length] = candidates = new List<string>();
                        candidates.Add(path);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }, ct);

        // Hash a size candidate only once for discovery. Recheck the selected
        // source while locked immediately before creating the link.
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int linked = 0, checkedFiles = 0;
        long saved = 0;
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
                string.Equals(Path.GetFileName(p), Path.GetFileName(file.RelativePath), StringComparison.OrdinalIgnoreCase));
            foreach (var source in ordered)
            {
                ct.ThrowIfCancellationRequested();
                if (SamePath(source, file.FullPath)) continue;
                try
                {
                    if (!hashes.TryGetValue(source, out var hash))
                    {
                        await using var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                            524288, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        hash = Convert.ToHexString(await MD5.HashDataAsync(stream, ct));
                        hashes[source] = hash;
                    }
                    if (!hash.Equals(file.MD5, StringComparison.OrdinalIgnoreCase)) continue;
                    var sourceRoot = roots.First(p => IsChild(p, source));
                    if (!await LinkVerifiedAsync(plan.InstallPath, file, sourceRoot, source, ct)) continue;
                    if (!file.IsFinished) saved += file.Chunks.Sum(c => c.CompressedSize);
                    file.IsFinished = true;
                    file.HardLinkTarget = source;
                    linked++;
                    break;
                }
                catch (IOException ex) { Logger.Debug($"Cannot reuse resource: {ex.Message}", "Reuse"); }
                catch (UnauthorizedAccessException ex) { Logger.Debug($"Cannot reuse resource: {ex.Message}", "Reuse"); }
            }
        }
        return new Result(linked, saved);
    }

    internal static async Task<bool> LinkVerifiedAsync(string targetRoot, ChunkDownloadFile target,
        string sourceRoot, string source, CancellationToken ct)
    {
        if (!IsMd5(target.MD5) || !IsResource(target.RelativePath) ||
            !IsChild(targetRoot, target.FullPath) || !IsChild(sourceRoot, source) ||
            !IsSafePath(sourceRoot, source) || !IsSafePath(targetRoot, target.FullPath)) return false;
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            524288, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length != target.Size ||
            !Convert.ToHexString(await MD5.HashDataAsync(input, ct)).Equals(target.MD5, StringComparison.OrdinalIgnoreCase))
            return false;
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(target.FullPath)!);
        var temporary = target.FullPath + "." + Guid.NewGuid().ToString("N") + ".link";
        try
        {
            if (!CreateHardLink(temporary, source, IntPtr.Zero)) return false;
            ct.ThrowIfCancellationRequested();
            // Replace the directory entry, never truncate an existing shared file.
            File.Move(temporary, target.FullPath, true);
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
