namespace GenShin_Launcher_Plus.Games.Features;

/// <summary>区服独立声明云游戏入口和 Windows 客户端定位方式。</summary>
public sealed record GameCloudProfile(string DownloadUrl, string GachaPageUrl, string UninstallKey, bool UsesMachineInstallPath = false);
