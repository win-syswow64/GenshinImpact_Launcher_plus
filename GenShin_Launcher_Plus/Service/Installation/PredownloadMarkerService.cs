using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service;

public sealed class PredownloadMarker
{
    [JsonPropertyName("schema")] public int Schema { get; set; } = 1;
    [JsonPropertyName("game_biz")] public string GameBiz { get; set; } = "";
    [JsonPropertyName("install_path")] public string InstallPath { get; set; } = "";
    [JsonPropertyName("local_version")] public string LocalVersion { get; set; } = "";
    [JsonPropertyName("target_version")] public string TargetVersion { get; set; } = "";
    [JsonPropertyName("mode")] public GameDownloadMode Mode { get; set; }
    [JsonPropertyName("sophon_cache_ids")] public bool UsesSophonCacheIds { get; set; }
    [JsonPropertyName("languages")] public List<string> Languages { get; set; } = new();
    [JsonPropertyName("entries")] public List<PredownloadCacheEntry> Entries { get; set; } = new();
    [JsonPropertyName("committed_at")] public DateTimeOffset CommittedAt { get; set; }
}

public sealed class PredownloadCacheEntry
{
    [JsonPropertyName("relative_path")] public string RelativePath { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("md5")] public string? MD5 { get; set; }
}

/// <summary>Versioned, atomic predownload state; legacy config text is only a compatibility projection.</summary>
public static class PredownloadMarkerService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string GetMarkerPath(string installPath) => Path.Combine(installPath, ".glp-predownload.json");

    internal static bool NeedsSophonCacheMigration(PredownloadMarker marker)
        => marker.Mode == GameDownloadMode.Patch && !marker.UsesSophonCacheIds &&
            marker.Entries.Any(entry => CrossServerReuseService.IsMd5(entry.MD5) &&
                string.Equals(entry.RelativePath.Replace('\\', '/'), "ldiff/" + entry.MD5,
                    StringComparison.OrdinalIgnoreCase));

    public static async Task<bool> IsCompleteAsync(string installPath, string gameBiz, string? localVersion,
        string targetVersion, IEnumerable<string>? languages = null, CancellationToken ct = default)
    {
        var marker = TryRead(installPath);
        if (marker == null || marker.Schema != 1 ||
            !string.Equals(marker.GameBiz, gameBiz, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(GameInstallCoordinator.NormalizePath(marker.InstallPath),
                GameInstallCoordinator.NormalizePath(installPath), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(marker.TargetVersion, targetVersion, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(localVersion) && !string.Equals(marker.LocalVersion, localVersion, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (languages != null)
        {
            var expectedLanguages = NormalizeLanguages(languages);
            if (!marker.Languages.SequenceEqual(expectedLanguages, StringComparer.OrdinalIgnoreCase)) return false;
        }
        if (!File.Exists(Path.Combine(installPath, "config.ini"))) return false;
        foreach (var entry in marker.Entries)
        {
            var path = HoYoPlayApiService.ResolveSafeChildPath(installPath, entry.RelativePath);
            if (path == null || !await FileHashing.MatchesAsync(path, entry.Size, entry.MD5, ct).ConfigureAwait(false)) return false;
        }
        return marker.Entries.Count > 0;
    }

    public static PredownloadMarker? TryRead(string installPath)
    {
        try
        {
            var path = GetMarkerPath(installPath);
            return File.Exists(path) ? JsonSerializer.Deserialize<PredownloadMarker>(File.ReadAllText(path), JsonOptions) : null;
        }
        catch { return null; }
    }

    public static void Commit(PredownloadMarker marker)
    {
        if (string.IsNullOrWhiteSpace(marker.GameBiz) || string.IsNullOrWhiteSpace(marker.InstallPath) ||
            string.IsNullOrWhiteSpace(marker.TargetVersion) || marker.Entries.Count == 0)
            throw new InvalidDataException("预下载标记缺少任务身份或缓存清单。");

        var markerPath = GetMarkerPath(marker.InstallPath);
        Directory.CreateDirectory(marker.InstallPath);
        marker.CommittedAt = DateTimeOffset.UtcNow;
        WriteAtomic(markerPath, JsonSerializer.Serialize(marker, JsonOptions));
        try
        {
            var configPath = Path.Combine(marker.InstallPath, "config.ini");
            var text = File.Exists(configPath) ? File.ReadAllText(configPath) : "[General]\r\n";
            text = Regex.Replace(text, @"(?im)^\s*predownload\s*=.*(?:\r?\n|$)", "");
            var audio = string.Join('|', NormalizeLanguages(marker.Languages));
            text = text.TrimEnd() + $"\r\npredownload={marker.LocalVersion},{marker.TargetVersion},{audio}\r\n";
            WriteAtomic(configPath, text);
        }
        catch
        {
            try { if (File.Exists(markerPath)) File.Delete(markerPath); } catch { }
            throw;
        }
    }

    public static void Clear(string installPath)
    {
        var marker = GetMarkerPath(installPath);
        if (File.Exists(marker)) File.Delete(marker);
        var config = Path.Combine(installPath, "config.ini");
        if (!File.Exists(config)) return;
        var text = Regex.Replace(File.ReadAllText(config), @"(?im)^\s*predownload\s*=.*(?:\r?\n|$)", "");
        WriteAtomic(config, text);
    }

    private static List<string> NormalizeLanguages(IEnumerable<string>? values)
        => (values ?? Enumerable.Empty<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static void WriteAtomic(string path, string text)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(text);
                writer.Flush();
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
