using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.ViewModels;

internal static class TimePlusTests
{
    public static async Task RunAsync(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "glp-time-plus-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var service = new PlayTimeService(root);
            DateTimeOffset now = DateTimeOffset.Now;
            var sessions = new[]
            {
                new PlaySession("genshin_cn", 11, now.AddDays(-10), now.AddDays(-10).AddMinutes(90), true),
                new PlaySession("genshin_cn", 12, now.AddDays(-3), now.AddDays(-3).AddHours(2), true),
                new PlaySession("starrail_global", 21, now.AddDays(-2), now.AddDays(-2).AddHours(1), true),
                new PlaySession("zzz_cn", 31, now.AddDays(-1), now.AddDays(-1).AddMinutes(45), true),
            };
            check("Time-plus imports play sessions", service.ImportSessions(sessions) == sessions.Length);
            check("Time-plus import is idempotent", service.ImportSessions(sessions) == 0);

            var vm = new TimePlusViewModel(() => new GameBiz("genshin_cn"), service);
            await vm.LoadAsync();
            check("Time-plus loads all local sessions", vm.Sessions.Count == sessions.Length);
            check("Time-plus exposes All/banner/version granularities", vm.Games.Count >= 4 && vm.Granularities.Select(x => x.Range).SequenceEqual(new[] { PlayTimeChartRange.All, PlayTimeChartRange.Banners, PlayTimeChartRange.Versions }));
            check("Time-plus builds full history trend and heatmap", vm.ChartRows.Count == 11 && vm.HeatmapWeeks.Count >= 50);

            vm.SelectedGranularity = vm.Granularities.Single(x => x.Range == PlayTimeChartRange.Versions);
            check("Time-plus groups versions in 42-day periods", vm.ChartRows.Count == 1 && vm.ChartRows.All(x => x.Point.End.DayNumber - x.Point.Start.DayNumber == 41) && vm.ChartRows.Any(x => x.Point.Duration > TimeSpan.Zero));
            vm.SelectedGranularity = vm.Granularities.Single(x => x.Range == PlayTimeChartRange.Banners);
            check("Time-plus groups banners in 21-day periods", vm.ChartRows.All(x => x.Point.End.DayNumber - x.Point.Start.DayNumber == 20));
            var anchor = new DateOnly(2026, 10, 4);
            var boundary = new DateTimeOffset(2026, 8, 23, 12, 0, 0, TimeSpan.Zero);
            var crossing = new[] { new PlaySession("genshin_cn", 99, boundary, boundary.AddHours(1), true), new PlaySession("genshin_cn", 100, boundary.AddDays(1), boundary.AddDays(1).AddHours(2), true) };
            var versions = PlayTimeAnalytics.BuildChart(crossing, PlayTimeChartRange.Versions, anchor, TimeZoneInfo.Utc);
            check("42-day boundary separates sessions without loss", versions.Count == 2 && versions[0].Duration == TimeSpan.FromHours(1) && versions[1].Duration == TimeSpan.FromHours(2) && versions[0].End.AddDays(1) == versions[1].Start);
            check("All retains sessions older than the old 15-day limit", PlayTimeAnalytics.BuildChart(crossing, PlayTimeChartRange.All, anchor, TimeZoneInfo.Utc).Sum(x => x.Minutes) == 180);
            vm.SelectedGame = vm.Games.Single(x => x.Id == "genshin");
            check("Time-plus filters sessions by game", vm.Sessions.Count == 2 && vm.SummaryText.Contains("今日", StringComparison.Ordinal));

            vm.SelectedManualGame = vm.ManualGames.Single(x => x.Id == "genshin_cn");
            vm.ManualDateText = now.AddDays(-5).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            vm.ManualMinutesText = "45";
            await vm.AddManualSessionAsync();
            check("Time-plus saves manual correction", service.Read().Count == sessions.Length + 1 && vm.StatusText.Contains("手工", StringComparison.Ordinal));

            string csv = Path.Combine(root, "history.csv");
            File.WriteAllText(csv,
                "GameBiz,ProcessId,Started,LastSeen,Completed\n" +
                "honkai3_global,0,2026-09-20T10:00:00+08:00,2026-09-20T10:30:00+08:00,true\n");
            check("Time-plus parses CSV history", PlayTimeService.ParseImport(File.ReadAllText(csv)).Count == 1);
            check("Time-plus imports CSV history", service.ImportFrom(csv) == 1 && service.ImportFrom(csv) == 0);

            string export = Path.Combine(root, "export.json");
            service.ExportTo(export, service.Read());
            check("Time-plus exports readable JSON history", File.Exists(export) && PlayTimeService.ParseImport(File.ReadAllText(export)).Count == service.Read().Count);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
