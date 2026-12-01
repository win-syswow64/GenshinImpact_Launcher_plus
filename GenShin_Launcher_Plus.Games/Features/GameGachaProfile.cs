using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Games.Features;

/// <summary>抽卡同步、缓存识别和物品图标 API 共享同一份游戏配置。</summary>
public sealed record GameGachaProfile(string ArchiveId, string EndpointPath, IReadOnlyList<int> PoolTypes,
    string ChinaCachePath, string GlobalCachePath, string ChinaMetadataUrl, string GlobalMetadataUrl,
    IReadOnlyList<string> MetadataFields, IReadOnlyList<int>? SpecialPoolTypes = null, int? FixedTimezone = null,
    string PoolQueryParameter = "gacha_type", bool HasEmbeddedCloudHistory = false)
{
    public string GetEndpoint(GameBiz biz, int? pool = null)
    {
        var domain = biz.IsGlobalServer() ? "-sg.hoyoverse.com" : ".mihoyo.com";
        var action = pool is int type && SpecialPoolTypes?.Contains(type) == true ? "getLdGachaLog" : "getGachaLog";
        return $"https://public-operation-{ArchiveId}{domain}/{EndpointPath}/api/{action}";
    }

    public string GetCachePath(GameBiz biz) => biz.IsGlobalServer() ? GlobalCachePath : ChinaCachePath;
    public string GetMetadataUrl(GameBiz biz) => biz.IsGlobalServer() ? GlobalMetadataUrl : ChinaMetadataUrl;
}
