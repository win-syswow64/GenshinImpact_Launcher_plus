using System;
using System.Linq;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.ViewModels;

internal static class FeatureCatalogTests
{
    public static void Run(Action<string, bool> check)
    {
        string? opened = null;
        var hub = new FeatureHubViewModel(new GameBiz("genshin_cn"), "原神", "all", route => opened = route);
        var planned = LauncherFeatureCatalog.All.First(x => x.Id == "daily");
        check("Reserved features cannot execute", !hub.OpenCommand.CanExecute(planned));
        hub.OpenCommand.Execute(planned);
        check("Reserved feature forced execution cannot navigate", opened == null);
        var available = LauncherFeatureCatalog.All.First(x => x.Id == "time");
        hub.OpenCommand.Execute(available);
        check("Available feature opens its existing route", opened == "time");
        var routes = new[] { "home", "accounts", "game-settings", "app-settings", "screenshots", "gacha", "time", "cloud" };
        check("All available cards target supported routes", LauncherFeatureCatalog.All.Where(x => x.IsAvailable).All(x => routes.Contains(x.Destination)));
        check("Feature identifiers are unique", LauncherFeatureCatalog.All.Select(x => x.Id).Distinct().Count() == LauncherFeatureCatalog.All.Count);
        check("Battle slots match selected game", LauncherFeatureCatalog.For(new GameBiz("starrail_cn"), "records").Any(x => x.Id == "rail-battle") && !LauncherFeatureCatalog.For(new GameBiz("starrail_cn"), "records").Any(x => x.Id == "genshin-battle"));
        check("Cloud slot hides unsupported server", !LauncherFeatureCatalog.For(new GameBiz("genshin_bilibili"), "all").Any(x => x.Id == "cloud"));
        hub.Search = "不存在的功能";
        check("Feature search exposes empty state", hub.IsEmpty);
        hub.Search = "待移植";
        check("Feature search supports availability status", hub.Groups.SelectMany(x => x.Items).All(x => !x.IsAvailable) && !hub.IsEmpty);
    }
}
