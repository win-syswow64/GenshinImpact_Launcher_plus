using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.ViewModels;
using Newtonsoft.Json.Linq;

internal static class GachaPlusTests
{
    private static JObject Item(string id, string pool, string rank, string time, string uid = "10001", bool? isUp = null)
    {
        var item = new JObject
        {
            ["id"] = id,
            ["uid"] = uid,
            ["gacha_type"] = pool,
            ["rank_type"] = rank,
            ["name"] = "测试物品",
            ["time"] = time,
            ["item_id"] = id,
            ["item_type"] = "character",
        };
        if (isUp.HasValue) item["is_up"] = isUp.Value;
        return item;
    }

    public static async Task RunAsync(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "glp-gacha-plus-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var archive = new GachaArchiveService(Path.Combine(root, "gacha.json"));
            archive.Merge(new[]
            {
                new GachaRow("hk4e", "10001", 8, Item("100", "301", "3", "2026-09-20 10:00:00", isUp: false)),
                new GachaRow("hk4e", "10001", 8, Item("101", "301", "5", "2026-09-21 10:00:00", isUp: true)),
                new GachaRow("hk4e", "10001", 8, Item("102", "301", "3", "2026-09-22 10:00:00")),
                new GachaRow("hk4e", "10001", 8, Item("103", "200", "4", "2026-09-23 10:00:00", isUp: false)),
                new GachaRow("hkrpg", "20001", 8, Item("201", "11", "5", "2026-09-22 10:00:00", "20001", true)),
            });

            var vm = new GachaPlusViewModel(
                () => new GameBiz("genshin_cn"),
                archive,
                new GachaMetadataService(Path.Combine(root, "metadata.json")));
            await vm.LoadAsync();

            check("Gacha-plus loads account and archive filters",
                vm.Accounts.Count == 3 && vm.SelectedAccount?.Game == "hk4e" && vm.Records.Count == 4);
            check("Gacha-plus computes pool statistics and pity",
                vm.PoolStatistics.Count == 2 && vm.CurrentPitySummary.Contains("角色活动祈愿 1 抽", StringComparison.Ordinal));

            vm.SelectedPool = vm.Pools.First(x => x.Id == "301");
            check("Gacha-plus filters the selected pool", vm.Records.Count == 3 && vm.PoolStatistics.Count == 1 &&
                vm.PoolStatistics[0].Count == 3 && vm.PoolStatistics[0].HighestRankCount == 1);

            var card = vm.Cards.Single(x => x.Pool.EndsWith(":301"));
            check("Wish cards group records and calculate pity", card.Name == "角色活动祈愿" && card.Count == 3 && card.Pity.Pulls == 1 && card.HighestHistory.Single().Pulls == 2);
            check("Wish cards distinguish incomplete earliest intervals and unknown UP", card.HighestHistory.Single().IsFirst && card.Average == "—");
            card.ShowMiddle = true;
            check("Wish rarity tabs switch history and pity", !card.ShowHighest && card.History.Count == 0 && card.Pity.Pulls == 3);
            var scoped = new GachaPlusViewModel(() => new GameBiz("starrail_cn"), archive,
                new GachaMetadataService(Path.Combine(root, "metadata.json")), restrictToActiveGame: true);
            await scoped.LoadAsync();
            check("Wish dashboard scopes all accounts to the active game", scoped.Accounts.All(x => x.IsAll || x.Game == "hkrpg") && scoped.Cards.Count == 1 && scoped.Records.All(x => x.Game == "hkrpg"));
            const string wishUrl = "https://public-operation-hk4e.mihoyo.com/gacha_info/api/getGachaLog?authkey=test-session-key&authkey_ver=1&sign_type=2";
            vm.Link = wishUrl;
            check("Wish URL copy preserves the supplied official URL", await vm.GetCopyUrlAsync() == wishUrl);
            vm.Link = "";
            check("Wish URL remains available after input is cleared", await vm.GetCopyUrlAsync() == wishUrl);
            vm.Link = "https://example.com/?authkey=invalid";
            bool rejected = false;
            try { await vm.GetCopyUrlAsync(); } catch (InvalidDataException) { rejected = true; }
            check("Wish URL copy rejects unofficial links", rejected);
            vm.Link = "";
            check("Wish authorization is not saved in the archive", !File.ReadAllText(Path.Combine(root, "gacha.json")).Contains("test-session-key"));

            var selected = vm.Records.First();
            string originalId = selected.RecordId;
            vm.SelectedRecord = selected;
            vm.RevisionTime = "2026-09-29 11:22:33";
            vm.RevisionPool = "302";
            await vm.ReviseSelectedAsync();
            var revised = archive.Read("hk4e", "10001").Single(x => x.Id == originalId);
            check("Gacha-plus revises only the local record fields",
                revised.Time == "2026-09-29 11:22:33" && revised.Pool == "302" && revised.Uid == "10001");

            var legacy = new JObject
            {
                ["info"] = new JObject
                {
                    ["uigf_version"] = "v3.0",
                    ["uid"] = "10001",
                    ["region_time_zone"] = 8,
                    ["game_biz"] = "hk4e",
                },
                ["list"] = new JArray(Item("999", "301", "4", "2026-09-25 10:00:00")),
            };
            int added = await vm.ImportJsonAsync(legacy.ToString());
            check("Gacha-plus imports legacy records through the archive service", added == 1 &&
                archive.Read("hk4e", "10001").Any(x => x.Id == "999"));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }
}
