# 多步测试脚本

把一连串操作 (布置场景, 注入, 采样, 查日志, 收尾) 写成可以重复跑的脚本时的做法. 示例用 Windows PowerShell 5.1 和 `tools/probe.ps1`; 换别的语言, 结构一样.

## 做法

### 脚本结构

- 稳定的结构: 一个辅助文件提供 `Ev` (跑 `.cs` 文件), `Eb` (跑内联片段), `Cmd`, `Seq`, `Lg`, `Inp` 这几个函数, 每个场景脚本引用它后只写步骤 (见 "脚本骨架和辅助函数").
- 实体 ID 每次重建场景都会变. 不要写死在片段里: 存进 `P.Vars`, 或者让辅助函数在执行前把占位符替换成当前值.
- 只看本次场景新增的日志: 开头记下两端的 `lastSeq` 和被测 mod 自己日志文件的行数, 结尾只读这之后的部分. 想证明 "开关关了就不再打日志", 数新增的行数.
- 每隔 N 秒输出一行固定格式的摘要 (服务端总状态, 服务端对这个客户端的状态, 客户端状态). 格式固定后, 几次测试可以直接对比.
- 要时间线时用 `P.EveryFrame` 加 `/watch`: 客户端先起 watcher, 脚本在服务端注入变化, 之后取 `records` 里的 `value` 和 `t`. 一次请求往返约 0.1 秒, 精度要求更高时在游戏内取时间.
- 和时间有关的值 (AI 行为, 状态效果) 用 `P.EveryFrame(..., seconds: 4~8)` 连续取, 不要只读一次.
- PowerShell 用 `>` 重定向出来的文件是 UTF-16, 在 Linux 上直接读会每个字符间多一个空字节. 用 `Get-Content` 读, 或者写文件时指定编码.
- 启用的 mod 列表是客户端和服务端共用的 (同一个 `config_player.xml`). 只有客户端部分的插件, 在服务端显示 `pluginLoaded: false` 是正常的.

### 时序

- `P.Spawn` 之后下一帧才有物品, 同一个 eval 里读不到. 物品一直不出现时, 读 `P.Get(Entity.Spawner, "spawnOrRemoveQueue")` 的 `Count`, 以及游戏是否暂停 (`GameMain.Instance.Paused`, `GameMain.GameSession.GameMode.Paused`).
- `P.StartTestCampaign` 这类多帧操作返回的是 job. 等它完成用 `/waitlog` 或 `/jobs`, 然后另发一次请求读状态.
- 开联机测试前后各记一次大厅状态: `GameMain.NetLobbyScreen.SelectedModeIdentifier.Value`, `SelectedSub?.Name`, `GameMain.GameSession?.DataPath.SavePath`. 结束后读服务端 `/state` 的 `serverGuard` 确认已还原.
- 结束联机测试前先 `P.Vars.Clear()`, 再 `P.ServerEndRound()`, 免得残留的对象在回合结束后还拉着东西.
- 启动阶段的日志 (插件是否加载, 有没有 "含自定义代码" 的警告) 用 `/log?since=0&contains=loaded|WARNING|custom code` 读.

### eval 里挂补丁

- 静态局部函数做 Harmony 补丁时取 `MethodInfo` 的两种写法: `((Action<...>)Pre).Method`; 带 `ref` 参数或注入参数的用 `MethodBase.GetCurrentMethod().DeclaringType.GetMethods(...).First(m => m.Name.Contains("Pre"))` (局部函数编译后的名字里带原名).
- 测试中途要开关补丁的行为时, 开关放进 `P.Vars` 里的 `bool[]`, 补丁一直挂着, 只翻转开关.
- **回合进行中才挂的补丁, 可能收不到小方法的调用.** 调用方跑热以后, JIT 会把很小的被调方法直接编进调用方的机器码 (内联); 之后再给被调方法挂补丁, 这个调用点不会经过补丁. 所以 "挂了补丁, 计数是 0" 不能说明方法没被调用.
  - 有风险的方法: 方法体很小 (取值器, 一两行的转发), 没有 try/catch, 而且调用点是非虚调用, 或者是循环里类型单一的虚调用 (例如遍历 `List<Hull>` 调 `Update`). 大方法和带异常处理的方法不受影响. 加载时或回合开始前挂的补丁不受影响.
  - 确认办法: 在 eval 里直接调一次目标方法, 补丁触发了而游戏自己的调用不触发, 就是这个原因.
  - 处理: 给调用它的方法也挂一个空前缀 (调用方会被重新生成, 不再内联). 同一批里先挂被调方法, 再挂调用方; 顺序反了, 后挂的被调方法可能已经被编进先挂的那个的替换代码里.

## 配方

### 脚本骨架和辅助函数

用途：把"设网络条件 -> 开界面 -> 注入变化 -> 采样 -> 查日志"串成一个可重复的脚本。前置：Windows PowerShell 5.1；变量名不区分大小写，别让循环变量与外层只差大小写。
```powershell
$P = '<EPProbe>\tools\probe.ps1'
function Eb($side, $body) { $x = (& $P $side /eval -Body $body -TimeoutSec 60 | ConvertFrom-Json); if ($x.ok) { $x.result } else { 'ERR: ' + ($x.errors -join ' | ') + $x.error + $x.exception } }
function Ev($side, $file) { $x = (& $P $side /eval -BodyFile $file -TimeoutSec 60 | ConvertFrom-Json); if ($x.ok) { $x.result } else { 'ERR: ' + ($x.errors -join ' | ') + $x.error } }
function Cmd($side, $c) { $x = (& $P $side /cmd -Body $c | ConvertFrom-Json); ($x.output | ? { -not $_.command } | % { $_.text }) -join "`n" }
function Seq($side) { (& $P $side /log -Query 'since=999999999&max=1' | ConvertFrom-Json).lastSeq }
function Lg($side, $since, $contains) { (& $P $side /log -Query "since=$since&max=3000&contains=$contains" | ConvertFrom-Json).messages | % { "$side#$($_.seq) $($_.text)" } }
function Inp($script) { & $P client /input -Body $script -TimeoutSec 60 | ConvertFrom-Json }
function Lines($f) { if (Test-Path -LiteralPath $f) { (Get-Content -LiteralPath $f).Count } else { 0 } }
function OpenAt($id) {   # 先确认没有模态框挡输入，再把角色送到物品旁，等镜头跟上后点它
  $m = (& $P client /state | ConvertFrom-Json).modal
  if ($m.anyBlocking) { throw "client modal blocking: $($m | ConvertTo-Json -Compress)" }
  Eb server "var ch = Character.CharacterList.First(c => c.Name == `"ProbeClient`"); var t = Entity.FindEntityByID($id) as Item; return P.TeleportTo(t.WorldPosition - new Vector2(60,0), ch);" | Out-Null
  Start-Sleep 1
  (Inp "clickitem $id").log
}
# 场景里：
$c0 = Seq client; $s0 = Seq server; $sl0 = Lines $ModLogServer
# ... 驱动 ...
Lg server $s0 '关键词' | select -First 30
Get-Content $ModLogServer | select -Skip $sl0 | ? { $_ -match '关键词' }
```
`/cmd` 的输出里 `output` 数组带 `command` 回显项，要过滤掉；`/log` 用 `since=999999999` 只为取 `lastSeq`。

### 一轮联机实验

用途：一条脚本完成"服务端开 sandbox → 布置 → 客户端动作 → 按间隔采样两端 → 结束回合"，实验可复现。
前置：服务端和客户端 EPProbe 在跑，客户端已 `P.ConnectLocal()` 连上；`$D` 目录里已有各 `.cs` 片段（下面的文件名只是示例）。


```powershell
function Ev($side, $file) { $r = (& $P $side /eval -BodyFile "$D\$file" | ConvertFrom-Json); if ($r.ok) { $r.result } else { $r.errors } }
(& $P server /eval -Body 'P.ServerStartSandbox()' | ConvertFrom-Json).result
Start-Sleep 15
(& $P client /eval -Body 'Screen.Selected?.ToString() + " me=" + P.Me?.Name' | ConvertFrom-Json).result   # 确认客户端进了回合
& $P server /eval -BodyFile "$D\s_new.cs" | Out-Null; Start-Sleep 3                                       # 布置场景
& $P client /eval -Body '<注入故障的片段>' | Out-Null
Ev client c_open.cs                                                                                       # 触发被测动作
foreach ($delay in 1,2,3,6) { Start-Sleep $delay; Ev client c_state.cs; Ev server s_state.cs }            # 采样两端
Ev client c_log.cs                                                                                        # 取注入日志
(& $P server /eval -Body 'P.ServerEndRound()' | ConvertFrom-Json).result
Start-Sleep 5
```

循环变量别和外层变量只差大小写（PowerShell 不区分）。

注入故障的片段见 [Network.md](Network.md).

### 收尾: 撤补丁, 清 `P.Vars`

用途：测完后让进程回到干净状态，再做卸载验证。前置：补丁 id 都用同一个前缀。
```csharp
if (P.Vars.ContainsKey("mod.pump")) P.StopWatch((int)P.Vars["mod.pump"]);
foreach (var id in new[] { "probe.mod.client", "probe.mod.net", "probe.mod.server" }) new Harmony(id).UnpatchSelf();
var left = Harmony.GetAllPatchedMethods()
    .SelectMany(m => Harmony.GetPatchInfo(m).Owners.Where(o => o.StartsWith("probe.")).Select(o => o + ":" + m.Name)).ToArray();
foreach (var k in P.Vars.Keys.Where(k => k.StartsWith("mod.") || k.StartsWith("cmp.")).ToList()) P.Vars.TryRemove(k, out _);
return "left=" + left.Length + " " + string.Join(",", left);
```
客户端、服务端各跑一次。之后用 `P.DisconnectedClients()` 与被测 mod 自己的状态命令核对，再 `/plugin/unload`。
