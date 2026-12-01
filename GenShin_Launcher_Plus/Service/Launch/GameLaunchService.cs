using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;

namespace GenShin_Launcher_Plus.Service;

/// <summary>
/// 按游戏区服构造启动请求，校验启动文件和工作目录，统一管理实际游戏进程。
/// </summary>
public sealed class GameLaunchService
{
    private const int ErrorCancelled = 0x4C7;
    private readonly ILauncherSession _session;
    private readonly Runtime.RunningGameService? _runningGames;

    public GameLaunchService(ILauncherSession session, Runtime.RunningGameService? runningGames = null)
    {
        _session = session;
        _runningGames = runningGames;
    }

    public GameLaunchRequest? BuildRequest(GameBiz biz, string installPath, GameDXConfig? dxConfig, out string? error)
        => BuildRequest(biz, installPath, dxConfig, out error, null);

    public GameLaunchRequest? BuildRequest(GameBiz biz, string installPath, GameDXConfig? dxConfig, out string? error, string? loginAuthTicket)
    {
        error = null;
        if (!biz.IsKnown())
        {
            error = "未知游戏或服务器。";
            return null;
        }
        if (!GameInstallPathPolicy.TryNormalize(installPath, out var normalized, out error) || !Directory.Exists(normalized))
        {
            error ??= "游戏目录不存在。";
            return null;
        }

        var profile = GameProfiles.FindById(biz.Game);
        if (profile == null)
        {
            error = "未找到游戏配置。";
            return null;
        }

        var (installedGame, installedServer) = GameSearchService.ReadInstalledIdentity(normalized);
        if (installedGame != null && !string.Equals(installedGame, biz.Game, StringComparison.OrdinalIgnoreCase))
        {
            error = "所选目录属于其他游戏，请重新定位客户端。";
            return null;
        }
        if (!biz.MatchesInstalledServer(installedServer))
        {
            error = $"所选目录属于 {installedServer} 服，请先定位当前区服的安装目录。";
            return null;
        }

        if (biz.IsBilibili() && profile.BilibiliSdkPath is { } sdkPath
            && !File.Exists(Path.Combine(normalized, profile.GetDataFolder(biz), sdkPath)))
        {
            error = "当前渠道客户端缺少登录 SDK，请通过资源修复重新安装。";
            return null;
        }

        var configuredExe = GameStateService.GetConfiguredExecutableName(normalized);
        var exeName = string.IsNullOrWhiteSpace(configuredExe) ? profile.GetExeName(biz) : configuredExe;
        var gameExe = Path.Combine(normalized, exeName);
        if (!File.Exists(gameExe))
        {
            error = $"未找到游戏程序：{exeName}";
            return null;
        }

        var useTool = _session.Data.GetUseThirdPartyTool(biz.Value);
        var toolPath = _session.Data.GetThirdPartyToolPath(biz.Value).Trim();
        if (useTool)
        {
            if (string.IsNullOrWhiteSpace(toolPath) || !File.Exists(toolPath))
            {
                error = "第三方启动工具不存在，请重新选择工具路径。";
                return null;
            }
            if (!IsAllowedToolExtension(toolPath))
            {
                error = "第三方工具只支持 EXE、BAT 或 CMD 文件。";
                return null;
            }
        }

        var customArguments = _session.Data.GetLaunchArguments(biz.Value).Trim();
        if (customArguments.IndexOf('\0') >= 0 || customArguments.Contains('\r') || customArguments.Contains('\n'))
        {
            error = "启动参数包含非法控制字符。";
            return null;
        }
        if (!string.IsNullOrWhiteSpace(loginAuthTicket) && !CommandLineSafety.IsSafeArgumentList(loginAuthTicket))
        {
            error = "游戏登录票据包含非法启动字符。";
            return null;
        }

        var builder = new CommandLineBuilder()
            .AppendIf("-popupwindow", _session.Data.GetLaunchBorderless(biz.Value))
            .Append("-screen-fullscreen", _session.Data.GetLaunchFullscreen(biz.Value))
            .Append("-screen-height", _session.Data.GetLaunchHeight(biz.Value))
            .Append("-screen-width", _session.Data.GetLaunchWidth(biz.Value));

        if (dxConfig?.SupportsDX12 == true)
        {
            bool useDX12 = _session.Data.GetDX12Preference(biz.Value) ?? dxConfig.UseDX12ByDefault;
            var dxArgs = useDX12 ? GetSafeDX12Arguments(dxConfig) : dxConfig.DX11CmdArgs?.Trim() ?? "";
            if (!CommandLineSafety.IsSafeArgumentList(dxArgs)) dxArgs = "";
            if (!string.IsNullOrWhiteSpace(dxArgs)) builder.AppendRaw(dxArgs);
        }
        var ticketArguments = string.IsNullOrWhiteSpace(loginAuthTicket) ? "" :
            (loginAuthTicket.StartsWith("login_auth_ticket=", StringComparison.Ordinal) ? loginAuthTicket.Trim() : "login_auth_ticket=" + loginAuthTicket.Trim());
        var arguments = CombineArguments(CombineArguments(builder.ToString(), customArguments), ticketArguments);
        var mode = useTool
            ? GameLaunchMode.ThirdPartyTool
            : _session.Data.GetStartGameWithCommandShell(biz.Value) ? GameLaunchMode.CommandShell : GameLaunchMode.Direct;
        return new GameLaunchRequest(
            biz,
            normalized,
            gameExe,
            arguments,
            mode == GameLaunchMode.ThirdPartyTool ? Path.GetDirectoryName(Path.GetFullPath(toolPath))! : normalized,
            mode,
            useTool ? Path.GetFullPath(toolPath) : null,
            UseRunAs: true);
    }

    public async Task<GameLaunchResult> StartAsync(GameLaunchRequest request, CancellationToken ct = default)
    {
        if (FindRunningProcess(request.GameBiz, request.InstallPath) is Process running)
        {
            var id = running.Id;
            running.Dispose();
            return new GameLaunchResult { Status = GameLaunchStatus.AlreadyRunning, GameProcessId = id };
        }

        var shellMode = request.Mode == GameLaunchMode.CommandShell ||
                        (request.Mode == GameLaunchMode.ThirdPartyTool &&
                         request.ThirdPartyToolPath is { Length: > 0 } tool &&
                         IsCommandScript(tool));
        if (shellMode && !CommandLineSafety.IsSafeForCommandShell(request.Arguments))
            return GameLaunchResult.Failure(GameLaunchStatus.InvalidConfiguration, "CMD 启动参数包含 shell 控制字符，已拒绝执行。");

        Process? launcher = null;
        try
        {
            var startInfo = CreateStartInfo(request);
            Logger.Info($"Starting game ({request.GameBiz}) mode={request.Mode} path={startInfo.FileName} args={RedactSensitiveArguments(startInfo.Arguments)}", "Launch");
            launcher = Process.Start(startInfo);
            if (launcher == null)
                return GameLaunchResult.Failure(GameLaunchStatus.Failed, "系统未能创建游戏进程。");

            Process? gameProcess = request.Mode == GameLaunchMode.Direct
                ? launcher
                : await WaitForGameProcessAsync(request.GameBiz, request.InstallPath, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            Runtime.RunningGameInfo? tracked = null;
            if (gameProcess != null)
            {
                try { tracked = _runningGames?.Track(request.GameBiz, gameProcess); }
                catch (Exception ex) { Logger.Warn($"Unable to register running game: {ex.GetType().Name}", "Launch"); }
                try { Library.PlayTimeService.StartTracker(request.GameBiz, gameProcess); }
                catch (Exception ex) { Logger.Warn($"Unable to start playtime tracker: {ex.GetType().Name}", "Launch"); }
            }

            if (request.Mode != GameLaunchMode.Direct && gameProcess == null)
                return GameLaunchResult.Failure(
                    GameLaunchStatus.Failed,
                    "启动工具未在限定时间内创建对应的真实游戏进程。");

            await SetLauncherWindowStateAsync(WindowState.Minimized).ConfigureAwait(false);
            if (_session.Data.IsRunThenClose)
            {
                var launcherId = launcher.Id;
                var gameId = gameProcess?.Id;
                if (gameProcess is not null && !ReferenceEquals(gameProcess, launcher)) gameProcess.Dispose();
                return GameLaunchResult.Started(launcherId, gameId);
            }

            if (gameProcess != null)
            {
                await gameProcess.WaitForExitAsync(ct).ConfigureAwait(false);
                if (tracked != null) _runningGames?.Registry.Remove(tracked.IdentityKey);
                await SetLauncherWindowStateAsync(WindowState.Normal).ConfigureAwait(false);
                var id = gameProcess.Id;
                if (!ReferenceEquals(gameProcess, launcher)) gameProcess.Dispose();
                return GameLaunchResult.Started(launcherProcessId: null, gameProcessId: id);
            }

            // A tool can take longer than the tracking window to create the
            // game.  Keep the launch successful and do not claim a game PID.
            return GameLaunchResult.Started(launcher.Id);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return GameLaunchResult.Failure(GameLaunchStatus.Cancelled, "用户取消了管理员权限请求。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { if (launcher is { HasExited: false }) launcher.Kill(entireProcessTree: true); } catch { }
            return GameLaunchResult.Failure(GameLaunchStatus.Cancelled, "启动已取消。");
        }
        catch (Exception ex)
        {
            Logger.Warn($"Game launch failed: {ex.Message}", "Launch");
            return GameLaunchResult.Failure(GameLaunchStatus.Failed, ex.Message);
        }
        finally
        {
            try { launcher?.Dispose(); } catch { }
        }
    }

    private static async Task SetLauncherWindowStateAsync(WindowState state)
    {
        if (Application.Current is not { } app || app.Dispatcher.HasShutdownStarted) return;
        await app.Dispatcher.InvokeAsync(() =>
        {
            if (app.MainWindow is Window window) window.WindowState = state;
        });
    }

    public static Process? FindRunningProcess(GameBiz biz, string? installPath)
    {
        var profile = GameProfiles.FindById(biz.Game);
        if (profile == null) return null;
        var expectedName = Path.GetFileNameWithoutExtension(
            !string.IsNullOrWhiteSpace(installPath) ? GameStateService.GetConfiguredExecutableName(installPath) ?? profile.GetExeName(biz) : profile.GetExeName(biz));
        if (string.IsNullOrWhiteSpace(expectedName)) return null;
        foreach (var process in Process.GetProcessesByName(expectedName))
        {
            try
            {
                if (process.HasExited) { process.Dispose(); continue; }
                if (string.IsNullOrWhiteSpace(installPath)) return process;
                var path = process.MainModule?.FileName;
                if (path != null && PathsEqual(Path.GetDirectoryName(path)!, installPath)) return process;
            }
            catch { process.Dispose(); }
        }
        return null;
    }

    public static bool IsGameRunning(GameBiz biz, string? installPath)
    {
        using var process = FindRunningProcess(biz, installPath);
        return process != null;
    }

    public static string GetSafeDX12Arguments(GameDXConfig config)
    {
        if (!config.SupportsDX12) return "";
        var value = string.IsNullOrWhiteSpace(config.CmdArgs) ? "-use-d3d12" : config.CmdArgs.Trim();
        if (value.Length == 0) return "";
        return CommandLineSafety.IsSafeArgumentList(value) ? value : "";
    }

    public static string CombineArguments(string baseArguments, string customArguments)
        => string.Join(" ", new[] { baseArguments.Trim(), customArguments.Trim() }.Where(x => x.Length > 0));

    public static string RedactSensitiveArguments(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        string redacted = value;
        foreach (string marker in new[] { "login_auth_ticket=", "authkey=", "stoken=", "ltoken=", "cookie_token=" })
        {
            int searchFrom = 0;
            while (searchFrom < redacted.Length && redacted.IndexOf(marker, searchFrom, StringComparison.OrdinalIgnoreCase) is int start && start >= 0)
            {
                int valueStart = start + marker.Length;
                int valueEnd = valueStart;
                while (valueEnd < redacted.Length && !char.IsWhiteSpace(redacted[valueEnd])) valueEnd++;
                redacted = redacted[..valueStart] + "<redacted>" + redacted[valueEnd..];
                searchFrom = valueStart + "<redacted>".Length;
            }
        }
        return redacted;
    }

    public static string BuildCommandShellArguments(GameLaunchRequest request)
    {
        var executable = QuoteCommandArgument(request.ExecutablePath);
        var workingDirectory = QuoteCommandArgument(request.InstallPath);
        var arguments = request.Arguments.Trim();
        return $"/d /s /c start \"\" /d {workingDirectory} {executable}{(arguments.Length == 0 ? "" : " " + arguments)}";
    }

    private static ProcessStartInfo CreateStartInfo(GameLaunchRequest request)
    {
        if (request.Mode == GameLaunchMode.CommandShell)
        {
            return new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                Arguments = BuildCommandShellArguments(request),
                WorkingDirectory = request.InstallPath,
                UseShellExecute = true,
                Verb = request.UseRunAs ? "runas" : "",
            };
        }

        if (request.Mode == GameLaunchMode.ThirdPartyTool && request.ThirdPartyToolPath is { Length: > 0 } tool)
        {
            var extension = Path.GetExtension(tool);
            if (extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessStartInfo
                {
                    FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                    Arguments = $"/d /s /c {QuoteCommandArgument(tool)}{(request.Arguments.Length == 0 ? "" : " " + request.Arguments.Trim())}",
                    WorkingDirectory = Path.GetDirectoryName(tool)!,
                    UseShellExecute = true,
                    Verb = request.UseRunAs ? "runas" : "",
                };
            }
            return new ProcessStartInfo
            {
                FileName = tool,
                Arguments = request.Arguments,
                WorkingDirectory = Path.GetDirectoryName(tool)!,
                UseShellExecute = true,
                Verb = request.UseRunAs ? "runas" : "",
            };
        }

        return new ProcessStartInfo
        {
            FileName = request.ExecutablePath,
            Arguments = request.Arguments,
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = true,
            Verb = request.UseRunAs ? "runas" : "",
        };
    }

    private static async Task<Process?> WaitForGameProcessAsync(GameBiz biz, string installPath, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var process = FindRunningProcess(biz, installPath);
            if (process != null) return process;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        return null;
    }

    private static bool IsAllowedToolExtension(string path)
        => Path.GetExtension(path) is ".exe" or ".bat" or ".cmd";

    private static bool IsCommandScript(string path)
        => Path.GetExtension(path) is ".bat" or ".cmd";

    private static string QuoteCommandArgument(string value)
        => $"\"{value.Replace("\"", "\\\"")}\"";

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            var a = Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var b = Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}

public static class CommandLineSafety
{
    public static bool IsSafeForCommandShell(string value)
        => !string.IsNullOrEmpty(value) && value.IndexOfAny(new[] { '\0', '\r', '\n', '&', '|', '<', '>', '^', '%', '!' }) < 0;

    public static bool IsSafeArgumentList(string value)
        => !string.IsNullOrWhiteSpace(value) && value.IndexOfAny(new[] { '\0', '\r', '\n', '&', '|', '<', '>', '^', ';', '%', '!' }) < 0;
}
