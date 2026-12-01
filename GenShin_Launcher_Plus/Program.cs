using System;
using System.Linq;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.Service.Library;

namespace GenShin_Launcher_Plus;

internal static class Program
{
    /// <summary>Protocol argument kept for the first launch when no instance was listening.</summary>
    internal static string? PendingArguments { get; set; }

    [STAThread]
    public static int Main(string[] args)
    {
        Core.TestBuildSettings.Initialize();
        if (Core.TestBuildSettings.Enabled && args.Length == 1 && args[0] == "--test-build-diagnostics")
            return Core.TestBuildSettings.VerifyPackageAsync().GetAwaiter().GetResult();
        if (args.Length > 0 && args[0] == "--migrate-sophon-cache")
        {
            if (args.Length != 2) return 2;
            try
            {
                using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(10));
                var count = SophonCacheMigration.RunAsync(args[1], timeout.Token).GetAwaiter().GetResult();
                Console.WriteLine($"已校验 {count} 个独立差分缓存。");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }
        // The update and uninstall agents run before WPF exists: they must be able to
        // finish their work even though the launcher window is gone.
        if (args.Length > 0 && args[0] == Service.Update.UpdateAgentOptions.SwitchName)
        {
            try { return Service.Update.UpdateAgent.RunAsync(args).GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                Logger.Error($"Update agent ended: {ex.GetType().Name}: {ex.Message}", "Update");
                return Service.Update.UpdateAgent.Failed;
            }
        }
        if (args.Length > 0 && args[0] == Service.Update.UninstallAgentOptions.SwitchName)
        {
            try { return Service.Update.UninstallAgent.RunAsync(args).GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                Logger.Error($"Uninstall agent ended: {ex.GetType().Name}: {ex.Message}", "Install");
                return Service.Update.UpdateAgent.Failed;
            }
        }
        using var dataAccess = Service.Shell.UserDataMigrationService.PrepareProcessDataAccess();
        // Handle the worker before constructing WPF or reading/migrating launcher settings.
        if (args.Length > 0 && args[0] == "--track-playtime")
        {
            try
            {
                if (args.Length != 4 || !int.TryParse(args[2], out int pid) || !long.TryParse(args[3], out long ticks)) return 2;
                new PlayTimeService().TrackAsync(new GameBiz(args[1]), pid, ticks).GetAwaiter().GetResult();
                return 0;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Playtime tracking ended: {ex.GetType().Name}", "PlayTime");
                return 1;
            }
        }
        if (args.Length > 0 && args[0] == "--install-worker")
        {
            try { return GameInstallWorkerRunner.RunAsync(args).GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                Logger.Warn($"Install worker ended: {ex.GetType().Name}: {ex.Message}", "Install");
                return 1;
            }
        }
        // A protocol link handed to a second launch belongs to the instance that is
        // already running. Nothing is executed here: the payload is forwarded as-is
        // and only ever parsed into one of the defined actions.
        string? forwarded = args
            .Select(argument => argument.Trim().Trim('"'))
            .FirstOrDefault(argument => argument.StartsWith(
                Service.Shell.ShellActionParser.ProtocolPrefix, StringComparison.OrdinalIgnoreCase));
        if (forwarded is not null)
        {
            var message = new Service.Shell.SingleInstanceMessage(
                Service.Shell.SingleInstanceMessage.KindArguments, forwarded);
            bool delivered = Service.Shell.SingleInstanceChannel
                .TrySendAsync(
                    Service.Shell.SingleInstanceChannel.BuildPipeName("GenshinLauncherPlus"),
                    message,
                    TimeSpan.FromMilliseconds(700))
                .GetAwaiter().GetResult();
            if (delivered) return 0;
            PendingArguments = forwarded;
        }

        var app = new App();
        return app.Run();
    }
}
