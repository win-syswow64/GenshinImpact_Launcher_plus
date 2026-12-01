using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using ZstdSharp;

namespace GenShin_Launcher_Plus.Service;

public partial class GameInstallService
{
    // Sophon 分片的下载、断点续传和缓存读取。
    internal async Task DownloadChunksToFileAsync(HttpClient httpClient, ChunkDownloadFile file, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(file.FullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (File.Exists(file.FullPath) &&
            new FileInfo(file.FullPath).Length == file.Size &&
            (string.IsNullOrWhiteSpace(file.MD5) || VerifyFileMD5(file.FullPath, file.MD5, ct)))
        {
            foreach (var chunk in file.Chunks)
                ReportBytes(chunk.CompressedSize);
            file.IsFinished = true;
            return;
        }

        var tmpPath = file.FullPath + "_tmp";
        await using var fs = new FileStream(tmpPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);

        foreach (var chunk in file.Chunks)
        {
            ct.ThrowIfCancellationRequested();

            // Resume: skip already-written chunks
            await fs.FlushAsync(ct);
            if (fs.Length >= chunk.Offset + chunk.UncompressedSize &&
                await VerifyFileSliceMD5Async(tmpPath, chunk.Offset, chunk.UncompressedSize, chunk.UncompressedMD5, ct))
            {
                ReportBytes(chunk.CompressedSize);
                continue;
            }

            fs.Position = chunk.Offset;

            if (await TryCopyOriginalChunkAsync(fs, chunk, ct))
            {
                ReportBytes(chunk.CompressedSize);
                continue;
            }

            fs.Position = chunk.Offset;
            if (await TryCopyCachedChunkAsync(fs, file, chunk, ct))
            {
                ReportBytes(chunk.CompressedSize);
                continue;
            }

            const int maxRetries = 5;
            for (int retry = 0; ; retry++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // A failed copy/download may have already advanced the stream.
                    fs.Position = chunk.Offset;
                    using var response = await httpClient.GetAsync(chunk.Url, HttpCompletionOption.ResponseHeadersRead, ct);
                    response.EnsureSuccessStatusCode();
                    using var networkStream = await response.Content.ReadAsStreamAsync(ct);
                    using var decompressor = new DecompressionStream(networkStream);
                    var buffer = new byte[65536];
                    while (true)
                    {
                        await Runtime.ResourceWork.WaitAsync(ct);
                        int read = await decompressor.ReadAsync(buffer, ct);
                        if (read == 0) break;
                        if (fs.Position - chunk.Offset + read > chunk.UncompressedSize)
                            throw new IOException($"Chunk exceeds expected size: {chunk.Id}");
                        await DownloadLimiter.Shared.WaitAsync(read, ct);
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                    if (fs.Position - chunk.Offset != chunk.UncompressedSize)
                        throw new IOException($"Incomplete chunk: {chunk.Id}");
                    await fs.FlushAsync(ct);
                    if (!string.IsNullOrWhiteSpace(chunk.UncompressedMD5) &&
                        !await VerifyFileSliceMD5Async(tmpPath, chunk.Offset, chunk.UncompressedSize, chunk.UncompressedMD5, ct))
                        throw new IOException($"Chunk checksum mismatch: {chunk.Id}");
                    // Report compressed size (network bytes), not decompressed size
                    ReportBytes(chunk.CompressedSize);
                    break;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    if (retry >= maxRetries) { Logger.Error($"Chunk failed: {chunk.Id}", "Install"); throw; }
                    int delay = Math.Min(1000 * (1 << retry), 16000);
                    Logger.Debug($"Retry {retry + 1}: {chunk.Id} in {delay}ms ({ex.Message})", "Install");
                    try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { throw; }
                }
            }
        }

        await fs.FlushAsync(ct);
        await fs.DisposeAsync();

        if (File.Exists(tmpPath) && new FileInfo(tmpPath).Length == file.Size)
        {
            if (!string.IsNullOrEmpty(file.MD5) && !VerifyFileMD5(tmpPath, file.MD5, ct))
            {
                File.Delete(tmpPath);
                throw new IOException($"MD5 mismatch: {file.RelativePath}");
            }
            File.Move(tmpPath, file.FullPath, true);
        }
        else if (File.Exists(tmpPath))
        {
            var actual = new FileInfo(tmpPath).Length;
            File.Delete(tmpPath);
            throw new IOException($"Size mismatch: {file.RelativePath} expected={file.Size} actual={actual}");
        }
    }

    private static string? GetChunkCachePath(string? installPath, string chunkId)
    {
        if (string.IsNullOrWhiteSpace(installPath) || string.IsNullOrWhiteSpace(chunkId))
            return null;
        var chunkDir = Path.Combine(installPath, "chunk");
        var cachePath = ResolveSafeChildPath(chunkDir, chunkId);
        return cachePath != null && CrossServerReuseService.IsSafePath(installPath, cachePath) ? cachePath : null;
    }

    private async Task<bool> TryCopyOriginalChunkAsync(FileStream destination, ChunkInfo chunk, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(chunk.OriginalFileFullPath) ||
                !File.Exists(chunk.OriginalFileFullPath) ||
                new FileInfo(chunk.OriginalFileFullPath).Length != chunk.OriginalFileSize)
            {
                return false;
            }

            if (!await VerifyFileSliceMD5Async(chunk.OriginalFileFullPath, chunk.OriginalFileOffset,
                    chunk.UncompressedSize, chunk.UncompressedMD5, ct))
            {
                return false;
            }

            await CopyFileSliceAsync(chunk.OriginalFileFullPath, destination, chunk.OriginalFileOffset,
                chunk.UncompressedSize, ct);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Logger.Debug($"Copy original chunk failed: {chunk.Id} ({ex.Message})", "Install");
            return false;
        }
    }

    private async Task<bool> TryCopyCachedChunkAsync(FileStream destination, ChunkDownloadFile file, ChunkInfo chunk, CancellationToken ct)
    {
        var cachePath = GetChunkCachePath(file.InstallPath, chunk.Id);
        if (cachePath == null || !File.Exists(cachePath))
            return false;

        try
        {
            if (new FileInfo(cachePath).Length != chunk.CompressedSize ||
                (!string.IsNullOrWhiteSpace(chunk.CompressedMD5) && !VerifyFileMD5(cachePath, chunk.CompressedMD5, ct)))
            {
                TryDeleteFile(cachePath);
                return false;
            }

            await using var cache = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var decompressor = new DecompressionStream(cache);
            await Runtime.ResourceWork.CopyAsync(decompressor, destination, ct);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Logger.Debug($"Copy cached chunk failed: {chunk.Id} ({ex.Message})", "Install");
            TryDeleteFile(cachePath);
            return false;
        }
    }

    internal static async Task<bool> VerifyFileSliceMD5Async(string path, long offset, long length, string expectedMD5, CancellationToken ct)
    {
        if (offset < 0 || length < 0 || offset > long.MaxValue - length || string.IsNullOrWhiteSpace(expectedMD5))
            return false;

        var info = new FileInfo(path);
        if (!info.Exists || info.Length < offset + length)
            return false;

        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            MD5_BUFFER_SIZE, FileOptions.SequentialScan);
        fs.Position = offset;
        using var md5 = MD5.Create();
        var buffer = new byte[MD5_BUFFER_SIZE];
        long remaining = length;
        while (remaining > 0)
        {
            await Runtime.ResourceWork.WaitAsync(ct);
            int read = await fs.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
            if (read == 0) break;
            md5.TransformBlock(buffer, 0, read, null, 0);
            remaining -= read;
        }
        md5.TransformFinalBlock(buffer, 0, 0);
        return remaining == 0 &&
               md5.Hash != null &&
               string.Equals(Convert.ToHexString(md5.Hash), expectedMD5, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task CopyFileSliceAsync(string sourcePath, FileStream destination, long offset, long length, CancellationToken ct)
    {
        await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            65536, FileOptions.SequentialScan);
        source.Position = offset;
        var buffer = new byte[65536];
        long remaining = length;
        while (remaining > 0)
        {
            await Runtime.ResourceWork.WaitAsync(ct);
            int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
            if (read == 0) throw new EndOfStreamException(sourcePath);
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            remaining -= read;
        }
    }

    private sealed class PredownloadChunkItem
    {
        public ChunkInfo Chunk { get; init; } = null!;
        public string CachePath { get; init; } = "";
    }

    private async Task<List<PredownloadChunkItem>> BuildPredownloadChunkListAsync(ChunkDownloadPlan plan, string installPath,
        CancellationToken ct)
    {
        var result = new Dictionary<string, PredownloadChunkItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in plan.Files)
        {
            foreach (var chunk in file.Chunks)
            {
                if (!string.IsNullOrWhiteSpace(chunk.OriginalFileFullPath) &&
                    File.Exists(chunk.OriginalFileFullPath) &&
                    new FileInfo(chunk.OriginalFileFullPath).Length == chunk.OriginalFileSize &&
                    await VerifyFileSliceMD5Async(chunk.OriginalFileFullPath, chunk.OriginalFileOffset,
                        chunk.UncompressedSize, chunk.UncompressedMD5, ct))
                {
                    continue;
                }

                var cachePath = GetChunkCachePath(installPath, chunk.Id);
                if (cachePath == null)
                {
                    Logger.Warn($"Skipped unsafe chunk cache path: {chunk.Id}", "Install");
                    continue;
                }

                result.TryAdd(chunk.Id, new PredownloadChunkItem { Chunk = chunk, CachePath = cachePath });
            }
        }
        return result.Values.ToList();
    }

    private static bool IsChunkCacheReady(ChunkInfo chunk, string cachePath, CancellationToken ct)
    {
        if (!File.Exists(cachePath) || new FileInfo(cachePath).Length != chunk.CompressedSize)
            return false;
        return string.IsNullOrWhiteSpace(chunk.CompressedMD5) || VerifyFileMD5(cachePath, chunk.CompressedMD5, ct);
    }

    private async Task DownloadChunkCacheAsync(HttpClient httpClient, ChunkInfo chunk, string cachePath, CancellationToken ct)
    {
        if (IsChunkCacheReady(chunk, cachePath, ct))
            return;

        await ResumableDownloadService.DownloadAsync(
            httpClient,
            chunk.Url,
            cachePath,
            chunk.CompressedSize,
            chunk.CompressedMD5,
            ct,
            ReportBytes,
            DownloadLimiter.Shared,
            reusedProgress: ReportReusedBytes);
    }
}
