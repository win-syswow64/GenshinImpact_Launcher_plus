# Starward 操作逻辑对照与控件调试

日期：2026-10-03。范围：当前仓库的游戏主页、账号选择、游戏设置、侧栏导航和抽卡档案。

## 对照依据

使用仓库内的 Starward 源码作为参考，按操作行为对照，而非复制界面：

- `Starward/src/Starward/Features/GameLauncher/GameLauncherSettingDialog.xaml.cs`：设置关联 CurrentGameBiz，启动参数按游戏保存。
- `Starward/src/Starward/Features/GameAccount/GameAccountSwitcher.xaml.cs`：选择账号与执行切换分开，账号列表关联当前游戏。
- `Starward/src/Starward/Features/Gacha/GachaLogPage.xaml.cs`：抽卡页面围绕当前游戏和 UID 展示记录。

## 本轮修复

| 问题 | 修复后的行为 | 验证方式 |
| --- | --- | --- |
| 修改分辨率后，其他游戏或服务器继承相同设置 | 宽、高、全屏和无边框按 GameBiz 分开保存；没有独立配置时兼容旧配置 | 回归测试、控件修改后切换游戏再切回 |
| 启动请求的游戏与当前主页游戏不同时取错设置 | 从请求中的 GameBiz 读取启动窗口参数 | 回归测试 |
| 下拉选择账号就立即恢复账号数据 | 先选择，再点击“切换”；当前账号显示在确认前保持原状 | 注册表替身测试、外部 UIA 选择与按钮状态检查 |
| 开始游戏右侧齿轮的 ToggleButton 状态与弹窗动作不一致 | 使用普通按钮执行打开设置动作 | 外部 InvokePattern 打开与重新打开 |
| “安装与设置”进入程序设置 | 导航到当前游戏设置；齿轮仍打开游戏设置弹窗 | 外部控件导航并检查游戏安装目录控件 |
| UIA 选中设置页签后，内容没有切换 | Checked 事件同步页签索引 | 外部 SelectionItemPattern 选中启动参数页 |
| 错误/保存提示的自动化名称固定，无法读出结果 | 提示控件使用稳定 AutomationId，Name 绑定实际提示 | 外部读取“有效分辨率”和“已保存” |
| 游戏设置使用旧路径回退，可能显示其他服务器的安装路径 | 初始化和刷新读取当前 GameBiz 的精确安装路径 | 编译及现有游戏路径回归检查 |

账号确认操作在 WPF 测试中使用替身服务验证；外部 UIA 测试使用无凭据的虚构账号，只选择，不执行真实账号恢复。

## 验证结果

- Release 编译：0 警告、0 错误。
- 回归检查：691 项通过，见 `artifacts/verify/starward-verification.log`。
- WPF 运行时检查：115 项通过，见 `artifacts/verify/starward-ui-results/runtime-ui.json`。
- 外部 Windows UI Automation：13 项通过，见 `artifacts/verify/starward-desktop-results/desktop-interaction.json`。

外部检查实际启动测试窗口，通过 InvokePattern、ValuePattern、SelectionItemPattern 和 ExpandCollapsePattern 操作控件；覆盖账号选择、有效/无效分辨率、保存提示、关闭重开、跨游戏恢复、侧栏安装设置、抽卡页面、工具页及返回主页。测试宿主使用项目的真实 MainWindow，但关闭自动启动服务，并在独立目录保存配置。

当前会话没有可调用的 computer-use 插件工具，使用用户允许的其他控件方式完成调试。系统桌面处于锁屏状态，屏幕抓图得到锁屏，故最终截图由真实窗口的 WPF RenderTargetBitmap 生成；它们用于核对窗口布局，不代表解锁桌面上的人工鼠标实测。真实游戏启动、在线账号登录和完整游戏下载未在本轮验证。

窗口截图：`home-before.png`、`startup-saved.png`、`other-game-settings.png`、`library.png`、`tools.png`，位于上述 desktop-results 目录。启动参数保存截图停留在滚动后的保存区域。

## 复现外部控件检查

先运行 `powershell -NoProfile -File Tests/Verify.ps1` 生成测试程序集。创建新的独立测试宿主目录，仅复制 `artifacts/verify/bin` 下的程序集和静态资源，不复制 Config、UserData、Logs、Staging；在独立目录创建空文件 `.desktop-interaction-host`。不要给脚本传入实际安装目录，它会重置测试配置并创建虚构账号。

```powershell
powershell -NoProfile -File Tools/Debug-DesktopInteraction.ps1 `
  -HostDirectory artifacts/verify/starward-desktop-host `
  -ReportDirectory artifacts/verify/starward-desktop-results
```

脚本在独立进程中启动 `--desktop-host`，报告写入指定目录，结束时通过 stop 文件关闭窗口。宿主另有五分钟退出期限。

## 测试包

以 `TestBuild=true` 发布 Windows x64 自包含版本，保留本轮修复，内置 .NET/Windows Desktop Runtime，附带微软签名的 WebView2 离线安装器。测试版暂停启动器版本检查并开启 Debug 日志；游戏资源校验仍执行。打包时排除用户配置、账号档案、日志和暂存数据。
