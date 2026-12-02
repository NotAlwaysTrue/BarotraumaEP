# 客户端, 界面和游戏对象

客户端上常用的做法和可直接改用的片段: 操作界面, 把现象读成数字, 生成和摆放物品. 除特别说明外都是客户端 `/eval`, 并假设已有进行中的回合.

片段里的物品标识符 (`steel`, `steelcabinet` 等) 都是原版物品. 要读写某个插件的类型时用 `P.Type` / `P.Get` / `P.Call` 反射, 不要直接写它的类型名 (原因见 [../Experience.md](../Experience.md)).

## 做法

### 调用和脚本组织

- `/eval` 返回的 JSON 里有 `output` 数组 (eval 期间的控制台输出, 常有大量 `Created ...` 行) 和 `resultType`; `/input` 的返回里有很大的 `input` 字段. 包装脚本先把它们过滤掉再看.
- `P.Vars` 是并发字典, 可以用 `TryGetValue` / `TryRemove`. 跨多次 eval 传 `Item`, `Hull` 引用就存在这里, 只在同一回合内用, 回合结束前 `P.Vars.Clear()`.
- 长时间的循环放在调用端脚本里, 不要写成一个长 eval. eval 片段保持 "一次动作, 立即返回".
- 增量读错误日志: `/log?since=<上次的 lastSeq>&errors=1`. 取当前末尾序号用 `/log?since=999999999&max=1`, 读返回的 `lastSeq`.
- 被踢或崩溃时探针可能答不了. 需要知道进程是否还活着, 在调用端另开一个循环定时记录进程的 pid 和内存.
- 验证设置类功能要对三处: 界面上显示的值, 内存里的值 (mod 自己的命令或反射), 落盘的配置文件. 三处一致才算通过.
- `/mods` 切换前后各存一份返回值, 测完对比, 确认只动了预期的 mod. `/mods` 默认会写 `config_player.xml`, 先备份.
- 启用了的插件 mod 也可能 `pluginLoaded: false`, 先看 `/mods` 里这个字段再测.
- 重载后立即测的固定顺序: `/plugin/unload?name=X`, `/waitlog?contains=unloaded after&timeout=15000`, `/plugin/load?name=X`, eval 设状态, 动作, 立刻读.

### 输入和坐标

- 传送后让相机立刻到位: `me.TeleportTo(pos)`, `me.AnimController.ResetPullJoints()`, `Screen.Selected.Cam.UpdateTransform(true)`, 再用 `cam.WorldToScreen(item.WorldPosition)` 算屏幕坐标 (见 "传送到物品旁并算屏幕坐标").
- 点世界里的物品前先读 `me.FocusedItem` 和 `me.CanInteractWith(item, out _, false)`. 不想用鼠标就直接 `item.TryInteract(me, forceSelectKey: true)`.
- 单帧的 `key E` 偶尔选不中. 更稳的写法: 先 `move X Y` 和 `wait`, 再 `down E` / `wait 0.2` / `up E`.
- 滚动列表: `scroll N X Y`, 正数向上, 负数向下. 滚轮只作用于鼠标下的元素, 所以要带坐标. 日志会写 `under mouse: ...`, 不是列表就说明位置不对. 验证时读最外层 `GUIListBox` 的 `BarScroll` (内层的小列表不可滚, 读到 0 会误判).
- 下拉框不要写死坐标: `/ui?type=DropDown` 取中心点点开, 再 `clickui 选项文字`.
- 拖拽: `down left`, `wait 0.2`, 分几次 `move` (每次后 `wait 0.1`), `up left`. 中间至少要有一个过渡点.
- `/ui` 的输出用脚本压成一行一个元素 (类型, rect, 文字前几十个字, 是否可点击, 选中状态) 再看.
- 运行时改键位: `cfg.KeyMap = cfg.KeyMap.WithBinding(InputType.Attack, new KeyOrMouse(Keys.F))` 再 `GameSettings.SetCurrentConfig(cfg)`. 先把原值存起来, 测完改回.

### 把现象读成数字

- 输入焦点: `GUI.KeyboardDispatcher.Subscriber`, `as GUITextBox` 后读 `.Text`. 控制台是否被弹出: `DebugConsole.IsOpen`.
- 屏幕提示: `GUI.messages.Select(m => m.Text)`. 发一条用 `GUI.AddMessage("x", GUIStyle.TextColorNormal, 3.0f)`, 每轮前 `GUI.messages.Clear()`.
- 统计某个方法被调用的次数: eval 里不能声明类型, 用静态局部函数做 Harmony 前缀, 计数放进 `P.Vars` 里的字典, 可以按对象分组. (`P.EveryFrame` 不适合按对象分组.)
- 帧率和各段耗时: `GameMain.PerformanceCounter` (见 "读帧率和各段耗时"). 不知道成员名时用反射列 `GetMembers()`.
- 电网: 反应堆的 `Temperature`, `Load`; 所有 `Powered` 的 `Voltage` 分档计数; `PowerContainer.Charge`. 关反应堆要同时写 `PowerOn`, `AutoTemp`, `FissionRate`, `TurbineOutput`.
- 氧气和水: 把舱室氧气设成 `Volume * 0.2f` 再读 `OxygenPercentage`; 灌水后同时读两个舱的水量和中间那个 `Gap` 的 `Open`.
- 角色是否被停用: 读 `Character.Enabled`.

### 游戏 API

- 生成物品: `Entity.Spawner.AddItemToSpawnQueue(prefab, pos, (Submarine)null)`. 传 `null` 时要强制转成 `Submarine`, 否则重载有歧义. 预制体用 `ItemPrefab.Find(null, "steel".ToIdentifier())` 或 `ItemPrefab.Prefabs["steel"]`. 生成在下一帧才发生.
- 嵌套生成: `AddItemToSpawnQueue(prefab, character.Inventory, onSpawned: it => { ...再往 it.OwnInventory 生成... })`.
- 把物品装到手里: `inv.TryPutItem(item, me, new[]{ InvSlotType.RightHand, InvSlotType.LeftHand }, true, true)`. 先把手上的东西放回: `TryPutItem(held, me, new[]{ InvSlotType.Any }, true, true)`. 穿戴到指定部位用 `TryPutItem(it, inv.FindLimbSlot(InvSlotType.Head), true, false, me)`.
- 往指定格塞物品: `container.OwnInventory.TryPutItem(item, slotIndex, false, true, me)`, 失败就 `item.Remove()`.
- 打开某个容器或机器的界面: `me.SelectedItem = item`, 再用 `/input` 点界面. 关掉用 `me.SelectedItem = null`.
- 拆解机的输入栏: `Deconstructor.InputContainer.Inventory.AllItems`.
- 生成角色用 `P.SpawnChar`. 直接调 `Character.Create` 时有 11 个位置参数, 先用反射看签名, 不要凭印象排顺序.
- 搬动角色: `c.AnimController.SetPosition(FarseerPhysics.ConvertUnits.ToSimUnits(worldPos), false)`.
- 不等游戏触发, 直接测某个 Harmony 前缀: 把参数造好, 反射 `Invoke`, 看它返回的 "是否运行原方法".
- 按名字取别的程序集里的类型: `P.Type("命名空间.类型")`; 读私有静态字段和调私有静态方法用 `P.Get` / `P.Call`. 调带缓存的方法前先清它的缓存.
- 某条命令对客户端是否放行: `DebugConsole.IsCommandPermitted("命令".ToIdentifier(), GameMain.Client)` (见 "读客户端权限").
- 服务端找 `P.ConnectLocal()` 连上的客户端的角色: `Character.CharacterList.First(c => c.Name == "ProbeClient")` (这是 `P.ConnectLocal` 的默认名字), 或 `GameMain.Server.ConnectedClients.First().Character`.
- 长时间测试时不想让被测角色死掉: 服务端 `ch.GodMode = true`.

### 制造机和分解机

- 服务端不经界面开始制造: 反射调私有的 `StartFabricating`, 取消调 `CancelFabricating` (见 "驱动制造机和分解机"). 签名拿不准时按参数类型填值.
- 客户端走真实界面路径: 先 `TryInteract` 打开, 再 `P.Call(fab, "SelectItem", P.Me, recipe, null)` 和 `P.Call(fab, "StartButtonClicked", null, null)`.
- 分解机: 物品放进 `InputContainer.Inventory` 后调 `d.SetActive(true, me)` 才开始.
- 找配方用扫表: 遍历 `ItemPrefab.Prefabs` 的 `FabricationRecipes`, 按 `SuitableFabricatorIdentifiers`, `RequiredItems` 筛.
- 物品的界面没出来时, 一次读齐 `SelectedItem`, `FocusedItem`, `CanInteractWith(item)`.

### 战役界面

- 没有 NPC 也能打开战役的商店和升级界面: `cm.ShowCampaignUI = true; cm.CampaignUI.SelectTab(CampaignMode.InteractionType.Store)` (见 "打开战役商店和升级界面").
- 联机里给角色发钱: 服务端 `client.Character.Wallet.Give(5000)`.

## 配方

### 读帧率和各段耗时

用途: 对比开关某个功能前后的帧率和各段耗时. 只适用于客户端; EP 服务端的模块耗时用 `/ep/window` (见 [../EP.md](../EP.md)).

```csharp
var pc = GameMain.PerformanceCounter;
string F(string id) => pc.GetAverageElapsedMillisecs(id).ToString("0.000");
return new {
  fps = pc.AverageFramesPerSecond.ToString("0.0"),
  fps1m = pc.AverageFramesPerSecondInPastMinute.ToString("0.0"),
  items = Item.ItemList.Count,
  updMs = F("Update"), drawMs = F("Draw"),
  itemsMs = F("Update:MapEntity:Items"), miscMs = F("Update:MapEntity:Misc"),
  ids = string.Join("|", pc.GetSavedIdentifiers.Take(14))   // 还有哪些 id 可读
};
```

### 传送到物品旁并算屏幕坐标

用途: 为后面的 `/input` (移鼠标, 按键, 点界面) 准备准确坐标. 前置: 潜艇内的回合.

```csharp
var me = P.Me;
var t = Item.ItemList.Where(i => i.Prefab.Identifier == "statusmonitor" && i.Submarine != null && i.ParentInventory == null)
        .OrderBy(i => Vector2.Distance(i.WorldPosition, me.WorldPosition)).First();
me.TeleportTo(t.WorldPosition + new Vector2(0, -30));
me.AnimController.ResetPullJoints();
Screen.Selected.Cam.UpdateTransform(true);                    // 不等相机跟随
var sp = Screen.Selected.Cam.WorldToScreen(t.WorldPosition);  // 之后 /input: move sp.X sp.Y
P.Vars["tgtItem"] = t;
return new { id = t.ID, screen = sp.ToString(), comps = t.Components.Select(c => c.GetType().Name).ToList() };
```

```csharp
// 下一个 eval: 确认真的对准了
var me = P.Me; var t = (Item)P.Vars["tgtItem"];
return new { focused = me.FocusedItem?.Prefab.Identifier.Value, mouse = PlayerInput.MousePosition.ToString(),
  canInteract = me.CanInteractWith(t, out var _x, false), inWater = me.InWater };
```

### 手持容器并打开柜子界面

用途: 测背包和柜子之间的转移, 堆叠这类需要真实界面的行为. 前置: 单人测试回合 (联机里物品要在服务端生成, 见 [Network.md](Network.md) 的 "服务端批量生成并放入容器").

```csharp
var me = P.Me;
var cab = Item.ItemList.First(i => i.Prefab.Identifier == "steelcabinet");
me.TeleportTo(cab.WorldPosition + new Vector2(0, -40));
Item mk(string id) => new Item(ItemPrefab.Prefabs[id], me.WorldPosition - me.Submarine.Position, me.Submarine);   // 位置是相对潜艇的坐标
var tb = mk("toolbox");
foreach (var id in new[]{ "wrench", "screwdriver", "steel", "steel", "plastic" })
  tb.OwnInventory.TryPutItem(mk(id), null, new List<InvSlotType>{ InvSlotType.Any }, true);
me.Inventory.TryPutItem(tb, me, new List<InvSlotType>{ InvSlotType.RightHand, InvSlotType.LeftHand }, true);
me.SelectedItem = cab;                  // 打开柜子界面
// 往第 5 格连续塞 60 个, 测溢出:
// int ok = 0; for (int k = 0; k < 60; k++) { var it = mk("steel"); if (cab.OwnInventory.TryPutItem(it, 5, false, true, me)) ok++; else it.Remove(); }
return new { held = me.HeldItems.Select(i => i.Prefab.Identifier.Value).ToList() };
```

之后点界面上的按钮. 坐标先用 `/ui` 取, 联机时用按下, 等待, 抬起:

```
move <x> <y>
wait 0.3
down left
wait 0.15
up left
wait 2
```

### 把界面布局读成数字

用途: 判断暂停菜单里的控件有没有越界, 重叠, 被禁用; 读屏幕提示和输入焦点. 前置: 暂停菜单已打开 (`key Escape`).

```csharp
var pm = GUI.PauseMenu; if (pm == null) return "no pause menu";
var all = pm.GetAllChildren().ToList();
var btns = all.OfType<GUIButton>().Where(b => b.Visible).ToList();
int overlaps = 0;
for (int i = 0; i < btns.Count; i++) for (int j = i + 1; j < btns.Count; j++)
  if (btns[i].Rect.Intersects(btns[j].Rect)) overlaps++;
var ticks = all.OfType<GUITickBox>()
  .Select(t => new { text = t.Text.Value, rect = t.Rect.ToString(), t.Enabled, t.Selected, tip = t.ToolTip.SanitizedValue }).ToList();
return new {
  open = GUI.PauseMenuOpen, pmBottom = pm.Rect.Bottom,
  bottomMargin = pm.Rect.Bottom - btns.Max(b => b.Rect.Bottom),
  heights = btns.Select(b => b.Rect.Height).Distinct(), overlaps, ticks,
  toasts = GUI.messages.Select(m => m.Text).ToList(),
  typingIn = GUI.KeyboardDispatcher.Subscriber?.GetType().Name, console = DebugConsole.IsOpen };
```

### 读客户端权限

用途: 验证需要权限的命令或功能在普通玩家那里被拦住. 前置: 联机客户端 (`P.ConnectLocal()`). 管理员和降权后各跑一次.

```csharp
var c = GameMain.Client; var me = c.MyClient;
bool Ok(string cmd) => DebugConsole.IsCommandPermitted(cmd.ToIdentifier(), c);
return new { owner = c.IsServerOwner, perms = me.Permissions.ToString(),
  cmds = me.PermittedConsoleCommands.Select(x => x.ToString()).ToArray(),
  kick = Ok("kick"), spawnitem = Ok("spawnitem") };
```

降权用 `P.SimulateNonAdmin()`, 还原用 `P.SimulateNonAdmin(false)`. 它只改客户端内存; 要让服务器也按普通玩家处理, 见 [Network.md](Network.md) 的 "服务端撤销某个客户端的权限".

### 逐个调用所有重载

用途: 确认某个补丁对一个方法的所有重载都生效. 例子是 "调用 `ThrowError` 后控制台有没有弹出".

```csharp
var res = new List<object>();
res.Add(new { overloads = typeof(DebugConsole).GetMethods().Where(m => m.Name.StartsWith("ThrowError"))
  .Select(m => m.Name + "(" + string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name)) + ")").ToList() });
void Try(string label, Action a) {
  DebugConsole.IsOpen = false;                       // 每次先复位, 才能看调用后的变化
  string err = null;
  try { a(); } catch (Exception e) { err = e.GetType().Name + ": " + e.Message; }
  res.Add(new { label, after = DebugConsole.IsOpen, err });
}
Try("ThrowError(str)", () => DebugConsole.ThrowError("[T] plain"));
Try("ThrowError(str,ex)", () => DebugConsole.ThrowError("[T] ex", new Exception("x")));
Try("ThrowErrorOnce", () => DebugConsole.ThrowErrorOnce("T-once-" + Guid.NewGuid(), "[T] once"));
return res;
```

### 读聊天记录和屏幕提示

用途：验证聊天命令、系统提示、`GUI.AddMessage`。前置：客户端在回合里。
```csharp
// 聊天框最近两条（含带子控件的消息）
return ChatBox.GetChatBox().chatBox.Content.Children
    .Select(c => (c as GUITextBlock)?.Text?.SanitizedValue
        ?? string.Join("|", c.GetAllChildren().OfType<GUITextBlock>().Select(t => t.Text.SanitizedValue)))
    .TakeLast(2).ToList();
```
```csharp
// 屏幕提示（几秒就消失）：先开 watcher，再触发，再读
int id = P.EveryFrame(() => P.Messages(), seconds: 6, name: "msgs_" + Environment.TickCount);
GUI.AddMessage("probe hint test", Color.Yellow, 2f);
return id;          // 稍后 P.Watch(id) 或 GET /watch?id=
```
发聊天用 `/input` 的 `chat 文字`。

### 驱动制造机和分解机

用途：不点 UI 让制造机开始/取消制造，或让分解机开工，并读状态。
前置：场景里有 Fabricator/Deconstructor 且有电。

```csharp
// 服务端：反射调用私有开始/取消，按参数类型自动填值
var fabItem = Entity.FindEntityByID(<ID>) as Item; var fab = fabItem.GetComponent<Fabricator>();
var ch = Character.CharacterList.First(c => c.Name == "<测试角色名>");
var rec = ItemPrefab.Find(null, "wrench".ToIdentifier()).FabricationRecipes.Values.First();
var mi = typeof(Fabricator).GetMethod("StartFabricating", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
mi.Invoke(fab, mi.GetParameters().Select(p => p.ParameterType == typeof(FabricationRecipe) ? (object)rec : p.ParameterType == typeof(Character) ? (object)ch : p.ParameterType == typeof(bool) ? (object)true : null).ToArray());
return new { state = fab.State.ToString(), volt = fabItem.GetComponent<Powered>()?.Voltage,
  input = fab.inputContainer.Inventory.AllItems.Select(i => i.Prefab.Identifier.Value).ToList(),
  output = fab.OutputContainer.Inventory.AllItems.Select(i => i.Prefab.Identifier.Value).ToList(),
  timeLeft = P.Get(fab, "timeUntilReady") };
```

```csharp
// 客户端：真实 UI 路径
P.Me.SelectedItem = null;
var ok = fabItem.TryInteract(P.Me, ignoreRequiredItems: true, forceSelectKey: true);
var recipe = ItemPrefab.Find(null, "wrench".ToIdentifier()).FabricationRecipes.Values.First();
P.Call(fab, "SelectItem", P.Me, recipe, null); P.Call(fab, "StartButtonClicked", null, null);
```

分解机：`di.GetComponent<Deconstructor>().InputContainer.Inventory.TryPutItem(物品, null, new List<InvSlotType>{InvSlotType.Any}, true)` 放料，再 `d.SetActive(true, me)`。

### 打开战役商店和升级界面

用途：联机战役里直接测商店/升级相关补丁，或在 UI 里读按钮状态。前置：战役回合内，客户端在站内/有 `CampaignUI`。
```csharp
var cm = GameMain.GameSession.Campaign;
cm.ShowCampaignUI = true;
cm.CampaignUI.SelectTab(CampaignMode.InteractionType.Store);
return cm.CampaignUI.SelectedTab.ToString();
```
```csharp
// 读商店界面私有状态
var cm = GameMain.GameSession.Campaign; var st = cm.CampaignUI?.Store;
var pf = ItemPrefab.Find(null, "steel".ToIdentifier());
var sub = (List<PurchasedItem>)P.Get(st, "itemsToSellFromSub");
return $"tab={cm.CampaignUI.SelectedTab} storeTab={P.Get(st, "activeTab")} sellSub={sub.FirstOrDefault(p => p.ItemPrefab == pf)?.Quantity ?? 0}";
```
```csharp
// 升级界面购买按钮的状态（逐帧观察）
int id = P.EveryFrame(() => {
  var cm = GameMain.GameSession.Campaign; var us = cm.CampaignUI?.UpgradeStore; string btn = "none";
  if (cm.ShowCampaignUI && us?.ItemInfoFrame != null) {
    GUIComponent root = us.ItemInfoFrame; while (root.Parent != null) root = root.Parent;
    var bs = root.GetAllChildren().OfType<GUIButton>().Where(b => b.UserData?.ToString() == "BuyButton" && b.Visible).ToList();
    btn = bs.Count == 0 ? "none" : string.Join(",", bs.Select(b => b.Enabled ? "E" : "D"));
  }
  return btn; }, seconds: 8, name: "upg_" + Environment.TickCount);
return id;
```
关闭：`cm.ShowCampaignUI = false`。给角色发钱：服务端 `client.Character.Wallet.Give(5000)`。

### `/input` 常用片段

用途：操作界面时反复用到的几组输入。
前置：客户端在回合里，坐标取自 `/ui` 或 `P.ToScreen`。

```
# 拖拽：按下、两个中间点、再松开
move <x1> <y1>
wait 0.3
down left
wait 0.2
move <xm> <ym>
wait 0.2
move <x2> <y2>
wait 0.3
up left

# 组合键 + 双击；多个修饰键就先各自 down
move <x> <y>
down LeftAlt
wait 0.2
dblclick <x> <y>
wait 0.5
up LeftAlt

# 清空输入框后输入
click <输入框x> <输入框y>
key Back 0.1
key Back 0.1
type steel
wait 1.2

# 右键长按后松开；误开暂停菜单时先 clickui 回到游戏
clickui 回到游戏
move <x> <y>
down right
wait 2
up right
release
```
