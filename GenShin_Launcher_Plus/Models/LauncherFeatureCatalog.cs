using System.Collections.Generic;
using System.Linq;

namespace GenShin_Launcher_Plus.Models;

public sealed record LauncherFeature(string Id, string Category, string Title, string Description, string Icon,
    string? Destination = null, string? Games = null, string? Limitation = null)
{
    public bool IsAvailable => Destination != null;
    public string Status => IsAvailable ? "可使用" : "待移植";
    public string ActionText => IsAvailable ? "打开功能 →" : "功能预留";
    public string Detail => Limitation ?? Description;
    public bool AppliesTo(GameBiz biz) => Games == null || Games.Split(',').Contains(biz.Game);
}

/// <summary>Routes exist only for implemented features. Planned cards cannot execute actions.</summary>
public static class LauncherFeatureCatalog
{
    public static IReadOnlyList<LauncherFeature> All { get; } = new LauncherFeature[]
    {
        new("accounts", "游戏管理", "游戏账号", "保存、切换当前区服的游戏账号。", "\uE77B", "accounts"),
        new("install", "游戏管理", "安装与资源", "安装、更新、预下载、校验与修复；更新时复用相同文件。", "\uE896", "home"),
        new("settings", "游戏管理", "游戏设置与语音包", "管理安装目录、窗口分辨率和游戏语音资源。", "\uE713", "game-settings"),
        new("cloud", "游戏管理", "云游戏", "启动已安装的云游戏客户端，或前往官网下载。", "\uE753", "cloud", "genshin,zzz"),
        new("reservation", "游戏管理", "游戏预约", "预约状态与新游戏预下载入口。", "\uE787"),
        new("auth", "游戏管理", "扫码授权登录", "从启动器完成支持游戏的扫码授权。", "\uED14"),
        new("notices", "游戏管理", "游戏内公告", "集中查看游戏内通知，并管理公告窗口显示。", "\uE8F2"),
        new("gacha", "记录与收藏", "抽卡档案", "导入导出 UIGF v4、同步官方记录并查看基础统计。", "\uE8D4", "gacha", "genshin,starrail,zzz"),
        new("time", "记录与收藏", "游戏时长", "查看总时长、今日及近七天统计，导出运行记录。", "\uE823", "time"),
        new("screenshots", "记录与收藏", "游戏截图", "浏览当前游戏截图，打开文件及截图目录。", "\uE8B9", "screenshots"),
        new("gacha-plus", "记录与收藏", "抽卡分析与记录管理", "UP 分析、历史卡池、旧格式导入、Excel 与记录修订。", "\uE9D2", Games: "genshin,starrail,zzz"),
        new("beyond", "记录与收藏", "千星奇域", "专用抽卡同步、服装详情与统计页面。", "\uE734", Games: "genshin", Limitation: "现有抽卡档案可导入导出相关 UIGF 记录；专用页面尚未移植。"),
        new("time-plus", "记录与收藏", "时长日历", "按周、月、年查看趋势与热力图，修正或导入历史时长。", "\uE787"),
        new("community", "战绩与便笺", "米游社 / HoYoLAB 账号", "社区登录、验证与游戏角色管理。", "\uE77B", Limitation: "社区账号接入尚未完成；现有游戏账号切换不受影响。"),
        new("daily", "战绩与便笺", "实时便笺", "查看体力、派遣及每日任务的恢复与完成情况。", "\uE823"),
        new("genshin-battle", "战绩与便笺", "深渊 · 剧诗 · 幽境", "原神各挑战模式的角色阵容、战斗记录与历史表现。", "\uE7C1", Games: "genshin"),
        new("rail-battle", "战绩与便笺", "忘却之庭 · 虚构 · 末日", "星铁挑战战绩、异相仲裁与模拟宇宙记录。", "\uE7C1", Games: "starrail"),
        new("zzz-battle", "战绩与便笺", "式舆防卫战 · 危局强袭", "绝区零挑战表现与阵容记录。", "\uE7C1", Games: "zzz"),
        new("monthly", "战绩与便笺", "旅行札记与月度报告", "查看当前游戏的资源收入与月度回顾。", "\uE9D2", Games: "genshin,starrail,zzz"),
        new("self-query", "战绩与便笺", "资源自助查询", "查询资源获取、消耗记录及分类统计。", "\uE721", Games: "genshin,starrail,zzz"),
        new("capture", "截图与交互", "截图工具与 HDR", "主动截图、HDR 捕获、批量格式转换和多目录管理。", "\uE722"),
        new("overlay", "截图与交互", "游戏浮层", "在游戏运行期间快捷查看工具与状态。", "\uE8A7"),
        new("controller", "截图与交互", "手柄导航", "通过手柄操作启动器和辅助工具。", "\uE7FC"),
        new("hotkeys", "截图与交互", "全局快捷键", "为截图、浮层和常用操作设置快捷键。", "\uE765"),
        new("graphics", "启动与系统", "高级图形与启动选项", "游戏专用图形设置、DX12 与原神 HDR 亮度。", "\uE7F4"),
        new("protocol", "启动与系统", "快捷启动链接", "使用专用链接启动指定游戏与区服。", "\uE71B"),
        new("background-tasks", "启动与系统", "后台任务管理", "独立管理下载任务与运行中的游戏。", "\uE9D9"),
        new("tray", "启动与系统", "托盘与关闭行为", "选择关闭后退出、隐藏至托盘或保持后台运行。", "\uE8A7"),
        new("backup", "启动与系统", "数据备份与迁移", "集中备份账号、抽卡和时长数据，迁移已有数据。", "\uE8B7"),
        new("background-gallery", "启动与系统", "背景收藏与浏览", "浏览、收藏与预览游戏背景，扩展现有背景设置。", "\uE8B9"),
        new("download-settings", "启动与系统", "下载与文件管理", "集中管理下载策略、缓存和安装文件。", "\uE896"),
        new("app-settings", "启动与系统", "启动器设置", "外观、背景、语言、导航显示及本程序更新。", "\uE713", "app-settings")
    };

    public static IEnumerable<LauncherFeature> For(GameBiz biz, string area) => All
        .Where(x => x.AppliesTo(biz))
        .Where(x => x.Id != "cloud" || biz.Value is "genshin_cn" or "genshin_global" or "zzz_cn")
        .Where(x => area != "records" || x.Category == "战绩与便笺");
}
