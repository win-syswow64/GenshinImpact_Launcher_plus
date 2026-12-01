using GenShin_Launcher_Plus.Games.Features;
using GenShin_Launcher_Plus.Models;

namespace GenShin_Launcher_Plus.Games;

internal static class Honkai3Game
{
    public static GameProfile Create() => new()
    {
        Id = "honkai3",
        DisplayName = "崩坏3",
        China = new("BH3.exe", "BH3_Data", RegistryRoot + "崩坏3", "Honkai Impact Game", "Honkai Impact 3rd"),
        Global = new("BH3.exe", "BH3_Data", RegistryRoot + "Honkai Impact 3rd", "Honkai Impact Game", "Honkai Impact 3rd"),
        Channels = Array.AsReadOnly(new[]
        {
            GameChannelProfile.China(GameBiz.honkai3_cn, "bh3_cn", "osvnlOc0S8"),
            GameChannelProfile.Global(GameBiz.honkai3_global, "bh3_global", "5TIVvvcwtM"),
            GameChannelProfile.Global(GameBiz.honkai3_os, "bh3_global", "bxPTXSET5t", RegistryRoot + "Honkai Impact 3"),
            GameChannelProfile.Global(GameBiz.honkai3_jp, "bh3_global", "g0mMIvshDb", RegistryRoot + "崩壊3rd"),
            GameChannelProfile.Global(GameBiz.honkai3_kr, "bh3_global", "uxB4MC7nzC", RegistryRoot + "붕괴3rd"),
            GameChannelProfile.Global(GameBiz.honkai3_asia, "bh3_global", "wkE5P5WsIf", RegistryRoot + "崩壞3rd"),
        }),
        Account = new(GameUidSource.RegistryNumber, "GENERAL_DATA_V2_LastLoginUserId_h47158221", SupportsChinaLaunchTicket: true),
        Settings = new(GameSettingsProfile.UnityFullscreen, ResolutionJsonValue: "GENERAL_DATA_V2_ScreenSettingData_h1916288658"),
        Notice = new("bh3", "android01", "overseas01", "88", "88", "&sign_type=2", "&sign_type=2", "bh3_os", ChinaOnlyChinese: true),
    };

    private const string RegistryRoot = @"HKEY_CURRENT_USER\Software\miHoYo\";
}
