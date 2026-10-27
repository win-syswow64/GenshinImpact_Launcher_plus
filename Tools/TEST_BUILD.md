# 自包含测试包

测试开关通过 `TestBuild=true` 编译启用；不设置该属性的普通 Release 构建保持原有更新检查与日志阈值。

```powershell
dotnet publish GenShin_Launcher_Plus/GenShin_Launcher_Plus.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:TestBuild=true -p:PublishSingleFile=false -p:PublishTrimmed=false `
  -p:BaseIntermediateOutputPath="$PWD/artifacts/test-build/obj/" `
  -p:OutputPath="$PWD/artifacts/test-build/build/" `
  -o artifacts/test-build/payload
```

版本检查暂停仅涉及启动器自身的自动、手动更新检查与必须更新提示。游戏版本检测、资源校验、更新包完整性校验的代码未被禁用。

DEBUG 及以上日志写入程序旁 `Logs/`，按日轮转，最多保留 30 个文件；测试日志写入前复用已有凭据字段脱敏规则。

## 附带 WebView2 运行时

从 [微软官方下载页](https://developer.microsoft.com/en-us/microsoft-edge/webview2/) 获取 x64 Evergreen Standalone Installer。它可在没有网络时安装 WebView2，供公告与社区登录页面使用。打包只复制安装器并校验微软签名，不在打包机器上安装。

```powershell
.\Tools\Pack-TestBuild.ps1 `
  -SourceDirectory artifacts/test-build/payload `
  -RuntimeInstallerPath artifacts/test-build/dependencies/MicrosoftEdgeWebView2RuntimeInstallerX64.exe
```

单连接下载过慢时，可先获取官方 fwlink 重定向后的不可变 URL 和 Content-Length，再用 `Download-TestRuntime.py --url <URL> --size <字节数> --output <文件>` 下载。该工具逐段验证 HTTP 206 与长度；打包脚本随后验证最终文件的微软数字签名。

## 交付前验证

1. 运行 `Tests/Verify.ps1` 验证普通构建未受测试开关影响。
2. 在独立副本中启动实际 apphost：`GenShin_Launcher_Plus.exe --test-build-diagnostics`。该入口在读取用户配置和创建 WPF 之前运行，输出 `test-build-diagnostics.json`，验证内置运行时、国服 / 全球更新入口无网络请求、DEBUG / INFO 日志与凭据字段脱敏。
3. 对测试版 DLL 执行 `--ui-runtime` 检查真实 WPF 页面。
4. 解压最终 ZIP，复核 `package-files.json` 的 SHA256，并再次对解压的 apphost 执行诊断。

包内含项目许可证、.NET 运行时许可证及第三方声明、微软 WebView2 离线安装器、测试使用说明和文件清单；不包含个人配置、凭据、日志或抽卡档案。

## 2026-10-02 主页与抽卡档案修复验证

未配置路径现在统一为空字符串，主页先显示本地安装状态再检查在线版本；旧请求晚返回的失败或成功都不能覆盖当前游戏。游戏切换可以取消在线检查，并立即显示默认壁纸。账号下拉框只读本地区服登录信息，按 UID 匹配保存账号，未保存账号也显示；只有历史 UID 时标为“最近登录账号”。

抽卡档案的记录、统计和卡池选项现在仅属于当前游戏，提供卡池筛选与中文名称。原神 100、200、302 的名称修正为新手、常驻、武器祈愿，301/400 共用角色活动统计。浏览不会修改其他游戏的档案。

普通构建通过 686 项检查、0 警告和 0 错误。真实 WPF 检查覆盖 75 项页面及导航场景，以及 11 项状态、账号、快速切换和默认壁纸回归场景。报告：`artifacts/verify/fix-verification.log`、`artifacts/verify/fix-ui-results/runtime-ui.json`。真实游戏账号登录与在线抽卡同步仍需使用对应客户端实测，自动化验证不写入真实登录注册表。
