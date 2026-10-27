using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Core;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Models.HoYoPlay;
using GenShin_Launcher_Plus.Service;
using GenShin_Launcher_Plus.ViewModels;

internal static class GraphicsTests
{
    public static async Task RunAsync(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "glp-graphics-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var profiles = new GraphicsProfileService(Path.Combine(root, "profiles"));
            var biz = new GameBiz("genshin_cn");
            check("Graphics profile defaults to a valid accent", profiles.Read(biz).HudAccent == "#FF69B4");
            profiles.Write(biz, "#4B7BEC");
            check("Graphics profile persists per game server", profiles.Read(biz).HudAccent == "#4B7BEC");
            bool rejected = false;
            try { profiles.Write(biz, "not-a-color"); } catch (ArgumentException) { rejected = true; }
            check("Graphics profile rejects invalid accent colors", rejected);

            var session = new LauncherSession(new DataModel(Path.Combine(root, "settings.ini")));
            var vm = new GraphicsViewModel(
                () => biz,
                session,
                new GameSettingsService(),
                profiles,
                (_, _) => Task.FromResult<GameDXConfig?>(new GameDXConfig { EnableDXSwitch = true, CmdArgs = "-use-d3d12" }));
            await vm.LoadAsync();
            check("Graphics view model exposes supported game servers", vm.Games.Count >= 12 && vm.SelectedGame?.Id == biz.Value);
            check("Graphics view model exposes game-specific HDR capability", vm.HDRVisible && !vm.FpsVisible);
            check("Graphics view model reports DX12 capability", vm.DX12Visible && vm.DX12StatusText.Contains("DX12", StringComparison.Ordinal));
            vm.SelectedGame = vm.Games.First(x => x.Id == "starrail_global");
            check("Graphics capability changes with selected game", vm.FpsVisible && !vm.HDRVisible);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
