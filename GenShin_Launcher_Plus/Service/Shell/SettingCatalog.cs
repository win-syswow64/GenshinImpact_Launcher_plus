using System;
using System.Collections.Generic;
using System.Linq;

namespace GenShin_Launcher_Plus.Service.Shell;

public enum SettingStatus
{
    /// <summary>The setting exists here and something reads it.</summary>
    Consumed,

    /// <summary>Reference setting that is intentionally not ported yet.</summary>
    Planned,
}

/// <summary>
/// One row of the setting map: the reference behaviour, where this launcher keeps
/// it, and the member that consumes it. The mapping is data, not prose, so the
/// fixture can verify by reflection that every "consumed" row really has a
/// consumer and that no row claims a consumer it does not have.
/// </summary>
public sealed record SettingMapping(
    string Id,
    string Category,
    string ReferenceSetting,
    string OurLocation,
    string? ConsumerMember,
    SettingStatus Status,
    string? Note = null);

public static class SettingCatalog
{
    /// <summary>Target icon next to every row, so the map reads as a checklist.</summary>
    public static IReadOnlyList<SettingMapping> All { get; } = new SettingMapping[]
    {
        new("download-mode", "下载与文件", "下载设置：四种下载模式", "Config/Setting.ini · <GameBiz>/DownloadMode",
            "GenShin_Launcher_Plus.Core.DataModel.GetDownloadMode", SettingStatus.Consumed),
        new("hardlink-reuse", "下载与文件", "下载设置：复用已下载文件", "Config/Setting.ini · setup/EnableHardLinkReuse",
            "GenShin_Launcher_Plus.Core.DataModel.EnableHardLinkReuse", SettingStatus.Consumed),
        new("rate-limit", "下载与文件", "下载设置：限速", "Config/Setting.ini · setup/DownloadRateLimitBytesPerSecond",
            "GenShin_Launcher_Plus.Core.DataModel.DownloadRateLimitBytesPerSecond", SettingStatus.Consumed),
        new("resource-blacklist", "下载与文件", "下载设置：按黑名单跳过资源", "Config/Setting.ini · setup/EnableResourceBlacklist",
            "GenShin_Launcher_Plus.Core.DataModel.EnableResourceBlacklist", SettingStatus.Consumed),
        new("cache-cleanup", "下载与文件", "文件管理：清理缓存", "Config/Toolbox.json · cleanup/keep_log_files + 工具与界面配置",
            "GenShin_Launcher_Plus.Service.Shell.CacheCleanupService.Scan", SettingStatus.Consumed),
        new("user-data-move", "下载与文件", "文件管理：迁移用户数据目录", "Config/UserDataLocation.json",
            "GenShin_Launcher_Plus.Service.Shell.UserDataMigrationService.Plan", SettingStatus.Consumed),

        new("game-path", "游戏与启动", "游戏设置：安装目录", "Config/Setting.ini · <GameBiz>/GamePath",
            "GenShin_Launcher_Plus.Core.DataModel.GetGamePath", SettingStatus.Consumed),
        new("launch-arguments", "游戏与启动", "游戏设置：启动参数", "Config/Setting.ini · <GameBiz>/LaunchArguments",
            "GenShin_Launcher_Plus.Core.DataModel.GetLaunchArguments", SettingStatus.Consumed),
        new("third-party-tool", "游戏与启动", "游戏设置：第三方启动工具", "Config/Setting.ini · <GameBiz>/ThirdPartyToolPath",
            "GenShin_Launcher_Plus.Core.DataModel.GetUseThirdPartyTool", SettingStatus.Consumed),
        new("command-shell", "游戏与启动", "游戏设置：通过 CMD 启动", "Config/Setting.ini · <GameBiz>/StartGameWithCommandShell",
            "GenShin_Launcher_Plus.Core.DataModel.GetStartGameWithCommandShell", SettingStatus.Consumed),
        new("dx12", "游戏与启动", "游戏设置：DX12", "Config/Setting.ini · <GameBiz>/EnableDX12",
            "GenShin_Launcher_Plus.Core.DataModel.GetEnableDX12", SettingStatus.Consumed),
        new("genshin-hdr", "游戏与启动", "游戏设置：原神 HDR 亮度", "Config/Setting.ini · <GameBiz>/EnableGenshinHDR",
            "GenShin_Launcher_Plus.Core.DataModel.GetEnableGenshinHDR", SettingStatus.Consumed),
        new("audio-language", "游戏与启动", "游戏设置：语音包", "Config/Setting.ini · <GameBiz>/AudioLanguages",
            "GenShin_Launcher_Plus.Core.DataModel.GetSelectedAudioLanguages", SettingStatus.Consumed),
        new("resolution", "游戏与启动", "游戏设置：分辨率与窗口模式", "Config/Setting.ini · setup/Width、Height、FullSize、isPopup",
            "GenShin_Launcher_Plus.Core.DataModel.FullSize", SettingStatus.Consumed),
        new("protocol", "游戏与启动", "高级设置：快捷启动链接", "HKCU\\Software\\Classes\\genshinlauncherplus + Config/Toolbox.json · protocol/enabled",
            "GenShin_Launcher_Plus.Service.Shell.UrlProtocolService.IsRegistered", SettingStatus.Consumed),

        new("language", "界面与语言", "外观：语言", "Config/Setting.ini · setup/Language",
            "GenShin_Launcher_Plus.Core.DataModel.ReadLang", SettingStatus.Consumed),
        new("accent-color", "界面与语言", "外观：强调色", "Config/Setting.ini · setup/AccentColor",
            "GenShin_Launcher_Plus.Core.DataModel.AccentColor", SettingStatus.Consumed),
        new("nav-visibility", "界面与语言", "外观：导航显示", "Config/Setting.ini · setup/NavScreenshots",
            "GenShin_Launcher_Plus.Core.DataModel.NavScreenshots", SettingStatus.Consumed),
        new("toolbox-visibility", "界面与语言", "工具箱：显示/隐藏工具", "Config/Toolbox.json · <tool>/Visible",
            "GenShin_Launcher_Plus.Service.Shell.ToolboxSettingsService.IsToolVisible", SettingStatus.Consumed),
        new("toolbox-parameters", "界面与语言", "工具箱：工具参数", "Config/Toolbox.json · <tool>/Parameters",
            "GenShin_Launcher_Plus.Service.Shell.ToolboxSettingsService.GetInt", SettingStatus.Consumed),
        new("launcher-size", "界面与语言", "外观：启动器窗口大小", "Config/Setting.ini · setup/MainWidth、MainHeight",
            "GenShin_Launcher_Plus.Core.DataModel.MainWidth", SettingStatus.Consumed),

        new("background-source", "背景", "背景：当前背景来源", "Config/Setting.ini · bg_<游戏>/SelectedBgId",
            "GenShin_Launcher_Plus.Core.DataModel.GetSelectedBackgroundId", SettingStatus.Consumed),
        new("background-custom", "背景", "背景：自定义背景文件", "Config/Setting.ini · bg_<游戏>/CustomBgPath",
            "GenShin_Launcher_Plus.Core.DataModel.GetCustomBackground", SettingStatus.Consumed),
        new("background-daily", "背景", "背景：每日随机背景", "Config/Setting.ini · setup/IsLocalDailyImage",
            "GenShin_Launcher_Plus.Core.DataModel.IsLocalDailyImage", SettingStatus.Consumed),
        new("background-video", "背景", "背景：视频播放与音量", "Config/Toolbox.json · background/volume、background/mute",
            "GenShin_Launcher_Plus.Service.Shell.BackgroundPlaybackState.SetVolume", SettingStatus.Consumed),
        new("background-cache", "背景", "背景：缓存占用与清理", "Config/Backgrounds + 工具与界面配置",
            "GenShin_Launcher_Plus.Service.Shell.CacheCleanupService.Clean", SettingStatus.Consumed),

        new("close-behavior", "应用生命周期", "高级设置：关闭按钮行为", "Config/Setting.ini · setup/CloseBehavior",
            "GenShin_Launcher_Plus.Core.DataModel.CloseBehaviorSetting", SettingStatus.Consumed),
        new("tray-icon", "应用生命周期", "高级设置：托盘图标", "Config/Setting.ini · setup/ShowTrayIcon",
            "GenShin_Launcher_Plus.Core.DataModel.ShowTrayIcon", SettingStatus.Consumed),
        new("tray-notification", "应用生命周期", "高级设置：操作通知", "Config/Toolbox.json · tray/show_notification",
            "GenShin_Launcher_Plus.Service.Shell.TrayService.ShowBalloon", SettingStatus.Consumed),
        new("single-instance", "应用生命周期", "启动：单实例与参数转交", "命名管道 <AppId>.ipc",
            "GenShin_Launcher_Plus.Service.Shell.SingleInstanceChannel.TrySendAsync", SettingStatus.Consumed),
        new("hotkeys", "应用生命周期", "高级设置：全局快捷键", "Config/Setting.ini · setup/Hotkey*",
            "GenShin_Launcher_Plus.Core.DataModel.GetHotkey", SettingStatus.Consumed),
        new("gamepad", "应用生命周期", "高级设置：手柄与模拟输入", "Config/Setting.ini · setup/EnableGamepad*",
            "GenShin_Launcher_Plus.Core.DataModel.EnableGamepadSimulateInput", SettingStatus.Consumed),
        new("startup-health", "应用生命周期", "启动：首次运行/权限/磁盘检查", "Config/first-run.json + 启动检查",
            "GenShin_Launcher_Plus.Service.Shell.StartupHealthService.Evaluate", SettingStatus.Consumed),

        new("network-proxy", "下载与文件", "下载设置：代理", "未移植",
            null, SettingStatus.Planned, "上游提供代理设置；本项目沿用系统代理，未单独移植。"),
        new("auto-start", "应用生命周期", "高级设置：开机自启", "未移植",
            null, SettingStatus.Planned, "上游提供开机自启开关；本项目尚未写入自启注册表项。"),
        new("window-effects", "界面与语言", "外观：亚克力/透明效果", "未移植",
            null, SettingStatus.Planned, "上游使用 WinUI 亚克力；本项目 WPF 主题未提供等价效果开关。"),
    };

    public static IEnumerable<SettingMapping> For(string category)
        => All.Where(x => string.Equals(x.Category, category, StringComparison.Ordinal));

    public static IEnumerable<string> Categories
        => All.Select(x => x.Category).Distinct().ToArray();

    public static int ConsumedCount => All.Count(x => x.Status == SettingStatus.Consumed);

    public static int PlannedCount => All.Count(x => x.Status == SettingStatus.Planned);
}
