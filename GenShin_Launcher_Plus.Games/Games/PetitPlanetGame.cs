using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Games;

internal static class PetitPlanetGame
{
    public static GameProfile Create() => new()
    {
        Id = "petitplanet",
        DisplayName = "星布谷地",
        China = new("PetitPlanet.exe", "PetitPlanet_Data", @"HKEY_CURRENT_USER\Software\miHoYo\星布谷地", "PetitPlanet Game"),
        Global = new("PetitPlanet.exe", "PetitPlanet_Data", @"HKEY_CURRENT_USER\Software\miHoYo\PetitPlanet", "Petit Planet Game"),
        Channels = Array.AsReadOnly(new[]
        {
            GameChannelProfile.China(GameBiz.petitplanet_cn, "hyg_cn", "ERYDdvf0w8"),
            GameChannelProfile.Global(GameBiz.petitplanet_global, "hyg_global", "viiywh5G2H", newsLanguage: "en-us"),
        }),
        ScreenshotDirectory = "PhotoAlbum",
        VoiceRecordPath = "Persistent/audio_lang",
        // 目前使用官方新闻页。社区战绩和抽卡接口未登记，不向其他游戏的接口回退。
        Notice = new(null, ChinaPage: "https://www.miyoushe.com/planet/", GlobalPage: "https://planet.hoyoverse.com/en-us/news"),
    };
}
