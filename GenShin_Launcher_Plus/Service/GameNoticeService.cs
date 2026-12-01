using System;
using System.Globalization;
using System.Windows;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Views;

namespace GenShin_Launcher_Plus.Service;

/// <summary>Builds the official game notice URL and hosts it in a child window.</summary>
public static class GameNoticeService
{
    public static GameNoticeLaunchInfo? CreateLaunchInfo(GameBiz biz, string? uid = null, string? language = null)
    {
        if (!biz.IsKnown()) return null;
        if (biz.Game == "petitplanet")
        {
            var news = biz.IsChinaServer() ? "https://www.miyoushe.com/planet/" : "https://planet.hoyoverse.com/en-us/news";
            return new GameNoticeLaunchInfo(biz.Value, news, string.Empty);
        }
        var appBiz = biz.Game switch
        {
            "genshin" => "hk4e",
            "starrail" => "hkrpg",
            "zzz" => "nap",
            "honkai3" => "bh3",
            _ => "",
        };
        if (appBiz.Length == 0) return null;
        var cn = biz.IsChinaServer() || biz.IsBilibili();
        var officialBiz = cn
            ? $"{appBiz}_cn"
            : biz.Game == "honkai3" ? "bh3_os" : $"{appBiz}_global";
        var host = cn ? "https://sdk.mihoyo.com" : "https://sdk.hoyoverse.com";
        var region = biz.Game switch
        {
            "genshin" when cn => "cn_gf01",
            "genshin" => "os_asia",
            "starrail" when cn => "prod_gf_cn",
            "starrail" => "prod_official_asia",
            "zzz" when cn => "prod_gf_cn",
            "zzz" => "prod_gf_jp",
            "honkai3" when cn => "android01",
            _ => "overseas01",
        };
        var level = biz.Game switch
        {
            "starrail" when cn => "70",
            "starrail" => "1",
            "honkai3" => "88",
            _ => "60",
        };
        var lang = string.IsNullOrWhiteSpace(language) ? CultureInfo.CurrentUICulture.Name : language;
        lang = NormalizeLanguage(lang);
        if (biz.Game == "honkai3" && cn) lang = "zh-cn";
        var safeUid = long.TryParse(uid, out var parsedUid) && parsedUid > 0 ? parsedUid : 100000000;
        var url = $"{host}/{appBiz}/announcement/index.html?auth_appid=announcement&authkey_ver=1&bundle_id={officialBiz}&channel_id=1&game={appBiz}&game_biz={officialBiz}&lang={Uri.EscapeDataString(lang)}&level={level}&platform=pc&region={region}&sdk_presentation_style=fullscreen&sdk_screen_transparent=true&uid={safeUid}";
        if ((biz.Game is "starrail" or "zzz" or "honkai3") || (biz.Game == "genshin" && cn))
            url += "&sign_type=2";
        if (biz.Game == "genshin" && !cn) url += "&announcement_version=1.37";
        if (biz.Game == "zzz") url += "&font_option=light&version=2.33";
        return new GameNoticeLaunchInfo(biz.Value, url, safeUid.ToString(CultureInfo.InvariantCulture));
    }

    public static void Show(Window owner, GameBiz biz, string? uid = null)
    {
        var info = CreateLaunchInfo(biz, uid);
        if (info == null) return;
        ShowUrl(owner, info.Url);
    }

    /// <summary>Opens one already validated official post in the in-app browser.</summary>
    public static void ShowArticle(Window owner, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https")) return;
        ShowUrl(owner, uri.AbsoluteUri);
    }

    private static void ShowUrl(Window owner, string url)
    {
        var window = new GameNoticeWindow(url)
        {
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        window.Show();
    }

    private static string NormalizeLanguage(string language)
    {
        var value = language.Trim().ToLowerInvariant().Replace('_', '-');
        return value switch
        {
            "zh" or "zh-cn" or "zh-hans" => "zh-cn",
            "zh-tw" or "zh-hant" => "zh-tw",
            "ja" or "ja-jp" => "ja-jp",
            "ko" or "ko-kr" => "ko-kr",
            "en" or "en-us" => "en-us",
            _ => "en-us",
        };
    }
}
