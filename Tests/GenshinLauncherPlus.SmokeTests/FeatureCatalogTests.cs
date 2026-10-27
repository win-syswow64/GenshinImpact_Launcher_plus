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
        var community = LauncherFeatureCatalog.All.First(x => x.Id == "community");
        hub.OpenCommand.Execute(community);
        check("B4 community card opens its route", opened == "community");
        var daily = LauncherFeatureCatalog.All.First(x => x.Id == "daily");
        check("B4 daily note is executable", hub.OpenCommand.CanExecute(daily));
        var reservation = LauncherFeatureCatalog.All.First(x => x.Id == "reservation");
        hub.OpenCommand.Execute(reservation);
        check("Reservation card opens its route", reservation.IsAvailable && opened == "reservation");
        var auth = LauncherFeatureCatalog.All.First(x => x.Id == "auth");
        hub.OpenCommand.Execute(auth);
        check("Auth card opens its route", auth.IsAvailable && opened == "auth");
        var notices = LauncherFeatureCatalog.All.First(x => x.Id == "notices");
        hub.OpenCommand.Execute(notices);
        check("Notices card opens its route", notices.IsAvailable && opened == "notices");
        var gachaPlus = LauncherFeatureCatalog.All.First(x => x.Id == "gacha-plus");
        hub.OpenCommand.Execute(gachaPlus);
        check("Gacha-plus card opens its route", gachaPlus.IsAvailable && opened == "gacha-plus");
        var beyond = LauncherFeatureCatalog.All.First(x => x.Id == "beyond");
        hub.OpenCommand.Execute(beyond);
        check("Beyond card opens its route", beyond.IsAvailable && opened == "beyond");
        var timePlus = LauncherFeatureCatalog.All.First(x => x.Id == "time-plus");
        hub.OpenCommand.Execute(timePlus);
        check("Time-plus card opens its route", timePlus.IsAvailable && opened == "time-plus");
        var graphics = LauncherFeatureCatalog.All.First(x => x.Id == "graphics");
        hub.OpenCommand.Execute(graphics);
        check("Graphics card opens its route", graphics.IsAvailable && opened == "graphics");
        var backgroundTasks = LauncherFeatureCatalog.All.First(x => x.Id == "background-tasks");
        hub.OpenCommand.Execute(backgroundTasks);
        check("Background tasks card opens its route", backgroundTasks.IsAvailable && opened == "background-tasks");
        var available = LauncherFeatureCatalog.All.First(x => x.Id == "time");
        hub.OpenCommand.Execute(available);
        check("Available feature opens its existing route", opened == "time");
        var routes = new[] { "home", "accounts", "game-settings", "app-settings", "reservation", "auth", "notices", "gacha-plus", "beyond", "time-plus", "graphics", "background-tasks", "screenshots", "capture", "gacha", "time", "cloud", "community", "daily", "records-genshin", "records-starrail", "records-zzz", "records-monthly", "self-query", "overlay", "hotkeys", "controller", "cloud-gacha", "tray", "protocol", "backup", "download-settings", "background-gallery", "toolbox", "update", "feedback" };
        check("All available cards target supported routes", LauncherFeatureCatalog.All.Where(x => x.IsAvailable).All(x => routes.Contains(x.Destination)));
        var overlayCard = LauncherFeatureCatalog.All.First(x => x.Id == "overlay");
        var hotkeyCard = LauncherFeatureCatalog.All.First(x => x.Id == "hotkeys");
        var controllerCard = LauncherFeatureCatalog.All.First(x => x.Id == "controller");
        var cloudGachaCard = LauncherFeatureCatalog.All.First(x => x.Id == "cloud-gacha");
        hub.OpenCommand.Execute(overlayCard);
        check("B6 overlay card is executable", overlayCard.IsAvailable && opened == "overlay");
        hub.OpenCommand.Execute(hotkeyCard);
        check("B6 hotkey card is executable", hotkeyCard.IsAvailable && opened == "hotkeys");
        hub.OpenCommand.Execute(controllerCard);
        check("B6 controller card is executable", controllerCard.IsAvailable && opened == "controller");
        var shellCards = new[] { "tray", "protocol", "backup", "download-settings", "background-gallery", "toolbox" }
            .Select(id => LauncherFeatureCatalog.All.First(x => x.Id == id))
            .ToArray();
        check("B7 shell cards are executable with their own routes",
            shellCards.All(x => x.IsAvailable && routes.Contains(x.Destination))
            && shellCards.Select(x => x.Destination).Distinct().Count() == shellCards.Length);
        hub.OpenCommand.Execute(shellCards[0]);
        check("B7 tray card opens its route", opened == "tray");
        hub.OpenCommand.Execute(shellCards[4]);
        check("B7 background gallery card opens its route", opened == "background-gallery");
        var releaseCards = new[] { "update", "feedback" }
            .Select(id => LauncherFeatureCatalog.All.First(x => x.Id == id))
            .ToArray();
        check("B8 release cards are executable with their own routes",
            releaseCards.All(x => x.IsAvailable && routes.Contains(x.Destination))
            && releaseCards.Select(x => x.Destination).Distinct().Count() == releaseCards.Length);
        hub.OpenCommand.Execute(releaseCards[0]);
        check("B8 update card opens its route", opened == "update");
        check("B6 cloud gacha hides unsupported servers",
            cloudGachaCard.IsAvailable
            && LauncherFeatureCatalog.For(new GameBiz("genshin_cn"), "all").Any(x => x.Id == "cloud-gacha")
            && !LauncherFeatureCatalog.For(new GameBiz("starrail_cn"), "all").Any(x => x.Id == "cloud-gacha")
            && !LauncherFeatureCatalog.For(new GameBiz("genshin_bilibili"), "all").Any(x => x.Id == "cloud-gacha"));
        check("Feature identifiers are unique", LauncherFeatureCatalog.All.Select(x => x.Id).Distinct().Count() == LauncherFeatureCatalog.All.Count);
        check("Battle slots match selected game", LauncherFeatureCatalog.For(new GameBiz("starrail_cn"), "records").Any(x => x.Id == "rail-battle") && !LauncherFeatureCatalog.For(new GameBiz("starrail_cn"), "records").Any(x => x.Id == "genshin-battle"));
        check("Cloud slot hides unsupported server", !LauncherFeatureCatalog.For(new GameBiz("genshin_bilibili"), "all").Any(x => x.Id == "cloud"));
        hub.Search = "不存在的功能";
        check("Feature search exposes empty state", hub.IsEmpty);
        hub.Search = "可使用";
        check("Feature search supports availability status", hub.Groups.SelectMany(x => x.Items).All(x => x.IsAvailable) && !hub.IsEmpty);
    }
}
