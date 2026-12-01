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
        new("cloud", "游戏管理", "云游戏", "启动已安装的云游戏客户端，或前往官网下载。", "\uE753", "cloud"),
        new("cloud-gacha", "游戏管理", "云游戏抽卡记录", "在官方云游戏页面登录后导入当前区服的抽卡记录；授权信息仅保留在本次会话。", "\uE8D4", "cloud-gacha"),
        new("reservation", "游戏管理", "游戏预约", "查看官方预约状态、打开预约入口并设置上线提醒。", "\uE787", "reservation"),
        new("auth", "游戏管理", "扫码授权登录", "从官方页面完成扫码授权，或手动输入 stoken 与 cookie。", "\uED14", "auth"),
        new("notices", "游戏管理", "游戏内公告", "集中查看官方公告、活动与资讯，管理已读与首页资讯显示。", "\uE8F2", "notices"),
        new("gacha", "记录与收藏", "抽卡档案", "导入导出 UIGF v4、同步官方记录并查看基础统计。", "\uE8D4", "gacha"),
        new("time", "记录与收藏", "游戏时长", "查看总时长、今日及近七天统计，导出运行记录。", "\uE823", "time"),
        new("screenshots", "记录与收藏", "游戏截图", "浏览当前游戏截图，打开文件及截图目录。", "\uE8B9", "screenshots"),
        new("gacha-plus", "记录与收藏", "抽卡分析与记录管理", "UP 分析、历史卡池、旧格式导入、Excel 与记录修订。", "\uE9D2", "gacha-plus"),
        new("beyond", "记录与收藏", "千星奇域", "专用抽卡同步、服装详情与统计页面。", "\uE734", "beyond"),
        new("time-plus", "记录与收藏", "时长日历", "按周、月、年查看趋势与热力图，修正或导入历史时长。", "\uE787", "time-plus"),
        new("community", "战绩与便笺", "米游社 / HoYoLAB 账号", "社区登录、验证与游戏角色管理；凭据按区域隔离并使用系统保护。", "\uE77B", "community"),
        new("daily", "战绩与便笺", "实时便笺", "查看体力、派遣及每日任务的恢复与完成情况。", "\uE823", "daily"),
        new("genshin-battle", "战绩与便笺", "深境螺旋 · 剧诗 · 幽境", "原神三个独立挑战页面，支持期次、阵容与成绩缓存。", "\uE7C1", "records-genshin", "genshin"),
        new("rail-battle", "战绩与便笺", "忘却之庭 · 虚构 · 末日", "星铁挑战、异相仲裁与模拟宇宙数据。", "\uE7C1", "records-starrail", "starrail"),
        new("zzz-battle", "战绩与便笺", "式舆防卫战 · 危局强袭", "绝区零两个挑战页面及独立历史期次。", "\uE7C1", "records-zzz", "zzz"),
        new("monthly", "战绩与便笺", "旅行札记与月度报告", "按游戏展示旅行札记、开拓月历或绳网月报。", "\uE9D2", "records-monthly"),
        new("self-query", "战绩与便笺", "资源自助查询", "使用官方授权链接分页查询资源获取、消耗和分类统计。", "\uE721", "self-query"),
        new("capture", "截图与交互", "截图工具与 HDR", "主动截图、HDR 捕获、批量格式转换和多目录管理。", "\uE722", "capture"),
        new("overlay", "截图与交互", "游戏浮层", "不抢占游戏焦点的浮层，可立即截图或回到启动器。", "\uE8A7", "overlay"),
        new("controller", "截图与交互", "手柄导航", "用手柄操作启动器，并按需向运行中的游戏发送模拟输入。", "\uE7FC", "controller"),
        new("hotkeys", "截图与交互", "全局快捷键", "为截图、浮层和常用操作设置系统级快捷键，冲突可提示与释放。", "\uE765", "hotkeys"),
        new("graphics", "启动与系统", "高级图形与启动选项", "游戏专用图形设置、DX12 与原神 HDR 亮度。", "\uE7F4", "graphics"),
        new("protocol", "启动与系统", "快捷启动链接", "注册并使用启动器专用链接启动指定游戏与区服。", "\uE71B", "protocol"),
        new("background-tasks", "启动与系统", "后台任务管理", "独立管理下载任务与运行中的游戏。", "\uE9D9", "background-tasks"),
        new("tray", "启动与系统", "托盘与关闭行为", "选择关闭后退出、隐藏至托盘或最小化，并与任务生命周期一致。", "\uE8A7", "tray"),
        new("backup", "启动与系统", "数据备份与迁移", "迁移用户数据目录，并保留可回退的原目录与记录。", "\uE8B7", "backup"),
        new("background-gallery", "启动与系统", "背景收藏与浏览", "独立浏览、预览并应用游戏背景，包含颜色与视频控制。", "\uE8B9", "background-gallery"),
        new("download-settings", "启动与系统", "下载与文件管理", "查看缓存占用并分类清理，不触碰用户数据。", "\uE896", "download-settings"),
        new("toolbox", "启动与系统", "工具与界面配置", "显示或隐藏功能入口，并配置工具有效参数与设置映射。", "\uE71D", "toolbox"),
        new("update", "启动与系统", "更新与发行", "检查并安装本程序更新，查看安装类型、平台矩阵与最终核销结果。", "\uE777", "update"),
        new("feedback", "启动与系统", "日志与反馈", "在本地脱敏并预览日志包，由你决定是否导出；不会自动上传。", "\uE9D9", "feedback"),
        new("app-settings", "启动与系统", "启动器设置", "外观、背景、语言、导航显示及本程序更新。", "\uE713", "app-settings")
    };

    public static IEnumerable<LauncherFeature> For(GameBiz biz, string area)
    {
        var cloud = GameProfiles.FindChannel(biz.Value)?.Cloud;
        var profile = GameProfiles.FindById(biz.Game);
        return All.Where(x => x.AppliesTo(biz))
            .Where(x => x.Id switch
            {
                "cloud" or "cloud-gacha" => cloud != null,
                "gacha" or "gacha-plus" => profile?.Gacha != null,
                "daily" or "self-query" => profile?.Community != null,
                "monthly" => profile?.Community?.Pages.Any(page => page.IsMonthly) == true,
                "beyond" => profile?.SupportsBeyond == true,
                _ => true,
            })
            .Where(x => area != "records" || x.Category == "战绩与便笺");
    }
}
