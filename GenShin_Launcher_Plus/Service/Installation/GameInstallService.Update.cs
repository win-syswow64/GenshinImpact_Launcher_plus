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
    // 更新依次匹配本地文件、跨服复用、差分和剩余分片。
    public async Task UpdateGameAsync(string gameBiz, string installPath, CancellationToken ct = default)
    {
        if (_useWorker) { await RunWorkerAsync(GameInstallOperation.Update, gameBiz, installPath, null, ct); return; }
        using var taskLease = await AcquireOperationLeaseAsync(GameInstallOperation.Update, gameBiz, installPath, ct);
        BeginOperation(GameInstallOperation.Update, gameBiz, installPath);
        _cts?.Dispose();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _cts.Token;
        State = GameInstallState.Preparing;
        StatusText = "正在检查更新...";
        ErrorText = "";

        try
        {
            var branchRequest = HoYoPlayApiService.GetGameBranchAsync(gameBiz, token);
            var preferredMode = await ResolvePreferredDownloadModeAsync(gameBiz, token);
            var branch = await branchRequest;
            if (branch?.Main == null)
            {
                if (preferredMode == GameDownloadMode.SingleFile &&
                    await InstallViaSingleFileModeAsync(gameBiz, installPath, false, token)) return;
                if (await InstallViaPackageModeAsync(gameBiz, installPath, token)) return;
                State = GameInstallState.Error;
                ErrorText = "无法获取版本信息";
                return;
            }
            await ApplySophonUpdateAsync(gameBiz, installPath, branch.Main, token);
        }
        catch (OperationCanceledException) { State = _stopRequested ? GameInstallState.Stopped : GameInstallState.Paused; StatusText = _stopRequested ? "已停止" : "已暂停"; StopSpeedTracking(); }
        catch (Exception ex) { Logger.Error($"Update failed: {ex}", "Install"); State = GameInstallState.Error; ErrorText = ex.Message; StopSpeedTracking(); }
        finally { CleanupCancelledDownload(ownsLease: true); }
    }

    internal async Task ApplySophonUpdateAsync(string gameBiz, string installPath, GameBranchPackageInfo releasedBranch,
        CancellationToken token)
    {
        State = GameInstallState.Preparing;
        _activeGameConfig ??= await HoYoPlayApiService.GetGameConfigAsync(gameBiz, token);
        var localVersion = await GameStateService.GetLocalVersionAsync(gameBiz, installPath, token);

        var audioFields = GetAudioManifestFields(gameBiz, installPath);
        var selection = await SophonResourceSelection.ReadAsync(releasedBranch, installPath, _activeGameConfig, token);
        var plan = await HoYoPlayApiService.ResolveChunkDownloadPlanAsync(gameBiz, releasedBranch, installPath, localVersion?.ToString() ?? "",
            status => { StatusText = status; Logger.Debug(status, "Update"); }, token,
            includeAudioManifests: audioFields.Count > 0,
            audioManifestFields: audioFields, selection: selection);
        if (plan == null || plan.Files.Count == 0)
            throw new IOException("无法获取更新清单，请稍后重试。");
        _activeLease?.SetVersions(localVersion?.ToString(), plan.Version);
        ApplyResourceBlacklist(plan);
        StatusText = $"已解析 {plan.TotalFiles} 个文件";
        await Task.Yield(); // let UI repaint
        int localMatched = await MarkLocalFilesAsync(plan, installPath, token);
        Logger.Info($"Update: {localMatched}/{plan.TotalFiles} files unchanged", "Install");
        // A verified file from another server can satisfy the target before any patch transfer.
        await ReuseInstalledServersAsync(plan, token, includeFinished: false);
        var patchResult = await RunPatchesAsync(releasedBranch, localVersion?.ToString() ?? "", plan, selection, token);

        var toDownload = plan.Files.Where(f => !f.IsFinished).ToList();
        InstallSpaceService.EnsureEnough(InstallSpaceService.EstimateChunkRemainder(plan));
        long remainingBytes = toDownload.Sum(f => f.Chunks.Sum(c => c.CompressedSize));

        if (toDownload.Count == 0)
        {
            var sdkVersion = await DownloadGameChannelSdkAsync(gameBiz, installPath, token);
            await CleanupObsoleteResourcesAsync(plan, patchResult.ObsoleteFiles, token);
            await CommitGameVersionAsync(gameBiz, installPath, plan.Version, sdkVersion, plan.Files.Select(file => file.ManifestField), token);
            FinishSophonUpdate(installPath, plan.Version, patchResult.ConsumedContainers,
                localVersion?.ToString() == plan.Version ? "已是最新" : "更新完成");
            return;
        }

        State = GameInstallState.Downloading;
        _totalBytes = remainingBytes; _downloadedBytes = 0;
        StatusText = $"正在更新 {toDownload.Count} 个文件 ({FormatBytes(remainingBytes)})...";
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
        await CleanupObsoleteResourcesAsync(plan, patchResult.ObsoleteFiles, token);
        await CommitGameVersionAsync(gameBiz, installPath, plan.Version, finalSdkVersion, plan.Files.Select(file => file.ManifestField), token);
        FinishSophonUpdate(installPath, plan.Version, patchResult.ConsumedContainers, "更新完成");
    }

    private void FinishSophonUpdate(string installPath, string version, IEnumerable<string> consumedContainers, string status)
    {
        SophonPatchService.RemoveConsumedContainers(installPath, consumedContainers);
        var marker = PredownloadMarkerService.TryRead(installPath);
        if (string.Equals(marker?.TargetVersion, version, StringComparison.OrdinalIgnoreCase))
            TryDeleteFile(PredownloadMarkerService.GetMarkerPath(installPath));
        CleanupTempFiles(installPath);
        State = GameInstallState.Finished;
        StatusText = HasReusedResources ? $"{status} · {ReuseSummary}" : status;
        ProgressPercent = 100;
    }
}
