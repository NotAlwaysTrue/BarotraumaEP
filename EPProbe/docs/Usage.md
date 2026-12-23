# 通用用法

编译安装细节, 连接, 接口, 工具脚本和联机测试规则. 总览见 [../README.md](../README.md), EP 专用的部分见 [EP.md](EP.md).

## 编译

- EP 的编译输出: `dotnet publish` 的输出目录或装好的 EP, 里面有 `DedicatedServer.dll` 和/或 `Barotrauma.dll`. 编译时自动 publicize (和 EP 的 `.github/scripts/publicize-server.proj` 用同一个工具).
- 只编一端: 把 `EPProbe.sln` 换成 `CSharp/Standalone/Server.csproj` 或 `Client.csproj`.
- Windows PowerShell 5.1 里路径以 `\` 结尾时, `-p:` 的引号会被拆坏, 用同名环境变量.
- 输出 `bin/EPProbe/`: `filelist.xml`, `PluginInfo.xml`, `bin/Windows/<Client|Server>/EPProbe<端>.dll`, 服务端用的 `Roslyn/`. `-p:EPProbeOutDir=<游戏目录>/LocalMods/EPProbe` 直接输出到游戏里 (只新增和覆盖文件).
- 目前在 Windows 上用过. 其他平台加 `-p:EPPlatform=Linux` 或 `Mac`, 用那个平台的 EP 输出编译.

## 安装

- 专用服务器启用 mod: 在 `config_player.xml` 的 `regularpackages` 里加 `<package path="LocalMods/EPProbe/filelist.xml" />`.
- 客户端第一次加载 (以及每次重新编译后) 会弹自定义代码确认框. 想跳过: 让正在运行的 EPProbe 在部署前把新 DLL 记成已批准, eval `P.PreApprove(编译出的 DLL 路径, 部署后的路径)`.

## 连接

- 端口和 token 写在 `%LOCALAPPDATA%\EPProbe\<side>.json` (`side` 是 `client` 或 `server`; 默认端口 27190 和 27191). 每个请求带请求头 `X-Probe-Token`.
- `tools/probe.ps1 <client|server> <路径> [-Query 'a=1&b=2'] [-Body 文本 | -BodyFile 文件] [-Method POST] [-TimeoutSec N]` 读这个文件并发请求, 输出原始 JSON. 内置的读接口 (`/ping` `/log` `/state` `/help` 等) 不带 body 时用 GET, 其余一律 POST; `-Method` 可以指定.
- 游戏没起来时 `probe.ps1` 输出 `{"ok":false,"ready":false,"reason":"not-running|stale|no-answer",...}` (退出码 2 或 1), 按 `ready` 判断.
- 游戏崩溃时会在游戏目录写崩溃报告, 再弹崩溃框; 框不关进程就不退, 主线程的请求只会等到超时. `probe.ps1` 等回复时每 0.5 秒查一次: 游戏目录里有比进程启动更新的 `*crashreport*.log` 就立刻返回 `reason` 为 `crashed` (退出码 3, 带 `crashReport` 和异常那几行, 不含报告开头的玩家名和 SteamID), 进程退出了返回 `exited` (退出码 2). 之后每次调用都直接返回 `crashed`, 直到进程被结束.
- 崩溃时游戏还会在游戏目录留一个隐藏文件 `.last_crash.xml`, 下次启动时不进主菜单, 停在崩溃信息界面, 直到有人关掉它. 自动测试在崩溃后重启游戏前删掉这个文件; `wait.ps1 -Until menu` 遇到这个界面返回 `crash-screen` (退出码 4).
- 等某个状态 (探针就绪, 主菜单, 回合开始或结束, 或任意 eval 条件) 用 `tools/wait.ps1`, 不要自己循环长超时的请求: 它同样遇到崩溃立刻返回.
- 标 "主线程" 的接口在加载界面或模态等待时可能超时 (504), 稍后重试. `?timeout=毫秒` 可调, 默认 15000 (`/eval` 30000, `/mods/*` 120000).

## 接口

完整参数以插件自带的 `GET /help` 为准, 这里只列有什么. EP 专用的 `/ep` 系列见 [EP.md](EP.md).

| 接口 | 主线程 | 作用 |
|---|---|---|
| `GET /ping` | 否 | 进程, 运行时间, `msSinceLastTick` (很大说明在加载或卡死), 内存和 GC |
| `GET /log`, `/waitlog`, `GET/POST /logconfig` | 否 | 控制台消息 (带递增 `seq`, 环 50000 条), 阻塞等某条日志, 捕获过滤和写文件 |
| `GET /state` | 是 | 界面, 回合, 潜艇, 实体数, 受控角色, 网络, 帧间隔; 客户端的模态状态 `modal`; 战役 `campaign`; 服务端 `serverGuard` |
| `GET /plugins`, `/patches?owner=` | 是 | 已加载插件, 各自的 Harmony 补丁 |
| `POST /cmd` | 是 | 执行控制台命令, 返回它同步打印的输出 |
| `POST /eval` | 是 | 执行 C# 语句, 结果按 JSON 输出. 帮手见 [Helpers.md](Helpers.md) |
| `GET /watch`, `/jobs` | 是 | 每帧回调的记录; 多帧任务 (测试战役, fixture, 跨关) 的状态 |
| `GET /mods`, `POST /mods/enable`, `/mods/disable`, `/mods/set` | 是 | 查看和切换已启用的 mod. 含插件的 mod 自动批准. 默认写 `config_player.xml` (`?save=0` 不写) |
| `POST /plugin/unload`, `/plugin/load` | 是 | 卸载或重载某个插件 (mod 保持启用), 并检查它是否真的从内存消失 |
| `GET /screenshot` | 否 | 客户端: 把下一帧存成 PNG. 加载界面和对话框时也能截 |
| `GET /ui` | 是 | 客户端: 当前可见的 UI 元素 (类型, 文字, 坐标, 是否可点击) |
| `POST /input` (否), `GET /input` (是) | | 客户端: 虚拟键鼠脚本, 语法见 [Input.md](Input.md) |

`/eval` 用 Roslyn (`Microsoft.CodeAnalysis*.dll` 4.14). 客户端用游戏自带的. 服务端先找程序目录, 找不到再用 mod 目录下 `Roslyn/` 里的副本 (编译时从 NuGet 包复制). 这份副本放在插件 DLL 所在目录之外: 插件加载时会优先加载 DLL 所在目录里的 DLL, 放在一起会多载一份 Roslyn.

## 插件对游戏的改动

加载 EPProbe 的客户端和平时不一样的地方:

- 跳过片头动画和加载完成后的 "按任意键继续".
- 单人回合在窗口失焦时不自动暂停. 只改内存里的设置, 不写进 `config_player.xml`.
- 虚拟输入开启期间忽略真实键鼠, 并认为窗口有焦点.

## 工具脚本

`tools/` 下是 Windows PowerShell 5.1 脚本, 用法写在各自文件开头的注释里.

| 脚本 | 作用 |
|---|---|
| `probe.ps1` | 发请求 (见上) |
| `wait.ps1` | 等到探针就绪, 主菜单, 回合开始或结束, 或某个 eval 条件成立; 崩溃或退出时立刻返回 |
| `status.ps1` | 只读体检: 两端进程, 内存, 窗口是否响应, 探针是否应答, 是否已崩溃 |
| `restore-server-settings.ps1` | 服务器崩溃后把设置文件还原成测试前的备份 |
| `ProbeIdentity.ps1` | 探针名和数据目录, 上面几个脚本都从这里读 (不单独运行) |
| `ProbeCrash.ps1` | 崩溃检测, `probe.ps1`, `wait.ps1`, `status.ps1` 共用 (不单独运行) |

### 槽位 (并发测试)

槽位是游戏目录的私有副本, 让多个 agent 同时各跑各的服务端. 数据目录变成 `%LOCALAPPDATA%\EPProbe\slots\<槽位>\`, 探针从游戏目录里的 `epprobe-slot.txt` 得知自己在哪个槽位 (没有这个文件就是正常安装, 行为不变). `probe.ps1`, `wait.ps1`, `status.ps1`, `restore-server-settings.ps1` 都接受 `-Slot <名字>`, 也可以设 `$env:EPPROBE_SLOT` 作为本会话默认值. 不带槽位时只认正常安装的游戏 (游戏目录里有 `LocalMods\EPProbe`, 且不在槽位目录下), 看不到槽位里的游戏. 槽位放在工作区的 `.Local\slots\` (`$env:EPPROBE_SLOTS_ROOT` 可改). 创建和启动槽位的脚本和本机环境有关, 不在仓库里.

`tools/examples/` 是参考用的: 一套能直接跑的回归测试目录示范 (`regression/`, 含一个 EP 强制并行的测试), 以及围绕探针还能搭什么的思路. 从 [../tools/examples/README.md](../tools/examples/README.md) 进入.

## 联机测试规则

测试用的服务器, 它的设置文件和战役存档可能是真实在用的. EPProbe 按这个前提做了保护, 使用时也要遵守:

- 只开 sandbox (`P.ServerStartSandbox()`) 或测试战役 (`P.ServerStartTestCampaign()`), 测完 `P.ServerEndRound()`. 战役存档只用 `EPProbe_` 前缀的, 其他存档一律拒绝读写和删除. 大厅里原来加载着别的战役时, 开测试战役会把它卸下 (不保存, 存档文件不动), 之后要在大厅里重新选.
- 开局前把 `serversettings.xml` 和 `Data/karmasettings.xml` 按字节备份到 `%LOCALAPPDATA%\EPProbe\server-backup\` (manifest 记 SHA-256), 测试期间拦掉服务器对这两个文件的写入. `P.ServerEndRound()` 恢复大厅模式和子艇, 把文件写回备份并核对 (`byteIdentical: true`).
- 服务器中途崩溃或被杀: 没在跑时运行 `tools\restore-server-settings.ps1` (`-Check` 只比较), 在跑时 eval `P.ServerRestoreSettingsBackup()`.
- 不要用 `-password`, `-nopassword`, `-public`, `-name` 启动参数 (服务器会把它们写回 `serversettings.xml`), 不要改 `ServerSettings` 的属性.
- 不要读出, 打印或记录服务器密码.
- 关服务器: 先 `P.ServerEndRound()`, 再 `POST /cmd` 执行 `quit`.

## 已知限制

- 服务端没有客户端时, 服务器认为全员倒下且不能重生, 开局约 120 秒后 `Ending round (no players left standing)`. 探针的保护还在 (`serverGuard.suppressing` 仍是 true), 照常 `P.ServerEndRound()` 还原. 要更久的测试回合, 用 eval `return P.EveryFrame(() => { GameMain.Server.EndRoundTimer = 0; return null; }, seconds: 600, name: "keepalive");`, 结束前 `P.StopAll()`.
- 关游戏用 eval `GameMain.Instance.Exit()`. 这时插件的 Dispose 不会被调用, `<side>.json` 会残留, `probe.ps1` 能识别进程已退出.
- `/cmd` 只返回同步打印的输出; 跨帧的命令看 `/log?since=`.
- 不要在主线程 (eval 里) 调 `GC.WaitForPendingFinalizers()`: `Sprite` 的终结器等主线程, 会卡死游戏. 强制回收用 `GC.Collect()`.
- 存档临时目录两端共用: 不要客户端和服务端同时新建, 读取或保存战役.
- `aim`, `fire`, `clickworld` 的世界坐标按当前相机换算, 目标离屏时日志会警告; 先 `P.TeleportTo` 靠近.
- 被踢或掉线 (不经过退出按钮) 后, 旧 `GameClient` 被 `GameMain.NetLobbyScreen` 的聊天输入框拉住, 直到下次连服. 这时卸载插件会报 could not be fully unloaded (`disconnectedGameClients` 会显示). 手动解: eval `GameMain.NetLobbyScreen?.Release(); GameMain.NetLobbyScreen = null;`.
