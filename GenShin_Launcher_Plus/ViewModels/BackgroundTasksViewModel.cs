using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.Runtime;

namespace GenShin_Launcher_Plus.ViewModels;

public sealed class BackgroundTaskRow : ObservableObject
{
    private GameInstallTaskSnapshot _snapshot;

    public BackgroundTaskRow(GameInstallTaskSnapshot snapshot) => _snapshot = snapshot;

    public GameInstallTaskSnapshot Snapshot => _snapshot;
    public Guid TaskId => _snapshot.TaskId;
    public string DisplayName => GameLabel(new GameBiz(_snapshot.Identity.GameBiz));
    public string OperationText => _snapshot.Identity.Operation switch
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

    public string StateText => _snapshot.IsWaitingForGame ? "等待游戏退出" : _snapshot.State switch
    {
        CoordinatedTaskState.Queued => "排队中",
        CoordinatedTaskState.Preparing => "准备中",
        CoordinatedTaskState.Downloading => "下载中",
        CoordinatedTaskState.ApplyingPatch => "应用补丁",
        CoordinatedTaskState.Extracting => "解压中",
        CoordinatedTaskState.Verifying => "校验中",
        CoordinatedTaskState.Paused => "已暂停",
        CoordinatedTaskState.Stopping => "停止中",
        CoordinatedTaskState.Failed => "失败，可继续",
        CoordinatedTaskState.Completed => "已完成",
        CoordinatedTaskState.Cancelled => "已取消",
        _ => "未知状态",
    };

    public double Progress => Math.Clamp(_snapshot.Progress, 0, 100);
    public bool IsProgressIndeterminate => !_snapshot.IsWaitingForGame &&
        _snapshot.State is CoordinatedTaskState.Queued or CoordinatedTaskState.Preparing;
    public string ProgressText => IsProgressIndeterminate ? "" : $"{Progress:F0}%";
    public string TransferDetail => _snapshot.TransferDetail;
    public string StatusText => string.IsNullOrWhiteSpace(_snapshot.Error)
        ? _snapshot.Status
        : _snapshot.Status + " · " + _snapshot.Error;
    public string PathText => _snapshot.Identity.InstallPath;
    public string VersionText
    {
        get
        {
            string source = _snapshot.Identity.SourceVersion ?? (_snapshot.Identity.Operation == GameInstallOperation.Install ? "未安装" : "本地版本未记录");
            string target = string.IsNullOrWhiteSpace(_snapshot.Identity.TargetVersion) ? "正在获取目标版本" : _snapshot.Identity.TargetVersion;
            return source == target ? target : $"{source} → {target}";
        }
    }

    public string UpdatedText => _snapshot.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public bool IsProgressVisible => _snapshot.State is not CoordinatedTaskState.Completed
        and not CoordinatedTaskState.Cancelled;
    public bool CanPause => _snapshot.State is CoordinatedTaskState.Queued
        or CoordinatedTaskState.Preparing
        or CoordinatedTaskState.Downloading
        or CoordinatedTaskState.ApplyingPatch
        or CoordinatedTaskState.Extracting
        or CoordinatedTaskState.Verifying;
    public bool CanResume => _snapshot.State is CoordinatedTaskState.Paused or CoordinatedTaskState.Failed;
    public bool CanCancel => CanPause || _snapshot.State is CoordinatedTaskState.Paused or CoordinatedTaskState.Failed;
    public bool CanRemove => !_snapshot.IsOwner && _snapshot.State is CoordinatedTaskState.Completed or CoordinatedTaskState.Cancelled;

    public void Update(GameInstallTaskSnapshot snapshot)
    {
        _snapshot = snapshot;
        OnPropertyChanged(nameof(Snapshot));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(OperationText));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(IsProgressIndeterminate));
        OnPropertyChanged(nameof(TransferDetail));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(PathText));
        OnPropertyChanged(nameof(VersionText));
        OnPropertyChanged(nameof(UpdatedText));
        OnPropertyChanged(nameof(IsProgressVisible));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanResume));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanRemove));
    }

    public static string GameLabel(GameBiz biz)
    {
        string game = GameProfiles.FindById(biz.Game)?.DisplayName ?? biz.Game;
        string server = biz.Server switch
        {
            "cn" => "国服",
            "global" => "国际服",
            "bilibili" => "B服",
            "os" => "美服",
            "jp" => "日服",
            "kr" => "韩服",
            "asia" => "亚服",
            _ => biz.Server,
        };
        return string.IsNullOrWhiteSpace(server) ? game : $"{game} · {server}";
    }
}

public sealed class BackgroundRunningGameRow
{
    public BackgroundRunningGameRow(RunningGameInfo game) => Game = game;

    public RunningGameInfo Game { get; }
    public string DisplayName => Game.DisplayName;
    public string DetailText => Game.DetailText;
    public string PathText => string.IsNullOrWhiteSpace(Game.ExecutablePath) ? "可执行文件路径不可用" : Game.ExecutablePath!;
    public string WindowText => string.IsNullOrWhiteSpace(Game.WindowTitle) ? "窗口标题不可用" : Game.WindowTitle!;
}

/// <summary>Task queue and running-game view model backed by the shared runtime services.</summary>
public sealed class BackgroundTasksViewModel : ObservableObject, IDisposable
{
    private readonly GameInstallCoordinator _coordinator;
    private readonly GameInstallService _installService;
    private readonly RunningGameService _runningGames;
    private readonly OverlayService? _overlay;
    private readonly ILauncherSession _session;
    private readonly SemaphoreSlim _controlGate = new(1, 1);
    private bool _disposed;
    private bool _autoOpen;
    private BackgroundTaskRow? _selectedTask;
    private BackgroundRunningGameRow? _selectedRunningGame;
    private string _statusText = "任务页已连接到共享安装队列。";
    private string _errorText = string.Empty;

    public BackgroundTasksViewModel(
        GameInstallCoordinator coordinator,
        GameInstallService installService,
        RunningGameService runningGames,
        ILauncherSession session,
        OverlayService? overlay = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _installService = installService ?? throw new ArgumentNullException(nameof(installService));
        _runningGames = runningGames ?? throw new ArgumentNullException(nameof(runningGames));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _overlay = overlay;
        _autoOpen = _session.Data.GetBackgroundTasksAutoOpen();

        RefreshCommand = new RelayCommand(Refresh);
        PauseTaskCommand = new AsyncRelayCommand<BackgroundTaskRow>(row => ControlTaskAsync(row, "pause"));
        ResumeTaskCommand = new AsyncRelayCommand<BackgroundTaskRow>(row => ControlTaskAsync(row, "continue"));
        CancelTaskCommand = new AsyncRelayCommand<BackgroundTaskRow>(row => ControlTaskAsync(row, "stop"));
        RemoveTaskCommand = new RelayCommand<BackgroundTaskRow>(row =>
        {
            if (row is not null && _coordinator.RemoveFinishedTask(row.TaskId)) RefreshTasks();
        });
        OpenOverlayCommand = new RelayCommand<BackgroundRunningGameRow>(OpenOverlay);

        _coordinator.TaskChanged += Coordinator_TaskChanged;
        _runningGames.Registry.GameStarted += RunningGameRegistry_Changed;
        _runningGames.Registry.GameExited += RunningGameRegistry_Changed;
        Refresh();
    }

    public string Title => "后台任务管理";
    public string Description => "统一查看安装、更新、预下载、校验、修复与语音包任务，并跟踪当前运行中的游戏。";
    public string ScopeText => "任务状态来自共享安装协调器；同一安装目录始终只有一个写入者，暂停会保留已完成的缓存与文件。";

    public ObservableCollection<BackgroundTaskRow> Tasks { get; } = new();
    public ObservableCollection<BackgroundRunningGameRow> RunningGames { get; } = new();
    public bool HasTasks => Tasks.Count > 0;
    public bool HasRunningGames => RunningGames.Count > 0;
    public int ActiveTaskCount => Tasks.Count(x => x.CanPause || x.CanResume);
    public string TaskSummaryText => HasTasks
        ? $"共 {Tasks.Count} 项任务 · {ActiveTaskCount} 项需要关注"
        : "当前没有安装任务";
    public string RunningSummaryText => HasRunningGames
        ? $"当前发现 {RunningGames.Count} 个运行中的游戏"
        : "未发现运行中的游戏";

    public BackgroundTaskRow? SelectedTask
    {
        get => _selectedTask;
        set => SetProperty(ref _selectedTask, value);
    }

    public BackgroundRunningGameRow? SelectedRunningGame
    {
        get => _selectedRunningGame;
        set => SetProperty(ref _selectedRunningGame, value);
    }

    public bool AutoOpen
    {
        get => _autoOpen;
        set
        {
            if (!SetProperty(ref _autoOpen, value)) return;
            _session.Data.SetBackgroundTasksAutoOpen(value);
            StatusText = value ? "已开启：启动游戏后自动打开后台任务页。" : "已关闭自动打开后台任务页。";
        }
    }

    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string ErrorText { get => _errorText; private set => SetProperty(ref _errorText, value); }
    public string ExclusiveNoteText => "同一安装目录只允许一个任务写入；安装、更新、校验、修复和卸载共用路径锁，跨进程任务也会显示在这里。";

    public ICommand? BackCommand { get; set; }
    public ICommand RefreshCommand { get; }
    public ICommand PauseTaskCommand { get; }
    public ICommand ResumeTaskCommand { get; }
    public ICommand CancelTaskCommand { get; }
    public ICommand RemoveTaskCommand { get; }
    public ICommand OpenOverlayCommand { get; }

    public void Refresh()
    {
        if (_disposed) return;
        try
        {
            RefreshTasks();
            RefreshRunningGames();
            ErrorText = string.Empty;
            StatusText = "任务与运行中游戏状态已刷新。";
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            StatusText = "刷新后台任务失败。";
        }
    }

    public void RefreshTasks()
    {
        var selectedId = SelectedTask?.TaskId;
        Tasks.Clear();
        foreach (var snapshot in _coordinator.Tasks.OrderByDescending(x => x.UpdatedAt))
            Tasks.Add(new BackgroundTaskRow(snapshot));
        SelectedTask = selectedId is Guid id ? Tasks.FirstOrDefault(x => x.TaskId == id) : Tasks.FirstOrDefault();
        NotifyTaskSummary();
    }

    public void RefreshRunningGames()
    {
        _runningGames.PollOnce();
        var selectedId = SelectedRunningGame?.Game.IdentityKey;
        RunningGames.Clear();
        foreach (var game in _runningGames.Registry.All)
            RunningGames.Add(new BackgroundRunningGameRow(game));
        SelectedRunningGame = selectedId is not null
            ? RunningGames.FirstOrDefault(x => x.Game.IdentityKey == selectedId)
            : RunningGames.FirstOrDefault();
        OnPropertyChanged(nameof(HasRunningGames));
        OnPropertyChanged(nameof(RunningSummaryText));
    }

    public async Task ControlTaskAsync(BackgroundTaskRow? row, string command)
    {
        if (_disposed || row is null) return;
        await _controlGate.WaitAsync().ConfigureAwait(true);
        try
        {
            ErrorText = string.Empty;
            var result = await _coordinator.ControlAsync(row.TaskId, command).ConfigureAwait(true);
            if (result.Success && command == "stop" && MatchesActiveWorker(row) && _installService.CanContinue)
            {
                if (await _installService.ControlWorkerAsync(command).ConfigureAwait(true) is null)
                    _installService.Stop();
            }
            if (!result.Success && MatchesActiveWorker(row))
            {
                if (command == "continue")
                {
                    if (_installService.CanContinue)
                    {
                        await _installService.ContinueAsync().ConfigureAwait(true);
                        result = new GameInstallControlResult(true);
                    }
                }
                else if (await _installService.ControlWorkerAsync(command).ConfigureAwait(true) is { } workerResult)
                {
                    result = workerResult;
                }
                else if (command == "stop" && (_installService.State is GameInstallState.Stopped or GameInstallState.Paused))
                {
                    result = new GameInstallControlResult(true);
                }
            }

            if (!result.Success)
            {
                ErrorText = ControlError(command, result.Error);
                StatusText = "任务控制未执行。";
                return;
            }

            StatusText = command switch
            {
                "pause" => "已请求暂停任务，当前进度与缓存会保留。",
                "continue" => "已请求继续任务。",
                _ => "已请求取消任务，停止写入后清理下载中间文件。",
            };
            RefreshTasks();
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            StatusText = "任务控制失败。";
        }
        finally
        {
            _controlGate.Release();
        }
    }

    public void OpenOverlay(BackgroundRunningGameRow? row)
    {
        if (row is not null) _runningGames.Registry.SetForeground(row.Game);
        if (_overlay is null)
        {
            StatusText = "浮层服务尚未连接。";
            return;
        }
        bool opened = _overlay.TryOpen();
        StatusText = _overlay.StatusText;
        if (!opened) ErrorText = _overlay.StatusText;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _coordinator.TaskChanged -= Coordinator_TaskChanged;
        _runningGames.Registry.GameStarted -= RunningGameRegistry_Changed;
        _runningGames.Registry.GameExited -= RunningGameRegistry_Changed;
        _controlGate.Dispose();
    }

    private void Coordinator_TaskChanged(object? sender, GameInstallTaskSnapshot snapshot)
        => OnUi(() => ApplyTaskSnapshot(snapshot));

    private void RunningGameRegistry_Changed(object? sender, RunningGameInfo game)
        => OnUi(RefreshRunningGames);

    private void ApplyTaskSnapshot(GameInstallTaskSnapshot snapshot)
    {
        if (_disposed) return;
        var row = Tasks.FirstOrDefault(x => x.TaskId == snapshot.TaskId);
        if (row is null)
        {
            Tasks.Insert(0, new BackgroundTaskRow(snapshot));
        }
        else
        {
            row.Update(snapshot);
            int index = Tasks.IndexOf(row);
            if (index > 0) Tasks.Move(index, 0);
        }
        NotifyTaskSummary();
    }

    private void NotifyTaskSummary()
    {
        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(ActiveTaskCount));
        OnPropertyChanged(nameof(TaskSummaryText));
    }

    private bool MatchesActiveWorker(BackgroundTaskRow row)
        => !string.IsNullOrWhiteSpace(_installService.ActiveGameBiz)
            && string.Equals(_installService.ActiveGameBiz, row.Snapshot.Identity.GameBiz, StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                GameInstallCoordinator.NormalizePath(_installService.ActiveInstallPath),
                row.Snapshot.Identity.Key,
                StringComparison.OrdinalIgnoreCase);

    private static string ControlError(string command, string? error)
    {
        if (error == "task_not_active") return "任务控制器已退出，无法控制该任务。";
        if (error == "task_not_paused_or_failed") return "只有暂停或失败的任务可以继续。";
        return string.IsNullOrWhiteSpace(error) ? $"无法执行任务{command}操作。" : error;
    }

    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }
}
