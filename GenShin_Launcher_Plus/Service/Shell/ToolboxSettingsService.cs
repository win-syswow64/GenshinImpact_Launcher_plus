using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Service.Library;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.Service.Shell;

public sealed class ToolboxToolRecord
{
    public bool Visible { get; set; } = true;

    public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Per-tool configuration: which cards the feature hub shows and the validated
/// parameters the shell tools consume. A parameter that is empty, out of range or
/// not a number falls back to the documented default and reports why, so an
/// invalid value can never silently become an effective one.
/// </summary>
public sealed class ToolboxSettingsService
{
    public const string TrayNotificationKey = "show_notification";
    public const string ProtocolEnabledKey = "enabled";
    public const string BackgroundVolumeKey = "volume";
    public const string BackgroundMuteKey = "mute";
    public const string CleanupKeepLogsKey = "keep_log_files";

    private readonly object _gate = new();
    private readonly string _settingsPath;
    private Dictionary<string, ToolboxToolRecord> _tools = new(StringComparer.OrdinalIgnoreCase);

    public bool LastLoadFailed { get; private set; }

    public ToolboxSettingsService(string? path = null)
    {
        _settingsPath = string.IsNullOrWhiteSpace(path)
            ? Path.Combine(UserDataLocation.ConfigRoot, "Toolbox.json")
            : Path.GetFullPath(path);
        Load();
    }

    public string SettingsPath => _settingsPath;

    public event EventHandler? Changed;

    public IReadOnlyCollection<string> HiddenToolIds
    {
        get
        {
            lock (_gate)
                return _tools.Where(x => !x.Value.Visible).Select(x => x.Key).ToArray();
        }
    }

    public bool IsToolVisible(string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return true;
        lock (_gate)
            return !_tools.TryGetValue(toolId, out var record) || record.Visible;
    }

    public bool SetToolVisible(string toolId, bool visible)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return false;
        lock (_gate)
        {
            if (_tools.TryGetValue(toolId, out var record) && record.Visible == visible) return false;
            record ??= new ToolboxToolRecord();
            record.Visible = visible;
            _tools[toolId] = record;
            PersistNoLock();
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public string? GetParameter(string toolId, string key)
    {
        if (string.IsNullOrWhiteSpace(toolId) || string.IsNullOrWhiteSpace(key)) return null;
        lock (_gate)
            return _tools.TryGetValue(toolId, out var record)
                && record.Parameters.TryGetValue(key, out string? value)
                    ? value
                    : null;
    }

    public void SetParameter(string toolId, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(toolId) || string.IsNullOrWhiteSpace(key)) return;
        lock (_gate)
        {
            if (!_tools.TryGetValue(toolId, out var record))
            {
                record = new ToolboxToolRecord();
                _tools[toolId] = record;
            }
            if (string.IsNullOrWhiteSpace(value)) record.Parameters.Remove(key);
            else record.Parameters[key] = value.Trim();
            PersistNoLock();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool GetBool(string toolId, string key, bool fallback)
        => GetBool(toolId, key, fallback, out _);

    public bool GetBool(string toolId, string key, bool fallback, out string? warning)
    {
        warning = null;
        string? value = GetParameter(toolId, key);
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        if (bool.TryParse(value, out bool parsed)) return parsed;
        warning = $"{toolId}.{key} = “{value}” 不是布尔值，已使用默认值 {(fallback ? "开" : "关")}。";
        return fallback;
    }

    public int GetInt(string toolId, string key, int fallback, int min, int max)
        => GetInt(toolId, key, fallback, min, max, out _);

    public int GetInt(string toolId, string key, int fallback, int min, int max, out string? warning)
    {
        warning = null;
        int clampedFallback = Math.Clamp(fallback, min, max);
        string? value = GetParameter(toolId, key);
        if (string.IsNullOrWhiteSpace(value)) return clampedFallback;
        if (!int.TryParse(value, out int parsed))
        {
            warning = $"{toolId}.{key} = “{value}” 不是整数，已使用默认值 {clampedFallback}。";
            return clampedFallback;
        }
        if (parsed < min || parsed > max)
        {
            warning = $"{toolId}.{key} = {parsed} 超出 {min}–{max}，已使用默认值 {clampedFallback}。";
            return clampedFallback;
        }
        return parsed;
    }

    public void Reload() => Load();

    private void Load()
    {
        lock (_gate)
        {
            _tools = new Dictionary<string, ToolboxToolRecord>(StringComparer.OrdinalIgnoreCase);
            LastLoadFailed = false;
            try
            {
                if (!File.Exists(_settingsPath)) return;
                var loaded = JsonConvert.DeserializeObject<Dictionary<string, ToolboxToolRecord>>(
                    AtomicJsonFile.Read(_settingsPath));
                if (loaded is null) return;
                foreach (var pair in loaded)
                {
                    if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null) continue;
                    pair.Value.Parameters ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    _tools[pair.Key] = pair.Value;
                }
            }
            catch (Exception ex)
            {
                LastLoadFailed = true;
                Logger.Warn($"Unable to read toolbox settings: {ex.Message}", "Toolbox");
            }
        }
    }

    private void PersistNoLock()
    {
        try { AtomicJsonFile.Write(_settingsPath, _tools); }
        catch (Exception ex)
        {
            LastLoadFailed = true;
            Logger.Warn($"Unable to save toolbox settings: {ex.Message}", "Toolbox");
        }
    }
}
