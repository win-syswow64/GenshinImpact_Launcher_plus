using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GenShin_Launcher_Plus.Service.Screenshot;

/// <summary>
/// A configured screenshot source. Removing an entry only removes the
/// configuration; it never removes the directory or the user's images.
/// </summary>
public sealed class ScreenshotFolderEntry
{
    public string FolderPath { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool IsBackup { get; set; }
    public bool IsEnabled { get; set; } = true;

    [JsonIgnore]
    public bool Exists => Directory.Exists(FolderPath);

    [JsonIgnore]
    public string StatusText => Exists ? "可用" : "路径不存在或当前磁盘不可用";

    public ScreenshotFolderEntry Clone() => new()
    {
        FolderPath = FolderPath,
        DisplayName = DisplayName,
        IsBackup = IsBackup,
        IsEnabled = IsEnabled,
    };
}

/// <summary>
/// Persists screenshot roots independently of game files. The storage format
/// is deliberately small and replaceable so a failed write cannot destroy the
/// previous directory list.
/// </summary>
public sealed class ScreenshotFolderService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly object _gate = new();
    private readonly string _configPath;
    private readonly List<ScreenshotFolderEntry> _folders = new();

    public string StorageRoot { get; }
    public string DefaultOutputDirectory { get; }
    public string? LastWarning { get; private set; }

    public event EventHandler? Changed;

    public ScreenshotFolderService(string? storageRoot = null, string? defaultOutputDirectory = null)
    {
        StorageRoot = NormalizePath(storageRoot) ?? Path.Combine(Service.Shell.UserDataLocation.Resolve(), "ScreenshotConfig");
        DefaultOutputDirectory = NormalizePath(defaultOutputDirectory) ?? Path.Combine(Service.Shell.UserDataLocation.Resolve(), "Screenshots");
        _configPath = Path.Combine(StorageRoot, "folders.json");
        Load();
    }

    public IReadOnlyList<ScreenshotFolderEntry> Folders
    {
        get
        {
            lock (_gate)
                return _folders.Select(x => x.Clone()).ToArray();
        }
    }

    public IReadOnlyList<string> GetEnabledPaths()
    {
        lock (_gate)
        {
            return _folders
                .Where(x => x.IsEnabled)
                .Select(x => x.FolderPath)
                .ToArray();
        }
    }

    public bool TryAddFolder(string folderPath, string? displayName, bool isBackup, out ScreenshotFolderEntry? entry, out string message)
    {
        entry = null;
        var normalized = NormalizePath(folderPath);
        if (normalized is null)
        {
            message = "截图目录路径无效。";
            return false;
        }

        lock (_gate)
        {
            var existing = _folders.FirstOrDefault(x => PathsEqual(x.FolderPath, normalized));
            if (existing != null)
            {
                existing.IsEnabled = true;
                existing.IsBackup |= isBackup;
                if (!string.IsNullOrWhiteSpace(displayName)) existing.DisplayName = displayName.Trim();
                entry = existing.Clone();
                PersistNoLock();
                message = existing.Exists ? "截图目录已存在。" : "目录已保存，但当前路径不可用。";
            }
            else
            {
                entry = new ScreenshotFolderEntry
                {
                    FolderPath = normalized,
                    DisplayName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(normalized) : displayName.Trim(),
                    IsBackup = isBackup,
                    IsEnabled = true,
                };
                _folders.Add(entry);
                PersistNoLock();
                message = entry.Exists ? "截图目录已添加。" : "目录已保存，但当前路径不可用。";
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool EnsureFolder(string folderPath, string? displayName = null, bool isBackup = false)
    {
        return TryAddFolder(folderPath, displayName, isBackup, out _, out _);
    }

    public bool RemoveFolder(string folderPath)
    {
        var normalized = NormalizePath(folderPath);
        if (normalized is null) return false;

        bool removed;
        lock (_gate)
        {
            removed = _folders.RemoveAll(x => PathsEqual(x.FolderPath, normalized)) > 0;
            if (removed) PersistNoLock();
        }

        if (removed) Changed?.Invoke(this, EventArgs.Empty);
        return removed;
    }

    public bool SetBackup(string folderPath, bool isBackup)
    {
        var normalized = NormalizePath(folderPath);
        if (normalized is null) return false;

        bool changed = false;
        lock (_gate)
        {
            var entry = _folders.FirstOrDefault(x => PathsEqual(x.FolderPath, normalized));
            if (entry != null && entry.IsBackup != isBackup)
            {
                entry.IsBackup = isBackup;
                PersistNoLock();
                changed = true;
            }
        }

        if (changed) Changed?.Invoke(this, EventArgs.Empty);
        return changed;
    }

    public IReadOnlyList<string> GetWarnings()
    {
        lock (_gate)
        {
            return _folders
                .Where(x => !x.Exists)
                .Select(x => $"{x.DisplayName}: {x.FolderPath}")
                .ToArray();
        }
    }

    public void Reload() => Load();

    private void Load()
    {
        lock (_gate)
        {
            _folders.Clear();
            LastWarning = null;
            try
            {
                if (!File.Exists(_configPath)) return;
                var loaded = JsonSerializer.Deserialize<List<ScreenshotFolderEntry>>(File.ReadAllText(_configPath), JsonOptions);
                if (loaded is null) return;
                foreach (var item in loaded)
                {
                    var normalized = NormalizePath(item.FolderPath);
                    if (normalized is null || _folders.Any(x => PathsEqual(x.FolderPath, normalized))) continue;
                    item.FolderPath = normalized;
                    item.DisplayName = string.IsNullOrWhiteSpace(item.DisplayName) ? Path.GetFileName(normalized) : item.DisplayName.Trim();
                    _folders.Add(item);
                }
            }
            catch (Exception ex)
            {
                LastWarning = $"无法读取截图目录配置：{ex.Message}";
            }
        }
    }

    private void PersistNoLock()
    {
        try
        {
            Directory.CreateDirectory(StorageRoot);
            var tempPath = _configPath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(_folders, JsonOptions));
            File.Move(tempPath, _configPath, true);
            LastWarning = null;
        }
        catch (Exception ex)
        {
            LastWarning = $"无法保存截图目录配置：{ex.Message}";
        }
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.GetFullPath(path.Trim());
            return Path.TrimEndingDirectorySeparator(full);
        }
        catch
        {
            return null;
        }
    }

    private static bool PathsEqual(string left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
