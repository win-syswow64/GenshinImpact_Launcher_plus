using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace GenShin_Launcher_Plus.Service.Screenshot;

public sealed record ScreenshotCaptureResult(
    bool Success,
    string? FilePath,
    string Message,
    bool HdrRequested,
    bool HdrSupported,
    bool UsedSdrFallback);

/// <summary>
/// Safe, user-triggered capture backend. It captures the primary desktop or
/// the current foreground window with GDI; it does not inject into a game.
/// HDR is explicitly reported as unsupported by this backend, so an SDR file
/// is never mislabeled as HDR merely by changing its extension.
/// </summary>
public sealed class ScreenCaptureService
{
    private readonly ScreenshotSettingsService _settingsService;

    public ScreenCaptureService(ScreenshotSettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    public static bool IsHdrCaptureSupported => false;
    public static string HdrCapabilityText => "当前桌面捕获后端不保留 HDR；请求 HDR 时会明确回退为 SDR。";

    public Task<ScreenshotCaptureResult> CaptureAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => CaptureCore(_settingsService.Snapshot(), cancellationToken), cancellationToken);

    public static bool TryGetWindowBounds(nint handle, out Rectangle bounds)
    {
        bounds = default;
        if (handle == 0 || IsIconic(handle) || !GetWindowRect(handle, out var rect)) return false;
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return false;
        bounds = new Rectangle(rect.Left, rect.Top, width, height);
        return true;
    }

    private static ScreenshotCaptureResult CaptureCore(ScreenshotSettings settings, CancellationToken cancellationToken)
    {
        bool hdrSupported = IsHdrCaptureSupported;
        bool fallback = settings.RequestHdr && !hdrSupported;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Rectangle bounds;
            if (settings.Target == ScreenshotCaptureTarget.ForegroundWindow)
            {
                var handle = GetForegroundWindow();
                if (!TryGetWindowBounds(handle, out bounds))
                    return new ScreenshotCaptureResult(false, null, "当前窗口不存在、已最小化或无法读取窗口区域。", settings.RequestHdr, hdrSupported, fallback);
            }
            else
            {
                var screen = System.Windows.Forms.Screen.PrimaryScreen;
                if (screen == null) return new ScreenshotCaptureResult(false, null, "没有可用的主显示器。", settings.RequestHdr, hdrSupported, fallback);
                bounds = screen.Bounds;
            }

            if (bounds.Width <= 0 || bounds.Height <= 0)
                return new ScreenshotCaptureResult(false, null, "捕获区域无效。", settings.RequestHdr, hdrSupported, fallback);

            Directory.CreateDirectory(settings.OutputDirectory);
            var extension = ScreenshotImageService.GetExtension(settings.Format);
            var path = ScreenshotImageService.BuildUniqueOutputPath(settings.OutputDirectory, $"Capture_{DateTime.Now:yyyyMMdd_HHmmss_fff}", settings.Format);
            cancellationToken.ThrowIfCancellationRequested();
            using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
                if (settings.IncludeCursor)
                    DrawCursorIfVisible(graphics, bounds);
            }
            cancellationToken.ThrowIfCancellationRequested();
            SaveBitmap(bitmap, path, settings.Format, settings.Quality);
            var message = fallback ? $"截图已保存为 SDR：{Path.GetFileName(path)}（HDR 不受当前捕获后端支持）" : $"截图已保存：{Path.GetFileName(path)}";
            return new ScreenshotCaptureResult(true, path, message, settings.RequestHdr, hdrSupported, fallback);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ScreenshotCaptureResult(false, null, $"截图失败：{ex.Message}", settings.RequestHdr, hdrSupported, fallback);
        }
    }

    private static void DrawCursorIfVisible(Graphics graphics, Rectangle captureBounds)
    {
        var cursor = new NativeCursorInfo { Size = Marshal.SizeOf<NativeCursorInfo>() };
        if (!GetCursorInfo(ref cursor) || (cursor.Flags & 1) == 0) return;
        if (!captureBounds.Contains(cursor.Position.X, cursor.Position.Y)) return;
        var hdc = graphics.GetHdc();
        try
        {
            DrawIconEx(hdc,
                cursor.Position.X - captureBounds.X,
                cursor.Position.Y - captureBounds.Y,
                cursor.CursorHandle, 0, 0, 0, 0, 0x0003);
        }
        finally { graphics.ReleaseHdc(hdc); }
    }

    private static void SaveBitmap(Bitmap bitmap, string path, ScreenshotOutputFormat format, int quality)
    {
        switch (format)
        {
            case ScreenshotOutputFormat.Jpeg:
                using (var parameters = new EncoderParameters(1))
                {
                    parameters.Param[0] = new EncoderParameter(Encoder.Quality, Math.Clamp(quality, 1, 100));
                    bitmap.Save(path, FindEncoder(ImageFormat.Jpeg), parameters);
                }
                break;
            case ScreenshotOutputFormat.Bmp:
                bitmap.Save(path, ImageFormat.Bmp);
                break;
            case ScreenshotOutputFormat.Gif:
                bitmap.Save(path, ImageFormat.Gif);
                break;
            default:
                bitmap.Save(path, ImageFormat.Png);
                break;
        }
    }

    private static ImageCodecInfo FindEncoder(ImageFormat format)
    {
        foreach (var codec in ImageCodecInfo.GetImageEncoders())
            if (codec.FormatID == format.Guid) return codec;
        throw new InvalidOperationException($"找不到 {format} 编码器。");
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref NativeCursorInfo cursorInfo);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(nint hdc, int xLeft, int yTop, nint hIcon, int cxWidth, int cyHeight,
        int istepIfAniCur, nint hbrFlickerFreeDraw, uint diFlags);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCursorInfo
    {
        public int Size;
        public int Flags;
        public nint CursorHandle;
        public NativePoint Position;
    }
}
