using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.IService;
using GenShin_Launcher_Plus.ViewModels;

namespace GenShin_Launcher_Plus.Core
{
    /// <summary>
    /// Application composition root.  Keeping service construction here makes
    /// feature code independent from concrete service types and gives the
    /// launcher one place to evolve towards a full DI container.
    /// </summary>
    public sealed class AppServices
    {
        private readonly ConcurrentDictionary<Type, object> _singletons = new();

        private AppServices(ILauncherSession session)
        {
            RegisterSingleton(session);
            var userDataService = new UserDataService();
            var registryService = new RegistryService();
            RegisterSingleton<IUserDataService>(userDataService);
            RegisterSingleton<IRegistryService>(registryService);
            var gameAuthCredentialStore = new Service.Community.GameAuthCredentialStore();
            RegisterSingleton(gameAuthCredentialStore);
            var gameAuthTicketService = new Service.Community.GameAuthTicketService();
            RegisterSingleton(gameAuthTicketService);
            RegisterSingleton(new LoadProgramCore(session, registryService));
            // Running game discovery is shared by launching, playtime, the overlay
            // and the gamepad, so it is constructed before its consumers.
            var runningGames = new Service.Runtime.RunningGameService(biz => session.Data.GetExactGamePath(biz.Value));
            RegisterSingleton(runningGames);
            RegisterSingleton<ILaunchService>(new LaunchService(session, userDataService, gameAuthTicketService, runningGames, gameAuthCredentialStore));
            var updateService = new UpdateService();
            RegisterSingleton<IUpdateService>(updateService);
            // The release section of the shell tools page drives the concrete updater
            // (check, stage, apply), so the type is resolvable as well.
            RegisterSingleton(updateService);
            RegisterSingleton<ISettingService>(new SettingService());
            RegisterSingleton(new GameServerSwitchService(session));
            RegisterSingleton(GameInstallCoordinator.Shared);
            RegisterSingleton(new GameInstallService(session, GameInstallCoordinator.Shared, useWorker: true));
            RegisterSingleton(new GameUninstallService(session, GameInstallCoordinator.Shared));
            RegisterSingleton(new ReservationService());
            var installIpc = new GameInstallIpcServer(GameInstallCoordinator.Shared);
            RegisterSingleton(installIpc);
            installIpc.Start();
            var libraryMaintenance = new Service.Library.LibraryDataMaintenance();
            libraryMaintenance.EnsureMigrated();
            RegisterSingleton(libraryMaintenance);
            RegisterSingleton(new Service.Library.GachaArchiveService());
            RegisterSingleton(new Service.Library.PlayTimeService());
            RegisterSingleton(new Service.Library.GachaMetadataService());
            RegisterSingleton(new Service.Library.GenshinBeyondGachaService());
            RegisterSingleton(new GameSettingsService());
            RegisterSingleton(new GraphicsProfileService());
            var communityAuth = new Service.Community.CommunityAuthService();
            RegisterSingleton(communityAuth);
            RegisterSingleton(new GameNoticeReadStateService());
            RegisterSingleton(new Service.Community.CommunityRecordService(communityAuth));
            RegisterSingleton(new Service.Community.CommunitySelfQueryService());
            RegisterSingleton(new Service.Community.CommunityGachaSyncService(communityAuth));
            var screenshotFolders = new Service.Screenshot.ScreenshotFolderService();
            var screenshotSettings = new Service.Screenshot.ScreenshotSettingsService(
                screenshotFolders.StorageRoot,
                screenshotFolders.DefaultOutputDirectory);
            RegisterSingleton(screenshotFolders);
            RegisterSingleton(screenshotSettings);
            RegisterSingleton(new Service.Screenshot.ScreenshotLibraryService());
            RegisterSingleton(new Service.Screenshot.ScreenshotImageService());
            RegisterSingleton(new Service.Screenshot.ScreenCaptureService(screenshotSettings));

            // B6 runtime: overlay, global hotkeys, gamepad and the cloud-edition
            // gacha session.  Hotkey and gamepad settings are machine-wide, so they
            // read and write the shared setup section.
            RegisterSingleton(new Service.Runtime.CloudGameService(runningGames));
            RegisterSingleton(new Service.Runtime.CloudGachaService());
            var hotkeys = new Service.Runtime.HotkeyService(
                name => session.Data.GetHotkey(name),
                (name, value) => session.Data.SetHotkey(name, value));
            RegisterSingleton(hotkeys);
            RegisterSingleton(new Service.Runtime.Gamepad.GamepadService(runningGames));
            var overlay = new Service.Runtime.OverlayService(
                runningGames,
                GetRequiredService<Service.Screenshot.ScreenCaptureService>(),
                () => App.BringWindowToFront<MainWindow>());
            RegisterSingleton(overlay);

            // B7 shell: user data location and migration, cache cleanup, toolbox,
            // protocol registration and startup checks.  The cache cleaner reads the
            // toolbox parameter lazily so a changed value takes effect immediately.
            var toolbox = new Service.Shell.ToolboxSettingsService();
            RegisterSingleton(toolbox);
            RegisterSingleton(new Service.Shell.UserDataMigrationService(
                Service.Shell.UserDataLocation.PointerPath,
                Path.Combine(Service.Shell.UserDataLocation.ConfigRoot, "UserDataMigration.journal.json")));
            RegisterSingleton(Service.Shell.CacheCleanupService.CreateDefault(
                isInstallActive: AnyInstallTaskActive,
                currentBackgroundFiles: () => MainWindow.ActiveBackgroundFiles,
                keepLogFiles: () => toolbox.GetInt(
                    "cleanup", Service.Shell.ToolboxSettingsService.CleanupKeepLogsKey, 3, 1, 30)));
            var protocol = new Service.Shell.UrlProtocolService();
            RegisterSingleton(protocol);
            RegisterSingleton(new Service.Shell.StartupHealthService(
                AppContext.BaseDirectory,
                biz => session.Data.GetExactGamePath(biz.Value),
                () => protocol.IsRegistered(),
                Service.Shell.UserDataLocation.Resolve()));

            // B8 release and feedback: self-update is registered above, and these are
            // the deployment and log-export services. Game directories and the user
            // data root are reserved paths, so an install or uninstall can never
            // overlap them.
            var reservedPaths = new List<string> { Service.Shell.UserDataLocation.Resolve() };
            reservedPaths.AddRange(Models.GameProfiles.All
                .Select(profile => session.Data.GetExactGamePath(profile.Id))
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => path!));
            var installRegistry = new Service.Update.RegistryInstallStore();
            var shortcuts = new Service.Update.ShellShortcutStore();
            RegisterSingleton(new Service.Update.InstallService(installRegistry, shortcuts, reservedPaths));
            RegisterSingleton(new Service.Update.UninstallService(installRegistry, shortcuts, reservedPaths));
            RegisterSingleton(new Service.Update.LogFeedbackService(
                Path.Combine(AppContext.BaseDirectory, "Logs"),
                () => Service.Update.LogFeedbackService.DescribeEnvironment(
                    AppContext.BaseDirectory,
                    Service.Shell.UserDataLocation.Resolve(),
                    Service.Update.LauncherInstallLayout.Detect(AppContext.BaseDirectory, null, null).Type.ToString())));
        }

        private static bool AnyInstallTaskActive()
        {
            var coordinator = GameInstallCoordinator.Shared;
            return Models.GameProfiles.All.Any(profile => coordinator.HasActiveTaskForProduct(profile.Id));
        }

        public static AppServices CreateDefault(ILauncherSession session) => new(session);

        public async Task ShutdownAsync()
        {
            await GetRequiredService<GameInstallCoordinator>().StopAllAsync().ConfigureAwait(false);
            GetRequiredService<Service.Screenshot.ScreenshotLibraryService>().Dispose();
            // Release runtime tools first: hotkeys must be unregistered and any
            // simulated input released before the process goes away.
            GetRequiredService<Service.Runtime.OverlayService>().Dispose();
            GetRequiredService<Service.Runtime.Gamepad.GamepadService>().Dispose();
            GetRequiredService<Service.Runtime.HotkeyService>().Dispose();
            GetRequiredService<Service.Runtime.CloudGachaService>().Dispose();
            GetRequiredService<Service.Runtime.RunningGameService>().Dispose();
            if (_singletons.TryGetValue(typeof(GameInstallIpcServer), out var ipc) && ipc is GameInstallIpcServer server)
                await server.DisposeAsync().ConfigureAwait(false);
        }

        public T GetRequiredService<T>() where T : class
        {
            if (_singletons.TryGetValue(typeof(T), out var service))
                return (T)service;

            throw new InvalidOperationException($"Service '{typeof(T).FullName}' is not registered.");
        }

        public GameInstallService CreateGameInstallService() => GetRequiredService<GameInstallService>();

        public IMainWindowService CreateMainWindowService(MainWindow window, MainWindowViewModel viewModel) => new MainService(GetRequiredService<ILauncherSession>(), window, viewModel);

        public ILauncherNavigationService CreateLauncherNavigationService() => new LauncherNavigationService();

        public MainWindowViewModel CreateMainWindowViewModel(MainWindow window) => new(
            window,
            GetRequiredService<IUpdateService>(),
            GetRequiredService<ILaunchService>(),
            GetRequiredService<LoadProgramCore>(),
            GetRequiredService<ILauncherSession>(),
            CreateGameInstallService(),
            GetRequiredService<GameServerSwitchService>(),
            CreateMainWindowService,
            CreateLauncherNavigationService(),
            GetRequiredService<GameUninstallService>(),
            GetRequiredService<IRegistryService>(),
            GetRequiredService<IUserDataService>(),
            GetRequiredService<Service.Library.PlayTimeService>());

        public HomePageViewModel CreateHomePageViewModel() => new(
            GetRequiredService<ILaunchService>(),
            GetRequiredService<ILauncherSession>());

        public UsersPageViewModel CreateUsersPageViewModel() => new(
            GetRequiredService<IRegistryService>(),
            GetRequiredService<IUserDataService>());

        public UpdatePageViewModel CreateUpdatePageViewModel() => new(GetRequiredService<IUpdateService>());

        public SettingsPageViewModel CreateSettingsPageViewModel(int mode) => new(
            mode,
            GetRequiredService<ISettingService>(),
            GetRequiredService<IUserDataService>(),
            GetRequiredService<IRegistryService>(),
            GetRequiredService<IUpdateService>(),
            CreateGameInstallService);

        private void RegisterSingleton<T>(T service) where T : class
        {
            if (!_singletons.TryAdd(typeof(T), service))
                throw new InvalidOperationException($"Service '{typeof(T).FullName}' is already registered.");
        }
    }
}
