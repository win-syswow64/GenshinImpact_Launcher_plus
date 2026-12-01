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
        var game = biz.Game;
        var folder = GameProfiles.FindById(game)?.GetInstallDirectory(biz) ?? (game switch
        {
            "genshin" => "Genshin Impact",
            "starrail" => "Star Rail",
            "zzz" => "ZenlessZoneZero",
            "honkai3" => "Honkai Impact 3rd",
            _ => "miHoYo Game",
        });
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
            var hardLinkSource = FindHardLinkSource(gameBiz, installPath);
            string? hardLinkPath = hardLinkSource?.Path;
            var hardLinkAudioFields = GetAudioManifestFields(gameBiz, installPath);
            if (hardLinkAudioFields.Count == 0 && !_session.Data.HasSelectedAudioLanguages(gameBiz)
                && hardLinkSource is { } source)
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

    /// <summary>
    /// Try to hard-link files from another game installation. Every candidate
    /// that has a manifest checksum is verified before it is linked; equal
    /// version strings and file sizes are not proof of identical cross-server
    /// content.
    /// </summary>
    private Task<int> HardLinkFilesAsync(ChunkDownloadPlan plan, string hardLinkSourcePath, CancellationToken ct)
        => ReuseInstalledServersAsync(plan, ct);

    private async Task<int> ReuseInstalledServersAsync(ChunkDownloadPlan plan, CancellationToken ct, bool includeFinished = true)
    {
        if (!_session.Data.EnableHardLinkReuse || (!includeFinished && plan.Files.All(file => file.IsFinished)))
        {
            ReuseSummary = "";
            return 0;
        }
        State = GameInstallState.Verifying;
        StatusText = "正在查找可复用的区服资源…";
        var result = await CrossServerReuseService.ReuseAsync(plan,
            FindHardLinkSources(plan.GameBiz, plan.InstallPath), text => StatusText = text, ct, includeFinished);
        Logger.Info($"Cross-server reuse: {result.LinkedFiles} links, saved {FormatBytes(result.SavedDownloadBytes)}", "Install");
        ReuseSummary = result.LinkedFiles == 0 ? "" : $"跨服复用 {result.LinkedFiles} 个文件，对应 {FormatBytes(result.SavedDownloadBytes)} 分片";
        if (HasReusedResources) StatusText = ReuseSummary;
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

    // ================================================
    //  Chunk download with retry
    // ================================================

    internal async Task DownloadChunksToFileAsync(HttpClient httpClient, ChunkDownloadFile file, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(file.FullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (File.Exists(file.FullPath) &&
            new FileInfo(file.FullPath).Length == file.Size &&
            (string.IsNullOrWhiteSpace(file.MD5) || VerifyFileMD5(file.FullPath, file.MD5, ct)))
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
                    while (true)
                    {
                        await Runtime.ResourceWork.WaitAsync(ct);
                        int read = await decompressor.ReadAsync(buffer, ct);
                        if (read == 0) break;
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
            if (!string.IsNullOrEmpty(file.MD5) && !VerifyFileMD5(tmpPath, file.MD5, ct))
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
        var cachePath = ResolveSafeChildPath(chunkDir, chunkId);
        return cachePath != null && CrossServerReuseService.IsSafePath(installPath, cachePath) ? cachePath : null;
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
                (!string.IsNullOrWhiteSpace(chunk.CompressedMD5) && !VerifyFileMD5(cachePath, chunk.CompressedMD5, ct)))
            {
                TryDeleteFile(cachePath);
                return false;
            }

            await using var cache = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var decompressor = new DecompressionStream(cache);
            await Runtime.ResourceWork.CopyAsync(decompressor, destination, ct);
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
            await Runtime.ResourceWork.WaitAsync(ct);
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
            await Runtime.ResourceWork.WaitAsync(ct);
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
        CancellationToken ct)
    {
        var result = new Dictionary<string, PredownloadChunkItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in plan.Files)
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

    private static bool IsChunkCacheReady(ChunkInfo chunk, string cachePath, CancellationToken ct)
    {
        if (!File.Exists(cachePath) || new FileInfo(cachePath).Length != chunk.CompressedSize)
            return false;
        return string.IsNullOrWhiteSpace(chunk.CompressedMD5) || VerifyFileMD5(cachePath, chunk.CompressedMD5, ct);
    }

    private async Task DownloadChunkCacheAsync(HttpClient httpClient, ChunkInfo chunk, string cachePath, CancellationToken ct)
    {
        if (IsChunkCacheReady(chunk, cachePath, ct))
            return;

        await ResumableDownloadService.DownloadAsync(
            httpClient,
            chunk.Url,
            cachePath,
            chunk.CompressedSize,
            chunk.CompressedMD5,
            ct,
            ReportBytes,
            DownloadLimiter.Shared,
            reusedProgress: ReportReusedBytes);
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
        if (!Uri.TryCreate(package.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new IOException("安装包地址无效。");
        var name = Path.GetFileName(uri.AbsolutePath);
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException("安装包文件名无效。");
        return name;
    }

    private static List<GamePackageFileInfo> GetPackageFiles(GamePackageResourceInfo resource, IReadOnlySet<string> languages)
    {
        if (resource.GamePackages is not { Count: > 0 }) return new();
        var packages = resource.GamePackages
            .Concat((resource.AudioPackages ?? new List<GamePackageFileInfo>())
                .Where(x => x.Language is { Length: > 0 } language
                    && VoicePackageRecords.NormalizeField(language) is { } field && languages.Contains(field)))
            .DistinctBy(package => (package.Url, package.Size, package.MD5))
            .ToList();
        if (packages.Any(package => package.Size < 0 || string.IsNullOrWhiteSpace(package.Url))
            || packages.GroupBy(GetPackageFileName, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new IOException("安装包清单缺少文件信息或包含同名文件。");
        return packages;
    }

    private static string BuildResourceDownloadUrl(string prefix, string path) =>
        prefix.TrimEnd('/') + "/" + string.Join('/', path.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString));

    private async Task<bool> InstallViaSingleFileModeAsync(
        string gameBiz, string installPath, bool predownload, CancellationToken ct)
    {
        var release = await GetCurrentPackageReleaseAsync(gameBiz, installPath, predownload, ct);
        if (release == null) return false;
        var localVersion = Operation == GameInstallOperation.Install ? null : GameStateService.GetLocalVersion(installPath)?.ToString();
        var languages = GetAudioManifestFields(gameBiz, installPath);
        // File lists identify the desired state, so read the full manifest and skip matching files locally.
        var resource = SelectPackageResource(release, predownload, null);
        if (resource == null || string.IsNullOrWhiteSpace(resource.Resource.ResListUrl)) return false;
        _activeLease?.SetVersions(localVersion, resource.TargetVersion);

        var resources = await HoYoPlayApiService.GetSingleFileResourcesAsync(gameBiz, resource.Resource, languages, ct);
        resources = resources
            .Where(x => !string.IsNullOrWhiteSpace(x.RemoteName) && x.FileSize >= 0)
            .ToList();
        if (resources.Count == 0) return false;

        var totalBytes = resources.Sum(x => x.FileSize);
        var hardLinkPath = predownload ? null : FindHardLinkSource(gameBiz, installPath)?.Path;
        var reused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!predownload)
        {
            State = GameInstallState.Verifying;
            StatusText = "正在验证本地文件和硬链接复用…";
            foreach (var item in resources)
            {
                ct.ThrowIfCancellationRequested();
                var target = HoYoPlayApiService.ResolveSafeChildPath(installPath, item.RemoteName);
                if (target == null || !CrossServerReuseService.IsSafePath(installPath, target))
                    throw new IOException("资源清单包含无效路径。");
                bool matched = await FileHashing.MatchesAsync(target, item.FileSize, item.MD5, ct);
                if (!matched && hardLinkPath != null)
                {
                    var source = HoYoPlayApiService.ResolveSafeChildPath(hardLinkPath, item.RemoteName);
                    matched = source != null && await TryLinkDownloadAsync(installPath, target, hardLinkPath, source,
                        item.FileSize, item.MD5, ct);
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
                if (target == null || cachePath == null || !CrossServerReuseService.IsSafePath(installPath, target)
                    || !CrossServerReuseService.IsSafePath(installPath, cachePath))
                    throw new IOException($"资源清单包含无效路径：{item.RemoteName}");
                if (reused.Contains(item.RemoteName)) { ReportBytes(item.FileSize); continue; }

                if (predownload)
                {
                    if (await FileHashing.MatchesAsync(cachePath, item.FileSize, item.MD5, ct))
                        ReportBytes(item.FileSize);
                    else
                        await DownloadFileSimpleAsync(_httpClients[0], BuildResourceDownloadUrl(resource.Resource.ResListUrl, item.RemoteName),
                            cachePath, item.FileSize, item.MD5, ct);
                    entries.Add(new PredownloadCacheEntry
                    {
                        RelativePath = Path.GetRelativePath(installPath, cachePath).Replace(Path.DirectorySeparatorChar, '/'),
                        Size = item.FileSize,
                        MD5 = item.MD5,
                    });
                    continue;
                }

                if (await FileHashing.MatchesAsync(cachePath, item.FileSize, item.MD5, ct))
                    ReportBytes(item.FileSize);
                else
                    await DownloadFileSimpleAsync(_httpClients[0], BuildResourceDownloadUrl(resource.Resource.ResListUrl, item.RemoteName),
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
                await CommitGameVersionAsync(gameBiz, installPath, resource.TargetVersion, sdkVersion, languages, ct);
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
        var release = await GetCurrentPackageReleaseAsync(gameBiz, installPath, true, ct);
        var localVersion = GameStateService.GetLocalVersion(installPath)?.ToString();
        var selection = release == null ? null : SelectPackageResource(release, true, localVersion);
        if (selection == null) return false;
        _activeLease?.SetVersions(localVersion, selection.TargetVersion);
        var languages = GetAudioManifestFields(gameBiz, installPath);
        selection = EnsureVoicePackages(release!, selection, true, gameBiz, installPath, languages);
        var packages = GetPackageFiles(selection.Resource, languages);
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
                Languages = languages.ToList(),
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
        var release = await GetCurrentPackageReleaseAsync(gameBiz, installPath, false, ct);
        if (release == null) return false;
        var localVersion = Operation == GameInstallOperation.Install ? null : GameStateService.GetLocalVersion(installPath)?.ToString();
        var selection = SelectPackageResource(release, false, localVersion);
        if (selection == null) return false;
        var languages = GetAudioManifestFields(gameBiz, installPath);
        try
        {
            selection = EnsureVoicePackages(release, selection, false, gameBiz, installPath, languages);
            return await InstallPackageSelectionAsync(gameBiz, installPath, localVersion, selection, languages, ct);
        }
        catch (Exception ex) when (selection.SourceVersion != null && (ex is IOException or InvalidDataException or HttpRequestException))
        {
            var full = SelectPackageResource(release, false, null);
            if (full == null) throw;
            Logger.Warn($"增量安装包应用失败，改用完整包：{ex.Message}", "Install");
            return await InstallPackageSelectionAsync(gameBiz, installPath, localVersion, full, languages, ct);
        }
    }

    private static async Task<GamePackageInfo?> GetCurrentPackageReleaseAsync(
        string gameBiz, string installPath, bool predownload, CancellationToken ct)
    {
        var packageRequest = HoYoPlayApiService.GetGamePackageAsync(gameBiz, ct);
        var branchRequest = HoYoPlayApiService.GetGameBranchAsync(gameBiz, ct);
        await Task.WhenAll(packageRequest, branchRequest).ConfigureAwait(false);
        var package = await packageRequest.ConfigureAwait(false);
        var branch = await branchRequest.ConfigureAwait(false);
        var packageVersion = (predownload ? package?.PreDownload : package?.Main)?.Major?.Version;
        var branchVersion = (predownload ? branch?.PreDownload : branch?.Main)?.Tag;
        var installedVersion = GameStateService.GetLocalVersion(installPath);
        if (IsCurrentPackageVersion(packageVersion, branchVersion, installedVersion, predownload)) return package;
        if (packageVersion != null)
            Logger.Info($"跳过过期安装包：{gameBiz}，包版本 {packageVersion}，分支版本 {branchVersion}，本地版本 {installedVersion}。", "Install");
        return null;
    }

    internal static bool IsCurrentPackageVersion(string? packageVersion, string? branchVersion, Version? installedVersion, bool predownload)
    {
        if (!Version.TryParse(packageVersion, out var package)) return false;
        if (installedVersion != null && (package < installedVersion || (predownload && package == installedVersion)))
            return false;
        // The legacy response has independent versioning. Never treat it as
        // the current game when the Sophon branch could not be confirmed.
        return Version.TryParse(branchVersion, out var branch) && package == branch;
    }

    private PackageResourceSelection EnsureVoicePackages(GamePackageInfo release, PackageResourceSelection selection,
        bool predownload, string gameBiz, string installPath, IReadOnlySet<string> languages)
    {
        if (selection.SourceVersion == null || languages.Count == 0) return selection;
        var full = SelectPackageResource(release, predownload, null);
        if (full == null) return selection;
        var installed = GetInstalledAudioManifestFields(gameBiz, installPath, _activeGameConfig);
        var patchLanguages = GetPackageFiles(selection.Resource, languages)
            .Where(p => !string.IsNullOrWhiteSpace(p.Language))
            .Select(p => VoicePackageRecords.NormalizeField(p.Language!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool needsFullVoice = GetPackageFiles(full.Resource, languages).Any(p => p.Language is { Length: > 0 } language
            && VoicePackageRecords.NormalizeField(language) is { } field && (!installed.Contains(field) || !patchLanguages.Contains(field)));
        return needsFullVoice ? full : selection;
    }

    private async Task<bool> InstallPackageSelectionAsync(string gameBiz, string installPath, string? localVersion,
        PackageResourceSelection selection, IReadOnlySet<string> languages, CancellationToken ct)
    {
        var packages = GetPackageFiles(selection.Resource, languages);
        if (packages.Count == 0 || selection.Resource.GamePackages?.Count is not > 0) return false;
        _activeLease?.SetVersions(localVersion, selection.TargetVersion);
        string? hlPath = FindHardLinkSource(gameBiz, installPath)?.Path;
        var cacheDir = Path.Combine(installPath, ".glp-package-cache");
        if (!CrossServerReuseService.IsSafePath(installPath, cacheDir)) throw new IOException("安装包缓存路径无效。");
        Directory.CreateDirectory(cacheDir);
        var cachedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        State = GameInstallState.Verifying;
        StatusText = "正在验证安装包缓存和硬链接复用…";
        foreach (var pkg in packages)
        {
            ct.ThrowIfCancellationRequested();
            var name = GetPackageFileName(pkg);
            var target = Path.Combine(cacheDir, name);
            if (!CrossServerReuseService.IsSafePath(installPath, target)) throw new IOException("安装包缓存路径无效。");
            bool matched = await SophonPatchService.MatchesAsync(target, pkg.Size, pkg.MD5, ct);
            if (!matched && hlPath != null)
                foreach (var source in new[] { Path.Combine(hlPath, name), Path.Combine(hlPath, ".glp-package-cache", name) })
                    if (await TryLinkDownloadAsync(installPath, target, hlPath, source, pkg.Size, pkg.MD5, ct))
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
                if (cachedPackages.Contains(fn)) { ReportBytes(pkg.Size); continue; }

                await DownloadFileSimpleAsync(_httpClients[0], pkg.Url, dp, pkg.Size, pkg.MD5, ct);
                ProgressPercent = (double)_downloadedBytes / _totalBytes * 100;
            }

            State = GameInstallState.Extracting; StatusText = "正在解压...";
            if (selection.SourceVersion == null)
                await ArchiveInstallService.ExtractAsync(packages.Select(GetCachedPath), installPath, ct, applyDiff: false);
            else
                foreach (var group in packages.GroupBy(pkg => pkg.Language ?? "", StringComparer.OrdinalIgnoreCase))
                    await ArchiveInstallService.ExtractAsync(group.Select(GetCachedPath), installPath, ct);
            var sdkVersion = await DownloadGameChannelSdkAsync(gameBiz, installPath, ct);
            await CommitGameVersionAsync(gameBiz, installPath, selection.TargetVersion, sdkVersion,
                packages.Select(package => package.Language).OfType<string>(), ct);
            PredownloadMarkerService.Clear(installPath);
            CleanupTempFiles(installPath);
            try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, true); } catch { }
            State = GameInstallState.Finished;
            StatusText = Operation == GameInstallOperation.Update ? "更新完成" : "安装完成";
            ProgressPercent = 100;
            return true;
        }
        finally { StopSpeedTracking(); }

        string GetCachedPath(GamePackageFileInfo package) => Path.Combine(cacheDir, GetPackageFileName(package));
    }

    private async Task DownloadFileSimpleAsync(HttpClient hc, string url, string dest, long expected, string? md5, CancellationToken ct)
    {
        await ResumableDownloadService.DownloadAsync(
            hc, url, dest, expected, md5, ct, ReportBytes, DownloadLimiter.Shared, reusedProgress: ReportReusedBytes);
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
            await ArchiveInstallService.ExtractAsync(new[] { packagePath }, installPath, ct, applyDiff: false);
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
            await ArchiveInstallService.ExtractAsync(new[] { path }, installPath, ct, applyDiff: false);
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

    private static Task<bool> TryLinkDownloadAsync(string targetRoot, string target, string sourceRoot, string source,
        long size, string md5, CancellationToken ct)
        => CrossServerReuseService.LinkVerifiedAsync(targetRoot, new ChunkDownloadFile
        {
            RelativePath = Path.GetRelativePath(targetRoot, target),
            FullPath = target,
            Size = size,
            MD5 = md5,
        }, sourceRoot, source, ct);

    private static HashSet<string> GetInstalledAudioManifestFields(string gameBiz, string installPath, GameLaunchConfig? config)
    {
        var biz = new GameBiz(HoYoPlayGameMap.ToAppBiz(gameBiz));
        return GetAudioPackStatus(installPath, GameProfiles.FindById(biz.Game), biz, config)
            .Where(pack => pack.IsInstalled).Select(pack => pack.Field).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private HashSet<string> GetAudioManifestFields(string gameBiz, string? installPath)
    {
        var selected = _session.Data.GetSelectedAudioLanguages(gameBiz);
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var language in selected)
        {
            var field = VoicePackageRecords.NormalizeField(language);
            if (!string.IsNullOrWhiteSpace(field)) fields.Add(field);
        }

        // Existing installs remain compatible with the old behavior: when no
        // explicit selection exists, keep the languages already present.
        if (fields.Count == 0 && !_session.Data.HasSelectedAudioLanguages(gameBiz) && !string.IsNullOrEmpty(installPath))
            fields.UnionWith(GetInstalledAudioManifestFields(gameBiz, installPath, _activeGameConfig));
        return fields;
    }

    private (string GameBiz, string Path)? FindHardLinkSource(string gameBiz, string installPath)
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
            Version? best = null;
            (string GameBiz, string Path)? candidate = null;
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
                    if (candidate == null || v != null && (best == null || v > best))
                    {
                        best = v;
                        candidate = (other, p);
                    }
                }
            }
            if (candidate is { } source) Logger.Info($"Hard link source: {source.Path}", "Install");
            else Logger.Info($"Hard link source not found for {gameBiz}", "Install");
            return candidate;
        }
        catch { return null; }
    }

    private async Task<SophonPatchService.UpdateResult> RunPatchesAsync(GameBranchPackageInfo branch, string localVersion,
        ChunkDownloadPlan plan, SophonResourceSelection selection, CancellationToken ct)
    {
        var hasUnfinishedFiles = plan.Files.Any(file => !file.IsFinished);
        State = hasUnfinishedFiles ? GameInstallState.Downloading : GameInstallState.Verifying;
        _totalBytes = 0; _downloadedBytes = 0;
        if (hasUnfinishedFiles) StartSpeedTracking();
        try
        {
            return await SophonPatchService.RunAsync(plan.GameBiz, branch, localVersion, plan, selection,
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

    private async Task CommitGameVersionAsync(string gameBiz, string installPath, string? version, string? sdkVersion,
        IEnumerable<string> installedLanguages, CancellationToken ct)
    {
        await WriteVoiceStateAsync(gameBiz, installPath, installedLanguages, ct);
        ct.ThrowIfCancellationRequested();
        SetGameConfigIni(gameBiz, installPath, version, sdkVersion);
    }

    private async Task WriteVoiceStateAsync(string gameBiz, string installPath, IEnumerable<string> installedLanguages, CancellationToken ct)
    {
        var names = installedLanguages.Distinct(StringComparer.OrdinalIgnoreCase).Select(VoicePackageRecords.NormalizeField)
            .Select(field => field switch
            {
                "zh-cn" => "Chinese",
                "en-us" => "English(US)",
                "ja-jp" => "Japanese",
                "ko-kr" => "Korean",
                _ => null,
            }).OfType<string>().ToArray();
        if (names.Length == 0) return;
        var config = _activeGameConfig ??= await HoYoPlayApiService.GetGameConfigAsync(gameBiz, ct);
        var relativePath = VoicePackageRecords.GetRelativePath(gameBiz, config);
        if (relativePath == null) return;
        var path = HoYoPlayApiService.ResolveSafeChildPath(installPath, relativePath);
        if (path == null || !CrossServerReuseService.IsSafePath(installPath, path))
            throw new IOException("官方语音配置路径无效。");
        var existing = File.Exists(path) ? await File.ReadAllLinesAsync(path, ct) : Array.Empty<string>();
        var languages = existing.Concat(names).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (existing.SequenceEqual(languages, StringComparer.OrdinalIgnoreCase)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllLinesAsync(temporary, languages, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
        }
        finally { TryDeleteFile(temporary); }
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

    private async Task CompletePredownloadAsync(
        string gameBiz,
        string installPath,
        string? localVersion,
        string? targetVersion,
        GameDownloadMode mode,
        IEnumerable<PredownloadCacheEntry> cacheEntries,
        IReadOnlyCollection<string> languages,
        CancellationToken ct)
    {
        StopSpeedTracking();
        StatusText = "正在确认预下载缓存…";
        State = GameInstallState.Verifying;
        var entries = cacheEntries.DistinctBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var entry in entries)
        {
            var path = HoYoPlayApiService.ResolveSafeChildPath(installPath, entry.RelativePath);
            if (path == null || !CrossServerReuseService.IsSafePath(installPath, path) ||
                !await FileHashing.MatchesAsync(path, entry.Size, entry.MD5, ct))
                throw new IOException("预下载资源缺失或校验失败。");
        }

        if (entries.Count == 0)
            throw new IOException("预下载没有生成可验证的缓存文件，已拒绝写入完成标记。");

        ct.ThrowIfCancellationRequested();
        PredownloadMarkerService.Commit(new PredownloadMarker
        {
            GameBiz = gameBiz,
            InstallPath = GameInstallCoordinator.NormalizePath(installPath),
            LocalVersion = localVersion ?? "",
            TargetVersion = targetVersion ?? "",
            Mode = mode,
            UsesSophonCacheIds = mode == GameDownloadMode.Patch,
            Languages = languages.Where(x => !string.IsNullOrWhiteSpace(x)).ToList(),
            Entries = entries,
        });
        StatusText = "预下载完成";
        ProgressPercent = 100;
        State = GameInstallState.Finished;
    }

    private static void CleanupTempFiles(string installPath)
    {
        try
        {
            var files = Directory.EnumerateFiles(installPath, "*_tmp", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            });
            foreach (var file in files)
            {
                var folder = Path.GetRelativePath(installPath, file).Split(Path.DirectorySeparatorChar)[0];
                if (!folder.Equals("ldiff", StringComparison.OrdinalIgnoreCase) &&
                    !folder.Equals("chunk", StringComparison.OrdinalIgnoreCase))
                    TryDeleteFile(file);
            }
        }
        catch (IOException ex) { Logger.Debug(ex.Message, "Install"); }
        catch (UnauthorizedAccessException ex) { Logger.Debug(ex.Message, "Install"); }
    }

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
        State = GameInstallState.Preparing;
        StatusText = $"正在获取 {audioField} 音频包清单...";
        ErrorText = "";

        try
        {
            audioField = VoicePackageRecords.NormalizeField(audioField)
                ?? throw new ArgumentException("不支持该语音语言。", nameof(audioField));
            var localVersion = await GameStateService.GetLocalVersionAsync(gameBiz, installPath, token)
                ?? throw new IOException("请先安装游戏，再添加语音包。");
            var branch = await HoYoPlayApiService.GetGameBranchAsync(gameBiz, token);
            _activeGameConfig = await HoYoPlayApiService.GetGameConfigAsync(gameBiz, token);
            var plan = branch?.Main is { } main && Version.TryParse(main.Tag, out var latest) && latest == localVersion
                ? await HoYoPlayApiService.ResolveChunkDownloadPlanAsync(gameBiz, main, installPath, "",
                    status => { StatusText = status; }, token, includeAudioManifests: true,
                    audioManifestFields: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { audioField },
                    selection: await SophonResourceSelection.ReadAsync(main, installPath, _activeGameConfig, token),
                    audioOnly: true)
                : null;
            var audioFiles = plan?.Files.Where(f => HoYoPlayApiService.GetAudioManifestLanguage(f.ManifestField) == audioField).ToList();
            if (plan == null || audioFiles is not { Count: > 0 })
            {
                await InstallStandaloneVoicePackageAsync(gameBiz, installPath, audioField, localVersion, token);
                return;
            }
            _activeLease?.SetVersions(GameStateService.GetLocalVersion(installPath)?.ToString(), plan.Version);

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
                await WriteVoiceStateAsync(gameBiz, installPath, new[] { audioField }, token);
                State = GameInstallState.Finished; StatusText = $"{audioField} 语音包校验完成";
                ProgressPercent = 100; return;
            }

            long remainingBytes = toDownload.Sum(f => f.Chunks.Sum(c => c.CompressedSize));
            InstallSpaceService.EnsureEnough(InstallSpaceService.EstimateChunkRemainder(audioPlan));
            _totalBytes = remainingBytes; _downloadedBytes = 0;
            StatusText = $"正在下载 {audioField} ({FormatBytes(remainingBytes)})...";
            State = GameInstallState.Downloading;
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
            await WriteVoiceStateAsync(gameBiz, installPath, new[] { audioField }, token);
            State = GameInstallState.Finished; StatusText = $"{audioField} 音频包安装完成"; ProgressPercent = 100;
        }
        catch (OperationCanceledException) { State = _stopRequested ? GameInstallState.Stopped : GameInstallState.Paused; StatusText = _stopRequested ? "已停止" : "已暂停"; StopSpeedTracking(); }
        catch (Exception ex) { Logger.Error($"Audio download failed: {ex}", "Install"); State = GameInstallState.Error; ErrorText = ex.Message; StopSpeedTracking(); }
        finally { CleanupCancelledDownload(ownsLease: true); }
    }

    private async Task InstallStandaloneVoicePackageAsync(string gameBiz, string installPath, string field, Version localVersion, CancellationToken ct)
    {
        var resource = (await HoYoPlayApiService.GetGamePackageAsync(gameBiz, ct))?.Main?.Major;
        if (resource == null || !Version.TryParse(resource.Version, out var available) || available != localVersion)
            throw new IOException("没有与本地游戏版本匹配的语音包，请先更新游戏。");
        var packages = resource.AudioPackages?.Where(p => p.Language is { Length: > 0 } language &&
            VoicePackageRecords.NormalizeField(language) == field).ToArray();
        if (packages is not { Length: > 0 }) throw new IOException($"当前版本未提供 {field} 语音包。");
        var cache = Path.Combine(installPath, ".glp-audio-cache", field);
        if (!CrossServerReuseService.IsSafePath(installPath, cache)) throw new IOException("语音包缓存路径无效。");
        Directory.CreateDirectory(cache);
        var archives = new List<string>(packages.Length);
        InstallSpaceService.EnsureEnough(InstallSpaceService.Estimate(installPath, packages.Sum(p => p.Size),
            packages.Sum(p => Math.Max(0, p.DecompressedSize))));
        State = GameInstallState.Downloading;
        _totalBytes = packages.Sum(p => p.Size);
        _downloadedBytes = 0;
        StartSpeedTracking();
        foreach (var package in packages)
        {
            var path = Path.Combine(cache, GetPackageFileName(package));
            if (!CrossServerReuseService.IsSafePath(installPath, path)) throw new IOException("语音包缓存路径无效。");
            await DownloadFileSimpleAsync(_httpClients[0], package.Url, path, package.Size, package.MD5, ct);
            archives.Add(path);
        }
        StopSpeedTracking();
        State = GameInstallState.Extracting;
        StatusText = $"正在安装 {field} 语音包…";
        await ArchiveInstallService.ExtractAsync(archives, installPath, ct, applyDiff: false);
        await WriteVoiceStateAsync(gameBiz, installPath, new[] { field }, ct);
        foreach (var archive in archives) TryDeleteFile(archive);
        State = GameInstallState.Finished;
        StatusText = $"{field} 语音包安装完成";
        ProgressPercent = 100;
    }

    public static List<AudioPackInfo> GetAudioPackStatus(string installPath, GameProfile? profile = null, GameBiz? biz = null)
        => GetAudioPackStatus(installPath, profile, biz, null);

    /// <summary>Reads the official voice record when present, with a fallback for older installs.</summary>
    internal static List<AudioPackInfo> GetAudioPackStatus(string installPath, GameProfile? profile, GameBiz? biz,
        GameLaunchConfig? config)
    {
        var packs = new[]
        {
            new AudioPackDefinition("zh-cn", "Chinese (zh-cn)", "Audio_Chinese_pkg_version", "Cn", new[] { "Chinese(PRC)", "Chinese", "zh-cn", "zh_cn" }),
            new AudioPackDefinition("en-us", "English (en-us)", "Audio_English(US)_pkg_version", "En", new[] { "English(US)", "English", "en-us", "en_us" }),
            new AudioPackDefinition("ja-jp", "Japanese (ja-jp)", "Audio_Japanese_pkg_version", "Jp", new[] { "Japanese", "ja-jp", "ja_jp" }),
            new AudioPackDefinition("ko-kr", "Korean (ko-kr)", "Audio_Korean_pkg_version", "Kr", new[] { "Korean", "ko-kr", "ko_kr" }),
        };
        var installed = VoicePackageRecords.ReadInstalledLanguages(installPath, biz?.Value, config);
        if (installed != null) return BuildStatus(installed);
        installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dataDirs = GetAudioScanDataDirs(installPath, profile, biz).ToArray();
        foreach (var pack in packs)
        {
            if (dataDirs.Prepend(installPath).Any(root => HasAudioPackageFiles(installPath, root, pack.PackageVersionFileName)))
                installed.Add(pack.Field);
        }

        var search = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 10,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        var audioExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pck", ".bnk", ".wem", ".blk", ".acb", ".awb", ".ogg", ".opus", ".wav", ".pkg",
        };
        string[] audioDirectories =
        {
            "StreamingAssets/Audio", "StreamingAssets/AudioAssets", "StreamingAssets/AudioPackage",
            "Persistent/Audio", "Persistent/AudioAssets",
        };
        foreach (string dataDir in dataDirs)
        foreach (string subdir in audioDirectories)
        {
            if (installed.Count == packs.Length) break;
            string root = Path.Combine(dataDir, subdir);
            if (!Directory.Exists(root) || !CrossServerReuseService.IsSafePath(installPath, root)) continue;
            bool isZenless = Path.GetFileName(dataDir).Equals("ZenlessZoneZero_Data", StringComparison.OrdinalIgnoreCase);
            try
            {
                foreach (string file in Directory.EnumerateFiles(root, "*", search))
                {
                    if (!audioExtensions.Contains(Path.GetExtension(file))) continue;
                    string relative = Path.GetRelativePath(root, file);
                    var zenlessFolder = isZenless ? GetZenlessVoiceFolder(relative) : null;
                    foreach (var pack in packs)
                    {
                        if (installed.Contains(pack.Field) ||
                            (!string.Equals(zenlessFolder, pack.ShortFolder, StringComparison.OrdinalIgnoreCase)
                             && !ContainsAudioMarker(relative, pack.FileMarkers))) continue;
                        if (new FileInfo(file).Length > 0) installed.Add(pack.Field);
                    }
                    if (installed.Count == packs.Length) break;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return BuildStatus(installed);

        List<AudioPackInfo> BuildStatus(HashSet<string> languages) => packs.Select(pack => new AudioPackInfo
        {
            Field = pack.Field, DisplayName = pack.DisplayName, IsInstalled = languages.Contains(pack.Field),
        }).ToList();
    }

    private static IEnumerable<string> GetAudioScanDataDirs(string installPath, GameProfile? profile, GameBiz? biz)
    {
        var names = new[] { "YuanShen_Data", "GenshinImpact_Data", "StarRail_Data", "ZenlessZoneZero_Data", "BH3_Data" };
        if (profile != null && biz != null) names = new[] { profile.GetDataFolder(biz.Value) };
        return names.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => Path.Combine(installPath, name)).Where(Directory.Exists);
    }

    private sealed record AudioPackDefinition(string Field, string DisplayName, string PackageVersionFileName,
        string ShortFolder, string[] FileMarkers);

    private static string? GetZenlessVoiceFolder(string relativePath)
    {
        // The base package ships External_* and placeholder packs for languages
        // that were never installed. A numbered .pck belongs to the voice data.
        string stem = Path.GetFileNameWithoutExtension(relativePath);
        return Path.GetExtension(relativePath).Equals(".pck", StringComparison.OrdinalIgnoreCase) &&
            stem.Length > 0 && stem.All(char.IsAsciiDigit)
            ? Path.GetFileName(Path.GetDirectoryName(relativePath)) : null;
    }

    private static bool HasAudioPackageFiles(string installPath, string markerRoot, string packageVersionFileName)
    {
        var manifest = Path.Combine(markerRoot, packageVersionFileName);
        if (!File.Exists(manifest) || !CrossServerReuseService.IsSafePath(installPath, manifest)) return false;
        try
        {
            foreach (string row in File.ReadLines(manifest).Take(16))
            {
                var entry = System.Text.Json.JsonSerializer.Deserialize<Models.HoYoPlay.PkgVersionItem>(row);
                if (entry == null || string.IsNullOrWhiteSpace(entry.RemoteName) || entry.FileSize <= 0) continue;
                var resource = HoYoPlayApiService.ResolveSafeChildPath(installPath, entry.RemoteName);
                if (resource != null && CrossServerReuseService.IsSafePath(installPath, resource)
                    && File.Exists(resource) && new FileInfo(resource).Length == entry.FileSize)
                    return true;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (System.Text.Json.JsonException) { }
        return false;
    }

    private static bool ContainsAudioMarker(string value, string[] markers)
    {
        foreach (string marker in markers)
        {
            int start = 0;
            while ((start = value.IndexOf(marker, start, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                int end = start + marker.Length;
                if ((start == 0 || !char.IsLetterOrDigit(value[start - 1])) &&
                    (end == value.Length || !char.IsLetterOrDigit(value[end]))) return true;
                start = end;
            }
        }
        return false;
    }

    private static string FormatSpeed(long bps) { const double KB = 1024, MB = 1024 * 1024; return bps >= MB ? $"{bps / MB:F1} MB/s" : bps >= KB ? $"{bps / KB:F1} KB/s" : $"{bps} B/s"; }
    private static string FormatBytes(long b) { const double KB = 1024, MB = 1024 * 1024, GB = 1024.0 * 1024 * 1024; return b >= GB ? $"{b / GB:F2} GB" : b >= MB ? $"{b / MB:F1} MB" : b >= KB ? $"{b / KB:F1} KB" : $"{b} B"; }
    private static string FormatRemainingTime(long remainingBytes, double bytesPerSecond)
    {
        if (remainingBytes <= 0 || bytesPerSecond <= 0) return "";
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
