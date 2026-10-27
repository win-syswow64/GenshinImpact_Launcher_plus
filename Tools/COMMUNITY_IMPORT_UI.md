# 战绩与便笺凭据导入与主页资讯卡片

## 本轮修改

- 战绩与便笺左侧增加“导入 stoken / Cookie”，保留网页登录。
- Cookie 支持完整 Cookie 请求头及常见 v1/v2 字段；只有 stoken 的 Cookie 进入凭据交换流程。
- 米游社新版 stoken 需要 MID；旧版需要社区账号 ID（stuid），升级后再获取社区 Cookie。支持纯 token 或 `stoken=…; mid=…; stuid=…` 格式。
- HoYoLAB 支持 Cookie 导入，窗口禁用国服 stoken 交换选项。
- 导入后自动选中验证通过的社区账号、刷新当前游戏角色和所选战绩/便笺。失败或取消保留已有账号。
- 密码框隐藏输入；切换类型、提交完成和关闭窗口清空输入。请求中的 stoken 仅在 Cookie 请求头传输，不写入 URL；交换后的社区 Cookie 使用当前 Windows 用户 DPAPI 加密保存。
- 请求未完成时禁止重复提交，关闭窗口取消请求，取消后不保存账号。API 错误提示不回显远端返回的凭据内容。
- 移除主窗口左下角的账户管理入口，保留设置按钮及主页保存/切换游戏账号功能。
- 主页资讯卡片从 284px 缩到 266px；图片区 144px，资讯区 120px。上一张/下一张按钮改为 28×28px，并覆盖继承样式的最小尺寸。标签栏为指示条保留高度。

## 验证

2026-10-04：Release 构建通过；779 项逻辑检查、183 项 WPF 运行时/UI 检查通过。

- 服务测试覆盖 Cookie、国服新版/旧版 stoken、派生凭据加密与重载、账号不匹配、区域错误、输入不完整、控制字符、失败及取消。
- UI 测试使用真实 WPF 命令与 AutomationPeer 点击入口、提交、切换输入类型、关闭窗口；验证自动选择账号和刷新角色、隐藏输入清理、错误脱敏、重复提交锁定、关闭时取消待处理请求。
- 在 980×620 / 1280×800 检查现有页面绑定，980×620 实际测量资讯卡片与轮播箭头尺寸、主页边界。
- 凭据测试使用注入 HTTP 响应，不使用真实用户 Cookie/stoken。真实账号登录、服务端风控及凭据权限仍需实际账号验证。
- 测试报告：`artifacts/verify/community-import-final-runtime/runtime-ui.json`。
- 窗口截图：同目录的 `community-import-cookie.png`、`community-import-stoken.png`。

接口实现参考：[UIGF 米哈游 Token 接口记录](https://github.com/UIGF-org/mihoyo-api-collect/blob/main/hoyolab/user/token.md)，以及 [ZZZ Seelie 数据同步作者脚本中的 Passport stoken 交换](https://greasyfork.org/en/scripts/544867-zzz-seelie-%E6%95%B0%E6%8D%AE%E5%90%8C%E6%AD%A5/code)。
