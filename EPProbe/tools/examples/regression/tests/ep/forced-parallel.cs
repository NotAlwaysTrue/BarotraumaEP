// test: EP: forcing the Hull/Gap water batch to the parallel path runs it on EP compute threads with no errors, and Force("auto") restores
// side: server
// needs: round

//// step
// A plain sandbox round is far below the automatic thresholds, so the batch normally stays serial.
// Force "parallel" calls it with checkWorkload: false; EP's safety checks (fire, flora, mod patches, topology) still apply.
P.Vars["ep.test.logSeq"] = ProbePlugin.Instance.Log.LastSeq;
P.EP.Force("parallel", "parallel");
return P.EP.BeginWindow(threads: true);

//// step wait=2
var w = P.EP.EndWindow();
string restored = P.EP.Force("auto", "auto")["current"].ToJsonString();
long seq = (long)P.Vars["ep.test.logSeq"];
P.Vars.TryRemove("ep.test.logSeq", out _);

var errors = ProbePlugin.Instance.Log.Since(seq, 5, out _, null, errorsOnly: true);
long hullSteps = w["hullWaterBatch"]["steps"].GetValue<long>(), hullParallel = w["hullWaterBatch"]["parallel"].GetValue<long>();
long gapSteps = w["gapBatch"]["steps"].GetValue<long>(), gapParallel = w["gapBatch"]["parallel"].GetValue<long>();
var threads = w["parallelThreads"].AsArray();
var notWorkers = threads.Where(t => !t["computeWorker"].GetValue<bool>() || !t["shouldDispatchParallelPatch"].GetValue<bool>()).ToList();

if (errors.Count > 0) { return "FAIL: errors logged: " + string.Join(" | ", errors.Select(e => e.Text)); }
if (hullSteps == 0) { return "FAIL: no update steps in 2 s (round paused or ended?)"; }
if (hullParallel != hullSteps) { return $"FAIL: hull batch parallel in {hullParallel}/{hullSteps} steps; serial reasons {w["hullWaterBatch"]["serialReasons"].ToJsonString()}"; }
// A disabled gap whose room/outside status changed never updates, so it stays "not parallel safe" and EP keeps the
// whole Gap batch serial even when forced (see gap-not-parallel-safe in docs/EP.md; GapNotParallelSafe when EP has
// the hooks). Tolerated here.
var staleDisabled = Gap.GapList.Where(g => !g.CanUpdateInParallel).ToList();
bool gapBlockedByDisabled = gapParallel == 0 && staleDisabled.Count > 0 && staleDisabled.All(g => g.IsDisabled)
    && w["gapBatch"]["serialReasons"].AsObject().All(kv => kv.Key.StartsWith("gap-not-parallel-safe") || kv.Key == "GapNotParallelSafe");
if (gapParallel != gapSteps && !gapBlockedByDisabled) { return $"FAIL: gap batch parallel in {gapParallel}/{gapSteps} steps; serial reasons {w["gapBatch"]["serialReasons"].ToJsonString()}"; }
if (threads.Count == 0) { return "FAIL: no RunParallel iterations were recorded"; }
if (notWorkers.Count > 0) { return "FAIL: parallel iterations outside an EP compute worker / parallel section: " + string.Join(", ", notWorkers.Select(t => t.ToJsonString())); }
if (restored != "{\"hull\":\"Auto\",\"gap\":\"Auto\"}") { return "FAIL: forced modes not restored: " + restored; }
string gapNote = gapBlockedByDisabled ? $" (gap batch kept serial by EP: {staleDisabled.Count} disabled gaps with a stale room/outside flag)" : "";
return $"PASS: hull {hullParallel}/{hullSteps} and gap {gapParallel}/{gapSteps} steps parallel{gapNote}, {threads.Count} (site, thread) pairs all on EP compute workers, no errors, modes back to auto";
