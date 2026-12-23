// test: EP: a handheld itemfinder spawned through the spawn queue (simulation thread) straight into the character's hand does not crash the HUD before its GUI exists, and gets its search bar once it does
// side: client
// needs: round

//// step
// The spawn queue runs on the simulation thread: the itemfinder's GUI is built later on the main thread, but its HUD is drawn as soon as it is held.
DebugConsole.IsOpen = false;   // an open console pauses the single player simulation
var ch = Character.Controlled;
if (ch == null) { return "FAIL: no controlled character"; }
var held = ch.HeldItems.ToList();
foreach (var h in held) { h.Drop(ch); }
P.Vars["ep.itemfinder.held"] = held;
var ids = new System.Collections.Concurrent.ConcurrentQueue<ushort>();
P.Vars["ep.itemfinder.ids"] = ids;
Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs.First(p => p.Identifier == "handhelditemfinder"), ch.Inventory, null, null, it => ids.Enqueue(it.ID),
    spawnIfInventoryFull: true, ignoreLimbSlots: false, slot: InvSlotType.RightHand);
return $"queued (dropped {held.Count} held items)";

//// step wait=2
// Before the fix the client crashed here (NullReferenceException in MiniMap.AddToGUIUpdateList on the main thread).
var ch = Character.Controlled;
var ids = (System.Collections.Concurrent.ConcurrentQueue<ushort>)P.Vars["ep.itemfinder.ids"];
var held = (List<Item>)P.Vars["ep.itemfinder.held"];
P.Vars.TryRemove("ep.itemfinder.ids", out _);
P.Vars.TryRemove("ep.itemfinder.held", out _);
var item = ids.Select(id => P.ById(id) as Item).FirstOrDefault(i => i != null && !i.Removed);
string result;
if (item == null) { result = "FAIL: the itemfinder was not spawned"; }
else
{
    var m = item.GetComponent<MiniMap>();
    if (!ch.HeldItems.Contains(item)) { result = "FAIL: the itemfinder is not in the character's hand"; }
    else if (m.GuiPending || P.Get(m, "searchBar") == null) { result = $"FAIL: search bar still missing 2 s after spawning (GuiPending={m.GuiPending})"; }
    else { result = "PASS: held, GUI built with the search bar"; }
    item.Drop(ch);
    Entity.Spawner.AddItemToRemoveQueue(item);
}
foreach (var h in held.Where(h => !h.Removed)) { ch.Inventory.TryPutItem(h, ch, new List<InvSlotType> { InvSlotType.RightHand, InvSlotType.LeftHand }); }
return result;
