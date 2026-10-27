using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Service.Runtime;

public sealed record CloudGameStatus(
    bool Supported,
    bool Installed,
    string? ExecutablePath,
    string? DownloadUrl,
    int? RunningProcessId,
    string Message)
{
    public bool CanStart => Supported && Installed && RunningProcessId is null;
}

public sealed record CloudGameStartResult(bool Started, int? ProcessId, string Message);

/// <summary>
/// Cloud client detection and launch. Detection reuses the registry-derived
/// executable lookup and only reports a process that lives in the current
/// session, so a client running under another user is never claimed as ours.
/// Starting a cloud client also registers it with the running game service so
/// playtime and the overlay treat it like any other tracked instance.
/// </summary>
public sealed class CloudGameService
{
    private readonly RunningGameService? _runningGames;

    public CloudGameService(RunningGameService? runningGames = null) => _runningGames = runningGames;

    public static bool IsSupported(GameBiz biz) => CloudGameLauncher.IsSupported(biz);

    public static CloudGameStatus Describe(GameBiz biz)
    {
        string? downloadUrl = IsSupported(biz) ? CloudGameLauncher.GetDownloadUrl(biz) : null;
        if (!IsSupported(biz))
            return new CloudGameStatus(false, false, null, null, null, "当前区服没有可用的云游戏客户端。");

        string? exe = SafeFindExecutable(biz);
        int? running = exe is null ? null : FindRunningProcessId(exe);
        if (string.IsNullOrWhiteSpace(exe))
            return new CloudGameStatus(true, false, null, downloadUrl, null, "未检测到云游戏客户端，可前往官网下载。");
        if (running is { } pid)
            return new CloudGameStatus(true, true, exe, downloadUrl, pid, $"云游戏客户端正在运行（PID {pid}）。");
        return new CloudGameStatus(true, true, exe, downloadUrl, null, "云游戏客户端已安装，可以启动。");
    }

    public CloudGameStartResult Start(GameBiz biz, out Process? process)
    {
        process = null;
        var status = Describe(biz);
        if (!status.Supported) return new CloudGameStartResult(false, null, status.Message);
        if (!status.Installed || status.ExecutablePath is null) return new CloudGameStartResult(false, null, status.Message);
        if (status.RunningProcessId is { } runningPid)
            return new CloudGameStartResult(false, runningPid, $"云游戏客户端已经在运行（PID {runningPid}）。");

        try
        {
            process = Process.Start(new ProcessStartInfo(status.ExecutablePath)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(status.ExecutablePath),
            });
            if (process is null) return new CloudGameStartResult(false, null, "云游戏客户端未能启动。");
            _runningGames?.Track(biz, process);
            return new CloudGameStartResult(true, process.Id, "云游戏客户端已启动。");
        }
        catch (Exception ex)
        {
            process?.Dispose();
            process = null;
            return new CloudGameStartResult(false, null, $"云游戏客户端启动失败：{ex.Message}");
        }
    }

    public static string? SafeFindExecutable(GameBiz biz)
    {
        try { return CloudGameLauncher.FindExecutable(biz); }
        catch { return null; }
    }

    /// <summary>Process id of a same-session client with this executable, or null.</summary>
    public static int? FindRunningProcessId(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return null;
        string name;
        try { name = Path.GetFileNameWithoutExtension(executablePath); }
        catch { return null; }
        if (string.IsNullOrWhiteSpace(name)) return null;

        int sessionId;
        try { using var current = Process.GetCurrentProcess(); sessionId = current.SessionId; }
        catch { return null; }

        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                if (process.SessionId != sessionId) continue;
                if (process.HasExited) continue;
                return process.Id;
            }
            catch { /* process ended or is not accessible */ }
            finally { process.Dispose(); }
        }
        return null;
    }

    public static string? GetDownloadUrl(GameBiz biz) => IsSupported(biz) ? CloudGameLauncher.GetDownloadUrl(biz) : null;
}
