using System;
using GenShin_Launcher_Plus.Helper;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;

namespace GenShin_Launcher_Plus;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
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
        var app = new App();
        return app.Run();
    }
}
