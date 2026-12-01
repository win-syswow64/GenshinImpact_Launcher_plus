using System;
using System.IO;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.IService;
using GenShin_Launcher_Plus.ViewModels;
using Newtonsoft.Json;

namespace GenShin_Launcher_Plus.Service
{
    public class MainService : IMainWindowService
    {
        private static readonly System.Threading.SemaphoreSlim _bgSemaphore = new(1, 1);
        private static readonly object _backgroundCancellationLock = new();
        private static CancellationTokenSource? _backgroundLoadCts;
        private static long _backgroundLoadGeneration;
        private readonly ILauncherSession _session;

        public MainService(ILauncherSession session, MainWindow main, MainWindowViewModel vm)
        {
            _session = session;
            _ = InitializeAsync(main, vm);
        }

        private async Task InitializeAsync(MainWindow main, MainWindowViewModel vm)
        {
            try
            {
                var background = MainBackgroundLoadAsync(vm);
                bool pathsChanged = await CheckConfigAsync(main);
                if (pathsChanged)
                    vm.RefreshGameSelector(reloadBackground: false);
                await background;
            }
            catch (Exception ex)
            {
                Logger.Warn("Launcher initialization failed: " + ex.Message, "Main");
            }
        }

        public async Task CheckNotice()
        {
            Logger.Debug("Checking for notices", "Main");
            string json = await HtmlHelper.GetInfoFromHtmlAsync("Notice");
            _session.Notice = JsonConvert.DeserializeObject<NoticeModel>(json) ?? new();
        }

        public async Task MainBackgroundLoadAsync(MainWindowViewModel vm)
        {
            long generation = Interlocked.Increment(ref _backgroundLoadGeneration);
            string gameBiz = _session.Data.ActiveGameBiz;
            _session.IsLoadingBackground = true;
            Logger.Debug("Loading background", "Main");
            try
            {
                await LoadGameBackgroundAsync();
            }
            catch (OperationCanceledException)
            {
                Logger.Debug("Background load canceled", "Background");
            }
            catch (Exception ex)
            {
                Logger.Warn("Background load failed: " + ex.Message, "Background");
                Logger.Warn("Stack trace: " + ex.StackTrace, "Background");
                System.Windows.Application.Current.Dispatcher.Invoke(() =>
                {
                    if (Volatile.Read(ref _backgroundLoadGeneration) != generation || _session.Data.ActiveGameBiz != gameBiz) return;
                    _session.MainWindow?.SetBackgroundResource(
                        "pack://application:,,,/Images/FluentHero.jpg");
                });
            }
            finally
            {
                // A canceled predecessor must not hide the loading state of
                // the newer request that replaced it.
                if (Volatile.Read(ref _backgroundLoadGeneration) == generation)
                    _session.IsLoadingBackground = false;
            }
        }

        public async Task LoadGameBackgroundAsync(CancellationToken cancellationToken = default)
        {
            CancellationTokenSource loadCts;
            lock (_backgroundCancellationLock)
            {
                _backgroundLoadCts?.Cancel();
                loadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _backgroundLoadCts = loadCts;
            }

            var entered = false;
            try
            {
                // The newest request cancels the old conversion/download and
                // then waits for it to release the shared coordinator. Never
                // discard the newest background request on an arbitrary wait.
                await _bgSemaphore.WaitAsync(loadCts.Token);
                entered = true;

                await LoadGameBackgroundCoreAsync(loadCts.Token);
            }
            finally
            {
                if (entered)
                    _bgSemaphore.Release();
                lock (_backgroundCancellationLock)
                {
                    if (ReferenceEquals(_backgroundLoadCts, loadCts))
                        _backgroundLoadCts = null;
                }
                loadCts.Dispose();
            }
        }

        private async Task LoadGameBackgroundCoreAsync(CancellationToken cancellationToken)
        {
            var main = _session.MainWindow;
            var profile = _session.Data.ActiveGame;
            if (main == null || profile == null) return;
            string gameBiz = _session.Data.ActiveGameBiz;
            string selection = _session.Data.GetSelectedBackgroundId(profile.Id);
            string custom = _session.Data.GetCustomBackground(profile.Id);
            string legacy = _session.Data.BackgroundPath;
            HomeBackground? displayed = null;

            var background = await Task.Run(() => HomeBackgroundService.LoadAsync(
                profile, gameBiz, selection, custom, legacy, PublishAsync, cancellationToken), cancellationToken);
            await PublishAsync(background);

            async Task PublishAsync(HomeBackground item)
            {
                await main.Dispatcher.InvokeAsync(() =>
                {
                    if (cancellationToken.IsCancellationRequested || _session.Data.ActiveGameBiz != gameBiz || item == displayed)
                        return;
                    displayed = item;
                    if (item.Path is not { } path)
                        main.SetBackgroundResource("pack://application:,,,/Images/FluentHero.jpg");
                    else if (item.IsVideo)
                        main.SetBackgroundVideo(path, item.Overlay, item.Poster, item.OriginalVideo);
                    else
                        main.SetBackgroundImage(path);
                }, System.Windows.Threading.DispatcherPriority.Background, cancellationToken);
            }
        }

        public async Task<bool> CheckConfigAsync(MainWindow main)
        {
            string userDataRoot = Service.Shell.UserDataLocation.Resolve();
            if (!Directory.Exists(userDataRoot))
                Directory.CreateDirectory(userDataRoot);

            // Snapshot configuration on the UI thread. Registry and directory
            // enumeration then runs in the background without touching the
            // non-thread-safe INI parser.
            var inputs = GameProfiles.All
                .SelectMany(profile => profile.GetSupportedServers().Select(biz => new GamePathScanInput(
                    profile,
                    biz,
                    _session.Data.GetExactGamePath(biz.Value),
                    _session.Data.GetGamePath(biz.Value))))
                .ToList();

            var repairs = await Task.Run(() => ScanGamePaths(inputs));
            bool changed = false;
            foreach (var repair in repairs)
            {
                // Do not overwrite a path the user changed while scanning.
                string current = _session.Data.GetExactGamePath(repair.Biz.Value);
                if (!PathsEqual(current, repair.OriginalPath))
                    continue;

                _session.Data.SetGamePath(repair.Biz.Value, repair.NewPath ?? string.Empty);
                Logger.Info(string.IsNullOrWhiteSpace(repair.NewPath)
                    ? $"Removed invalid cross-server path for {repair.Biz}: {repair.OriginalPath}"
                    : $"Auto-found game path: {repair.NewPath} ({repair.Biz})", "Main");
                changed = true;
            }
            return changed;
        }

        private static List<GamePathRepair> ScanGamePaths(IReadOnlyList<GamePathScanInput> inputs)
        {
            var repairs = new List<GamePathRepair>();
            foreach (var input in inputs)
            {
                if (!string.IsNullOrWhiteSpace(input.ExactPath) &&
                    GameStateService.IsGameInstalled(
                        input.ExactPath,
                        input.Profile,
                        input.Biz,
                        trustExplicitPath: true))
                    continue;

                // FindGame can carry a trusted per-biz registry hint even when
                // a same-name client has an incomplete config.ini.
                var foundPath = GameSearchService.FindGame(input.Profile, input.Biz.Server)?.Path;
                if (string.IsNullOrWhiteSpace(foundPath))
                {
                    var candidates = GameInstallService.GetKnownGamePathCandidates(
                        input.Profile,
                        input.Biz.Server,
                        new[] { input.ExactPath, input.FallbackPath });
                    foundPath = candidates.FirstOrDefault(path =>
                        GameStateService.IsGameInstalled(path, input.Profile, input.Biz));
                }
                if (!string.IsNullOrWhiteSpace(foundPath))
                {
                    if (!PathsEqual(foundPath, input.ExactPath))
                        repairs.Add(new GamePathRepair(input.Biz, input.ExactPath, foundPath));
                    continue;
                }

                // Clear an online path that visibly belongs to another server,
                // but retain unavailable external-drive paths.
                if (!string.IsNullOrWhiteSpace(input.ExactPath) &&
                    Directory.Exists(input.ExactPath) &&
                    IsConfirmedDifferentServer(input.ExactPath, input.Profile, input.Biz))
                    repairs.Add(new GamePathRepair(input.Biz, input.ExactPath, string.Empty));
            }
            return repairs;
        }

        private static bool IsConfirmedDifferentServer(string path, GameProfile profile, GameBiz expectedBiz)
        {
            var detectedServer = GameSearchService.DetectServerFromConfig(path);
            if (!string.IsNullOrWhiteSpace(detectedServer))
                return !string.Equals(detectedServer, expectedBiz.Server, StringComparison.OrdinalIgnoreCase);

            // When executable names differ they can prove CN/global.  A
            // same-name executable cannot prove a server and must not cause
            // an explicitly configured legacy path to be deleted.
            if (string.Equals(profile.CnExeName, profile.GlobalExeName, StringComparison.OrdinalIgnoreCase))
                return false;

            bool hasCnExe = File.Exists(Path.Combine(path, profile.CnExeName));
            bool hasGlobalExe = File.Exists(Path.Combine(path, profile.GlobalExeName));
            return expectedBiz.IsGlobalServer()
                ? hasCnExe && !hasGlobalExe
                : hasGlobalExe && !hasCnExe;
        }

        private static bool PathsEqual(string? left, string? right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
                return string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right);
            try
            {
                return string.Equals(
                    Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch { return string.Equals(left, right, StringComparison.OrdinalIgnoreCase); }
        }

        private sealed record GamePathScanInput(
            GameProfile Profile,
            GameBiz Biz,
            string? ExactPath,
            string? FallbackPath);

        private sealed record GamePathRepair(GameBiz Biz, string? OriginalPath, string? NewPath);
    }
}
