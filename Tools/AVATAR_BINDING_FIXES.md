# 空头像绑定异常与 Starward 头像显示适配

2026-10-03，针对附录中的 `ImageSourceConverter cannot convert from (null)`。

原因：祈愿记录与物品汇总的 `Image.Source` 直接绑定可空的 URL 字符串。已垫行与缺少图标的条目返回 null，WPF 默认图片转换器会报 Data Error 23 / NotSupportedException。

修复：两个模板改用 WPF `CachedWishImage`，URL 绑定到字符串依赖属性，控件异步加载后直接设置 `BitmapSource`。空值不进入图片转换器，切换或卸载控件会丢弃过期显示结果。图片使用缓存、并发限制与重复请求合并；解码和读取在后台完成，位图冻结后交给 UI。支持 PNG / WebP 等 Skia 图像格式；损坏缓存重取，离线可读取有效缓存，失败继续占位。网络读取包含超时与体积限制。

头像逻辑参考本仓库中的 Starward：原神优先非空 `head_icon`，回退 `icon`；星铁优先 `icon_url`，回退 `item_url`。旧元数据在首次打开有记录的页面时更新。旧抽卡档案缺少 item_id 或使用 0 时，在相同游戏内按名称匹配头像；物品汇总不会将这些不同名称的条目合并。绝区零继续加载已有元数据中的图标，本轮未增加新的绝区零在线元数据源。

损坏的公开物品元数据返回空结果并保留原文件，避免逐条记录反复解析同一坏 JSON；成功更新后恢复缓存。头像请求超时与用户主动取消使用不同状态提示。Starward 的 MIT 版权说明保存在 `GenShin_Launcher_Plus/THIRD-PARTY-NOTICES.txt`，随测试包分发。

附录末尾的 JsonReaderException、TaskCanceledException、WindowsBase TimeoutException 没有调用栈，因此不能确认它们的具体触发点，也不能宣称所有该类型异常都已消除。调试器的“引发的异常”也可能包含已捕获的取消/超时。本轮修复已确认的空图片绑定、物品缓存损坏重复解析与头像加载路径。

验证：编译 0 警告、0 错误；725 项回归检查通过；130 项 WPF 窗口/交互检查通过。新增检查覆盖空 URL、真实角色头像加载、图片请求合并、离线缓存、损坏图片重取、非图片响应、原神/星铁头像字段回退、损坏元数据恢复与缺少物品 ID 的旧档案。祈愿主页和弹层单独捕获绑定日志，未出现图片转换错误。窗口使用构造的档案及公开头像资源，没有请求玩家授权记录。

报告：`artifacts/verify/avatar-runtime/runtime-ui.json`。预览：`artifacts/verify/avatar-runtime/wish-inventory.png`。

测试包：`artifacts/test-packages/GLP-1.6.1.5-test-20261003-175423-win-x64-selfcontained.zip`。保留内置 .NET 运行时和 WebView2 离线安装器、Debug 日志及暂停启动器版本检查的测试开关。1426 项文件 SHA256 与清单全部验证通过。

ZIP SHA256：`c5a453fcfff17cc8f8899450bc921c606b5f3ec6ced0ec0c454930f5c7c8130b`。
