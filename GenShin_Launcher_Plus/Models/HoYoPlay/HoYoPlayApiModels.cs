using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace GenShin_Launcher_Plus.Models.HoYoPlay;

// === API Response Wrappers ===

public class HoYoApiResponse<T>
{
    [JsonPropertyName("retcode")]
    public long Retcode { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; }

    [JsonPropertyName("data")]
    public T Data { get; set; }
}

// === Game Package ===

public class GamePackageResponse
{
    [JsonPropertyName("game_packages")]
    public List<GamePackageInfo> GamePackages { get; set; }
}

public class GamePackageInfo
{
    [JsonPropertyName("game")]
    public GameIdInfo Game { get; set; }

    [JsonPropertyName("main")]
    public GamePackageVersionInfo Main { get; set; }

    [JsonPropertyName("pre_download")]
    public GamePackageVersionInfo PreDownload { get; set; }
}

public class GameIdInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; }

    [JsonPropertyName("biz")]
    public string Biz { get; set; }
}

public class GamePackageVersionInfo
{
    [JsonPropertyName("major")]
    public GamePackageResourceInfo Major { get; set; }

    [JsonPropertyName("patches")]
    public List<GamePackageResourceInfo> Patches { get; set; }
}

public class GamePackageResourceInfo
{
    [JsonPropertyName("version")]
    public string Version { get; set; }

    [JsonPropertyName("game_pkgs")]
    public List<GamePackageFileInfo> GamePackages { get; set; }

    [JsonPropertyName("audio_pkgs")]
    public List<GamePackageFileInfo> AudioPackages { get; set; }

    [JsonPropertyName("res_list_url")]
    public string ResListUrl { get; set; }
}

public class GamePackageFileInfo
{
    [JsonPropertyName("language")]
    public string Language { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; }

    [JsonPropertyName("md5")]
    public string MD5 { get; set; }

    [JsonPropertyName("size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public long Size { get; set; }

    [JsonPropertyName("decompressed_size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public long DecompressedSize { get; set; }
}

// === Game Branch (for chunk download mode) ===

public class GameBranchResponse
{
    [JsonPropertyName("game_branches")]
    public List<GameBranchInfo> GameBranches { get; set; }
}

public class GameBranchInfo
{
    [JsonPropertyName("game")]
    public GameIdInfo Game { get; set; }

    [JsonPropertyName("main")]
    public GameBranchPackageInfo Main { get; set; }

    [JsonPropertyName("pre_download")]
    public GameBranchPackageInfo PreDownload { get; set; }
}

public class GameBranchPackageInfo
{
    [JsonPropertyName("package_id")]
    public string PackageId { get; set; }

    [JsonPropertyName("branch")]
    public string Branch { get; set; }

    [JsonPropertyName("password")]
    public string Password { get; set; }

    [JsonPropertyName("tag")]
    public string Tag { get; set; }

    [JsonPropertyName("diff_tags")]
    public List<string> DiffTags { get; set; }

    [JsonPropertyName("categories")]
    public List<GameBranchPackageCategory> Categories { get; set; }
}

public class GameBranchPackageCategory
{
    [JsonPropertyName("category_id")]
    public string CategoryId { get; set; }

    [JsonPropertyName("matching_field")]
    public string MatchingField { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("scenarios")]
    public List<string>? Scenarios { get; set; }
}

// === Game Config ===

public class GameConfigResponse
{
    [JsonPropertyName("launch_configs")]
    public List<GameLaunchConfig> LaunchConfigs { get; set; }
}

public class GameInfoResponse
{
    [JsonPropertyName("games")]
    public List<GameInfo> Games { get; set; } = new();
}

public class GameInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("biz")]
    public string Biz { get; set; } = "";

    [JsonPropertyName("display")]
    public GameInfoDisplay? Display { get; set; }

    [JsonPropertyName("reservation")]
    public GameInfoReservation? Reservation { get; set; }

    [JsonPropertyName("display_status")]
    public string DisplayStatus { get; set; } = "";
}

public class GameInfoDisplay
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("introduction")]
    public string Introduction { get; set; } = "";
}

public class GameInfoReservation
{
    [JsonPropertyName("link")]
    public string? Link { get; set; }
}

public class GameReservationContent
{
    [JsonPropertyName("language")]
    public string Language { get; set; } = "";

    [JsonPropertyName("resolved_language")]
    public string ResolvedLanguage { get; set; } = "";

    [JsonPropertyName("introduction")]
    public string Introduction { get; set; } = "";
}

public class GameDXConfig
{
    [JsonPropertyName("game")]
    public GameIdInfo? Game { get; set; }

    [JsonPropertyName("enable_dx_switch")]
    public bool EnableDXSwitch { get; set; }

    [JsonPropertyName("cmd_args")]
    public string? CmdArgs { get; set; }

    [JsonPropertyName("use_dx12_by_default")]
    public bool UseDX12ByDefault { get; set; }

    [JsonPropertyName("force_enable")]
    public bool ForceEnable { get; set; }

    [JsonPropertyName("dx11_cmd_args")]
    public string? DX11CmdArgs { get; set; }

    [JsonPropertyName("support_list")]
    public List<string> SupportList { get; set; } = new();

    [JsonIgnore]
    public bool SupportsDX12 => EnableDXSwitch || ForceEnable || UseDX12ByDefault;
}

public class GetDXConfigsRequest
{
    [JsonPropertyName("launcher_id")]
    public string LauncherId { get; set; } = "";

    [JsonPropertyName("game_ids")]
    public List<string> GameIds { get; set; } = new();

    [JsonPropertyName("language")]
    public string Language { get; set; } = "zh-cn";

    [JsonPropertyName("gpu_info")]
    public List<GPUInfo> GpuInfo { get; set; } = new();

    [JsonPropertyName("os_major_version")]
    public string OSMajorVersion { get; set; } = "";

    [JsonPropertyName("os_minor_version")]
    public string OSMinorVersion { get; set; } = "";

    [JsonPropertyName("os_build_number")]
    public string OSBuildNumber { get; set; } = "";
}

public class GPUInfo
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("driver_version")]
    public string DriverVersion { get; set; } = "";
}

public class GetDXConfigsResponse
{
    [JsonPropertyName("dx_configs")]
    public List<GameDXConfig> DXConfigs { get; set; } = new();
}

public class GameLaunchConfig
{
    [JsonPropertyName("enable_scenario_pkg")]
    public bool EnableScenarioPackage { get; set; }

    [JsonPropertyName("local_scenario_config_path")]
    public string? LocalScenarioConfigPath { get; set; }

    [JsonPropertyName("res_category_dir")]
    public string? ResourceCategoryFile { get; set; }

    [JsonPropertyName("game_res_cut_dir")]
    public string? RemovedResourceFile { get; set; }

    [JsonPropertyName("game_screenshot_dir")]
    public string? ScreenshotDirectory { get; set; }

    [JsonPropertyName("audio_pkg_scan_dir")]
    public string? AudioPackageScanFile { get; set; }

    [JsonPropertyName("audio_pkg_res_dir")]
    public string? AudioResourceDirectory { get; set; }

    [JsonPropertyName("audio_pkg_cache_dir")]
    public string? AudioPackageCacheDirectory { get; set; }

    [JsonPropertyName("game_cached_res_dir")]
    public string? GameCachedResourceDirectory { get; set; }

    [JsonPropertyName("blacklist_dir")]
    public string? BlacklistDirectory { get; set; }

    [JsonPropertyName("wpf_exe_dir")]
    public string? WpfExecutableDirectory { get; set; }

    [JsonPropertyName("wpf_pkg_version_dir")]
    public string? WpfPackageVersionDirectory { get; set; }

    [JsonPropertyName("enable_resource_blacklist")]
    public bool EnableResourceBlacklist { get; set; }

    [JsonPropertyName("enable_ldiff")]
    public bool EnableLdiff { get; set; }

    [JsonPropertyName("enable_audio_pkg_mgmt")]
    public bool EnableAudioPackageManagement { get; set; }

    [JsonPropertyName("game")]
    public GameIdInfo Game { get; set; }

    [JsonPropertyName("exe_file_name")]
    public string ExeFileName { get; set; }

    [JsonPropertyName("installation_dir")]
    public string InstallationDir { get; set; }

    [JsonPropertyName("default_download_mode")]
    public string DefaultDownloadMode { get; set; }
}

// === Game Channel SDK ===

public class GameChannelSdkResponse
{
    [JsonPropertyName("game_channel_sdks")]
    public List<GameChannelSdkInfo> GameChannelSDKs { get; set; }
}

public class GameChannelSdkInfo
{
    [JsonPropertyName("game")]
    public GameIdInfo Game { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; }

    [JsonPropertyName("channel_sdk_pkg")]
    public GameChannelSdkPackage ChannelSDKPackage { get; set; }

    [JsonPropertyName("pkg_version_file_name")]
    public string PkgVersionFileName { get; set; }
}

public class GameChannelSdkPackage
{
    [JsonPropertyName("url")]
    public string Url { get; set; }

    [JsonPropertyName("md5")]
    public string MD5 { get; set; }

    [JsonPropertyName("size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public long Size { get; set; }

    [JsonPropertyName("decompressed_size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public long DecompressedSize { get; set; }
}

// === Sophon Chunk Build (from downloader API) ===

public class SophonChunkBuildResponse
{
    [JsonPropertyName("build_id")]
    public string BuildId { get; set; }

    [JsonPropertyName("tag")]
    public string Tag { get; set; }

    [JsonPropertyName("manifests")]
    public List<SophonManifestInfo> Manifests { get; set; }
}

public class SophonManifestInfo
{
    [JsonPropertyName("category_id")]
    public string CategoryId { get; set; }

    [JsonPropertyName("category_name")]
    public string CategoryName { get; set; }

    [JsonPropertyName("matching_field")]
    public string MatchingField { get; set; }

    [JsonPropertyName("manifest")]
    public SophonManifestFileInfo Manifest { get; set; }

    [JsonPropertyName("chunk_download")]
    public SophonDownloadUrl ChunkDownload { get; set; }

    [JsonPropertyName("manifest_download")]
    public SophonDownloadUrl ManifestDownload { get; set; }

    [JsonPropertyName("stats")]
    public SophonStats Stats { get; set; }

    [JsonPropertyName("deduplicated_stats")]
    public SophonStats DeduplicatedStats { get; set; }
}

public class SophonManifestFileInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; }

    [JsonPropertyName("checksum")]
    public string Checksum { get; set; }

    [JsonPropertyName("compressed_size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public long CompressedSize { get; set; }

    [JsonPropertyName("uncompressed_size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public long UncompressedSize { get; set; }
}

public class SophonDownloadUrl
{
    public string BuildUrl(string id)
    {
        var url = $"{UrlPrefix.TrimEnd('/')}/{System.Uri.EscapeDataString(id)}";
        return string.IsNullOrWhiteSpace(UrlSuffix) ? url : $"{url}?{UrlSuffix.TrimStart('?')}";
    }

    [JsonPropertyName("encryption")]
    public int Encryption { get; set; }

    [JsonPropertyName("password")]
    public string Password { get; set; }

    [JsonPropertyName("compression")]
    public int Compression { get; set; }

    [JsonPropertyName("url_prefix")]
    public string UrlPrefix { get; set; }

    [JsonPropertyName("url_suffix")]
    public string UrlSuffix { get; set; }
}

public class SophonStats
{
    [JsonPropertyName("compressed_size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public long CompressedSize { get; set; }

    [JsonPropertyName("uncompressed_size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public long UncompressedSize { get; set; }

    [JsonPropertyName("file_count")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public int FileCount { get; set; }

    [JsonPropertyName("chunk_count")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public int ChunkCount { get; set; }
}
