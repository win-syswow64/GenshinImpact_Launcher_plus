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
            _progressPercent = Math.Clamp(value, 0, 100);
            OnPropertyChanged();
            ProgressText = $"{_progressPercent:F0}%";
            _activeLease?.SetState(ToCoordinatedState(State), _statusText, _progressPercent);
        }
    }

    private string _progressText = "0%";
    public string ProgressText { get => _progressText; set { _progressText = value; OnPropertyChanged(); } }

    private string _downloadSpeedText = "";
    public string DownloadSpeedText { get => _downloadSpeedText; set { _downloadSpeedText = value; OnPropertyChanged(); } }

    private string _bytesProgressText = "";
    public string BytesProgressText { get => _bytesProgressText; set { _bytesProgressText = value; OnPropertyChanged(); } }

    private string _remainingTimeText = "";
    public string RemainingTimeText { get => _remainingTimeText; set { _remainingTimeText = value; OnPropertyChanged(); } }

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
        ProgressPercent = 0;
        DownloadSpeedText = "0 KB/s";
        BytesProgressText = $"{FormatBytes(Volatile.Read(ref _downloadedBytes))} / {FormatBytes(Volatile.Read(ref _totalBytes))}";
        RemainingTimeText = "--:--:--";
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
                    DownloadSpeedText = speed > 0 ? FormatSpeed(speed) : "0 KB/s";
                    BytesProgressText = $"{FormatBytes(downloaded)} / {FormatBytes(total)}";
                    RemainingTimeText = FormatRemainingTime(total - downloaded, _smoothedBytesPerSecond);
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
        DownloadSpeedText = "- KB/s";
        RemainingTimeText = "--:--:--";
    }

    private void ReportBytes(long n)
    {
        var downloaded = Interlocked.Add(ref _downloadedBytes, n);
        Interlocked.Add(ref _speedBytesAccumulator, n);
        var total = Volatile.Read(ref _totalBytes);
        if (total > 0)
            ProgressPercent = Math.Min(100, (double)downloaded / total * 100);
    }

    private void BeginOperation(GameInstallOperation operation, string gameBiz, string installPath)
    {
        _stopRequested = false;
        ReuseSummary = "";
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

    private void ApplyResourceBlacklist(ChunkDownloadPlan plan)
    {
        var path = _session.Data.ResourceBlacklistPath;
        var official = _activeGameConfig?.BlacklistDirectory;
        if (string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(official))
        {
            path = Path.IsPathRooted(official)
                ? official
                : Path.Combine(plan.InstallPath, official);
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
        var removed = ResourceBlacklistService.Apply(plan, new ResourceBlacklistOptions
        {
            Enabled = _session.Data.EnableResourceBlacklist || _activeGameConfig?.EnableResourceBlacklist == true,
            FilePath = path,
        });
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
        var game = biz.Game;
        var folder = game switch { "genshin" => "Genshin Impact", "starrail" => "Star Rail", "zzz" => "ZenlessZoneZero", "honkai3" => "Honkai Impact 3rd", _ => "miHoYo Game" };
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
        var detectedServer = GameSearchService.DetectServerFromConfig(normalized);
        if (!string.IsNullOrWhiteSpace(detectedServer) &&
            !AreServersCompatible(targetBiz.Server, detectedServer))
        {
            error = $"该目录包含 {detectedServer} 服客户端，不能直接转换为 {targetBiz.Server} 服。请选择一个新的空目录。";
            return false;
        }

        return true;
    }

    private static bool AreServersCompatible(string requested, string detected)
        => string.Equals(requested, detected, StringComparison.OrdinalIgnoreCase)
           || (requested is "global" or "os" or "jp" or "kr" or "asia"
               && detected is "global" or "os" or "jp" or "kr" or "asia");

    // ================================================
    //  Install
    // ================================================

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
            var preferredMode = await ResolvePreferredDownloadModeAsync(gameBiz, token);
            if (preferredMode == GameDownloadMode.CompressedPackage &&
                await InstallViaPackageModeAsync(gameBiz, installPath, token))
            {
                return;
            }
            if (preferredMode == GameDownloadMode.SingleFile &&
                await InstallViaSingleFileModeAsync(gameBiz, installPath, false, token))
            {
                return;
            }
            string? hardLinkPath = FindHardLinkSource(gameBiz, installPath);
            var hardLinkAudioFields = GetAudioManifestFields(gameBiz, hardLinkPath);
            if (hardLinkAudioFields.Count > 0)
                Logger.Info($"Audio manifests selected for hard-link: {string.Join(", ", hardLinkAudioFields)}", "Install");
            else if (hardLinkPath != null)
                Logger.Info("Audio manifests selected for hard-link: all (audio directory scan found none)", "Install");

            // 1. Branch info
            var branch = await HoYoPlayApiService.GetGameBranchAsync(gameBiz, token);
            if (branch?.Main == null) { State = GameInstallState.Error; ErrorText = "无法获取版本信息"; return; }
            _activeLease?.SetVersions(GameStateService.GetLocalVersion(installPath)?.ToString(), branch.Main.Tag);

            // 2. Resolve chunk plan (this downloads + parses manifest, ~20s)
            var plan = await HoYoPlayApiService.ResolveChunkDownloadPlanAsync(gameBiz, branch.Main, installPath, "",
                status => { StatusText = status; Logger.Debug(status, "Install"); }, token,
                includeAudioManifests: hardLinkAudioFields.Count > 0,
                audioManifestFields: hardLinkAudioFields.Count > 0 ? hardLinkAudioFields : null);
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
            if (hardLinkPath != null)
            {
                State = GameInstallState.Verifying;
                hardLinked = await HardLinkFilesAsync(plan, hardLinkPath, token);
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
            var deferredAudioFiles = remainingFiles.Where(f => HoYoPlayApiService.IsAudioManifest(f.ManifestField)).ToList();
            if (deferredAudioFiles.Count > 0)
            {
                long deferredBytes = deferredAudioFiles.Sum(f => f.Chunks.Sum(c => c.CompressedSize));
                Logger.Info($"Deferred audio files after hard-link: {deferredAudioFiles.Count} files, {FormatBytes(deferredBytes)}", "Install");
            }

            var toDownload = remainingFiles.Where(f => !HoYoPlayApiService.IsAudioManifest(f.ManifestField)).ToList();
            InstallSpaceService.EnsureEnough(InstallSpaceService.EstimateChunkRemainder(plan));
            long remainingBytes = toDownload.Sum(f => f.Chunks.Sum(c => c.CompressedSize));
            int skippedCount = localMatched + hardLinked;

            if (toDownload.Count == 0)
            {
                State = GameInstallState.Verifying; StatusText = "正在写入配置...";
                var sdkVersion = await DownloadGameChannelSdkAsync(gameBiz, installPath, token);
                await CleanupObsoleteResourcesAsync(plan, null, token);
                SetGameConfigIni(gameBiz, installPath, plan.Version, sdkVersion);
                State = GameInstallState.Finished;
                StatusText = deferredAudioFiles.Count > 0 ? "安装完成，部分语音包可在设置中补装" : "安装完成";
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
            SetGameConfigIni(gameBiz, installPath, plan.Version, finalSdkVersion);
            CleanupTempFiles(installPath);
            State = GameInstallState.Finished;
            StatusText = deferredAudioFiles.Count > 0 ? "安装完成，部分语音包可在设置中补装" : "安装完成";
            ProgressPercent = 100;
            Logger.Info($"Install: local={localMatched} hardlink={hardLinked} downloaded={dlDone} total={plan.TotalFiles}", "Install");
        }
        catch (OperationCanceledException) { State = _stopRequested ? GameInstallState.Stopped : GameInstallState.Paused; StatusText = _stopRequested ? "已停止" : "已暂停"; StopSpeedTracking(); }
        catch (Exception ex) { Logger.Error($"Install failed: {ex}", "Install"); State = GameInstallState.Error; ErrorText = ex.Message; StopSpeedTracking(); }
        finally { CleanupCancelledDownload(ownsLease: true); }
    }

    // ================================================
    //  Update
    // ================================================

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
            var preferredMode = await ResolvePreferredDownloadModeAsync(gameBiz, token);
            if (preferredMode == GameDownloadMode.CompressedPackage &&
                await InstallViaPackageModeAsync(gameBiz, installPath, token))
            {
                return;
            }
            if (preferredMode == GameDownloadMode.SingleFile &&
                await InstallViaSingleFileModeAsync(gameBiz, installPath, false, token))
            {
                return;
            }
            var localVersion = await GameStateService.GetLocalVersionAsync(gameBiz, installPath, token);
            var branch = await HoYoPlayApiService.GetGameBranchAsync(gameBiz, token);
            if (branch?.Main == null) { State = GameInstallState.Error; ErrorText = "无法获取版本信息"; return; }

            var plan = await HoYoPlayApiService.ResolveChunkDownloadPlanAsync(gameBiz, branch.Main, installPath, localVersion?.ToString() ?? "",
                status => { StatusText = status; Logger.Debug(status, "Update"); }, token,
                includeAudioManifests: GetAudioManifestFields(gameBiz, installPath).Count > 0,
                audioManifestFields: GetAudioManifestFields(gameBiz, installPath));
            if (plan == null || plan.Files.Count == 0)
                throw new IOException("无法获取更新清单，请稍后重试。");
            _activeLease?.SetVersions(localVersion?.ToString(), plan.Version);
            ApplyResourceBlacklist(plan);
            InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(
                installPath, plan.TotalBytes, plan.TotalUncompressedBytes));

            StatusText = $"已解析 {plan.TotalFiles} 个文件";
            await Task.Yield(); // let UI repaint
            int localMatched = await MarkLocalFilesAsync(plan, installPath, token);
            Logger.Info($"Update: {localMatched}/{plan.TotalFiles} files unchanged", "Install");
            await ReuseInstalledServersAsync(plan, token);
            var patches = await RunPatchesAsync(branch.Main, localVersion?.ToString() ?? "", plan, false, token);
            StatusText = $"本地文件匹配: {localMatched}/{plan.TotalFiles}";
            await Task.Yield();

            var toDownload = plan.Files.Where(f => !f.IsFinished).ToList();
            long remainingBytes = toDownload.Sum(f => f.Chunks.Sum(c => c.CompressedSize));

            if (toDownload.Count == 0)
            {
                var sdkVersion = await DownloadGameChannelSdkAsync(gameBiz, installPath, token);
                await CleanupObsoleteResourcesAsync(plan, patches.Deletes, token);
                SetGameConfigIni(gameBiz, installPath, plan.Version, sdkVersion);
                CleanupTempFiles(installPath);
                State = GameInstallState.Finished;
                StatusText = "已是最新";
                ProgressPercent = 100;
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
            await CleanupObsoleteResourcesAsync(plan, patches.Deletes, token);
            SetGameConfigIni(gameBiz, installPath, plan.Version, finalSdkVersion);
            CleanupTempFiles(installPath);
            State = GameInstallState.Finished; StatusText = "更新完成"; ProgressPercent = 100;
        }
        catch (OperationCanceledException) { State = _stopRequested ? GameInstallState.Stopped : GameInstallState.Paused; StatusText = _stopRequested ? "已停止" : "已暂停"; StopSpeedTracking(); }
        catch (Exception ex) { Logger.Error($"Update failed: {ex}", "Install"); State = GameInstallState.Error; ErrorText = ex.Message; StopSpeedTracking(); }
        finally { CleanupCancelledDownload(ownsLease: true); }
    }

    // ================================================
    //  PreDownload
    // ================================================

    public async Task PreDownloadAsync(string gameBiz, string installPath, CancellationToken ct = default)
    {
        if (_useWorker) { await RunWorkerAsync(GameInstallOperation.PreDownload, gameBiz, installPath, null, ct); return; }
        using var taskLease = await AcquireOperationLeaseAsync(GameInstallOperation.PreDownload, gameBiz, installPath, ct);
        BeginOperation(GameInstallOperation.PreDownload, gameBiz, installPath);
        _cts?.Dispose();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _cts.Token;
        State = GameInstallState.Downloading;
        StatusText = "正在获取预下载信息...";
        ErrorText = "";

        try
        {
            var preferredMode = await ResolvePreferredDownloadModeAsync(gameBiz, token);
            if (preferredMode is GameDownloadMode.CompressedPackage or GameDownloadMode.SingleFile)
            {
                if (preferredMode == GameDownloadMode.SingleFile &&
                    await InstallViaSingleFileModeAsync(gameBiz, installPath, true, token))
                    return;
                if (preferredMode == GameDownloadMode.CompressedPackage)
                {
                    if (await PreDownloadViaPackageModeAsync(gameBiz, installPath, token))
                        return;
                }
            }
            var branch = await HoYoPlayApiService.GetGameBranchAsync(gameBiz, token);
            if (branch?.PreDownload == null) { State = GameInstallState.Error; ErrorText = "无可预下载内容"; return; }

            var localVersion = await GameStateService.GetLocalVersionAsync(gameBiz, installPath, token);
            var audioManifestFields = GetAudioManifestFields(gameBiz, installPath);
            var plan = await HoYoPlayApiService.ResolveChunkDownloadPlanAsync(gameBiz, branch.PreDownload, installPath, localVersion?.ToString() ?? "",
                status => { StatusText = status; Logger.Debug(status, "PreDownload"); }, token,
                includeAudioManifests: audioManifestFields.Count > 0,
                audioManifestFields: audioManifestFields.Count > 0 ? audioManifestFields : null);
            if (plan == null || plan.Files.Count == 0) throw new IOException("无法获取预下载清单，请稍后重试。");
            _activeLease?.SetVersions(localVersion?.ToString(), plan.Version);
            ApplyResourceBlacklist(plan);

            var patches = await RunPatchesAsync(branch.PreDownload, localVersion?.ToString() ?? "", plan, true, token);
            var chunks = await BuildPredownloadChunkListAsync(plan, installPath, patches.CachedFiles, token);
            var toDownload = chunks.Where(x => !IsChunkCacheReady(x.Chunk, x.CachePath)).ToList();
            long remainingBytes = toDownload.Sum(x => x.Chunk.CompressedSize);
            InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(
                installPath, remainingBytes, 0, cacheBytes: remainingBytes, predownloadOnly: true));

            if (toDownload.Count == 0)
            {
                MarkPredownload(gameBiz, installPath, localVersion?.ToString(), branch.PreDownload.Tag,
                    plan, chunks, patches, _session.Data.GetSelectedAudioLanguages(gameBiz));
                State = GameInstallState.Finished;
                StatusText = "预下载完成";
                ProgressPercent = 100;
                return;
            }

            _totalBytes = remainingBytes; _downloadedBytes = 0;
            StartSpeedTracking();
            StatusText = $"预下载中 ({toDownload.Count} 个分片, {FormatBytes(remainingBytes)})...";

            int dlDone = 0;
            await RunParallelWithCancelAsync(toDownload, token, async (file, ct2) =>
            {
                var httpClient = _httpClients[Environment.CurrentManagedThreadId % _httpClients.Length];
                await DownloadChunkCacheAsync(httpClient, file.Chunk, file.CachePath, ct2);
                Interlocked.Increment(ref dlDone);
            });

            if (token.IsCancellationRequested) { State = _stopRequested ? GameInstallState.Stopped : GameInstallState.Paused; StatusText = _stopRequested ? "已停止" : "已暂停"; StopSpeedTracking(); return; }

            MarkPredownload(gameBiz, installPath, localVersion?.ToString(), branch.PreDownload.Tag,
                plan, chunks, patches, _session.Data.GetSelectedAudioLanguages(gameBiz));
            StopSpeedTracking();
            State = GameInstallState.Finished; StatusText = "预下载完成"; ProgressPercent = 100;
        }
        catch (OperationCanceledException) { State = _stopRequested ? GameInstallState.Stopped : GameInstallState.Paused; StatusText = _stopRequested ? "已停止" : "已暂停"; StopSpeedTracking(); }
        catch (Exception ex) { Logger.Error($"Predownload failed: {ex}", "Install"); State = GameInstallState.Error; ErrorText = ex.Message; StopSpeedTracking(); }
        finally { CleanupCancelledDownload(ownsLease: true); }
    }

    // ================================================
    //  Verify / Repair
    // ================================================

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
            var plan = await HoYoPlayApiService.ResolveChunkDownloadPlanAsync(gameBiz, branch.Main, installPath,
                localVersion?.ToString() ?? "",
                status => { StatusText = status; Logger.Debug(status, "Verify"); }, token,
                includeAudioManifests: audioManifestFields.Count > 0,
                audioManifestFields: audioManifestFields.Count > 0 ? audioManifestFields : null);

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
            var plan = await HoYoPlayApiService.ResolveChunkDownloadPlanAsync(gameBiz, branch.Main, installPath,
                localVersion?.ToString() ?? "",
                status => { StatusText = status; Logger.Debug(status, "Repair"); }, token,
                includeAudioManifests: audioManifestFields.Count > 0,
                audioManifestFields: audioManifestFields.Count > 0 ? audioManifestFields : null);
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

    // ================================================
    //  Local file matching
    // ================================================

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
                ct.ThrowIfCancellationRequested();
                var localPath = ResolveSafeChildPath(installPath, file.RelativePath);
                if (localPath != null && (string.IsNullOrWhiteSpace(file.MD5) || VerifyFileMD5(localPath, file.MD5)))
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
                ct.ThrowIfCancellationRequested();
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
                else if (!string.IsNullOrWhiteSpace(file.MD5) && !VerifyFileMD5(localPath, file.MD5))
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
                if (!VerifyFileMD5(localPath, file.MD5))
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

    /// <summary>
    /// Try to hard-link files from another game installation. Every candidate
    /// that has a manifest checksum is verified before it is linked; equal
    /// version strings and file sizes are not proof of identical cross-server
    /// content.
    /// </summary>
    private Task<int> HardLinkFilesAsync(ChunkDownloadPlan plan, string hardLinkSourcePath, CancellationToken ct)
        => ReuseInstalledServersAsync(plan, ct);

    private async Task<int> ReuseInstalledServersAsync(ChunkDownloadPlan plan, CancellationToken ct)
    {
        if (!_session.Data.EnableHardLinkReuse)
        {
            ReuseSummary = "";
            return 0;
        }
        State = GameInstallState.Verifying;
        var result = await CrossServerReuseService.ReuseAsync(plan,
            FindHardLinkSources(plan.GameBiz, plan.InstallPath), text => StatusText = text, ct);
        Logger.Info($"Cross-server reuse: {result.LinkedFiles} links, saved {FormatBytes(result.SavedDownloadBytes)}", "Install");
        ReuseSummary = result.LinkedFiles == 0 ? "" : $"跨服复用 {result.LinkedFiles} 个文件，减少下载 {FormatBytes(result.SavedDownloadBytes)}";
        StatusText = ReuseSummary;
        ProgressPercent = 0;
        return result.LinkedFiles;
    }

    private List<string> FindHardLinkSources(string gameBiz, string installPath)
    {
        var profile = GameProfiles.FindById(new GameBiz(gameBiz).Game);
        if (profile == null) return new List<string>();
        var root = Path.GetPathRoot(Path.GetFullPath(installPath));
        return profile.GetSupportedServers()
            .Where(biz => !string.Equals(biz.Value, gameBiz, StringComparison.OrdinalIgnoreCase))
            .SelectMany(biz => GetKnownGamePathCandidates(_session.Data, profile, biz.Server))
            .Where(path => IsUsableGameDirectory(profile, path))
            .Where(path => string.Equals(Path.GetPathRoot(Path.GetFullPath(path)), root, StringComparison.OrdinalIgnoreCase))
            .Where(path => !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(installPath)), StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(GameStateService.GetLocalVersion).ToList();
    }


    private static bool VerifyFileMD5(string path, string expectedMD5)
    {
        try
        {
            using var md5 = MD5.Create();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, MD5_BUFFER_SIZE, FileOptions.SequentialScan);
            var buffer = new byte[MD5_BUFFER_SIZE];
            int read;
            while ((read = fs.Read(buffer)) > 0)
                md5.TransformBlock(buffer, 0, read, null, 0);
            md5.TransformFinalBlock(buffer, 0, 0);
            if (md5.Hash == null) return false;
            return string.Equals(Convert.ToHexString(md5.Hash), expectedMD5, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // ================================================
    //  Chunk download with retry
    // ================================================

    internal async Task DownloadChunksToFileAsync(HttpClient httpClient, ChunkDownloadFile file, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(file.FullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (File.Exists(file.FullPath) &&
            new FileInfo(file.FullPath).Length == file.Size &&
            (string.IsNullOrWhiteSpace(file.MD5) || VerifyFileMD5(file.FullPath, file.MD5)))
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
                    int read;
                    while ((read = await decompressor.ReadAsync(buffer, ct)) > 0)
                    {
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
            if (!string.IsNullOrEmpty(file.MD5) && !VerifyFileMD5(tmpPath, file.MD5))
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
        return ResolveSafeChildPath(chunkDir, chunkId);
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
                (!string.IsNullOrWhiteSpace(chunk.CompressedMD5) && !VerifyFileMD5(cachePath, chunk.CompressedMD5)))
            {
                TryDeleteFile(cachePath);
                return false;
            }

            await using var cache = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var decompressor = new DecompressionStream(cache);
            await decompressor.CopyToAsync(destination, ct);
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
        IReadOnlySet<string>? patchCachedFiles, CancellationToken ct)
    {
        var result = new Dictionary<string, PredownloadChunkItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in plan.Files.Where(file => patchCachedFiles?.Contains(file.RelativePath) != true))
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

    private static bool IsChunkCacheReady(ChunkInfo chunk, string cachePath)
    {
        if (!File.Exists(cachePath) || new FileInfo(cachePath).Length != chunk.CompressedSize)
            return false;
        return string.IsNullOrWhiteSpace(chunk.CompressedMD5) || VerifyFileMD5(cachePath, chunk.CompressedMD5);
    }

    private async Task DownloadChunkCacheAsync(HttpClient httpClient, ChunkInfo chunk, string cachePath, CancellationToken ct)
    {
        if (IsChunkCacheReady(chunk, cachePath))
            return;

        await ResumableDownloadService.DownloadAsync(
            httpClient,
            chunk.Url,
            cachePath,
            chunk.CompressedSize,
            chunk.CompressedMD5,
            ct,
            ReportBytes,
            DownloadLimiter.Shared);
    }

    // ================================================
    //  Package fallback
    // ================================================

    private async Task<GameDownloadMode> ResolvePreferredDownloadModeAsync(string gameBiz, CancellationToken ct)
    {
        var preference = GameDownloadModeResolver.Parse(_session.Data.GetDownloadMode(gameBiz));
        var config = await HoYoPlayApiService.GetGameConfigAsync(gameBiz, ct);
        _activeGameConfig = config;
        if (preference != GameDownloadMode.Auto)
            return preference;

        var official = GameDownloadModeResolver.Parse(config?.DefaultDownloadMode);
        return official == GameDownloadMode.Auto ? GameDownloadMode.Chunk : official;
    }

    internal sealed record PackageResourceSelection(
        GamePackageResourceInfo Resource,
        string? SourceVersion,
        string TargetVersion);

    internal static PackageResourceSelection? SelectPackageResource(
        GamePackageInfo release, bool predownload, string? localVersion)
    {
        var version = predownload ? release.PreDownload : release.Main;
        var targetVersion = version?.Major?.Version;
        if (version == null || version.Major == null || string.IsNullOrWhiteSpace(targetVersion)) return null;
        if (!string.IsNullOrWhiteSpace(localVersion))
        {
            var patch = version.Patches?.FirstOrDefault(x =>
                string.Equals(x.Version, localVersion, StringComparison.OrdinalIgnoreCase));
            if (patch != null)
                return new PackageResourceSelection(patch, localVersion, targetVersion);
        }
        return new PackageResourceSelection(version.Major, null, targetVersion);
    }

    private static string GetPackageFileName(GamePackageFileInfo package)
    {
        if (!Uri.TryCreate(package.Url, UriKind.Absolute, out var uri))
            throw new IOException("安装包地址无效。");
        var name = Path.GetFileName(uri.AbsolutePath);
        return string.IsNullOrWhiteSpace(name) ? "game_package.zip" : name;
    }

    private List<GamePackageFileInfo> GetPackageFiles(string gameBiz, GamePackageResourceInfo resource)
        => (resource.GamePackages ?? new List<GamePackageFileInfo>())
            .Concat((resource.AudioPackages ?? new List<GamePackageFileInfo>())
                .Where(x => ShouldDownloadAudioPackage(gameBiz, x.Language)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Url) && x.Size >= 0)
            .ToList();

    private async Task<bool> InstallViaSingleFileModeAsync(
        string gameBiz, string installPath, bool predownload, CancellationToken ct)
    {
        var release = await HoYoPlayApiService.GetGamePackageAsync(gameBiz, ct);
        if (release == null) return false;
        var localVersion = GameStateService.GetLocalVersion(installPath)?.ToString();
        var resource = SelectPackageResource(release, predownload, localVersion);
        if (resource == null || string.IsNullOrWhiteSpace(resource.Resource.ResListUrl)) return false;
        _activeLease?.SetVersions(localVersion, resource.TargetVersion);

        var languages = _session.Data.GetSelectedAudioLanguages(gameBiz);
        var resources = await HoYoPlayApiService.GetSingleFileResourcesAsync(gameBiz, resource.Resource, languages, ct);
        resources = resources
            .Where(x => !string.IsNullOrWhiteSpace(x.RemoteName) && x.FileSize >= 0)
            .ToList();
        if (resources.Count == 0) return false;

        var totalBytes = resources.Sum(x => x.FileSize);
        var hardLinkPath = predownload ? null : FindHardLinkSource(gameBiz, installPath);
        var reused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!predownload)
        {
            State = GameInstallState.Verifying;
            StatusText = "正在验证本地文件和硬链接复用…";
            foreach (var item in resources)
            {
                ct.ThrowIfCancellationRequested();
                var target = HoYoPlayApiService.ResolveSafeChildPath(installPath, item.RemoteName);
                if (target == null) throw new IOException("资源清单包含无效路径。");
                bool matched = await FileHashing.MatchesAsync(target, item.FileSize, item.MD5, ct);
                if (!matched && hardLinkPath != null)
                {
                    var source = HoYoPlayApiService.ResolveSafeChildPath(hardLinkPath, item.RemoteName);
                    matched = source != null && await FileHashing.MatchesAsync(source, item.FileSize, item.MD5, ct)
                        && TryCreateHardLink(target, source);
                }
                if (matched) reused.Add(item.RemoteName);
            }
        }
        long additionalBytes = resources.Where(x => !reused.Contains(x.RemoteName)).Sum(x => x.FileSize);
        InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(
            installPath,
            additionalBytes,
            predownload ? 0 : additionalBytes,
            cacheBytes: predownload ? additionalBytes : 0,
            predownloadOnly: predownload));

        State = GameInstallState.Downloading;
        StatusText = predownload ? "正在准备单文件预下载..." : "正在下载单文件资源...";
        _totalBytes = totalBytes;
        _downloadedBytes = 0;
        StartSpeedTracking();
        var cacheRoot = Path.Combine(installPath, ".glp-singlefile-cache");
        Directory.CreateDirectory(cacheRoot);
        var entries = new List<PredownloadCacheEntry>();
        try
        {
            foreach (var item in resources)
            {
                ct.ThrowIfCancellationRequested();
                var target = HoYoPlayApiService.ResolveSafeChildPath(installPath, item.RemoteName);
                var cachePath = HoYoPlayApiService.ResolveSafeChildPath(cacheRoot, item.RemoteName);
                if (target == null || cachePath == null)
                    throw new IOException($"资源清单包含无效路径：{item.RemoteName}");
                if (reused.Contains(item.RemoteName)) { ReportBytes(item.FileSize); continue; }

                if (predownload)
                {
                    if (await FileHashing.MatchesAsync(cachePath, item.FileSize, item.MD5, ct))
                        ReportBytes(item.FileSize);
                    else
                        await DownloadFileSimpleAsync(_httpClients[0], resource.Resource.ResListUrl.TrimEnd('/') + "/" + item.RemoteName,
                            cachePath, item.FileSize, item.MD5, ct);
                    entries.Add(new PredownloadCacheEntry
                    {
                        RelativePath = Path.GetRelativePath(installPath, cachePath).Replace(Path.DirectorySeparatorChar, '/'),
                        Size = item.FileSize,
                        MD5 = item.MD5,
                    });
                    continue;
                }

                if (await FileHashing.MatchesAsync(target, item.FileSize, item.MD5, ct))
                {
                    ReportBytes(item.FileSize);
                    continue;
                }

                var linked = false;
                if (hardLinkPath != null)
                {
                    var source = HoYoPlayApiService.ResolveSafeChildPath(hardLinkPath, item.RemoteName);
                    if (source != null && await FileHashing.MatchesAsync(source, item.FileSize, item.MD5, ct))
                        linked = TryCreateHardLink(target, source);
                }
                if (linked)
                {
                    ReportBytes(item.FileSize);
                    continue;
                }

                if (await FileHashing.MatchesAsync(cachePath, item.FileSize, item.MD5, ct))
                    ReportBytes(item.FileSize);
                else
                        await DownloadFileSimpleAsync(_httpClients[0], resource.Resource.ResListUrl.TrimEnd('/') + "/" + item.RemoteName,
                            cachePath, item.FileSize, item.MD5, ct);

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(cachePath, target, true);
            }

            if (predownload)
            {
                PredownloadMarkerService.Commit(new PredownloadMarker
                {
                    GameBiz = gameBiz,
                    InstallPath = GameInstallCoordinator.NormalizePath(installPath),
                    LocalVersion = localVersion ?? "",
                    TargetVersion = resource.TargetVersion,
                    Mode = GameDownloadMode.SingleFile,
                    Languages = languages.ToList(),
                    Entries = entries,
                });
                State = GameInstallState.Finished;
                StatusText = "预下载完成";
            }
            else
            {
                var sdkVersion = await DownloadGameChannelSdkAsync(gameBiz, installPath, ct);
                SetGameConfigIni(gameBiz, installPath, resource.TargetVersion, sdkVersion);
                PredownloadMarkerService.Clear(installPath);
                try { if (Directory.Exists(cacheRoot)) Directory.Delete(cacheRoot, true); } catch { }
                State = GameInstallState.Finished;
                StatusText = Operation == GameInstallOperation.Update ? "更新完成" : "安装完成";
            }
            ProgressPercent = 100;
            return true;
        }
        finally { StopSpeedTracking(); }
    }

    private async Task<bool> PreDownloadViaPackageModeAsync(string gameBiz, string installPath, CancellationToken ct)
    {
        var release = await HoYoPlayApiService.GetGamePackageAsync(gameBiz, ct);
        var localVersion = GameStateService.GetLocalVersion(installPath)?.ToString();
        var selection = release == null ? null : SelectPackageResource(release, true, localVersion);
        if (selection == null) return false;
        _activeLease?.SetVersions(localVersion, selection.TargetVersion);
        var packages = GetPackageFiles(gameBiz, selection.Resource);
        if (packages.Count == 0) return false;
        InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(
            installPath, packages.Sum(x => x.Size), 0, cacheBytes: packages.Sum(x => x.Size), predownloadOnly: true));

        var cacheDir = Path.Combine(installPath, ".glp-package-cache");
        Directory.CreateDirectory(cacheDir);
        State = GameInstallState.Downloading;
        _totalBytes = packages.Sum(x => Math.Max(0, x.Size));
        _downloadedBytes = 0;
        StartSpeedTracking();
        try
        {
            var entries = new List<PredownloadCacheEntry>();
            foreach (var package in packages)
            {
                ct.ThrowIfCancellationRequested();
                var path = Path.Combine(cacheDir, GetPackageFileName(package));
                await DownloadFileSimpleAsync(_httpClients[0], package.Url, path, package.Size, package.MD5, ct);
                entries.Add(new PredownloadCacheEntry
                {
                    RelativePath = Path.GetRelativePath(installPath, path).Replace(Path.DirectorySeparatorChar, '/'),
                    Size = package.Size,
                    MD5 = package.MD5,
                });
            }
            PredownloadMarkerService.Commit(new PredownloadMarker
            {
                GameBiz = gameBiz,
                InstallPath = GameInstallCoordinator.NormalizePath(installPath),
                LocalVersion = localVersion ?? "",
                TargetVersion = selection.TargetVersion,
                Mode = GameDownloadMode.CompressedPackage,
                Languages = _session.Data.GetSelectedAudioLanguages(gameBiz).ToList(),
                Entries = entries,
            });
            State = GameInstallState.Finished;
            StatusText = "预下载完成";
            ProgressPercent = 100;
            return true;
        }
        finally { StopSpeedTracking(); }
    }

    private async Task<bool> InstallViaPackageModeAsync(string gameBiz, string installPath, CancellationToken ct)
    {
        var release = await HoYoPlayApiService.GetGamePackageAsync(gameBiz, ct);
        var localVersion = GameStateService.GetLocalVersion(installPath)?.ToString();
        var selection = release == null ? null : SelectPackageResource(release, false, localVersion);
        var packages = selection == null ? new List<GamePackageFileInfo>() : GetPackageFiles(gameBiz, selection.Resource);
        if (packages.Count == 0 || selection == null) return false;
        _activeLease?.SetVersions(localVersion, selection.TargetVersion);
        string? hlPath = FindHardLinkSource(gameBiz, installPath);
        var cacheDir = Path.Combine(installPath, ".glp-package-cache");
        Directory.CreateDirectory(cacheDir);
        var cachedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        State = GameInstallState.Verifying;
        StatusText = "正在验证安装包缓存和硬链接复用…";
        foreach (var pkg in packages)
        {
            ct.ThrowIfCancellationRequested();
            var name = GetPackageFileName(pkg);
            var target = Path.Combine(cacheDir, name);
            bool matched = await SophonPatchService.MatchesAsync(target, pkg.Size, pkg.MD5, ct);
            if (!matched && hlPath != null)
                foreach (var source in new[] { Path.Combine(hlPath, name), Path.Combine(hlPath, ".glp-package-cache", name) })
                    if (await SophonPatchService.MatchesAsync(source, pkg.Size, pkg.MD5, ct) && TryCreateHardLink(target, source))
                    { matched = true; break; }
            if (matched) cachedPackages.Add(name);
        }
        InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(
            installPath, packages.Where(x => !cachedPackages.Contains(GetPackageFileName(x))).Sum(x => x.Size),
            packages.Sum(x => Math.Max(0, x.DecompressedSize))));
        State = GameInstallState.Downloading;
        _totalBytes = packages.Sum(p => p.Size); _downloadedBytes = 0;
        StartSpeedTracking();
        try
        {
            foreach (var pkg in packages)
            {
                ct.ThrowIfCancellationRequested();
                var fn = GetPackageFileName(pkg);
                var dp = Path.Combine(cacheDir, fn);
                if (cachedPackages.Contains(fn))
                { _downloadedBytes += pkg.Size; ProgressPercent = (double)_downloadedBytes / _totalBytes * 100; continue; }
                if (hlPath != null)
                {
                    var hl = Path.Combine(hlPath, fn);
                    if (await SophonPatchService.MatchesAsync(hl, pkg.Size, pkg.MD5, ct) && TryCreateHardLink(dp, hl))
                    { _downloadedBytes += pkg.Size; ProgressPercent = (double)_downloadedBytes / _totalBytes * 100; continue; }
                }
                if (await SophonPatchService.MatchesAsync(dp, pkg.Size, pkg.MD5, ct))
                { _downloadedBytes += pkg.Size; ProgressPercent = (double)_downloadedBytes / _totalBytes * 100; continue; }

                await DownloadFileSimpleAsync(_httpClients[0], pkg.Url, dp, pkg.Size, pkg.MD5, ct);
                ProgressPercent = (double)_downloadedBytes / _totalBytes * 100;
            }

            State = GameInstallState.Extracting; StatusText = "正在解压...";
            var archives = packages.Select(pkg => Path.Combine(cacheDir, GetPackageFileName(pkg)));
            await ArchiveInstallService.ExtractAsync(archives, installPath, ct);
            var sdkVersion = await DownloadGameChannelSdkAsync(gameBiz, installPath, ct);
            SetGameConfigIni(gameBiz, installPath, selection.TargetVersion, sdkVersion);
            PredownloadMarkerService.Clear(installPath);
            CleanupTempFiles(installPath);
            try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, true); } catch { }
            State = GameInstallState.Finished;
            StatusText = Operation == GameInstallOperation.Update ? "更新完成" : "安装完成";
            ProgressPercent = 100;
            return true;
        }
        finally { StopSpeedTracking(); }
    }

    private bool ShouldDownloadAudioPackage(string gameBiz, string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return false;
        var field = NormalizeAudioManifestField(language);
        return field != null && GetAudioManifestFields(gameBiz, null).Contains(field);
    }

    private async Task DownloadFileSimpleAsync(HttpClient hc, string url, string dest, long expected, string? md5, CancellationToken ct)
    {
        await ResumableDownloadService.DownloadAsync(
            hc, url, dest, expected, md5, ct, ReportBytes, DownloadLimiter.Shared);
    }

    private async Task<string?> DownloadGameChannelSdkAsync(string gameBiz, string installPath, CancellationToken ct)
    {
        try
        {
            var channelSdk = await HoYoPlayApiService.GetGameChannelSDKAsync(gameBiz, ct);
            if (channelSdk?.ChannelSDKPackage?.Url == null)
            {
                await DownloadWpfPackageAsync(gameBiz, installPath, ct);
                return null;
            }

            if (string.Equals(ReadConfigValue(installPath, "sdk_version"), channelSdk.Version, StringComparison.OrdinalIgnoreCase))
            {
                await DownloadWpfPackageAsync(gameBiz, installPath, ct);
                return channelSdk.Version;
            }

            StatusText = "正在下载渠道 SDK...";
            var fileName = Path.GetFileName(new Uri(channelSdk.ChannelSDKPackage.Url).AbsolutePath);
            if (string.IsNullOrWhiteSpace(fileName))
                fileName = "channel_sdk_pkg.zip";
            var packagePath = Path.Combine(installPath, fileName);

            await DownloadFileSimpleAsync(_httpClients[0], channelSdk.ChannelSDKPackage.Url, packagePath,
                channelSdk.ChannelSDKPackage.Size, channelSdk.ChannelSDKPackage.MD5, ct);

            StatusText = "正在解压渠道 SDK...";
            await ArchiveInstallService.ExtractAsync(new[] { packagePath }, installPath, ct);
            TryDeleteFile(packagePath);
            Logger.Info($"Channel SDK installed: {gameBiz} {channelSdk.Version}", "Install");
            await DownloadWpfPackageAsync(gameBiz, installPath, ct);
            return channelSdk.Version;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Logger.Error($"DownloadGameChannelSdk failed: {ex}", "Install");
            throw;
        }
    }

    private async Task DownloadWpfPackageAsync(string gameBiz, string installPath, CancellationToken ct)
    {
        try
        {
            var info = await HoYoPlayApiService.GetWPFPackagesAsync(gameBiz, ct);
            var package = info?.WPFPackage;
            if (package == null || string.IsNullOrWhiteSpace(package.Url) || string.IsNullOrWhiteSpace(package.Version))
                return;
            if (string.Equals(ReadConfigValue(installPath, "wpf_version"), package.Version, StringComparison.OrdinalIgnoreCase))
                return;

            if (!Uri.TryCreate(package.Url, UriKind.Absolute, out var uri))
                throw new IOException("WPF 包地址无效。");
            var name = Path.GetFileName(uri.AbsolutePath);
            if (string.IsNullOrWhiteSpace(name)) name = "wpf_package.zip";
            var path = Path.Combine(installPath, name);
            _totalBytes = checked(_totalBytes + Math.Max(0, package.Size));
            StatusText = "正在下载 WPF 资源包...";
            await DownloadFileSimpleAsync(_httpClients[0], package.Url, path, package.Size, package.MD5, ct);
            State = GameInstallState.Extracting;
            await ArchiveInstallService.ExtractAsync(new[] { path }, installPath, ct);
            TryDeleteFile(path);
            SetConfigValue(installPath, "wpf_version", package.Version);
            Logger.Info($"WPF package installed: {gameBiz} {package.Version}", "Install");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Logger.Error($"DownloadWpfPackage failed: {ex}", "Install");
            throw;
        }
    }

    private static string? ReadConfigValue(string installPath, string key)
    {
        try
        {
            var path = Path.Combine(installPath, "config.ini");
            if (!File.Exists(path)) return null;
            foreach (var line in File.ReadLines(path))
            {
                var i = line.IndexOf('=');
                if (i <= 0) continue;
                if (string.Equals(line[..i].Trim(), key, StringComparison.OrdinalIgnoreCase))
                    return line[(i + 1)..].Trim();
            }
        }
        catch { }
        return null;
    }

    private static void SetConfigValue(string installPath, string key, string value)
    {
        var path = Path.Combine(installPath, "config.ini");
        var text = File.Exists(path) ? File.ReadAllText(path) : "[General]\r\n";
        var pattern = $"(?im)^\\s*{Regex.Escape(key)}\\s*=.*(?:\\r?\\n|$)";
        text = Regex.IsMatch(text, pattern)
            ? Regex.Replace(text, pattern, $"{key}={value}\r\n")
            : text.TrimEnd() + $"\r\n{key}={value}\r\n";
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, text); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // ================================================
    //  Hard link / Config / Cleanup
    // ================================================

    [System.Runtime.InteropServices.DllImport("Kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private static bool TryCreateHardLink(string newPath, string existingPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(newPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = newPath + ".link";
            if (File.Exists(temp)) File.Delete(temp);
            if (CreateHardLink(temp, existingPath, IntPtr.Zero)) { File.Move(temp, newPath, true); return true; }
            return false;
        }
        catch { return false; }
    }

    private static HashSet<string> GetInstalledAudioManifestFields(string? installPath)
    {
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(installPath) || !Directory.Exists(installPath))
            return fields;

        foreach (var pack in GetAudioPackStatus(installPath))
        {
            if (pack.IsInstalled && HoYoPlayApiService.IsAudioManifest(pack.Field))
                fields.Add(pack.Field);
        }

        return fields;
    }

    private HashSet<string> GetAudioManifestFields(string gameBiz, string? installPath)
    {
        var selected = _session.Data.GetSelectedAudioLanguages(gameBiz);
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var language in selected)
        {
            var field = NormalizeAudioManifestField(language);
            if (!string.IsNullOrWhiteSpace(field)) fields.Add(field);
        }

        // Existing installs remain compatible with the old behavior: when no
        // explicit selection exists, keep the languages already present.
        if (fields.Count == 0 && !_session.Data.HasSelectedAudioLanguages(gameBiz))
            fields.UnionWith(GetInstalledAudioManifestFields(installPath));
        return fields;
    }

    private static string? NormalizeAudioManifestField(string value)
    {
        var normalized = value.Trim().ToLowerInvariant();
        return normalized switch
        {
            "zh-cn" or "zh_cn" or "chinese" or "chinese(prc)" => "zh-cn",
            "en-us" or "en_us" or "english" or "english(us)" => "en-us",
            "ja-jp" or "ja_jp" or "japanese" => "ja-jp",
            "ko-kr" or "ko_kr" or "korean" => "ko-kr",
            _ when HoYoPlayApiService.IsAudioManifest(normalized) => normalized,
            _ => null,
        };
    }

    private string? FindHardLinkSource(string gameBiz, string installPath)
    {
        if (!_session.Data.EnableHardLinkReuse)
            return null;
        try
        {
            var game = new GameBiz(gameBiz).Game;
            var profile = GameProfiles.FindById(game);
            if (profile == null) return null;
            var root = Path.GetPathRoot(installPath);
            if (string.IsNullOrEmpty(root)) return null;
            if (!new DriveInfo(root).DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase)) return null;
            Version? best = null; string? bestPath = null;
            foreach (var sourceBiz in profile.GetSupportedServers())
            {
                var s = sourceBiz.Server;
                var other = sourceBiz.Value; if (other == gameBiz) continue;
                foreach (var p in GetKnownGamePathCandidates(_session.Data, profile, s))
                {
                    if (!IsUsableGameDirectory(profile, p) ||
                        !string.Equals(Path.GetPathRoot(p), root, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        .Equals(Path.GetFullPath(installPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                        continue;
                    var detectedServer = GameSearchService.DetectServerFromConfig(p);
                    if (!string.IsNullOrEmpty(detectedServer) && !AreServersCompatible(s, detectedServer))
                        continue;

                    var v = GameStateService.GetLocalVersion(p);
                    // A valid client without game_version is still a useful
                    // hard-link source. Prefer a known/newer version when one
                    // is available, matching Starward's candidate selection.
                    if (bestPath == null || v != null && (best == null || v > best))
                    {
                        best = v;
                        bestPath = p;
                    }
                }
            }
            if (bestPath != null) Logger.Info($"Hard link source: {bestPath}", "Install");
            else Logger.Info($"Hard link source not found for {gameBiz}", "Install");
            return bestPath;
        }
        catch { return null; }
    }

    private async Task<SophonPatchService.Result> RunPatchesAsync(GameBranchPackageInfo branch, string localVersion,
        ChunkDownloadPlan plan, bool predownload, CancellationToken ct)
    {
        State = GameInstallState.Downloading;
        _totalBytes = 0; _downloadedBytes = 0;
        StartSpeedTracking();
        try
        {
            return await SophonPatchService.RunAsync(plan.GameBiz, branch, localVersion, plan, predownload,
                text => StatusText = text, ct, (done, total) =>
                {
                    _totalBytes = total;
                    ReportBytes(done - _downloadedBytes);
                });
        }
        finally { StopSpeedTracking(); }
    }

    private async Task CleanupObsoleteResourcesAsync(ChunkDownloadPlan plan,
        IEnumerable<Models.Sophon.PatchTarget>? patchDeletes, CancellationToken ct)
    {
        StatusText = "正在清理旧版本资源...";
        var config = await HoYoPlayApiService.GetDeprecatedFileConfigAsync(plan.GameBiz, ct);
        var removed = await GameResourceCleanup.ApplyAsync(plan,
            config?.Files ?? new List<DeprecatedFile>(), patchDeletes, ct);
        Logger.Info($"Removed {removed} obsolete resources", "Install");
    }

    private void SetGameConfigIni(string gameBiz, string installPath, string? version, string? sdkVersion = null)
    {
        try
        {
            var cp = Path.Combine(installPath, "config.ini");
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(cp))
                foreach (var line in File.ReadAllLines(cp))
                { if (line.StartsWith("[") || string.IsNullOrWhiteSpace(line)) continue; var i = line.IndexOf('='); if (i > 0) d[line[..i].Trim()] = line[(i + 1)..].Trim(); }
            d["game_version"] = version ?? "";
            d.Remove("predownload");
            var srv = new GameBiz(gameBiz).Server;
            if (srv == "cn") { d["channel"] = "1"; d["sub_channel"] = "1"; d["cps"] = "mihoyo"; }
            else if (srv == "global") { d["channel"] = "1"; d["sub_channel"] = "0"; d["cps"] = "hoyoverse"; }
            else if (srv == "bilibili") { d["channel"] = "14"; d["sub_channel"] = "0"; d["cps"] = "bilibili"; }
            d["sdk_version"] = sdkVersion ?? d.GetValueOrDefault("sdk_version", "");
            d["game_biz"] = HoYoPlayGameMap.ToHoYoPlayBiz(gameBiz);
            var sb = new StringBuilder(); sb.AppendLine("[General]");
            foreach (var kv in d) sb.AppendLine($"{kv.Key}={kv.Value}");
            var temporary = cp + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, sb.ToString());
                File.Move(temporary, cp, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        catch (Exception ex) { throw new IOException("无法保存游戏版本配置。", ex); }
    }

    private static void MarkPredownload(
        string gameBiz,
        string installPath,
        string? localVersion,
        string? targetVersion,
        ChunkDownloadPlan plan,
        IReadOnlyCollection<PredownloadChunkItem> chunks,
        SophonPatchService.Result patches,
        IReadOnlyCollection<string> languages)
    {
        var entries = new Dictionary<string, PredownloadCacheEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in chunks)
        {
            var relative = Path.GetRelativePath(installPath, item.CachePath).Replace(Path.DirectorySeparatorChar, '/');
            if (FileHashing.Matches(item.CachePath, item.Chunk.CompressedSize, item.Chunk.CompressedMD5))
                entries[relative] = new PredownloadCacheEntry
                {
                    RelativePath = relative,
                    Size = item.Chunk.CompressedSize,
                    MD5 = item.Chunk.CompressedMD5,
                };
        }
        foreach (var patch in patches.CachedPatches)
        {
            var path = HoYoPlayApiService.ResolveSafeChildPath(installPath, patch.RelativePath);
            if (path != null && FileHashing.Matches(path, patch.Size, patch.MD5))
                entries[patch.RelativePath.Replace(Path.DirectorySeparatorChar, '/')] = new PredownloadCacheEntry
                {
                    RelativePath = patch.RelativePath.Replace(Path.DirectorySeparatorChar, '/'),
                    Size = patch.Size,
                    MD5 = patch.MD5,
                };
        }

        if (entries.Count == 0)
            throw new IOException("预下载没有生成可验证的缓存文件，已拒绝写入完成标记。");

        PredownloadMarkerService.Commit(new PredownloadMarker
        {
            GameBiz = gameBiz,
            InstallPath = GameInstallCoordinator.NormalizePath(installPath),
            LocalVersion = localVersion ?? "",
            TargetVersion = targetVersion ?? "",
            Mode = patches.CachedPatches.Count > 0 ? GameDownloadMode.Patch : GameDownloadMode.Chunk,
            Languages = languages.Where(x => !string.IsNullOrWhiteSpace(x)).ToList(),
            Entries = entries.Values.ToList(),
        });
    }

    private void CleanupTempFiles(string ip) { try { foreach (var f in Directory.GetFiles(ip, "*_tmp", SearchOption.AllDirectories)) TryDeleteFile(f); } catch { } }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static string? ResolveSafeChildPath(string rootPath, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            return null;

        var root = Path.GetFullPath(rootPath);
        if (!root.EndsWith(Path.DirectorySeparatorChar))
            root += Path.DirectorySeparatorChar;

        var fullPath = Path.GetFullPath(Path.Combine(root, relativePath));
        return fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? fullPath : null;
    }

    // ================================================
    //  Audio Pack Download + Hard-link
    // ================================================

    /// <summary>
    /// Download a specific audio language pack and hard-link to all server versions.
    /// </summary>
    public async Task DownloadAudioPackAsync(string gameBiz, string installPath, string audioField, CancellationToken ct = default)
    {
        if (_useWorker) { await RunWorkerAsync(GameInstallOperation.Audio, gameBiz, installPath, audioField, ct); return; }
        using var taskLease = await AcquireOperationLeaseAsync(GameInstallOperation.Audio, gameBiz, installPath, ct);
        BeginOperation(GameInstallOperation.Audio, gameBiz, installPath);
        _activeAudioField = audioField;
        ReuseSummary = "";
        _cts?.Dispose();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _cts.Token;
        State = GameInstallState.Downloading;
        StatusText = $"正在获取 {audioField} 音频包清单...";
        ErrorText = "";

        try
        {
            var branch = await HoYoPlayApiService.GetGameBranchAsync(gameBiz, token);
            if (branch?.Main == null) { State = GameInstallState.Error; ErrorText = "无法获取版本信息"; return; }

            // Resolve plan but only keep files from the target audio manifest
            var plan = await HoYoPlayApiService.ResolveChunkDownloadPlanAsync(gameBiz, branch.Main, installPath, "",
                status => { StatusText = status; }, token, includeAudioManifests: true);
            if (plan == null) { State = GameInstallState.Error; ErrorText = "无法获取清单"; return; }
            _activeLease?.SetVersions(GameStateService.GetLocalVersion(installPath)?.ToString(), plan.Version);

            // Keep only files from the target audio manifest
            var audioFiles = plan.Files.Where(f => f.ManifestField == audioField).ToList();
            if (audioFiles.Count == 0) { State = GameInstallState.Finished; StatusText = $"{audioField} 已是最新"; return; }

            var audioPlan = new ChunkDownloadPlan
            {
                GameBiz = gameBiz,
                InstallPath = installPath,
                Version = plan.Version,
                Files = audioFiles,
                TotalFiles = audioFiles.Count,
                TotalChunks = audioFiles.Sum(f => f.Chunks.Count),
            };
            int localMatched = await MarkLocalFilesAsync(audioPlan, installPath, token);
            if (localMatched > 0)
                Logger.Info($"Audio {audioField}: local matched {localMatched}/{audioFiles.Count}", "Install");

            await ReuseInstalledServersAsync(audioPlan, token);

            var toDownload = audioFiles.Where(f => !f.IsFinished).ToList();
            if (toDownload.Count == 0)
            {
                State = GameInstallState.Finished; StatusText = $"{audioField} 音频包安装完成 (全部硬链接)";
                ProgressPercent = 100; return;
            }

            long remainingBytes = toDownload.Sum(f => f.Chunks.Sum(c => c.CompressedSize));
            _totalBytes = remainingBytes; _downloadedBytes = 0;
            StatusText = $"正在下载 {audioField} ({FormatBytes(remainingBytes)})...";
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
            State = GameInstallState.Finished; StatusText = $"{audioField} 音频包安装完成"; ProgressPercent = 100;
        }
        catch (OperationCanceledException) { State = _stopRequested ? GameInstallState.Stopped : GameInstallState.Paused; StatusText = _stopRequested ? "已停止" : "已暂停"; StopSpeedTracking(); }
        catch (Exception ex) { Logger.Error($"Audio download failed: {ex}", "Install"); State = GameInstallState.Error; ErrorText = ex.Message; StopSpeedTracking(); }
        finally { CleanupCancelledDownload(ownsLease: true); }
    }

    /// <summary>
    /// Check which audio packs are installed in the game directory.
    /// </summary>
    public static List<AudioPackInfo> GetAudioPackStatus(string installPath, GameProfile? profile = null, GameBiz? biz = null)
    {
        var result = new List<AudioPackInfo>();
        var knownPacks = new[] {
            new AudioPackDefinition("zh-cn", "Chinese (zh-cn)", "Chinese", "Audio_Chinese_pkg_version", new[] { "Chinese(PRC)", "Chinese", "zh-cn" }),
            new AudioPackDefinition("en-us", "English (en-us)", "English(US)", "Audio_English(US)_pkg_version", new[] { "English(US)", "English", "en-us" }),
            new AudioPackDefinition("ja-jp", "Japanese (ja-jp)", "Japanese", "Audio_Japanese_pkg_version", new[] { "Japanese", "ja-jp" }),
            new AudioPackDefinition("ko-kr", "Korean (ko-kr)", "Korean", "Audio_Korean_pkg_version", new[] { "Korean", "ko-kr" }),
        };

        var dataDirs = GetAudioScanDataDirs(installPath, profile, biz).ToList();
        foreach (var pack in knownPacks)
        {
            bool installed = IsAudioPackInstalled(installPath, dataDirs, pack);
            result.Add(new AudioPackInfo { Field = pack.Field, DisplayName = pack.DisplayName, IsInstalled = installed });
        }
        return result;
    }

    private static IEnumerable<string> GetAudioScanDataDirs(string installPath, GameProfile? profile, GameBiz? biz)
    {
        var names = new List<string>();
        if (profile != null && biz != null)
            names.Add(profile.GetDataFolder(biz.Value));
        names.AddRange(new[] { "YuanShen_Data", "GenshinImpact_Data", "StarRail_Data", "ZenlessZoneZero_Data", "BH3_Data" });

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var path = Path.Combine(installPath, name);
            if (Directory.Exists(path) && seen.Add(path))
                yield return path;
        }
    }

    private sealed record AudioPackDefinition(
        string Field,
        string DisplayName,
        string ScanMarker,
        string PackageVersionFileName,
        string[] FileMarkers);

    private static bool IsAudioPackInstalled(string installPath, List<string> dataDirs, AudioPackDefinition pack)
    {
        if (HasExpectedPackageVersionFile(installPath, pack.PackageVersionFileName))
            return true;

        foreach (var dataDir in dataDirs)
        {
            if (HasExpectedPackageVersionFile(dataDir, pack.PackageVersionFileName))
                return true;

            var streamingAssets = Path.Combine(dataDir, "StreamingAssets");
            var audioRoots = new[]
            {
                Path.Combine(streamingAssets, "AudioAssets"),
                Path.Combine(streamingAssets, "Audio"),
                Path.Combine(streamingAssets, "Audio", "Windows"),
                Path.Combine(streamingAssets, "Audio", "GeneratedSoundBanks", "Windows"),
                Path.Combine(streamingAssets, "Audio", "AudioPackage", "Windows", "DecodedBanks"),
            };

            foreach (var root in audioRoots.Where(Directory.Exists))
            {
                if (HasMarkedDirectoryWithFiles(root, pack.FileMarkers) || HasMarkedAudioFile(root, pack.FileMarkers))
                    return true;
            }
        }

        return HasAudioLanguageStateFile(installPath, pack.ScanMarker);
    }

    private static bool HasMarkedDirectoryWithFiles(string root, string[] markers)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Take(4096))
            {
                if (!ContainsAny(Path.GetFileName(dir), markers)) continue;
                if (Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any())
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool HasMarkedAudioFile(string root, string[] markers)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Take(12000))
            {
                var fileName = Path.GetFileName(file);
                if (fileName.Contains("pkg_version", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (ContainsAny(fileName, markers))
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool HasExpectedPackageVersionFile(string root, string packageVersionFileName)
    {
        try
        {
            if (!Directory.Exists(root))
                return false;

            foreach (var file in Directory.EnumerateFiles(root, packageVersionFileName, SearchOption.AllDirectories).Take(8))
            {
                if (Path.GetFileName(file).Equals(packageVersionFileName, StringComparison.OrdinalIgnoreCase)
                    && new FileInfo(file).Length > 0)
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static bool HasAudioLanguageStateFile(string installPath, string scanMarker)
    {
        try
        {
            if (!Directory.Exists(installPath))
                return false;

            foreach (var file in Directory.EnumerateFiles(installPath, "*Audio*Language*", SearchOption.AllDirectories).Take(16))
            {
                if (File.ReadLines(file).Any(line => line.Contains(scanMarker, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool ContainsAny(string value, string[] markers)
    {
        foreach (var marker in markers)
        {
            if (value.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string FormatSpeed(long bps) { const double KB = 1024, MB = 1024 * 1024; return bps >= MB ? $"{bps / MB:F1} MB/s" : bps >= KB ? $"{bps / KB:F1} KB/s" : $"{bps} B/s"; }
    private static string FormatBytes(long b) { const double KB = 1024, MB = 1024 * 1024, GB = 1024.0 * 1024 * 1024; return b >= GB ? $"{b / GB:F2} GB" : b >= MB ? $"{b / MB:F1} MB" : b >= KB ? $"{b / KB:F1} KB" : $"{b} B"; }
    private static string FormatRemainingTime(long remainingBytes, double bytesPerSecond)
    {
        if (remainingBytes <= 0) return "00:00:00";
        if (bytesPerSecond <= 0) return "--:--:--";
        var seconds = Math.Min(remainingBytes / bytesPerSecond, TimeSpan.MaxValue.TotalSeconds);
        var remaining = TimeSpan.FromSeconds(seconds);
        return remaining.TotalDays >= 1
            ? $"{(int)remaining.TotalDays}.{remaining:hh\\:mm\\:ss}"
            : remaining.ToString(@"hh\:mm\:ss");
    }
}

public class AudioPackInfo
{
    public string Field { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool IsInstalled { get; set; }
    public bool IsSelected { get; set; }
    public string ButtonText => IsInstalled ? "已安装" : "安装";
    public bool CanInstall => !IsInstalled;
}

public class GameResourceIssue
{
    public string RelativePath { get; set; } = "";
    public long Size { get; set; }
    public string MD5 { get; set; } = "";
    public string ManifestField { get; set; } = "";
    public string Reason { get; set; } = "";
}

public class GameResourceVerificationResult
{
    public int TotalFiles { get; set; }
    public int ValidFiles { get; set; }
    public int MissingFiles { get; set; }
    public int InvalidFiles { get; set; }
    public List<GameResourceIssue> Issues { get; set; } = new();
    public bool IsHealthy => MissingFiles == 0 && InvalidFiles == 0;
}
