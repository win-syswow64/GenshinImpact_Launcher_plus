using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.IService;
using GenShin_Launcher_Plus.Views;
using Microsoft.Win32;

namespace GenShin_Launcher_Plus.ViewModels
{
    public class MainWindowViewModel : ObservableObject
    {
        private readonly MainWindow _main;
        private readonly ILaunchService _launchService;
        private readonly ILauncherSession _session;
        private readonly GameServerSwitchService _serverSwitchService;
        private readonly GameUninstallService _uninstallService;
        private readonly Func<MainWindow, MainWindowViewModel, IMainWindowService> _mainServiceFactory;
        private readonly ILauncherNavigationService _navigationService;
        private GameBiz _navigationGameBiz;
        private readonly IRegistryService _registryService;
        private readonly IUserDataService _userDataService;
        private readonly Service.Library.PlayTimeService _playTimeService;
        private readonly DispatcherTimer _bannerTimer;

        public MainWindowViewModel(
            MainWindow main,
            IUpdateService updateService,
            ILaunchService launchService,
            LoadProgramCore loadProgramCore,
            ILauncherSession session,
            GameInstallService installService,
            GameServerSwitchService serverSwitchService,
            Func<MainWindow, MainWindowViewModel, IMainWindowService> mainServiceFactory,
            ILauncherNavigationService navigationService,
            GameUninstallService? uninstallService = null,
            IRegistryService? registryService = null,
            IUserDataService? userDataService = null,
            Service.Library.PlayTimeService? playTimeService = null)
        {
            _main = main;
            _session = session;
            _serverSwitchService = serverSwitchService;
            _uninstallService = uninstallService ?? new GameUninstallService(session);
            _mainServiceFactory = mainServiceFactory;
            _navigationService = navigationService;
            _navigationGameBiz = session.Data.ActiveBiz;
            _registryService = registryService ?? new RegistryService();
            _userDataService = userDataService ?? new UserDataService();
            _playTimeService = playTimeService ?? new Service.Library.PlayTimeService();
            _bannerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _bannerTimer.Tick += (_, _) => ShowNextGameBanner();
            _navigationService.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ILauncherNavigationService.CurrentPage))
                {
                    OnPropertyChanged(nameof(CurrentPage));
                    OnPropertyChanged(nameof(ShowShellTaskIndicator));
                    OnPropertyChanged(nameof(OverlayVisible));
                    OnPropertyChanged(nameof(CanRunGame));
                    OnPropertyChanged(nameof(CurrentSection));
                }
            };
            loadProgramCore.LoadLanguageCore();
            _ = updateService.ShowUpdateAsync(main);
            MainService = _mainServiceFactory(main, this);

            ExitProgramCommand = new RelayCommand(ExitProgram);
            MainMinimizedCommand = new RelayCommand(MainMinimized);
            MainMaximizedCommand = new RelayCommand(ToggleWindowState);
            OpenAboutCommand = new RelayCommand(OpenAbout);
            OpenQQGroupUrlCommand = new RelayCommand(() => FileHelper.OpenUrl("https://qm.qq.com/q/UZWuLb38om"));
            OpenImagesDirectoryCommand = new RelayCommand(OpenImagesDirectory);
            ToggleSidebarCommand = new RelayCommand(ToggleSidebar);
            _launchService = launchService;
            _launchService.ReadUserList();
            InstallService = installService;

            // Propagate install service property changes to our derived properties
            InstallService.PropertyChanged += (_, e) =>
            {
                switch (e.PropertyName)
                {
                    case nameof(GameInstallService.IsInstalling):
                    case nameof(GameInstallService.IsTaskVisible):
                    case nameof(GameInstallService.CanPause):
                    case nameof(GameInstallService.CanContinue):
                    case nameof(GameInstallService.State):
                    case nameof(GameInstallService.StateText):
                    case nameof(GameInstallService.Operation):
                    case nameof(GameInstallService.OperationText):
                    case nameof(GameInstallService.ActiveGameBiz):
                        OnPropertyChanged(nameof(ActionButtonText));
                        OnPropertyChanged(nameof(ActionButtonEnabled));
                        OnPropertyChanged(nameof(ShowProgressPanel));
                        OnPropertyChanged(nameof(ShowShellTaskIndicator));
                        OnPropertyChanged(nameof(ShowPreDownloadButton));
                        OnPropertyChanged(nameof(InstallStatusTitle));
                        OnPropertyChanged(nameof(InstallCompactTitle));
                        OnPropertyChanged(nameof(InstallControlText));
                        OnPropertyChanged(nameof(CanToggleInstallPause));
                        OnPropertyChanged(nameof(CanStopInstall));
                        OnPropertyChanged(nameof(InstallDetailText));
                        OnPropertyChanged(nameof(InstallProgressLabel));
                        OnPropertyChanged(nameof(IsInstallProgressIndeterminate));
                        OnPropertyChanged(nameof(CanVerifyGame));
                        OnPropertyChanged(nameof(CanRepairGame));
                        OnPropertyChanged(nameof(CanUninstallGame));
                        OnPropertyChanged(nameof(CanChangeGameSelection));
                        OnPropertyChanged(nameof(VersionStatusText));
                        break;
                    case nameof(GameInstallService.ProgressPercent):
                    case nameof(GameInstallService.ProgressText):
                    case nameof(GameInstallService.DownloadSpeedText):
                    case nameof(GameInstallService.BytesProgressText):
                    case nameof(GameInstallService.RemainingTimeText):
                    case nameof(GameInstallService.VerificationSummary):
                    case nameof(GameInstallService.ErrorText):
                    case nameof(GameInstallService.StatusText):
                        // These bind directly, but also update button text
                        OnPropertyChanged(nameof(ActionButtonText));
                        OnPropertyChanged(nameof(InstallStatusTitle));
                        OnPropertyChanged(nameof(InstallDetailText));
                        OnPropertyChanged(nameof(InstallProgressLabel));
                        OnPropertyChanged(nameof(IsInstallProgressIndeterminate));
                        break;
                }
            };

            NavigateHomeCommand = new RelayCommand(NavigateHome);
            NavigateSettingsCommand = new RelayCommand(_navigationService.NavigateGameSettings);
            NavigateUsersCommand = new RelayCommand(_navigationService.NavigateUsers);
            NavigateLibraryCommand = new RelayCommand(_navigationService.NavigateLibrary);
            NavigateFeaturesCommand = new RelayCommand<string>(area => _navigationService.NavigateFeatures(area ?? "all"));
            OpenFeatureCommand = new RelayCommand<string>(destination => _navigationService.OpenFeature(destination ?? "home"));
            NavigateProgramSettingsCommand = new RelayCommand(_navigationService.NavigateProgramSettings);
            OpenGameSettingsCommand = new RelayCommand(_navigationService.OpenGameSettingsDialog);
            OpenPlayTimeStatisticsCommand = new RelayCommand(() =>
            {
                var dialog = new PlayTimeStatisticsWindow { Owner = _main };
                dialog.ShowDialog();
                RefreshTotalPlayTime();
            });
            RunGameCommand = new AsyncRelayCommand(RunGameOrInstallAsync);
            SelectGameCommand = new RelayCommand<string>(SelectGame);
            InstallGameCommand = new AsyncRelayCommand(InstallGameAsync);
            UpdateGameCommand = new AsyncRelayCommand(UpdateGameAsync);
            PreDownloadCommand = new AsyncRelayCommand(PreDownloadAsync);
            CancelInstallCommand = new AsyncRelayCommand(CancelInstallAsync);
            ContinueInstallCommand = new AsyncRelayCommand(ContinueInstallAsync);
            ToggleInstallPauseCommand = new AsyncRelayCommand(ToggleInstallPauseAsync);
            StopInstallCommand = new AsyncRelayCommand(StopInstallAsync);
            OpenInstallTaskDetailsCommand = new RelayCommand(() => _navigationService.OpenFeature("background-tasks"));
            VerifyGameCommand = new AsyncRelayCommand(VerifyGameAsync);
            RepairGameCommand = new AsyncRelayCommand(RepairGameAsync);
            UninstallGameCommand = new AsyncRelayCommand(UninstallGameAsync);
            OpenGameNewsCommand = new RelayCommand<GameNewsItem>(OpenGameNews);
            OpenGameBannerCommand = new RelayCommand(OpenGameBanner);
            OpenGameNoticeCommand = new RelayCommand(OpenGameNotice);
            OpenReservationCommand = new RelayCommand(OpenReservation);
            PreviousGameBannerCommand = new RelayCommand(ShowPreviousGameBanner);
            NextGameBannerCommand = new RelayCommand(ShowNextGameBanner);
            SelectGameNewsCategoryCommand = new RelayCommand<string>(SelectGameNewsCategory);
            RefreshGameNewsCommand = new AsyncRelayCommand(RefreshGameNewsAsync);
            ToggleQuickBarPinCommand = new RelayCommand(() => IsQuickBarPinned = !IsQuickBarPinned);
            ApplySelectedGameAccountCommand = new RelayCommand(() =>
            {
                if (CanApplySelectedAccount) ApplyAccount(_accountOptions[SelectedAccountIndex]);
            });
            SwitchGameAccountCommand = new RelayCommand<UserListModel>(account =>
            {
                if (account == null) return;
                var target = QuickSwitchAccounts.FirstOrDefault(x => x.UserName == account.UserName && x.GameBiz == account.GameBiz);
                if (target != null) ApplyAccount(target);
            });
            languages.PropertyChanged += (_, _) =>
            {
                Title = "GenShin Launcher Plus";
                OnPropertyChanged(nameof(ActionButtonText));
                OnPropertyChanged(nameof(ServerDisplayNames));
                OnPropertyChanged(nameof(CurrentServerDisplay));
                OnPropertyChanged(nameof(CurrentGameDisplayName));
                OnPropertyChanged(nameof(VersionStatusText));
                OnPropertyChanged(nameof(ProgramVersionText));
                OnPropertyChanged(nameof(InstallStatusTitle));
            };

            Title = "GenShin Launcher Plus";
            _session.Data.EXEname(Path.GetFileName(Environment.ProcessPath));
            NavigateHome();

            RefreshAccountOptions();
            RefreshTotalPlayTime();
            _ = RefreshGameNewsAsync();
            _ = RefreshGameStateAsync();
        }

        public IMainWindowService MainService { get; }
        public LanguageModel languages => _session.Language!;

        // === Game Install Service (exposed for XAML binding) ===
        public GameInstallService InstallService { get; }

        private GameStateInfo? _gameState;
        public GameStateInfo? CurrentGameState
        {
            get => _gameState;
            set
            {
                SetProperty(ref _gameState, value);
                OnPropertyChanged(nameof(ActionButtonText));
                OnPropertyChanged(nameof(ActionButtonEnabled));
                OnPropertyChanged(nameof(ShowInstallPanel));
                OnPropertyChanged(nameof(ShowProgressPanel));
                OnPropertyChanged(nameof(CanRunGame));
                OnPropertyChanged(nameof(ShowPreDownloadButton));
                OnPropertyChanged(nameof(VersionStatusText));
                OnPropertyChanged(nameof(InstallStatusTitle));
                OnPropertyChanged(nameof(CanVerifyGame));
                OnPropertyChanged(nameof(CanRepairGame));
                OnPropertyChanged(nameof(CanUninstallGame));
                OnPropertyChanged(nameof(CanChangeGameSelection));
            }
        }

        private bool _isGameStateLoading;
        public bool IsGameStateLoading
        {
            get => _isGameStateLoading;
            private set
            {
                if (SetProperty(ref _isGameStateLoading, value))
                {
                    OnPropertyChanged(nameof(ActionButtonText));
                    OnPropertyChanged(nameof(ActionButtonEnabled));
                    OnPropertyChanged(nameof(VersionStatusText));
                    OnPropertyChanged(nameof(CanChangeGameSelection));
                }
            }
        }

        private string _gameStateErrorText = string.Empty;
        public string GameStateErrorText
        {
            get => _gameStateErrorText;
            private set
            {
                if (SetProperty(ref _gameStateErrorText, value))
                {
                    OnPropertyChanged(nameof(VersionStatusText));
                    OnPropertyChanged(nameof(ActionButtonText));
                    OnPropertyChanged(nameof(ActionButtonEnabled));
                }
            }
        }

        // === Action button display ===
        public string ActionButtonText
        {
            get
            {
                if (CurrentTaskBlocksLaunch && InstallService.IsInstalling)
                    return InstallService.StateText;
                if (CurrentTaskBlocksLaunch && InstallService.CanContinue)
                    return $"继续{InstallService.OperationText}";
                if (IsGameStateLoading && CurrentGameState == null)
                    return "正在检查…";
                if (CurrentGameState == null)
                    return string.IsNullOrWhiteSpace(GameStateErrorText) ? "暂不可用" : "重试检查";
                return CurrentGameState.State switch
                {
                    GameState.NotInstalled => languages.InstallGameBtn ?? "安装游戏",
                    GameState.NeedUpdate => languages.UpdateGameBtn ?? "更新游戏",
                    GameState.ReservationAvailable => "立即预约",
                    GameState.ComingSoon => "即将上线",
                    _ => languages.RunGameBtn ?? "启动游戏",
                };
            }
        }

        public bool ActionButtonEnabled =>
            (!IsGameStateLoading || CurrentGameState?.IsInstalled == true) && !IsSwitchingServer &&
            !(CurrentTaskBlocksLaunch && InstallService.IsInstalling) &&
            (!InstallService.IsTaskVisible || IsCurrentGameTask || CurrentGameState?.State is GameState.Ready or GameState.PreDownloadAvailable) &&
            (CurrentGameState?.State != GameState.Running) &&
            (CurrentGameState != null || !string.IsNullOrWhiteSpace(GameStateErrorText));

        public bool ShowInstallPanel =>
            CurrentGameState?.State == GameState.NotInstalled && !InstallService.IsTaskVisible;

        public bool ShowProgressPanel => InstallService.IsTaskVisible;
        public bool ShowShellTaskIndicator => ShowProgressPanel && CurrentPage is not HomePage and not BackgroundTasksPage;

        public bool IsInstallProgressIndeterminate => !InstallService.IsGameResourcePaused &&
            (InstallService.State == GameInstallState.Preparing ||
                InstallService.State == GameInstallState.Downloading && string.IsNullOrEmpty(InstallService.BytesProgressText));

        public string InstallProgressLabel => InstallService.IsGameResourcePaused ? "等待游戏退出" : InstallService.State switch
        {
            GameInstallState.Preparing => "准备中",
            GameInstallState.Downloading when IsInstallProgressIndeterminate => "准备中",
            GameInstallState.Paused => "已暂停",
            GameInstallState.Error => "需重试",
            GameInstallState.Verifying => "校验中",
            GameInstallState.Extracting => "解压中",
            _ => InstallService.ProgressText,
        };

        public bool ShowPreDownloadButton =>
            CurrentGameState?.State == GameState.PreDownloadAvailable && !InstallService.IsTaskVisible;

        public string CurrentGameDisplayName =>
            _session.Data.ActiveGame?.DisplayName ?? "HoYoPlay";

        public bool ShowGameNews =>
            _session.Data.GetShowGameAnnouncement(_session.Data.ActiveGameBiz);

        public string VersionStatusText
        {
            get
            {
                if (IsGameStateLoading && CurrentGameState == null)
                    return "正在检查游戏状态…";
                if (!string.IsNullOrWhiteSpace(GameStateErrorText))
                    return GameStateErrorText;
                if (CurrentGameState == null)
                    return "";

                var local = CurrentGameState.LocalVersion?.ToString();
                var latest = CurrentGameState.LatestVersion;
                var pre = CurrentGameState.PreDownloadVersion;

                return CurrentGameState.State switch
                {
                    GameState.NotInstalled => languages.GameNotInstalledText ?? "游戏未安装",
                    GameState.ReservationAvailable => "游戏可预约，尚未开放安装",
                    GameState.ComingSoon => "游戏尚未上线",
                    GameState.NeedUpdate when !string.IsNullOrWhiteSpace(local) && !string.IsNullOrWhiteSpace(latest) =>
                        $"版本 {local} -> {latest}",
                    GameState.NeedUpdate => languages.UpdateGameBtn ?? "更新游戏",
                    GameState.PreDownloadAvailable when !string.IsNullOrWhiteSpace(pre) =>
                        $"可预下载 {pre}",
                    GameState.Ready when !string.IsNullOrWhiteSpace(local) =>
                        $"版本 {local}",
                    _ => languages.RunGameBtn ?? "启动游戏",
                };
            }
        }

        public string InstallStatusTitle => InstallService.IsTaskVisible
            ? $"{BackgroundTaskRow.GameLabel(new GameBiz(InstallService.ActiveGameBiz))} · {InstallService.OperationText}"
            : VersionStatusText;

        public string InstallCompactTitle => IsCurrentGameTask
            ? InstallService.OperationText
            : $"{InstallService.OperationText} · {BackgroundTaskRow.GameLabel(new GameBiz(InstallService.ActiveGameBiz))}";

        public string InstallDetailText
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(InstallService.ErrorText))
                    return InstallService.ErrorText;
                if (!string.IsNullOrWhiteSpace(InstallService.VerificationSummary) && InstallService.Operation == GameInstallOperation.Verify)
                    return InstallService.VerificationSummary;
                var transfer = InstallService.TransferDetail;
                return string.IsNullOrEmpty(transfer) ? InstallService.StatusText : transfer;
            }
        }

    public string InstallControlText => InstallService.CanContinue ? "继续" : "暂停";
    public bool CanToggleInstallPause => InstallService.CanPause || InstallService.CanContinue;
    public bool CanStopInstall => InstallService.IsTaskVisible;
        public bool IsCurrentGameTask => string.Equals(InstallService.ActiveGameBiz, _session.Data.ActiveGameBiz, StringComparison.OrdinalIgnoreCase);
        private bool CurrentTaskBlocksLaunch => IsCurrentGameTask &&
            (InstallService.Operation != GameInstallOperation.PreDownload ||
                CurrentGameState?.State is not (GameState.Ready or GameState.PreDownloadAvailable or GameState.Running));
        public bool CanVerifyGame => !InstallService.IsTaskVisible &&
            CurrentGameState?.State is GameState.Ready or GameState.NeedUpdate or GameState.PreDownloadAvailable;
        public bool CanRepairGame => !InstallService.IsTaskVisible &&
            CurrentGameState?.State is GameState.Ready or GameState.NeedUpdate or GameState.PreDownloadAvailable;
        public bool CanUninstallGame => !InstallService.IsTaskVisible &&
            !string.IsNullOrWhiteSpace(CurrentGameState?.InstallPath) &&
            CurrentGameState?.IsInstalled == true;
        public bool CanChangeGameSelection => !IsSwitchingServer;

        public ICommand InstallGameCommand { get; }
        public ICommand UpdateGameCommand { get; }
        public ICommand PreDownloadCommand { get; }
        public ICommand CancelInstallCommand { get; }
        public ICommand ContinueInstallCommand { get; }
        public ICommand ToggleInstallPauseCommand { get; }
        public ICommand StopInstallCommand { get; }
        public ICommand OpenInstallTaskDetailsCommand { get; }
        public ICommand VerifyGameCommand { get; }
        public ICommand RepairGameCommand { get; }
        public ICommand UninstallGameCommand { get; }

        private async Task RunGameOrInstallAsync()
        {
            if (CurrentTaskBlocksLaunch && InstallService.CanContinue)
            {
                await ContinueInstallAsync();
                return;
            }
            if (!ActionButtonEnabled) return;
            if (CurrentGameState == null)
            {
                await RefreshGameStateAsync();
                return;
            }
            switch (CurrentGameState.State)
            {
                case GameState.NotInstalled:
                    await InstallGameAsync();
                    break;
                case GameState.NeedUpdate:
                    await UpdateGameAsync();
                    break;
                case GameState.ReservationAvailable:
                case GameState.ComingSoon:
                    OpenReservation();
                    break;
                default:
                    await _launchService.RunGameAsync();
                    break;
            }
        }

        private async Task InstallGameAsync()
        {
            var gameBiz = _session.Data.ActiveGameBiz;
            var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = languages.SelectInstallPathText ?? "选择安装路径",
                ShowNewFolderButton = true,
            };

            // Find drives with existing game installations for hard link support
            var existingDrives = GameInstallService.GetExistingGameDrives(_session.Data);
            var defaultDir = GameInstallService.GetDefaultInstallDir(_session.Data, gameBiz);
            dialog.SelectedPath = defaultDir;

            // Show hint about hard link requirement
            if (existingDrives.Count > 0)
            {
                string driveList = string.Join(", ", existingDrives);
                Logger.Info($"Existing game drives: {driveList} - install must be on same drive for hard link", "Install");
            }

            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                var installPath = dialog.SelectedPath;
                var installDrive = Path.GetPathRoot(installPath);

                if (existingDrives.Count > 0 && !existingDrives.Any(d => string.Equals(d, installDrive, StringComparison.OrdinalIgnoreCase)))
                    Logger.Info("Install target is on another drive; hard-link reuse will be skipped and download will continue normally.", "Install");

                if (!GameInstallService.TryValidateInstallTarget(_session.Data, gameBiz, installPath, out var installPathError))
                {
                    DialogHelper.ShowWarning(installPathError ?? "安装目录不可用。", languages.TipsStr ?? "提示");
                    return;
                }
                _session.Data.SetGamePath(gameBiz, installPath);
                OnPropertyChanged(nameof(GamePathDisplay));
                await InstallService.InstallGameAsync(gameBiz, installPath);
                await RefreshGameStateAsync();
            }
        }

        private async Task UpdateGameAsync()
        {
            var gameBiz = _session.Data.ActiveGameBiz;
            var installPath = _session.Data.GetExactGamePath(gameBiz);
            if (string.IsNullOrEmpty(installPath)) return;
            await InstallService.UpdateGameAsync(gameBiz, installPath);
            await RefreshGameStateAsync();
        }

        private async Task PreDownloadAsync()
        {
            var gameBiz = _session.Data.ActiveGameBiz;
            var installPath = _session.Data.GetExactGamePath(gameBiz);
            if (string.IsNullOrEmpty(installPath)) return;
            await InstallService.PreDownloadAsync(gameBiz, installPath);
            await RefreshGameStateAsync();
        }

        private async Task CancelInstallAsync()
        {
            if (!await SendInstallIpcCommandAsync("pause"))
                InstallService.Pause();
        }

        private async Task StopInstallAsync()
        {
            if (!await SendInstallIpcCommandAsync("stop"))
                InstallService.Stop();
        }

        private async Task ContinueInstallAsync()
        {
            if (!await SendInstallIpcCommandAsync("continue"))
                await InstallService.ContinueAsync();
            await RefreshGameStateAsync();
        }

        private async Task ToggleInstallPauseAsync()
        {
            if (InstallService.CanContinue)
                await ContinueInstallAsync();
            else if (InstallService.CanPause)
                await CancelInstallAsync();
        }

        private async Task<bool> SendInstallIpcCommandAsync(string command)
        {
            if (InstallService.ActiveTaskId is not Guid taskId)
                return false;
            try
            {
                var result = await InstallService.ControlWorkerAsync(command);
                return result?.Success == true;
            }
            catch (Exception ex)
            {
                Logger.Debug($"Install IPC {command} unavailable: {ex.Message}", "Install");
                return false;
            }
        }

        private async Task VerifyGameAsync()
        {
            var gameBiz = _session.Data.ActiveGameBiz;
            var installPath = _session.Data.GetExactGamePath(gameBiz);
            if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
            {
                DialogHelper.ShowWarning(languages.PathErrorMessageStr, languages.Error);
                return;
            }

            var issues = await InstallService.VerifyGameResourcesAsync(gameBiz, installPath);
            if (InstallService.State == GameInstallState.Finished)
            {
                if (issues.Count == 0)
                    DialogHelper.ShowInfo("资源校验完成，未发现异常文件。", languages.TipsStr);
                else if (DialogHelper.ShowYesNo($"资源校验完成，发现 {issues.Count} 个异常文件。是否立即修复？", languages.TipsStr))
                    await RepairGameAsync();
            }
        }

        private async Task RepairGameAsync()
        {
            var gameBiz = _session.Data.ActiveGameBiz;
            var installPath = _session.Data.GetExactGamePath(gameBiz);
            if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
            {
                DialogHelper.ShowWarning(languages.PathErrorMessageStr, languages.Error);
                return;
            }

            await InstallService.RepairGameAsync(gameBiz, installPath);
            await RefreshGameStateAsync();
        }

        private async Task UninstallGameAsync()
        {
            var gameBiz = _session.Data.ActiveGameBiz;
            var installPath = _session.Data.GetExactGamePath(gameBiz);
            if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
                return;
            if (!DialogHelper.ShowYesNo(
                    "将卸载该服务器的游戏文件；截图会先备份到启动器 Config\\UninstallBackups。是否继续？",
                    languages.TipsStr ?? "提示"))
                return;
            try
            {
                var result = await _uninstallService.UninstallAsync(gameBiz, installPath,
                    new GameUninstallOptions(BackupScreenshots: true));
                var suffix = string.IsNullOrWhiteSpace(result.ScreenshotBackupPath)
                    ? ""
                    : $"\n截图备份：{result.ScreenshotBackupPath}";
                DialogHelper.ShowInfo($"卸载完成。{suffix}", languages.TipsStr ?? "提示");
                await RefreshGameStateAsync();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Uninstall failed: {ex.Message}", "Install");
                DialogHelper.ShowWarning($"卸载失败：{ex.Message}", languages.Error ?? "错误");
            }
        }

        // === Refresh game state ===
        private System.Threading.CancellationTokenSource? _gameStateCts;

        public Task RefreshGameStateAsync() => RefreshGameStateAsync(null);

        internal async Task RefreshGameStateAsync(
            Func<string, string?, System.Threading.CancellationToken, Task<GameStateInfo>>? detect)
        {
            _gameStateCts?.Cancel();
            var refresh = new System.Threading.CancellationTokenSource();
            _gameStateCts = refresh;
            var token = refresh.Token;
            IsGameStateLoading = true;
            GameStateErrorText = string.Empty;
            try
            {
                var gameBiz = _session.Data.ActiveGameBiz;
                // Snapshot INI settings on the UI thread; startup discovery can update them while we await metadata.
                var installPath = _session.Data.GetExactGamePath(gameBiz);
                var audioLanguages = GameStateService.GetPredownloadAudioSelection(_session.Data, gameBiz);
                var local = GameStateService.DetectLocalGameState(gameBiz, installPath);
                var previous = CurrentGameState;
                if (previous == null || previous.GameBiz != gameBiz || previous.InstallPath != local.InstallPath
                    || previous.IsInstalled != local.IsInstalled || previous.LocalVersion != local.LocalVersion)
                    CurrentGameState = local;
                if (local.IsInstalled)
                    _ = HoYoPlayApiService.GetDXConfigForLaunchAsync(gameBiz, System.Threading.CancellationToken.None);
                var state = await Task.Run(() => detect == null
                    ? GameStateService.DetectGameStateAsync(gameBiz, installPath, audioLanguages, token)
                    : detect(gameBiz, installPath, token), token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_gameStateCts, refresh)) return;
                GameStateErrorText = string.Empty;
                CurrentGameState = state;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested || !ReferenceEquals(_gameStateCts, refresh)) return;
                GameStateErrorText = CurrentGameState == null ? "游戏状态检查失败" : "在线检查失败，已保留本地安装状态";
                Logger.Warn($"RefreshGameState failed: {ex}", "GameState");
            }
            finally
            {
                if (ReferenceEquals(_gameStateCts, refresh))
                {
                    _gameStateCts = null;
                    IsGameStateLoading = false;
                }
                refresh.Dispose();
            }
        }

        // === Standard properties ===
        private string _title = string.Empty;
        public string Title { get => _title; set => SetProperty(ref _title, value); }
        public string ProgramVersionText => $"v{Application.ResourceAssembly.GetName().Version}";
        private bool _isSidebarExpanded = false;
        public bool IsSidebarExpanded
        {
            get => _isSidebarExpanded;
            private set
            {
                if (SetProperty(ref _isSidebarExpanded, value))
                {
                    OnPropertyChanged(nameof(SidebarWidth));
                    OnPropertyChanged(nameof(SidebarButtonWidth));
                }
            }
        }
        public double SidebarWidth => IsSidebarExpanded ? 200 : 56;
        public double SidebarButtonWidth => IsSidebarExpanded ? 184 : 40;

        // === Quick entry dock: collapsed by default, opens on hover, can be pinned ===
        private bool _isQuickBarPinned;
        public bool IsQuickBarPinned { get => _isQuickBarPinned; set => SetProperty(ref _isQuickBarPinned, value); }

        // === Play-time readout on the hero ===
        private string _totalPlayTimeText = "0h0m";
        public string TotalPlayTimeText { get => _totalPlayTimeText; private set => SetProperty(ref _totalPlayTimeText, value); }

        // === Account switcher above the start button ===
        private List<UserListModel> _accountOptions = new();
        public List<UserListModel> AccountOptions
        {
            get => _accountOptions;
            private set
            {
                if (SetProperty(ref _accountOptions, value))
                {
                    OnPropertyChanged(nameof(SelectedAccountIndex));
                    OnPropertyChanged(nameof(QuickSwitchAccounts));
                    OnPropertyChanged(nameof(HasSwitchableAccounts));
                }
            }
        }

        /// <summary>
        /// Index of the local login identity, including an account not saved by the launcher.
        /// </summary>
        public int SelectedAccountIndex
        {
            get
            {
                int pending = _accountOptions.FindIndex(x => _pendingAccountName != null && x.UserName == _pendingAccountName);
                return pending >= 0 ? pending : _accountOptions.FindIndex(x => x.IsCurrent);
            }
            set
            {
                if (_refreshingAccountOptions) return;
                if (value < 0 || value >= _accountOptions.Count)
                {
                    // Clearing the box must not silently unbind the running game account.
                    OnPropertyChanged(nameof(SelectedAccountIndex));
                    return;
                }
                var account = _accountOptions[value];
                _pendingAccountName = account.UserName;
                OnPropertyChanged(nameof(SelectedAccountIndex));
                OnPropertyChanged(nameof(CanApplySelectedAccount));
            }
        }
        private string? _pendingAccountName;
        private bool _refreshingAccountOptions;
        public ICommand ApplySelectedGameAccountCommand { get; }
        public ICommand SwitchGameAccountCommand { get; }
        public IEnumerable<UserListModel> QuickSwitchAccounts =>
            _accountOptions.Where(account => !account.IsCurrent && !string.IsNullOrWhiteSpace(account.UserName));
        public bool HasSwitchableAccounts => QuickSwitchAccounts.Any();
        public bool CanApplySelectedAccount => SelectedAccountIndex >= 0 && SelectedAccountIndex < _accountOptions.Count &&
            !_accountOptions[SelectedAccountIndex].IsCurrent && !string.IsNullOrWhiteSpace(_accountOptions[SelectedAccountIndex].UserName);

        /// <summary>Loads the saved accounts that belong to the active game and server.</summary>
        public void RefreshAccountOptions()
        {
            try
            {
                RefreshAccountOptions(ReadActiveRegistryAccount(), _userDataService.ReadUserList());
            }
            catch (Exception ex)
            {
                Logger.Warn($"Reading the account list failed: {ex.Message}", "Account");
                AccountOptions = new List<UserListModel>();
            }
            OnPropertyChanged(nameof(SelectedAccountIndex));
            OnPropertyChanged(nameof(ActiveAccountDisplay));
        }

        public void RefreshAccountOptionsPreservingSelection()
        {
            try { RefreshAccountOptions(ReadActiveRegistryAccount(), _userDataService.ReadUserList(), true); }
            catch (Exception ex) { Logger.Warn($"Reading the account list failed: {ex.Message}", "Account"); }
        }

        private UserListModel? ReadActiveRegistryAccount()
        {
            var biz = _session.Data.ActiveBiz;
            return RegistryService.GetCurrentAccount(biz, _session.Data.GetExactGamePath(biz.Value));
        }

        internal void RefreshAccountOptions(UserListModel? current, List<UserListModel> saved, bool preserveSelection = false)
        {
            var previousCurrent = _accountOptions.FirstOrDefault(x => x.IsCurrent);
            bool sameLogin = current?.LoginFingerprint is { } fingerprint
                ? fingerprint == previousCurrent?.LoginFingerprint
                : current?.Uid == previousCurrent?.Uid;
            string? previous = preserveSelection && sameLogin ? _pendingAccountName : null;
            _pendingAccountName = null;
            var options = saved.Where(x => string.Equals(x.GameBiz, _session.Data.ActiveGameBiz, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var account in options) account.IsCurrent = false;
            if (current != null && string.Equals(current.GameBiz, _session.Data.ActiveGameBiz, StringComparison.OrdinalIgnoreCase))
            {
                var match = current.LoginFingerprint is { } login
                    ? options.FirstOrDefault(x => x.LoginFingerprint == login)
                    : options.FirstOrDefault(x => !string.IsNullOrWhiteSpace(current.Uid) && x.Uid == current.Uid);
                if (match != null) { match.IsCurrent = true; options.Remove(match); options.Insert(0, match); }
                else { current.IsCurrent = true; options.Insert(0, current); }
            }
            _refreshingAccountOptions = true;
            try
            {
                AccountOptions = options;
                _pendingAccountName = options.Any(x => x.UserName == previous) ? previous : null;
                int selected = SelectedAccountIndex;
                System.Windows.Data.CollectionViewSource.GetDefaultView(options)
                    .MoveCurrentTo(selected >= 0 ? options[selected] : null);
            }
            finally { _refreshingAccountOptions = false; }
            _pendingAccountName = options.Any(x => x.UserName == previous) ? previous : null;
            OnPropertyChanged(nameof(SelectedAccountIndex));
            OnPropertyChanged(nameof(ActiveAccountDisplay));
            OnPropertyChanged(nameof(CanApplySelectedAccount));
        }

        /// <summary>Restores a saved account into the game client, mirroring the settings page.</summary>
        private void ApplyAccount(UserListModel account)
        {
            try
            {
                var activeBiz = _session.Data.ActiveGameBiz;
                if (GameLaunchService.IsGameRunning(new GameBiz(activeBiz), _session.Data.GetExactGamePath(activeBiz)))
                {
                    DialogHelper.ShowWarning("游戏运行时不能切换账号。", languages.Warning);
                    OnPropertyChanged(nameof(SelectedAccountIndex));
                    return;
                }
                if (!string.Equals(account.GameBiz, activeBiz, StringComparison.OrdinalIgnoreCase))
                {
                    DialogHelper.ShowWarning($"账号属于 {account.GameBiz ?? "未知"}，当前为 {activeBiz}，不能跨游戏或跨服务器还原。", languages.Warning);
                    OnPropertyChanged(nameof(SelectedAccountIndex));
                    return;
                }
                _registryService.SetToRegistry(account.UserName);
                _session.Data.SwitchUser = account.UserName;
                _session.Data.SaveDataToFile();
                if (App.Current is { } app)
                {
                    app.NoticeOverAllBase.SwitchUser = $"{languages.UserNameLab} : {account.DisplayName}";
                    app.NoticeOverAllBase.IsSwitchUser = Visibility.Visible;
                }
                RefreshAccountOptions();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Switching account failed: {ex.Message}", "Account");
                DialogHelper.ShowWarning(languages.ErrorSA, languages.Error);
                OnPropertyChanged(nameof(SelectedAccountIndex));
            }
        }

        private void RefreshTotalPlayTime()
        {
            try
            {
                var activeBiz = _session.Data.ActiveGameBiz;
                var sessions = _playTimeService.Read()
                    .Where(x => string.Equals(x.GameBiz, activeBiz, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var total = Service.Library.PlayTimeAnalytics.Calculate(sessions, DateTimeOffset.Now).Total;
                TotalPlayTimeText = Service.Library.PlayTimeFormatting.Duration(total);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Reading play time failed: {ex.Message}", "PlayTime");
                TotalPlayTimeText = "0h0m";
            }
        }
        private ImageBrush _background = new();
        public ImageBrush Background { get => _background; set => SetProperty(ref _background, value); }
        public object? CurrentPage => _navigationService.CurrentPage;
        public string CurrentSection => _navigationService.CurrentSection;
        private string _switchUser = string.Empty;
        public string SwitchUser { get => _switchUser; set => SetProperty(ref _switchUser, value); }
        private string _switchPort = string.Empty;
        public string SwitchPort { get => _switchPort; set => SetProperty(ref _switchPort, value); }
        private Visibility _isSwitchUser = Visibility.Collapsed;
        public Visibility IsSwitchUser { get => _isSwitchUser; set => SetProperty(ref _isSwitchUser, value); }

        public ICommand ExitProgramCommand { get; }
        public ICommand MainMinimizedCommand { get; }
        public ICommand MainMaximizedCommand { get; }
        public ICommand OpenAboutCommand { get; }
        public ICommand OpenQQGroupUrlCommand { get; }
        public ICommand OpenImagesDirectoryCommand { get; }
        public ICommand NavigateHomeCommand { get; }
        public ICommand NavigateSettingsCommand { get; }
        public ICommand NavigateUsersCommand { get; }
        public ICommand NavigateLibraryCommand { get; }
        public ICommand NavigateFeaturesCommand { get; }
        public ICommand OpenFeatureCommand { get; }
        public ICommand NavigateProgramSettingsCommand { get; }
        public ICommand OpenGameSettingsCommand { get; }
        public ICommand OpenPlayTimeStatisticsCommand { get; }
        public ICommand RunGameCommand { get; }
        public ICommand SelectGameCommand { get; }
        public ICommand ToggleSidebarCommand { get; }
        public ICommand OpenGameNewsCommand { get; }
        public ICommand OpenGameBannerCommand { get; }
        public ICommand OpenGameNoticeCommand { get; }
        public ICommand OpenReservationCommand { get; }
        public ICommand PreviousGameBannerCommand { get; }
        public ICommand NextGameBannerCommand { get; }
        public ICommand SelectGameNewsCategoryCommand { get; }
        public ICommand RefreshGameNewsCommand { get; }
        public ICommand ToggleQuickBarPinCommand { get; }

        public Visibility NavScreenshotsVisible => _session.Data.NavScreenshots ? Visibility.Visible : Visibility.Collapsed;
        public Visibility NavQQGroupVisible => _session.Data.NavQQGroup ? Visibility.Visible : Visibility.Collapsed;
        public Visibility NavAboutVisible => _session.Data.NavAbout ? Visibility.Visible : Visibility.Collapsed;

        public string ActiveAccountDisplay
        {
            get
            {
                var account = _accountOptions.FirstOrDefault(x => x.IsCurrent);
                return account?.DisplayName ?? string.Empty;
            }
        }

        private List<GameBannerItem> _gameBanners = new();
        public List<GameBannerItem> GameBanners
        {
            get => _gameBanners;
            private set
            {
                if (SetProperty(ref _gameBanners, value))
                    OnPropertyChanged(nameof(HasMultipleBanners));
            }
        }
        private int _currentGameBannerIndex;
        public GameBannerItem? CurrentGameBanner => GameBanners.Count == 0 ? null : GameBanners[_currentGameBannerIndex % GameBanners.Count];

        /// <summary>
        /// The banner that was showing before the last change. It stays behind the
        /// incoming one, so switching reads as a right-to-left scroll instead of a
        /// hard cut to a blank plate.
        /// </summary>
        public GameBannerItem? PreviousGameBanner { get; private set; }

        private int _bannerTransitionParity;
        /// <summary>
        /// Flips 0 to 1 on every banner change. XAML cannot compare against a value
        /// that is only known at runtime, so the two parity values each own a
        /// ``DataTrigger`` whose ``EnterActions`` replay the slide animation.
        /// </summary>
        public int BannerTransitionParity => _bannerTransitionParity;

        private void BumpBannerTransition()
        {
            _bannerTransitionParity = _bannerTransitionParity == 0 ? 1 : 0;
            OnPropertyChanged(nameof(BannerTransitionParity));
        }
        public string GameBannerPosition => GameBanners.Count > 1 ? $"{_currentGameBannerIndex + 1}/{GameBanners.Count}" : "";
        public bool HasMultipleBanners => GameBanners.Count > 1;

        private List<GameNewsItem> _activityNews = new();
        public List<GameNewsItem> ActivityNews { get => _activityNews; private set => SetProperty(ref _activityNews, value); }
        private List<GameNewsItem> _announcementNews = new();
        public List<GameNewsItem> AnnouncementNews { get => _announcementNews; private set => SetProperty(ref _announcementNews, value); }
        private List<GameNewsItem> _informationNews = new();
        public List<GameNewsItem> InformationNews { get => _informationNews; private set => SetProperty(ref _informationNews, value); }
        private System.Threading.CancellationTokenSource? _newsCts;
        private bool _isNewsLoading;
        public bool IsNewsLoading
        {
            get => _isNewsLoading;
            private set
            {
                if (SetProperty(ref _isNewsLoading, value))
                {
                    OnPropertyChanged(nameof(NewsStatusText));
                    OnPropertyChanged(nameof(ShowNewsStatus));
                }
            }
        }
        private string _newsErrorText = string.Empty;
        public string NewsErrorText
        {
            get => _newsErrorText;
            private set
            {
                if (SetProperty(ref _newsErrorText, value))
                {
                    OnPropertyChanged(nameof(NewsStatusText));
                    OnPropertyChanged(nameof(ShowNewsStatus));
                }
            }
        }
        private string _selectedNewsCategory = "活动";
        public string SelectedNewsCategory
        {
            get => _selectedNewsCategory;
            private set
            {
                if (SetProperty(ref _selectedNewsCategory, value))
                {
                    OnPropertyChanged(nameof(DisplayedGameNews));
                    OnPropertyChanged(nameof(IsActivityNewsSelected));
                    OnPropertyChanged(nameof(IsAnnouncementNewsSelected));
                    OnPropertyChanged(nameof(IsInformationNewsSelected));
                    OnPropertyChanged(nameof(HasDisplayedGameNews));
                    OnPropertyChanged(nameof(ShowNewsStatus));
                    OnPropertyChanged(nameof(NewsStatusText));
                }
            }
        }
        public List<GameNewsItem> DisplayedGameNews => SelectedNewsCategory switch
        {
            "活动" => ActivityNews,
            "公告" => AnnouncementNews,
            _ => InformationNews,
        };
        public bool IsActivityNewsSelected => SelectedNewsCategory == "活动";
        public bool IsAnnouncementNewsSelected => SelectedNewsCategory == "公告";
        public bool IsInformationNewsSelected => SelectedNewsCategory == "资讯";
        public bool HasDisplayedGameNews => DisplayedGameNews.Count > 0;
        public bool ShowNewsStatus => IsNewsLoading || !HasDisplayedGameNews;
        public string NewsStatusText => IsNewsLoading
            ? "正在获取资讯…"
            : !string.IsNullOrWhiteSpace(NewsErrorText) ? NewsErrorText : "暂无资讯";

        public IReadOnlyList<GameProfile> GameList => GameProfiles.All;

        public int SelectedGameIndex
        {
            get
            {
                var current = _session.Data.ActiveBiz.Game;
                for (int i = 0; i < GameProfiles.All.Count; i++)
                    if (GameProfiles.All[i].Id == current) return i;
                for (int i = 0; i < GameProfiles.All.Count; i++)
                {
                    var profile = GameProfiles.All[i];
                    if (profile.GetSupportedServers().Any(biz => GameStateService.IsGameInstalled(
                        _session.Data.GetExactGamePath(biz.Value), profile, biz, trustExplicitPath: true))) return i;
                }
                return 0;
            }
            set
            {
                if (value < 0 || value >= GameProfiles.All.Count) return;
                // Installation and server conversion own the selection; metadata checks can be canceled.
                if (!CanChangeGameSelection)
                {
                    OnPropertyChanged(nameof(SelectedGameIndex));
                    return;
                }
                var newGame = GameProfiles.All[value];
                var currentBiz = _session.Data.ActiveBiz;
                if (newGame.Id == currentBiz.Game) return;
                if (GameLaunchService.IsGameRunning(currentBiz, _session.Data.GetExactGamePath(currentBiz.Value)))
                {
                    DialogHelper.ShowWarning("游戏运行时不能切换游戏。", languages.TipsStr ?? "提示");
                    OnPropertyChanged(nameof(SelectedGameIndex));
                    return;
                }
                string newBizStr = $"{newGame.Id}_{currentBiz.Server}";
                var newBiz = new GameBiz(newBizStr);
                if (!newBiz.IsKnown()) newBizStr = $"{newGame.Id}_cn";
                _session.Data.ActiveGameBiz = newBizStr;
                _session.Data.SelectedGame = newGame.Id;
                Logger.Info($"Game switched to: {newGame.DisplayName} ({newBizStr})", "App");
                RefreshGameSelector();
            }
        }

        public List<string> ServerList
        {
            get
            {
                var profile = _session.Data.ActiveGame;
                // 顶栏沿用国服、国际服和渠道服选项，细分地区仍可通过专项入口选择。
                return profile.GetSupportedServers().Where(biz => biz.Server is "cn" or "global" or "bilibili")
                    .Select(biz => biz.Server).ToList();
            }
        }

        public List<string> ServerDisplayNames
        {
            get
            {
                var list = new List<string>();
                foreach (var s in ServerList)
                    list.Add(s switch
                    {
                        "cn" => languages.GameClientTypePStr ?? "CN",
                        "global" => languages.GameClientTypeMStr ?? "Global",
                        "bilibili" => languages.GameClientTypeBStr ?? "Bilibili",
                        _ => s,
                    });
                return list;
            }
        }

        public int SelectedServerIndex
        {
            get
            {
                var server = _session.Data.ActiveBiz.Server;
                var list = ServerList;
                for (int i = 0; i < list.Count; i++)
                    if (list[i] == server) return i;
                return 0;
            }
            set
            {
                var list = ServerList;
                if (value < 0 || value >= list.Count) return;
                if (!CanChangeGameSelection || InstallService.IsTaskVisible)
                {
                    OnPropertyChanged(nameof(SelectedServerIndex));
                    return;
                }
                var newServer = list[value];
                var currentBiz = _session.Data.ActiveBiz;
                if (newServer == currentBiz.Server) return;
                if (GameLaunchService.IsGameRunning(currentBiz, _session.Data.GetExactGamePath(currentBiz.Value)))
                {
                    DialogHelper.ShowWarning("游戏运行时不能切换服务器或账号渠道。", languages.TipsStr ?? "提示");
                    OnPropertyChanged(nameof(SelectedServerIndex));
                    return;
                }
                string newBizStr = $"{currentBiz.Game}_{newServer}";
                _ = SwitchServerAsync(newBizStr);
            }
        }

        private bool _isSwitchingServer;
        public bool IsSwitchingServer
        {
            get => _isSwitchingServer;
            private set
            {
                if (SetProperty(ref _isSwitchingServer, value))
                {
                    OnPropertyChanged(nameof(ActionButtonEnabled));
                    OnPropertyChanged(nameof(CanChangeGameSelection));
                }
            }
        }

        private async Task SwitchServerAsync(string targetGameBiz)
        {
            if (IsSwitchingServer) return;

            IsSwitchingServer = true;
            try
            {
                var result = _serverSwitchService.Switch(targetGameBiz);
                if (result.Status == ServerSwitchStatus.Invalid)
                {
                    DialogHelper.ShowWarning(result.Message ?? "无法切换服务器。", languages.TipsStr ?? "提示");
                    return;
                }

                RefreshGameSelector();

                if (result.Status == ServerSwitchStatus.InstallRequired)
                {
                    var hardLinkHint = string.IsNullOrWhiteSpace(result.HardLinkSourcePath)
                        ? "未找到可复用的同游戏客户端，将按目标服务器下载资源。"
                        : $"检测到可复用客户端：{result.HardLinkSourcePath}。请选择同一 NTFS 分区中的新目录，安装时会自动创建硬链接以复用资源。";
                    DialogHelper.ShowWarning($"目标服务器尚未安装。\n建议目录：{result.RecommendedInstallPath}\n\n{hardLinkHint}", languages.TipsStr ?? "提示");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Server switch failed: {ex}", "ServerSwitch");
                DialogHelper.ShowWarning($"切换服务器失败：{ex.Message}", languages.TipsStr ?? "提示");
            }
            finally
            {
                IsSwitchingServer = false;
                // Restore the bound selection after a rejected/failed switch.
                OnPropertyChanged(nameof(SelectedServerIndex));
            }
        }

        public string CurrentServerDisplay
        {
            get
            {
                var biz = _session.Data.ActiveBiz;
                if (biz.IsChinaServer()) return languages.GameClientTypePStr;
                if (biz.IsGlobalServer()) return languages.GameClientTypeMStr;
                if (biz.IsBilibili()) return languages.GameClientTypeBStr;
                return "";
            }
        }

        public string GamePathDisplay => _session.Data.GetExactGamePath(_session.Data.ActiveGameBiz) ?? string.Empty;
        public bool CanShowBeyond => GameProfiles.FindById(_session.Data.ActiveBiz.Game)?.SupportsBeyond == true;

        private void SelectGame(string? gameId)
        {
            if (string.IsNullOrEmpty(gameId)) return;
            var idx = GameProfiles.IndexOf(gameId);
            if (idx >= 0) SelectedGameIndex = idx;
        }

        public void RefreshGameSelector(bool reloadBackground = true)
        {
            if (reloadBackground)
                _main.SetBackgroundResource("pack://application:,,,/Images/FluentHero.jpg");
            OnPropertyChanged(nameof(SelectedGameIndex));
            OnPropertyChanged(nameof(SelectedServerIndex));
            OnPropertyChanged(nameof(ServerList));
            OnPropertyChanged(nameof(ServerDisplayNames));
            OnPropertyChanged(nameof(GamePathDisplay));
            OnPropertyChanged(nameof(CanShowBeyond));
            OnPropertyChanged(nameof(CanRunGame));
            OnPropertyChanged(nameof(CurrentServerDisplay));
            OnPropertyChanged(nameof(CurrentGameDisplayName));
            OnPropertyChanged(nameof(ShowGameNews));
            OnPropertyChanged(nameof(ActiveAccountDisplay));
            OnPropertyChanged(nameof(VersionStatusText));
            OnPropertyChanged(nameof(InstallStatusTitle));
            OnPropertyChanged(nameof(InstallCompactTitle));
            RefreshAccountOptions();
            RefreshTotalPlayTime();
            SwitchPort = $"{languages.GameClientStr} : {CurrentServerDisplay}";
            _session.AccountOverlay!.SwitchPort = SwitchPort;
            if (CurrentPage is SettingPage settingPage)
                settingPage.RefreshForActiveGame();
            var activeBiz = _session.Data.ActiveBiz;
            if (_navigationGameBiz != activeBiz)
            {
                _navigationGameBiz = activeBiz;
                _navigationService.RefreshGameContext(activeBiz);
            }
            if (reloadBackground)
                _ = ReloadBackgroundAsync();
            _ = RefreshGameNewsAsync();
            _ = RefreshGameStateAsync();
        }

        private System.Threading.CancellationTokenSource? _bgCts;
        private async Task ReloadBackgroundAsync()
        {
            _bgCts?.Cancel();
            using var refresh = new System.Threading.CancellationTokenSource();
            _bgCts = refresh;
            var token = refresh.Token;
            try
            {
                await MainService.LoadGameBackgroundAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Logger.Warn("Background reload failed: " + ex.Message, "Background"); }
            finally
            {
                if (ReferenceEquals(_bgCts, refresh)) _bgCts = null;
            }
        }

        public void RefreshNavVisibility()
        {
            OnPropertyChanged(nameof(NavScreenshotsVisible));
            OnPropertyChanged(nameof(NavQQGroupVisible));
            OnPropertyChanged(nameof(NavAboutVisible));
        }

        public bool CanRunGame
        {
            get
            {
                if (CurrentGameState?.State == GameState.NotInstalled) return false;
                var path = _session.Data.GetExactGamePath(_session.Data.ActiveGameBiz);
                if (string.IsNullOrEmpty(path)) return false;
                var biz = _session.Data.ActiveBiz;
                var game = _session.Data.ActiveGame;
                if (game == null) return false;
                string exe = game.GetExeName(biz);
                return File.Exists(Path.Combine(path, exe));
            }
        }

        public Visibility OverlayVisible => CurrentPage is HomePage ? Visibility.Collapsed : Visibility.Visible;

        public void NavigateHome() => _navigationService.NavigateHome();

        private void ToggleSidebar() => IsSidebarExpanded = !IsSidebarExpanded;

        private void OpenGameNews(GameNewsItem? item)
        {
            if (item != null)
                OpenExternalLink(item.Link);
        }

        private void OpenGameBanner()
        {
            if (CurrentGameBanner != null)
                OpenExternalLink(CurrentGameBanner.Link);
        }

        private void OpenGameNotice()
        {
            var biz = _session.Data.ActiveBiz;
            var uid = RegistryService.GetCurrentUid(biz, _session.Data.GetExactGamePath(biz.Value));
            GameNoticeService.Show(_main, biz, uid);
        }

        private void OpenReservation()
        {
            // Keep the home action on the same route as the migrated feature so
            // the user can inspect status and enable a local reminder before
            // opening the provider's official reservation page.
            _navigationService.OpenFeature("reservation");
        }

        private static void OpenExternalLink(string link)
        {
            if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
                uri.Scheme is not "http" and not "https")
                return;
            FileHelper.OpenUrl(uri.AbsoluteUri);
        }

        private void ShowNextGameBanner()
        {
            if (GameBanners.Count < 2) return;
            SetBannerIndex((_currentGameBannerIndex + 1) % GameBanners.Count);
        }

        private void ShowPreviousGameBanner()
        {
            if (GameBanners.Count < 2) return;
            SetBannerIndex((_currentGameBannerIndex - 1 + GameBanners.Count) % GameBanners.Count);
        }

        private void SetBannerIndex(int index)
        {
            PreviousGameBanner = CurrentGameBanner;
            _currentGameBannerIndex = index;
            OnPropertyChanged(nameof(PreviousGameBanner));
            // Start the incoming layer while it still has the old image. The
            // current-image binding is notified after the trigger has moved the
            // layer off-canvas; otherwise WPF briefly paints the new image at X=0.
            BumpBannerTransition();
            OnPropertyChanged(nameof(CurrentGameBanner));
            OnPropertyChanged(nameof(GameBannerPosition));
        }

        private void SelectGameNewsCategory(string? category)
        {
            if (category is "活动" or "公告" or "资讯")
                SelectedNewsCategory = category;
        }

        private void ExitProgram()
        {
            var result = DialogHelper.ShowYesNo(languages.ExitConfirmMessage, languages.TipsStr);
            if (result) Environment.Exit(0);
        }
        private void MainMinimized() => _main.WindowState = WindowState.Minimized;
        private void ToggleWindowState() => _main.WindowState = _main.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
        private void OpenImagesDirectory() => _navigationService.NavigateScreenshots();
        private void OpenAbout()
        {
            var result = DialogHelper.ShowYesNo(languages.AboutStr + "\n\nOpen GitHub?", languages.AboutTitle);
            if (result) FileHelper.OpenUrl("https://github.com/win-syswow64/GenshinImpact_Luncher_plus");
        }
        private Task RefreshGameNewsAsync() => RefreshGameNewsAsync(HoYoPlayApiService.GetGameLauncherContentAsync);

        private HomeNews? _appliedNews;
        private string? _displayedNewsGame;

        internal async Task RefreshGameNewsAsync(Func<string, System.Threading.CancellationToken, Task<GameLauncherContent>> fetch)
        {
            _newsCts?.Cancel();
            using var refresh = new System.Threading.CancellationTokenSource();
            _newsCts = refresh;
            var token = refresh.Token;
            string gameBiz = _session.Data.ActiveGameBiz;
            var cached = HomeDataService.ReadNews(gameBiz);
            if (_displayedNewsGame != gameBiz || cached != null)
                ApplyHomeNews(gameBiz, cached);
            IsNewsLoading = _appliedNews?.HasContent != true;
            NewsErrorText = string.Empty;
            try
            {
                var news = await HomeDataService.LoadNewsAsync(gameBiz, fetch, token);
                if (token.IsCancellationRequested || !ReferenceEquals(_newsCts, refresh)
                    || _session.Data.ActiveGameBiz != gameBiz) return;
                ApplyHomeNews(gameBiz, news);
                if (!news.HasContent) NewsErrorText = "未获取到资讯，点击重试";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!ReferenceEquals(_newsCts, refresh) || token.IsCancellationRequested) return;
                if (_appliedNews?.HasContent != true) NewsErrorText = "资讯加载失败，点击重试";
                Logger.Warn($"News refresh failed: {ex.Message}", "HoYoPlay");
            }
            finally
            {
                if (ReferenceEquals(_newsCts, refresh))
                {
                    _newsCts = null;
                    IsNewsLoading = false;
                }
            }
        }

        private void ApplyHomeNews(string gameBiz, HomeNews? news)
        {
            if (_displayedNewsGame == gameBiz && ReferenceEquals(_appliedNews, news)) return;
            _displayedNewsGame = gameBiz;
            _appliedNews = news;
            _bannerTimer.Stop();
            GameBanners = news?.Banners ?? new List<GameBannerItem>();
            ActivityNews = news?.Activity ?? new List<GameNewsItem>();
            AnnouncementNews = news?.Announcements ?? new List<GameNewsItem>();
            InformationNews = news?.Information ?? new List<GameNewsItem>();
            PreviousGameBanner = null;
            _currentGameBannerIndex = 0;
            OnPropertyChanged(nameof(PreviousGameBanner));
            OnPropertyChanged(nameof(CurrentGameBanner));
            OnPropertyChanged(nameof(GameBannerPosition));
            OnPropertyChanged(nameof(DisplayedGameNews));
            OnPropertyChanged(nameof(HasDisplayedGameNews));
            OnPropertyChanged(nameof(ShowNewsStatus));
            OnPropertyChanged(nameof(NewsStatusText));
            BumpBannerTransition();
            if (GameBanners.Count > 1) _bannerTimer.Start();
        }

    }
}




