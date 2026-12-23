# EPProbe 配方库

通用的 `/eval`、`/input` 做法和片段。先查 [../Experience.md](../Experience.md)（通用的坑），不够再来这里。连接和接口见 [../Usage.md](../Usage.md). 这里只放通用做法.

| 想做什么 | 看哪份 |
|---|---|
| 开洞、灌水、怪物、AI（沙盒里搭场景） | [Scenarios.md](Scenarios.md) |
| 点界面、读界面和屏幕提示、算坐标、生成和摆放物品、读帧率和电网、制造机、战役商店界面 | [ClientAndUi.md](ClientAndUi.md) |
| 弱网（延迟、限速、丢包）、两端状态对照、服务端生成、权限 | [Network.md](Network.md) |
| 插件卸不干净、断线后对象不释放，找是谁拉住的 | [Unload.md](Unload.md) |
| 把多步操作写成可重复的脚本，收尾清理 | [Scripting.md](Scripting.md) |
| 测试战役的典型流程 | [../Campaign.md](../Campaign.md) |
| EP 的并行, 模块耗时, 压力场景, 串行和并行结果对比 | [../EP.md](../EP.md) |

[Scripts/](Scripts/) 是能直接拿来改的脚本：

| 脚本 | 用途 |
|---|---|
| `LeakRoots/roots.cs`、`lobbypath.cs` | 逐个静态 root 调 `P.RefPath`，找谁拉住了已断开的 `GameClient` |
| `Permissions/s_noperm.cs` | 服务端撤销某个客户端的权限，只改内存 |

片段里的实体 ID、坐标、客户端名字要按当前环境改。
