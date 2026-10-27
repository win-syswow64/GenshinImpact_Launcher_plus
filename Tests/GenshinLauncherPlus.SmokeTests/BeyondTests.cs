using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.ViewModels;
using Newtonsoft.Json.Linq;

internal static class BeyondTests
{
    private static GachaRow Item(string id, string pool, string rank, string name, string time, bool? isUp = null)
    {
        var data = new JObject
        {
            ["id"] = id,
            ["uid"] = "10001",
            ["op_gacha_type"] = pool,
            ["rank_type"] = rank,
            ["item_name"] = name,
            ["item_id"] = id,
            ["item_type"] = "costume",
            ["time"] = time,
        };
        if (isUp.HasValue) data["is_up"] = isUp.Value;
        return new GachaRow("hk4e_ugc", "10001", 8, data);
    }

    public static async Task RunAsync(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "glp-beyond-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var archive = new GachaArchiveService(Path.Combine(root, "gacha.json"));
            archive.Merge(new[]
            {
                Item("1", "1000", "3", "常驻装扮", "2026-09-20 10:00:00"),
                Item("2", "1000", "4", "星辉装扮", "2026-09-21 10:00:00", true),
                Item("3", "2000", "3", "活动装扮", "2026-09-22 10:00:00"),
                Item("4", "2000", "5", "限定装扮", "2026-09-23 10:00:00", true),
            });

            var vm = new BeyondViewModel(
                () => new GameBiz("genshin_cn"),
                archive,
                new GenshinBeyondGachaService(),
                (_, _, _, _, _, _) => Task.FromResult<IReadOnlyList<GachaRow>>(new[]
                {
                    Item("5", "2000", "3", "同步装扮", "2026-09-24 10:00:00"),
                }));
            await vm.LoadAsync();

            check("Beyond page loads separate hk4e_ugc records", vm.Records.Count == 4 && vm.Statistics.Count == 2);
            check("Beyond page builds UID selector and pool-specific pity", vm.Roles.Count == 2 && vm.Statistics.All(x => x.SinceLastHighest == 0));
            check("Beyond page groups outfit records", vm.Items.Count == 4 && vm.Items.Any(x => x.ItemName == "限定装扮"));
            check("Beyond dashboard uses separate cards for its two pools", vm.Cards.Count == 2 && vm.Cards.Sum(x => x.Count) == 4);
            check("Beyond dashboard uses four-star standard and five-star event history", vm.Cards[0].HighestTab == "4★" && vm.Cards[0].HighestHistory.Single().Name == "星辉装扮" && vm.Cards[1].HighestTab == "5★" && vm.Cards[1].HighestHistory.Single().Name == "限定装扮");
            vm.Cards[0].ShowMiddle = true;
            check("Beyond rarity switch changes the history and pity together", vm.Cards[0].History.Single().Name == "常驻装扮" && vm.Cards[0].Pity.Pulls == 1);
            vm.Cards[0].IsVisible = false;
            vm.SelectedRole = vm.Roles.Single(x => x.Uid == "10001");
            check("Beyond dashboard retains hidden pools and rarity selection when filtering", !vm.Cards[0].IsVisible && !vm.Cards[0].ShowHighest);
            check("Beyond item summary reconciles with filtered records", vm.ItemSummary.Sum(x => x.Count) == vm.Records.Count);
            check("Beyond time ranges use All, 21-day pools and 42-day versions", vm.Ranges.Select(x => x.Days).SequenceEqual(new int?[] { null, 21, 42 }));

            vm.SelectedRole = vm.Roles.Single(x => x.Uid == "10001");
            vm.Link = "https://webstatic.mihoyo.com/hk4e/event/e20250716gacha/index.html?authkey=fixture&region=prod_gf_cn#/log";
            await vm.SyncAsync();
            check("Beyond page validates the official link and merges sync results", vm.Records.Count == 5 && archive.Read("hk4e_ugc", "10001").Count == 5);
            check("Beyond page keeps sync status after a successful operation", vm.StatusText.Contains("同步完成", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(vm.ErrorText));

            vm.SelectedRole = vm.Roles[0];
            check("Beyond page can return to all UID records", vm.Records.Count == 5 && vm.HasStatistics);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }
}
