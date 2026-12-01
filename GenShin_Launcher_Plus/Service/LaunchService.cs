using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Service.IService;
using GenShin_Launcher_Plus.Service.Community;

namespace GenShin_Launcher_Plus.Service
{
    public class LaunchService : ILaunchService
    {
        private readonly ILauncherSession _session;
        private readonly IUserDataService _userDataService;
        private readonly GameAuthTicketService? _gameAuthTicketService;
        private readonly Runtime.RunningGameService? _runningGames;
        private readonly GameAuthCredentialStore? _gameAuthCredentialStore;

        public LaunchService(
            ILauncherSession session,
            IUserDataService userDataService,
            GameAuthTicketService? gameAuthTicketService = null,
            Runtime.RunningGameService? runningGames = null,
            GameAuthCredentialStore? gameAuthCredentialStore = null)
        {
            _session = session;
            _userDataService = userDataService;
            _gameAuthTicketService = gameAuthTicketService;
            _runningGames = runningGames;
            _gameAuthCredentialStore = gameAuthCredentialStore;
        }

        public async Task RunGameAsync()
        {
            await StartGameAsync().ConfigureAwait(false);
        }

        public async Task<GameLaunchResult> StartGameAsync(CancellationToken ct = default)
        {
            var biz = _session.Data.ActiveBiz;
            var profile = _session.Data.ActiveGame;
            if (profile == null)
            {
                Logger.Error("ActiveGame is null for {biz}", "Launch");
                return ShowLaunchFailure(GameLaunchStatus.InvalidConfiguration, _session.Language?.PathErrorMessageStr ?? "游戏配置不存在。");
            }
            // Do not launch through the legacy per-game fallback: it may be
            // another server's client after the user switches GameBiz.
            var gamePath = _session.Data.GetExactGamePath(biz.Value);
            if (string.IsNullOrWhiteSpace(gamePath))
            {
                Logger.Warn($"No exact install path configured for {biz}", "Launch");
                return ShowLaunchFailure(GameLaunchStatus.NotInstalled, _session.Language?.PathErrorMessageStr ?? "请先设置游戏目录。");
            }

            if (biz.Game == "genshin")
            {
                var settingsService = new GameSettingsService();
                if (!settingsService.TryWriteGenshinHdrEnabled(
                        biz,
                        _session.Data.GetEnableGenshinHDR(biz.Value),
                        out var hdrError))
                    Logger.Warn(hdrError ?? "Unable to apply Genshin HDR switch.", "Launch");
            }

            var graphics = HoYoPlayApiService.GetDXConfigForLaunchAsync(biz.Value, ct);
            // Apply server config before launching (Starward-style)
            var configService = new GameConfigService(profile, biz, gamePath);
            if (!await configService.ApplyServerConfigAsync(ct))
            {
                return ShowLaunchFailure(GameLaunchStatus.Failed, "Bilibili 登录 SDK 下载失败，请检查网络后重试。");
            }

            var launcher = new GameLaunchService(_session, _runningGames);
            var ticket = GetLoginTicketAsync(biz, ct);
            var dxConfig = await graphics.ConfigureAwait(false);
            var loginTicket = await ticket.ConfigureAwait(false);
            var request = launcher.BuildRequest(biz, gamePath, dxConfig, out var buildError, loginTicket);
            if (request == null)
                return ShowLaunchFailure(GameLaunchStatus.InvalidConfiguration, buildError ?? "启动参数无效。");

            var result = await launcher.StartAsync(request, ct).ConfigureAwait(false);
            if (!result.IsSuccess)
                return ShowLaunchFailure(result.Status, result.ErrorMessage ?? "游戏启动失败。");
            return result;
        }

        private async Task<string?> GetLoginTicketAsync(GameBiz biz, CancellationToken ct)
        {
            var authBiz = new GameBizParts(biz.Value);
            if (_gameAuthTicketService is null || !GameAuthTicketService.SupportsGame(authBiz)) return null;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            string? current = _gameAuthTicketService.TryGetLaunchArgument(biz.Value, now);
            if (current is not null) return current;

            if (_gameAuthCredentialStore?.TryGet(out var credential) != true)
                return null;

            try
            {
                await _gameAuthTicketService.CreateAsync(authBiz, credential, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Logger.Warn("Stored game-login credential verification was cancelled.", "Launch");
            }
            catch (Exception ex)
            {
                // Never include the server response or credential-bearing request
                // data in launcher logs. Launch can still proceed without a ticket.
                Logger.Warn($"Stored game-login credential verification failed ({ex.GetType().Name}).", "Launch");
            }

            return _gameAuthTicketService.TryGetLaunchArgument(biz.Value, DateTimeOffset.UtcNow);
        }

        public bool IsGameRunning()
            => GameLaunchService.IsGameRunning(_session.Data.ActiveBiz, _session.Data.GetExactGamePath(_session.Data.ActiveGameBiz));

        private GameLaunchResult ShowLaunchFailure(GameLaunchStatus status, string message)
        {
            Logger.Warn($"Game launch result={status}: {message}", "Launch");
            if (Application.Current?.Dispatcher is { HasShutdownStarted: false })
                Application.Current.Dispatcher.Invoke(() => DialogHelper.ShowWarning(message, _session.Language?.Error ?? "错误"));
            return GameLaunchResult.Failure(status, message);
        }

        public void ReadUserList()
        {
            _session.AccountOverlay!.UserLists = _userDataService.ReadUserList()
                .FindAll(x => string.Equals(x.GameBiz, _session.Data.ActiveGameBiz, System.StringComparison.OrdinalIgnoreCase));
        }
    }
}
