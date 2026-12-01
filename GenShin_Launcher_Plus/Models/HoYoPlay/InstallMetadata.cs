using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace GenShin_Launcher_Plus.Models.HoYoPlay;

public sealed class DeprecatedFileConfig
{
    [JsonPropertyName("game")] public GameIdInfo? Game { get; set; }
    [JsonPropertyName("deprecated_files")] public List<DeprecatedFile> Files { get; set; } = new();
}
public sealed class DeprecatedFile
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}
public sealed class GameScanInfo
{
    [JsonPropertyName("game_id")] public string GameId { get; set; } = "";
    [JsonPropertyName("game_exe_list")] public List<GameScanExe> Executables { get; set; } = new();
}
public sealed class GameScanExe
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("md5")] public string MD5 { get; set; } = "";
}
public sealed class GamePluginRelease
{
    [JsonPropertyName("game")] public GameIdInfo? Game { get; set; }
    [JsonPropertyName("plugins")] public List<GamePlugin> Plugins { get; set; } = new();
}
public sealed class GamePlugin
{
    [JsonPropertyName("plugin_id")] public string PluginId { get; set; } = "";
    [JsonPropertyName("release_id")] public string ReleaseId { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("plugin_pkg")] public GamePluginPackage? Package { get; set; }
}
public sealed class GamePluginPackage : GamePackageFileInfo
{
    [JsonPropertyName("command")] public string Command { get; set; } = "";
    [JsonPropertyName("validation")] public string Validation { get; set; } = "";
}

public sealed class WPFPackageInfo
{
    [JsonPropertyName("game")] public GameIdInfo? Game { get; set; }
    [JsonPropertyName("wpf_package")] public WPFPackage? WPFPackage { get; set; }
}

public sealed class WPFPackage
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("md5")] public string MD5 { get; set; } = "";
    [JsonPropertyName("size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public long Size { get; set; }
}

public sealed class PkgVersionItem
{
    [JsonPropertyName("remoteName")] public string RemoteName { get; set; } = "";
    [JsonPropertyName("md5")] public string MD5 { get; set; } = "";
    [JsonPropertyName("fileSize")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public long FileSize { get; set; }
}
public sealed class SophonPatchBuild
{
    [JsonPropertyName("build_id")] public string BuildId { get; set; } = "";
    [JsonPropertyName("patch_id")] public string PatchId { get; set; } = "";
    [JsonPropertyName("tag")] public string Tag { get; set; } = "";
    [JsonPropertyName("manifests")] public List<SophonPatchManifestInfo> Manifests { get; set; } = new();
}
public sealed class SophonPatchManifestInfo
{
    [JsonPropertyName("category_id")] public string CategoryId { get; set; } = "";
    [JsonPropertyName("matching_field")] public string MatchingField { get; set; } = "";
    [JsonPropertyName("manifest")] public SophonManifestFileInfo Manifest { get; set; } = new();
    [JsonPropertyName("manifest_download")] public SophonDownloadUrl ManifestDownload { get; set; } = new();
    [JsonPropertyName("diff_download")] public SophonDownloadUrl DiffDownload { get; set; } = new();
    [JsonPropertyName("stats")] public Dictionary<string, SophonStats> Stats { get; set; } = new();
}
