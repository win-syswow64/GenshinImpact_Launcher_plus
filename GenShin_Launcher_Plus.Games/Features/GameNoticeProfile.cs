namespace GenShin_Launcher_Plus.Games.Features;

/// <summary>公告可使用 SDK 内嵌页，也可直接使用游戏官方新闻页。</summary>
public sealed record GameNoticeProfile(string? SdkGame, string ChinaRegion = "", string GlobalRegion = "",
    string ChinaLevel = "60", string GlobalLevel = "60", string ChinaQuery = "", string GlobalQuery = "",
    string? GlobalBundle = null, bool ChinaOnlyChinese = false, string? ChinaPage = null, string? GlobalPage = null);
