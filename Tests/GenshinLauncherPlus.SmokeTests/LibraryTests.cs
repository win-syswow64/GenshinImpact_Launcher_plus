using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;
using Newtonsoft.Json.Linq;

internal static class LibraryTests
{
    private static JObject Item(string id, string pool = "301", string rank = "3", string uid = "10001") => new()
    {
        ["id"] = id, ["uid"] = uid, ["gacha_type"] = pool, ["rank_type"] = rank,
        ["name"] = "test", ["time"] = "2026-09-19 01:02:03", ["item_id"] = "1", ["count"] = "1", ["item_type"] = "weapon"
    };

    public static async Task RunAsync(Action<string, bool> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "glp-library-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "archive.json");
            var service = new GachaArchiveService(path);
            var item = Item("900000000000000001", "400", "5");
            item["future_field"] = new JObject { ["value"] = 42 };
            var rows = new[] { new GachaRow("hk4e", "10001", 8, item), new GachaRow("hk4e", "10001", 8, Item("900000000000000002")) };
            string json = GachaArchiveService.Export(rows);
            check("UIGF imports two records", service.Import(json) == 2);
            check("UIGF duplicate import is idempotent", service.Import(json) == 0 && service.Read().Count == 2);
            check("UIGF preserves unknown fields and long IDs", (int?)service.Read()[0].Data["future_field"]?["value"] == 42 && service.Read()[0].Id == rows[0].Id);
            check("Genshin character pools share statistics", GachaArchiveService.Statistics(service.Read()).Single() is { Count: 2, HighestRankCount: 1, SinceLastHighest: 1 });
            var otherAccount = new GachaRow("hk4e", "10002", 8, Item(rows[0].Id, uid: "10002"));
            check("Gacha isolates matching IDs across accounts", service.Merge(new[] { otherAccount }) == 1 && service.Read().Count == 3);
            var nap = new GachaRow("nap", "10001", 8, Item(rows[0].Id, "2", "4"));
            check("Gacha isolates matching IDs across games", service.Merge(new[] { nap }) == 1);
            check("ZZZ counts rank four as S", GachaArchiveService.Statistics(new[] { nap }).Single().HighestRankCount == 1);
            string before = File.ReadAllText(path);
            var conflict = rows[0] with { Timezone = -5 };
            try { service.Merge(new[] { conflict }); check("Conflicting import rejects", false); }
            catch (InvalidDataException) { check("Conflicting import preserves archive", File.ReadAllText(path) == before); }
            try { service.Import(json.Replace("v4.2", "v9.0")); check("Unknown UIGF version rejects", false); }
            catch (InvalidDataException) { check("Unknown version preserves archive", File.ReadAllText(path) == before); }
            try { service.Import(json.Replace("2026-09-19 01:02:03", "bad-time")); check("Invalid time rejects", false); }
            catch (InvalidDataException) { check("Invalid time preserves archive", File.ReadAllText(path) == before); }
            string exported = Path.Combine(root, "export.json");
            service.ExportTo(exported);
            check("UIGF exported archive round trips", GachaArchiveService.Parse(File.ReadAllText(exported)).Count == 4);

            const string link = "https://public-operation-hkrpg.mihoyo.com/common/hkrpg_gacha_record/api/getGachaLog?authkey=a%2Bb%26c&authkey_ver=1&page=8&gacha_type=999&region=prod_official_usa";
            var auth = GachaSyncService.ParseAuthorization(link, new GameBiz("starrail_cn"));
            check("Auth parser keeps encoded token and strips pagination", auth["authkey"] == "a+b&c" && !auth.ContainsKey("page") && !auth.ContainsKey("gacha_type"));
            try { GachaSyncService.ParseAuthorization("https://attacker.invalid/?authkey=test", new GameBiz("genshin_cn")); check("Foreign auth host rejects", false); }
            catch (InvalidDataException) { check("Foreign auth host rejects", true); }

            using var handler = new GachaHandler();
            using var client = new HttpClient(handler);
            var fetched = await new GachaSyncService(client).FetchAsync(new GameBiz("starrail_cn"), link, null, CancellationToken.None);
            check("Online sync fetches pages and collaboration endpoints", fetched.Count == 1 && handler.CollaborationCalls == 2 && handler.Calls == 7);
            check("Online sync preserves region timezone", fetched[0].Timezone == -5);
            check("ZZZ exports UTC timezone like Starward", GachaSyncService.GetTimezone("nap", "10001", "prod_gf_cn") == 0);
            check("Genshin and StarRail fall back to UID timezone", GachaSyncService.GetTimezone("hk4e", "700001", null) == 1 && GachaSyncService.GetTimezone("hkrpg", "600001", null) == -5);
            handler.Repeat = true;
            try { await new GachaSyncService(client).FetchAsync(new GameBiz("starrail_cn"), link, null, CancellationToken.None); check("Repeated page rejects", false); }
            catch (InvalidDataException) { check("Repeated page rejects", true); }
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            int calls = handler.Calls;
            try { await new GachaSyncService(client).FetchAsync(new GameBiz("starrail_cn"), link, null, canceled.Token); check("Sync cancellation", false); }
            catch (OperationCanceledException) { check("Sync cancels before request", handler.Calls == calls); }

            string cacheDir = Path.Combine(root, "StarRail_Data", "webCaches", "1.0", "Cache", "Cache_Data");
            Directory.CreateDirectory(cacheDir);
            string webLink = "https://webstatic.mihoyo.com/hkrpg/event/e20211215gacha?authkey=fixture&region=prod_gf_cn#/log";
            await File.WriteAllTextAsync(Path.Combine(cacheDir, "data_2"), new string('x', 65520) + "\0" + webLink + "\0tail");
            check("Cache scan handles URLs crossing buffer boundaries", await GachaCacheReader.FindAsync(new GameBiz("starrail_cn"), root, CancellationToken.None) == webLink);
            string cacheFile = Path.Combine(cacheDir, "data_2");
            await File.AppendAllTextAsync(cacheFile, "\0https://webstatic.mihoyo.com/event/survey?authkey=survey\0https://webstatic.mihoyo.com/nap/event/e20230424gacha?authkey=other-game\0");
            check("Cache ignores surveys and other games after valid history", await GachaCacheReader.FindAsync(new GameBiz("starrail_cn"), root, CancellationToken.None) == webLink);
            string newerDir = Path.Combine(root, "StarRail_Data", "webCaches", "2.0", "Cache", "Cache_Data");
            Directory.CreateDirectory(newerDir);
            string newerFile = Path.Combine(newerDir, "data_2");
            string newerLink = webLink.Replace("fixture", "newer");
            await File.WriteAllTextAsync(newerFile, newerLink + "\0");
            File.SetLastWriteTimeUtc(newerFile, DateTime.UtcNow.AddMinutes(1));
            check("Cache prefers newest version file", await GachaCacheReader.FindAsync(new GameBiz("starrail_cn"), root, CancellationToken.None) == newerLink);
            await File.WriteAllTextAsync(newerFile, "https://webstatic.mihoyo.com/event/survey?authkey=survey\0");
            File.SetLastWriteTimeUtc(newerFile, DateTime.UtcNow.AddMinutes(1));
            check("Cache falls back when newest version has no history", await GachaCacheReader.FindAsync(new GameBiz("starrail_cn"), root, CancellationToken.None) == webLink);
            try { await GachaCacheReader.FindAsync(new GameBiz("starrail_cn"), root, canceled.Token); check("Cache cancellation", false); }
            catch (OperationCanceledException) { check("Cache respects cancellation", true); }
            string genshinDir = Path.Combine(root, "YuanShen_Data", "webCaches", "Cache", "Cache_Data");
            Directory.CreateDirectory(genshinDir);
            string normalLink = "https://webstatic.mihoyo.com/hk4e/event/e20190909gacha-v2/index.html?authkey=normal";
            await File.WriteAllTextAsync(Path.Combine(genshinDir, "data_2"), normalLink + "\0https://webstatic.mihoyo.com/hk4e/event/e20250716gacha/index.html?authkey=beyond\0");
            check("Normal cache accepts v2 history and excludes Beyond", await GachaCacheReader.FindAsync(new GameBiz("genshin_cn"), root, CancellationToken.None) == normalLink);
            handler.Repeat = false;
            string selected = await GachaCacheReader.FindAsync(new GameBiz("starrail_cn"), root, CancellationToken.None);
            var cacheArchive = new GachaArchiveService(Path.Combine(root, "cache-archive.json"));
            var sync = new GachaSyncService(client);
            var firstSync = await sync.SyncAsync(cacheArchive, new GameBiz("starrail_cn"), selected,
                new GachaSyncOptions(RequestDelayMilliseconds: 0), null, CancellationToken.None);
            check("Cache link through fetch and archive merge", firstSync.Added == 1 && cacheArchive.Read().Count == 1);
            var secondSync = await sync.SyncAsync(cacheArchive, new GameBiz("starrail_cn"), selected,
                new GachaSyncOptions(RequestDelayMilliseconds: 0), null, CancellationToken.None);
            check("Repeated cache sync does not duplicate records", secondSync.Added == 0 && cacheArchive.Read().Count == 1);
            var incremental = await sync.FetchAsync(new GameBiz("starrail_cn"), selected,
                new GachaSyncOptions(FullSync: false, ExistingRows: cacheArchive.Read(), AccountUid: "10001", RequestDelayMilliseconds: 0), null, CancellationToken.None);
            check("Cache incremental sync stops at existing records", incremental.Count == 0);
            string archiveBeforeFailure = File.ReadAllText(Path.Combine(root, "cache-archive.json"));
            handler.ErrorCode = -101;
            try
            {
                await sync.SyncAsync(cacheArchive, new GameBiz("starrail_cn"), selected,
                    new GachaSyncOptions(RequestDelayMilliseconds: 0), null, CancellationToken.None);
                check("Expired cache authorization rejects", false);
            }
            catch (InvalidDataException ex)
            {
                check("Expired cache authorization explains how to refresh", ex.Message.Contains("重新打开抽卡历史页面"));
                check("Failed cache sync preserves saved archive", File.ReadAllText(Path.Combine(root, "cache-archive.json")) == archiveBeforeFailure);
            }

            var midnight = new DateTimeOffset(2026, 9, 19, 0, 0, 0, TimeSpan.FromHours(8));
            var sessions = new[] { new PlaySession("genshin_cn", 1, midnight.AddHours(-1), midnight.AddHours(1), true),
                new PlaySession("genshin_cn", 2, midnight.AddMinutes(30), midnight.AddHours(2), true) };
            check("Playtime clips midnight and merges overlap", PlayTimeService.Between(sessions, midnight, midnight.AddDays(1)).TotalHours == 2);
            check("Playtime clips end boundary", PlayTimeService.Between(sessions, midnight, midnight.AddMinutes(30)).TotalMinutes == 30);
            var tracker = new PlayTimeService(Path.Combine(root, "time"));
            using var process = Process.Start(new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true,
                Arguments = "-NoProfile -NonInteractive -Command Start-Sleep -Seconds 2" })!;
            long ticks = process.StartTime.ToUniversalTime().Ticks;
            await tracker.TrackAsync(new GameBiz("genshin_cn"), process.Id, ticks + 1);
            check("Tracker rejects recycled process identity", tracker.Read().Count == 0);
            await tracker.TrackAsync(new GameBiz("genshin_cn"), process.Id, ticks);
            check("Tracker persists completed process session", tracker.Read().Single() is { Completed: true, Minutes: > 0 and < 1 });
            // Exercise the real launcher entry point, not just the service, without constructing WPF.
            using var workerGame = Process.Start(new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true,
                Arguments = "-NoProfile -NonInteractive -Command Start-Sleep -Seconds 2" })!;
            long workerTicks = workerGame.StartTime.ToUniversalTime().Ticks;
            var workerStart = new ProcessStartInfo("dotnet.exe") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root };
            workerStart.ArgumentList.Add(typeof(PlayTimeService).Assembly.Location);
            workerStart.ArgumentList.Add("--track-playtime"); workerStart.ArgumentList.Add("genshin_cn");
            workerStart.ArgumentList.Add(workerGame.Id.ToString()); workerStart.ArgumentList.Add(workerTicks.ToString());
            using var worker = Process.Start(workerStart)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await worker.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { worker.Kill(); throw; }
            string workerRecord = Path.Combine(AppContext.BaseDirectory, "UserData", "Library", "PlayTime", $"genshin_cn-{workerGame.Id}-{workerTicks}.json");
            check("Real playtime entry exits successfully without launcher settings", worker.ExitCode == 0 && !Directory.Exists(Path.Combine(root, "Config")));
            check("Real playtime entry stores completed session", File.Exists(workerRecord) && (bool?)JObject.Parse(File.ReadAllText(workerRecord))["Completed"] == true);
            if (File.Exists(workerRecord)) File.Delete(workerRecord);
            if (File.Exists(workerRecord + ".lock")) File.Delete(workerRecord + ".lock");
            check("Cloud feature excludes unsupported servers", CloudGameLauncher.IsSupported(new GameBiz("genshin_cn")) && !CloudGameLauncher.IsSupported(new GameBiz("genshin_bilibili")));
            string exe = Path.Combine(root, "cloud,client.exe"); File.WriteAllText(exe, "fixture");
            check("Cloud DisplayIcon supports quoted paths and icon index", CloudGameLauncher.ParseDisplayIcon('"' + exe + "\",0") == exe);
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class GachaHandler : HttpMessageHandler
    {
        public int Calls, CollaborationCalls;
        public bool Repeat;
        public int ErrorCode;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (request.RequestUri!.AbsolutePath.EndsWith("getLdGachaLog")) CollaborationCalls++;
            string query = request.RequestUri.Query;
            var list = new JArray();
            if (query.Contains("&gacha_type=1&") && (Repeat || query.Contains("&end_id=0"))) list.Add(Item("99", "1"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new JObject {
                ["retcode"] = ErrorCode, ["data"] = new JObject { ["list"] = list } }.ToString()) });
        }
    }
}
