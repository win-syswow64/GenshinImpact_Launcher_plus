using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Library;

/// <summary>Public item names and artwork, without account authorization.</summary>
public static class WishItemMetadataClient
{
    public static async Task<IReadOnlyList<GachaItemMetadata>> FetchAsync(GameBiz biz, CancellationToken ct)
    {
        string game = GachaGameIds.FromLauncherGame(biz.Game);
        string url = biz.Game switch
        {
            "genshin" => "https://api-takumi.mihoyo.com/event/platsimulator/config?gids=2&game=hk4e",
            "starrail" => "https://api-takumi.mihoyo.com/event/rpgsimulator/config?game=hkrpg",
            _ => throw new NotSupportedException("当前游戏使用已有的本地图标缓存。")
        };
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        var response = JObject.Parse(await client.GetStringAsync(url, ct).ConfigureAwait(false));
        if ((int?)response["retcode"] != 0 || response["data"] is not JObject data)
            throw new InvalidOperationException("暂时无法更新物品图标，可继续查看本地记录。");
        return Parse(game, data);
    }

    public static IReadOnlyList<GachaItemMetadata> Parse(string game, JObject data)
    {
        var result = new List<GachaItemMetadata>();
        foreach (string field in game == "hk4e" ? new[] { "all_avatar", "all_weapon" } : new[] { "avatar", "equipment" })
        foreach (var item in (data[field] as JArray ?? new JArray()).OfType<JObject>())
        {
            string id = (item["id"] ?? item["item_id"])?.ToString() ?? "";
            string name = (item["name"] ?? item["item_name"])?.ToString() ?? "";
            // Match Starward: prefer a character's head portrait, falling back to normal artwork.
            string icon = new[] { "head_icon", "icon", "icon_url", "item_url" }
                .Select(field => (string?)item[field]).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
            if (id.Length == 0 || name.Length == 0 || !Uri.TryCreate(icon, UriKind.Absolute, out var uri) || uri.Scheme != "https") continue;
            int? rank = int.TryParse((item["level"] ?? item["rarity"])?.ToString(), out var value) ? value : null;
            result.Add(new(game, id, "zh-cn", name, field is "avatar" or "all_avatar" ? "character" : "weapon", rank, icon));
        }
        if (result.Count == 0) throw new InvalidOperationException("物品图标数据为空，已保留原有缓存。");
        return result.GroupBy(x => x.ItemId).Select(x => x.First()).ToList();
    }
}
