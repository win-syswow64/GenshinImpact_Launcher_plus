using System;
using System.Drawing;
using System.Windows.Forms;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service.Shell;

/// <summary>What the close button does when the user has not asked to exit.</summary>
public enum CloseBehavior
{
    Exit,
    MinimizeToTray,
    MinimizeToTaskbar,
}

public enum WindowCloseAction
{
    Exit,
    HideToTray,
    MinimizeToTaskbar,
}

public sealed record CloseDecision(WindowCloseAction Action, string? Warning);

/// <summary>
/// Separates "hide the window" from "quit the launcher". Hiding keeps the process
/// (and therefore any running install task) alive exactly as before; quitting goes
/// through the normal shutdown path, which stops installation workers - the
/// launcher never keeps downloading after the user chose to exit.
/// </summary>
public static class CloseBehaviorPolicy
{
    public static CloseDecision Decide(CloseBehavior behavior, bool exitRequested, bool hasActiveInstallTask)
    {
        if (exitRequested || behavior == CloseBehavior.Exit)
        {
            string? warning = hasActiveInstallTask ? "正在进行的安装任务会被中止。" : null;
            return new CloseDecision(WindowCloseAction.Exit, warning);
        }
        return behavior == CloseBehavior.MinimizeToTray
            ? new CloseDecision(WindowCloseAction.HideToTray, null)
            : new CloseDecision(WindowCloseAction.MinimizeToTaskbar, null);
    }

    public static string Describe(bool hasActiveInstallTask, int runningGameCount)
    {
        if (hasActiveInstallTask) return "有安装任务正在进行，隐藏到托盘不会中断下载。";
        if (runningGameCount > 0) return "有游戏正在运行，隐藏到托盘不会关闭游戏。";
        return "启动器仍在后台运行。";
    }

    public static string BuildTooltip(string? gameLabel, int runningGameCount)
    {
        string prefix = string.IsNullOrWhiteSpace(gameLabel) ? "原神启动器Plus" : $"原神启动器Plus · {gameLabel}";
        return runningGameCount > 0 ? $"{prefix}（{runningGameCount} 个游戏运行中）" : prefix;
    }
}

/// <summary>
/// Owns the notification-area icon. All callbacks are supplied by the application
/// and marshalled to the UI thread there, so the tray itself stays free of WPF
/// threading concerns.
/// </summary>
public sealed class TrayService : IDisposable
{
    private readonly Action _showWindow;
    private readonly Action _captureScreenshot;
    private readonly Action _exit;
    private readonly Func<bool> _notificationsEnabled;
    private NotifyIcon? _icon;
    private Icon? _ownedIcon;
    private bool _disposed;

    public TrayService(
        Action showWindow,
        Action captureScreenshot,
        Action exit,
        Func<bool>? notificationsEnabled = null)
    {
        _showWindow = showWindow ?? throw new ArgumentNullException(nameof(showWindow));
        _captureScreenshot = captureScreenshot ?? throw new ArgumentNullException(nameof(captureScreenshot));
        _exit = exit ?? throw new ArgumentNullException(nameof(exit));
        _notificationsEnabled = notificationsEnabled ?? (() => true);
    }

    public bool IsVisible => _icon is not null;

    public void Show()
    {
        if (_disposed || _icon is not null) return;
        try
        {
            _icon = new NotifyIcon
            {
                Icon = ResolveIcon(),
                Text = CloseBehaviorPolicy.BuildTooltip(null, 0),
                Visible = true,
                ContextMenuStrip = BuildMenu(),
            };
            _icon.DoubleClick += (_, _) => Invoke(_showWindow);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Tray icon could not be created: {ex.Message}", "Tray");
            _icon = null;
        }
    }

    public void Hide()
    {
        if (_icon is null) return;
        try
        {
            _icon.Visible = false;
            _icon.Dispose();
        }
        catch { }
        _icon = null;
        _ownedIcon?.Dispose();
        _ownedIcon = null;
    }

    public void UpdateTooltip(string tooltip)
    {
        if (_icon is null) return;
        try { _icon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip; }
        catch { }
    }

    public void ShowBalloon(string title, string text)
    {
        if (_icon is null || !_notificationsEnabled()) return;
        try
        {
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = text;
            _icon.ShowBalloonTip(3000);
        }
        catch { }
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("显示主窗口", null, (_, _) => Invoke(_showWindow));
        menu.Items.Add("立即截图", null, (_, _) => Invoke(_captureScreenshot));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => Invoke(_exit));
        return menu;
    }

    private static void Invoke(Action action)
    {
        try { action(); }
        catch (Exception ex) { Logger.Warn($"Tray action failed: {ex.Message}", "Tray"); }
    }

    private Icon ResolveIcon()
    {
        try
        {
            string? path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path))
            {
                _ownedIcon = Icon.ExtractAssociatedIcon(path);
                if (_ownedIcon is not null) return _ownedIcon;
            }
        }
        catch { }
        return SystemIcons.Application;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Hide();
    }
}
