# 测试战役和测试存档

只用 `EPProbe_` 前缀的测试存档做单人/联机战役测试。 连接和接口见 [Usage.md](Usage.md)。

只用 `EPProbe_` 开头的存档：EPProbe 新建、读取、保存、删除的文件名都以它开头，其他存档一律拒绝（`TestSaves.IsTestPath`）。存档目录是游戏自己的（`%LOCALAPPDATA%\Daedalic Entertainment GmbH\Barotrauma\`，联机在其下 `Multiplayer\`；设置了自定义存档路径时用那个）。多帧的操作以 **job** 运行：调用立即返回 `job #N`，用 `P.Job(N)`、`GET /jobs?id=N` 或 `/waitlog?contains=job%20%23N%20&timeout=120000` 等结果（日志 `[probe] job #N ... done|failed`；查询串里 `#` 要写成 `%23`，否则后面的参数会被当成 URL 片段丢掉）。客户端的 job 会自动越过加载完成后的"按任意键继续"、首回合幻灯片，并等开场镜头结束、重新控制角色后才算回合开始。

单人（客户端）
- `P.StartTestCampaign("名字", "Humpback", seed)`：像主菜单"新游戏"一样新建 `EPProbe_名字.save`（同名测试存档先删），默认船员，战役教程关闭；第一回合停靠在起始前哨站。回合开始后自动跳过开场幻灯片、关掉回合总结
- `P.CampaignNextLevel(目的地)`：按原版流程结束本关并进入下一关（`CampaignMode.LoadNewLevel`：回合结束、存进测试存档、下一回合开始），用来测跨关行为（SaveCreatures、跨回合数据等）。在前哨站：选一个相邻地点（`目的地` 是地点名子串，省略则随机）出港；在航道关卡：把潜艇移到关卡终点（有终点前哨站就对接上去）。联机时在服务端调（艇上要有活着的玩家角色）
- `P.CampaignSaveAndQuit()`：原版"保存并退出"（把潜艇当前状态存进测试存档，回主菜单）
- `P.LoadTestSave("名字")`：像"读取游戏"一样读 `EPProbe_名字.save`，直到回合开始
- `P.TestSaves()` 列出所有测试存档；`P.DeleteTestSaves()` / `P.DeleteTestSaves("名字")` 只删 `EPProbe_*`（含 `.save.bkN` 备份、`_CharacterData.xml`、客户端 `Data/Saves/Multiplayer_Downloaded` 里下载的），正在用的那个跳过
- 会写存档的帮手（`CampaignNextLevel`、`CampaignSaveAndQuit`、`EndRound`）先检查当前战役是测试存档，否则拒绝
- 注意：存档临时目录 `SaveUtil.TempPath` 客户端和服务端共用（用户存档目录下的 `temp`），不要两端同时新建/读取/保存战役

预制测试存档（fixtures：用代码生成，不提交二进制存档）
- `P.BuildFixture("all")`（或单个名字）依次生成，结束在主菜单；之后 `P.LoadTestSave("Outpost")` 等直接进入场景。存档格式随游戏版本变，游戏更新后重建即可。

  | 名字 | 内容 | 用途 |
  |---|---|---|
  | `Outpost` | 新战役（Humpback，种子 `BTProbe`，固定值，保证关卡一致）第一回合，停靠在起始前哨站 | 前哨站相关（商店、NPC、对接状态）、从前哨站出发的跨关 |
  | `AtSea` | 从起始前哨站出港（目的地随机选一个相邻地点）后保存：读档后在下一关（航道）起点，潜艇在开阔海里 | 航行中的行为、怪物、`CampaignNextLevel` 到下一个前哨站 |
  | `Cargo` | 同 `Outpost`，另在主潜艇最大的舱室里放一个 `steelcabinet`，装好 `P.CargoItems`（钢 12、铜 8、塑料 8、FPGA 4、焊接燃料 2、氧气瓶 3、绷带 6）。首回合船员站在前哨站里，所以柜子不放在角色旁边。 | 容器/物品 mod（堆叠、存储、整理）读档后的状态 |

- 要别的场景：`P.StartTestCampaign` 后用 eval 摆好，再 `P.CampaignSaveAndQuit()`，就是一个新的测试存档

联机（服务端，先看 [Usage.md 的“联机测试规则”](Usage.md#联机测试规则)）
- `P.ServerStartTestCampaign("MP", "Humpback", seed)`：在本机服务器新建多人测试战役 `Multiplayer/EPProbe_MP.save` 并开第一回合（客户端先 `P.ConnectLocal()` 连上，开局后进入回合）
- `P.ServerLoadTestCampaign("MP")`：读已有的多人测试存档并开局
- `P.CampaignNextLevel()`（服务端）跨关
- `P.ServerEndTestCampaign()`（`P.ServerEndRound()` 也会转到它）：结束回合、卸下测试战役、恢复大厅模式和子艇、还原设置文件并核对字节相同（结果 `restore.files.byteIdentical`）

典型流程

用途：测战役、前哨、跨关行为。前置：客户端在主菜单；每一步都是单独的 eval，多帧操作返回 `job #N`，等日志后再读。
```
/eval  return P.StartTestCampaign("Tmp");                 // -> job #N
/waitlog?contains=job%20%23N%20&timeout=120000           // %23 = #，timeout 是毫秒
/eval  return P.Get(GameMain.GameSession, "DataPath.SavePath");   // 确认确实在测试存档里
/eval  return P.CampaignNextLevel();                      // 前哨站：随机相邻地点；航道关：把艇移到终点
/eval  return P.CampaignSaveAndQuit();                    // 保存并回主菜单
/eval  return P.LoadTestSave("Tmp");                      // 读档到回合开始
/eval  P.QuitToMenu(); return P.DeleteTestSaves("Tmp")["deleted"].AsArray().Count;   // 清理
/eval  return P.BuildFixture("AtSea");                    // 预制存档，P.BuildFixture("all") 全部
```
航道关里排查"为什么不能跨关"：
```csharp
var l = Level.Loaded; var sub = Submarine.MainSub; var c = GameMain.GameSession.Campaign;
return new { type = l.Type.ToString(), endOutpost = l.EndOutpost?.Info.Name, atEnd = sub.AtEndExit,
  docked = sub.DockedTo.Select(s => s.Info.Name).ToList(), leaving = CampaignMode.GetLeavingSub()?.Info.Name,
  transition = c.GetAvailableTransition().ToString(), subPos = sub.WorldPosition.ToString(), endExit = l.EndExitPosition.ToString(),
  ports = DockingPort.List.Where(d => d.Item.Submarine == sub || d.Item.Submarine == l.EndOutpost)
      .Select(d => d.Item.Submarine.Info.Name + " docked=" + d.Docked).ToList() };
```
退出到主菜单和删存档分两次调用。卡在"按任意键继续"时 `GameMain.waitForKeyHit = false;`。

