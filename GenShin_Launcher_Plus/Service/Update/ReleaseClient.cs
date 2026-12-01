using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.Service.Update;

/// <summary>
/// Reads release documents from wherever they are published. The launcher ships
/// with an HTTP feed, while checks and fixtures use a directory feed, so the
/// complete update path runs without any network access.
/// </summary>
public interface IReleaseFeed
{
    Task<string> GetTextAsync(string location, CancellationToken cancellationToken = default);
}

public sealed class HttpReleaseFeed : IReleaseFeed
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(20) };

    public async Task<string> GetTextAsync(string location, CancellationToken cancellationToken = default)
    {
        using var response = await Client.GetAsync(location, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Local feed: locations are reduced to their file name inside the root, so the
/// same documents produced by the packaging script can be read offline.
/// </summary>
public sealed class DirectoryReleaseFeed : IReleaseFeed
{
    private readonly string _root;

    public DirectoryReleaseFeed(string root) => _root = Path.GetFullPath(root);

    public Task<string> GetTextAsync(string location, CancellationToken cancellationToken = default)
    {
        string name = Path.GetFileName((location ?? "").Split('?')[0]);
        string path = Path.Combine(_root, name);
        if (!File.Exists(path)) throw new FileNotFoundException($"发布源缺少文件：{name}", path);
        return Task.FromResult(File.ReadAllText(path));
    }
}

public sealed class ReleaseClient
{
    private readonly IReleaseFeed _feed;
    private readonly string _releaseInfoLocation;

    public ReleaseClient(IReleaseFeed feed, string releaseInfoLocation)
    {
        _feed = feed ?? throw new ArgumentNullException(nameof(feed));
        _releaseInfoLocation = releaseInfoLocation ?? throw new ArgumentNullException(nameof(releaseInfoLocation));
    }

    public async Task<LauncherReleaseInfo> GetReleaseInfoAsync(CancellationToken cancellationToken = default)
    {
        string json = await _feed.GetTextAsync(_releaseInfoLocation, cancellationToken).ConfigureAwait(false);
        return JsonConvert.DeserializeObject<LauncherReleaseInfo>(json) ?? new LauncherReleaseInfo();
    }

    /// <summary>Returns the release for this exact architecture and install type; a feed
    /// without that combination yields null instead of a package for another platform.</summary>
    public async Task<LauncherReleaseDetail?> GetLatestAsync(
        Architecture architecture,
        LauncherInstallType installType,
        CancellationToken cancellationToken = default)
    {
        var info = await GetReleaseInfoAsync(cancellationToken).ConfigureAwait(false);
        return info.TryGet(architecture, installType, out var detail) && !string.IsNullOrWhiteSpace(detail?.Version)
            ? detail
            : null;
    }

    /// <summary>
    /// Reads and validates a manifest. An invalid or unsafe manifest is rejected as
    /// a whole, so a broken feed can never be applied partially.
    /// </summary>
    public async Task<(LauncherReleaseManifest? Manifest, string Message)> GetManifestAsync(
        string location,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(location)) return (null, "发布清单地址为空。");
        LauncherReleaseManifest? manifest;
        try
        {
            string json = await _feed.GetTextAsync(location, cancellationToken).ConfigureAwait(false);
            manifest = JsonConvert.DeserializeObject<LauncherReleaseManifest>(json);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Logger.Warn($"Release manifest could not be read: {ex.GetType().Name}", "Update");
            return (null, $"无法读取发布清单：{ex.Message}");
        }
        string? error = Validate(manifest);
        return error is null ? (manifest, "发布清单已校验。") : (null, error);
    }

    public static string? Validate(LauncherReleaseManifest? manifest)
    {
        if (manifest is null) return "发布清单为空。";
        if (string.IsNullOrWhiteSpace(manifest.Version)) return "发布清单缺少版本号。";
        if (string.IsNullOrWhiteSpace(manifest.UrlPrefix)) return "发布清单缺少下载地址前缀。";
        if (manifest.Files is null || manifest.Files.Count == 0) return "发布清单没有任何文件。";
        if (manifest.DeleteFiles is null) return "发布清单的删除列表无效。";
        var paths = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            if (file is null) return "发布清单包含空文件项。";
            if (string.IsNullOrWhiteSpace(file.Id) || string.IsNullOrWhiteSpace(file.Path))
                return "发布清单包含缺少标识或路径的文件。";
            if (!UpdatePaths.IsSafeRelativePath(file.Path))
                return $"发布清单包含不安全路径：{file.Path}。";
            if (!paths.Add(file.Path.Replace('/', '\\')))
                return $"发布清单包含重复路径：{file.Path}。";
            if (!string.Equals(file.Hash, file.Id, StringComparison.OrdinalIgnoreCase))
                return $"发布清单的文件标识与内容哈希不一致：{file.Path}。";
            if (!file.Id.All(char.IsAsciiLetterOrDigit))
                return $"发布清单包含不安全的文件标识：{file.Path}。";
            if (file.Size < 0) return $"发布清单包含无效大小：{file.Path}。";
        }
        foreach (string path in manifest.DeleteFiles)
            if (!UpdatePaths.IsSafeRelativePath(path))
                return $"发布清单包含不安全的删除路径：{path}。";
        return null;
    }
}

/// <summary>Path rules shared by planning, staging and applying.</summary>
public static class UpdatePaths
{
    private static readonly char[] Forbidden = { ':', '\0', '*', '?', '<', '>', '|', '"' };

    /// <summary>Only plain relative paths inside the installation are accepted.</summary>
    public static bool IsSafeRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        if (relativePath.IndexOfAny(Forbidden) >= 0) return false;
        if (Path.IsPathRooted(relativePath)) return false;
        string normalized = relativePath.Replace('/', '\\').Trim('\\');
        if (normalized.Length == 0) return false;
        return normalized.Split('\\').All(part => part.Length > 0 && part != ".." && part != ".");
    }

    /// <summary>Combines a validated relative path and refuses anything that leaves the root.</summary>
    public static string? Combine(string root, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(root) || !IsSafeRelativePath(relativePath)) return null;
        string full = Path.GetFullPath(Path.Combine(root, relativePath!.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    /// <summary>Paths an update or an uninstall must never delete or overwrite.</summary>
    public static bool IsProtectedRelativePath(string? relativePath, string userDataRoot)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        string normalized = relativePath!.Replace('/', '\\').Trim('\\');
        string first = normalized.Split('\\')[0];
        if (first.Equals("UserData", StringComparison.OrdinalIgnoreCase)) return true;
        if (first.Equals("Config", StringComparison.OrdinalIgnoreCase)) return true;
        if (first.Equals("Logs", StringComparison.OrdinalIgnoreCase)) return true;
        if (first.Equals("Staging", StringComparison.OrdinalIgnoreCase)) return true;
        // A user data root outside the installation is protected by definition; a
        // relative path can never reach it, but the check keeps the rule explicit.
        return !string.IsNullOrWhiteSpace(userDataRoot)
               && normalized.StartsWith(userDataRoot.Replace('/', '\\').Trim('\\'), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Numeric dotted version handling. Anything else is incomparable on purpose.</summary>
public static class LauncherVersion
{
    public static Version? TryParse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string text = value!.Trim().TrimStart('v', 'V').Trim();
        int cut = text.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut > 0) text = text[..cut];
        string[] parts = text.Split('.');
        if (parts.Length is < 1 or > 4) return null;
        var numbers = new int[4];
        for (int i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], out numbers[i]) || numbers[i] < 0) return null;
        return new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
    }

    /// <summary>
    /// Strictly newer only. An unparsable version on either side never starts an
    /// update, so a malformed feed cannot trigger one.
    /// </summary>
    public static bool IsNewer(string? candidate, string? current)
    {
        var next = TryParse(candidate);
        var now = TryParse(current);
        return next is not null && now is not null && next > now;
    }

    public static int Compare(string? left, string? right)
    {
        var a = TryParse(left);
        var b = TryParse(right);
        if (a is null && b is null) return 0;
        if (a is null) return -1;
        if (b is null) return 1;
        return a.CompareTo(b);
    }
}

public static class UpdateHashes
{
    public const string Empty = "";

    public static async Task<string> ComputeFileAsync(string path, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] hash = await Runtime.ResourceWork.HashAsync(stream, HashAlgorithmName.SHA256, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    public static string ComputeBytes(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>Verifies size first, then content. A mismatching file is never accepted.</summary>
    public static async Task<(bool Ok, string Hash)> VerifyFileAsync(
        string path,
        long expectedSize,
        string expectedHash,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(path)) return (false, Empty);
            if (expectedSize > 0 && new FileInfo(path).Length != expectedSize) return (false, Empty);
            string hash = await ComputeFileAsync(path, cancellationToken).ConfigureAwait(false);
            return (string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase), hash);
        }
        catch (OperationCanceledException) { throw; }
        catch { return (false, Empty); }
    }
}
