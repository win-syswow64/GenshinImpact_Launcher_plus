using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Library;

public static class GachaAnalyticsService
{
    private static readonly IReadOnlyList<GachaPoolHistory> DefaultPools = new[]
    {
        new GachaPoolHistory("hk4e", "100", "Novice Wish"),
        new GachaPoolHistory("hk4e", "200", "Standard Wish"),
        new GachaPoolHistory("hk4e", "301", "Character Event Wish"),
        new GachaPoolHistory("hk4e", "302", "Weapon Event Wish"),
        new GachaPoolHistory("hk4e", "500", "Chronicled Wish"),
        new GachaPoolHistory("hkrpg", "1", "Stellar Warp"),
        new GachaPoolHistory("hkrpg", "2", "Departure Warp"),
        new GachaPoolHistory("hkrpg", "11", "Character Event Warp"),
        new GachaPoolHistory("hkrpg", "12", "Light Cone Event Warp"),
        new GachaPoolHistory("hkrpg", "21", "Character Collaboration Warp"),
        new GachaPoolHistory("hkrpg", "22", "Light Cone Collaboration Warp"),
        new GachaPoolHistory("nap", "1", "Stable Channel"),
        new GachaPoolHistory("nap", "2", "Exclusive Channel"),
        new GachaPoolHistory("nap", "3", "W-Engine Channel"),
        new GachaPoolHistory("nap", "5", "Bangboo Channel"),
        new GachaPoolHistory("nap", "102", "Exclusive Channel"),
        new GachaPoolHistory("nap", "103", "W-Engine Channel"),
        new GachaPoolHistory("hk4e_ugc", "1000", "Beyond Standard Ode"),
        new GachaPoolHistory("hk4e_ugc", "2000", "Beyond Event Ode"),
    };

    public static IReadOnlyList<GachaPoolHistory> GetDefaultPoolHistory() => DefaultPools;

    public static IReadOnlyList<GachaPoolStatistics> Compute(
        IEnumerable<GachaRow> rows,
        IEnumerable<GachaPoolHistory>? history = null)
    {
        var lookup = (history ?? DefaultPools).GroupBy(x => (x.Game, CanonicalPool(x.Game, x.Pool)))
            .ToDictionary(x => x.Key, x => x.ToList());
        var result = new List<GachaPoolStatistics>();
        foreach (var group in rows.GroupBy(x => (x.Game, x.Uid, Pool: CanonicalPool(x.Game, x.Pool))))
        {
            var ordered = group.OrderBy(x => ParseId(x.Id)).ThenBy(x => x.Timestamp).ToList();
            lookup.TryGetValue((group.Key.Game, group.Key.Pool), out var poolHistory);
            int highest = 0, since = 0, up = 0, nonUp = 0, unknownUp = 0;
            int highestRank = HighestRank(group.Key.Game, group.Key.Pool);
            foreach (var row in ordered)
            {
                since++;
                if (ParseInt(row.Rank) == highestRank) { highest++; since = 0; }
                var pool = FindHistory(poolHistory, row.Timestamp);
                bool? isUp = GetIsUp(row.Data);
                if (!isUp.HasValue && pool?.UpItemIds is { Count: > 0 })
                    isUp = pool.UpItemIds.Contains(ItemId(row.Data), StringComparer.Ordinal);
                if (isUp == true) up++;
                else if (isUp == false) nonUp++;
                else unknownUp++;
            }
            result.Add(new GachaPoolStatistics(group.Key.Game, group.Key.Uid, group.Key.Pool,
                FindHistory(poolHistory, ordered[0].Timestamp)?.Name ?? $"Unknown pool {group.Key.Pool}", ordered.Count, highest, since, up, nonUp, unknownUp,
                ordered.Any(x => FindHistory(poolHistory, x.Timestamp) is null), ordered.Count == 0 ? null : ordered.Min(x => x.Timestamp),
                ordered.Count == 0 ? null : ordered.Max(x => x.Timestamp)));
        }
        return result.OrderBy(x => x.Game).ThenBy(x => x.Uid).ThenBy(x => x.Pool).ToList();
    }

    public static string CanonicalPool(string game, string pool) => game == "hk4e" && pool == "400" ? "301" : pool;

    public static bool? GetIsUp(JObject data)
    {
        JToken? token = data["is_up"] ?? data["isUp"];
        if (token is null) return null;
        if (token.Type == JTokenType.Boolean) return token.Value<bool>();
        if (int.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)) return number != 0;
        if (bool.TryParse(token.ToString(), out bool value)) return value;
        return null;
    }

    private static string ItemId(JObject data) => (string?)data["item_id"] ?? "";
    private static GachaPoolHistory? FindHistory(IReadOnlyList<GachaPoolHistory>? candidates, DateTimeOffset timestamp)
    {
        if (candidates is null || candidates.Count == 0) return null;
        return candidates.FirstOrDefault(x => (!x.Start.HasValue || timestamp >= x.Start.Value) &&
            (!x.End.HasValue || timestamp <= x.End.Value));
    }
    private static int ParseInt(string value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : 0;
    private static long ParseId(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long number) ? number : long.MaxValue;

    private static int HighestRank(string game, string pool) => game == "nap" || game == "hk4e_ugc" && pool == "1000" ? 4 : 5;
}
