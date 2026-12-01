using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models.HoYoPlay;

namespace GenShin_Launcher_Plus.Service;

internal sealed class SophonResourceSelection
{
    private readonly Dictionary<string, GameBranchPackageCategory> _categories;
    private readonly HashSet<string> _removedCategories;
    private readonly HashSet<string> _removedFiles;
    private readonly string _scenario;

    private SophonResourceSelection(GameBranchPackageInfo branch, string scenario,
        HashSet<string> removedCategories, HashSet<string> removedFiles)
    {
        _scenario = scenario;
        _removedCategories = removedCategories;
        _removedFiles = removedFiles;
        _categories = (branch.Categories ?? []).Where(category => !string.IsNullOrEmpty(category.CategoryId))
            .DistinctBy(category => category.CategoryId).ToDictionary(category => category.CategoryId);
    }

    public static async Task<SophonResourceSelection> ReadAsync(GameBranchPackageInfo branch, string installPath,
        GameLaunchConfig? config, CancellationToken ct)
    {
        var scenario = "CATEGORY_SCENARIO_FULL";
        if (config?.EnableScenarioPackage == true)
        {
            await ReadRecordsAsync(installPath, config.LocalScenarioConfigPath, doc =>
            {
                if (doc.TryGetProperty("packageType", out var type) && type.ValueEquals("BASE"))
                    scenario = "CATEGORY_SCENARIO_BASE";
            }, ct);
        }

        var removedCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await ReadRecordsAsync(installPath, config?.ResourceCategoryFile, doc =>
        {
            if (doc.TryGetProperty("is_delete", out var deleted) && deleted.ValueKind == JsonValueKind.True &&
                doc.TryGetProperty("category", out var category) && category.GetString() is { Length: > 0 } field)
                removedCategories.Add(field);
        }, ct);

        var removedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await ReadRecordsAsync(installPath, config?.RemovedResourceFile, doc =>
        {
            if (doc.TryGetProperty("fileName", out var name) && name.GetString() is { Length: > 0 } file)
                removedFiles.Add(NormalizePath(file));
        }, ct);
        return new SophonResourceSelection(branch, scenario, removedCategories, removedFiles);
    }

    public string? GetMatchingField(string categoryId, string? matchingField)
        => _categories.TryGetValue(categoryId ?? "", out var category) && !string.IsNullOrWhiteSpace(category.MatchingField)
            ? category.MatchingField : matchingField;

    public bool Includes(string categoryId, string? matchingField, bool includeAudio, IReadOnlySet<string>? audioFields,
        bool audioOnly = false)
    {
        _categories.TryGetValue(categoryId ?? "", out var category);
        var field = GetMatchingField(categoryId, matchingField);
        var isAudio = category?.Type == "CATEGORY_TYPE_AUDIO" || HoYoPlayApiService.IsAudioManifest(field);
        if (audioOnly && !isAudio) return false;
        if (field != null && _removedCategories.Contains(field)) return false;
        if (category?.Scenarios is { Count: > 0 } scenarios && !scenarios.Contains(_scenario)) return false;
        return IncludesLanguage(field, includeAudio, audioFields, isAudio);
    }

    public static bool IncludesLanguage(string? field, bool includeAudio, IReadOnlySet<string>? audioFields,
        bool isAudio = false)
    {
        var language = HoYoPlayApiService.GetAudioManifestLanguage(field);
        if (language == null && !isAudio) return true;
        return includeAudio && (audioFields is not { Count: > 0 } || language != null && audioFields.Contains(language));
    }

    public bool IsRemoved(string relativePath, string fullPath)
        => _removedFiles.Contains(NormalizePath(relativePath)) && !File.Exists(fullPath);

    private static string NormalizePath(string path) => path.Replace('\\', '/');

    private static async Task ReadRecordsAsync(string root, string? relativePath, Action<JsonElement> accept, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return;
        var path = HoYoPlayApiService.ResolveSafeChildPath(root, relativePath);
        if (path == null || !File.Exists(path) || !CrossServerReuseService.IsSafePath(root, path)) return;
        try
        {
            using var reader = File.OpenText(path);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object) accept(doc.RootElement);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Logger.Warn($"无法读取本地资源配置 {Path.GetFileName(path)}: {ex.Message}", "Sophon");
        }
    }
}
