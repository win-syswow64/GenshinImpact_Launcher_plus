using System.Globalization;
using GenShin_Launcher_Plus.Games.Features;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Community;

namespace GenShin_Launcher_Plus.Games;

internal static class GenshinGame
{
    public static GameProfile Create() => new()
    {
        Id = "genshin",
        DisplayName = "原神",
        China = new("YuanShen.exe", "YuanShen_Data", @"HKEY_CURRENT_USER\Software\miHoYo\原神", "Genshin Impact Game", "Genshin Impact"),
        Global = new("GenshinImpact.exe", "GenshinImpact_Data", @"HKEY_CURRENT_USER\Software\miHoYo\Genshin Impact", "Genshin Impact Game", "Genshin Impact"),
        Channels = Array.AsReadOnly(new[]
        {
            GameChannelProfile.China(GameBiz.genshin_cn, "hk4e_cn", "1Z8W5NHUQb",
                new("https://ys.mihoyo.com/cloud/#/download", "https://ys.mihoyo.com/cloud/", "GenshinImpactCloudGame")),
            GameChannelProfile.Global(GameBiz.genshin_global, "hk4e_global", "gopR6Cufr3",
                cloud: new("https://cloudgenshin.hoyoverse.com/", "https://cloudgenshin.hoyoverse.com/", "Genshin Impact Cloud", UsesMachineInstallPath: true)),
            GameChannelProfile.Bilibili(GameBiz.genshin_bilibili, "hk4e_bilibili", "T2S0Gz4Dr2", "umfgRO5gh5"),
        }),
        BilibiliSdkPath = "Plugins/PCGameSDK.dll",
        VoiceRecordPath = "Persistent/audio_lang_14",
        Account = new(GameUidSource.RegistryText, "__LastUid___h2153286551", SupportsChinaLaunchTicket: true),
        Settings = new(GameSettingsProfile.UnityFullscreen, VoiceSetting: GameVoiceSetting.GeneralData, SupportsHdr: true),
        Notice = new("hk4e", "cn_gf01", "os_asia", ChinaQuery: "&sign_type=2", GlobalQuery: "&announcement_version=1.37"),
        SupportsBeyond = true,
        Gacha = new("hk4e", "gacha_info", Array.AsReadOnly(new[] { 100, 200, 301, 302, 500 }),
            "/hk4e/event/e20190909gacha", "/genshin/event/e20190909gacha", MetadataUrl, MetadataUrl,
            Array.AsReadOnly(new[] { "all_avatar", "all_weapon" }), HasEmbeddedCloudHistory: true),
        Community = new(Array.AsReadOnly(new CommunityPageProfile[]
        {
            new(CommunityPageKind.GenshinSpiralAbyss, "原神 · 深境螺旋", r => $"{r.RecordBase}/genshin/api/spiralAbyss?schedule_type={r.Schedule}&{r.RoleQuery}"),
            new(CommunityPageKind.GenshinImaginariumTheater, "原神 · 幻想真境剧诗", r => $"{r.RecordBase}/genshin/api/role_combat?{r.RoleQuery}{(r.IsGlobal ? "" : "&active=1")}&need_detail=true"),
            new(CommunityPageKind.GenshinStygianOnslaught, "原神 · 幽境危战", r => $"{r.RecordBase}/genshin/api/hard_challenge?{r.RoleQuery}&need_detail=true"),
            new(CommunityPageKind.GenshinTravelersDiary, "原神 · 旅行札记", BuildDiaryUrl, IsMonthly: true),
            new(CommunityPageKind.DailyNote, "实时便笺", r => $"{r.RecordBase}/genshin/api/dailyNote?{r.RoleQuery}"),
        }), new("https://public-operation-hk4e.mihoyo.com", "https://public-operation-hk4e-sg.hoyoverse.com",
            "/event/user-game-search/hk4e/index.html", "/common/hk4e_self_help_query/User/", "GetUserInfo",
            Array.AsReadOnly(new GameQueryRoute[]
            {
                new(CommunityQueryType.GenshinPrimogem, "GetPrimogemLog", "&selfquery_type=1"),
                new(CommunityQueryType.GenshinCrystal, "GetCrystalLog", "&selfquery_type=1"),
                new(CommunityQueryType.GenshinResin, "GetResinLog", "&selfquery_type=4"),
                new(CommunityQueryType.GenshinArtifact, "GetArtifactLog", "&selfquery_type=2"),
                new(CommunityQueryType.GenshinWeapon, "GetWeaponLog", "&selfquery_type=4"),
                new(CommunityQueryType.GenshinBeyondCrystal, "GetBeyondCrystalLog", "&selfquery_type=4"),
                new(CommunityQueryType.GenshinBeyondGachaCoin, "GetBeyondGachaCoin", "&selfquery_type=4"),
            }))),
    };

    private const string MetadataUrl = "https://api-takumi.mihoyo.com/event/platsimulator/config?gids=2&game=hk4e";

    // 原神札记的两个接口都使用 1–12 的月份编号，调用方保存的期次还可能包含年份。
    private static string BuildDiaryUrl(CommunityRequest r)
    {
        var month = r.Period;
        if (DateTime.TryParseExact(month, "yyyyMM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            month = date.Month.ToString(CultureInfo.InvariantCulture);
        else
            month = int.TryParse(month, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 1 and <= 12
                ? number.ToString(CultureInfo.InvariantCulture) : "0";
        return r.IsGlobal
            ? $"https://{CommunityRequest.GlobalGenshinLedgerHost}/event/ysledgeros/month_info?month={month}&region={r.Server}&uid={r.Uid}&lang=zh-cn"
            : $"https://hk4e-api.mihoyo.com/event/ys_ledger/monthInfo?month={month}&bind_uid={r.Uid}&bind_region={r.Server}&bbs_presentation_style=fullscreen&bbs_auth_required=true";
    }
}
