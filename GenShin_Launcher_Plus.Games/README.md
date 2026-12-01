# 游戏模块架构

解决方案包含两个 .NET 项目。`GenShin_Launcher_Plus.Games` 是普通 `net8.0` 类库，登记游戏、区服和功能配置。`GenShin_Launcher_Plus` 是 Windows WPF 应用，实现界面、本地文件操作、注册表与网络请求。

| 位置 | 职责 |
| --- | --- |
| `GenShin_Launcher_Plus.Games/Games` | 每个游戏独立维护客户端、区服、账号与可用功能。 |
| `GenShin_Launcher_Plus.Games/Identity` | 游戏主键、区服主键和 HoYoPlay 别名索引。 |
| `GenShin_Launcher_Plus.Games/Features` | 各功能需要的配置和接口参数。 |
| `GenShin_Launcher_Plus/Integrations/HoYoPlay` | HoYoPlay 与 Sophon 的请求、响应模型和路由。 |
| `GenShin_Launcher_Plus/Service/Installation` | 安装、更新、预下载、修复、语音、分片与区服资源复用。 |
| `GenShin_Launcher_Plus/Service/Discovery`、`Launch`、`Accounts`、`GameSettings`、`GameContent` | 按功能组织 Windows 应用服务。 |
| `GenShin_Launcher_Plus/Service/Community`、`Library` | 复用社区请求、授权、缓存及抽卡处理。 |

游戏通过 `GameProfile.Id` 选择功能配置。安装、启动、账号和缓存使用完整 `GameBiz`，例如 `zzz_cn`。HoYoPlay 别名只用于外部接口兼容；崩坏 3 的国际服子区共用官方别名，但各自拥有独立的启动器游戏 ID 和本地安装身份。

新增游戏时，在 `Games` 下创建游戏配置并登记到 `GameProfiles`。为每个已验证的区服填写其启动器 ID、客户端和功能参数。未登记社区、抽卡或云游戏接口时，启动器按该功能的不可用状态处理。

区服切换只更新所选客户端。安装与修复维护游戏目录、区服配置和渠道 SDK。启动时校验当前区服的独立客户端并生成启动请求。跨服复用按目标清单校验实际文件，再在同一 NTFS 卷内建立硬链接。
