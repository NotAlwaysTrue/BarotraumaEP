# 联机和弱网

联机测试里的做法和片段: 用临时 Harmony 补丁模拟延迟, 限速和丢包; 两端状态对照; 服务端生成和清理; 断线后的泄漏检查. 前提是本机一个专用服务器加一个 `P.ConnectLocal()` 连上的客户端.

要读某个插件的类型时按名字反射 (`GetType().Name == "..."`, `P.Get`), 不要直接写它的类型名 (原因见 [../Experience.md](../Experience.md)).

## 做法

### 弱网和故障注入

- 弱网不需要外部工具, 全靠客户端的临时 Harmony 补丁. 延迟: 在 `LidgrenClientPeer.Send` 的前缀里把包入队, 到期再用 `__instance.Send` 补发. 丢包: 在接收处理器的前缀里 `return false`. 限速: 把处理器收到的数据入队, 按固定间隔用 `MethodInfo.Invoke` 放行.
- 补发和放行必须带 "重入旁路" 标志: 前缀里再调 `__instance.Send` 或处理器会重新进前缀, 所以先置 `bypass[0] = true`, 在 `finally` 里复位. 延迟前缀用 `Priority.First`, 限速前缀用 `Priority.Last`.
- "客户端弱网" 配方的延迟队列只在下一次 `Send` 被调用时才排空, 所以实际延迟有下限, 客户端不发包时队列会停住. 回合里客户端每帧都有上行包, 一般没问题. 限速的放行如果不想依赖发送节奏, 改用 `P.EveryFrame` 每帧按间隔放行.
- 丢掉 "携带某个客户端动作的那一个包": 先给组件的 `ClientEventWrite` 挂前缀, 读出这次事件的动作号, 命中就置位; 再给 `LidgrenClientPeer.Send` 挂前缀, 看到置位且 `deliveryMethod == Unreliable` 就丢掉并复位 (见 "丢弃指定的包"). 组件实体事件走不可靠包, 原版每 0.2 秒重发一次, 所以丢一个包测的是 "一次重发能不能补回".
- 注入脚本里读被测代码的字段时, 先找旧名字, 找不到再找新名字. 同一个脚本在修复前后都能跑, 才能做前后对照.
- 一个脚本加一个参数, 不要复制出一批只差一个数字的脚本. 参数用 `P.Vars` 传, 脚本里用 `ContainsKey` 判断并写默认值; 外面只改 `P.Vars` 再重复调同一个脚本.
- 测增量同步: 先一次追加大量种类, 造出分多块的传输; 再每次只追加 1 个, 观察增量. 比较时按数量总和, 不要按行数 (服务端可能有重复行, 客户端会合并).

### 两端状态对照

- 同一个 "字段快照" 函数在服务端和客户端各写一遍 (`object F(string n) => t.GetField(n, bf)?.GetValue(c)`), 各返回一行固定格式的文本, 字段一一对应, 几次测试可以直接对比 (见 "两端读同一状态").
- 服务端的 "订阅者" 这类字典用 `IDictionary` 遍历: 键是 `Client`, 值是插件的私有类型, 用 `P.Get(value, "属性名")` 读, 不需要引用插件类型.
- 判断服务端积压是不是网络层堵住了, 读 Lidgren 的发送窗口: `((LidgrenConnection)client.Connection).NetConnection.GetSendQueueInfo(NetDeliveryMethod.ReliableOrdered, 0, out int win, out int free)`.
- 客户端未确认的实体事件数: `GameMain.Client.EntityEventManager` 的私有列表 `events` 的 `Count`. 同帧连发多个请求后看它, 能直接看到积压.
- 数量守恒要把所有可能的位置加起来: 容器内, 角色背包 (递归, `FindAllItems(recursive: true)`), 手持的容器, 地上散落的 (距离内 `ParentInventory == null && Container == null`).
- 测 "走远后是否停止同步": 服务端 `P.TeleportTo` 把角色传走, 读服务端的订阅状态; 传回来再读.
- 加负对照: 测 "能找到存在的物品" 时, 同时找一个场景里没有的, 确认结果是 0.
- 两端集合的比较: 服务端把集合拼成字符串存进 `P.Vars`, 脚本取出来写进客户端的 `P.Vars`, 客户端用 `Except` 求差 (见 "比较两端集合的差异").

### 服务端生成和清理

- 联机里生成物品用 `Entity.Spawner.AddItemToSpawnQueue(prefab, pos, sub, onSpawned: ...)` 或 `P.Spawn`. 新实体的 ID 在回调里存进 `P.Vars`, 下一次 eval 才能用. 嵌套的 (物品放进箱子, 箱子放进手) 在回调里再排下一层.
- `new Item(...)` 只在单人里用. 联机服务端直接 `new Item` 不会同步给客户端.
- 服务端把物品放进角色手里: `ch.Inventory.TryPutItem(it, ch, new List<InvSlotType>{ InvSlotType.RightHand }, true)`, 在回调里做.
- 清理用 `Entity.Spawner.AddItemToRemoveQueue` (会同步删除), 不要直接 `Remove()`. 再按距离扫一遍地上散落的.

### 权限

- 让服务器也把某个客户端当普通玩家: 在服务端给 `Client.HasPermission` 挂内存后缀 (见 "服务端撤销某个客户端的权限"). `P.SimulateNonAdmin()` 只改客户端一侧.
- 命令被拒: 先看权限表里有没有这条命令, 再看命令有没有注册, 是哪个程序集注册的 (见 "命令被拒时的诊断").

### 收尾

- 自己挂的补丁, 每个用一个 `probe.<标签>.<端>` 形式的 Harmony id, `P.Vars` 的键也用统一前缀. 收尾: 每个 id `new Harmony(id).UnpatchSelf()`; 扫一遍 `GetPatchInfo(m).Owners` 里还有没有 `probe.` 开头的; 按前缀删 `P.Vars` 的键 (见 "记发包日志, 撤销补丁").
- 调试开关用 `P.Set(P.Type("<命名空间.类型>"), "<静态字段>", true)` 打开, 用完立即关.

## 配方

下面 C# 都是 `/eval` 片段, PowerShell 部分用 `tools/probe.ps1`. 带 `<...>` 的类型名, 方法名, 字段名是占位, 这样的片段只能当模板.

### 客户端弱网: 延迟和限速

用途：在客户端把上行包延迟 N 秒，并把某个接收处理器的消息按固定间隔放行，模拟高延迟/低带宽。
前置：已联机并进入回合；知道被测插件接收处理器（静态方法，一个参数）的类型和方法名。用反射取类型，不引用插件。


```csharp
var asm = AppDomain.CurrentDomain.GetAssemblies().Last(a => a.GetName().Name == "<插件程序集名>");
var tType = asm.GetType("<命名空间.类型>");
P.Vars["w.lat"] = new double[]{ 0.35 };        // 上行单向延迟（秒），0 = 关
P.Vars["w.bw"]  = new double[]{ 0, 0 };        // [放行间隔秒（0=不限）, 下次放行时刻]
P.Vars["w.latq"] = new Queue<(IWriteMessage m, DeliveryMethod d, bool c, double due)>();
P.Vars["w.bwq"] = new Queue<object>();
P.Vars["w.bypass"] = new bool[]{ false, false }; // [发送重入, 接收重入]
P.Vars["w.recv"] = AccessTools.Method(tType, "<接收处理器名>");
static bool LatPre(LidgrenClientPeer __instance, IWriteMessage msg, DeliveryMethod deliveryMethod, bool compressPastThreshold) {
  var by = (bool[])P.Vars["w.bypass"]; if (by[0]) return true;
  var bw = (double[])P.Vars["w.bw"]; var bq = (Queue<object>)P.Vars["w.bwq"];
  if (bq.Count > 0 && Timing.TotalTime >= bw[1]) {   // 搭在每次 Send 上放行被限速的接收消息
    var d = bq.Dequeue(); bw[1] = Timing.TotalTime + bw[0];
    by[1] = true; try { ((MethodInfo)P.Vars["w.recv"]).Invoke(null, new[]{ d }); } finally { by[1] = false; }
  }
  var lat = ((double[])P.Vars["w.lat"])[0];
  var q = (Queue<(IWriteMessage m, DeliveryMethod d, bool c, double due)>)P.Vars["w.latq"];
  if (lat <= 0 && q.Count == 0) return true;
  q.Enqueue((msg, deliveryMethod, compressPastThreshold, Timing.TotalTime + lat));
  by[0] = true;
  try { while (q.Count > 0 && q.Peek().due <= Timing.TotalTime) { var x = q.Dequeue(); __instance.Send(x.m, x.d, x.c); } } finally { by[0] = false; }
  return false;
}
static bool BwPre(object[] __args) {
  if (((bool[])P.Vars["w.bypass"])[1]) return true;
  if (((double[])P.Vars["w.bw"])[0] <= 0) return true;
  ((Queue<object>)P.Vars["w.bwq"]).Enqueue(__args[0]); return false;
}
var h = new Harmony("probe.w.net");
h.Patch(AccessTools.Method(typeof(LidgrenClientPeer), "Send"), prefix: new HarmonyMethod(((Func<LidgrenClientPeer, IWriteMessage, DeliveryMethod, bool, bool>)LatPre).Method){ priority = Priority.First });
h.Patch((MethodInfo)P.Vars["w.recv"], prefix: new HarmonyMethod(((Func<object[], bool>)BwPre).Method){ priority = Priority.Last });
return "ok";
```

调参：之后改 `P.Vars["w.lat"]` 里的数字和 `w.bw` 就能换档，用 `((double[])P.Vars["w.lat"])[0] = 0.2;`。收尾见 "记发包日志, 撤销补丁"。

### 丢弃指定的包

用途：精确丢"下一条"服务端下行，或丢"下一个携带某动作的客户端上行不可靠包"，测重发和确认逻辑。
前置：同 "客户端弱网: 延迟和限速"。

```csharp
var asm = AppDomain.CurrentDomain.GetAssemblies().Last(a => a.GetName().Name == "<插件程序集名>");
var tType = asm.GetType("<命名空间.类型>");
P.Vars["w.log"] = new List<string>();
P.Vars["w.drop"] = new int[]{ 0 };          // 丢掉接下来 N 条接收消息
P.Vars["w.dropAct"] = new int[]{ 0, 0 };    // [动作号, 次数]
P.Vars["w.arm"] = new bool[]{ false };
static void L(string s) => ((List<string>)P.Vars["w.log"]).Add($"{Timing.TotalTime:0.00} {s}");
static bool RecvPre(object[] __args) {
  var d = (int[])P.Vars["w.drop"];
  if (d[0] > 0) { d[0]--; L("recv DROP"); return false; }
  return true;
}
static void WritePre(object[] __args) {      // 取这次事件携带的动作号（字段名按被测代码）
  var ed = __args.Length > 1 ? __args[1] : null;
  var cd = ed?.GetType().GetField("ComponentData")?.GetValue(ed);
  var af = cd?.GetType().GetField("Action"); if (af == null) return;
  var da = (int[])P.Vars["w.dropAct"];
  if (da[1] > 0 && Convert.ToByte(af.GetValue(cd)) == da[0]) { da[1]--; ((bool[])P.Vars["w.arm"])[0] = true; }
}
static bool SendPre(IWriteMessage msg, DeliveryMethod deliveryMethod) {
  var arm = (bool[])P.Vars["w.arm"];
  if (arm[0] && deliveryMethod == DeliveryMethod.Unreliable) { arm[0] = false; L($"send DROP len={msg.LengthBytes}"); return false; }
  return true;
}
var h = new Harmony("probe.w.client");
h.Patch(AccessTools.Method(tType, "<接收处理器名>"), prefix: new HarmonyMethod(((Func<object[], bool>)RecvPre).Method));
h.Patch(AccessTools.Method(tType, "ClientEventWrite"), prefix: new HarmonyMethod(((Action<object[]>)WritePre).Method));
h.Patch(AccessTools.Method(typeof(LidgrenClientPeer), "Send"), prefix: new HarmonyMethod(((Func<IWriteMessage, DeliveryMethod, bool>)SendPre).Method));
return "ok";
```

用法：`((int[])P.Vars["w.drop"])[0] = 1;` 丢下一条；`var d = (int[])P.Vars["w.dropAct"]; d[0] = 16; d[1] = 1;` 丢下一个带动作 16 的上行包；`/eval` 读 `w.log` 并清空。

### 记发包日志, 撤销补丁

用途：记录每次 `Send`/`SendIngameUpdate` 的时刻和长度，测完彻底撤销并确认没有残留补丁。
前置：客户端已联机。

```csharp
// 挂
P.Vars["w.log"] = new List<string>();
static void SendLog(IWriteMessage msg, DeliveryMethod deliveryMethod) { var l = (List<string>)P.Vars["w.log"]; if (l.Count < 200) l.Add($"{Timing.TotalTime:0.000} send {deliveryMethod} len={msg.LengthBytes} b0={(msg.LengthBytes > 0 ? msg.Buffer[0] : 0)}"); }
static void IngameLog() { var l = (List<string>)P.Vars["w.log"]; if (l.Count < 200) l.Add($"{Timing.TotalTime:0.000} SendIngameUpdate"); }
var h = new Harmony("probe.w.log");
h.Patch(AccessTools.Method(typeof(LidgrenClientPeer), "Send"), postfix: new HarmonyMethod(((Action<IWriteMessage, DeliveryMethod>)SendLog).Method));
h.Patch(AccessTools.Method(typeof(GameClient), "SendIngameUpdate"), prefix: new HarmonyMethod(((Action)IngameLog).Method));
return "ok";
```

```csharp
// 撤（再次 eval）：UnpatchSelf、扫残留 owner、清 P.Vars
foreach (var id in new[]{ "probe.w.log", "probe.w.net", "probe.w.client" }) new Harmony(id).UnpatchSelf();
var left = Harmony.GetAllPatchedMethods().SelectMany(m => Harmony.GetPatchInfo(m).Owners.Where(o => o.StartsWith("probe.")).Select(o => o + ":" + m.Name)).ToArray();
foreach (var k in P.Vars.Keys.Where(k => k.StartsWith("w.")).ToList()) P.Vars.TryRemove(k, out _);
return "left=" + left.Length + " " + string.Join(",", left);
```

### 两端读同一状态

用途：用同一套反射读出组件私有字段，两端各出一行文本，并按日志序号比对两端事件。
前置：两端都在回合里；组件是插件里的类型（用名字找，不引用类型）。

```csharp
// 两端通用：按名字找组件，F(字段名) 读私有字段
var term = Entity.FindEntityByID((ushort)(int)P.Vars["termId"]) as Item;   // 客户端也可用 Item.ItemList 按 Prefab.Identifier 找
var c = term.Components.First(x => x.GetType().Name == "<组件类型名>");
var t = c.GetType(); var bf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
object F(string n) => t.GetField(n, bf)?.GetValue(c);
// 服务端：遍历 Dictionary<Client, 私有类型>
var subs = (System.Collections.IDictionary)F("<订阅字典字段>");
var sb = new List<string>();
foreach (System.Collections.DictionaryEntry e in subs) sb.Add(((Client)e.Key).Name + ":" + P.Get(e.Value, "<属性名>"));
return $"S t={Timing.TotalTime:0.0} count={F("<计数字段>")} subs=[{string.Join(";", sb)}]";
```

```powershell
$P = '<EPProbe>\tools\probe.ps1'; $D = '<放 .cs 片段的目录>'
function Ev($side, $file) { $r = (& $P $side /eval -BodyFile "$D\$file" | ConvertFrom-Json); if ($r.ok) { $r.result } else { 'ERR: ' + ($r.errors -join ' | ') + $r.error } }
function Eb($side, $body) { $r = (& $P $side /eval -Body $body | ConvertFrom-Json); if ($r.ok) { $r.result } else { 'ERR: ' + ($r.errors -join ' | ') + $r.error } }
function Seq($side) { (& $P $side /log -Query 'since=999999999&max=1' | ConvertFrom-Json).lastSeq }
function Lg($side, $since, $contains) { (& $P $side /log -Query "since=$since&max=2000&contains=$contains" | ConvertFrom-Json).messages | % { "$side#$($_.seq) $($_.text)" } }
```

用法：动作前 `$s0 = Seq server; $c0 = Seq client`，动作后 `Lg server $s0 '关键字'; Lg client $c0 '关键字'`。

### 比较两端集合的差异

用途：确认客户端与服务端看到的集合一致（行、物品、实体）。前置：两端 EPProbe 都在；由调用端的 PowerShell 脚本驱动。
服务端（把集合变成逗号串）：
```csharp
var term = Entity.FindEntityByID((ushort)(int)P.Vars["cmp.id"]) as Item;   // 被测物品的 ID 先存进 P.Vars
var c = term.Components.First(x => x.GetType().Name == "被测组件类名");   // 不引用插件类型
var items = (System.Collections.IEnumerable)SomeServerSideSnapshot(c);                // 按被测 mod 取
var ids = new List<string>(); foreach (var it in items) ids.Add((string)P.Get(it, "Identifier"));
P.Vars["cmp.sids"] = string.Join(",", ids); return ids.Count;
```
调用端脚本：
```powershell
$n = Ev server server_ids.cs
$s = Eb server 'return (string)P.Vars["cmp.sids"];'
Eb client ("P.Vars[`"cmp.sidsIn`"] = `"" + $s + "`"; return 1;") | Out-Null
"server n=$n; " + (Ev client client_diff.cs)
```
客户端：
```csharp
var c = P.ById((int)P.Vars["cmp.id"]) is Item t ? t.Components.First(x => x.GetType().Name == "被测组件类名") : null;
var rows = (System.Collections.IEnumerable)P.Get(c, "<客户端集合字段>");
var ids = new List<string>(); foreach (var r in rows) ids.Add((string)P.Get(r, "Identifier"));
var s = ((string)P.Vars["cmp.sidsIn"]).Split(',').ToList();
return $"missingOnClient=[{string.Join(",", s.Except(ids))}] extraOnClient=[{string.Join(",", ids.Except(s))}]";
```
`SomeServerSideSnapshot`、`<客户端集合字段>`、`Identifier` 换成被测 mod 自己的成员；客户端那段的被测物品 ID 要另外写进客户端的 `P.Vars["cmp.id"]`。要比总量时先列出行对象的成员再求和。比较前先等同步完成（`Start-Sleep 3` 之类）。

### 服务端批量生成并放入容器

用途：在联机服务端往某容器/终端里放 N 个同类或多种物品，并把新实体 ID 存起来给后续 eval 用。
前置：服务端回合中；测试角色在场（用名字或 `P.Char` 找）。

```csharp
var ch = Character.CharacterList.First(c => c.Name == "<测试角色名>");
var prefab = ItemPrefab.Find(null, "<容器标识符>".ToIdentifier());
int n = P.Vars.ContainsKey("w.fill") ? (int)P.Vars["w.fill"] : 3;     // 参数用 Vars 传
Entity.Spawner.AddItemToSpawnQueue(prefab, ch.WorldPosition + new Vector2(60, 0) - (ch.Submarine?.Position ?? Vector2.Zero), ch.Submarine, onSpawned: it => {
  P.Vars["termId"] = (int)it.ID;                                        // 下一帧才有，回调里存
  foreach (var id in new[]{ "steel", "plastic", "copper" }) {
    var pf = ItemPrefab.Find(null, id.ToIdentifier());
    for (int i = 0; i < n; i++) Entity.Spawner.AddItemToSpawnQueue(pf, it.OwnInventory);
  }
});
return "queued";
```

清旧的：`foreach (var old in Item.ItemList.Where(i => i.Prefab.Identifier == "<容器标识符>").ToList()) Entity.Spawner.AddItemToRemoveQueue(old);`。位置用"角色世界坐标 − 潜艇位置"，传错会把东西放到海里。

### 服务端撤销某个客户端的权限

用途：测"非管理员"路径。`P.SimulateNonAdmin()` 只改客户端内存，服务器仍认为是管理员；这里在服务端改判定。前置：服务端 eval，目标客户端名已知。
```csharp
static void NoPermPost(Client __instance, ClientPermissions permission, ref bool __result)
{ if (__instance.Name == "ProbeClient" && permission == ClientPermissions.ConsoleCommands) __result = false; }
var mi = MethodBase.GetCurrentMethod().DeclaringType.GetMethods(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
    .First(m => m.Name.Contains("NoPermPost"));
var h = new Harmony("probe.retest.noperm");
h.Patch(AccessTools.Method(typeof(Client), "HasPermission", new[] { typeof(ClientPermissions) }), postfix: new HarmonyMethod(mi));
var c = GameMain.Server.ConnectedClients.First(x => x.Name == "ProbeClient");
return "HasPermission(ConsoleCommands)=" + c.HasPermission(ClientPermissions.ConsoleCommands);
// 还原： new Harmony("probe.retest.noperm").UnpatchSelf();
```
完整脚本：[Scripts/Permissions/s_noperm.cs](Scripts/Permissions/s_noperm.cs)。不写任何设置/权限文件；测完必须 `UnpatchSelf`。

### 命令被拒时的诊断

用途：客户端控制台命令返回"not permitted"时，判断是权限表里没有、命令没注册，还是别的原因，并绕过去测命令逻辑。
前置：联机客户端（`P.ConnectLocal()` 的客户端是服务器所有者）；注意 `P.SimulateNonAdmin()` 才能复现普通玩家。

```csharp
// 权限表里有没有这条命令
var f = typeof(GameClient).GetField("permittedConsoleCommands", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
var l = (List<Identifier>)f.GetValue(GameMain.Client);
return new { n = l.Count, has = l.Any(x => x.Value.StartsWith("<命令前缀>")) };
```

```csharp
// 列出已注册的某前缀命令及其委托所属程序集
var cmds = (System.Collections.IEnumerable)typeof(DebugConsole).GetField("commands", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).GetValue(null);
var res = new List<string>();
foreach (var c in cmds) {
  var nv = c.GetType().GetField("Names")?.GetValue(c) ?? c.GetType().GetProperty("Names")?.GetValue(c);
  var n = nv is System.Collections.IEnumerable en ? string.Join("|", en.Cast<object>()) : c.ToString();
  if (n.Contains("<命令前缀>")) res.Add(n + " delegates=" + string.Join(",", c.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Select(x => x.GetValue(c)).OfType<Delegate>().Select(d => d.Method.DeclaringType?.Assembly.GetName().Name)));
}
return res;
```

旁路：用 `asm.GetType("<命名空间.类型>").GetMethod("<命令处理方法>", Static|NonPublic|Public).Invoke(null, new object[]{ new string[]{ "on" } })`。
