using System;
using System.IO;
using System.Text.Json;

namespace GenShin_Launcher_Plus.Service.Screenshot;

public enum ScreenshotOutputFormat
{
    Png,
    Jpeg,
    Bmp,
    Gif,
}

public enum ScreenshotCaptureTarget
{
    PrimaryScreen,
    ForegroundWindow,
}

public sealed class ScreenshotSettings
{
    public ScreenshotOutputFormat Format { get; set; } = ScreenshotOutputFormat.Png;
    public int Quality { get; set; } = 90;
    public ScreenshotCaptureTarget Target { get; set; } = ScreenshotCaptureTarget.PrimaryScreen;
    public bool RequestHdr { get; set; }
    public bool IncludeCursor { get; set; }
    public string OutputDirectory { get; set; } = string.Empty;
    public int MaxDecodeWidth { get; set; } = 4096;
    public int MaxImagePixels { get; set; } = 64_000_000;

    public ScreenshotSettings Clone() => new()
    {
        Format = Format,
        Quality = Quality,
        Target = Target,
        RequestHdr = RequestHdr,
        IncludeCursor = IncludeCursor,
        OutputDirectory = OutputDirectory,
        MaxDecodeWidth = MaxDecodeWidth,
        MaxImagePixels = MaxImagePixels,
    };

    public void Normalize(string fallbackOutputDirectory)
    {
        Quality = Math.Clamp(Quality, 1, 100);
        MaxDecodeWidth = Math.Clamp(MaxDecodeWidth, 256, 16_384);
        MaxImagePixels = Math.Clamp(MaxImagePixels, 1_000_000, 256_000_000);
        if (!Enum.IsDefined(Format)) Format = ScreenshotOutputFormat.Png;
        if (!Enum.IsDefined(Target)) Target = ScreenshotCaptureTarget.PrimaryScreen;
        try
        {
            OutputDirectory = string.IsNullOrWhiteSpace(OutputDirectory)
                ? Path.GetFullPath(fallbackOutputDirectory)
                : Path.GetFullPath(OutputDirectory.Trim());
        }
        catch
        {
            OutputDirectory = Path.GetFullPath(fallbackOutputDirectory);
        }
    }
}

/// <summary>Persistent B5 capture/encoding settings with bounded values.</summary>
public sealed class ScreenshotSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string _settingsPath;
    private readonly string _fallbackOutputDirectory;

    public ScreenshotSettings Current { get; private set; }
    public string SettingsPath => _settingsPath;
    public string? LastWarning { get; private set; }

    public event EventHandler? Changed;

    public ScreenshotSettingsService(string? storageRoot = null, string? fallbackOutputDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(storageRoot)
            ? Path.Combine(Service.Shell.UserDataLocation.Resolve(), "ScreenshotConfig")
            : Path.GetFullPath(storageRoot);
        _fallbackOutputDirectory = string.IsNullOrWhiteSpace(fallbackOutputDirectory)
            ? Path.Combine(Service.Shell.UserDataLocation.Resolve(), "Screenshots")
            : Path.GetFullPath(fallbackOutputDirectory);
        _settingsPath = Path.Combine(root, "settings.json");
        Current = new ScreenshotSettings();
        Load();
    }

    public ScreenshotSettings Snapshot()
    {
        lock (_gate) return Current.Clone();
    }

    public void Update(Action<ScreenshotSettings> update, bool persist = true)
    {
        lock (_gate)
        {
            update(Current);
            Current.Normalize(_fallbackOutputDirectory);
            if (persist) PersistNoLock();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Save(ScreenshotSettings settings)
    {
        lock (_gate)
        {
            Current = settings.Clone();
            Current.Normalize(_fallbackOutputDirectory);
            PersistNoLock();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Reload() => Load();

    private void Load()
    {
        lock (_gate)
        {
            LastWarning = null;
            try
            {
                if (File.Exists(_settingsPath))
                {
                    Current = JsonSerializer.Deserialize<ScreenshotSettings>(File.ReadAllText(_settingsPath), JsonOptions)
                        ?? new ScreenshotSettings();
                }
                Current.Normalize(_fallbackOutputDirectory);
            }
            catch (Exception ex)
            {
                Current = new ScreenshotSettings();
                Current.Normalize(_fallbackOutputDirectory);
                LastWarning = $"无法读取截图设置：{ex.Message}";
            }
        }
    }

    private void PersistNoLock()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            var tempPath = _settingsPath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(Current, JsonOptions));
            File.Move(tempPath, _settingsPath, true);
            LastWarning = null;
        }
        catch (Exception ex)
        {
            LastWarning = $"无法保存截图设置：{ex.Message}";
        }
    }
}
