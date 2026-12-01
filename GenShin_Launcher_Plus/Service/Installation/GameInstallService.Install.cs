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
    // 全新安装使用目标区服的清单，并优先复用已校验资源。
    public async Task InstallGameAsync(string gameBiz, string installPath, CancellationToken ct = default)
    {
        if (_useWorker) { await RunWorkerAsync(GameInstallOperation.Install, gameBiz, installPath, null, ct); return; }
        using var taskLease = await AcquireOperationLeaseAsync(GameInstallOperation.Install, gameBiz, installPath, ct);
        BeginOperation(GameInstallOperation.Install, gameBiz, installPath);
        _cts?.Dispose();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _cts.Token;
        State = GameInstallState.Preparing;
        StatusText = "正在获取游戏版本信息...";
        ProgressPercent = 0;
        ErrorText = "";

        try
        {
            if (!TryValidateInstallTarget(_session.Data, gameBiz, installPath, out var installPathError))
            {
                State = GameInstallState.Error;
                ErrorText = installPathError ?? "安装目录不可用。";
                return;
            }

            Directory.CreateDirectory(installPath);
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
            var reuseSources = FindReusableInstallations(gameBiz, installPath);
            var hardLinkAudioFields = GetAudioManifestFields(gameBiz, installPath);
            if (hardLinkAudioFields.Count == 0 && !_session.Data.HasSelectedAudioLanguages(gameBiz)
                && reuseSources.FirstOrDefault() is { } source)
            {
                var sourceConfig = await HoYoPlayApiService.GetGameConfigAsync(source.GameBiz, token);
                hardLinkAudioFields.UnionWith(GetInstalledAudioManifestFields(source.GameBiz, source.Path, sourceConfig));
            }
            if (hardLinkAudioFields.Count > 0)
                Logger.Info($"Audio manifests selected for hard-link: {string.Join(", ", hardLinkAudioFields)}", "Install");

            // 1. Branch info
            _activeLease?.SetVersions(GameStateService.GetLocalVersion(installPath)?.ToString(), branch.Main.Tag);

            // 2. Resolve chunk plan (this downloads + parses manifest, ~20s)
            var selection = await SophonResourceSelection.ReadAsync(branch.Main, installPath, _activeGameConfig, token);
            var plan = await HoYoPlayApiService.ResolveChunkDownloadPlanAsync(gameBiz, branch.Main, installPath, "",
                status => { StatusText = status; Logger.Debug(status, "Install"); }, token,
                includeAudioManifests: hardLinkAudioFields.Count > 0,
                audioManifestFields: hardLinkAudioFields, selection: selection);
            if (plan == null || plan.Files.Count == 0)
            {
                Logger.Warn("Chunk plan null, package fallback", "Install");
                if (!await InstallViaPackageModeAsync(gameBiz, installPath, token))
                {
                    State = GameInstallState.Error;
                    ErrorText = "无法获取可用的安装资源清单。";
                }
                return;
            }
            _activeLease?.SetVersions(null, plan.Version);
            ApplyResourceBlacklist(plan);

            StatusText = $"已解析 {plan.TotalFiles} 个文件, {plan.TotalChunks} 个分片";
            await Task.Yield(); // let UI repaint after manifest phase

            // ── Phase 1: Local match (size + MD5 when available) ──
            StatusText = "正在检查本地文件...";
            await Task.Yield();
            int localMatched = await MarkLocalFilesAsync(plan, installPath, token);
            Logger.Info($"Phase 1 - Local file match: {localMatched}/{plan.TotalFiles}", "Install");
            StatusText = $"本地文件匹配: {localMatched}/{plan.TotalFiles}";
            await Task.Yield();

            // ── Phase 2: Hard link (with MD5 verification, CPU-bound) ──
            int hardLinked = 0;
            if (reuseSources.Count > 0)
            {
                State = GameInstallState.Verifying;
                hardLinked = await ReuseInstalledServersAsync(plan, token, sourcePaths: reuseSources.Select(source => source.Path));
                int hlTotal = plan.Files.Count(f => !f.IsFinished) + hardLinked;
                Logger.Info($"Hard-linked: {hardLinked}/{hlTotal} files", "Install");
                StatusText = $"硬链接完成: {hardLinked}/{hlTotal} 个文件";
            }

            // ── Phase 3: Calculate remaining ──
            var audioGroups = plan.Files.Where(f => !f.IsFinished).GroupBy(f => f.ManifestField);
            foreach (var g in audioGroups)
            {
                long bytes = g.Sum(f => f.Chunks.Sum(c => c.CompressedSize));
                Logger.Info($"Remaining [{g.Key}]: {g.Count()} files, {FormatBytes(bytes)}", "Install");
            }

            var remainingFiles = plan.Files.Where(f => !f.IsFinished).ToList();
            var toDownload = remainingFiles;
            InstallSpaceService.EnsureEnough(InstallSpaceService.EstimateChunkRemainder(plan));
            long remainingBytes = toDownload.Sum(f => f.Chunks.Sum(c => c.CompressedSize));
            int skippedCount = localMatched + hardLinked;

            if (toDownload.Count == 0)
            {
                State = GameInstallState.Verifying; StatusText = "正在写入配置...";
                var sdkVersion = await DownloadGameChannelSdkAsync(gameBiz, installPath, token);
                await CleanupObsoleteResourcesAsync(plan, null, token);
                await CommitGameVersionAsync(gameBiz, installPath, plan.Version, sdkVersion, plan.Files.Select(file => file.ManifestField), token);
                State = GameInstallState.Finished;
                StatusText = "安装完成";
                ProgressPercent = 100;
                Logger.Info($"Install complete (all skipped): local={localMatched} hardlink={hardLinked}", "Install");
                return;
            }

            // ── Phase 4: Download ──
            State = GameInstallState.Downloading;
            _totalBytes = remainingBytes;
            _downloadedBytes = 0;
            StatusText = $"正在下载 {toDownload.Count} 个文件 ({FormatBytes(remainingBytes)})...";
            Logger.Info($"Download phase: {toDownload.Count} files, {FormatBytes(remainingBytes)}", "Install");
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

            // ── Phase 5: Config ──
            StopSpeedTracking();
            State = GameInstallState.Verifying; StatusText = "正在写入配置...";
            var finalSdkVersion = await DownloadGameChannelSdkAsync(gameBiz, installPath, token);
            await CleanupObsoleteResourcesAsync(plan, null, token);
            await CommitGameVersionAsync(gameBiz, installPath, plan.Version, finalSdkVersion, plan.Files.Select(file => file.ManifestField), token);
            CleanupTempFiles(installPath);
            State = GameInstallState.Finished;
            StatusText = "安装完成";
            ProgressPercent = 100;
            Logger.Info($"Install: local={localMatched} hardlink={hardLinked} downloaded={dlDone} total={plan.TotalFiles}", "Install");
        }
        catch (OperationCanceledException) { State = _stopRequested ? GameInstallState.Stopped : GameInstallState.Paused; StatusText = _stopRequested ? "已停止" : "已暂停"; StopSpeedTracking(); }
        catch (Exception ex) { Logger.Error($"Install failed: {ex}", "Install"); State = GameInstallState.Error; ErrorText = ex.Message; StopSpeedTracking(); }
        finally { CleanupCancelledDownload(ownsLease: true); }
    }
}
