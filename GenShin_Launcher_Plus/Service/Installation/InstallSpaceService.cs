using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service;

public sealed record InstallSpaceEstimate(
    long DownloadBytes,
    long UncompressedBytes,
    long PatchBytes,
    long CacheBytes,
    long ReservedBytes,
    long RequiredBytes,
    long AvailableBytes,
    bool IsEnough,
    string? FailureReason);

public static class InstallSpaceService
{
    public static InstallSpaceEstimate EstimateChunkRemainder(ChunkDownloadPlan plan)
    {
        var pending = plan.Files.Where(x => !x.IsFinished).ToList();
        return Estimate(plan.InstallPath, pending.Sum(x => x.Chunks.Sum(c => c.CompressedSize)), pending.Sum(x => x.Size));
    }
    public static InstallSpaceEstimate Estimate(
        string installPath,
        long downloadBytes,
        long uncompressedBytes,
        long patchBytes = 0,
        long cacheBytes = 0,
        bool predownloadOnly = false,
        long reservedBytes = 64L * 1024 * 1024)
    {
        var available = GetAvailableBytes(installPath);
        downloadBytes = Math.Max(0, downloadBytes);
        uncompressedBytes = Math.Max(0, uncompressedBytes);
        patchBytes = Math.Max(0, patchBytes);
        cacheBytes = Math.Max(0, cacheBytes);
        reservedBytes = Math.Max(0, reservedBytes);

        // A predownload owns only its cache.  Installation needs the new
        // output plus the largest temporary input (package or patch).
        var required = predownloadOnly
            ? checked(cacheBytes + patchBytes + reservedBytes)
            : checked(uncompressedBytes + Math.Max(downloadBytes, patchBytes) + cacheBytes + reservedBytes);
        var enough = available < 0 || available >= required;
        return new(downloadBytes, uncompressedBytes, patchBytes, cacheBytes, reservedBytes,
            required, available, enough, enough ? null : $"磁盘空间不足，需要 {FormatBytes(required)}，可用 {FormatBytes(available)}。");
    }

    public static void EnsureEnough(InstallSpaceEstimate estimate)
    {
        if (!estimate.IsEnough) throw new IOException(estimate.FailureReason ?? "磁盘空间不足。");
    }

    public static long GetAvailableBytes(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(root)) return -1;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return -1; }
    }

    public static string FormatBytes(long value)
    {
        const double kb = 1024, mb = 1024 * 1024, gb = 1024 * 1024 * 1024;
        if (value >= gb) return $"{value / gb:F2} GB";
        if (value >= mb) return $"{value / mb:F1} MB";
        if (value >= kb) return $"{value / kb:F1} KB";
        return $"{value} B";
    }
}
