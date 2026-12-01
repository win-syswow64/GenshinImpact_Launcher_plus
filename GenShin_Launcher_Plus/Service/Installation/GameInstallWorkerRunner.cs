using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Service;

/// <summary>
/// Headless install host used by the explicit --install-worker entry point.
/// The WPF process remains a client/owner; the worker owns the mutable install
/// service and binds every IPC request to the parent PID that created it.
/// </summary>
internal static class GameInstallWorkerRunner
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length < 6 ||
            !int.TryParse(args[1], out var parentPid) || parentPid <= 0 ||
            string.IsNullOrWhiteSpace(args[2]) || string.IsNullOrWhiteSpace(args[3]) ||
            string.IsNullOrWhiteSpace(args[4]) || string.IsNullOrWhiteSpace(args[5]))
            return 2;

        if (!IsAlive(parentPid)) return 3;
        Runtime.ResourceWork.AttachWorker(parentPid);
        var pipeName = args[2];
        var gameBiz = args[3];
        var installPath = args[4];
        var operation = args[5].Trim().ToLowerInvariant();
        var audioField = args.Length > 6 ? args[6] : null;

        if (!GameInstallPathPolicy.TryNormalize(installPath, out var normalizedPath, out _)) return 4;

        var session = new LauncherSession(new DataModel(args.Length > 7 ? args[7] : null));
        var coordinator = new GameInstallCoordinator();
        var installService = new GameInstallService(session, coordinator);
        using var parent = Process.GetProcessById(parentPid);
        using var parentExited = new CancellationTokenSource();
        using var monitoring = new CancellationTokenSource();
        await using var ipc = new GameInstallIpcServer(coordinator, pipeName, parentPid)
        {
            WorkerStatus = () => GameInstallWorkerStatus.Capture(installService, coordinator)
        };
        ipc.Start();
        var parentMonitor = Task.Run(async () =>
        {
            try
            {
                await parent.WaitForExitAsync(monitoring.Token).ConfigureAwait(false);
                parentExited.Cancel();
            }
            catch (OperationCanceledException) { }
        });
        try
        {
            await StartOperationAsync(installService, operation, gameBiz, normalizedPath, audioField, parentExited.Token).ConfigureAwait(false);
        }
        finally
        {
            monitoring.Cancel();
            await parentMonitor.ConfigureAwait(false);
        }
        if (args.Length > 8)
        {
            var temporary = args[8] + ".tmp";
            await File.WriteAllTextAsync(temporary, System.Text.Json.JsonSerializer.Serialize(
                GameInstallWorkerStatus.Capture(installService, coordinator)));
            File.Move(temporary, args[8], true);
        }
        // Give a just-finished client a small window to observe the terminal
        // snapshot before this short-lived host exits.
        await Task.Delay(100).ConfigureAwait(false);
        return installService.State == GameInstallState.Finished ? 0 : 1;
    }

    private static Task StartOperationAsync(GameInstallService service, string operation,
        string gameBiz, string installPath, string? audioField, CancellationToken ct)
        => operation switch
        {
            "install" => service.InstallGameAsync(gameBiz, installPath, ct),
            "update" => service.UpdateGameAsync(gameBiz, installPath, ct),
            "predownload" => service.PreDownloadAsync(gameBiz, installPath, ct),
            "verify" => service.VerifyGameResourcesAsync(gameBiz, installPath, ct),
            "repair" => service.RepairGameAsync(gameBiz, installPath, ct),
            "audio" when !string.IsNullOrWhiteSpace(audioField)
                => service.DownloadAudioPackAsync(gameBiz, installPath, audioField, ct),
            _ => Task.FromException(new ArgumentException("Unsupported install worker operation.")),
        };

    private static bool IsAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch { return false; }
    }
}
