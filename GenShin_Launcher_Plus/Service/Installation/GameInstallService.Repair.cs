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
    // 校验只报告异常，修复才写入目标文件。
    public async Task<List<GameResourceIssue>> VerifyGameResourcesAsync(string gameBiz, string installPath, CancellationToken ct = default)
    {
        if (_useWorker) { await RunWorkerAsync(GameInstallOperation.Verify, gameBiz, installPath, null, ct); return LastVerification?.Issues.ToList() ?? new(); }
        using var taskLease = await AcquireOperationLeaseAsync(GameInstallOperation.Verify, gameBiz, installPath, ct);
        BeginOperation(GameInstallOperation.Verify, gameBiz, installPath);
        _cts?.Dispose();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _cts.Token;
        State = GameInstallState.Verifying;
        StatusText = "正在获取资源清单...";
        ProgressPercent = 0;
        ErrorText = "";

        try
        {
            _activeGameConfig = await HoYoPlayApiService.GetGameConfigAsync(gameBiz, token);
            var localVersion = await GameStateService.GetLocalVersionAsync(gameBiz, installPath, token);
            var branch = await HoYoPlayApiService.GetGameBranchAsync(gameBiz, token);
            if (branch?.Main == null)
                throw new InvalidOperationException("无法获取版本信息");

            var audioManifestFields = GetAudioManifestFields(gameBiz, installPath);
            var selection = await SophonResourceSelection.ReadAsync(branch.Main, installPath, _activeGameConfig, token);
            var plan = await HoYoPlayApiService.ResolveChunkDownloadPlanAsync(gameBiz, branch.Main, installPath,
                localVersion?.ToString() ?? "",
                status => { StatusText = status; Logger.Debug(status, "Verify"); }, token,
                includeAudioManifests: audioManifestFields.Count > 0,
                audioManifestFields: audioManifestFields, selection: selection);

            if (plan == null)
                throw new InvalidOperationException("无法获取资源清单");
            _activeLease?.SetVersions(localVersion?.ToString(), plan.Version);
            ApplyResourceBlacklist(plan);

            var verification = await VerifyPlanFilesAsync(plan, installPath, token);
            LastVerification = verification;
            var issues = verification.Issues;

            State = GameInstallState.Finished;
            StatusText = issues.Count == 0 ? "资源校验完成，未发现问题" : $"资源校验完成，发现 {issues.Count} 个异常文件";
            ProgressPercent = 100;
            return issues;
        }
        catch (OperationCanceledException)
        {
            State = _stopRequested ? GameInstallState.Stopped : GameInstallState.Paused;
            StatusText = _stopRequested ? "已停止" : "已暂停";
            return new List<GameResourceIssue>();
        }
        catch (Exception ex)
        {
            Logger.Error($"Verify failed: {ex}", "Install");
            State = GameInstallState.Error;
            ErrorText = ex.Message;
            return new List<GameResourceIssue>();
        }
    }

    public async Task RepairGameAsync(string gameBiz, string installPath, CancellationToken ct = default)
    {
        if (_useWorker) { await RunWorkerAsync(GameInstallOperation.Repair, gameBiz, installPath, null, ct); return; }
        using var taskLease = await AcquireOperationLeaseAsync(GameInstallOperation.Repair, gameBiz, installPath, ct);
        BeginOperation(GameInstallOperation.Repair, gameBiz, installPath);
        _cts?.Dispose();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _cts.Token;
        State = GameInstallState.Preparing;
        StatusText = "正在准备资源修复...";
        ProgressPercent = 0;
        ErrorText = "";

        try
        {
            _activeGameConfig = await HoYoPlayApiService.GetGameConfigAsync(gameBiz, token);
            var localVersion = await GameStateService.GetLocalVersionAsync(gameBiz, installPath, token);
            var branch = await HoYoPlayApiService.GetGameBranchAsync(gameBiz, token);
            if (branch?.Main == null) { State = GameInstallState.Error; ErrorText = "无法获取版本信息"; return; }

            var audioManifestFields = GetAudioManifestFields(gameBiz, installPath);
            var selection = await SophonResourceSelection.ReadAsync(branch.Main, installPath, _activeGameConfig, token);
            var plan = await HoYoPlayApiService.ResolveChunkDownloadPlanAsync(gameBiz, branch.Main, installPath,
                localVersion?.ToString() ?? "",
                status => { StatusText = status; Logger.Debug(status, "Repair"); }, token,
                includeAudioManifests: audioManifestFields.Count > 0,
                audioManifestFields: audioManifestFields, selection: selection);
            if (plan == null || plan.Files.Count == 0) { State = GameInstallState.Error; ErrorText = "无法获取资源清单"; return; }
            _activeLease?.SetVersions(localVersion?.ToString(), plan.Version);
            ApplyResourceBlacklist(plan);
            InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(
                installPath, plan.TotalBytes, plan.TotalUncompressedBytes));

            State = GameInstallState.Verifying;
            int matched = await MarkLocalFilesAsync(plan, installPath, token);
            Logger.Info($"Repair: {matched}/{plan.TotalFiles} files passed verification", "Install");
            await ReuseInstalledServersAsync(plan, token);

            var toDownload = plan.Files.Where(f => !f.IsFinished).ToList();
            if (toDownload.Count == 0)
            {
                var sdkVersion = await DownloadGameChannelSdkAsync(gameBiz, installPath, token);
                await CleanupObsoleteResourcesAsync(plan, null, token);
                SetGameConfigIni(gameBiz, installPath, plan.Version, sdkVersion);
                State = GameInstallState.Finished;
                StatusText = "资源完整，无需修复";
                ProgressPercent = 100;
                return;
            }

            long remainingBytes = toDownload.Sum(f => f.Chunks.Sum(c => c.CompressedSize));
            State = GameInstallState.Downloading;
            _totalBytes = remainingBytes;
            _downloadedBytes = 0;
            StatusText = $"正在修复 {toDownload.Count} 个文件 ({FormatBytes(remainingBytes)})...";
            StartSpeedTracking();

            int dlDone = 0;
            await RunParallelWithCancelAsync(toDownload, token, async (file, ct2) =>
            {
                var httpClient = _httpClients[Environment.CurrentManagedThreadId % _httpClients.Length];
                await DownloadChunksToFileAsync(httpClient, file, ct2);
                file.IsFinished = true;
                Interlocked.Increment(ref dlDone);
            });

            if (token.IsCancellationRequested) { State = _stopRequested ? GameInstallState.Stopped : GameInstallState.Paused; StatusText = _stopRequested ? "已停止" : "已暂停"; StopSpeedTracking(); return; }

            StopSpeedTracking();
            var finalSdkVersion = await DownloadGameChannelSdkAsync(gameBiz, installPath, token);
            await CleanupObsoleteResourcesAsync(plan, null, token);
            SetGameConfigIni(gameBiz, installPath, plan.Version, finalSdkVersion);
            CleanupTempFiles(installPath);
            State = GameInstallState.Finished;
            StatusText = "资源修复完成";
            ProgressPercent = 100;
        }
        catch (OperationCanceledException) { State = _stopRequested ? GameInstallState.Stopped : GameInstallState.Paused; StatusText = _stopRequested ? "已停止" : "已暂停"; StopSpeedTracking(); }
        catch (Exception ex) { Logger.Error($"Repair failed: {ex}", "Install"); State = GameInstallState.Error; ErrorText = ex.Message; StopSpeedTracking(); }
        finally { CleanupCancelledDownload(ownsLease: true); }
    }
}
