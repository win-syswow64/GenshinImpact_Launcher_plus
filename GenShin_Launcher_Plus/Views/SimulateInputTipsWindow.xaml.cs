using System;
using System.Linq;
using System.Windows;
using System.Windows.Interop;
using GenShin_Launcher_Plus.Service.Runtime;

namespace GenShin_Launcher_Plus.Views;

/// <summary>
/// Non-activating hint window shown next to the game while simulated input is
/// active. It never takes focus, so the game keeps receiving the synthesized
/// input, and it disappears as soon as the target window is left.
/// </summary>
public partial class SimulateInputTipsWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExTransparent = 0x00000020;

    public SimulateInputTipsWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyStyles();
    }

    private void ApplyStyles()
    {
        try
        {
            nint handle = new WindowInteropHelper(this).Handle;
            if (handle == 0) return;
            int style = GetWindowLong(handle, GwlExStyle);
            SetWindowLong(handle, GwlExStyle, style | WsExNoActivate | WsExToolWindow | WsExTransparent);
        }
        catch { }
    }

    public void ShowFor(RunningGameInfo? game)
    {
        Text_TARGET.Text = game is null ? "" : $"{game.DisplayName} · {game.DetailText}";
        PositionNearGame(game);
        if (!IsVisible) Show();
    }

    public void HideTips()
    {
        if (IsVisible) Hide();
    }

    private void PositionNearGame(RunningGameInfo? game)
    {
        var screens = OverlayService.GetScreenBounds();
        if (screens.Count == 0) return;
        int x = 24;
        int y = 24;
        if (game is not null && game.WindowHandle != 0 && WindowGeometry.TryGetClientBounds(game.WindowHandle, out var bounds))
        {
            x = bounds.X + 24;
            y = bounds.Y + 24;
        }
        var screen = screens.FirstOrDefault(s => s.Contains(x, y));
        if (screen.Width <= 0) screen = screens[0];
        var clamped = screen.ClampInside(x, y, (int)Width, (int)Height);
        Left = clamped.X;
        Top = clamped.Y;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(nint hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(nint hWnd, int nIndex, int dwNewLong);
}
