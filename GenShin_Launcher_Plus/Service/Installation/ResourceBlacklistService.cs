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

public sealed class ResourceBlacklistOptions
{
    public bool Enabled { get; init; }
    public string? FilePath { get; init; }
}

public sealed record ResourceBlacklistReadResult(IReadOnlyList<string> Patterns, string? Error);

public static class ResourceBlacklistService
{
    public static IReadOnlyList<string> ReadPatterns(ResourceBlacklistOptions options)
        => Read(options).Patterns;

    public static ResourceBlacklistReadResult Read(ResourceBlacklistOptions options)
    {
        if (!options.Enabled || string.IsNullOrWhiteSpace(options.FilePath) || !File.Exists(options.FilePath))
            return new(Array.Empty<string>(), null);
        try
        {
            var patterns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var invalid = 0;
            foreach (var line in File.ReadLines(options.FilePath))
            {
                var raw = line.Trim();
                if (raw.Length == 0 || raw.StartsWith('#') || raw.StartsWith(';')) continue;
                if (raw.StartsWith('{'))
                {
                    try
                    {
                        using var json = JsonDocument.Parse(raw);
                        if (json.RootElement.TryGetProperty("fileName", out var fileName) &&
                            fileName.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(fileName.GetString()))
                        {
                            patterns.Add(fileName.GetString()!);
                        }
                        else invalid++;
                    }
                    catch (JsonException) { invalid++; }
                }
                else
                {
                    // Launcher-local files may intentionally contain plain
                    // glob patterns; keep that format separate from the
                    // official JSON-lines blacklist above.
                    patterns.Add(raw);
                }
            }
            var error = invalid == 0 ? null : $"资源黑名单中有 {invalid} 行无法解析，已忽略。";
            if (error != null) Logger.Warn(error, "Install");
            return new(patterns.ToList(), error);
        }
        catch (Exception ex)
        {
            var error = $"无法读取资源黑名单：{ex.Message}";
            Logger.Warn(error, "Install");
            return new(Array.Empty<string>(), error);
        }
    }

    public static bool IsBlacklisted(string relativePath, IReadOnlyList<string> patterns)
    {
        var path = relativePath.Replace('\\', '/');
        foreach (var raw in patterns)
        {
            var pattern = raw.Replace('\\', '/');
            if (pattern.Length == 0) continue;
            var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            if (Regex.IsMatch(path, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return true;
        }
        return false;
    }

    public static int Apply(ChunkDownloadPlan plan, ResourceBlacklistOptions options)
    {
        var patterns = ReadPatterns(options);
        if (patterns.Count == 0) return 0;
        var before = plan.Files.Count;
        plan.Files = plan.Files.Where(x => !IsBlacklisted(x.RelativePath, patterns)).ToList();
        plan.TotalFiles = plan.Files.Count;
        plan.TotalChunks = plan.Files.Sum(x => x.Chunks.Count);
        plan.TotalBytes = plan.Files.Sum(x => x.Chunks.Sum(c => c.CompressedSize));
        plan.TotalUncompressedBytes = plan.Files.Sum(x => x.Size);
        return before - plan.Files.Count;
    }
}
