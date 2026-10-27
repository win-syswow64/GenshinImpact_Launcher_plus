using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Service.Screenshot;

public sealed record ScreenshotImageMetadata(
    string FilePath,
    long FileSize,
    DateTime LastWriteTime,
    int PixelWidth,
    int PixelHeight,
    int FrameCount,
    bool IsHdr,
    string Format,
    string? Error = null)
{
    public string SizeText => $"{PixelWidth} × {PixelHeight}";
    public string FileSizeText => FileSize < 1024 * 1024
        ? $"{FileSize / 1024d:0.0} KB"
        : $"{FileSize / 1024d / 1024d:0.0} MB";
}

public sealed record ScreenshotConversionOptions(
    ScreenshotOutputFormat Format,
    int Quality,
    string OutputDirectory,
    int MaxConcurrency = 2,
    int MaxDecodeWidth = 8192)
{
    public ScreenshotConversionOptions Normalize()
        => this with
        {
            Quality = Math.Clamp(Quality, 1, 100),
            MaxConcurrency = Math.Clamp(MaxConcurrency, 1, 4),
            MaxDecodeWidth = Math.Clamp(MaxDecodeWidth, 256, 16_384),
            OutputDirectory = string.IsNullOrWhiteSpace(OutputDirectory)
                ? throw new ArgumentException("Output directory is required.", nameof(OutputDirectory))
                : Path.GetFullPath(OutputDirectory),
        };
}

public sealed record ScreenshotConversionFailure(string SourcePath, string Error);

public sealed class ScreenshotConversionResult
{
    public int Requested { get; init; }
    public int Converted { get; init; }
    public int Failed { get; init; }
    public int Cancelled { get; init; }
    public IReadOnlyList<ScreenshotConversionFailure> Failures { get; init; } = Array.Empty<ScreenshotConversionFailure>();
    public bool Succeeded => Failed == 0 && Cancelled == 0;
}

public sealed record ScreenshotConversionProgress(string SourcePath, int Completed, int Total);

/// <summary>Shared image metadata, clipboard, drag/drop and conversion logic.</summary>
public sealed class ScreenshotImageService
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff",
    };

    public static bool IsSupportedPath(string path)
        => !string.IsNullOrWhiteSpace(path) && Extensions.Contains(Path.GetExtension(path));

    public static string GetExtension(ScreenshotOutputFormat format) => format switch
    {
        ScreenshotOutputFormat.Jpeg => ".jpg",
        ScreenshotOutputFormat.Bmp => ".bmp",
        ScreenshotOutputFormat.Gif => ".gif",
        _ => ".png",
    };

    public ScreenshotImageMetadata ReadMetadata(string filePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = new FileInfo(filePath);
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames.FirstOrDefault();
            if (frame == null) throw new InvalidDataException("图片没有可读取的帧。");
            frame.Freeze();
            bool hdr = frame.Format == PixelFormats.Rgba64 || frame.Format == PixelFormats.Rgb48 || frame.Format.BitsPerPixel > 32;
            return new ScreenshotImageMetadata(
                filePath,
                info.Length,
                info.LastWriteTime,
                frame.PixelWidth,
                frame.PixelHeight,
                decoder.Frames.Count,
                hdr,
                Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            return new ScreenshotImageMetadata(filePath, info.Exists ? info.Length : 0, info.Exists ? info.LastWriteTime : DateTime.MinValue,
                0, 0, 0, false, Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant(), ex.Message);
        }
    }

    public BitmapSource LoadPreview(string filePath, int decodeWidth, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.UriSource = new Uri(filePath, UriKind.Absolute);
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
        bitmap.DecodePixelWidth = Math.Clamp(decodeWidth, 0, 16_384);
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    public bool TryCopyToClipboard(ScreenshotItem item, out string message)
    {
        try
        {
            var image = LoadPreview(item.FilePath, 0);
            Clipboard.SetImage(image);
            message = "图片已复制到剪贴板。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"复制图片失败：{ex.Message}";
            return false;
        }
    }

    public static DataObject CreateDragData(IEnumerable<ScreenshotItem> items)
    {
        var paths = items
            .Select(x => x.FilePath)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var data = new DataObject();
        data.SetData(DataFormats.FileDrop, paths);
        data.SetData(DataFormats.StringFormat, string.Join(Environment.NewLine, paths));
        return data;
    }

    public static string BuildUniqueOutputPath(string directory, string sourceName, ScreenshotOutputFormat format, ISet<string>? reserved = null)
    {
        Directory.CreateDirectory(directory);
        var stem = Path.GetFileNameWithoutExtension(sourceName);
        if (string.IsNullOrWhiteSpace(stem)) stem = "Screenshot";
        var extension = GetExtension(format);
        var candidate = Path.Combine(directory, stem + extension);
        int suffix = 1;
        while (File.Exists(candidate) || (reserved?.Contains(candidate) ?? false))
        {
            candidate = Path.Combine(directory, $"{stem}_{suffix++}{extension}");
        }
        reserved?.Add(candidate);
        return candidate;
    }

    public async Task<ScreenshotConversionResult> ConvertAsync(
        IEnumerable<string> sourcePaths,
        ScreenshotConversionOptions rawOptions,
        IProgress<ScreenshotConversionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var options = rawOptions.Normalize();
        Directory.CreateDirectory(options.OutputDirectory);
        var sources = sourcePaths
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => Path.GetFullPath(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var failures = new ConcurrentBag<ScreenshotConversionFailure>();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reserveGate = new object();
        int converted = 0;
        int cancelled = 0;
        int completed = 0;
        using var limiter = new SemaphoreSlim(options.MaxConcurrency, options.MaxConcurrency);

        var tasks = sources.Select(async source =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Interlocked.Increment(ref cancelled);
                return;
            }

            try
            {
                await limiter.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref cancelled);
                return;
            }

            string? output = null;
            try
            {
                lock (reserveGate)
                {
                    output = BuildUniqueOutputPath(options.OutputDirectory, Path.GetFileName(source), options.Format, reserved);
                }
                await Task.Run(() => ConvertOne(source, output, options, cancellationToken), cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref converted);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref cancelled);
                TryDelete(output);
            }
            catch (Exception ex)
            {
                failures.Add(new ScreenshotConversionFailure(source, ex.Message));
                TryDelete(output);
            }
            finally
            {
                limiter.Release();
                var done = Interlocked.Increment(ref completed);
                progress?.Report(new ScreenshotConversionProgress(source, done, sources.Length));
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return new ScreenshotConversionResult
        {
            Requested = sources.Length,
            Converted = converted,
            Failed = failures.Count,
            Cancelled = cancelled,
            Failures = failures.OrderBy(x => x.SourcePath, StringComparer.OrdinalIgnoreCase).ToArray(),
        };
    }

    private static void ConvertOne(string sourcePath, string outputPath, ScreenshotConversionOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.StreamSource = input;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
        bitmap.DecodePixelWidth = options.MaxDecodeWidth;
        bitmap.EndInit();
        bitmap.Freeze();
        cancellationToken.ThrowIfCancellationRequested();

        BitmapEncoder encoder = options.Format switch
        {
            ScreenshotOutputFormat.Jpeg => new JpegBitmapEncoder { QualityLevel = Math.Clamp(options.Quality, 1, 100) },
            ScreenshotOutputFormat.Bmp => new BmpBitmapEncoder(),
            ScreenshotOutputFormat.Gif => new GifBitmapEncoder(),
            _ => new PngBitmapEncoder(),
        };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        encoder.Save(output);
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

/// <summary>Small UI-independent viewer state used by keyboard/zoom commands.</summary>
public sealed class ScreenshotViewerState
{
    public double Zoom { get; private set; } = 1;
    public int Index { get; private set; }
    public int Count { get; private set; }

    public void SetCount(int count)
    {
        Count = Math.Max(0, count);
        Index = Count == 0 ? 0 : Math.Clamp(Index, 0, Count - 1);
    }

    public void SetIndex(int index)
    {
        Index = Count == 0 ? 0 : Math.Clamp(index, 0, Count - 1);
    }

    public void SetZoom(double zoom) => Zoom = Math.Clamp(zoom, 0.25, 4.0);
    public void ChangeZoom(double delta) => SetZoom(Zoom + delta);
    public bool Move(int delta)
    {
        if (Count == 0) return false;
        int next = Math.Clamp(Index + delta, 0, Count - 1);
        bool changed = next != Index;
        Index = next;
        return changed;
    }
}
