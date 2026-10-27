using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace GenShin_Launcher_Plus.Service.Library;

/// <summary>WPF adaptation of Starward's cached artwork loading: download, decode, cache and recover.</summary>
public sealed class WishImageCache
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(10) };
    public static WishImageCache Shared { get; } = new();
    private readonly HttpClient _client;
    private readonly Func<string> _root;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<string, WeakReference<BitmapSource>> _memory = new();
    private readonly SemaphoreSlim _downloads = new(4);
    private const int MaximumBytes = 8 * 1024 * 1024;

    public WishImageCache(string? directory = null, HttpClient? client = null)
    {
        _root = directory == null ? () => Path.Combine(AtomicJsonFile.Root, "WishImages") : () => Path.GetFullPath(directory);
        _client = client ?? Client;
    }

    public async Task<BitmapSource?> GetAsync(string? source)
    {
        if (string.IsNullOrWhiteSpace(source) || !Uri.TryCreate(source, UriKind.Absolute, out var uri) ||
            !(uri.IsFile || uri.Scheme == "https")) return null;
        string key = uri.AbsoluteUri;
        if (_memory.TryGetValue(key, out var cached) && cached.TryGetTarget(out var image)) return image;
        var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_memory.TryGetValue(key, out cached) && cached.TryGetTarget(out image)) return image;
            if (uri.IsFile)
            {
                if (!File.Exists(uri.LocalPath) || new FileInfo(uri.LocalPath).Length > MaximumBytes) return null;
                image = await DecodeAsync(await File.ReadAllBytesAsync(uri.LocalPath).ConfigureAwait(false)).ConfigureAwait(false);
            }
            else
            {
                string file = Path.Combine(_root(), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant() + ".img");
                image = null;
                if (File.Exists(file))
                {
                    if (new FileInfo(file).Length <= MaximumBytes)
                        image = await DecodeAsync(await File.ReadAllBytesAsync(file).ConfigureAwait(false)).ConfigureAwait(false);
                    if (image == null) File.Delete(file);
                }
                if (image == null)
                {
                    await _downloads.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        using var response = await _client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumBytes)
                        { Helper.Logger.Debug($"Wish avatar HTTP {(int)response.StatusCode} or oversized response", "GachaImage"); return null; }
                        using var body = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                        using var data = new MemoryStream();
                        var buffer = new byte[32768];
                        int count;
                        while ((count = await body.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) != 0)
                        {
                            if (data.Length + count > MaximumBytes) return null;
                            await data.WriteAsync(buffer.AsMemory(0, count)).ConfigureAwait(false);
                        }
                        var bytes = data.ToArray();
                        image = await DecodeAsync(bytes).ConfigureAwait(false);
                        if (image == null) { Helper.Logger.Debug("Wish avatar response is not a supported image", "GachaImage"); return null; }
                        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try { await File.WriteAllBytesAsync(temporary, bytes).ConfigureAwait(false); File.Move(temporary, file, true); }
                        finally { if (File.Exists(temporary)) File.Delete(temporary); }
                    }
                    finally { _downloads.Release(); }
                }
            }
            if (image != null) _memory[key] = new(image);
            return image;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException or ArgumentException)
        { Helper.Logger.Debug("Wish avatar remains a placeholder: " + ex.GetType().Name, "GachaImage"); return null; }
        finally { gate.Release(); }
    }

    private static Task<BitmapSource?> DecodeAsync(byte[] bytes) => Task.Run<BitmapSource?>(() =>
    {
        using var stream = new MemoryStream(bytes);
        using var codec = SKCodec.Create(stream);
        if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0 || codec.Info.Width > 4096 || codec.Info.Height > 4096) return null;
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        if (codec.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success) return null;
        var result = BitmapSource.Create(bitmap.Width, bitmap.Height, 96, 96, PixelFormats.Pbgra32, null, bitmap.GetPixels(), bitmap.ByteCount, bitmap.RowBytes);
        result.Freeze();
        return result;
    });
}
