using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.IService;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus
{
    public partial class App : Application
    {
        private readonly SingleInstanceChecker singleInstanceChecker = new("GenshinLauncherPlus");

        private readonly bool _initializeRuntimeServices;

        public App() : this(initializeRuntimeServices: true) { }

        // Allows compiled-page verification without registering global hooks,
        // starting tray services or contacting an already-running instance.
        internal App(bool initializeRuntimeServices)
        {
            _initializeRuntimeServices = initializeRuntimeServices;
            Session = new LauncherSession(new DataModel());
            Services = AppServices.CreateDefault(Session);
            LoadProgramCore = Services.GetRequiredService<LoadProgramCore>();
            InitializeComponent();
            Wpf.Ui.Appearance.ApplicationThemeManager.Apply(Wpf.Ui.Appearance.ApplicationTheme.Dark,
                Wpf.Ui.Controls.WindowBackdropType.Mica, updateAccent: false);
            ApplyAccentColor();
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            if (!_initializeRuntimeServices) return;
            RunPathCheck();
            singleInstanceChecker.Ensure(this, BringWindowToFront<MainWindow>);
            Service.Runtime.ResourceWork.InitializeLauncher();
            base.OnStartup(e);
            StartShellTools();
            StartRuntimeTools();

            // The protocol argument that started this process is handled once the
            // window exists, so the action can navigate or launch normally.
            if (Program.PendingArguments is { } pending)
            {
                Program.PendingArguments = null;
                HandleShellArgument(pending);
            }
        }

        // === B7 shell tools ===

        private Service.Shell.TrayService? _trayService;
        private Service.Shell.SingleInstanceChannel.Server? _singleInstanceServer;

        /// <summary>Applies tray visibility, protocol registration and background audio after a settings change.</summary>
        public void ApplyShellPreferences()
        {
            ApplyTrayVisibility();
            ApplyBackgroundPreferences();
        }

        private void ApplyTrayVisibility()
        {
            try
            {
                if (DataModel.ShowTrayIcon)
                {
                    _trayService ??= new Service.Shell.TrayService(
                        () => Dispatcher.BeginInvoke(new Action(() => BringWindowToFront<MainWindow>())),
                        () => Dispatcher.BeginInvoke(new Action(() =>
                        {
                            _ = Services.GetRequiredService<Service.Screenshot.ScreenCaptureService>().CaptureAsync();
                        })),
                        () => Dispatcher.BeginInvoke(new Action(ExitLauncher)),
                        () => Services.GetRequiredService<Service.Shell.ToolboxSettingsService>()
                            .GetBool("tray", Service.Shell.ToolboxSettingsService.TrayNotificationKey, true));
                    _trayService.Show();
                    _trayService.UpdateTooltip(Service.Shell.CloseBehaviorPolicy.BuildTooltip(
                        DataModel.ActiveGame?.DisplayName,
                        Services.GetRequiredService<Service.Runtime.RunningGameService>().Registry.Count));
                }
                else
                {
                    _trayService?.Hide();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Tray settings could not be applied: {ex.Message}", "Tray");
            }
        }

        private void ApplyBackgroundPreferences()
        {
            try
            {
                var toolbox = Services.GetRequiredService<Service.Shell.ToolboxSettingsService>();
                int volume = toolbox.GetInt("background", Service.Shell.ToolboxSettingsService.BackgroundVolumeKey,
                    Service.Shell.BackgroundPlaybackState.DefaultVolume, 0, 100);
                bool mute = toolbox.GetBool("background", Service.Shell.ToolboxSettingsService.BackgroundMuteKey, true);
                ThisMainWindow?.SetBackgroundVolume(volume);
                ThisMainWindow?.SetBackgroundMuted(mute);
            }
            catch (Exception ex)
            {
                Logger.Debug($"Background preferences could not be applied: {ex.Message}", "BG");
            }
        }

        /// <summary>Balloon shown when the window hides instead of exiting.</summary>
        public void ShowTrayHint(string? warning)
        {
            try
            {
                var toolbox = Services.GetRequiredService<Service.Shell.ToolboxSettingsService>();
                if (!toolbox.GetBool("tray", Service.Shell.ToolboxSettingsService.TrayNotificationKey, true)) return;
                bool installActive = Models.GameProfiles.All
                    .Any(profile => Service.GameInstallCoordinator.Shared.HasActiveTaskForProduct(profile.Id));
                int runningGames = Services.GetRequiredService<Service.Runtime.RunningGameService>().Registry.Count;
                string text = warning is null
                    ? Service.Shell.CloseBehaviorPolicy.Describe(installActive, runningGames)
                    : $"{warning} {Service.Shell.CloseBehaviorPolicy.Describe(installActive, runningGames)}";
                _trayService?.UpdateTooltip(Service.Shell.CloseBehaviorPolicy.BuildTooltip(
                    DataModel.ActiveGame?.DisplayName, runningGames));
                _trayService?.ShowBalloon("原神启动器Plus", text);
            }
            catch (Exception ex)
            {
                Logger.Debug($"Tray hint failed: {ex.Message}", "Tray");
            }
        }

        /// <summary>Shows a feature-specific reminder without coupling services to the tray implementation.</summary>
        public void ShowTrayNotification(string title, string text)
        {
            try { _trayService?.ShowBalloon(title, text); }
            catch (Exception ex) { Logger.Debug($"Tray notification failed: {ex.Message}", "Tray"); }
        }

        /// <summary>Explicit exit path: the shutdown handler stops install workers.</summary>
        public void ExitLauncher()
        {
            try
            {
                // Mark the window close as an explicit exit before shutting down so
                // the close behaviour never turns the exit into a hide.
                ThisMainWindow?.RequestExit();
                Shutdown();
            }
            catch (Exception ex) { Logger.Warn($"Shutdown failed: {ex.Message}", "App"); }
        }

        private void StartShellTools()
        {
            try
            {
                var toolbox = Services.GetRequiredService<Service.Shell.ToolboxSettingsService>();
                var health = Services.GetRequiredService<Service.Shell.StartupHealthService>();
                health.EnsureDefaults();
                var report = health.Evaluate();
                if (report.Problems.Count > 0) Logger.Warn(report.Summary, "Startup");

                // An interrupted migration must be finished or rolled back before any
                // service starts reading the data root.
                // Recovery runs in Program before services cache their data paths.

                // An update that crashed in the middle of the switch is confirmed or
                // rolled back before the window reports the running version.
                var updateRecovery = Service.Update.UpdateRecoveryService.RecoverDefault();
                if (updateRecovery.Handled) Logger.Info(updateRecovery.Message, "Update");

                if (toolbox.GetBool("protocol", Service.Shell.ToolboxSettingsService.ProtocolEnabledKey, true))
                {
                    var protocol = Services.GetRequiredService<Service.Shell.UrlProtocolService>();
                    if (!protocol.IsRegistered() && !protocol.Register(out string message))
                        Logger.Warn(message, "Protocol");
                }

                _singleInstanceServer = new Service.Shell.SingleInstanceChannel.Server(
                    Service.Shell.SingleInstanceChannel.BuildPipeName("GenshinLauncherPlus"),
                    message => Dispatcher.BeginInvoke(new Action(() => HandleForwardedMessage(message))));
                _singleInstanceServer.Start();

                ApplyTrayVisibility();
                ApplyBackgroundPreferences();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Shell tools did not start: {ex.Message}", "Runtime");
            }
        }

        /// <summary>Handles a protocol link or route forwarded by a second launch.</summary>
        public void HandleForwardedMessage(Service.Shell.SingleInstanceMessage message)
        {
            BringWindowToFront<MainWindow>();
            if (string.Equals(message.Kind, Service.Shell.SingleInstanceMessage.KindActivate, StringComparison.Ordinal)) return;
            HandleShellArgument(message.Payload);
            _trayService?.Hide();
        }

        public bool HandleShellArgument(string? argument)
        {
            var destinations = Models.LauncherFeatureCatalog.All
                .Where(x => x.Destination is not null)
                .Select(x => x.Destination!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var parsed = Service.Shell.ShellActionParser.Parse(argument, destinations);
            if (!parsed.Accepted || parsed.Action is null)
            {
                Logger.Warn($"Shell argument rejected: {parsed.Message}", "Protocol");
                return false;
            }

            try
            {
                switch (parsed.Action.Kind)
                {
                    case Service.Shell.ShellActionKind.StartGame:
                        if (!string.IsNullOrWhiteSpace(parsed.Action.InstallPath))
                            DataModel.SetGamePath(parsed.Action.GameBiz, parsed.Action.InstallPath!);
                        DataModel.ActiveGameBiz = parsed.Action.GameBiz;
                        _ = Services.GetRequiredService<ILaunchService>().RunGameAsync();
                        return true;
                    case Service.Shell.ShellActionKind.TrackPlaytime:
                        if (parsed.Action.ProcessId is { } pid)
                            Service.Library.PlayTimeService.StartTracker(new GameBiz(parsed.Action.GameBiz), System.Diagnostics.Process.GetProcessById(pid));
                        return true;
                    case Service.Shell.ShellActionKind.OpenFeature:
                        ThisMainWindow?.ViewModel.OpenFeatureCommand.Execute(parsed.Action.Destination!);
                        return true;
                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Shell action failed: {ex.Message}", "Protocol");
                return false;
            }
        }

        // === B6 runtime tools ===
        private Service.Runtime.Win32HotkeyRegistrar? _hotkeyRegistrar;
        private Views.SimulateInputTipsWindow? _tipsWindow;

        /// <summary>
        /// Starts running-game discovery, global shortcuts and gamepad support.
        /// Shortcut registration happens once; a conflict is reported through the
        /// tools page instead of silently failing.
        /// </summary>
        private void StartRuntimeTools()
        {
            try
            {
                var runningGames = Services.GetRequiredService<Service.Runtime.RunningGameService>();
                runningGames.Registry.GameStarted += OnRunningGamesChanged;
                runningGames.Registry.GameExited += OnRunningGamesChanged;
                runningGames.Registry.GameStarted += OnGameStarted;
                runningGames.Start();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Running game discovery did not start: {ex.Message}", "Runtime");
            }

            // Shortcuts and the gamepad fail independently: a message window that
            // cannot be created must not disable controller support (and vice versa).
            try
            {
                _hotkeyRegistrar = new Service.Runtime.Win32HotkeyRegistrar();
                var hotkeys = Services.GetRequiredService<Service.Runtime.HotkeyService>();
                hotkeys.RegisterAll(_hotkeyRegistrar);
                _hotkeyRegistrar.HotkeyPressed += (_, id) => hotkeys.Dispatch(id);
                hotkeys.Activated += OnHotkeyActivated;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Global hotkeys did not start: {ex.Message}", "Hotkey");
            }

            try
            {
                var gamepad = Services.GetRequiredService<Service.Runtime.Gamepad.GamepadService>();
                gamepad.EnableNavigation = DataModel.EnableGamepadNavigation;
                gamepad.EnableSimulateInput = DataModel.EnableGamepadSimulateInput;
                gamepad.NavigationRequested += (_, action) => ThisMainWindow?.HandleGamepadNavigation(action);
                gamepad.SimulateInputChanged += OnSimulateInputChanged;
                gamepad.Start();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Gamepad support did not start: {ex.Message}", "Gamepad");
            }
        }

        private readonly object _resourceWorkGate = new();

        private void OnRunningGamesChanged(object? sender, Service.Runtime.RunningGameInfo game)
        {
            if (sender is not Service.Runtime.RunningGameRegistry registry) return;
            lock (_resourceWorkGate)
                Service.Runtime.ResourceWork.SetPaused(registry.Count > 0);
            if (Dispatcher.CheckAccess())
                ThisMainWindow?.ApplyBackgroundResourcePolicy();
            else if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(new Action(() => ThisMainWindow?.ApplyBackgroundResourcePolicy()));
        }

        private void OnHotkeyActivated(object? sender, Service.Runtime.HotkeyBinding binding)
        {
            try
            {
                switch (binding.Id)
                {
                    case Service.Runtime.HotkeyService.IdShowMainWindow:
                        BringWindowToFront<MainWindow>();
                        break;
                    case Service.Runtime.HotkeyService.IdScreenshotCapture:
                        _ = Services.GetRequiredService<Service.Screenshot.ScreenCaptureService>().CaptureAsync();
                        break;
                    case Service.Runtime.HotkeyService.IdToggleOverlay:
                        Services.GetRequiredService<Service.Runtime.OverlayService>().Toggle();
                        break;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Hotkey action failed: {ex.Message}", "Hotkey");
            }
        }

        private void OnSimulateInputChanged(object? sender, EventArgs e)
        {
            // Raised from the gamepad poll timer; window work needs the UI thread.
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnSimulateInputChanged(sender, e)));
                return;
            }
            try
            {
                if (sender is not Service.Runtime.Gamepad.GamepadService gamepad) return;
                if (gamepad.IsSimulateInputActive)
                {
                    _tipsWindow ??= new Views.SimulateInputTipsWindow();
                    _tipsWindow.ShowFor(Services.GetRequiredService<Service.Runtime.RunningGameService>().LatestActive);
                }
                else
                {
                    // Never create the window while shutting down; just hide what exists.
                    _tipsWindow?.HideTips();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Simulated input tips failed: {ex.Message}", "Gamepad");
            }
        }

        private void OnGameStarted(object? sender, Service.Runtime.RunningGameInfo game)
        {
            if (!DataModel.GetBackgroundTasksAutoOpen()) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (ThisMainWindow?.ViewModel.CurrentPage is Views.BackgroundTasksPage) return;
                    BringWindowToFront<MainWindow>();
                    ThisMainWindow?.ViewModel.OpenFeatureCommand.Execute("background-tasks");
                }
                catch (Exception ex)
                {
                    Logger.Debug($"Background task page could not open automatically: {ex.Message}", "Install");
                }
            }));
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                _singleInstanceServer?.Dispose();
                _trayService?.Dispose();
            }
            catch (Exception ex) { Logger.Debug($"Shell shutdown cleanup failed: {ex.Message}", "App"); }
            try { Services.ShutdownAsync().GetAwaiter().GetResult(); }
            catch (Exception ex) { Logger.Warn($"Install service shutdown failed: {ex.Message}", "Install"); }
            base.OnExit(e);
        }

        private static void RunPathCheck()
        {
            foreach (var profile in Models.GameProfiles.All)
            {
                bool inGameDir = (File.Exists(profile.CnExeName) && Directory.Exists(profile.CnDataFolder))
                              || (File.Exists(profile.GlobalExeName) && Directory.Exists(profile.GlobalDataFolder));
                if (inGameDir)
                {
                    Logger.Error($"Launcher placed inside game directory of [{profile.DisplayName}] - aborting", "App");
                    DialogHelper.ShowInfo("Error: This program cannot be running in this path!");
                    Environment.Exit(0);
                    return;
                }
            }
        }

        public static void BringWindowToFront<TWindow>() where TWindow : Window, new()
        {
            TWindow? window = Current.Windows.OfType<TWindow>().FirstOrDefault();
            window ??= new TWindow();
            if (window.WindowState == WindowState.Minimized || window.Visibility != Visibility.Visible)
            {
                window.Show();
                window.WindowState = WindowState.Normal;
            }
            window.Activate();
            window.Topmost = true;
            window.Topmost = false;
            window.Focus();
        }

        public new static App Current => (App)Application.Current;

        public LoadProgramCore LoadProgramCore { get; set; }
        public ILauncherSession Session { get; }
        public AppServices Services { get; }
        public DataModel DataModel { get => Session.Data; set => Session.Data = value; }
        public List<LanguageListModel> LangList { get => Session.Languages!; set => Session.Languages = value; }
        public NoticeOverAllBase NoticeOverAllBase { get => Session.AccountOverlay!; set => Session.AccountOverlay = value; }
        public LanguageModel Language { get => Session.Language!; set => Session.Language = value; }
        public UpdateModel? UpdateObject { get => Session.Update; set => Session.Update = value; }
        public PkgUpdataModel? PkgUpdataModel { get => Session.PackageUpdate; set => Session.PackageUpdate = value; }
        public BackgroundModel? BackgroundModel { get; set; }
        public NoticeModel? NoticeObject { get => Session.Notice; set => Session.Notice = value; }
        public MainWindow ThisMainWindow { get => Session.MainWindow!; set => Session.MainWindow = value; }
        public bool IsLoadUpdated { get; set; }
        public bool IsLoadingBackground { get => Session.IsLoadingBackground; set => Session.IsLoadingBackground = value; }

        private void ApplyAccentColor()
        {
            try
            {
                // One palette implementation is shared with the background gallery,
                // so both always produce identical accent/light/dark colours.
                var palette = Service.Shell.BackgroundColorTheme.FromAccent(DataModel.AccentColor);
                var c = Service.Shell.BackgroundColorTheme.Parse(palette.Accent);
                var light = Service.Shell.BackgroundColorTheme.Parse(palette.Light);
                var dark = Service.Shell.BackgroundColorTheme.Parse(palette.Dark);
                if (c is null || light is null || dark is null) return;
                ApplyAccentResources(c.Value, light.Value, dark.Value);
            }
            catch { /* use defaults */ }
        }

        public void ApplyAccentResources(
            System.Windows.Media.Color c,
            System.Windows.Media.Color light,
            System.Windows.Media.Color dark)
        {
            try
            {

                Resources["AccentColor"] = c;
                Resources["AccentLightColor"] = light;
                Resources["AccentDarkColor"] = dark;
                Resources["AccentBrush"] = new System.Windows.Media.SolidColorBrush(c);
                Resources["AccentLightBrush"] = new System.Windows.Media.SolidColorBrush(light);
                Resources["AccentDarkBrush"] = new System.Windows.Media.SolidColorBrush(dark);
                Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(c, Wpf.Ui.Appearance.ApplicationTheme.Dark);
            }
            catch { /* use defaults */ }
        }

    }
}
