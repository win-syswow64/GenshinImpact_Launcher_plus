# WPF UI 界面迁移

全应用使用 **WPF UI 4.3.0** 控件框架与统一的 Fluent 深色设计，覆盖主窗口、全部业务页面、设置分类和独立弹窗。业务仍使用现有 WPF / MVVM 架构，运行时不依赖工作区中的 Starward 项目。

## 视觉与交互

- 使用 `FluentWindow`、原生标题栏、Fluent 按钮、图标、开关、提示条及标准输入控件。
- 唯一运行时主题入口为 `Themes/FluentTheme.xaml`，直接加载 WPF UI 资源，不再合并旧主题。公共资源统一表面、字体、圆角、页面边距、导航、分段按钮、列表、标签页、表格、滑块与强调色。
- 导航默认展开为 212px，可收起为 72px；侧栏与主视觉分层，页面主操作集中于右下启动卡。
- 首页重新编排游戏标题、版本、时长、账号、官方资讯及主操作，支持 980×620 和 1280×800。
- 更新面板提供版本信息、更新说明、原生开关、下载进度和成功 / 错误状态；继续调用上一轮的可取消、可重试与回滚更新流程。
- 首页背景与资讯回退图来自米哈游官方资源；继续支持游戏对应的在线背景、视频和用户自定义背景。
- 按钮和设置开关使用原生 WPF UI 控件；输入框、下拉框、滚动与进度沿用框架模板。列表选择、开关、滑块、统计柱状图及热力图随用户强调色更新。
- 程序设置、截图工具、快捷键和系统工具使用统一的圆角卡片；账号、语言、社区凭据、确认消息和游戏设置弹窗采用同一套深色表面。
- 公告窗口使用 `FluentWindow` 和标题栏；游戏浮层、手柄提示保留无焦点窗口行为并统一视觉。抽卡统计、物品汇总和设置浮出面板共享深色卡片资源，稀有度颜色保留其含义。
- 图片缩略图使用实际圆角裁剪；在线背景缩略图尚未加载时显示图像占位符。截图工具的较长开关说明移入提示，避免小窗口下截断。

`NavigationActionItem` 沿用 WPF UI 导航项的视觉模板，将其适配到现有命令路由，并提供 UI Automation Invoke 支持。`RoundedClipBorder` 随控件尺寸更新图片圆角裁剪。

## 运行与验证

2026-10-27：Release 构建零警告、零错误；808 项回归检查通过；在独立配置目录运行的 206 项编译界面与交互检查全部通过，包括导航命令、截图入口、账号编辑与切换、更新、全部设置分类、独立弹窗，以及滑块轨道命令和拖动。源 XAML 预览也已通过。

```powershell
dotnet restore GenShin_Launcher_Plus/GenShin_Launcher_Plus.csproj
dotnet build GenShin_Launcher_Plus/GenShin_Launcher_Plus.csproj -c Release
```

完整回归与源 XAML 渲染：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File Tests/Verify.ps1 -Preview
```

仅渲染本轮界面：

```powershell
dotnet Tests/GenshinLauncherPlus.SmokeTests/bin/Release/net8.0-windows/GenshinLauncherPlus.SmokeTests.dll --fluent-preview (Get-Location).Path
```

首页与更新预览位于 `artifacts/fluent-ui/`，业务页预览位于 `artifacts/ui-redesign/`。编译界面的完整检查结果、980 / 1280 宽度截图、程序设置分类和独立弹窗预览位于 `artifacts/fluent-all-pages/`，汇总见其中的 `runtime-ui.json`。

Mica 材质和系统圆角由 Windows 支持情况决定，应用自身的深色表面与布局始终可用。资源与第三方许可说明随输出复制，分别见 `Images/ARTWORK-NOTICES.md` 和 `ThirdParty/WpfUi/`。

参考：[WPF UI 文档](https://wpfui.lepo.co/documentation/)、[控件源码与许可证](https://github.com/lepoco/wpfui)。
