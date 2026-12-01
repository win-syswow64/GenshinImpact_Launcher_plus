using System.Collections.Generic;

namespace GenShin_Launcher_Plus.Models.HoYoPlay;

/// <summary>将游戏区服映射到 HoYoPlay 元数据和 Sophon 资源服务。</summary>
public static class HoYoPlayGameMap
{
    private const string ChinaBase = "https://hyp-api.mihoyo.com/hyp/hyp-connect/api/";
    private const string GlobalBase = "https://sg-hyp-api.hoyoverse.com/hyp/hyp-connect/api/";

    public static IReadOnlyCollection<string> AllGameBiz => GameProfiles.AllGameBiz;
    public static string? GetApiGameId(string gameBiz) => GameProfiles.FindChannel(gameBiz)?.GameId;
    public static string? GetLauncherId(string gameBiz) => GameProfiles.FindChannel(gameBiz)?.LauncherId;
    public static string GetApiBaseUrl(string gameBiz) => IsGlobalChannel(gameBiz) ? GlobalBase : ChinaBase;
    public static string GetSophonBaseUrl(string gameBiz) => IsGlobalChannel(gameBiz)
        ? "https://sg-downloader-api.hoyoverse.com/downloader/sophon_chunk/api/"
        : "https://downloader-api.mihoyo.com/downloader/sophon_chunk/api/";

    // 背景素材可以按访问者的网络区域选站，资源下载必须使用实际游戏区服。
    public static string GetRegionalArtworkApiBaseUrl(bool isChina) => isChina ? ChinaBase : GlobalBase;

    public static string GetRegionalArtworkGameBiz(string gameBiz, bool isChina)
        => $"{new GameBiz(ToAppBiz(gameBiz)).Game}_{(isChina ? "cn" : "global")}";

    public static (int Channel, int SubChannel) GetChannelInfo(string gameBiz)
        => GameProfiles.FindChannel(gameBiz) is { } channel ? (channel.Channel, channel.SubChannel) : (1, 1);

    public static string ToHoYoPlayBiz(string gameBiz) => GameProfiles.FindChannel(gameBiz)?.HoYoPlayBiz ?? gameBiz;
    public static string ToAppBiz(string gameBiz) => GameProfiles.FindChannel(gameBiz)?.Biz.Value ?? gameBiz;
    public static bool IsKnown(string gameBiz) => GameProfiles.FindChannel(gameBiz) != null;
    public static bool IsGlobalChannel(string gameBiz) => new GameBiz(ToAppBiz(gameBiz)).IsGlobalServer();
}
