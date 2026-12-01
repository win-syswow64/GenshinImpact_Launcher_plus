using GenShin_Launcher_Plus.Service.Community;

namespace GenShin_Launcher_Plus.Games.Features;

/// <summary>自助查询的网页白名单、接口路径和资源类型由游戏声明。</summary>
public sealed record GameSelfQueryProfile(string ChinaBaseUrl, string GlobalBaseUrl, string OfficialPagePath,
    string ApiPrefix, string UserInfoPath, IReadOnlyList<GameQueryRoute> Routes);

public sealed record GameQueryRoute(CommunityQueryType Type, string Path, string ExtraQuery = "");
