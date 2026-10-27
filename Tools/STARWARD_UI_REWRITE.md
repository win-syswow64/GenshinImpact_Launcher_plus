# Starward 风格 UI 重写

2026-10-03。本轮替换现有 HoYoPlay 玻璃样式，参照仓库内 Starward 的 `Features/ViewHost/MainView.xaml`、`Features/GameLauncher/GameLauncherPage.xaml` 和游戏设置页面，使用项目现有 WPF 框架实现。

## 界面变化

- 删除 `Themes/HoyoPlayTheme.xaml`，应用改用全新 `Themes/StarwardTheme.xaml`。全局按钮、输入框、下拉菜单、开关、导航、列表、滚动条和卡片统一重写，提供键盘焦点状态。
- 应用外壳重排：48 像素标题栏、顶部游戏切换标签、默认 56 像素图标导航，可展开为 224 像素文字导航；程序设置固定在导航底部。
- 主页重排：背景作为主要视觉，游戏身份和资讯在左下，时长、账号选择、启动与游戏设置在右下。移除原有悬停展开的快捷栏、胶囊外形及主按钮光晕，快捷操作直接可见。
- 改用中性色面板、4–8 像素圆角和 Fluent 文字层级；默认强调色改为浅蓝。已保存的强调色偏好仍生效，新默认色也可在外观设置中选择。
- 游戏设置去掉旧渐变背景，统一页签、开关和输入控件；抽卡表格和工具卡片使用新面板样式。没有待移植功能时不再显示对应提醒。
- 安装进度集中到全局任务栏，保留暂停、停止和任务详情入口，避免主页重复展示同一任务卡片。

现有命令、账号确认流程、按游戏保存的启动参数、抽卡筛选和背景加载逻辑继续使用；主页缺少已保存账号时显示选择提示。

## 验证

- Release 编译 0 警告、0 错误。
- 691 项回归检查通过：`artifacts/verify/starward-redesign-build.log`。
- 115 项 WPF 运行时检查通过：`artifacts/verify/starward-redesign-final-runtime/runtime-ui.json`。覆盖 980 与 1280 像素宽的主要页面及绑定错误检查。
- 16 项外部 Windows UI Automation 检查通过：`artifacts/verify/starward-redesign-final-desktop/desktop-interaction.json`。新增检查紧凑/展开导航及 980×620 最小窗口；同时检查账号选择、分辨率输入、保存/重开、游戏切换和页面导航。

控件驱动见 `Tools/Debug-DesktopInteraction.ps1`。宿主使用真实 MainWindow，在独立目录运行；外部账号选择使用无凭据的虚构账号，不执行真实账号恢复。

系统桌面当前锁屏，截图来自真实 WPF 窗口的渲染，不代表人工鼠标实测，也不包含真实游戏启动或在线登录验证。

## 预览

最终截图位于 `artifacts/verify/starward-redesign-final-desktop/`：

- `home-before.png`：1280×800 主页。
- `home-expanded.png`：展开导航。
- `home-minimum.png`：980×620 最小窗口。
- `startup-saved.png`：启动参数保存区域。
- `library.png`：抽卡档案。
- `tools.png`：功能与工具。

更新的 Windows x64 自包含测试包保留日志与关闭启动器版本检查的测试标记，包含 .NET/Windows Desktop Runtime 及微软签名的 WebView2 离线安装器。打包目录不包含用户配置、账号档案或日志。
