# EPProbe 使用经验

用探针测试时通用的坑. 这些经验最初来自测插件; 在 EP 上, "被测插件" 对应要测的 EP 代码或装在 EP 上的插件. 连接和接口见 [Usage.md](Usage.md). 场景搭建 (开洞, 灌水, 怪物) 和具体技巧见 [Recipes/](Recipes/README.md). 新坑追加到对应分组, 已有就不再加.

## 启动和环境

- 客户端"主持服务器"时服务端以 `-pipes` 后台运行，看不到服务端日志。验证服务端要单独启动专用服务器，客户端连 `127.0.0.1:27015`。
- 启用本地 mod 后，服务器大厅里会立刻热加载插件；需要确认启动路径时仍要重启服务器。
- 同时启用的其他包可能在开局时报与被测 mod 无关的错（如旧组件找不到），先确认报错是不是来自被测 mod。
- PowerShell 变量名不区分大小写：eval 里的变量 `T` 不要和 shell 里超时/路径变量重名。

## 日志和等待

- `/waitlog` 的 `timeout` 单位是毫秒。传 10 会立即 `found=false`，要传 20000。拿不准就读 `/log?since=`。
- `P.EveryFrame` 的 `name` 重复时，`/watch?name=` 读到旧记录，每次用新名字。

## 输入和界面

- 联机里 `click` 太快，部分 UI 收不到。点按钮用 `down left` / `wait 0.15` / `up left`，或 `clickui 文字 hold=0.15`（联机时默认已按住 0.15 秒）。
- `key Escape` 会打开暂停菜单，后面的输入全被挡住，用 `clickui 回到游戏` 关掉。单人暂停测试也利用这一点：先 `key Escape` 再创建角色，否则一次请求往返的 1~2 秒就够定时器触发。
- `key Enter` 不能打开聊天框。要聊天用 `chat 文字`，或点聊天按钮再点输入框。
- `/ui` 会同时列出 `GUIButton` 和它里面的 `GUITextBlock`，数按钮要按 `type=GUIButton` 过滤。没有文字的按钮找不到，用坐标。
- 默认键位：Select = 左键，Use = E，Aim = 右键，Grab = G。射击要先 `down right` 再 `down left`；单按 E 只是 Use。
- 把角色传送到物品旁边后，镜头约 2 秒才跟上；`/input` 的鼠标坐标要在这之后用 `P.ToScreen` / `Cam.WorldToScreen` 重新算。
- 联机客户端的 `Character.WorldPosition` 在潜艇外与服务端不同，点世界坐标要用客户端自己的。

## eval 写法

- eval 里不能声明类型。要挂 Harmony 前缀，写静态局部函数，用 `((Action<Item,float>)Pre).Method` 传给 `HarmonyMethod`，数据放 `P.Vars`。`DynamicMethod` 不行（Harmony 拒绝直接引用）。
- **不要在 eval 里写被测插件的类型**，用 `P.Comp` / `P.Get` / `P.Call` / `P.Type`（或 `GetType().Name == "..."` 反射），必要时 `/eval?plugins=0`。否则 eval 程序集拉住插件的 ALC：停用时报 `could not be fully unloaded`，重载后 `GetComponent<>` 还会拿到 null。
- 游戏禁用了 `System.Text.Json` 的反射默认解析：`JsonArray.Add<string>` 要 `(JsonNode)` 强转，自建 `JsonSerializerOptions` 要设 `DefaultJsonTypeInfoResolver`。
- 不要在主线程调 `GC.WaitForPendingFinalizers()`（`Sprite` 终结器等主线程，死锁）。强制回收只用 `GC.Collect()`。
- `new Item(prefab, pos, sub)` 的 `pos` 在有潜艇时是相对潜艇的坐标 (`me.WorldPosition - me.Submarine.Position`)，传错会把角色传进海里淹死。联机里服务端不要直接 `new Item`，走 `Entity.Spawner` 生成队列（`P.Spawn`）。
- eval 挂的 Harmony 钩子如果读 `P.Vars`, 清 `P.Vars` 之前必须先 `UnpatchSelf` 钩子: 钩子还在时清掉, 每帧都抛 KeyNotFound, 挂在 `GameScreen.DrawMap` 这类绘制路径上会直接让游戏崩溃 (crashreport, 崩溃框挡住主线程, 只能结束进程).

## 联机和权限

- 服务器的 mod 列表在它启动时定下来, 客户端连上会按这个列表启用包, 之后可能 `Level equality check failed`. 联机测试前先把 `config_player.xml` 的列表 `/mods/set` 成要测的几个, 再启动服务器; 只在运行中的服务器上 `/mods/set` 不改握手列表, 要重启服务器.
- `P.ConnectLocal()` 的客户端是服务器所有者，权限全开，所以"非管理员"场景测不出来。用 `P.SimulateNonAdmin()`；只改客户端内存，服务器仍当它是管理员。先用管理员身份跑一遍不能证明补丁起作用（原逻辑也放行），必须降权对照。
- 偶尔第一次连接报"连接认证失败"，`P.Disconnect()` 后重连。
- 回合中（战役）客户端执行某些命令返回 `You're not permitted to use the command`，是原版对客户端命令的限制，主菜单和大厅里正常。
- 服务端设的角色状态（如 `SelectCharacter`）会被客户端自己的输入覆盖，要从客户端 `/input` 操作。
- `P.ServerEndRound()` 走正常 `EndRound`，mod 的"回合结束"复位生效；"中途退出到菜单"是另一条路径，不走。

## 配置和还原

- 测试前先看被测 mod 的 `ModData\...` 配置是否存在；首次加载会生成。备份并记 MD5，测完改回并核对。
- 调试开关用完立即关；`verboselogging` 必须关。
- 把调试日志写文件用 `/logconfig?file=...`；只关心某几类日志时用 `keep`/`drop` 过滤。
