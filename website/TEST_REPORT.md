# 深度测试与网站验收 · 2026-10-02

范围：当前《原神启动器 Plus》工作区源码，包含已有未提交的变更。仅新建项目网站及其浏览器验收脚本，未修改已有应用代码。结果不代表线上发行版的认证。

| 检查 | 结果 | 证据 |
| --- | --- | --- |
| Release 应用 / 测试项目构建 | 0 警告、0 错误 | `artifacts/deep-test-20261002.log` |
| 自动回归 | 649 通过，0 失败 | 同上 |
| WPF 运行时 UI | 75 通过，0 失败 | `artifacts/deep-test-20261002/runtime-ui/runtime-ui.json` 与截图 |
| 官方下载集成 | 75 通过，0 失败 | `artifacts/deep-test-20261002/download-network/live-download.json` |
| Edge 网站验收 | 22 通过，0 失败 | `artifacts/website-tests/results/checks.json` 与截图 |
| 首页 / 报告页自动无障碍 | 未发现 WCAG 2.1 AA 违规 | 同目录 `accessibility-home.json`、`accessibility-report.json` |

## 软件测试

执行 `Tests/Verify.ps1`；复制新构建的二进制文件到独立的 `artifacts/deep-test-20261002/app/`，排除 Config、UserData、Logs，再从独立目录执行 `--ui-runtime` 与 `--live-download`。

UI 覆盖 36 个路由在 980×620、1280×800 的布局、绑定，以及启动、工具入口、搜索与按钮导航。官方下载覆盖 15 个游戏 / 区服，每个组合验证元数据、清单、小文件下载及 MD5、损坏修复、主动中断后 Range 续传和最终 MD5。单清单限制 32 MiB、样本文件限制 2 MiB。

受限网络下首轮下载请求失败；允许隔离测试进程访问网络后完整重跑成功。首轮失败日志未被覆盖，保留于 `download.log`，实际通过的联网测试保留于 `download-network.log`。

## 网站验收及修复

使用本机 Edge 与 Playwright。在 1440、1024、768、390、320 像素宽度验证无水平溢出、图片正常加载并保存截图；验证三种预览、方向键 / Home / End 切换、弹窗 / Escape / 焦点恢复、FAQ、剪贴板及拒绝反馈、手机菜单、锚点、外链保护、报告与真实证据一致、仓库子路径部署及禁用 JavaScript 的基础访问。

验收发现并修复平板尺寸装饰光晕导致的溢出、次要文字对比不足、报告代码块不能键盘滚动、无 JavaScript 时手机导航不可用。检查脚本也修正了延迟加载图片的等待方式及 PowerShell UTF-16 日志解码；这些为验收工具问题，不算软件失败。

## 本轮未覆盖

- 完整游戏安装、大版本升级、启动并进入游戏。
- 真实游戏账号切换、抽卡授权刷新后真实同步、各社区角色接口。
- 所有按钮副作用、外设、浮层、DPI、多显示器和长时间稳定性。
- Windows x86 / ARM64 平台运行与完整人工无障碍审核。

网站截图由现有 `WorkspacePreview` 使用示例数据渲染，不发布正式用户档案、账号凭据或授权链接。无需账号服务、外部字体、追踪脚本或构建步骤。托管方法见 [README.md](README.md)。
