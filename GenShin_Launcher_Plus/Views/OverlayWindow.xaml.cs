using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using GenShin_Launcher_Plus.Service.Runtime;

namespace GenShin_Launcher_Plus.Views;

/// <summary>
/// Borderless overlay shown above the game's client area. It is created with
/// WS_EX_NOACTIVATE so clicking it never pulls focus away from the game, and it
/// hides itself when the user switches to another window.
/// </summary>
public partial class OverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTopmost = 0x00000008;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    public event EventHandler? CaptureRequested;
    public event EventHandler? OpenLauncherRequested;
    public event EventHandler? CloseRequested;

    public OverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyOverlayStyles();
    }

    private void ApplyOverlayStyles()
    {
        try
        {
            nint handle = new WindowInteropHelper(this).Handle;
            if (handle == 0) return;
            int style = GetWindowLong(handle, GwlExStyle);
            SetWindowLong(handle, GwlExStyle, style | WsExNoActivate | WsExToolWindow | WsExTopmost);
        }
        catch { /* keep the plain window if the style change is rejected */ }
    }

    public void ShowFor(RunningGameInfo game, OverlayPlacement placement)
    {
        Text_GAME.Text = game.DisplayName;
        Text_DETAIL.Text = $"{game.DetailText} · 浮层不会抢占游戏焦点";
        Left = placement.X;
        Top = placement.Y;
        Width = placement.Width;
        Height = placement.Height;
        Show();
    }

    public void HideOverlay()
    {
        if (!IsVisible) return;
        Hide();
    }

    private void OverlayWindow_Deactivated(object sender, EventArgs e) => HideOverlay();

    private void OverlayWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HideOverlay();
            e.Handled = true;
        }
    }

    private void Button_CAPTURE_Click(object sender, RoutedEventArgs e) => CaptureRequested?.Invoke(this, EventArgs.Empty);

    private void Button_LAUNCHER_Click(object sender, RoutedEventArgs e) => OpenLauncherRequested?.Invoke(this, EventArgs.Empty);

    private void Button_CLOSE_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(nint hWnd, int nIndex, int dwNewLong);
}
