using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Service;

public sealed record GameInstallIdentity(
    string GameBiz,
    string InstallPath,
    string? SourceVersion,
    string? TargetVersion,
    GameDownloadMode DownloadMode,
    IReadOnlyList<string> Languages,
    string? SourceServer = null,
    GameInstallOperation Operation = GameInstallOperation.Install)
{
    public string Key => GameInstallCoordinator.NormalizePath(InstallPath);
}

public enum CoordinatedTaskState
{
    Queued,
    Preparing,
    Downloading,
    ApplyingPatch,
    Extracting,
    Verifying,
    Paused,
    Stopping,
    Failed,
    Completed,
    Cancelled,
}

public sealed record GameInstallTaskSnapshot(
    Guid TaskId,
    GameInstallIdentity Identity,
    CoordinatedTaskState State,
    string Status,
    double Progress,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Error,
    bool IsOwner)
{
    public string TransferDetail { get; init; } = "";
    public bool IsWaitingForGame { get; init; }
}

public sealed record GameInstallControlResult(bool Success, string? Error = null);

/// <summary>
/// Process-wide path ownership for every install entry point.  A task is
/// queued by path, not by the currently selected page, so switching the UI
/// cannot move an active write to another server.
/// </summary>
public sealed class GameInstallCoordinator
{
    internal sealed class PathGate
    {
        private readonly string _mutexName;

        public PathGate(string normalizedPath)
        {
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizePath(normalizedPath).ToUpperInvariant())));
            _mutexName = $"Local\\GenShinLauncherPlus.Install.Mutex.{key}";
        }

        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public Task<IDisposable> AcquireCrossProcessAsync(CancellationToken ct)
        {
            var acquired = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Mutex ownership is thread-affine. Keep acquisition and release on
            // one dedicated thread while the install itself continues asynchronously.
            // Unlike a semaphore, Windows releases this lock if its process dies.
            var thread = new Thread(() =>
            {
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    using var mutex = new Mutex(false, _mutexName);
                    bool owns = false;
                    try
                    {
                        while (!owns)
                        {
                            ct.ThrowIfCancellationRequested();
                            try { owns = mutex.WaitOne(100); }
                            catch (AbandonedMutexException) { owns = true; }
                        }
                        ct.ThrowIfCancellationRequested();
                        acquired.SetResult(new CrossProcessRelease(release, finished.Task));
                        release.Task.GetAwaiter().GetResult();
                    }
                    finally { if (owns) mutex.ReleaseMutex(); }
                }
                catch (OperationCanceledException) { acquired.TrySetCanceled(ct); }
                catch (Exception ex) { acquired.TrySetException(ex); }
                finally { finished.TrySetResult(true); }
            }) { IsBackground = true, Name = "Install path ownership" };
            thread.Start();
            return acquired.Task;
        }

        private sealed class CrossProcessRelease : IDisposable
        {
            private readonly TaskCompletionSource<bool> _release;
            private readonly Task _finished;
            private int _released;

            public CrossProcessRelease(TaskCompletionSource<bool> release, Task finished)
            {
                _release = release;
                _finished = finished;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) != 0) return;
                _release.TrySetResult(true);
                _finished.GetAwaiter().GetResult();
            }
        }
    }

    private readonly ConcurrentDictionary<string, PathGate> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, GameInstallTaskSnapshot> _tasks = new();
    private readonly ConcurrentDictionary<Guid, Func<string, Task<GameInstallControlResult>>> _controllers = new();
    private readonly ConcurrentDictionary<int, byte> _watchedParents = new();

    public static GameInstallCoordinator Shared { get; } = new();

    public event EventHandler<GameInstallTaskSnapshot>? TaskChanged;

    internal void MirrorWorker(GameInstallTaskSnapshot snapshot)
    {
        _tasks[snapshot.TaskId] = snapshot;
        Publish(snapshot);
    }

    public IReadOnlyList<GameInstallTaskSnapshot> Tasks => _tasks.Values
        .OrderBy(x => x.CreatedAt)
        .ToList();

    public bool IsPathBusy(string path)
    {
        var key = NormalizePath(path);
        return _tasks.Values.Any(x =>
            IsActiveState(x.State) &&
            string.Equals(x.Identity.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    public bool HasActiveTaskForGame(string gameBiz)
        => _tasks.Values.Any(x =>
            IsActiveState(x.State) &&
            string.Equals(x.Identity.GameBiz, gameBiz, StringComparison.OrdinalIgnoreCase));

    public bool HasActiveTaskForProduct(string game)
        => _tasks.Values.Any(x =>
            IsActiveState(x.State) &&
            (x.Identity.GameBiz.StartsWith(game + "_", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(x.Identity.GameBiz, game, StringComparison.OrdinalIgnoreCase)));

    private static bool IsActiveState(CoordinatedTaskState state)
        => state is CoordinatedTaskState.Queued
            or CoordinatedTaskState.Preparing
            or CoordinatedTaskState.Downloading
            or CoordinatedTaskState.ApplyingPatch
            or CoordinatedTaskState.Extracting
            or CoordinatedTaskState.Verifying
            or CoordinatedTaskState.Stopping;

    public async Task<GameInstallLease> AcquireAsync(GameInstallIdentity identity, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(identity.GameBiz)) throw new ArgumentException("GameBiz is required.", nameof(identity));
        var normalized = NormalizePath(identity.InstallPath);
        if (string.IsNullOrWhiteSpace(normalized)) throw new ArgumentException("Install path is required.", nameof(identity));
        identity = identity with { InstallPath = normalized };

        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var snapshot = new GameInstallTaskSnapshot(id, identity, CoordinatedTaskState.Queued,
            "等待其他安装任务释放目录…", 0, now, now, null, false);
        _tasks[id] = snapshot;
        Publish(snapshot);

        var gate = _gates.GetOrAdd(normalized, key => new PathGate(key));
        var localAcquired = false;
        IDisposable? crossProcessLock = null;
        try
        {
            await gate.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            localAcquired = true;
            crossProcessLock = await gate.AcquireCrossProcessAsync(ct).ConfigureAwait(false);
            var owned = snapshot with
            {
                State = CoordinatedTaskState.Preparing,
                Status = "任务已获得目录写入权。",
                UpdatedAt = DateTimeOffset.UtcNow,
                IsOwner = true,
            };
            _tasks[id] = owned;
            Publish(owned);
            return new GameInstallLease(this, gate, id, crossProcessLock);
        }
        catch
        {
            crossProcessLock?.Dispose();
            if (localAcquired) gate.Semaphore.Release();
            _tasks.TryRemove(id, out _);
            throw;
        }
    }

    internal void Update(Guid taskId, CoordinatedTaskState state, string? status = null,
        double? progress = null, string? error = null)
    {
        if (!_tasks.TryGetValue(taskId, out var current)) return;
        var updated = current with
        {
            State = state,
            Status = status ?? current.Status,
            Progress = progress ?? current.Progress,
            Error = error,
            UpdatedAt = DateTimeOffset.UtcNow,
            IsOwner = current.IsOwner,
        };
        _tasks[taskId] = updated;
        Publish(updated);
    }

    internal void UpdateIdentity(Guid taskId, string? sourceVersion, string? targetVersion)
    {
        if (!_tasks.TryGetValue(taskId, out var current)) return;
        var updated = current with
        {
            Identity = current.Identity with { SourceVersion = sourceVersion, TargetVersion = targetVersion },
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        _tasks[taskId] = updated;
        Publish(updated);
    }

    internal void AttachController(Guid taskId, Func<string, Task<GameInstallControlResult>> controller)
        => _controllers[taskId] = controller;

    internal void DetachController(Guid taskId)
        => _controllers.TryRemove(taskId, out _);

    internal async Task<GameInstallControlResult> ControlAsync(Guid taskId, string command)
    {
        if (!_controllers.TryGetValue(taskId, out var controller))
        {
            if (command == "stop" && CancelInactiveTask(taskId)) return new(true);
            return new(false, "task_not_active");
        }
        try
        {
            var result = await controller(command).ConfigureAwait(false);
            if (!result.Success && command == "stop" && CancelInactiveTask(taskId)) return new(true);
            return result;
        }
        catch (Exception ex) { return new(false, ex.Message); }
    }

    private bool CancelInactiveTask(Guid taskId)
    {
        if (!_tasks.TryGetValue(taskId, out var task) || task.IsOwner ||
            task.State is not CoordinatedTaskState.Paused and not CoordinatedTaskState.Failed)
            return false;
        var errors = task.Identity.Operation is GameInstallOperation.Verify or GameInstallOperation.Uninstall
            ? Array.Empty<string>() : CleanupCancelledFiles(task.Identity.InstallPath);
        if (errors.Count > 0) return false;
        var cancelled = task with { State = CoordinatedTaskState.Cancelled, Status = "任务已取消，中间文件已清理", Error = null, UpdatedAt = DateTimeOffset.UtcNow };
        if (!_tasks.TryUpdate(taskId, cancelled, task)) return false;
        _controllers.TryRemove(taskId, out _);
        Publish(cancelled);
        return true;
    }

    internal IReadOnlyList<string> CleanupCancelledFiles(string installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath)) return Array.Empty<string>();
        var gate = _gates.GetOrAdd(NormalizePath(installPath), key => new PathGate(key));
        if (!gate.Semaphore.Wait(0)) return new[] { "任务目录仍在写入，未清理中间文件" };
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            using var crossProcess = gate.AcquireCrossProcessAsync(deadline.Token).GetAwaiter().GetResult();
            return CancelledDownloadCleanup.Clean(installPath);
        }
        catch (Exception ex) { return new[] { ex.Message }; }
        finally { gate.Semaphore.Release(); }
    }

    public bool RemoveFinishedTask(Guid taskId)
    {
        if (!_tasks.TryGetValue(taskId, out var task) || task.IsOwner ||
            task.State is not CoordinatedTaskState.Completed and not CoordinatedTaskState.Cancelled)
            return false;
        _controllers.TryRemove(taskId, out _);
        return _tasks.TryRemove(taskId, out _);
    }

    public async Task StopAllAsync()
    {
        var controllers = _controllers.Values.ToArray();
        foreach (var controller in controllers)
        {
            try { await controller("stop").ConfigureAwait(false); } catch { }
        }
    }

    public void WatchParentProcess(int processId)
    {
        if (processId <= 0 || processId == Environment.ProcessId || !_watchedParents.TryAdd(processId, 0))
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                await process.WaitForExitAsync().ConfigureAwait(false);
                foreach (var task in _controllers.Values.ToArray())
                {
                    try { await task("stop").ConfigureAwait(false); } catch { }
                }
            }
            catch { }
            finally { _watchedParents.TryRemove(processId, out _); }
        });
    }

    internal void Release(GameInstallLease lease, CoordinatedTaskState terminalState, string? status, string? error)
    {
        Update(lease.TaskId, terminalState, status, error: error);
        if (terminalState is not CoordinatedTaskState.Paused and not CoordinatedTaskState.Failed)
            _controllers.TryRemove(lease.TaskId, out _);
        lease.CrossProcessLock?.Dispose();
        lease.Gate.Semaphore.Release();
        if (_tasks.TryGetValue(lease.TaskId, out var snapshot))
        {
            var released = snapshot with { IsOwner = false, UpdatedAt = DateTimeOffset.UtcNow };
            _tasks[lease.TaskId] = released;
            Publish(released);
        }
    }

    private void Publish(GameInstallTaskSnapshot snapshot)
    {
        try { TaskChanged?.Invoke(this, snapshot); } catch (Exception ex) { Logger.Debug($"Install task event failed: {ex.Message}", "Install"); }
    }

    public static string NormalizePath(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch { return path.Trim(); }
    }
}

public sealed class GameInstallLease : IDisposable
{
    private readonly GameInstallCoordinator _owner;
    private int _released;

    internal GameInstallLease(GameInstallCoordinator owner, GameInstallCoordinator.PathGate gate, Guid taskId,
        IDisposable crossProcessLock)
    {
        _owner = owner;
        Gate = gate;
        TaskId = taskId;
        CrossProcessLock = crossProcessLock;
    }

    // Kept internal so callers cannot release another task's path gate.
    internal GameInstallCoordinator.PathGate Gate { get; }
    internal IDisposable CrossProcessLock { get; }
    public Guid TaskId { get; }

    internal void AddDisposeCallback(Action callback) => _disposeCallback += callback;

    private Action? _disposeCallback;

    public void SetState(CoordinatedTaskState state, string? status = null, double? progress = null, string? error = null)
        => _owner.Update(TaskId, state, status, progress, error);

    public void SetVersions(string? sourceVersion, string? targetVersion)
        => _owner.UpdateIdentity(TaskId, sourceVersion, targetVersion);

    public void SetController(Func<string, Task<GameInstallControlResult>> controller)
        => _owner.AttachController(TaskId, controller);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        var snapshot = _owner.Tasks.FirstOrDefault(x => x.TaskId == TaskId);
        var state = snapshot?.State switch
        {
            CoordinatedTaskState.Failed => CoordinatedTaskState.Failed,
            CoordinatedTaskState.Cancelled => CoordinatedTaskState.Cancelled,
            CoordinatedTaskState.Paused => CoordinatedTaskState.Paused,
            _ => CoordinatedTaskState.Completed,
        };
        try
        {
            _owner.Release(this, state, state == CoordinatedTaskState.Completed ? "任务完成。" : snapshot?.Status, snapshot?.Error);
        }
        finally
        {
            try { _disposeCallback?.Invoke(); } catch { }
        }
    }
}
