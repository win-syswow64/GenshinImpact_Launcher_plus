using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Service;

internal sealed record GameInstallWorkerStatus(
    GameInstallState State, string Status, double Progress, string Error,
    string Speed, string Bytes, string Remaining, string Reuse,
    GameResourceVerificationResult? Verification, GameInstallTaskSnapshot? Task)
{
    public static GameInstallWorkerStatus Capture(GameInstallService service, GameInstallCoordinator coordinator)
    {
        var status = service.IsGameResourcePaused ? "游戏运行中，退出后自动恢复" : service.StatusText;
        var task = coordinator.Tasks.LastOrDefault();
        return new(service.State, status,
            service.ProgressPercent, service.ErrorText,
            service.DownloadSpeedText, service.BytesProgressText, service.RemainingTimeText,
            service.ReuseSummary, service.LastVerification,
            task == null ? null : task with { Status = status, TransferDetail = service.TransferDetail,
                IsWaitingForGame = service.IsGameResourcePaused });
    }
}

public partial class GameInstallService
{
    private readonly bool _useWorker;
    private string? _workerPipe;
    private string? _pendingWorkerCommand;
    public int? LastWorkerProcessId { get; private set; }

    public async Task<GameInstallControlResult?> ControlWorkerAsync(string command)
    {
        if (!_useWorker || command == "continue") return null; // resume starts a fresh host from verified caches
        if (_workerPipe == null)
        {
            if (command == "stop" && CanContinue)
            {
                _stopRequested = true;
                State = GameInstallState.Stopped;
                ErrorText = "";
                CleanupCancelledDownload();
                foreach (var task in _coordinator.Tasks.Where(x => x.Identity.GameBiz == ActiveGameBiz &&
                    GameInstallCoordinator.NormalizePath(ActiveInstallPath) == x.Identity.Key &&
                    x.State is CoordinatedTaskState.Paused or CoordinatedTaskState.Failed))
                    _coordinator.MirrorWorker(task with { State = CoordinatedTaskState.Cancelled, Status = StatusText, Error = string.IsNullOrEmpty(ErrorText) ? null : ErrorText, IsOwner = false });
                return new(true);
            }
            return null;
        }
        if (ActiveTaskId is not Guid id)
        {
            if (command == "stop") _stopRequested = true;
            _pendingWorkerCommand = command;
            return new(true);
        }
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var result = await GameInstallIpcClient.SendCommandAsync(id, command, _workerPipe, Environment.ProcessId, deadline.Token);
            if (command == "stop" && result.Success) _stopRequested = true;
            return result;
        }
        catch (Exception ex)
        {
            ErrorText = "无法发送任务控制：" + ex.Message;
            return new(false, ErrorText);
        }
    }

    private async Task RunWorkerAsync(GameInstallOperation operation, string gameBiz, string path, string? audio, CancellationToken ct)
    {
        await _operationGate.WaitAsync(ct);
        var token = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(AppContext.BaseDirectory, "Config", "InstallWorkers", token);
        var resultPath = Path.Combine(directory, "result.json");
        var settingsPath = Path.Combine(directory, "Setting.ini");
        var mirrorId = Guid.NewGuid();
        Process? process = null;
        BeginOperation(operation, gameBiz, path);
        _activeAudioField = audio;
        State = GameInstallState.Preparing;
        ErrorText = "";
        StatusText = "正在启动独立安装服务…";
        ActiveTaskId = null;
        _pendingWorkerCommand = null;
        _workerPipe = "GenShinLauncherPlus.Worker." + token;
        var identity = new GameInstallIdentity(gameBiz, path, null, null, GameDownloadMode.Auto,
            _session.Data.GetSelectedAudioLanguages(gameBiz).ToArray(),
            new GameBiz(gameBiz).Server,
            operation);
        var mirror = new GameInstallTaskSnapshot(mirrorId, identity, CoordinatedTaskState.Preparing,
            StatusText, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, false);
        _coordinator.MirrorWorker(mirror);
        try
        {
            Directory.CreateDirectory(directory);
            _session.Data.WriteInstallSnapshot(settingsPath);
            var start = new ProcessStartInfo(Environment.ProcessPath!) {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory
            };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(GameInstallService).Assembly.Location);
            foreach (var arg in new[] { "--install-worker", Environment.ProcessId.ToString(), _workerPipe,
                gameBiz, path, operation.ToString().ToLowerInvariant(), audio ?? "", settingsPath, resultPath })
                start.ArgumentList.Add(arg);
            process = Process.Start(start) ?? throw new IOException("安装进程启动失败。");
            LastWorkerProcessId = process.Id;
            var startup = Stopwatch.StartNew();
            bool connected = false;
            while (!process.HasExited)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(4));
                    var status = await GameInstallIpcClient.GetWorkerStatusAsync(_workerPipe, _session.Data.DownloadRateLimitBytesPerSecond, deadline.Token);
                    if (status != null)
                    {
                        connected = true;
                        ApplyWorkerStatus(status);
                        if (_pendingWorkerCommand is string pending && ActiveTaskId != null)
                        {
                            _pendingWorkerCommand = null;
                            await ControlWorkerAsync(pending);
                        }
                        if (status.Task != null)
                        {
                            mirror = PreserveWorkerSnapshot(mirror, status.Task);
                            _coordinator.MirrorWorker(mirror);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!process.HasExited && (!connected && startup.Elapsed > TimeSpan.FromSeconds(30)))
                        throw new IOException("安装服务未完成握手。", ex);
                }
                await Task.Delay(200, ct);
            }
            if (!File.Exists(resultPath)) throw new IOException("安装服务异常退出，已验证缓存保留。");
            var final = JsonSerializer.Deserialize<GameInstallWorkerStatus>(await File.ReadAllTextAsync(resultPath, ct))
                ?? throw new IOException("安装服务返回无效结果。");
            ApplyWorkerStatus(final);
            mirror = PreserveWorkerSnapshot(mirror, final.Task);
        }
        catch (OperationCanceledException) { State = GameInstallState.Stopped; StatusText = "任务已取消"; }
        catch (Exception ex) { State = GameInstallState.Error; ErrorText = ex.Message; }
        finally
        {
            if (process != null && !process.HasExited)
            {
                await ControlWorkerAsync("stop");
                // Do not release mirror ownership while the child still writes.
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try { await process.WaitForExitAsync(deadline.Token); }
                catch (OperationCanceledException) { process.Kill(); await process.WaitForExitAsync(); }
            }
            process?.Dispose();
            CleanupCancelledDownload();
            _coordinator.MirrorWorker(mirror with { State = ToCoordinatedState(State), Status = StatusText,
                Error = ErrorText, UpdatedAt = DateTimeOffset.UtcNow });
            _workerPipe = null;
            try { if (File.Exists(settingsPath)) File.Delete(settingsPath); } catch { }
            _operationGate.Release();
        }
    }

    internal static GameInstallTaskSnapshot PreserveWorkerSnapshot(GameInstallTaskSnapshot mirror, GameInstallTaskSnapshot? task)
        => task is null ? mirror : task with { TaskId = mirror.TaskId };

    private void ApplyWorkerStatus(GameInstallWorkerStatus status)
    {
        State = status.State;
        StatusText = status.Status;
        ProgressPercent = status.Progress;
        ErrorText = status.Error;
        DownloadSpeedText = status.Speed;
        BytesProgressText = status.Bytes;
        RemainingTimeText = status.Remaining;
        ReuseSummary = status.Reuse;
        LastVerification = status.Verification;
        ActiveTaskId = status.Task?.TaskId;
    }
}
