using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service.Shell;

public enum CacheCategoryKind
{
    /// <summary>Every file under the directory, except the protected keep set.</summary>
    Directory,

    /// <summary>Only leftover <c>*.tmp</c> files older than the minimum age.</summary>
    TempFiles,
}

public sealed record CacheCategory(
    string Id,
    string DisplayName,
    string Path,
    CacheCategoryKind Kind = CacheCategoryKind.Directory,
    Func<bool>? InUse = null,
    string InUseReason = "",
    Func<IReadOnlyList<string?>>? KeepPaths = null,
    int KeepNewestFiles = 0,
    TimeSpan TempFileMinimumAge = default,
    string Description = "",
    Func<int>? KeepNewestFilesProvider = null);

public sealed record CacheCategoryUsage(
    CacheCategory Category,
    long Bytes,
    int FileCount,
    bool IsInUse,
    string StatusText);

public sealed record CacheCleanupResult(long ReclaimedBytes, int DeletedFiles, IReadOnlyList<string> Skipped)
{
    public string Summary => DeletedFiles == 0
        ? "没有可清理的缓存文件。" + (Skipped.Count > 0 ? " " + string.Join(" ", Skipped) : "")
        : $"已清理 {DeletedFiles} 个文件，释放 {FormatSize(ReclaimedBytes)}。" + (Skipped.Count > 0 ? " " + string.Join(" ", Skipped) : "");

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:F1} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:F2} GB",
    };
}

/// <summary>
/// Reports and reclaims only disposable launcher caches. Gacha archives, playtime,
/// accounts, screenshot settings and user screenshots are user data and are never
/// listed here; caches that belong to a running download or to the background that
/// is currently applied are reported as in use and skipped.
/// </summary>
public sealed class CacheCleanupService
{
    private static readonly string[] ProtectedRelativeRoots =
    {
        "UserData\\Library", "UserData\\Screenshots", "UserData\\ScreenshotConfig", "UserData\\Community",
    };

    private readonly List<CacheCategory> _categories;
    private readonly string _baseDirectory;

    public CacheCleanupService(IEnumerable<CacheCategory> categories, string? baseDirectory = null)
    {
        _categories = categories?.ToList() ?? throw new ArgumentNullException(nameof(categories));
        _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(baseDirectory);
    }

    public IReadOnlyList<CacheCategory> Categories => _categories;

    public static CacheCleanupService CreateDefault(
        Func<bool>? isInstallActive = null,
        Func<IReadOnlyList<string?>>? currentBackgroundFiles = null,
        Func<int>? keepLogFiles = null,
        string? baseDirectory = null)
    {
        string root = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(baseDirectory);
        Func<bool> busy = isInstallActive ?? (() => false);

        return new CacheCleanupService(new[]
        {
            new CacheCategory(
                "api-cache",
                "下载与 API 缓存",
                Path.Combine(root, "Config", "Cache"),
                InUse: busy,
                InUseReason: "下载或安装任务正在进行，暂不清理。",
                Description: "官方清单/渠道 SDK 缓存，删除后会在下次使用时重新获取。"),
            new CacheCategory(
                "background-cache",
                "背景缓存",
                Path.Combine(root, "Config", "Backgrounds"),
                KeepPaths: () => ExpandKeepPaths(currentBackgroundFiles?.Invoke() ?? Array.Empty<string?>()),
                Description: "当前使用的背景文件会保留，其余过期背景与转换后的视频会被清理。"),
            new CacheCategory(
                "community-cache",
                "社区数据缓存",
                Path.Combine(root, "UserData", "Community", "cache"),
                Description: "战绩/便笺的离线缓存，删除后需要重新拉取。"),
            new CacheCategory(
                "logs",
                "运行日志",
                Path.Combine(root, "Logs"),
                KeepNewestFilesProvider: () => Math.Clamp(keepLogFiles?.Invoke() ?? 3, 1, 30),
                Description: "只保留最近若干个日志文件，数量由工具参数决定。"),
            new CacheCategory(
                "temp-files",
                "临时文件",
                root,
                Kind: CacheCategoryKind.TempFiles,
                InUse: busy,
                InUseReason: "下载或安装任务正在进行，暂不清理。",
                TempFileMinimumAge: TimeSpan.FromMinutes(10),
                Description: "只清理 10 分钟前遗留的 .tmp 中间文件。"),
        }, root);
    }

    public IReadOnlyList<CacheCategoryUsage> Scan()
        => _categories.Select(Measure).ToArray();

    public CacheCleanupResult Clean(IEnumerable<string>? categoryIds = null)
    {
        var selected = categoryIds is null
            ? _categories
            : _categories.Where(x => categoryIds.Contains(x.Id, StringComparer.OrdinalIgnoreCase)).ToList();

        long reclaimed = 0;
        int deleted = 0;
        var skipped = new List<string>();

        foreach (var category in selected)
        {
            if (IsInUse(category, out string reason))
            {
                skipped.Add($"{category.DisplayName}：{reason}");
                continue;
            }
            if (IsProtectedRoot(category, out string protectedReason))
            {
                skipped.Add($"{category.DisplayName}：{protectedReason}");
                continue;
            }

            var candidates = CategoryFiles(category, forDeletion: true);
            var keep = BuildKeepSet(category);
            foreach (var file in candidates)
            {
                if (keep.Contains(file)) continue;
                try
                {
                    long length = new FileInfo(file).Length;
                    File.Delete(file);
                    reclaimed += length;
                    deleted++;
                }
                catch (Exception ex)
                {
                    skipped.Add($"{category.DisplayName}：{Path.GetFileName(file)} 无法删除（{ex.GetType().Name}）。");
                }
            }
        }

        return new CacheCleanupResult(reclaimed, deleted, skipped);
    }

    private CacheCategoryUsage Measure(CacheCategory category)
    {
        bool inUse = IsInUse(category, out string reason);
        long bytes = 0;
        int files = 0;
        // The row reports the real footprint of the category; retention rules only
        // decide what Clean deletes (otherwise a "keep the newest 3 logs" policy
        // would report a folder smaller than what is actually on disk).
        foreach (string file in CategoryFiles(category, forDeletion: false))
        {
            try
            {
                bytes += new FileInfo(file).Length;
                files++;
            }
            catch { }
        }
        string status = inUse
            ? $"{CacheCleanupResult.FormatSize(bytes)} · {files} 个文件 · {reason}"
            : $"{CacheCleanupResult.FormatSize(bytes)} · {files} 个文件";
        return new CacheCategoryUsage(category, bytes, files, inUse, status);
    }

    private static bool IsInUse(CacheCategory category, out string reason)
    {
        reason = "";
        if (category.InUse is null) return false;
        try
        {
            if (!category.InUse()) return false;
            reason = string.IsNullOrWhiteSpace(category.InUseReason) ? "正在使用。" : category.InUseReason;
            return true;
        }
        catch
        {
            reason = "无法确认占用状态，已跳过。";
            return true;
        }
    }

    private bool IsProtectedRoot(CacheCategory category, out string reason)
    {
        reason = "";
        if (category.Kind == CacheCategoryKind.TempFiles) return false;
        string? path = UserDataLocation.Normalize(category.Path);
        if (path is null)
        {
            reason = "目录无效。";
            return true;
        }
        string relative = path;
        string baseDirectory = Path.TrimEndingDirectorySeparator(_baseDirectory);
        if (relative.StartsWith(baseDirectory, StringComparison.OrdinalIgnoreCase))
            relative = relative[baseDirectory.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        string normalizedRelative = relative.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        bool isUserData = ProtectedRelativeRoots.Any(x => normalizedRelative.StartsWith(x, StringComparison.OrdinalIgnoreCase));
        bool isLauncherRoot = normalizedRelative.Length == 0
            || string.Equals(normalizedRelative, "UserData", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedRelative, "Config", StringComparison.OrdinalIgnoreCase);
        if (isUserData || isLauncherRoot)
        {
            reason = "该目录包含用户数据，已跳过。";
            return true;
        }
        return false;
    }

    /// <summary>
    /// Enumerates a category. <paramref name="forDeletion"/> applies the retention
    /// rules (age for temp files, keep-newest for logs); without it the caller gets
    /// the whole footprint, which is what the UI reports.
    /// </summary>
    private static IReadOnlyList<string> CategoryFiles(CacheCategory category, bool forDeletion)
    {
        if (!Directory.Exists(category.Path)) return Array.Empty<string>();
        try
        {
            var all = Directory.EnumerateFiles(category.Path, "*", SearchOption.AllDirectories);

            if (category.Kind == CacheCategoryKind.TempFiles)
            {
                // The naming rule defines the category; the age rule only decides
                // which of those files a clean is allowed to remove.
                var tempFiles = all.Where(IsTempFile).ToArray();
                if (!forDeletion) return tempFiles;
                DateTime cutoff = DateTime.UtcNow - (category.TempFileMinimumAge <= TimeSpan.Zero
                    ? TimeSpan.FromMinutes(10)
                    : category.TempFileMinimumAge);
                return tempFiles
                    .Where(x =>
                    {
                        try { return File.GetLastWriteTimeUtc(x) <= cutoff; }
                        catch { return false; }
                    })
                    .ToArray();
            }

            var files = all.ToArray();
            int keepNewest = forDeletion ? ResolveKeepNewestFiles(category) : 0;
            if (keepNewest <= 0) return files;
            return files
                .GroupBy(Path.GetDirectoryName, StringComparer.OrdinalIgnoreCase)
                .SelectMany(group => group
                    .OrderByDescending(x =>
                    {
                        try { return File.GetLastWriteTimeUtc(x); }
                        catch { return DateTime.MinValue; }
                    })
                    .Skip(keepNewest))
                .ToArray();
        }
        catch (Exception ex)
        {
            Logger.Debug($"Cache scan failed for {category.Id}: {ex.GetType().Name}", "Cleanup");
            return Array.Empty<string>();
        }
    }

    private static int ResolveKeepNewestFiles(CacheCategory category)
    {
        if (category.KeepNewestFilesProvider is null) return category.KeepNewestFiles;
        try { return category.KeepNewestFilesProvider(); }
        catch { return category.KeepNewestFiles; }
    }

    private static HashSet<string> BuildKeepSet(CacheCategory category)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (category.KeepPaths is null) return keep;
        try
        {
            foreach (string? path in category.KeepPaths())
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                string full = Path.GetFullPath(path!);
                keep.Add(full);
                keep.Add(full + ".meta.json");
                keep.Add(full + ".json");
            }
        }
        catch { }
        return keep;
    }

    /// <summary>
    /// Keeps the files the launcher is currently using plus their sidecars, and the
    /// converted video whose sidecar records that background as its source. The
    /// source is read from the sidecar instead of recomputing the cache key, so the
    /// keep set cannot drift away from what the background service produced.
    /// </summary>
    private static IReadOnlyList<string?> ExpandKeepPaths(IReadOnlyList<string?> files)
    {
        var result = new List<string?>();
        foreach (string? file in files)
        {
            if (string.IsNullOrWhiteSpace(file)) continue;
            result.Add(file);
            try
            {
                string full = Path.GetFullPath(file!);
                string? directory = Path.GetDirectoryName(full);
                if (directory is null) continue;
                string videoCache = Path.Combine(directory, "VideoCache");
                if (!Directory.Exists(videoCache)) continue;
                foreach (string sidecar in Directory.EnumerateFiles(videoCache, "*.mp4.json"))
                {
                    string? source = ReadConvertedVideoSource(sidecar);
                    if (source is null || !UserDataLocation.PathsEqual(full, source)) continue;
                    result.Add(sidecar[..^5]);
                    result.Add(sidecar);
                }
            }
            catch { }
        }
        return result;
    }

    private static string? ReadConvertedVideoSource(string sidecarPath)
    {
        try
        {
            var fields = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, string>>(
                File.ReadAllText(sidecarPath));
            return fields is not null && fields.TryGetValue("source_path", out string? source) ? source : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsTempFile(string path)
    {
        string name = Path.GetFileName(path);
        return name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || name.Contains(".tmp.", StringComparison.OrdinalIgnoreCase);
    }
}
