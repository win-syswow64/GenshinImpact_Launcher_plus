using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;
using Newtonsoft.Json.Linq;

internal static class B3Tests
{
    private static JObject Item(
        string id,
        string pool = "301",
        string rank = "3",
        string uid = "10001",
        string time = "2026-09-19 01:02:03") => new()
        {
            ["id"] = id, ["uid"] = uid, ["gacha_type"] = pool, ["rank_type"] = rank,
            ["name"] = "raw-name", ["time"] = time, ["item_id"] = id[^3..],
            ["count"] = "1", ["item_type"] = "weapon",
        };

    public static async Task RunAsync(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "glp-b3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await TestMaintenanceAsync(root, check);
            TestLegacyImportAndDelete(root, check);
            TestExcelAndMetadata(root, check);
            await TestIncrementalSyncAsync(check);
            await TestBeyondAsync(check);
            TestPlayTime(check);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    private static Task TestMaintenanceAsync(string root, Action<string, bool> check)
    {
        string dataRoot = Path.Combine(root, "library");
        Directory.CreateDirectory(dataRoot);
        string legacy = Path.Combine(dataRoot, "legacy.ini");
        File.WriteAllText(legacy, "legacy-data");
        File.WriteAllText(Path.Combine(dataRoot, "library-manifest.json"), "{\"schema_version\":0}");
        var maintenance = new LibraryDataMaintenance(dataRoot);
        var migration = maintenance.EnsureMigrated();
        check("B3 versioned store upgrades the marker without rewriting legacy data", migration.Migrated &&
            migration.CurrentVersion == LibraryDataMaintenance.CurrentSchemaVersion && File.ReadAllText(legacy) == "legacy-data");

        string backup = Path.Combine(root, "backup");
        var backupResult = maintenance.CreateBackup(backup);
        check("B3 library backup contains a verifiable snapshot", backupResult.FileCount >= 2 &&
            File.Exists(Path.Combine(backup, "backup-manifest.json")));
        File.WriteAllText(legacy, "changed-live");
        File.WriteAllText(Path.Combine(backup, "legacy.ini"), "corrupted-backup");
        try { maintenance.Restore(backup); check("B3 rejects a corrupted backup", false); }
        catch (InvalidDataException) { check("B3 rejects a corrupted backup and keeps live data", File.ReadAllText(legacy) == "changed-live"); }
        File.WriteAllText(Path.Combine(backup, "legacy.ini"), "legacy-data");
        File.WriteAllText(legacy, "changed-again");
        maintenance.Restore(backup);
        check("B3 restore rolls back to the verified snapshot", File.ReadAllText(legacy) == "legacy-data");
        return Task.CompletedTask;
    }

    private static void TestLegacyImportAndDelete(string root, Action<string, bool> check)
    {
        string archivePath = Path.Combine(root, "gacha.json");
        var archive = new GachaArchiveService(archivePath);
        var first = Item("900000000000000001", "400", "5");
        first["is_up"] = 1;
        var second = Item("900000000000000002", "301", "4");
        second["is_up"] = 0;
        var otherAccount = Item("900000000000000003", "301", "5", "10002", "2026-09-20 01:02:03");
        check("B3 archive seeds controlled records", archive.Merge(new[] {
            new GachaRow("hk4e", "10001", 8, first), new GachaRow("hk4e", "10001", 8, second),
            new GachaRow("hk4e", "10002", 8, otherAccount),
        }) == 3);

        string legacy = new JObject
        {
            ["info"] = new JObject { ["uid"] = "10001", ["lang"] = "en-US", ["uigf_version"] = "v3.0", ["region_time_zone"] = 8 },
            ["list"] = new JArray(Item("900000000000000004", "301", "3")),
        }.ToString();
        var preview = archive.PreviewImport(legacy, "genshin");
        check("B3 previews UIGF v3 with explicit game identity", preview.Format == "UIGF v3.0" && preview.Count == 1 && preview.Warnings.Count == 1);
        check("B3 imports legacy UIGF without changing the source", archive.ImportAny(legacy, "genshin") == 1 && legacy.Contains("v3.0", StringComparison.Ordinal));
        try { GachaImportExportService.ParseAny(legacy, out _, out _, null, null); check("B3 refuses ambiguous legacy game", false); }
        catch (InvalidDataException) { check("B3 refuses ambiguous legacy game instead of guessing", true); }

        var common = new JObject
        {
            ["game_biz"] = "nap", ["uid"] = "10003",
            ["records"] = new JArray(Item("900000000000000005", "2", "4", "10003")),
        };
        ((JObject)((JArray)common["records"]!)[0])!["real_gacha_type"] = 2;
        check("B3 imports a common third-party record format", archive.ImportAny(common.ToString()) == 1 && archive.Read().Any(x => x.Game == "nap" && x.Uid == "10003"));

        var analytics = GachaAnalyticsService.Compute(archive.Read());
        var genshinStats = analytics.Single(x => x.Game == "hk4e" && x.Uid == "10001" && x.Pool == "301");
        check("B3 merges the 400 character pool and counts UP records", genshinStats.Count == 3 && genshinStats.UpCount == 1 && genshinStats.NonUpCount == 1 && genshinStats.UnknownUpCount == 1 && !genshinStats.MissingHistory);
        var unknown = Item("900000000000000006", "999", "3");
        archive.Merge(new[] { new GachaRow("hk4e", "10001", 8, unknown) });
        check("B3 marks missing pool history instead of inventing UP data", GachaAnalyticsService.Compute(archive.Read()).Single(x => x.Pool == "999").MissingHistory);

        var filter = new GachaDeleteFilter("hk4e", "10001",
            new DateTimeOffset(2026, 9, 19, 0, 0, 0, TimeSpan.FromHours(8)),
            new DateTimeOffset(2026, 9, 19, 23, 59, 59, TimeSpan.FromHours(8)));
        var deletion = archive.PreviewDelete(filter);
        check("B3 deletion previews only the selected account and date range", deletion.Count == 4 && deletion.ByAccount.Count == 1);
        check("B3 deletion removes the previewed range only", archive.Delete(filter) == 4 && archive.Read().Any(x => x.Uid == "10002") && archive.Read().Any(x => x.Uid == "10003"));
    }

    private static void TestExcelAndMetadata(string root, Action<string, bool> check)
    {
        var archive = new GachaArchiveService(Path.Combine(root, "excel-gacha.json"));
        var row = Item("900000000000000010", "301", "5");
        archive.Merge(new[] { new GachaRow("hk4e", "10001", 8, row) { Language = "en-US" } });
        string excel = Path.Combine(root, "gacha.xlsx");
        archive.ExportExcelTo(excel);
        string sheet;
        using (var zip = ZipFile.OpenRead(excel))
        using (var stream = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open())
        using (var reader = new StreamReader(stream, Encoding.UTF8)) sheet = reader.ReadToEnd();
        check("B3 Excel export is a readable XLSX with grouped record columns", sheet.Contains("Gacha Records", StringComparison.Ordinal) == false &&
            sheet.Contains("Record ID", StringComparison.Ordinal) && sheet.Contains("10001", StringComparison.Ordinal));

        var metadata = new GachaMetadataService(Path.Combine(root, "metadata.json"));
        metadata.Replace("hk4e", "en-US", new[] { new GachaItemMetadata("hk4e", "010", "en-US", "English Item", "Weapon", 5, "https://example/icon") });
        metadata.Replace("hk4e", "zh-CN", new[] { new GachaItemMetadata("hk4e", "010", "zh-CN", "中文物品", "武器", 5, "https://example/icon") });
        var metadataRow = Item("900000000000000011", "301", "5");
        metadataRow["item_id"] = "010";
        var metadataGachaRow = new GachaRow("hk4e", "10001", 8, metadataRow);
        check("B3 metadata cache switches language and resolves icons", metadata.ResolveName(metadataGachaRow, "zh-TW") == "中文物品" &&
            metadata.SelectLanguage("hk4e", "fr-FR") == "en-US");
        var cached = metadata.UpdateAsync("hk4e", "zh-CN", _ => throw new InvalidDataException("offline"), CancellationToken.None).GetAwaiter().GetResult();
        check("B3 metadata update falls back to the cached language offline", cached.UsedCache && metadata.ResolveName(metadataGachaRow, "zh-CN") == "中文物品");
    }

    private static async Task TestIncrementalSyncAsync(Action<string, bool> check)
    {
        using var handler = new IncrementalHandler();
        using var client = new HttpClient(handler);
        var known = new[] { new GachaRow("hkrpg", "10001", 8, Item("100", "1", "3")) };
        string link = "https://public-operation-hkrpg.mihoyo.com/common/hkrpg_gacha_record/api/getGachaLog?authkey=fixture&region=prod_gf_cn";
        var result = await new GachaSyncService(client).FetchAsync(new GameBiz("starrail_cn"), link,
            new GachaSyncOptions(false, "10001", "zh-CN", 10, 0, known), null, CancellationToken.None);
        check("B3 incremental sync selects the requested account and stops at the known ID", result.Count == 1 && result[0].Id == "101" && handler.TypeOneCalls == 1);
        check("B3 incremental sync applies the requested language", result[0].Language == "zh-CN");
        try
        {
            await new GachaSyncService(client).FetchAsync(new GameBiz("starrail_cn"), link,
                new GachaSyncOptions(false, "99999", null, 10, 0, known), null, CancellationToken.None);
            check("B3 rejects a sync response from another account", false);
        }
        catch (InvalidDataException) { check("B3 rejects a sync response from another account", true); }
    }

    private static async Task TestBeyondAsync(Action<string, bool> check)
    {
        using var handler = new BeyondHandler();
        using var client = new HttpClient(handler);
        string link = "https://webstatic.mihoyo.com/hk4e/event/e20250716gacha/index.html?authkey=fixture&region=prod_gf_cn#/log";
        var service = new GenshinBeyondGachaService(client);
        var rows = await service.FetchAsync(link, requestDelayMilliseconds: 0, ct: CancellationToken.None);
        check("B3 Beyond client queries both dedicated pools and preserves extended fields", rows.Count == 2 &&
            rows.All(x => x.Game == "hk4e_ugc") && rows.Any(x => (string?)x.Data["schedule_id"] == "77") && handler.Calls == 2);
        var stats = GenshinBeyondGachaService.ComputeStatistics(rows).Single(x => x.Pool == "1000");
        check("B3 Beyond statistics use the dedicated rarity and UP rules", stats.HighestRankCount == 1 && stats.UpCount == 1 && stats.SinceLastHighest == 0);
        try { GenshinBeyondGachaService.ParseAuthorization("https://attacker.invalid/?authkey=x"); check("B3 Beyond rejects foreign hosts", false); }
        catch (InvalidDataException) { check("B3 Beyond rejects foreign hosts", true); }
    }

    private static void TestPlayTime(Action<string, bool> check)
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("fixture+8", TimeSpan.FromHours(8), "fixture", "fixture");
        var baseTime = new DateTimeOffset(2026, 9, 19, 23, 30, 0, TimeSpan.FromHours(8));
        var sessions = new[] {
            new PlaySession("genshin_cn", 1, baseTime, baseTime.AddHours(2), true),
            new PlaySession("genshin_cn", 2, baseTime.AddMinutes(30), baseTime.AddHours(3), true),
        };
        var metrics = PlayTimeAnalytics.Calculate(sessions, baseTime.AddHours(3), zone);
        check("B3 playtime merges overlapping sessions without double counting", metrics.Total == TimeSpan.FromHours(3));
        check("B3 playtime splits sessions across local midnight", metrics.Daily.Count == 2 && metrics.Daily.Aggregate(TimeSpan.Zero, (sum, x) => sum + x.Duration) == TimeSpan.FromHours(3));
        check("B3 playtime exposes max-day and longest-session metrics", metrics.MaxDayDuration == TimeSpan.FromHours(2.5) && metrics.LongestSession == TimeSpan.FromHours(3));
        var chart = PlayTimeAnalytics.BuildChart(sessions, PlayTimeChartRange.Days, new DateOnly(2026, 9, 20), zone);
        check("B3 playtime daily chart has fixed boundary and matching total", chart.Count == 15 && chart.Aggregate(TimeSpan.Zero, (sum, x) => sum + x.Duration) == TimeSpan.FromHours(3));
        check("B3 playtime heatmap includes empty days", PlayTimeAnalytics.BuildHeatmap(sessions, new DateOnly(2026, 9, 20), zone).Count > 300);

        var events = new[] {
            new PlayTimeEvent("genshin_cn", 1, baseTime, PlayTimeEventState.Start),
            new PlayTimeEvent("genshin_cn", 1, baseTime.AddSeconds(30), PlayTimeEventState.Play),
            new PlayTimeEvent("genshin_cn", 1, baseTime.AddMinutes(2), PlayTimeEventState.Stop),
            new PlayTimeEvent("genshin_cn", 1, baseTime.AddMinutes(5), PlayTimeEventState.Play),
            new PlayTimeEvent("genshin_cn", 1, baseTime.AddMinutes(8), PlayTimeEventState.Error),
        };
        var merged = PlayTimeAnalytics.MergeEvents(events);
        check("B3 playtime activity events respect interruption gaps", merged.Count == 2 && merged[0].Duration == TimeSpan.FromMinutes(2) && merged[1].Interrupted);
    }

    private sealed class IncrementalHandler : HttpMessageHandler
    {
        public int Calls;
        public int TypeOneCalls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            string query = request.RequestUri!.Query;
            var list = new JArray();
            if (query.Contains("gacha_type=1&", StringComparison.Ordinal))
            {
                TypeOneCalls++;
                list.Add(Item("101", "1", "4"));
                list.Add(Item("100", "1", "3"));
            }
            string json = new JObject { ["retcode"] = 0, ["data"] = new JObject { ["list"] = list } }.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private sealed class BeyondHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            string pool = request.RequestUri!.Query.Contains("gacha_type=1000&", StringComparison.Ordinal) ? "1000" : "2000";
            string id = pool == "1000" ? "201" : "202";
            string rank = pool == "1000" ? "4" : "5";
            var item = new JObject {
                ["uid"] = "10001", ["id"] = id, ["op_gacha_type"] = pool, ["schedule_id"] = "77",
                ["region"] = "prod_gf_cn", ["item_type"] = "character", ["item_id"] = "010",
                ["item_name"] = "Beyond Item", ["rank_type"] = rank, ["is_up"] = 1,
                ["time"] = "2026-09-19 01:02:03",
            };
            string json = new JObject { ["retcode"] = 0, ["data"] = new JObject { ["total"] = 1, ["list"] = new JArray(item) } }.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
