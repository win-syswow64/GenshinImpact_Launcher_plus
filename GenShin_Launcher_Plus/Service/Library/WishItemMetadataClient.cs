using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using Newtonsoft.Json.Linq;

namespace GenShin_Launcher_Plus.Service.Library;

/// <summary>Public item names and artwork, without account authorization.</summary>
public static class WishItemMetadataClient
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    }) { Timeout = TimeSpan.FromSeconds(12) };

    public static async Task<IReadOnlyList<GachaItemMetadata>> FetchAsync(GameBiz biz, CancellationToken ct)
    {
        var profile = GachaSyncService.GetProfile(biz);
        string url = profile.GetMetadataUrl(biz);
        var response = JObject.Parse(await Client.GetStringAsync(url, ct).ConfigureAwait(false));
        if ((int?)response["retcode"] != 0 || response["data"] is not JObject data)
            throw new InvalidOperationException("暂时无法更新物品图标，可继续查看本地记录。");
        return Parse(profile.ArchiveId, data);
    }

    public static IReadOnlyList<GachaItemMetadata> Parse(string game, JObject data)
    {
        var result = new List<GachaItemMetadata>();
        var fields = GameProfiles.FindByServiceId(game)?.Gacha?.MetadataFields ?? new[] { "avatar", "equipment" };
        foreach (string field in fields)
        foreach (var item in (data[field] as JArray ?? new JArray()).OfType<JObject>())
        {
            string id = (item["id"] ?? item["item_id"])?.ToString() ?? "";
            string name = (item["name"] ?? item["item_name"])?.ToString() ?? "";
            // 优先展示角色头像，其次使用物品图或立绘。
            string icon = new[] { "head_icon", "icon", "icon_url", "item_url" }
                .Select(field => (string?)item[field]).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
            if (id.Length == 0 || name.Length == 0 || !Uri.TryCreate(icon, UriKind.Absolute, out var uri) || uri.Scheme != "https") continue;
            int? rank = int.TryParse((item["level"] ?? item["rarity"])?.ToString(), out var value) ? value : null;
            string? itemType = field switch
            {
                "avatar" or "all_avatar" => "character",
                "equipment" or "all_weapon" => "weapon",
                _ => null,
            };
            result.Add(new(game, id, "zh-cn", name, itemType, rank, icon));
        }
        if (result.Count == 0) throw new InvalidOperationException("物品图标数据为空，已保留原有缓存。");
        return result.GroupBy(x => x.ItemId).Select(x => x.First()).ToList();
    }
}
