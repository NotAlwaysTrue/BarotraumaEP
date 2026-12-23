// test: EP: a terminal spawned through the spawn queue (simulation thread, GUI built later on the main thread) that gets clear_text before its GUI exists does not crash, and its GUI is built with the filler block
// side: client
// needs: round

//// step
// The spawn queue runs on the simulation thread: the terminal's GUI does not exist yet right after it is created.
DebugConsole.IsOpen = false;   // an open console pauses the single player simulation
var ch = Character.Controlled;
if (ch == null) { return "FAIL: no controlled character"; }
var ids = new System.Collections.Concurrent.ConcurrentQueue<ushort>();
P.Vars["ep.terminalclear.ids"] = ids;
var pos = ch.Submarine != null ? ch.Position : ch.WorldPosition;
Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs.First(p => p.Identifier == "terminal"), pos, ch.Submarine, null, null, it =>
{
    ids.Enqueue(it.ID);
    // the same call a wire makes when a signal arrives
    var clear = it.GetComponent<ConnectionPanel>().Connections.First(c => c.Name == "clear_text");
    Connection.SendSignalIntoConnection(new Signal("1", source: it), clear);
});
return "queued";

//// step wait=2
// Before the fix the client crashed here (NullReferenceException in Terminal.CreateFillerBlock on the simulation thread).
var ids = (System.Collections.Concurrent.ConcurrentQueue<ushort>)P.Vars["ep.terminalclear.ids"];
P.Vars.TryRemove("ep.terminalclear.ids", out _);
var item = ids.Select(id => P.ById(id) as Item).FirstOrDefault(i => i != null && !i.Removed);
if (item == null) { return "FAIL: the terminal was not spawned"; }
var t = item.GetComponent<Terminal>();
var historyBox = P.Get(t, "historyBox") as GUIListBox;
var filler = P.Get(t, "fillerBlock") as GUIComponent;
string result;
if (t.GuiPending || historyBox == null) { result = $"FAIL: GUI still missing 2 s after spawning (GuiPending={t.GuiPending})"; }
else if (filler == null || !historyBox.Content.Children.Contains(filler)) { result = "FAIL: the history box has no filler block"; }
else { result = $"PASS: GUI built, filler block in place ({historyBox.Content.CountChildren} entries)"; }
Entity.Spawner.AddItemToRemoveQueue(item);
return result;
