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
    // 预下载缓存与正式安装状态分别维护。
    public async Task PreDownloadAsync(string gameBiz, string installPath, CancellationToken ct = default)
    {
        if (_useWorker) { await RunWorkerAsync(GameInstallOperation.PreDownload, gameBiz, installPath, null, ct); return; }
        using var taskLease = await AcquireOperationLeaseAsync(GameInstallOperation.PreDownload, gameBiz, installPath, ct);
        BeginOperation(GameInstallOperation.PreDownload, gameBiz, installPath);
        _cts?.Dispose();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _cts.Token;
        State = GameInstallState.Preparing;
        StatusText = "正在获取预下载信息...";
        ErrorText = "";

        try
        {
            var branchRequest = HoYoPlayApiService.GetGameBranchAsync(gameBiz, token);
            var preferredMode = await ResolvePreferredDownloadModeAsync(gameBiz, token);
            var branch = await branchRequest;
            if (branch?.PreDownload == null)
            {
                if (branch?.Main == null)
                {
                    if (preferredMode == GameDownloadMode.SingleFile &&
                        await InstallViaSingleFileModeAsync(gameBiz, installPath, true, token)) return;
                    if (await PreDownloadViaPackageModeAsync(gameBiz, installPath, token)) return;
                }
                State = GameInstallState.Error;
                ErrorText = "无可预下载内容";
                return;
            }

            var localVersion = await GameStateService.GetLocalVersionAsync(gameBiz, installPath, token);
            var sourceTag = localVersion?.ToString() ?? "";
            var target = branch.PreDownload;
            _activeLease?.SetVersions(sourceTag, target.Tag);
            var audioManifestFields = GetAudioManifestFields(gameBiz, installPath);
            var selection = await SophonResourceSelection.ReadAsync(target, installPath, _activeGameConfig, token);
            if (target.DiffTags?.Contains(sourceTag) == true)
            {
                await PreDownloadSophonPatchesAsync(gameBiz, installPath, sourceTag, target, selection, audioManifestFields, token);
                return;
            }

            var plan = await HoYoPlayApiService.ResolveChunkDownloadPlanAsync(gameBiz, target, installPath, sourceTag,
                status => StatusText = status, token, includeAudioManifests: audioManifestFields.Count > 0,
                audioManifestFields: audioManifestFields, selection: selection, localBranch: branch.Main);
            if (plan == null || plan.Files.Count == 0) throw new IOException("无法获取预下载清单，请稍后重试。");
            ApplyResourceBlacklist(plan);

            StatusText = "正在比对本机分片…";
            var chunks = await BuildPredownloadChunkListAsync(plan, installPath, token);
            var toDownload = chunks.Where(x => !IsChunkCacheReady(x.Chunk, x.CachePath, token)).ToList();
            long remainingBytes = toDownload.Sum(x => x.Chunk.CompressedSize);
            InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(
                installPath, remainingBytes, 0, cacheBytes: remainingBytes, predownloadOnly: true));

            if (toDownload.Count > 0)
            {
                _totalBytes = chunks.Sum(x => x.Chunk.CompressedSize);
                _downloadedBytes = _totalBytes - remainingBytes;
                StatusText = $"正在预下载 {toDownload.Count} 个分片…";
                State = GameInstallState.Downloading;
                StartSpeedTracking();
                await RunParallelWithCancelAsync(toDownload, token, (file, ct2) =>
                    DownloadChunkCacheAsync(_httpClients[Environment.CurrentManagedThreadId % _httpClients.Length],
                        file.Chunk, file.CachePath, ct2));
            }
            token.ThrowIfCancellationRequested();
            var entries = chunks.Select(item => new PredownloadCacheEntry
            {
                RelativePath = Path.GetRelativePath(installPath, item.CachePath).Replace(Path.DirectorySeparatorChar, '/'),
                Size = item.Chunk.CompressedSize,
                MD5 = item.Chunk.CompressedMD5,
            });
            await CompletePredownloadAsync(gameBiz, installPath, sourceTag, target.Tag,
                GameDownloadMode.Chunk, entries, audioManifestFields, token);
        }
        catch (OperationCanceledException) { State = _stopRequested ? GameInstallState.Stopped : GameInstallState.Paused; StatusText = _stopRequested ? "已停止" : "已暂停"; StopSpeedTracking(); }
        catch (Exception ex) { Logger.Error($"Predownload failed: {ex}", "Install"); State = GameInstallState.Error; ErrorText = ex.Message; StopSpeedTracking(); }
        finally { CleanupCancelledDownload(ownsLease: true); }
    }

    private async Task PreDownloadSophonPatchesAsync(string gameBiz, string installPath, string sourceTag,
        GameBranchPackageInfo target, SophonResourceSelection selection, HashSet<string> audioFields, CancellationToken ct)
    {
        StatusText = "正在获取预下载差分清单…";
        var plan = await SophonPatchService.PlanPredownloadAsync(gameBiz, installPath, target, sourceTag,
            selection, audioFields, ResourceBlacklistService.ReadPatterns(GetResourceBlacklistOptions(installPath)),
            status => StatusText = status, ct);
        var pending = plan.Items.Where(item => !item.IsCached).ToList();
        var remainingBytes = pending.Sum(item => item.Patch.Size);
        var totalBytes = plan.Items.Sum(item => item.Patch.Size);
        Logger.Info($"Sophon preload {sourceTag} -> {target.Tag}: containers={plan.Items.Count}, total={totalBytes}, uncached={remainingBytes}", "PreDownload");
        if (pending.Count > 0)
        {
            InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(
                installPath, remainingBytes, 0, cacheBytes: remainingBytes, predownloadOnly: true));
            _totalBytes = totalBytes;
            _downloadedBytes = totalBytes - remainingBytes;
            StatusText = "正在预下载差分资源…";
            State = GameInstallState.Downloading;
            StartSpeedTracking();
            await RunParallelWithCancelAsync(pending, ct,
                (item, token) => SophonPatchService.DownloadPredownloadItemAsync(item, token, ReportBytes, ReportReusedBytes));
        }

        ct.ThrowIfCancellationRequested();
        await CompletePredownloadAsync(gameBiz, installPath, sourceTag, target.Tag,
            GameDownloadMode.Patch, plan.GetCacheEntries(installPath), audioFields, ct);
    }
}
