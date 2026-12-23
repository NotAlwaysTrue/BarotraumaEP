// test: EP: a reactor spawned already broken through the spawn queue (simulation thread, GUI built later on the main thread) does not crash, and its sliders show its rates once the GUI exists
// side: client
// needs: round

//// step
// The spawn queue runs on the simulation thread: the reactor's GUI does not exist yet when it gets its first update.
DebugConsole.IsOpen = false;   // an open console pauses the single player simulation
var ch = Character.Controlled;
if (ch == null) { return "FAIL: no controlled character"; }
var ids = new System.Collections.Concurrent.ConcurrentQueue<ushort>();
P.Vars["ep.reactorspawn.ids"] = ids;
var pos = ch.Submarine != null ? ch.Position : ch.WorldPosition;
Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs.First(p => p.Identifier == "reactor1"), pos, ch.Submarine, 0f, null, it =>
{
    // a broken reactor keeps these rates, so the sliders have something to show
    var r = it.GetComponent<Reactor>();
    r.FissionRate = 60f; r.TurbineOutput = 40f;
    ids.Enqueue(it.ID);
});
return "queued";

//// step wait=2
// Before the fix the client crashed here (NullReferenceException in the reactor's broken update).
var ids = (System.Collections.Concurrent.ConcurrentQueue<ushort>)P.Vars["ep.reactorspawn.ids"];
P.Vars.TryRemove("ep.reactorspawn.ids", out _);
var item = ids.Select(id => P.ById(id) as Item).FirstOrDefault(i => i != null && !i.Removed);
if (item == null) { return "FAIL: the reactor was not spawned"; }
var r = item.GetComponent<Reactor>();
string result;
if (r.FissionRateScrollBar == null || r.TurbineOutputScrollBar == null) { result = $"FAIL: sliders still missing 2 s after spawning (GuiPending={r.GuiPending})"; }
else if (Math.Abs(r.FissionRateScrollBar.BarScroll - r.FissionRate / 100f) > 0.01f || Math.Abs(r.TurbineOutputScrollBar.BarScroll - r.TurbineOutput / 100f) > 0.01f)
{
    result = $"FAIL: sliders {r.FissionRateScrollBar.BarScroll:0.00}/{r.TurbineOutputScrollBar.BarScroll:0.00}, rates {r.FissionRate:0}/{r.TurbineOutput:0}";
}
else { result = $"PASS: condition {item.Condition:0}, sliders {r.FissionRateScrollBar.BarScroll:0.00}/{r.TurbineOutputScrollBar.BarScroll:0.00}"; }
Entity.Spawner.AddItemToRemoveQueue(item);
return result;
