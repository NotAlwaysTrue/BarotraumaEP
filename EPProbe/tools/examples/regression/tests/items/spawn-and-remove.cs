// test: Items queued with P.Spawn exist on the next frame and can be removed again
// side: client
// needs: round

//// step
// Spawning goes through the game's spawn queue, so the items do not exist yet when this step returns.
return P.Spawn("steel", P.Me.WorldPosition, 2);

//// step wait=0.5
var ids = P.LastSpawned;
var items = ids.Select(id => P.ById(id) as Item).Where(i => i != null && !i.Removed).ToList();
P.Vars["example.spawned"] = ids;
if (ids.Count != 2 || items.Count != 2) { return $"FAIL: queued 2, LastSpawned has {ids.Count}, alive {items.Count}"; }
if (items.Any(i => i.Prefab.Identifier != "steel")) { return "FAIL: wrong prefab: " + string.Join(",", items.Select(i => i.Prefab.Identifier.Value)); }
// Clean up through the remove queue (also the right way in multiplayer).
foreach (var item in items) { Entity.Spawner.AddItemToRemoveQueue(item); }
return "removing";

//// step wait=0.5
var spawned = (List<ushort>)P.Vars["example.spawned"];
P.Vars.TryRemove("example.spawned", out _);
int left = spawned.Count(id => P.ById(id) is Item i && !i.Removed);
return left == 0 ? "PASS" : $"FAIL: {left} spawned item(s) still exist after removal";
