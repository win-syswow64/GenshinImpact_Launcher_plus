using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.ViewModels;

internal static class PlayTimeStatisticsTests
{
    public static async Task RunAsync(Action<string, bool> check)
    {
        check("Duration uses compact hours/minutes including zero and negative values", PlayTimeFormatting.Duration(TimeSpan.Zero) == "0h0m" && PlayTimeFormatting.Duration(TimeSpan.FromMinutes(-1)) == "0h0m");
        check("Duration preserves total hours above one day and floors seconds", PlayTimeFormatting.Duration(TimeSpan.FromHours(49) + TimeSpan.FromMinutes(12) + TimeSpan.FromSeconds(59)) == "49h12m");
        string root = Path.Combine(Path.GetTempPath(), "glp-time-statistics-" + Guid.NewGuid().ToString("N"));
        try
        {
            var service = new PlayTimeService(root);
            var now = new DateTimeOffset(2026, 10, 4, 12, 0, 0, TimeSpan.Zero);
            var vm = new PlayTimeStatisticsViewModel(new GameBiz("genshin_cn"), service, () => now, TimeZoneInfo.Utc);
            await vm.LoadAsync();
            check("Empty statistics show six zero cards and a complete calendar", vm.Summary.Count == 6 && vm.Summary[0].Value == "0h0m" && vm.ChartPoints.Count == 15 && vm.HeatmapWeeks.Count == 52 && vm.HeatmapWeeks.All(x => x.Cells.Count == 7));
            PlaySession Row(int id, int day, int hour, int minute, int minutes, string biz = "genshin_cn")
            {
                var start = new DateTimeOffset(2026, day == 30 ? 9 : 10, day, hour, minute, 0, TimeSpan.Zero);
                return new(biz, id, start, start.AddMinutes(minutes), true);
            }
            service.ImportSessions(new[] { Row(1, 30, 23, 30, 60), Row(2, 1, 10, 0, 90), Row(3, 1, 10, 30, 30), Row(4, 2, 10, 0, 45), Row(5, 4, 10, 0, 10), Row(6, 1, 1, 0, 300, "genshin_global"), Row(7, 1, 1, 0, 300, "starrail_cn"), Row(8, 5, 1, 0, 120) });
            await vm.LoadAsync();
            check("Statistics isolate the current game/server and merge overlaps", vm.Summary[0].Value == "3h25m" && vm.Summary[0].Detail == "已启动 5 次");
            check("Statistics split midnight sessions into active local days", vm.Summary[1].Detail == "已游玩 4 天" && vm.Summary[1].Value == "0h51m");
            check("Statistics compute longest streak, session, day and last launch", vm.Summary[2].Value == "3 天" && vm.Summary[3].Value == "1h30m" && vm.Summary[4].Value == "2h0m" && vm.Summary[5].Value == "0h10m");
            check("Daily chart reconciles with total duration", vm.ChartPoints.Sum(x => x.Minutes) == 205 && vm.RangeTotal == "总计 3h25m");
            vm.IsWeeks = true;
            check("Twelve-week chart preserves durations and range selection", vm.ChartPoints.Count == 12 && vm.ChartPoints.Sum(x => x.Minutes) == 205 && vm.IsWeeks && !vm.IsDays);
            vm.IsMonths = true;
            check("Twelve-month chart correctly separates midnight month boundary", vm.ChartPoints.Count == 12 && vm.ChartPoints[^1].Minutes == 175 && vm.ChartPoints[^2].Minutes == 30);
            check("Annual heatmap reconciles with non-overlapping history", vm.HeatmapWeeks.SelectMany(x => x.Cells).Sum(x => x.Duration.TotalMinutes) == 205);
            var local = new PlayTimeStatisticsViewModel(new GameBiz("genshin_cn"), service, () => now, TimeZoneInfo.CreateCustomTimeZone("test-eight", TimeSpan.FromHours(8), "test-eight", "test-eight"));
            await local.LoadAsync();
            check("Calendar and streak use local timezone boundaries", local.Summary[1].Detail == "已游玩 3 天" && local.Summary[2].Value == "2 天");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
