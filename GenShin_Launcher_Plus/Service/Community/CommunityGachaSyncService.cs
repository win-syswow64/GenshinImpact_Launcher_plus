using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Community;

/// <summary>Community-account gacha import.  The upstream role API currently
/// exposes the cursor endpoint for ZZZ; other games continue through the
/// existing official authkey importer until their community endpoint is
/// available.</summary>
public sealed class CommunityGachaSyncService
{
    private readonly CommunityAuthService _auth;

    public CommunityGachaSyncService(CommunityAuthService auth) => _auth = auth ?? throw new ArgumentNullException(nameof(auth));

    public async Task<CommunityGachaSyncResult> SyncAsync(
        CommunityRole role,
        GachaArchiveService archive,
        string? language = null,
        int maxPagesPerPool = 10_000,
        CancellationToken cancellationToken = default)
    {
        if (Models.GameProfiles.FindById(role.Game.Game)?.Community?.GachaApiPath == null)
            throw new NotSupportedException("Community gacha synchronization is currently supported by the upstream role API for ZZZ only; use the official URL importer for other games.");
        if (maxPagesPerPool is < 1 or > 100_000) throw new ArgumentOutOfRangeException(nameof(maxPagesPerPool));

        var all = new List<GachaRow>();
        bool stopped = false;
        var archivedIds = archive.Read().Where(x => x.Game == "nap" && x.Uid == role.Uid)
            .Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        foreach (int type in new[] { 1, 2, 3, 5, 102, 103 })
        {
            string? endId = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int page = 1; ; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (page > maxPagesPerPool) throw new InvalidDataException("Community gacha page count exceeded the safety limit.");
                Uri endpoint = CommunityGachaEndpointCatalog.Build(role, type, endId, language);
                JObject data = await _auth.GetJsonAsync(role.AccountId, endpoint, GetRegion(role), cancellationToken).ConfigureAwait(false);
                var list = (data["gacha_item_list"] as JArray)?.OfType<JObject>().ToList()
                    ?? (data["list"] as JArray)?.OfType<JObject>().ToList()
                    ?? new List<JObject>();
                if (list.Count == 0) break;
                bool reachedArchive = false;
                foreach (var item in list)
                {
                    string uid = Text(item["uid"] ?? item["game_uid"]);
                    if (!string.IsNullOrWhiteSpace(uid) && uid != role.Uid)
                        throw new InvalidDataException("Community gacha response belongs to another role.");
                    string id = Text(item["id"] ?? item["record_id"]);
                    if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0 || !seen.Add(id))
                        throw new InvalidDataException("Community gacha pagination did not advance.");
                    if (archivedIds.Contains(id))
                    {
                        reachedArchive = true;
                        continue;
                    }
                    all.Add(ToRow(role, type, item, language));
                }
                stopped |= reachedArchive;
                bool hasMore = data["has_more"]?.Type == JTokenType.Boolean
                    ? data["has_more"]!.Value<bool>() : list.Count >= 20;
                if (reachedArchive || !hasMore) break;
                string next = Text(list[^1]["id"] ?? list[^1]["record_id"]);
                if (string.IsNullOrWhiteSpace(next) || string.Equals(next, endId, StringComparison.Ordinal))
                    throw new InvalidDataException("Community gacha cursor did not advance.");
                endId = next;
            }
        }
        int added = all.Count == 0 ? 0 : archive.Merge(all);
        return new CommunityGachaSyncResult(role, all, added, stopped);
    }

    /// <summary>Validates and merges a controlled page, used by the offline acceptance fixtures and by future game adapters.</summary>
    public int MergeRows(GachaArchiveService archive, CommunityRole role, IEnumerable<JObject> records, string? language = null)
    {
        if (archive is null) throw new ArgumentNullException(nameof(archive));
        var rows = records.Select((x, index) => ToRow(role, Int(x["gacha_type"] ?? x["real_gacha_type"]), x, language)).ToList();
        return archive.Merge(rows);
    }

    private static GachaRow ToRow(CommunityRole role, int type, JObject source, string? language)
    {
        var copy = (JObject)source.DeepClone();
        string sourceUid = Text(copy["uid"] ?? copy["game_uid"]);
        if (!string.IsNullOrWhiteSpace(sourceUid) && !string.Equals(sourceUid, role.Uid, StringComparison.Ordinal))
            throw new InvalidDataException("Community gacha response belongs to another role.");
        string id = Text(copy["id"] ?? copy["record_id"]);
        JToken? timestamp = copy["time"] ?? copy["created_at"] ?? copy["date"];
        string time = timestamp is JObject date
            ? FormattableString.Invariant($"{Int(date["year"]):0000}-{Int(date["month"]):00}-{Int(date["day"]):00} {Int(date["hour"]):00}:{Int(date["minute"]):00}:{Int(date["second"]):00}")
            : Text(timestamp);
        string itemName = Text(copy["item_name"] ?? copy["name"]);
        string rank = Text(copy["rank_type"] ?? copy["rarity"] ?? copy["rank"]).ToUpperInvariant() switch
        {
            "S" => "4",
            "A" => "3",
            "B" => "2",
            var value => value,
        };
        if (string.IsNullOrWhiteSpace(id) || !long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var idNumber) || idNumber <= 0)
            throw new InvalidDataException("Community gacha record has no valid ID.");
        if (!DateTime.TryParseExact(time, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new InvalidDataException("Community gacha record has no valid timestamp.");
        if (!int.TryParse(rank, NumberStyles.None, CultureInfo.InvariantCulture, out var rankNumber) || rankNumber is < 1 or > 5)
            throw new InvalidDataException("Community gacha record has no valid rarity.");
        copy["id"] = id;
        copy["uid"] = role.Uid;
        copy["gacha_type"] = Text(copy["gacha_type"] ?? copy["real_gacha_type"]) is { Length: > 0 } pool ? pool : type.ToString(CultureInfo.InvariantCulture);
        copy["rank_type"] = rank;
        copy["time"] = time;
        if (itemName.Length > 0) copy["name"] = itemName;
        if (!string.IsNullOrWhiteSpace(language)) copy["lang"] = language;
        int timezone = role.Game.Server is "global" or "os" or "jp" or "kr" or "asia" ? 0 : 8;
        return new GachaRow("nap", role.Uid, timezone, copy) { Language = language ?? TextOrNull(copy["lang"]) };
    }

    private static CommunityRegion GetRegion(CommunityRole role)
        => role.Game.Server is "global" or "os" or "jp" or "kr" or "asia" ? CommunityRegion.Global : CommunityRegion.China;

    private static int Int(JToken? token) => token != null && int.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;
    private static string Text(JToken? token) => token == null || token.Type is JTokenType.Null or JTokenType.Undefined ? string.Empty : token.Type == JTokenType.String ? token.Value<string>() ?? string.Empty : token.ToString();
    private static string? TextOrNull(JToken? token) => string.IsNullOrWhiteSpace(Text(token)) ? null : Text(token);
}

public static class CommunityGachaEndpointCatalog
{
    public static Uri Build(CommunityRole role, int gachaType, string? endId, string? language)
    {
        var path = Models.GameProfiles.FindById(role.Game.Game)?.Community?.GachaApiPath
            ?? throw new NotSupportedException("当前游戏未登记社区抽卡接口。");
        string host = role.Game.Server is "global" or "os" or "jp" or "kr" or "asia"
            ? CommunityEndpointCatalog.GlobalRecordHost : CommunityEndpointCatalog.ChinaRecordHost;
        string query = $"uid={Uri.EscapeDataString(role.Uid)}&region={Uri.EscapeDataString(role.Region)}&gacha_type={gachaType.ToString(CultureInfo.InvariantCulture)}";
        if (!string.IsNullOrWhiteSpace(endId)) query += "&end_id=" + Uri.EscapeDataString(endId);
        if (!string.IsNullOrWhiteSpace(language)) query += "&lang=" + Uri.EscapeDataString(language);
        return new Uri($"https://{host}{path}?{query}");
    }
}
