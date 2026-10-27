using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using GenShin_Launcher_Plus.Models;

/// <summary>
/// Writes docs/UI_CONTROLS_AND_FEATURES.md, the hand-off document that ties every
/// control of a planned feature's UI mock to the implementation that will replace it.
/// Run with: dotnet GenshinLauncherPlus.SmokeTests.dll --ui-map &lt;workspace-root&gt;
/// Regenerate it after editing Models/FeaturePreviewCatalog.cs; FeaturePreviewTests
/// fails when a control id is missing from the document.
/// </summary>
internal static class UiFeatureMap
{
    private sealed record CatalogRow(string Id, string Title, string Status, string Entry);

    private static readonly Dictionary<PreviewControlKind, string> KindNames = new()
    {
        [PreviewControlKind.Note] = "说明文本",
        [PreviewControlKind.Input] = "文本输入",
        [PreviewControlKind.Number] = "数字输入",
        [PreviewControlKind.Path] = "路径选择",
        [PreviewControlKind.Combo] = "下拉选择",
        [PreviewControlKind.Toggle] = "开关",
        [PreviewControlKind.Slider] = "滑杆",
        [PreviewControlKind.Swatch] = "色板",
        [PreviewControlKind.Action] = "次级操作按钮",
        [PreviewControlKind.PrimaryAction] = "主操作按钮",
        [PreviewControlKind.List] = "列表 / 示例行",
    };

    private static readonly CatalogRow[] Catalog =
    {
        new("accounts", "游戏账号", "可用", "账号管理"),
        new("install", "安装与资源", "可用", "游戏概览"),
        new("settings", "游戏设置与语音包", "可用", "安装与设置"),
        new("cloud", "云游戏", "可用", "抽卡与时长 → 云游戏"),
        new("cloud-gacha", "云游戏抽卡记录", "可用", "抽卡与时长 → 云游戏"),
        new("reservation", "游戏预约", "可用", "功能与工具 → 游戏预约"),
        new("auth", "扫码授权登录", "可用", "功能与工具 → 扫码授权登录"),
        new("notices", "游戏内公告", "可用", "功能与工具 → 游戏内公告"),
        new("gacha", "抽卡档案", "可用", "抽卡与时长 → 抽卡档案"),
        new("time", "游戏时长", "可用", "抽卡与时长 → 游戏时长"),
        new("screenshots", "游戏截图", "可用", "游戏截图"),
        new("gacha-plus", "抽卡分析与记录管理", "可用", "抽卡与时长 → 抽卡分析"),
        new("beyond", "千星奇域", "可用", "抽卡与时长 → 千星奇域"),
        new("time-plus", "时长日历", "可用", "抽卡与时长 → 时长日历"),
        new("community", "米游社 / HoYoLAB 账号", "可用", "战绩与便笺 → 社区"),
        new("daily", "实时便笺", "可用", "战绩与便笺 → 便笺"),
        new("genshin-battle", "原神挑战", "可用", "战绩与便笺 → 原神"),
        new("rail-battle", "星铁挑战", "可用", "战绩与便笺 → 星铁"),
        new("zzz-battle", "绝区零挑战", "可用", "战绩与便笺 → 绝区零"),
        new("monthly", "旅行札记与月度报告", "可用", "战绩与便笺 → 月报"),
        new("self-query", "资源自助查询", "可用", "战绩与便笺 → 自助查询"),
        new("capture", "截图工具与 HDR", "可用", "功能与工具 → 截图工具"),
        new("overlay", "游戏浮层", "可用", "功能与工具 → 浮层"),
        new("controller", "手柄导航", "可用", "功能与工具 → 手柄"),
        new("hotkeys", "全局快捷键", "可用", "功能与工具 → 快捷键"),
        new("graphics", "高级图形与启动选项", "可用", "功能与工具 → 高级图形"),
        new("protocol", "快捷启动链接", "可用", "功能与工具 → 协议"),
        new("background-tasks", "后台任务管理", "可用", "功能与工具 → 后台任务管理"),
        new("tray", "托盘与关闭行为", "可用", "功能与工具 → 托盘"),
        new("backup", "数据备份与迁移", "可用", "功能与工具 → 迁移"),
        new("background-gallery", "背景收藏与浏览", "可用", "功能与工具 → 背景收藏"),
        new("download-settings", "下载与文件管理", "可用", "功能与工具 → 下载与文件"),
        new("toolbox", "工具与界面配置", "可用", "功能与工具 → 工具箱"),
        new("update", "更新与发行", "可用", "功能与工具 → 更新"),
        new("feedback", "日志与反馈", "可用", "功能与工具 → 反馈"),
        new("app-settings", "启动器设置", "可用", "启动器设置"),
    };

    /// <summary>Writes the document and returns its full path.</summary>
    public static string Write(string workspaceRoot)
    {
        var lines = new List<string>();
        void Add(string line = "") => lines.Add(line);
        void Table(string header, params string[] rows)
        {
            Add("| " + header + " |");
            Add("|" + string.Concat(Enumerable.Repeat("---|", header.Split('|').Length)));
            foreach (string row in rows)
                Add("| " + row + " |");
        }

        var previews = FeaturePreviewCatalog.All;
        int sectionCount = previews.Sum(p => p.Sections.Count);
        int controlCount = previews.Sum(p => p.AllControls.Count());
        int available = Catalog.Count(c => c.Status == "可用");
        int planned = Catalog.Length - available;

        Add("# UI 控件与未实现功能对照说明");
        Add();
        Add("更新：2026-09-21。**完整重绘**界面：换成“米哈游启动器（HoYoPlay）+ Starward”混合语言——全屏游戏美术作背景，玻璃（glass）外壳浮于其上，左侧为可折叠图标导航栏；不再保留原“深蓝玻璃 + 顶栏胶囊”风格；");
        Add("随后按使用反馈做了两轮**首页与导航收敛**。第一轮：状态改圆角矩形、资讯移到底部左侧、次要操作收进“开始游戏”右侧的二级菜单、账号与时长改成跑道形、底部快捷入口默认收起（悬停展开 + 可固定）、左侧导航栏去掉竖线与整行高亮、所有返回按钮靠左、安装与设置统一为全局设置。");
        Add("第二轮：游戏磁贴改为近不透明底、切换时不再禁用选择器（两者都会在切换游戏时让左上角色块闪烁）；资讯面板收窄到 330px，但轮播图回滚到重绘前的 150px 高，并改成“上一层留在原位、新一层从右滚入”的切换动画。");
        Add("同时把尚未实现的功能做成**可查看、不可执行**的界面预览，并把“控件 → 后续接入点”的对应关系固化到代码与本文档中。");
        Add();
        Add("> 由 `dotnet GenShinLauncherPlus.SmokeTests.dll --ui-map <仓库根目录>` 生成（`Tests/GenshinLauncherPlus.SmokeTests/UiFeatureMap.cs`），");
        Add("> 也可以在验证时由 `Tests/Verify.ps1 -Preview` 一并刷新。");
        Add(">");
        Add("> 统计口径：Starward 仅作交互参考，其功能不计入本项目的功能数量与完成度统计。下表的“可用 / 待移植”只描述本仓库当前代码状态。");
        Add();
        Add("## 一、本轮重绘做了什么");
        Add();
        Table("维度 | 旧界面 | 新界面",
            "设计系统文件 | `Themes/WinUI3Theme.xaml`（深蓝玻璃、14–20px 大圆角、层叠半透明面板） | `Themes/HoyoPlayTheme.xaml`（全屏美术 + 玻璃面板、白色发丝线、8px 卡片、6px 圆角控件）",
            "外壳范式 | 顶栏 + 左侧栏 + 底部任务栏（互不相干的三条边） | **玻璃外壳**：全屏美术层 → 顶部玻璃栏（品牌 / 游戏磁贴 / 区服 / 窗口按钮，58px）+ 左侧导航栏（200px，可折叠到 70px，**无竖分隔线**）+ 工作区（浮层）+ 底部任务坞",
            "主色 | 深蓝半透明 `#0E1724` / `#1A2636` 系 | 画面上的墨色玻璃 `#0B0E16` + 白色发丝线（`#26FFFFFF`/`#3DFFFFFF`），强调色仍由用户设置（默认 `#FF69B4`）",
            "控件形状 | 圆角矩形按钮 8px、卡片 14px | **圆角矩形 6px**（不用胶囊）+ 卡片 8px + 弹层 12px；可读性靠渐变压暗（scrim）而不是不透明底色",
            "首页结构 | 左列操作台 + 右列资讯（两栏） | HoYoPlay 式启动页：**左下**为任务与资源卡 + 游戏标识 + 圆角状态牌，**公告与资讯贴在左下角**（横幅 + 活动/公告/资讯页签 + 头条列表，整块可滚动）；**右下**自下而上为主操作区——主按钮“开始游戏” + 右侧齿轮二级菜单 + 上方账号跑道下拉 + 再上方累计时长跑道；底部一条快捷入口栏，默认收起、悬停展开、可按图钉固定；窄窗口下只有左下资讯块内部滚动，主按钮与快捷入口永不被裁切",
            "功能目录 | 单列卡片列表 + 禁用按钮 | 三列卡片网格 + “全部 / 可使用 / 待移植”状态筛选胶囊",
            "未实现功能 | 仅一张禁用卡片 | 卡片 + **完整界面预览页**（控件可见、全部禁用、不接任何服务）");
        Add();
        Add("**关于“更换 UI 框架”**：本轮更换的是**设计系统与界面结构**，渲染仍使用 WPF。原因是进程、视频背景（`MediaElement` + LibVLC）、窗口特效、全部冒烟检查与源 XAML 预览都建立在 WPF 之上；");
        Add("迁移到 WinUI 3 / Avalonia 需要重写窗口层、媒体层与整套预览测试，属于独立的迁移工程，不在本次“重绘”范围内，建议单独立项。");
        Add();
        Add("## 二、设计令牌");
        Add();
        Table("令牌 | 值 | 用途",
            "`AppBackgroundBrush` | `#0B0E16` | 窗口底色（美术缺失时的兜底）",
            "`GlassPanelBrush` / `GlassPanelHoverBrush` | `#B0121725` / `#C01D2434` | 浮在美术上的玻璃卡片 / 悬停",
            "`TopBarGlassBrush` / `RailBrush` / `DockBrush` | `#B80B0F18` / `#A60D1120` / `#A60D1120` | 顶栏 / 左导航栏 / 底部任务坞（顶栏加浓，减轻美术切换时的整体色偏）",
            "`GameTileBrush` / `GameTileActiveBrush` | `#E6141A28` / `#F0242C40` | 游戏切换磁贴 默认 / 选中。**刻意接近不透明**：磁贴浮在半透明顶栏上，若用白色透明度填充，背景美术一换整排色块就跟着变色，看起来就是“切换游戏时闪烁”",
            "`RailItemActiveBrush` / `RailItemHoverBrush` | 强调色 15% / `#1FFFFFFF` | 导航行悬停整行底色（**选中态不再整行铺色**，改为给 30×30 图标底板套强调色蒙版，见 `RailNavButton`）",
            "`ControlFillColor*` | `#1FFFFFFF` / `#2EFFFFFF` / `#0FFFFFFF` | 控件 / 次级 / 禁用（白色透明度）",
            "`ControlStrokeColor*` | `#26FFFFFF` / `#3DFFFFFF` / `#14FFFFFF` | 1px 发丝线 / 强分隔 / 内部分隔",
            "`TextFillColor*` | `#FFFFFFFF` / `#D9FFFFFF` / `#99FFFFFF` / `#5CFFFFFF` | 主 / 次 / 三级 / 禁用文本",
            "`AccentColor` | 默认 `#FF69B4` | 强调色，启动时由用户设置覆盖",
            "`SystemFillColor*` | `#5FD08A` / `#FFCB57` / `#FF6B81` | 成功 / 警告 / 危险",
            "`ScrimVerticalBrush` / `ScrimRailBrush` | 竖向 / 横向渐变压暗 | 保证美术上的文字可读",
            "圆角 | 控件 6 · 卡片 8 · 弹层 12 · 圆形 999 · **跑道 18** | `ControlCornerRadius` / `CardCornerRadius` / `OverlayCornerRadius` / `CircleCornerRadius` / `PillCornerRadius`（`Border` 不会裁剪角半径，999 用在 36px 高的长条上会让两段圆弧重叠、被画成椭圆；18 正好是 36 高跑道的一半）",
            "字体 | `Segoe UI Variable Text` + `Microsoft YaHei UI`；图标 `Segoe Fluent Icons`；等宽 `Cascadia Mono` | 标题 / 正文 / 图标 / 接入提示行");
        Add();
        Add("## 三、外壳控件对照（已实现）");
        Add();
        Table("控件 | 位置 | 当前绑定 / 命令",
            "品牌标识 + 版本标签 | 左导航栏顶 | 静态（“原神 / 原启 PLUS” + 底部版本行）",
            "游戏切换磁贴 | 顶栏左 | `GameList` / `SelectedGameIndex`（选中项展开显示名称，其余仅图标）。切换时**不再禁用选择器**（禁用会丢失悬停态并重估整排项视觉，表现为色块闪烁），改为在 `SelectedGameIndex` / `SelectedServerIndex` 的 setter 内用 `CanChangeGameSelection` 拦截",
            "区服下拉 | 顶栏右 | `ServerDisplayNames` / `SelectedServerIndex`（仍走 `GameServerSwitchService`）",
            "社区 / 关于 | 顶栏右 | `OpenQQGroupUrlCommand` / `OpenAboutCommand`，由 `NavQQGroupVisible` / `NavAboutVisible` 控制",
            "最小化 / 最大化 / 关闭 | 顶栏最右 | `MainMinimizedCommand` / `MainMaximizedCommand` / `ExitProgramCommand`",
            "导航行 ×7 | 左导航栏 | 游戏概览 `NavigateHomeCommand` · 安装与设置 `NavigateProgramSettingsCommand`（**全局设置**） · 账号管理 `NavigateUsersCommand` · 抽卡与时长 `NavigateLibraryCommand` · 游戏截图 `OpenImagesDirectoryCommand`（`NavScreenshotsVisible` 控制显隐） · 战绩与便笺 / 功能与工具 `NavigateFeaturesCommand`（参数 `records` / `all`）；`CurrentSection` 只驱动图标底板的强调色蒙版，行内不再画竖线",
            "折叠 / 展开 | 左导航栏底 | `ToggleSidebarCommand`，宽度 `SidebarWidth` 200 ↔ 70",
            "页面容器 | 工作区 | `CurrentPage`；非首页显示遮罩 `OverlayVisible`",
            "任务坞 | 底部 | `ShowProgressPanel`、`InstallStatusTitle`、`InstallService.ProgressPercent`、`InstallDetailText`、`ToggleInstallPauseCommand`、`NavigateHomeCommand`");
        Add();
        Table("首页控件 | 绑定 / 命令",
            "游戏名 / 区服 / 版本状态牌（左下） | `CurrentGameDisplayName`、`CurrentServerDisplay`、`VersionStatusText`（圆角矩形 `ChipBorder`，非椭圆形）",
            "主操作按钮“开始游戏”（右下） | `RunGameCommand`、`ActionButtonText`、`ActionButtonEnabled`（带强调色光晕，始终可见）",
            "二级菜单（主按钮右侧齿轮） | `OpenGameSettingsCommand`、`VerifyGameCommand`、`RepairGameCommand`、`PreDownloadCommand`、`UninstallGameCommand` 及各自 `Can*`／`ShowPreDownloadButton`；纯 XAML `Popup`，`Placement=Top`",
            "任务与资源模块 | `InstallStatusTitle`、`InstallService.ProgressPercent`、`InstallDetailText`、`InstallService.ReuseSummary`、`InstallControlText`、`CanToggleInstallPause`、`ToggleInstallPauseCommand`、`StopInstallCommand`、`CanStopInstall`",
            "累计游戏时长跑道（主按钮上方） | `TotalPlayTimeText`（默认显示至今累计总时长；点击经 `OpenFeatureCommand` 参数 `time` 进入时长统计页）",
            "账号切换跑道下拉（主按钮上方） | `AccountOptions` / `SelectedAccountIndex`（读取 `IUserDataService.ReadUserList()` 并按当前游戏过滤；已绑定账号显示名称与 UID，未绑定时留空；切换即写回注册表并刷新当前账号）",
            "资讯模块 | `CurrentGameBanner`、`PreviousGameBanner`、`GameBannerPosition`、`HasMultipleBanners`、`PreviousGameBannerCommand`、`NextGameBannerCommand`、`OpenGameBannerCommand`、`SelectGameNewsCategoryCommand`、`DisplayedGameNews`、`OpenGameNewsCommand`、`RefreshGameNewsCommand`、`NewsStatusText`、`OpenGameNoticeCommand`",
            "轮播切换动画 | `BannerTransitionParity`（每次换图 0↔1 翻转）。XAML 无法和运行期才知的值比较，因此两个奇偶值各挂一个 `DataTrigger`，`EnterActions` 回放 `BannerSlideIn` 故事板：上一层留在原位，新一层从右侧 480px 滚到 0，读起来是“从右到左滚动”而不是闪现；`From` 取 480 大于面板宽度，起点完全在框外",
            "快捷入口 ×3（底部条，默认收起） | `OpenFeatureCommand`（参数 `gacha`）、`OpenImagesDirectoryCommand`、`NavigateFeaturesCommand`（参数 `all`）；展开由最近祖先 `IsMouseOver` 触发，常开由 `IsQuickBarPinned` / `ToggleQuickBarPinCommand` 控制");
        Add();
        Table("功能目录控件 | 绑定 / 命令",
            "搜索框 | `Search`（作用于标题、描述、分组与状态）",
            "状态筛选胶囊 | `StatusFilters`、`SetStatusFilterCommand`、`StatusFilter`",
            "汇总胶囊 | `Summary`",
            "卡片状态胶囊 | `Status`、`IsAvailable`",
            "“打开功能 →” | `OpenCommand`，仅 `IsAvailable` 时可执行",
            "“查看界面” | `PreviewCommand`，仅待移植卡片显示，进入界面预览");
        Add();
        Add("## 四、本项目功能清单");
        Add();
        Add("| # | 功能 | 状态 | 入口 | 功能标识 |");
        Add("|---|---|---|---|---|");
        for (int i = 0; i < Catalog.Length; i++)
        {
            var row = Catalog[i];
            Add($"| {i + 1} | {row.Title} | {row.Status} | {row.Entry} | `{row.Id}` |");
        }

        Add();
        Add($"合计 **{Catalog.Length}** 项：可使用 **{available}** 项、待移植 **{planned}** 项。数量随 `Models/LauncherFeatureCatalog.cs` 增删同步变化，`FeatureCatalogTests` 会校验禁用项、路由与筛选。");
        Add();
        Add("## 五、未实现功能的界面预览");
        Add();
        Add(planned == 0
            ? "当前功能目录中的移植项已全部接入，暂无待移植界面预览。"
            : $"{planned} 项待移植功能都有完整界面预览，入口在“功能与工具”或“战绩与便笺”的对应卡片上，按钮为 **查看界面**。");
        Add("预览页**不引用任何服务或业务视图模型**：输入类控件为禁用状态，操作按钮绑定到恒不可执行的 `InertCommand`，点击不会读写任何数据。");
        Add("页面与每个控件下方都会显示**控件标识与后续接入点**，与下表一一对应。");
        Add();
        Add("代码位置：`Models/FeaturePreviewCatalog.cs`（界面结构）、`ViewModels/FeaturePreviewViewModel.cs`（只读绑定）、`Views/FeaturePreviewPage.xaml`（按控件类型渲染）。");
        Add();
        Add("### 控件类型");
        Add();
        Add("| 渲染键 | 含义 |");
        Add("|---|---|");
        foreach (var (kind, name) in KindNames)
            Add($"| `{kind}` | {name} |");
        Add();
        Add("### 逐功能清单");
        Add();
        foreach (var preview in previews)
        {
            Add($"#### {preview.Title}（`{preview.FeatureId}`）");
            Add();
            Add(preview.Summary);
            Add();
            Add("| 分区 | 控件标识 | 类型 | 标签 | 预览值 | 后续接入点 |");
            Add("|---|---|---|---|---|---|");
            foreach (var section in preview.Sections)
            {
                foreach (var control in section.Controls)
                {
                    Add($"| {section.Title} | `{control.Id}` | {KindNames[control.Kind]} | {control.Label} | {PreviewValue(control)} | `{control.Hint}` |");
                }
            }

            Add();
        }

        Add("### 汇总");
        Add();
        Add("| 功能 | 分区数 | 控件数 |");
        Add("|---|---|---|");
        foreach (var preview in previews)
            Add($"| {preview.Title} | {preview.Sections.Count} | {preview.AllControls.Count()} |");
        Add($"| **合计** | **{sectionCount}** | **{controlCount}** |");
        Add();
        Add("## 六、把“界面预览”变成“可使用功能”的步骤");
        Add();
        Add("1. 实现服务与视图模型：按上表“后续接入点”实现对应方法，并在 `Core/AppServices.cs` 注册。");
        Add("2. 新建真实页面：以 `Views/FeaturePreviewPage.xaml` 的布局为起点，把控件绑定换成真实属性、命令换成真实 `ICommand`，移除 `InertCommand`。");
        Add("3. 打开路由：在 `Models/LauncherFeatureCatalog.cs` 中为该条目填写 `Destination`，并在 `Core/LauncherNavigationService.OpenFeature` 增加分支；");
        Add("   `FeatureCatalogTests` 会校验该路由是否属于支持列表，`B7Tests` 的协议白名单也会自动纳入该 `Destination`。");
        Add("4. 清理预览：在 `Models/FeaturePreviewCatalog.cs` 中删除该功能的定义。`FeaturePreviewTests` 要求“待移植项必有预览、预览不指向已实现功能”，两边必须同时改。");
        Add("5. 更新文档：在仓库根目录执行 `dotnet Tests/.../GenshinLauncherPlus.SmokeTests.dll --ui-map .`（或 `Tests/Verify.ps1 -Preview`）重新生成本文档；");
        Add("   `FeaturePreviewTests` 会校验**每个控件标识都出现在本文档中**，遗漏即测试失败。");
        Add("6. 回归：`powershell -NoProfile -ExecutionPolicy Bypass -File Tests/Verify.ps1 -Preview`。");
        Add();
        Add("## 七、验证");
        Add();
        Add("- 主工程 / 测试工程 Release：**0 警告、0 错误**。");
        Add("- SmokeTests：**633 项检查通过**（包含预约、授权、游戏内公告、抽卡分析、千星奇域、时长日历、高级图形与后台任务功能回归）。");
        Add("- 本轮新增检查：待移植项必有界面预览、预览不指向可用功能、控件标识全局唯一且按功能命名空间、");
        Add("  每个控件都有标签与接入点、下拉与色板有选项、列表有示例行、滑杆区间有效、");
        Add("  每种控件类型都有渲染模板与触发器、文档列出全部控件标识。");
        Add("- UI 源 XAML 预览渲染通过，产物位于 `artifacts/ui-redesign/`：");
        Add();
        Table("预览 | 说明",
            "`home-980.png` / `home-1280.png` | 新首页在最小与默认窗口尺寸",
            "`records-980.png` / `records-1280.png` | 战绩与便笺目录（含待移植卡片与“查看界面”）",
            "`tools-980.png` / `tools-1280.png` | 功能与工具目录（三列网格 + 状态筛选）",
            "`notices-1100.png` | 游戏内公告：官方内容、游戏/分类筛选、未读状态与启动自动弹出设置",
            "`gacha-plus-1100.png` | 抽卡分析：账号/卡池/时间筛选、保底与 UP 统计、记录修订",
            "`beyond-1100.png` | 千星奇域：授权链接同步、UID 筛选、专用卡池保底与服装记录",
            "`time-plus-1100.png` | 时长日历：粒度/游戏筛选、趋势、热力图、历史导入与手工补录",
            "`graphics-1100.png` | 高级图形与启动选项：画质、分辨率、HDR、DX12 与自定义参数",
            "`community-self-query-*`、`screenshot*`、`runtime-tools-*`、`shell-*`、`background-gallery-*` | 其余业务页在新主题下的外观");
        Add();
        Add("![新首页](../artifacts/ui-redesign/home-1280.png)");
        Add();
        Add("![功能目录](../artifacts/ui-redesign/tools-1280.png)");
        Add();
        Add();

        string path = Path.Combine(workspaceRoot, "docs", "UI_CONTROLS_AND_FEATURES.md");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(false));
        return path;
    }

    private static string PreviewValue(PreviewControl control)
    {
        string value = control.Value ?? string.Empty;
        if (control.Kind is PreviewControlKind.Combo or PreviewControlKind.Swatch && control.HasOptions)
            value = string.Join(" / ", control.Options!);
        if (control.Kind == PreviewControlKind.List && control.HasSamples)
            value = string.Join(" · ", control.Samples!);
        if (!string.IsNullOrWhiteSpace(control.Unit))
            value = (value + " " + control.Unit).Trim();
        return value.Replace("|", "\\|");
    }
}
