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
    // 统一检查文件大小和校验值，为下载及修复生成待处理文件集。
    /// <summary>
    /// Mark files already present in the install directory by comparing path, size and MD5 when available.
    /// </summary>
    private async Task<int> MarkLocalFilesAsync(ChunkDownloadPlan plan, string installPath, CancellationToken ct)
    {
        var candidates = plan.Files
            .Where(file =>
            {
                if (file.IsFinished) return false;
                var localPath = ResolveSafeChildPath(installPath, file.RelativePath);
                return localPath != null && File.Exists(localPath) && new FileInfo(localPath).Length == file.Size;
            })
            .ToList();
        if (candidates.Count == 0) return 0;

        int matched = 0, done = 0, total = candidates.Count;
        int degree = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        StatusText = $"正在校验本地文件 ({total})...";

        await Task.Run(() =>
        {
            Parallel.ForEach(candidates, new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = ct }, file =>
            {
                Runtime.ResourceWork.Wait(ct);
                var localPath = ResolveSafeChildPath(installPath, file.RelativePath);
                if (localPath != null && (string.IsNullOrWhiteSpace(file.MD5) || VerifyFileMD5(localPath, file.MD5, ct)))
                {
                    file.IsFinished = true;
                    Interlocked.Increment(ref matched);
                }

                var current = Interlocked.Increment(ref done);
                if (current % 100 == 0 || current == total)
                    ProgressPercent = (double)current / total * 100;
            });
        }, ct);

        return matched;
    }

    /// <summary>
    /// Verifies every manifest file independently.  Unlike the download fast
    /// path, this never trusts a size match: when a manifest provides an MD5 it
    /// is always checked, so callers can report missing, size-invalid and
    /// hash-invalid files separately.
    /// </summary>
    private async Task<GameResourceVerificationResult> VerifyPlanFilesAsync(ChunkDownloadPlan plan, string installPath, CancellationToken ct)
    {
        var result = new GameResourceVerificationResult { TotalFiles = plan.Files.Count };
        var issues = new ConcurrentBag<GameResourceIssue>();
        int valid = 0, missing = 0, invalid = 0, done = 0;
        int degree = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        StatusText = $"正在校验 {plan.TotalFiles} 个文件...";

        await Task.Run(() =>
        {
            Parallel.ForEach(plan.Files, new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = ct }, file =>
            {
                Runtime.ResourceWork.Wait(ct);
                var localPath = ResolveSafeChildPath(installPath, file.RelativePath);
                GameResourceIssue? issue = null;
                if (localPath == null || !File.Exists(localPath))
                {
                    issue = CreateResourceIssue(file, "缺失");
                    Interlocked.Increment(ref missing);
                }
                else if (new FileInfo(localPath).Length != file.Size)
                {
                    issue = CreateResourceIssue(file, "文件大小不匹配");
                    Interlocked.Increment(ref invalid);
                }
                else if (!string.IsNullOrWhiteSpace(file.MD5) && !VerifyFileMD5(localPath, file.MD5, ct))
                {
                    issue = CreateResourceIssue(file, "MD5 校验失败");
                    Interlocked.Increment(ref invalid);
                }
                else
                {
                    file.IsFinished = true;
                    Interlocked.Increment(ref valid);
                }

                if (issue != null) issues.Add(issue);
                var current = Interlocked.Increment(ref done);
                if (current % 50 == 0 || current == plan.TotalFiles)
                {
                    ProgressPercent = plan.TotalFiles == 0 ? 100 : (double)current / plan.TotalFiles * 100;
                    StatusText = $"正在校验文件 ({current}/{plan.TotalFiles})...";
                }
            });
        }, ct);

        result.ValidFiles = valid;
        result.MissingFiles = missing;
        result.InvalidFiles = invalid;
        result.Issues = issues.OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
        return result;
    }

    private static GameResourceIssue CreateResourceIssue(ChunkDownloadFile file, string reason) => new()
    {
        RelativePath = file.RelativePath,
        Size = file.Size,
        MD5 = file.MD5,
        ManifestField = file.ManifestField,
        Reason = reason,
    };

    /// <summary>
    /// Files in high-risk directories where size-only matching is insufficient.
    /// The game client validates these on launch and triggers re-download if content differs.
    /// </summary>
    private static bool NeedsMD5Verification(string relativePath)
    {
        // Persistent folder: resource block files (.blk) that the game client checks
        if (relativePath.Contains("Persistent", StringComparison.OrdinalIgnoreCase))
            return true;
        // StreamingAssets .blk files: resource blocks
        if (relativePath.Contains("StreamingAssets", StringComparison.OrdinalIgnoreCase)
            && relativePath.EndsWith(".blk", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    /// <summary>
    /// Verify MD5 for local files that were matched by size but are in critical directories.
    /// Files that fail verification are unmarked so they will be re-downloaded.
    /// Follows Starward's pattern: check size first, then MD5 for matching files.
    /// </summary>
    private async Task<int> VerifyLocalFileMD5Async(ChunkDownloadPlan plan, string installPath, CancellationToken ct)
    {
        var toVerify = plan.Files
            .Where(f => f.IsFinished && !string.IsNullOrEmpty(f.MD5) && NeedsMD5Verification(f.RelativePath))
            .ToList();
        if (toVerify.Count == 0) return 0;

        int failed = 0, done = 0, total = toVerify.Count;
        StatusText = $"正在校验关键文件 ({total})...";

        await Task.Run(() =>
        {
            Parallel.ForEach(toVerify, new ParallelOptions { MaxDegreeOfParallelism = _maxParallelism, CancellationToken = ct }, file =>
            {
                ct.ThrowIfCancellationRequested();
                var localPath = ResolveSafeChildPath(installPath, file.RelativePath);
                if (localPath == null)
                {
                    file.IsFinished = false;
                    Interlocked.Increment(ref failed);
                    Logger.Warn($"Unsafe local path, will re-download: {file.RelativePath}", "Install");
                    return;
                }
                if (!VerifyFileMD5(localPath, file.MD5, ct))
                {
                    file.IsFinished = false;
                    Interlocked.Increment(ref failed);
                    Logger.Warn($"MD5 mismatch, will re-download: {file.RelativePath}", "Install");
                }
                var current = Interlocked.Increment(ref done);
                if (current % 100 == 0 || current == total)
                    ProgressPercent = (double)current / total * 100;
            });
        }, ct);

        Logger.Info($"MD5 verify: {done} checked, {failed} failed (will re-download)", "Install");
        return failed;
    }

    private static bool VerifyFileMD5(string path, string expectedMD5, CancellationToken ct)
    {
        try
        {
            using var md5 = MD5.Create();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, MD5_BUFFER_SIZE, FileOptions.SequentialScan);
            var buffer = new byte[MD5_BUFFER_SIZE];
            while (true)
            {
                Runtime.ResourceWork.Wait(ct);
                int read = fs.Read(buffer);
                if (read == 0) break;
                md5.TransformBlock(buffer, 0, read, null, 0);
            }
            md5.TransformFinalBlock(buffer, 0, 0);
            if (md5.Hash == null) return false;
            return string.Equals(Convert.ToHexString(md5.Hash), expectedMD5, StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
