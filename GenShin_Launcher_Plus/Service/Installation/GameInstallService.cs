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

public partial class GameInstallService : INotifyPropertyChanged
{
    private readonly ILauncherSession _session;
    private readonly GameInstallCoordinator _coordinator;
    // The view model exposes one mutable service instance.  Keep its UI
    // state and cancellation source serialized even when two callers choose
    // different install roots; the coordinator still permits independent
    // roots across service instances/processes.
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private GameInstallLease? _activeLease;
    private GameLaunchConfig? _activeGameConfig;
    private static readonly HttpClient[] _httpClients;
    private static readonly int _maxParallelism;
    private const int MD5_BUFFER_SIZE = 1 << 19; // 512KB, matches Starward's MD5 check buffer

    static GameInstallService()
    {
        int cpuCores = Environment.ProcessorCount;
        _maxParallelism = Math.Clamp(cpuCores * 2, 4, 16);
        Logger.Info($"Download parallelism: {_maxParallelism} (CPU cores: {cpuCores})", "Install");
        _httpClients = new HttpClient[_maxParallelism];
        for (int i = 0; i < _maxParallelism; i++)
        {
            _httpClients[i] = new HttpClient(new SocketsHttpHandler
            {
                MaxConnectionsPerServer = 2,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(15),
            }) { Timeout = TimeSpan.FromMinutes(5) };
        }
    }

    public GameInstallService(ILauncherSession session, GameInstallCoordinator? coordinator = null, bool useWorker = false)
    {
        _session = session;
        _coordinator = coordinator ?? GameInstallCoordinator.Shared;
        _useWorker = useWorker;
    }

    // === Bindable ===
    private GameInstallState _state = GameInstallState.Idle;
    public GameInstallState State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsInstalling));
            OnPropertyChanged(nameof(IsTaskVisible));
            OnPropertyChanged(nameof(CanPause));
            OnPropertyChanged(nameof(CanContinue));
            OnPropertyChanged(nameof(StateText));
            _activeLease?.SetState(ToCoordinatedState(value), _statusText, _progressPercent);
        }
    }

    private string _statusText = "";
    public string StatusText
    {
        get => _statusText;
        set
        {
            if (_statusText == value) return;
            _statusText = value;
            OnPropertyChanged();
            _activeLease?.SetState(ToCoordinatedState(State), value, _progressPercent);
        }
    }

    private double _progressPercent;
    public double ProgressPercent
    {
        get => _progressPercent;
        set
        {
            value = Math.Clamp(value, 0, 100);
            if (_progressPercent == value) return;
            _progressPercent = value;
            OnPropertyChanged();
            ProgressText = $"{_progressPercent:F0}%";
            _activeLease?.SetState(ToCoordinatedState(State), _statusText, _progressPercent);
        }
    }

    private string _progressText = "0%";
    public string ProgressText { get => _progressText; set { if (_progressText == value) return; _progressText = value; OnPropertyChanged(); } }

    private string _downloadSpeedText = "";
    public string DownloadSpeedText { get => _downloadSpeedText; set { if (_downloadSpeedText == value) return; _downloadSpeedText = value; OnPropertyChanged(); } }

    private string _bytesProgressText = "";
    public string BytesProgressText { get => _bytesProgressText; set { if (_bytesProgressText == value) return; _bytesProgressText = value; OnPropertyChanged(); } }

    private string _remainingTimeText = "";
    public string RemainingTimeText { get => _remainingTimeText; set { if (_remainingTimeText == value) return; _remainingTimeText = value; OnPropertyChanged(); } }

    public bool IsGameResourcePaused => IsInstalling && Runtime.ResourceWork.IsPaused;
    public string TransferDetail => State == GameInstallState.Downloading && !IsGameResourcePaused
        ? string.Join(" · ", new[] { BytesProgressText, DownloadSpeedText,
            string.IsNullOrEmpty(RemainingTimeText) ? "" : $"剩余 {RemainingTimeText}" }.Where(text => text.Length > 0))
        : "";

    private long _totalBytes;
    public long TotalBytes { get => _totalBytes; set { _totalBytes = value; OnPropertyChanged(); } }

    private long _downloadedBytes;
    public long DownloadedBytes { get => _downloadedBytes; set { _downloadedBytes = value; OnPropertyChanged(); } }

    private string _errorText = "";
    private string _reuseSummary = "";
    public string ReuseSummary
    {
        get => _reuseSummary;
        private set { _reuseSummary = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasReusedResources)); }
    }
    public bool HasReusedResources => !string.IsNullOrEmpty(ReuseSummary);
    public string ErrorText { get => _errorText; set { _errorText = value; OnPropertyChanged(); } }

    public bool IsInstalling => State is GameInstallState.Downloading or GameInstallState.Preparing or GameInstallState.Extracting or GameInstallState.Verifying;

    /// <summary>Whether this task should remain visible in the launcher panel.</summary>
    public bool IsTaskVisible => State is not GameInstallState.Idle and not GameInstallState.Finished and not GameInstallState.Stopped;
    public bool CanPause => IsInstalling;
    public bool CanContinue => State is GameInstallState.Paused or GameInstallState.Error;

    private GameInstallOperation? _operation;
    public GameInstallOperation? Operation
    {
        get => _operation;
        private set { _operation = value; OnPropertyChanged(); OnPropertyChanged(nameof(OperationText)); }
    }

    public string ActiveGameBiz { get; private set; } = "";
    public string ActiveInstallPath { get; private set; } = "";
    public Guid? ActiveTaskId { get; private set; }
    public string OperationText => Operation switch
    {
        GameInstallOperation.Install => "下载安装",
        GameInstallOperation.Update => "游戏更新",
        GameInstallOperation.PreDownload => "预下载",
        GameInstallOperation.Verify => "完整性校验",
        GameInstallOperation.Repair => "资源修复",
        GameInstallOperation.Audio => "语音包下载",
        GameInstallOperation.Uninstall => "卸载游戏",
        _ => "游戏任务",
    };

    private GameResourceVerificationResult? _lastVerification;
    public GameResourceVerificationResult? LastVerification
    {
        get => _lastVerification;
        private set { _lastVerification = value; OnPropertyChanged(); OnPropertyChanged(nameof(VerificationSummary)); }
    }

    public string VerificationSummary => LastVerification == null
        ? ""
        : LastVerification.IsHealthy
            ? $"已校验 {LastVerification.TotalFiles} 个文件，资源完整"
            : $"已校验 {LastVerification.TotalFiles} 个文件：缺失 {LastVerification.MissingFiles}，异常 {LastVerification.InvalidFiles}";

    public string StateText => State switch
    {
        GameInstallState.Idle => "",
        GameInstallState.Preparing => "准备中...",
        GameInstallState.Downloading => $"下载中 {ProgressText}",
        GameInstallState.Extracting => "解压中...",
        GameInstallState.Verifying => "校验中...",
        GameInstallState.Finished => "完成",
        GameInstallState.Error => "错误",
        GameInstallState.Paused => "已暂停",
        GameInstallState.Stopped => "已停止",
        _ => "",
    };

    private CancellationTokenSource? _cts;
    private volatile bool _stopRequested;
    private string? _activeAudioField;
    private long _speedBytesAccumulator;
    private long _lastSpeedTickMs;
    private double _smoothedBytesPerSecond;
    private Timer? _speedTimer;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void StartSpeedTracking()
    {
        _speedBytesAccumulator = 0;
        _smoothedBytesPerSecond = 0;
        _lastSpeedTickMs = Environment.TickCount64;
        var initialTotal = Volatile.Read(ref _totalBytes);
        var initialDone = Volatile.Read(ref _downloadedBytes);
        ProgressPercent = initialTotal > 0 ? (double)initialDone / initialTotal * 100 : 0;
        DownloadSpeedText = "";
        BytesProgressText = initialTotal > 0 ? $"{FormatBytes(initialDone)} / {FormatBytes(initialTotal)}" : "";
        RemainingTimeText = "";
        _speedTimer?.Dispose();
        _speedTimer = new Timer(_ =>
        {
            try
            {
                var now = Environment.TickCount64; var elapsed = now - _lastSpeedTickMs;
                if (elapsed > 0)
                {
                    var speed = Interlocked.Exchange(ref _speedBytesAccumulator, 0) * 1000 / elapsed;
                    if (speed > 0)
                        _smoothedBytesPerSecond = _smoothedBytesPerSecond <= 0 ? speed : _smoothedBytesPerSecond * 0.7 + speed * 0.3;
                    var downloaded = Volatile.Read(ref _downloadedBytes);
                    var total = Volatile.Read(ref _totalBytes);
                    if (total > 0) ProgressPercent = (double)downloaded / total * 100;
                    var transferring = speed > 0 && total > 0 && !Runtime.ResourceWork.IsPaused;
                    DownloadSpeedText = transferring ? FormatSpeed(speed) : "";
                    BytesProgressText = total > 0 ? $"{FormatBytes(Math.Clamp(downloaded, 0, total))} / {FormatBytes(total)}" : "";
                    RemainingTimeText = transferring ? FormatRemainingTime(total - downloaded, _smoothedBytesPerSecond) : "";
                    _lastSpeedTickMs = now;
                }
            }
            catch { }
        }, null, 1000, 1000);
    }

    private void StopSpeedTracking()
    {
        _speedTimer?.Dispose();
        _speedTimer = null;
        DownloadSpeedText = "";
        RemainingTimeText = "";
    }

    private void ReportBytes(long n)
    {
        ReportReusedBytes(n);
        Interlocked.Add(ref _speedBytesAccumulator, n);
    }

    private void ReportReusedBytes(long n) => Interlocked.Add(ref _downloadedBytes, n);

    private void BeginOperation(GameInstallOperation operation, string gameBiz, string installPath)
    {
        _stopRequested = false;
        ReuseSummary = "";
        _totalBytes = 0;
        _downloadedBytes = 0;
        StopSpeedTracking();
        BytesProgressText = "";
        ProgressPercent = 0;
        Operation = operation;
        if (operation == GameInstallOperation.Verify)
            LastVerification = null;
        ActiveGameBiz = gameBiz;
        ActiveInstallPath = installPath;
        OnPropertyChanged(nameof(ActiveGameBiz));
        OnPropertyChanged(nameof(ActiveInstallPath));
    }

    private async Task<GameInstallLease> AcquireOperationLeaseAsync(
        GameInstallOperation operation, string gameBiz, string installPath, CancellationToken ct)
    {
        await _operationGate.WaitAsync(ct).ConfigureAwait(false);
        DownloadLimiter.Shared.BytesPerSecond = _session.Data.DownloadRateLimitBytesPerSecond;
        var biz = new GameBiz(gameBiz);
        var identity = new GameInstallIdentity(
            gameBiz,
            installPath,
            GameStateService.GetLocalVersion(installPath)?.ToString(),
            null,
            GameDownloadModeResolver.Parse(_session.Data.GetDownloadMode(gameBiz)),
            _session.Data.GetSelectedAudioLanguages(gameBiz),
            biz.Server,
            operation);
        try
        {
            var lease = await _coordinator.AcquireAsync(identity, ct).ConfigureAwait(false);
            _activeLease = lease;
            ActiveTaskId = lease.TaskId;
            OnPropertyChanged(nameof(ActiveTaskId));
            lease.AddDisposeCallback(() => _operationGate.Release());
            lease.SetController(async command =>
            {
                // A paused/failed controller remains queryable, but it must
                // never mutate a newer operation on this mutable service.
                if (!ReferenceEquals(_activeLease, lease))
                    return new GameInstallControlResult(false, "task_not_active");

                switch (command.Trim().ToLowerInvariant())
                {
                    case "pause":
                        Pause();
                        return new GameInstallControlResult(true);
                    case "stop":
                        Stop();
                        return new GameInstallControlResult(true);
                    case "continue":
                        if (!CanContinue)
                            return new GameInstallControlResult(false, "task_not_paused_or_failed");
                        _coordinator.DetachController(lease.TaskId);
                        _ = ContinueAsync(ct).ContinueWith(
                            task => Logger.Warn($"Install continuation failed: {task.Exception?.GetBaseException().Message}", "Install"),
                            CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted,
                            TaskScheduler.Default);
                        return new GameInstallControlResult(true);
                    default:
                        return new GameInstallControlResult(false, "unsupported_command");
                }
            });
            return lease;
        }
        catch
        {
            _operationGate.Release();
            throw;
        }
    }

    private static CoordinatedTaskState ToCoordinatedState(GameInstallState state) => state switch
    {
        GameInstallState.Preparing => CoordinatedTaskState.Preparing,
        GameInstallState.Downloading => CoordinatedTaskState.Downloading,
        GameInstallState.Extracting => CoordinatedTaskState.Extracting,
        GameInstallState.Verifying => CoordinatedTaskState.Verifying,
        GameInstallState.Paused => CoordinatedTaskState.Paused,
        GameInstallState.Stopped => CoordinatedTaskState.Cancelled,
        GameInstallState.Error => CoordinatedTaskState.Failed,
        GameInstallState.Finished => CoordinatedTaskState.Completed,
        _ => CoordinatedTaskState.Preparing,
    };

    private ResourceBlacklistOptions GetResourceBlacklistOptions(string installPath)
    {
        var path = _session.Data.ResourceBlacklistPath;
        var official = _activeGameConfig?.BlacklistDirectory;
        if (string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(official))
        {
            path = Path.IsPathRooted(official)
                ? official
                : Path.Combine(installPath, official);
            if (Directory.Exists(path))
            {
                try
                {
                    path = Directory.EnumerateFiles(path, "*blacklist*", SearchOption.TopDirectoryOnly)
                        .Concat(Directory.EnumerateFiles(path, "*.txt", SearchOption.TopDirectoryOnly))
                        .FirstOrDefault();
                }
                catch
                {
                    path = null;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(path))
            path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "resource_blacklist.txt");
        return new ResourceBlacklistOptions
        {
            Enabled = _session.Data.EnableResourceBlacklist || _activeGameConfig?.EnableResourceBlacklist == true,
            FilePath = path,
        };
    }

    private void ApplyResourceBlacklist(ChunkDownloadPlan plan)
    {
        var removed = ResourceBlacklistService.Apply(plan, GetResourceBlacklistOptions(plan.InstallPath));
        if (removed > 0)
            Logger.Info($"Resource blacklist skipped {removed} manifest files.", "Install");
    }

    // === Helpers ===

    public static List<string> GetExistingGameDrives(DataModel data)
    {
        var drives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in GameProfiles.All)
            foreach (var biz in profile.GetSupportedServers())
            {
                foreach (var path in GetKnownGamePathCandidates(data, profile, biz.Server))
                {
                    if (!IsUsableGameDirectory(profile, path)) continue;
                    var root = Path.GetPathRoot(path);
                    if (!string.IsNullOrEmpty(root)) drives.Add(root);
                }
            }
        return drives.ToList();
    }

    internal static IEnumerable<string> GetKnownGamePathCandidates(DataModel data, GameProfile profile, string server)
    {
        var gameBiz = $"{profile.Id}_{server}";
        return GetKnownGamePathCandidates(profile, server, new string?[]
        {
            data.GetExactGamePath(gameBiz),
            data.GetGamePath(gameBiz),
        });
    }

    internal static IReadOnlyList<string> GetKnownGamePathCandidates(
        GameProfile profile,
        string server,
        IEnumerable<string?> configuredPaths)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<string>();
        var candidates = configuredPaths.ToList();
        try
        {
            candidates.AddRange(GameSearchService.FindGames(profile, server, allowDifferentServer: true)
                .Select(x => x.Path));
        }
        catch { }

        // Multi-server hard-link installs are normally sibling directories.
        // Search only known parents so custom layouts are rediscovered without
        // an expensive or intrusive whole-drive scan.
        foreach (var seed in candidates.Where(x => !string.IsNullOrWhiteSpace(x)).ToList())
        {
            try
            {
                var parent = Directory.GetParent(Path.GetFullPath(seed!));
                if (parent?.Exists == true)
                    candidates.AddRange(parent.EnumerateDirectories().Select(x => x.FullName));
            }
            catch { }
        }

        foreach (var path in candidates)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string normalized;
            try { normalized = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { continue; }
            if (seen.Add(normalized) && IsUsableGameDirectory(profile, normalized))
                results.Add(normalized);
        }
        return results;
    }

    internal static bool IsUsableGameDirectory(GameProfile profile, string path)
    {
        if (!Directory.Exists(path)) return false;
        var configured = GameStateService.GetConfiguredExecutableName(path);
        return (!string.IsNullOrWhiteSpace(configured) && File.Exists(Path.Combine(path, configured)))
            || File.Exists(Path.Combine(path, profile.CnExeName))
            || File.Exists(Path.Combine(path, profile.GlobalExeName));
    }

    public static string GetDefaultInstallDir(DataModel data, string gameBiz)
    {
        var biz = new GameBiz(gameBiz);
        var folder = GameProfiles.FindById(biz.Game)?.GetSuggestedInstallFolder(biz) ?? "miHoYo Game";
        // Keep every server in a separate folder.  This is essential for
        // switching servers safely, while still allowing NTFS hard links to
        // share identical files between folders on the same drive.
        folder += $" ({biz.Server})";
        var drives = GetExistingGameDrives(data);
        if (drives.Count > 0) return Path.Combine(drives[0], "Program Files", "miHoYo Launcher", "games", folder);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), folder);
    }

    /// <summary>
    /// Verifies that an install target does not point at another server's
    /// client.  Server clients may share files through hard links, never by
    /// sharing their root directory.
    /// </summary>
    public static bool TryValidateInstallTarget(DataModel data, string gameBiz, string installPath, out string? error)
    {
        error = null;
        var otherPaths = new List<string?>();
        foreach (var profile in GameProfiles.All)
        {
            foreach (var other in profile.GetSupportedServers())
            {
                if (string.Equals(other.Value, gameBiz, StringComparison.OrdinalIgnoreCase))
                    continue;
                otherPaths.Add(data.GetExactGamePath(other.Value));
            }
        }

        if (!GameInstallPathPolicy.Validate(installPath, otherPaths, out error))
            return false;

        if (!GameInstallPathPolicy.TryNormalize(installPath, out var normalized, out error))
            return false;

        var targetBiz = new GameBiz(gameBiz);
        var (installedGame, detectedServer) = GameSearchService.ReadInstalledIdentity(normalized);
        if (installedGame != null && !string.Equals(installedGame, targetBiz.Game, StringComparison.OrdinalIgnoreCase))
        {
            error = "该目录包含其他游戏，请选择当前游戏的独立安装目录。";
            return false;
        }
        if (!targetBiz.MatchesInstalledServer(detectedServer))
        {
            error = $"该目录包含 {detectedServer} 服客户端，不能直接转换为 {targetBiz.Server} 服。请选择一个新的空目录。";
            return false;
        }

        return true;
    }


    public void Pause()
    {
        if (_useWorker) { _ = ControlWorkerAsync("pause"); return; }
        if (!CanPause) return;
        try { _cts?.Cancel(); } catch { }
    }

    /// <summary>Stops the current operation permanently; ContinueAsync will not resume it.</summary>
    public void Stop()
    {
        if (_useWorker) { _ = ControlWorkerAsync("stop"); return; }
        if (!IsTaskVisible) return;
        _stopRequested = true;
        if (CanContinue)
        {
            State = GameInstallState.Stopped;
            ErrorText = "";
            if (_operationGate.CurrentCount > 0) CleanupCancelledDownload();
            if (ActiveTaskId is Guid taskId) _coordinator.DetachController(taskId);
        }
        try { _cts?.Cancel(); } catch { }
    }

    private void CleanupCancelledDownload(bool ownsLease = false)
    {
        if (!_stopRequested || Operation is GameInstallOperation.Verify or GameInstallOperation.Uninstall) return;
        var errors = ownsLease ? CancelledDownloadCleanup.Clean(ActiveInstallPath) : _coordinator.CleanupCancelledFiles(ActiveInstallPath);
        StatusText = errors.Count == 0 ? "任务已取消，中间文件已清理" : "任务已取消，部分中间文件清理失败";
        ErrorText = string.Join(Environment.NewLine, errors);
        if (errors.Count > 0) Logger.Warn(ErrorText, "InstallCleanup");
    }

    /// <summary>
    /// Starts the most recently paused or failed operation again. Downloaded
    /// chunks and completed files are retained, so this is a true continuation
    /// for chunk downloads and pre-download caches.
    /// </summary>
    public Task ContinueAsync(CancellationToken ct = default)
    {
        if (!CanContinue || Operation == null || string.IsNullOrWhiteSpace(ActiveGameBiz) || string.IsNullOrWhiteSpace(ActiveInstallPath))
            return Task.CompletedTask;

        return Operation.Value switch
        {
            GameInstallOperation.Install => InstallGameAsync(ActiveGameBiz, ActiveInstallPath, ct),
            GameInstallOperation.Update => UpdateGameAsync(ActiveGameBiz, ActiveInstallPath, ct),
            GameInstallOperation.PreDownload => PreDownloadAsync(ActiveGameBiz, ActiveInstallPath, ct),
            GameInstallOperation.Verify => VerifyGameResourcesAsync(ActiveGameBiz, ActiveInstallPath, ct),
            GameInstallOperation.Repair => RepairGameAsync(ActiveGameBiz, ActiveInstallPath, ct),
            GameInstallOperation.Audio when !string.IsNullOrWhiteSpace(_activeAudioField)
                => DownloadAudioPackAsync(ActiveGameBiz, ActiveInstallPath, _activeAudioField, ct),
            _ => Task.CompletedTask,
        };
    }

    // ================================================
    //  Parallel runner (cancellation-safe)
    // ================================================

    private async Task RunParallelWithCancelAsync<T>(IList<T> items, CancellationToken ct, Func<T, CancellationToken, Task> action)
    {
        using var semaphore = new SemaphoreSlim(_maxParallelism, _maxParallelism);
        var errors = new ConcurrentQueue<Exception>();
        var tasks = items.Select(async item =>
        {
            if (ct.IsCancellationRequested) return;
            await semaphore.WaitAsync(CancellationToken.None);
            try { if (!ct.IsCancellationRequested) await action(item, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { Logger.Warn($"Task error: {ex.Message}", "Install"); errors.Enqueue(ex); }
            finally { semaphore.Release(); }
        }).ToArray();
        await Task.WhenAll(tasks);
        if (errors.TryPeek(out var firstError))
            throw new InvalidOperationException($"Parallel task failed: {firstError.Message}", firstError);
    }
}
