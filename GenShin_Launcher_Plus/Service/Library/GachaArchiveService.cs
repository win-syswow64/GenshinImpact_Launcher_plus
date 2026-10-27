using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Library;

public sealed record GachaRow(string Game, string Uid, int Timezone, JObject Data)
{
    public string Id => (string?)Data["id"] ?? "";
    public string Name => (string?)Data["name"] ?? (string?)Data["item_name"] ?? "";
    public string Time => (string?)Data["time"] ?? "";
    public string Type => (string?)Data["gacha_type"] ?? (string?)Data["op_gacha_type"] ?? "";
    public string Rank => (string?)Data["rank_type"] ?? "";
    public string Pool => Game == "hk4e" && Type == "400" ? "301" : Type;
    public string? Language { get; init; }

    public DateTimeOffset Timestamp
    {
        get
        {
            if (!DateTime.TryParseExact(Time, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var local))
                throw new InvalidDataException("Gacha record time is invalid.");
            return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeSpan.FromHours(Timezone));
        }
    }
}

public sealed record GachaStatistics(string Game, string Uid, string Pool, int Count, int HighestRankCount, int SinceLastHighest);

/// <summary>UIGF v4 archives retain unknown record fields for lossless round trips.</summary>
public sealed partial class GachaArchiveService
{
    private readonly string _path;
    private readonly object _gate = new();
    private static readonly string[] Games = { "hk4e", "hkrpg", "nap", "hk4e_ugc" };
    public GachaArchiveService(string? path = null) => _path = path ?? Path.Combine(AtomicJsonFile.Root, "gacha.json");

    public IReadOnlyList<GachaRow> Read()
    {
        lock (_gate) return File.Exists(_path) ? Parse(AtomicJsonFile.Read(_path)) : new List<GachaRow>();
    }

    public static List<GachaRow> Parse(string json)
    {
        var root = JObject.Parse(json);
        string version = (string?)root["info"]?["version"] ?? "";
        if (version is not ("v4.0" or "v4.1" or "v4.2"))
            throw new InvalidDataException("请选择 UIGF v4.0 / v4.1 / v4.2 文件；旧版文件需先转换。原文件不会修改。");
        var result = new List<GachaRow>();
        foreach (string game in Games)
        {
            if (root[game] == null) continue;
            if (root[game] is not JArray archives) throw new InvalidDataException("抽卡档案格式无效。");
            foreach (JToken archive in archives)
            {
                string uid = (string?)archive["uid"] ?? "";
                if (!long.TryParse(uid, NumberStyles.None, CultureInfo.InvariantCulture, out long number) || number <= 0)
                    throw new InvalidDataException("档案缺少有效 UID。");
                if (archive["timezone"]?.Type != JTokenType.Integer || (int)archive["timezone"]! is < -12 or > 14)
                    throw new InvalidDataException("档案缺少有效时区。");
                int timezone = (int)archive["timezone"]!;
                if (archive["list"] is not JArray list) throw new InvalidDataException("档案缺少记录列表。");
                string? archiveLanguage = (string?)archive["lang"];
                foreach (var token in list)
                {
                    if (token is not JObject item) throw new InvalidDataException("抽卡记录格式无效。");
                    var copy = (JObject)item.DeepClone();
                    string id = (string?)copy["id"] ?? "";
                    if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long recordId) || recordId <= 0)
                        throw new InvalidDataException("抽卡记录缺少有效 ID。");
                    if (copy["uid"] != null && (string?)copy["uid"] != uid)
                        throw new InvalidDataException("记录 UID 与档案不一致。");
                    if (!DateTime.TryParseExact((string?)copy["time"], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                        throw new InvalidDataException("抽卡记录时间格式无效。");
                    string pool = (string?)(copy[game == "hk4e_ugc" ? "op_gacha_type" : "gacha_type"]) ?? "";
                    if (!int.TryParse(pool, out int poolId) || poolId <= 0 || !int.TryParse((string?)copy["rank_type"], out int rank) || rank is < 1 or > 5)
                        throw new InvalidDataException("抽卡记录卡池或稀有度无效。");
                    if (copy["lang"] == null && archive["lang"] != null) copy["lang"] = archive["lang"]!.DeepClone();
                    result.Add(new GachaRow(game, uid, timezone, copy) { Language = (string?)copy["lang"] ?? archiveLanguage });
                }
            }
        }
        if (!Games.Any(x => root[x] is JArray)) throw new InvalidDataException("文件中没有支持的游戏档案。");
        var duplicateGroups = result.GroupBy(x => (x.Game, x.Uid, x.Id)).Where(x => x.Count() > 1).ToList();
        if (duplicateGroups.Any(x => x.Select(row => row.Timezone).Distinct().Count() > 1 ||
            x.Select(row => row.Data.ToString(Formatting.None)).Distinct(StringComparer.Ordinal).Count() > 1))
            throw new InvalidDataException("Gacha archive contains conflicting duplicate record IDs.");
        if (duplicateGroups.Count > 0)
            result = result.GroupBy(x => (x.Game, x.Uid, x.Id)).Select(x => x.First()).ToList();
        return result;
    }

    public int Import(string json) => Merge(Parse(json));

    public int Merge(IEnumerable<GachaRow> incoming)
    {
        // Validate everything before replacing the existing archive.
        var validated = Parse(Export(incoming));
        lock (_gate)
        {
            var rows = Read().ToDictionary(x => (x.Game, x.Uid, x.Id));
            int added = 0;
            foreach (var row in validated)
            {
                var key = (row.Game, row.Uid, row.Id);
                if (rows.TryGetValue(key, out var existing))
                {
                    if (existing.Timezone != row.Timezone || existing.Time != row.Time || existing.Pool != row.Pool)
                        throw new InvalidDataException("同一记录 ID 的时区、时间或卡池不一致，导入已取消。");
                    continue;
                }
                rows.Add(key, row);
                added++;
            }
            AtomicJsonFile.Write(_path, JObject.Parse(Export(rows.Values)));
            return added;
        }
    }

    public void ExportTo(string path) => AtomicJsonFile.Write(path, JObject.Parse(Export(Read())));

    public static string Export(IEnumerable<GachaRow> rows)
    {
        var root = new JObject { ["info"] = new JObject {
            ["version"] = "v4.2", ["export_app"] = "GenshinLauncherPlus",
            ["export_app_version"] = typeof(GachaArchiveService).Assembly.GetName().Version?.ToString(),
            ["export_timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() } };
        foreach (string game in Games) root[game] = new JArray();
        foreach (var group in rows.GroupBy(x => (x.Game, x.Uid)))
        {
            if (!Games.Contains(group.Key.Game)) throw new InvalidDataException("不支持的游戏档案。");
            if (group.Select(x => x.Timezone).Distinct().Count() != 1) throw new InvalidDataException("同一账号的时区不一致。");
            var list = new JArray();
            foreach (var row in group.OrderBy(x => long.Parse(x.Id, CultureInfo.InvariantCulture)))
            {
                var item = (JObject)row.Data.DeepClone();
                if (gameIsGenshin(row.Game)) item["uigf_gacha_type"] = row.Pool;
                list.Add(item);
            }
            var archive = new JObject { ["uid"] = group.Key.Uid,
                ["timezone"] = group.First().Timezone, ["list"] = list };
            string? language = group.Select(x => x.Language ?? (string?)x.Data["lang"])
                .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            if (!string.IsNullOrWhiteSpace(language)) archive["lang"] = language;
            ((JArray)root[group.Key.Game]!).Add(archive);
        }
        return root.ToString();
    }

    private static bool gameIsGenshin(string game) => game == "hk4e";

    public static IEnumerable<GachaStatistics> Statistics(IEnumerable<GachaRow> rows)
    {
        foreach (var group in rows.Where(x => x.Game != "hk4e_ugc").GroupBy(x => (x.Game, x.Uid, x.Pool)))
        {
            int highest = 0, since = 0, count = 0;
            foreach (var row in group.OrderBy(x => long.Parse(x.Id, CultureInfo.InvariantCulture)))
            {
                count++; since++;
                if (row.Rank == (row.Game == "nap" ? "4" : "5")) { highest++; since = 0; }
            }
            yield return new(group.Key.Game, group.Key.Uid, group.Key.Pool, count, highest, since);
        }
    }
}
