using GenShin_Launcher_Plus.Games.Features;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Community;

namespace GenShin_Launcher_Plus.Games;

internal static class StarRailGame
{
    public static GameProfile Create() => new()
    {
        Id = "starrail",
        DisplayName = "崩坏：星穹铁道",
        China = new("StarRail.exe", "StarRail_Data", @"HKEY_CURRENT_USER\Software\miHoYo\崩坏：星穹铁道", "Star Rail Game", "Star Rail"),
        Global = new("StarRail.exe", "StarRail_Data", @"HKEY_CURRENT_USER\Software\Cognosphere\Star Rail", "Star Rail Game", "Star Rail"),
        Channels = Array.AsReadOnly(new[]
        {
            GameChannelProfile.China(GameBiz.starrail_cn, "hkrpg_cn", "64kMb5iAWu"),
            GameChannelProfile.Global(GameBiz.starrail_global, "hkrpg_global", "4ziysqXOQ8"),
            GameChannelProfile.Bilibili(GameBiz.starrail_bilibili, "hkrpg_bilibili", "EdtUqXfCHh", "6P5gHMNyK3"),
        }),
        BilibiliSdkPath = "Plugins/PCGameSDK.dll",
        VoiceRecordPath = "Persistent/AudioLaucherRecord.txt",
        Account = new(GameUidSource.RegistryNumber, "App_LastUserID_h2841727341", SupportsChinaLaunchTicket: true),
        Settings = new(GameSettingsProfile.UnityFullscreenAlternate, 3, "GraphicsSettings_PCResolution_h431323223", GameVoiceSetting.UnityLanguageCode, SupportsFps: true),
        Notice = new("hkrpg", "prod_gf_cn", "prod_official_asia", "70", "1", "&sign_type=2", "&sign_type=2"),
        Gacha = new("hkrpg", "common/hkrpg_gacha_record", Array.AsReadOnly(new[] { 1, 2, 11, 12, 21, 22 }),
            CachePath, CachePath, MetadataUrl, MetadataUrl, Array.AsReadOnly(new[] { "avatar", "equipment" }),
            SpecialPoolTypes: Array.AsReadOnly(new[] { 21, 22 }), HasEmbeddedCloudHistory: true),
        Community = new(Array.AsReadOnly(new CommunityPageProfile[]
        {
            new(CommunityPageKind.StarRailForgottenHall, "星铁 · 忘却之庭", r => $"{r.RecordBase}/hkrpg/api/challenge?schedule_type={r.Schedule}&{r.RoleQuery}&need_all=true"),
            new(CommunityPageKind.StarRailPureFiction, "星铁 · 虚构叙事", r => $"{r.RecordBase}/hkrpg/api/challenge_story?schedule_type={r.Schedule}&{r.RoleQuery}&isPrev=1&need_all=true"),
            new(CommunityPageKind.StarRailApocalypticShadow, "星铁 · 末日幻影", r => $"{r.RecordBase}/hkrpg/api/challenge_boss?schedule_type={r.Schedule}&{r.RoleQuery}&isPrev=1&need_all=true"),
            new(CommunityPageKind.StarRailChallengePeak, "星铁 · 异相仲裁", r => $"{r.RecordBase}/hkrpg/api/challenge_peak?{r.RoleQuery}&schedule_type={r.Schedule}"),
            new(CommunityPageKind.StarRailSimulatedUniverse, "星铁 · 模拟宇宙", r => $"{r.RecordBase}/hkrpg/api/rogue?role_id={r.Uid}&server={r.Server}&schedule_type=3&need_detail={(r.Period.Equals("summary", StringComparison.OrdinalIgnoreCase) ? "false" : "true")}"),
            new(CommunityPageKind.StarRailTrailblazeCalendar, "星铁 · 开拓月历", r => $"https://{r.LedgerHost}/event/srledger/month_info?uid={r.Uid}&region={r.Server}&month={r.Month}{(r.IsGlobal ? "&lang=zh-cn" : "")}", IsMonthly: true),
            new(CommunityPageKind.DailyNote, "实时便笺", r => $"{r.RecordBase}/hkrpg/api/note?{r.RoleQuery}"),
        }), new("https://api-takumi.mihoyo.com", "https://public-operation-hkrpg-sg.hoyoverse.com",
            "/hkrpg/event/self-help-query/index.html", "/common/hkrpg_self_help_inquiry/", "UserInfo/GetUserInfo",
            Array.AsReadOnly(new GameQueryRoute[]
            {
                new(CommunityQueryType.StarRailStellar, "Stellar/GetList"),
                new(CommunityQueryType.StarRailDreams, "Dreams/GetList"),
                new(CommunityQueryType.StarRailRelic, "Relic/GetList"),
                new(CommunityQueryType.StarRailLightCone, "Cone/GetList"),
                new(CommunityQueryType.StarRailPower, "Power/GetList"),
            }))),
    };

    private const string CachePath = "/hkrpg/event/e20211215gacha";
    private const string MetadataUrl = "https://api-takumi.mihoyo.com/event/rpgsimulator/config?game=hkrpg";
}
