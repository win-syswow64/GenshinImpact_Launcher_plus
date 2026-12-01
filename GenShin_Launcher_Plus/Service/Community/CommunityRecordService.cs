using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Community;

/// <summary>
/// Typed entry points for the 13 community record pages and the three-game
/// daily note.  The response body is retained in a role-scoped cache so an
/// offline refresh never displays another account's data.
/// </summary>
public sealed class CommunityRecordService
{
    private readonly CommunityAuthService _auth;
    private readonly string _cacheRoot;

    public CommunityRecordService(CommunityAuthService auth, string? cacheRoot = null)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _cacheRoot = cacheRoot ?? Path.Combine(Service.Shell.UserDataLocation.Resolve(), "Community", "cache");
    }

    public Task<CommunityPageResult> GetPageAsync(
        CommunityRole role,
        CommunityPageKind kind,
        string? period = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        Validate(role, kind);
        return GetPageCoreAsync(role, kind, period ?? string.Empty, forceRefresh, cancellationToken);
    }

    public Task<CommunityPageResult> GetGenshinSpiralAbyssAsync(CommunityRole role, int schedule = 1, bool forceRefresh = false, CancellationToken ct = default)
        => GetPageAsync(role, CommunityPageKind.GenshinSpiralAbyss, schedule.ToString(CultureInfo.InvariantCulture), forceRefresh, ct);

    public Task<CommunityPageResult> GetGenshinImaginariumTheaterAsync(CommunityRole role, bool forceRefresh = false, CancellationToken ct = default)
        => GetPageAsync(role, CommunityPageKind.GenshinImaginariumTheater, "active", forceRefresh, ct);

    public Task<CommunityPageResult> GetGenshinStygianOnslaughtAsync(CommunityRole role, bool forceRefresh = false, CancellationToken ct = default)
        => GetPageAsync(role, CommunityPageKind.GenshinStygianOnslaught, "active", forceRefresh, ct);

    public Task<CommunityPageResult> GetGenshinTravelersDiaryAsync(CommunityRole role, string? month = null, bool forceRefresh = false, CancellationToken ct = default)
        => GetPageAsync(role, CommunityPageKind.GenshinTravelersDiary, month ?? DateTimeOffset.Now.ToString("yyyyMM", CultureInfo.InvariantCulture), forceRefresh, ct);

    public Task<CommunityPageResult> GetStarRailForgottenHallAsync(CommunityRole role, int schedule = 1, bool forceRefresh = false, CancellationToken ct = default)
        => GetPageAsync(role, CommunityPageKind.StarRailForgottenHall, schedule.ToString(CultureInfo.InvariantCulture), forceRefresh, ct);

    public Task<CommunityPageResult> GetStarRailPureFictionAsync(CommunityRole role, int schedule = 1, bool forceRefresh = false, CancellationToken ct = default)
        => GetPageAsync(role, CommunityPageKind.StarRailPureFiction, schedule.ToString(CultureInfo.InvariantCulture), forceRefresh, ct);

    public Task<CommunityPageResult> GetStarRailApocalypticShadowAsync(CommunityRole role, int schedule = 1, bool forceRefresh = false, CancellationToken ct = default)
        => GetPageAsync(role, CommunityPageKind.StarRailApocalypticShadow, schedule.ToString(CultureInfo.InvariantCulture), forceRefresh, ct);

    public Task<CommunityPageResult> GetStarRailChallengePeakAsync(CommunityRole role, int schedule = 1, bool forceRefresh = false, CancellationToken ct = default)
        => GetPageAsync(role, CommunityPageKind.StarRailChallengePeak, schedule.ToString(CultureInfo.InvariantCulture), forceRefresh, ct);

    public Task<CommunityPageResult> GetStarRailSimulatedUniverseAsync(CommunityRole role, bool detail = true, bool forceRefresh = false, CancellationToken ct = default)
        => GetPageAsync(role, CommunityPageKind.StarRailSimulatedUniverse, detail ? "detail" : "summary", forceRefresh, ct);

    public Task<CommunityPageResult> GetStarRailTrailblazeCalendarAsync(CommunityRole role, string? month = null, bool forceRefresh = false, CancellationToken ct = default)
        => GetPageAsync(role, CommunityPageKind.StarRailTrailblazeCalendar, month ?? DateTimeOffset.Now.ToString("yyyyMM", CultureInfo.InvariantCulture), forceRefresh, ct);

    public Task<CommunityPageResult> GetZzzShiyuDefenseAsync(CommunityRole role, int schedule = 1, bool forceRefresh = false, CancellationToken ct = default)
        => GetPageAsync(role, CommunityPageKind.ZzzShiyuDefense, schedule.ToString(CultureInfo.InvariantCulture), forceRefresh, ct);

    public Task<CommunityPageResult> GetZzzDeadlyAssaultAsync(CommunityRole role, int schedule = 1, bool forceRefresh = false, CancellationToken ct = default)
        => GetPageAsync(role, CommunityPageKind.ZzzDeadlyAssault, schedule.ToString(CultureInfo.InvariantCulture), forceRefresh, ct);

    public Task<CommunityPageResult> GetZzzInterKnotMonthlyReportAsync(CommunityRole role, string? month = null, bool forceRefresh = false, CancellationToken ct = default)
        => GetPageAsync(role, CommunityPageKind.ZzzInterKnotMonthlyReport, month ?? DateTimeOffset.Now.ToString("yyyyMM", CultureInfo.InvariantCulture), forceRefresh, ct);

    public async Task<CommunityDailyNote> GetDailyNoteAsync(
        CommunityRole role,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var page = await GetPageAsync(role, CommunityPageKind.DailyNote, "current", forceRefresh, cancellationToken).ConfigureAwait(false);
        JObject data = page.Data as JObject ?? new JObject();
        JArray expeditions = data["expeditions"] as JArray ?? data["expedition_list"] as JArray ?? new JArray();
        int finished = Int(data["finished_task_num"] ?? data["finished_task"] ?? data["daily_task_finished"]);
        int total = Int(data["total_task_num"] ?? data["total_task"] ?? data["daily_task_total"]);
        int expeditionFinished = expeditions.Count(x => Int(x["status"]) == 1 ||
            string.Equals(Text(x["status"]), "Finished", StringComparison.OrdinalIgnoreCase) ||
            Int(x["remaining_time"]) == 0);
        int expeditionTotal = Int(data["expedition_num"] ?? data["expedition_total"]);
        if (expeditionTotal == 0) expeditionTotal = expeditions.Count;
        return new CommunityDailyNote(
            role,
            Int(data["current_resin"] ?? data["current_energy"] ?? data["current_vitality"]),
            Int(data["max_resin"] ?? data["max_energy"] ?? data["max_vitality"]),
            Int(data["resin_recovery_time"] ?? data["energy_recovery_time"] ?? data["vitality_recovery_time"]),
            finished,
            total,
            expeditionFinished,
            expeditionTotal,
            data["is_show"] is JValue show && bool.TryParse(show.ToString(), out var visible) && !visible,
            page.UpdatedAt,
            page.FromCache,
            page.Warning);
    }

    private async Task<CommunityPageResult> GetPageCoreAsync(
        CommunityRole role,
        CommunityPageKind kind,
        string period,
        bool forceRefresh,
        CancellationToken ct)
    {
        string cachePath = GetCachePath(role, kind, period);
        if (!forceRefresh && TryReadCache(cachePath, out var cached))
            return BuildResult(role, kind, period, cached.Data, cached.UpdatedAt, true, "使用离线缓存；可点击刷新重试。");

        Uri endpoint = CommunityEndpointCatalog.BuildRecordUri(role, kind, period);
        try
        {
            JObject data = await _auth.GetJsonAsync(role.AccountId, endpoint, GetRegion(role), ct).ConfigureAwait(false);
            DateTimeOffset updated = DateTimeOffset.UtcNow;
            SaveCache(cachePath, data, updated);
            return BuildResult(role, kind, period, data, updated, false, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (TryReadCache(cachePath, out var fallback) && ex is not CommunityCredentialExpiredException)
        {
            return BuildResult(role, kind, period, fallback.Data, fallback.UpdatedAt, true, "在线刷新失败，已回退到角色专属缓存。");
        }
    }

    private CommunityPageResult BuildResult(CommunityRole role, CommunityPageKind kind, string period, JToken data, DateTimeOffset updated, bool fromCache, string? warning)
        => new(kind, role, period, kind == CommunityPageKind.DailyNote ? ExtractDailyNoteItems(data) : ExtractItems(data), data.DeepClone(), updated, fromCache, warning);

    private static void Validate(CommunityRole role, CommunityPageKind kind)
    {
        if (role is null) throw new ArgumentNullException(nameof(role));
        if (string.IsNullOrWhiteSpace(role.AccountId) || string.IsNullOrWhiteSpace(role.Uid) || string.IsNullOrWhiteSpace(role.Region))
            throw new ArgumentException("A community role must contain account, UID and region.", nameof(role));
        string required = kind.RequiredGame();
        if (required.Length > 0 && !string.Equals(required, role.Game.Game, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"{kind.Title()} cannot be requested for {role.Game.Game}.", nameof(role));
    }

    private static CommunityRegion GetRegion(CommunityRole role)
        => role.Game.Server is "global" or "os" or "jp" or "kr" or "asia" ? CommunityRegion.Global : CommunityRegion.China;

    private string GetCachePath(CommunityRole role, CommunityPageKind kind, string period)
    {
        string key = $"{role.AccountId}|{role.GameBiz}|{role.Uid}|{role.Region}|{kind}|{period}";
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(_cacheRoot, hash + ".json");
    }

    private static bool TryReadCache(string path, out CacheValue value)
    {
        value = default;
        try
        {
            if (!File.Exists(path)) return false;
            JObject root = JObject.Parse(File.ReadAllText(path));
            if (root["data"] is null) return false;
            DateTimeOffset updated = DateTimeOffset.TryParse(Text(root["updated_at"]), out var parsed) ? parsed : File.GetLastWriteTimeUtc(path);
            value = new CacheValue(root["data"]!, updated);
            return true;
        }
        catch { return false; }
    }

    private static void SaveCache(string path, JToken data, DateTimeOffset updated)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var root = new JObject { ["version"] = 1, ["updated_at"] = updated, ["data"] = data.DeepClone() };
            File.WriteAllText(tmp, root.ToString(Formatting.None));
            File.Move(tmp, path, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private static IReadOnlyList<CommunityRecordItem> ExtractItems(JToken data)
    {
        var result = new List<CommunityRecordItem>();
        var seen = new HashSet<JObject>();
        IEnumerable<JObject> candidates = data is JContainer container
            ? container.Descendants().OfType<JObject>()
            : Enumerable.Empty<JObject>();
        foreach (var item in candidates)
        {
            if (!seen.Add(item) || !HasRecordSignal(item)) continue;
            string key = Text(item["id"] ?? item["schedule_id"] ?? item["node_id"] ?? item["uid"]);
            if (key.Length == 0) key = result.Count.ToString(CultureInfo.InvariantCulture);
            string title = Text(item["title"] ?? item["name"] ?? item["type"] ?? item["floor_name"] ?? item["challenge_name"]);
            string value = Text(item["score"] ?? item["star_num"] ?? item["rating"] ?? item["total_num"] ?? item["value"] ?? item["count"]);
            string period = Text(item["schedule_id"] ?? item["month"] ?? item["date"] ?? item["time"]);
            result.Add(new CommunityRecordItem(key, title.Length == 0 ? "记录" : title, value, period, (JObject)item.DeepClone()));
            if (result.Count >= 500) break;
        }
        return result;
    }

    private static IReadOnlyList<CommunityRecordItem> ExtractDailyNoteItems(JToken data)
    {
        if (data is not JObject value) return Array.Empty<CommunityRecordItem>();
        var result = new List<CommunityRecordItem>();
        Add("current_resin", "当前体力", value["current_resin"] ?? value["current_energy"] ?? value["current_vitality"]);
        Add("max_resin", "体力上限", value["max_resin"] ?? value["max_energy"] ?? value["max_vitality"]);
        Add("daily_task", "每日委托", value["finished_task_num"] ?? value["finished_task"] ?? value["daily_task_finished"]);
        Add("expedition", "派遣数量", value["expedition_num"] ?? value["expedition_total"] ?? value["expeditions"] ?? value["expedition_list"]);
        if (value["week_active_progress"] is JObject week &&
            week["unlock"] is JValue { Value: true } && week["is_active_period"] is JValue { Value: true })
        {
            AddProgress(week, "progress_current", "progress_total", "本周砺行目标");
            AddProgress(week, "period_progress_current", "period_progress_total", "本期砺行目标");
        }
        return result;

        void AddProgress(JObject progress, string currentKey, string totalKey, string title)
        {
            if (Int(progress[totalKey]) <= 0) return;
            string text = $"{Int(progress[currentKey])} / {Int(progress[totalKey])}";
            result.Add(new CommunityRecordItem(currentKey, title, text, "current", (JObject)progress.DeepClone()));
        }

        void Add(string key, string title, JToken? token)
        {
            if (token is null || token.Type is JTokenType.Null or JTokenType.Undefined) return;
            string text = Text(token);
            if (text.Length > 0) result.Add(new CommunityRecordItem(key, title, text, "current", new JObject { [key] = token.DeepClone() }));
        }
    }

    private static bool HasRecordSignal(JObject value)
        => value.Properties().Any(x => x.Name is "id" or "schedule_id" or "node_id" or "score" or "star_num" or "challenge_name" or "floor_name" or "month");

    private static int Int(JToken? token) => token != null && int.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;
    private static string Text(JToken? token) => token == null || token.Type is JTokenType.Null or JTokenType.Undefined ? string.Empty : token.Type == JTokenType.String ? token.Value<string>() ?? string.Empty : token.ToString();

    private readonly record struct CacheValue(JToken Data, DateTimeOffset UpdatedAt);
}

public static class CommunityEndpointCatalog
{
    internal const string ChinaRecordHost = "api-takumi-record.mihoyo.com";
    internal const string GlobalRecordHost = "sg-act-public-api.hoyolab.com";
    internal const string GlobalGenshinLedgerHost = "sg-hk4e-api.hoyolab.com";

    public static Uri BuildRecordUri(CommunityRole role, CommunityPageKind kind, string period)
    {
        CommunityRegion region = role.Game.Server is "global" or "os" or "jp" or "kr" or "asia" ? CommunityRegion.Global : CommunityRegion.China;
        bool isGlobal = region == CommunityRegion.Global;
        string recordHost = isGlobal ? GlobalRecordHost : ChinaRecordHost;
        string recordBase = $"https://{recordHost}{(isGlobal ? "/event" : "")}/game_record/app";
        string ledgerHost = isGlobal ? GlobalRecordHost : "api-takumi.mihoyo.com";
        string server = Uri.EscapeDataString(role.Region);
        string uid = Uri.EscapeDataString(role.Uid);
        string schedule = string.IsNullOrWhiteSpace(period) ? "1" : Uri.EscapeDataString(period);
        string url = kind switch
        {
            CommunityPageKind.GenshinSpiralAbyss => $"{recordBase}/genshin/api/spiralAbyss?schedule_type={schedule}&server={server}&role_id={uid}",
            CommunityPageKind.GenshinImaginariumTheater => $"{recordBase}/genshin/api/role_combat?server={server}&role_id={uid}{(isGlobal ? "" : "&active=1")}&need_detail=true",
            CommunityPageKind.GenshinStygianOnslaught => $"{recordBase}/genshin/api/hard_challenge?server={server}&role_id={uid}&need_detail=true",
            CommunityPageKind.GenshinTravelersDiary => isGlobal
                ? $"https://{GlobalGenshinLedgerHost}/event/ysledgeros/month_info?month={GenshinDiaryMonth(period)}&region={server}&uid={uid}&lang=zh-cn"
                : $"https://hk4e-api.mihoyo.com/event/ys_ledger/monthInfo?month={GenshinDiaryMonth(period)}&bind_uid={uid}&bind_region={server}&bbs_presentation_style=fullscreen&bbs_auth_required=true",
            CommunityPageKind.StarRailForgottenHall => $"{recordBase}/hkrpg/api/challenge?schedule_type={schedule}&server={server}&role_id={uid}&need_all=true",
            CommunityPageKind.StarRailPureFiction => $"{recordBase}/hkrpg/api/challenge_story?schedule_type={schedule}&server={server}&role_id={uid}&isPrev=1&need_all=true",
            CommunityPageKind.StarRailApocalypticShadow => $"{recordBase}/hkrpg/api/challenge_boss?schedule_type={schedule}&server={server}&role_id={uid}&isPrev=1&need_all=true",
            CommunityPageKind.StarRailChallengePeak => $"{recordBase}/hkrpg/api/challenge_peak?server={server}&role_id={uid}&schedule_type={schedule}",
            CommunityPageKind.StarRailSimulatedUniverse => $"{recordBase}/hkrpg/api/rogue?role_id={uid}&server={server}&schedule_type=3&need_detail={(string.Equals(period, "summary", StringComparison.OrdinalIgnoreCase) ? "false" : "true")}",
            CommunityPageKind.StarRailTrailblazeCalendar => $"https://{ledgerHost}/event/srledger/month_info?uid={uid}&region={server}&month={Uri.EscapeDataString(period)}{(isGlobal ? "&lang=zh-cn" : "")}",
            CommunityPageKind.ZzzShiyuDefense => $"https://{recordHost}/event/game_record_zzz/api/zzz/hadal_info_v2?schedule_type={schedule}&server={server}&role_id={uid}&need_all=true",
            CommunityPageKind.ZzzDeadlyAssault => $"https://{recordHost}/event/game_record_zzz/api/zzz/hadal_mem_detail_v2?schedule_type={schedule}&region={server}&uid={uid}",
            CommunityPageKind.ZzzInterKnotMonthlyReport => $"https://{ledgerHost}/event/nap_ledger/month_info?uid={uid}&region={server}&month={Uri.EscapeDataString(period)}",
            CommunityPageKind.DailyNote => BuildDailyNoteUri(role, recordHost, recordBase, server, uid),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return new Uri(url);
    }

    private static string GenshinDiaryMonth(string period)
    {
        if (DateTime.TryParseExact(period, "yyyyMM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date.Month.ToString(CultureInfo.InvariantCulture);
        return int.TryParse(period, NumberStyles.None, CultureInfo.InvariantCulture, out int month) && month is >= 1 and <= 12
            ? month.ToString(CultureInfo.InvariantCulture) : "0";
    }

    private static string BuildDailyNoteUri(CommunityRole role, string host, string recordBase, string server, string uid)
        => role.Game.Game switch
        {
            "genshin" => $"{recordBase}/genshin/api/dailyNote?server={server}&role_id={uid}",
            "starrail" => $"{recordBase}/hkrpg/api/note?server={server}&role_id={uid}",
            "zzz" => $"https://{host}/event/game_record_zzz/api/zzz/note?server={server}&role_id={uid}",
            _ => throw new NotSupportedException($"Daily note is not supported for {role.Game.Game}."),
        };
}
