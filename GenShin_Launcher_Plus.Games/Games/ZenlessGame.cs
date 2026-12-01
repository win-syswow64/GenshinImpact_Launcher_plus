using GenShin_Launcher_Plus.Games.Features;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Community;

namespace GenShin_Launcher_Plus.Games;

internal static class ZenlessGame
{
    public static GameProfile Create() => new()
    {
        Id = "zzz",
        DisplayName = "绝区零",
        China = new("ZenlessZoneZero.exe", "ZenlessZoneZero_Data", @"HKEY_CURRENT_USER\Software\miHoYo\绝区零", "ZenlessZoneZero Game", "ZenlessZoneZero"),
        Global = new("ZenlessZoneZero.exe", "ZenlessZoneZero_Data", @"HKEY_CURRENT_USER\Software\miHoYo\ZenlessZoneZero", "ZenlessZoneZero Game", "ZenlessZoneZero"),
        Channels = Array.AsReadOnly(new[]
        {
            GameChannelProfile.China(GameBiz.zzz_cn, "nap_cn", "x6znKlJ0xK",
                new("https://zzz.mihoyo.com/cloud-feat/", "https://zzz.mihoyo.com/cloud-feat/", "ZenlessZoneZeroCloud")),
            GameChannelProfile.Global(GameBiz.zzz_global, "nap_global", "U5hbdsT9W7"),
            GameChannelProfile.Bilibili(GameBiz.zzz_bilibili, "nap_bilibili", "HXAFlmYa17", "xV0f4r1GT0"),
        }),
        BilibiliSdkPath = "Plugins/PCGameSDK.dll",
        VoiceRecordPath = "Persistent/audio_lang_launcher",
        Account = new(GameUidSource.LocalGameLog, SupportsChinaLaunchTicket: true),
        Settings = new(GameSettingsProfile.UnityFullscreenAlternate, 3),
        Notice = new("nap", "prod_gf_cn", "prod_gf_jp", ChinaQuery: NoticeQuery, GlobalQuery: NoticeQuery),
        Gacha = new("nap", "common/gacha_record", Array.AsReadOnly(new[] { 1, 2, 3, 5, 102, 103 }), CachePath, CachePath,
            $"{MetadataBase}.nap_cn.zh-cn.json", $"{MetadataBase}.nap_global.zh-cn.json", Array.AsReadOnly(new[] { "list" }),
            FixedTimezone: 0, PoolQueryParameter: "real_gacha_type"),
        Community = new(Array.AsReadOnly(new CommunityPageProfile[]
        {
            new(CommunityPageKind.ZzzShiyuDefense, "绝区零 · 式舆防卫战", r => $"https://{r.RecordHost}/event/game_record_zzz/api/zzz/hadal_info_v2?schedule_type={r.Schedule}&{r.RoleQuery}&need_all=true"),
            new(CommunityPageKind.ZzzDeadlyAssault, "绝区零 · 危局强袭", r => $"https://{r.RecordHost}/event/game_record_zzz/api/zzz/hadal_mem_detail_v2?schedule_type={r.Schedule}&region={r.Server}&uid={r.Uid}"),
            new(CommunityPageKind.ZzzInterKnotMonthlyReport, "绝区零 · 绳网月报", r => $"https://{r.LedgerHost}/event/nap_ledger/month_info?uid={r.Uid}&region={r.Server}&month={r.Month}", IsMonthly: true),
            new(CommunityPageKind.DailyNote, "实时便笺", r => $"https://{r.RecordHost}/event/game_record_zzz/api/zzz/note?{r.RoleQuery}"),
        }), new("https://public-operation-nap.mihoyo.com", "https://public-operation-nap-sg.hoyoverse.com",
            "/static/nap-self-help-query-fe/index.html", "/common/nap_self_help_query/", "UserInfo/GetUserInfo",
            Array.AsReadOnly(new GameQueryRoute[]
            {
                new(CommunityQueryType.ZzzMonochrome, "Coin/GetList", "&coin_type=monochrome_film"),
                new(CommunityQueryType.ZzzPolychrome, "Coin/GetList", "&coin_type=film"),
                new(CommunityQueryType.ZzzPurchaseGift, "Coin/GetList", "&coin_type=purchase_gift"),
                new(CommunityQueryType.ZzzBattery, "Battery/GetList"),
                new(CommunityQueryType.ZzzEngine, "Engine/GetList"),
                new(CommunityQueryType.ZzzDisk, "Disk/GetList"),
                new(CommunityQueryType.ZzzBattlePass, "Coin/GetList", "&coin_type=battle_pass"),
            })), UsesChinaPassportRoleLookup: true, GachaApiPath: "/event/game_record_zzz/api/zzz/gacha_record"),
    };

    private const string NoticeQuery = "&sign_type=2&font_option=light&version=2.33";
    private const string CachePath = "/nap/event/e20230424gacha";
    private const string MetadataBase = "https://starward-static.scighost.com/game-assets/zzz/gacha/ZZZGachaInfo";
}
