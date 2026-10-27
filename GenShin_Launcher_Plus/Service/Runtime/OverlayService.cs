using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Service.Screenshot;
using GenShin_Launcher_Plus.Views;

namespace GenShin_Launcher_Plus.Service.Runtime;

public sealed record OverlayOpenDecision(bool CanOpen, string Message);

/// <summary>
/// Owns the game overlay. Opening is refused, with a reason, when there is no
/// tracked game, the window handle is not available yet, or the game is
/// minimized; the overlay never steals focus and never sends input.
/// </summary>
public sealed class OverlayService : IDisposable
{
    private readonly RunningGameService _runningGames;
    private readonly ScreenCaptureService _captureService;
    private readonly Action? _activateLauncher;
    private OverlayWindow? _window;
    private bool _disposed;

    public OverlayService(
        RunningGameService runningGames,
        ScreenCaptureService captureService,
        Action? activateLauncher = null)
    {
        _runningGames = runningGames;
        _captureService = captureService;
        _activateLauncher = activateLauncher;
    }

    public string StatusText { get; private set; } = "浮层未显示。";
    public string LastCaptureMessage { get; private set; } = string.Empty;

    public event EventHandler<ScreenshotCaptureResult>? CaptureCompleted;

    public bool IsVisible => _window?.IsVisible == true;

    public static OverlayOpenDecision EvaluateCore(RunningGameInfo? game, bool hasWindowHandle, bool isMinimized)
    {
        if (game is null) return new OverlayOpenDecision(false, "没有正在运行的游戏，浮层暂不可用。");
        if (!hasWindowHandle) return new OverlayOpenDecision(false, "尚未获取到游戏窗口，请稍后再试。");
        if (isMinimized) return new OverlayOpenDecision(false, "游戏窗口已最小化，浮层暂不可用。");
        return new OverlayOpenDecision(true, "浮层已就绪。");
    }

    public OverlayOpenDecision Evaluate()
    {
        var game = _runningGames.LatestActive;
        if (game is null) return EvaluateCore(null, false, false);
        nint handle = ResolveWindowHandle(game);
        return EvaluateCore(game, handle != 0, WindowGeometry.IsMinimized(handle));
    }

    public bool TryOpen()
    {
        var decision = Evaluate();
        if (!decision.CanOpen)
        {
            StatusText = decision.Message;
            return false;
        }

        var game = _runningGames.LatestActive!;
        nint handle = ResolveWindowHandle(game);
        if (!TryGetClientBounds(handle, out int x, out int y, out int width, out int height))
        {
            StatusText = "无法读取游戏窗口区域，浮层未显示。";
            return false;
        }
        if (!OverlayLayout.TryPlace(x, y, width, height, GetScreenBounds(), out var placement))
        {
            StatusText = "游戏窗口不在可用显示器范围内，浮层未显示。";
            return false;
        }

        try
        {
            var window = EnsureWindow();
            window.ShowFor(game, placement);
            StatusText = $"浮层已覆盖 {game.DisplayName}（{placement.Width}×{placement.Height}）。";
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Overlay could not be shown: {ex.Message}", "Runtime");
            StatusText = $"浮层显示失败：{ex.Message}";
            return false;
        }
    }

    public bool Toggle()
    {
        if (IsVisible)
        {
            Close();
            return true;
        }
        return TryOpen();
    }

    public void Close()
    {
        try { _window?.HideOverlay(); }
        catch { }
        StatusText = "浮层已关闭。";
    }

    public static IReadOnlyList<ScreenBounds> GetScreenBounds()
    {
        try
        {
            return System.Windows.Forms.Screen.AllScreens
                .Select(s => new ScreenBounds(s.Bounds.X, s.Bounds.Y, s.Bounds.Width, s.Bounds.Height))
                .ToArray();
        }
        catch
        {
            return Array.Empty<ScreenBounds>();
        }
    }

    /// <summary>Re-reads the game's main window handle; a stale handle is refreshed once.</summary>
    private nint ResolveWindowHandle(RunningGameInfo game)
    {
        try
        {
            using var process = Process.GetProcessById(game.ProcessId);
            process.Refresh();
            nint handle = process.MainWindowHandle;
            if (handle != 0) return handle;
        }
        catch { }
        return game.WindowHandle;
    }

    private OverlayWindow EnsureWindow()
    {
        if (_window is not null) return _window;
        var window = new OverlayWindow();
        window.CaptureRequested += OnCaptureRequested;
        window.OpenLauncherRequested += OnOpenLauncherRequested;
        window.CloseRequested += (_, _) => Close();
        window.Closed += (_, _) => _window = null;
        _window = window;
        return window;
    }

    private async void OnCaptureRequested(object? sender, EventArgs e)
    {
        try
        {
            var result = await _captureService.CaptureAsync().ConfigureAwait(true);
            LastCaptureMessage = result.Message;
            CaptureCompleted?.Invoke(this, result);
        }
        catch (OperationCanceledException)
        {
            LastCaptureMessage = "截图已取消。";
        }
        catch (Exception ex)
        {
            LastCaptureMessage = $"截图失败：{ex.Message}";
        }
    }

    private void OnOpenLauncherRequested(object? sender, EventArgs e)
    {
        try { _activateLauncher?.Invoke(); }
        catch (Exception ex) { Logger.Warn($"Launcher activation from overlay failed: {ex.Message}", "Runtime"); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_window is not null)
            {
                _window.CaptureRequested -= OnCaptureRequested;
                _window.OpenLauncherRequested -= OnOpenLauncherRequested;
                _window.Close();
            }
        }
        catch { }
        _window = null;
    }

    private static bool TryGetClientBounds(nint handle, out int x, out int y, out int width, out int height)
    {
        x = y = width = height = 0;
        if (!WindowGeometry.TryGetClientBounds(handle, out var bounds)) return false;
        x = bounds.X;
        y = bounds.Y;
        width = bounds.Width;
        height = bounds.Height;
        return true;
    }
}
