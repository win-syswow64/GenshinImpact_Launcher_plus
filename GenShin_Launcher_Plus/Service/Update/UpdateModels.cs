using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.Service.Update;

/// <summary>How this copy of the launcher is deployed. The distinction decides which
/// package the release feed returns and whether self-update is allowed at all.</summary>
public enum LauncherInstallType
{
    Setup = 0,
    Portable = 1,
}

public enum UpdatePhase
{
    Idle,
    Checking,
    Downloading,
    Staging,
    Ready,
    Applying,
    Applied,
    RollingBack,
    Failed,
    Canceled,
}

/// <summary>
/// Release feed root document. The launcher uses its own feed and its own
/// application identity; the shape mirrors the reference implementation so a
/// published feed stays readable, but nothing here installs another project.
/// </summary>
public sealed class LauncherReleaseInfo
{
    [JsonProperty("version")]
    public string Version { get; set; } = "";

    /// <summary>Key: "{architecture}-{install_type}", lower case, e.g. "x64-portable".</summary>
    [JsonProperty("releases")]
    public Dictionary<string, LauncherReleaseDetail> Releases { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool TryGet(Architecture architecture, LauncherInstallType installType, out LauncherReleaseDetail? detail)
    {
        detail = null;
        return Releases is not null && Releases.TryGetValue(BuildKey(architecture, installType), out detail);
    }

    public static string BuildKey(Architecture architecture, LauncherInstallType installType)
        => $"{architecture}-{installType}".ToLowerInvariant();
}

public sealed class LauncherReleaseDetail
{
    [JsonProperty("version")]
    public string Version { get; set; } = "";

    [JsonProperty("architecture")]
    public string Architecture { get; set; } = "";

    [JsonProperty("install_type")]
    public string InstallType { get; set; } = "";

    [JsonProperty("build_time")]
    public DateTimeOffset BuildTime { get; set; }

    /// <summary>A release can opt out of self-update; the launcher then only offers the setup package.</summary>
    [JsonProperty("disable_auto_update")]
    public bool DisableAutoUpdate { get; set; }

    [JsonProperty("required")]
    public bool Required { get; set; }

    [JsonProperty("title")]
    public string Title { get; set; } = "";

    [JsonProperty("notes")]
    public string Notes { get; set; } = "";

    [JsonProperty("manifest_url")]
    public string ManifestUrl { get; set; } = "";

    [JsonProperty("package_url")]
    public string PackageUrl { get; set; } = "";

    [JsonProperty("package_size")]
    public long PackageSize { get; set; }

    [JsonProperty("package_hash")]
    public string PackageHash { get; set; } = "";

    [JsonProperty("setup")]
    public LauncherReleaseSetup? Setup { get; set; }
}

/// <summary>Installer published next to the update package; used when self-update is not possible.</summary>
public sealed class LauncherReleaseSetup
{
    [JsonProperty("url")]
    public string Url { get; set; } = "";

    [JsonProperty("file_name")]
    public string FileName { get; set; } = "";

    [JsonProperty("size")]
    public long Size { get; set; }

    [JsonProperty("hash")]
    public string Hash { get; set; } = "";
}

/// <summary>
/// File level release manifest. Blob ids are content hashes, so a file that
/// already exists in the installation is reused instead of downloaded.
/// </summary>
public sealed class LauncherReleaseManifest
{
    [JsonProperty("version")]
    public string Version { get; set; } = "";

    [JsonProperty("architecture")]
    public string Architecture { get; set; } = "";

    [JsonProperty("install_type")]
    public string InstallType { get; set; } = "";

    [JsonProperty("file_count")]
    public int FileCount { get; set; }

    [JsonProperty("size")]
    public long Size { get; set; }

    [JsonProperty("url_prefix")]
    public string UrlPrefix { get; set; } = "";

    [JsonProperty("url_suffix")]
    public string? UrlSuffix { get; set; }

    [JsonProperty("files")]
    public List<LauncherReleaseFile> Files { get; set; } = new();

    [JsonProperty("delete_files")]
    public List<string> DeleteFiles { get; set; } = new();
}

public sealed class LauncherReleaseFile
{
    [JsonProperty("id")]
    public string Id { get; set; } = "";

    [JsonProperty("path")]
    public string Path { get; set; } = "";

    [JsonProperty("size")]
    public long Size { get; set; }

    [JsonProperty("hash")]
    public string Hash { get; set; } = "";

    [JsonProperty("url_suffix")]
    public string? UrlSuffix { get; set; }

    /// <summary>Set when the blob is zstd compressed; the launcher verifies the compressed hash too.</summary>
    [JsonProperty("compressed")]
    public bool Compressed { get; set; }

    [JsonProperty("compressed_size")]
    public long CompressedSize { get; set; }

    [JsonProperty("compressed_hash")]
    public string? CompressedHash { get; set; }
}

public sealed record UpdateCheckResult(
    bool Available,
    string CurrentVersion,
    string? LatestVersion,
    bool Required,
    string Title,
    string Notes,
    string Message,
    LauncherReleaseDetail? Detail = null,
    string? PackageUrl = null,
    string? PackageHash = null)
{
    /// <summary>A channel without a manifest can still self-update through its package;
    /// a release can explicitly opt out with <c>disable_auto_update</c>.</summary>
    public bool CanSelfUpdate => Available && Detail?.DisableAutoUpdate != true
        && (!string.IsNullOrWhiteSpace(Detail?.ManifestUrl) || !string.IsNullOrWhiteSpace(PackageUrl));
}

/// <summary>One file the update has to produce, with the exact source it comes from.</summary>
public sealed record UpdateFilePlan(
    string Id,
    string RelativePath,
    long Size,
    string Hash,
    string Url,
    bool Compressed,
    string? LocalSourcePath,
    long CompressedSize = 0,
    string? CompressedHash = null)
{
    public bool Reused => LocalSourcePath is not null;
}

public sealed record UpdatePlan(
    bool CanApply,
    string Version,
    string Message,
    IReadOnlyList<UpdateFilePlan> Download,
    IReadOnlyList<UpdateFilePlan> Reuse,
    IReadOnlyList<string> Deletions,
    long DownloadBytes,
    long InstallBytes)
{
    public int InstallFileCount => Download.Count + Reuse.Count;

    public static UpdatePlan Blocked(string version, string message)
        => new(false, version, message, Array.Empty<UpdateFilePlan>(), Array.Empty<UpdateFilePlan>(),
            Array.Empty<string>(), 0, 0);
}

public sealed record UpdateStageResult(
    bool Success,
    UpdatePhase Phase,
    string Message,
    string? StagingDirectory = null,
    IReadOnlyList<string>? Files = null)
{
    public IReadOnlyList<string> StagedFiles => Files ?? Array.Empty<string>();
}

public sealed record UpdateApplyResult(
    bool Applied,
    bool Restored,
    string Message,
    int CopiedFiles,
    int DeletedFiles)
{
    public static UpdateApplyResult Failure(string message, bool restored = false)
        => new(false, restored, message, 0, 0);
}

/// <summary>Where this launcher lives and how it was deployed.</summary>
public sealed record LauncherInstallation(
    string Root,
    string ExecutablePath,
    LauncherInstallType Type,
    string TypeReason,
    string Version)
{
    public string UpdateCacheRoot => System.IO.Path.Combine(Root, "Config", "Update");
    public string ExecutableName => System.IO.Path.GetFileName(ExecutablePath);
}
