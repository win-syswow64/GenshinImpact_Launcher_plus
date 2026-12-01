using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace GenShin_Launcher_Plus.Service;

/// <summary>Removes launcher intermediates without following junctions or removing installed files.</summary>
public static class CancelledDownloadCleanup
{
    private static readonly HashSet<string> PrivateCacheDirectories = new(StringComparer.OrdinalIgnoreCase)
        { ".glp-singlefile-cache", ".glp-package-cache" };
    private static readonly HashSet<string> SharedCacheDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "chunk", "ldiff" };

    public static IReadOnlyList<string> Clean(string installPath)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath)) return errors;
        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installPath));
            if (string.Equals(root, Path.TrimEndingDirectorySeparator(Path.GetPathRoot(root)!), StringComparison.OrdinalIgnoreCase))
                return new[] { "拒绝清理磁盘根目录" };
            for (var ancestor = new DirectoryInfo(root); ancestor != null; ancestor = ancestor.Parent)
                if ((ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                    return new[] { "安装路径包含链接，未清理中间文件" };
        }
        catch (Exception ex) { return new[] { ex.Message }; }

        var marker = PredownloadMarkerService.TryRead(root);
        var preserveMarker = marker is { Schema: 1, Mode: GameDownloadMode.Chunk or GameDownloadMode.Patch, Entries.Count: > 0 };
        void Visit(string path, bool privateCache, bool sharedCache)
        {
            var full = Path.GetFullPath(path);
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("清理路径超出安装目录");
            var attributes = File.GetAttributes(full);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("未清理链接：" + full);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                foreach (var child in Directory.EnumerateFileSystemEntries(full)) Attempt(child, privateCache, sharedCache);
                if (privateCache && Directory.GetFileSystemEntries(full).Length == 0) Directory.Delete(full);
                return;
            }
            var name = Path.GetFileName(full);
            var ownedPart = name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && IsDownloadMetadata(full + ".json");
            var orphanedMetadata = name.EndsWith(".part.json", StringComparison.OrdinalIgnoreCase) &&
                !File.Exists(full[..^5]) && IsDownloadMetadata(full);
            var temporary = Regex.IsMatch(name, @"\.[0-9a-f]{32}\.(tmp|extract|patch|link)$", RegexOptions.IgnoreCase);
            if (privateCache || ownedPart || orphanedMetadata || temporary ||
                !sharedCache && (name.EndsWith("_tmp", StringComparison.OrdinalIgnoreCase) ||
                    name == ".glp-predownload.json" && !preserveMarker))
            {
                File.Delete(full);
                if (name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && File.Exists(full + ".json")) File.Delete(full + ".json");
            }
        }
        void Attempt(string path, bool privateCache, bool sharedCache)
        {
            try { Visit(path, privateCache, sharedCache); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) { errors.Add(ex.Message); }
        }
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(root))
            {
                var name = Path.GetFileName(path);
                var directory = Directory.Exists(path);
                Attempt(path, directory && PrivateCacheDirectories.Contains(name), directory && SharedCacheDirectories.Contains(name));
            }
        }
        catch (Exception ex) { errors.Add(ex.Message); }
        return errors;
    }

    private static bool IsDownloadMetadata(string path)
    {
        try
        {
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            return (json.RootElement.TryGetProperty("url", out var url) || json.RootElement.TryGetProperty("Url", out url)) && url.ValueKind == JsonValueKind.String &&
                Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
                (json.RootElement.TryGetProperty("expectedLength", out var length) || json.RootElement.TryGetProperty("ExpectedLength", out length)) && length.TryGetInt64(out var size) && size >= 0;
        }
        catch { return false; }
    }
}
