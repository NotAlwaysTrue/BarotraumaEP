# 插件卸载和泄漏

插件卸不干净, 或者断线后旧对象不释放时, 怎么定位是谁拉住了它.

`/plugin/unload` 返回的 `verification` 是什么, eval 遗留物怎么影响卸载, 见 [../Helpers.md](../Helpers.md). 要读某个插件的类型时按名字反射, 不要直接写它的类型名.

## 做法

### 怎么定位

- 顺序: 先 `/plugin/unload` 看 `verification.suspects`, 排除 eval 遗留物. 还卸不掉, 就在运行中的进程里用 `P.RefPath` 从候选的静态 root 逐个找 (见 "从静态 root 找持有链"). 再不行, 对进程抓内存转储, 用 `dotnet-dump` 的 `gcroot` 找强引用链.
- 一次只给 `P.RefPath` 一个 root, 哪个返回非空链哪个就是持有者. 多个 root 混在一起, 链就说不清.
- eval 里取到的目标对象, 返回前置 null (`c = null;`), 否则 eval 的局部变量自己就拉住它. 目标用 `WeakReference` 存, 不要把强引用放进 `P.Vars`.
- 找 "已卸载但还在内存里" 的旧程序集, 和 Harmony 的空条目: 见 "查旧程序集和 Harmony 空条目". 空条目可以不靠被测插件的补丁复现: 给被测类型的方法挂一个无害的后缀再 `UnpatchSelf()`, `GetAllPatchedMethods()` 仍会列出它, 补丁数是 0.
- 转储里主线程的栈能直接指认死锁. 例如主线程停在 `GC._WaitForPendingFinalizers`, 就是有人在主线程等终结器.
- 想确认 eval 遗留物会被自动释放: 往 `P.Vars` 放一个插件类型的对象和一个普通值, 起一个读插件类型的 `P.EveryFrame`, 卸载后看哪些被清掉了.
- 服务端控制台的 `kick 名字` 之后会追问原因, 要紧跟着再发一条 `/cmd` 作为回答 (见 "踢人后确认旧 GameClient 被回收").

## 配方

### 从静态 root 找持有链

用途：被踢/掉线后插件卸不干净，定位旧对象的持有链。前置：客户端已连过服；在断开**之前**存弱引用；断开后 `GC.Collect()` 若 `TryGetTarget` 还有值，才继续。
```csharp
// 断开前：
P.Vars["wr"] = new WeakReference<GameClient>(GameMain.Client);
// 断开并 GC 之后：
GC.Collect();
var wr = (WeakReference<GameClient>)P.Vars["wr"];
if (!wr.TryGetTarget(out var c)) return (object)"collected";
var roots = new Dictionary<string, object> {
  ["KeyboardDispatcher"] = GUI.KeyboardDispatcher, ["NetLobbyScreen"] = GameMain.NetLobbyScreen,
  ["ServerListScreen"] = GameMain.ServerListScreen, ["MainMenuScreen"] = GameMain.MainMenuScreen,
  ["ModDownloadScreen"] = GameMain.ModDownloadScreen, ["GameScreen"] = GameMain.GameScreen,
  ["Coroutines"] = typeof(CoroutineManager).GetField("Coroutines", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null),
  ["MessageBoxes"] = GUIMessageBox.MessageBoxes, ["Character.CharacterList"] = Character.CharacterList,
  ["Item.ItemList"] = Item.ItemList, ["Screen.Selected"] = Screen.Selected, ["GUI.updateList"] = GUI.updateList,
};
var r = roots.ToDictionary(kv => kv.Key, kv => kv.Value == null ? "null" : P.RefPath(kv.Value, c, 10, 300000, 3000));
c = null;   // 局部变量也会拉住
return r;
```
完整脚本：[Scripts/LeakRoots/roots.cs](Scripts/LeakRoots/roots.cs)，单路径版 `lobbypath.cs`（两个都用内部 `ClientTracker.gone` 取弱引用）。`P.RefPath(root, target, maxDepth, maxNodes, maxMs)` 的实现在 `CSharp/Shared/Retention.cs`。`P.Vars` 里存 `WeakReference` 不会拉住对象；另外 [Helpers.md](../Helpers.md) 里的 `P.DisconnectedClients("程序集名")` 已把这一步做成现成接口，先用它，不够再用本配方扩大 root 集合。

### 查旧程序集和 Harmony 空条目

用途：`/plugin/unload` 报 `could not be fully unloaded` 后做二次确认；不靠被测插件复现 Harmony 残留。前置：已调用过卸载；被测类型名已知。
```csharp
// A. 旧程序集 / 正在卸载的插件
GC.Collect();
var old = AppDomain.CurrentDomain.GetAssemblies()
    .Where(a => a.GetName().Name == "被测程序集名" && !PluginLoader.LoadedPlugins.Any(lp => lp.Assembly == a)).Count();
var unloading = PluginLoader.UnloadedPlugins.Select(u => u.PluginInfoFile.ContentPackage.Name + " unloading=" + u.IsUnloading).ToList();
// B. 这个类型的方法上还有没有 Harmony 条目（owner/补丁数）
var t = P.Type("被测命名空间.被测类型");
var left = Harmony.GetAllPatchedMethods().Where(m => m.DeclaringType == t)
    .Select(m => m.Name + " patches=" + Harmony.GetPatchInfo(m).Postfixes.Count).ToList();
return new { old, unloading, left };
```
复现残留（给被测类型的方法挂无害 postfix 再 `UnpatchSelf`，然后再跑 B 段）：
```csharp
var t = P.Type("被测命名空间.被测类型");
var h = new Harmony("probe.residue");
var post = new HarmonyMethod(typeof(System.Threading.Thread).GetMethod("MemoryBarrier", Type.EmptyTypes));
var m = t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).First(x => x.Name == "Update");   // 换成被测类型上存在的方法
h.Patch(m, postfix: post);
h.UnpatchSelf();
return Harmony.GetPatchInfo(m).Postfixes.Count;   // 0，但 GetAllPatchedMethods 仍列出 m
```
B 段对一个新进程最有意义；用过 eval 补丁的会话里数字会含 eval 的东西。

### 断线后对象是否被回收

用途：确认断线/卸载后客户端对象、实体事件管理器和插件物品没有被旧引用拉住。
前置：联机中。

```csharp
// 断线前
P.Vars["wr.client"] = new WeakReference(GameMain.Client);
P.Vars["wr.eem"] = new WeakReference(GameMain.Client.EntityEventManager);
var item = Item.ItemList.FirstOrDefault(i => i.Components.Any(c => c.GetType().Name == "<组件类型名>"));
P.Vars["wr.item"] = new WeakReference(item);
return "set item=" + item?.ID;
```

```csharp
// P.Disconnect() 之后
for (int i = 0; i < 3; i++) { GC.Collect(); }       // 不要调 WaitForPendingFinalizers
return $"client alive={((WeakReference)P.Vars["wr.client"]).IsAlive} eem alive={((WeakReference)P.Vars["wr.eem"]).IsAlive} item alive={((WeakReference)P.Vars["wr.item"]).IsAlive} GameMain.Client null={GameMain.Client == null}";
```

不要把 `item` 局部变量留在 `P.Vars` 里，只存 `WeakReference`；原版被踢后旧 `GameClient` 的已知拉住路径见 [Usage.md 的已知限制](../Usage.md#已知限制)。

### 踢人后确认旧 GameClient 被回收

用途：验证断线/被踢后的释放路径。前置：客户端已连上本机服务器。
```powershell
$ls = Seq client
Cmd server 'kick ProbeClient' | Out-Null
Cmd server '<踢出原因>' | Out-Null           # 第二条 /cmd 是控制台追问的"原因"
& $P client /waitlog -Query "contains=<断开后会出现的日志>&since=$ls&timeout=15000" -TimeoutSec 25
Start-Sleep 3
"ping: " + ((& $P client /ping | ConvertFrom-Json).msSinceLastTick)          # 主线程没卡
"state: " + ((& $P client /state | ConvertFrom-Json) | % { "$($_.screen) connected=$($_.network.connected)" })
"disc: [" + (Eb client 'GC.Collect(); return string.Join(",", P.DisconnectedClients().Cast<object>().Select(x=>x.ToString()));') + "]"
```
重连：`Eb client 'return P.ConnectLocal();'`，等 12 秒，再读 client `/state` 与 server `/state`。不要在这里写 `GC.WaitForPendingFinalizers()`。

`Eb`, `Cmd`, `Seq` 这几个函数见 [Scripting.md](Scripting.md) 的 "脚本骨架和辅助函数".
