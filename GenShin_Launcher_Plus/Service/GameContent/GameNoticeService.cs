using System;
using System.Globalization;
using System.Windows;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Views;

namespace GenShin_Launcher_Plus.Service;

/// <summary>根据游戏配置构建官方公告地址，并在独立窗口内显示。</summary>
public static class GameNoticeService
{
    public static GameNoticeLaunchInfo? CreateLaunchInfo(GameBiz biz, string? uid = null, string? language = null)
    {
        if (!biz.IsKnown() || GameProfiles.FindById(biz.Game)?.Notice is not { } profile) return null;
        var cn = !biz.IsGlobalServer();
        var news = cn ? profile.ChinaPage : profile.GlobalPage;
        if (news != null) return new GameNoticeLaunchInfo(biz.Value, news, string.Empty);
        var appBiz = profile.SdkGame;
        if (appBiz == null) return null;
        var officialBiz = cn ? $"{appBiz}_cn" : profile.GlobalBundle ?? $"{appBiz}_global";
        var host = cn ? "https://sdk.mihoyo.com" : "https://sdk.hoyoverse.com";
        var region = cn ? profile.ChinaRegion : profile.GlobalRegion;
        var level = cn ? profile.ChinaLevel : profile.GlobalLevel;
        var lang = string.IsNullOrWhiteSpace(language) ? CultureInfo.CurrentUICulture.Name : language;
        lang = NormalizeLanguage(lang);
        if (cn && profile.ChinaOnlyChinese) lang = "zh-cn";
        var safeUid = long.TryParse(uid, out var parsedUid) && parsedUid > 0 ? parsedUid : 100000000;
        var url = $"{host}/{appBiz}/announcement/index.html?auth_appid=announcement&authkey_ver=1&bundle_id={officialBiz}&channel_id=1&game={appBiz}&game_biz={officialBiz}&lang={Uri.EscapeDataString(lang)}&level={level}&platform=pc&region={region}&sdk_presentation_style=fullscreen&sdk_screen_transparent=true&uid={safeUid}";
        url += cn ? profile.ChinaQuery : profile.GlobalQuery;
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
