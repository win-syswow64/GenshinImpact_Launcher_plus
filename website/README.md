# 原启 Plus 项目网站

零构建步骤的静态网站，包含功能介绍、界面切换与放大预览、发布页入口、FAQ 和公开测试说明。所有字体、样式、脚本及图片均为本地资源，不调用账号接口或收集访客数据。

## 本地预览

在仓库根目录执行：

```powershell
python -m http.server 4173 --bind 127.0.0.1 --directory website
```

打开 http://127.0.0.1:4173 。也可以直接打开 `index.html`，但浏览器可能限制剪贴板权限。

## 托管

将 `website/` 的全部内容上传至任意静态托管平台。所有资源使用相对地址，支持仓库子路径部署。GitHub Pages 可通过上传该目录作为 Pages artifact 部署；仓库内未启用自动发布，不改变已有发布配置。

## 维护

- 下载链接指向 GitHub / Gitee 发布页，未硬编码未核实的最新发行版。
- 当前源码运行时来自项目文件；发行包依赖以对应发布说明为准。
- 测试数字来自本轮实际执行。源码变化后应复验，再更新首页、`verification.html` 和 `assets/verification.json`。
- 截图来自 `WorkspacePreview` 的示例数据渲染，不含用户正式档案、账号凭据或授权链接；图片不代表最新游戏版本。
- 站点沿用仓库 GPL-3.0 许可；截图中的游戏素材权利归原权利人所有。

## 浏览器回归

脚本位于 `website/tests/verify.cjs`，用本机 Edge 验证桌面与手机布局、资源加载、预览切换、键盘操作、弹窗、导航、FAQ、剪贴板及子路径部署。

```powershell
npm install --prefix artifacts/website-tests --no-save --package-lock=false --ignore-scripts playwright @axe-core/playwright
node website/tests/verify.cjs
```

结果和截图写入被忽略的 `artifacts/website-tests/results/`。
