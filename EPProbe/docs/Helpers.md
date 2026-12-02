# eval 帮助函数（`P.`）和 eval 遗留物

`/eval` 里可用的 `P.` 帮手，以及 eval 遗留物与插件卸载的关系。 连接和接口见 [Usage.md](Usage.md)，EP 专用的 `P.EP.*` 见 [EP.md](EP.md)。

基础
- `P.RefPath(root, 目标)`：从 `root` 沿实例字段到第一个匹配对象的最短链（目标：`Assembly`、`Type`、类型名/程序集名字符串、`Func<object,bool>` 或对象本身）。回答"root 拉住了什么"，不回答"谁拉住了 X"（那要内存转储）
- `P.Log(x)`、`P.Cmd("命令")`（返回输出行）、`P.Vars`（跨 eval 保存，别跨回合存游戏对象）、`P.Dump(obj, depth)`
- `P.Items("steel")`、`P.Chars()`、`P.Item(q)`（ID、`"#417"`、identifier 或名字；多个时取离受控角色最近的）、`P.Item(q, free: true)`（只要不在背包/容器里的）、`P.Char(q)`（ID、名字、物种；客户端 `"me"`）、`P.ById(id)`
- `P.Comp(item, "Reactor")`：按类型名取物品组件（插件的组件也行，不需要编译期引用）

反射（不写插件类型也能读写插件，eval 程序集就不会拉住插件）
- `P.Type("SomeMod.SomeClass")`：按全名（或唯一的短名）找已加载的类型，插件重载后取最新那份
- `P.Get(obj或Type, "a.b.c[0]")`、`P.Set(obj, "a.b", 值)`（字符串/数字/枚举名自动转换）、`P.Call(obj或Type, "方法", 参数...)`、`P.Members(obj, "过滤")`；私有成员也行，传 `Type` 表示静态成员

生成、移动、结束回合
- `P.Spawn("steel", where, count, condition, quality)`：走游戏的生成队列（联机服务端会同步给客户端）。`where`：省略/`"me"` = 受控角色（服务端：第一个客户端的角色）的背包；`Character`（背包）；`Item`（它的容器，没有容器就放旁边）；`Inventory`；`Vector2` 世界坐标；`"near:名字"`；`"item:查询"`；客户端 `"cursor"`。下一帧出现，ID 在 `P.LastSpawned`（每次调用先清空，同一个 eval 里的多次调用会累加到一起）。联机客户端不能生成（只有服务器能），在服务端调
- `P.SpawnChar("crawler", where, name, team)`：同上；`name` 用于人类，`team` 是 `Team1`/`Team2`/`FriendlyNPC`/`None`
- `P.TeleportTo(目标, who)`：目标是坐标、物品、角色、Hull 或查询串（`"char:名字"`，其余按物品查）；客户端默认传送受控角色并让相机跟过去；联机时位置由服务器决定，要在服务端调（`who` 必填）
- `P.EndRound(toMenu)`：两端统一。单人 = `GameSession.EndRound`（战役只允许测试存档）；联机客户端 = 请服务器执行 `endround`；服务端 = `P.ServerEndRound()`

每帧回调（抓几秒就消失的东西）
- `int id = P.EveryFrame(() => P.Messages(), seconds: 5)`（或 `frames: 180`；默认 5 秒，最长 600 秒）。每帧调用，结果转成 JSON 记录（默认只记变化的，`distinct: false` 全记；null 不记，`keepNull: true` 记；`max` 条数上限；`name:` 起名）。读：`P.Watch(id)`、`P.Watch("名字")` 或 `GET /watch?id=`；`P.StopWatch(id)`、`P.StopAll()`。到期/停止后委托就被丢掉，不会拉住 eval 程序集或插件；只存 JSON，不存游戏对象
- 仅客户端：`P.Messages()`（屏幕提示 `GUI.messages` 的文字）、`P.CloseMessageBoxes()`、`P.ToScreen(坐标或实体)`（`/input` 用的屏幕坐标）

客户端
- `P.Me`、`P.StartTestRound("Humpback")`（单人测试回合，约 5 秒）、`P.QuitToMenu()`、`P.Give("steel", 2)`、`P.ConnectLocal()`（连本机 DedicatedServer，密码在进程内从 `serversettings.xml` 读出交给客户端，不打印不返回；已有 GameClient 时先正常退出它）、`P.Disconnect()`（和大厅/暂停菜单的"退出"一样走 `GameMain.QuitToMainMenu(save: false)`，含 `CleanUpReferencesToGameSession`）、`P.SimulateNonAdmin()`（见下）
- `P.DisconnectedClients("插件程序集名")`：已不是 `GameMain.Client`（任何方式断开）但 GC 后仍存活的旧 `GameClient`，带到该插件对象的字段链

服务端
- `P.ServerStartSandbox()`（记下大厅原来的模式，切到 sandbox 并开局；同时备份并保护服务器设置文件，见 [Usage.md 的“联机测试规则”](Usage.md#联机测试规则)）、`P.ServerEndRound()`（结束回合、恢复模式和子艇、还原设置文件）、`P.RestoreMode()`、`P.ServerGuardStatus()`

eval 遗留物和插件卸载
- 每次 eval 编进一个可回收的程序集，执行完就卸载。但 eval 留下的东西会拉住它引用的插件：`P.Vars` 里存的插件对象、eval 里挂的 Harmony 补丁、注册的事件/委托、还在跑的 `P.EveryFrame`。
- 插件被卸载前（`/plugin/unload` 或 mod 被停用，都经过 `PluginLoader.UnloadPlugin`），EPProbe 自动：停掉来自该插件或来自引用了它的 eval 的 `EveryFrame`；删掉值的类型来自该插件（或来自引用了它的 eval）的 `P.Vars` 条目；强制 GC 回收已卸载的 eval 程序集。释放了什么写进日志和 `/plugin/unload` 结果的 `releasedEvalLeftovers`。
- eval 挂的 Harmony 补丁：补丁方法所在片段引用了该插件，或补丁挂在该插件自己的方法上，卸载前自动 `Unpatch`（记进 `releasedEvalLeftovers`）。
- 插件 `UnpatchSelf` 后（`UnloadPlugin` 后缀），**挂在插件自己方法上**、已没有补丁的 Harmony 空条目（`PatchManager.PatchInfos`/`MethodPatchers`）和 MonoMod 的每方法状态（`DetourManager.detourStates`、同步代理引用格、`TrampolinePool` 签名）会拉住插件，EPProbe 会清掉，结果在 `harmonyResiduePurged`。只动"原方法属于正在卸载的插件且补丁数为 0、MonoMod 上也没有别的 hook"的条目；游戏方法和仍有补丁的条目不动。依赖 HarmonyX 2.16 / MonoMod 25 的内部字段（反射，找不到就跳过并说明）。
- 仍卸不掉时 `/plugin/unload` 的 `verification.suspects` 列出：还活着且引用该插件的 eval 片段（编号、时间、代码开头）、相关 `P.Vars` 键、`EveryFrame`、该插件或 eval 片段挂的 Harmony 补丁（含别的 owner 挂在该插件方法上的）、`harmonyInternals`（HarmonyX/MonoMod 静态状态里引用它的条目：PatchInfos 空条目、detourStates、反向补丁、`Transpilers.EmitDelegate` 缓存等）、客户端 `disconnectedGameClients`（断开后仍存活的旧 `GameClient` 及到插件对象的字段链）。前几项都是 EPProbe 侧的，不算被测 mod 的问题；eval 自己挂的补丁要自己 `harmony.UnpatchAll(id)`。
- 彻底避免：用反射帮手（`P.Comp`/`P.Get`/`P.Call`/`P.Type`）代替直接写插件类型，或 `/eval?plugins=0`。Roslyn 只给片段里真正用到的程序集生成引用，没写插件类型的片段本来就不会拉住插件。插件重新加载后，eval 引用的是最新加载的那份。

eval 默认 using：`System`、`System.Linq`、`System.Collections.Generic`、`System.Reflection`、`System.Text`、`Barotrauma`、`Barotrauma.Items.Components`、`Barotrauma.Networking`、`Barotrauma.Plugins`、`Microsoft.Xna.Framework`、`HarmonyLib`、`EPProbe`。片段开头可以再写 `using X;`。可以直接访问 private 成员；其他插件的类型（如 `SomeMod.SomeClass`）也能直接引用。
