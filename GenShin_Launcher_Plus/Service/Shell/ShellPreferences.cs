using System;
using GenShin_Launcher_Plus.Core;

namespace GenShin_Launcher_Plus.Service.Shell;

/// <summary>
/// Application-level preferences the shell tools page reads and writes. Keeping
/// them behind an interface lets the page and its fixtures run without a WPF
/// application, while the production implementation stays a thin adapter over the
/// settings that already exist.
/// </summary>
public interface IShellPreferences
{
    bool ShowTrayIcon { get; set; }
    int CloseBehavior { get; set; }
    bool TrayNotifications { get; set; }
    string DataRoot { get; }
    string BaseDirectory { get; }
    string? AccentColor { get; }
    void ApplyTray();
    void ApplyAccent(string hex);
}

public sealed class DataModelShellPreferences : IShellPreferences
{
    private readonly DataModel _data;
    private readonly ToolboxSettingsService _toolbox;
    private readonly Action? _applyTray;

    public DataModelShellPreferences(DataModel data, ToolboxSettingsService toolbox, Action? applyTray = null)
    {
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _toolbox = toolbox ?? throw new ArgumentNullException(nameof(toolbox));
        _applyTray = applyTray;
    }

    public bool ShowTrayIcon
    {
        get => _data.ShowTrayIcon;
        set => _data.ShowTrayIcon = value;
    }

    public int CloseBehavior
    {
        get => _data.CloseBehaviorSetting;
        set => _data.CloseBehaviorSetting = value;
    }

    public bool TrayNotifications
    {
        get => _toolbox.GetBool("tray", ToolboxSettingsService.TrayNotificationKey, true);
        set => _toolbox.SetParameter("tray", ToolboxSettingsService.TrayNotificationKey, value.ToString());
    }

    public string DataRoot => UserDataLocation.Resolve();

    public string BaseDirectory => AppContext.BaseDirectory;

    public string? AccentColor => _data.AccentColor;

    public void ApplyTray() => _applyTray?.Invoke();

    /// <summary>Persists the accent colour and pushes the shared palette to the UI resources.</summary>
    public void ApplyAccent(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        _data.AccentColor = hex;
        var palette = BackgroundColorTheme.FromAccent(hex);
        var accent = BackgroundColorTheme.Parse(palette.Accent);
        var light = BackgroundColorTheme.Parse(palette.Light);
        var dark = BackgroundColorTheme.Parse(palette.Dark);
        if (accent is null || light is null || dark is null) return;
        App.Current?.ApplyAccentResources(accent.Value, light.Value, dark.Value);
    }
}
