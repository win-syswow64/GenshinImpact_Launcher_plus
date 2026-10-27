using System;
using System.Runtime.InteropServices;

namespace GenShin_Launcher_Plus.Service.Runtime;

public readonly record struct WindowClientBounds(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public int CenterX => X + Width / 2;
    public int CenterY => Y + Height / 2;
    public bool IsValid => Width > 0 && Height > 0;
}

/// <summary>Shared user32 geometry helpers used by the overlay and input services.</summary>
public static class WindowGeometry
{
    public static bool TryGetClientBounds(nint handle, out WindowClientBounds bounds)
    {
        bounds = default;
        if (handle == 0 || IsMinimized(handle)) return false;
        if (!GetClientRect(handle, out var rect)) return false;
        var origin = new NativePoint();
        if (!ClientToScreen(handle, ref origin)) return false;
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return false;
        bounds = new WindowClientBounds(origin.X, origin.Y, width, height);
        return true;
    }

    public static bool IsMinimized(nint handle) => handle != 0 && IsIconic(handle);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hWnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint hWnd, ref NativePoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }
}
