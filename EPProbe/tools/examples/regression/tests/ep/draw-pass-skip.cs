// test: EP: an exception in the HUD draw pass while the simulation thread runs skips that pass once instead of crashing, and the next frames draw normally
// side: client
// needs: round

//// step
// Throw once from GUI.Draw (inside the HUD pass, between spriteBatch.Begin and End) on the next frame.
DebugConsole.IsOpen = false;   // an open console pauses the single player simulation
var skipped = typeof(GameScreen).GetProperty("SkippedDrawPasses", BindingFlags.Public | BindingFlags.Static);
if (skipped == null) { return "FAIL: GameScreen.SkippedDrawPasses not found (build without the draw pass guard)"; }
P.Vars["ep.drawskip.before"] = (int)skipped.GetValue(null);
P.Vars["ep.drawskip.arm"] = new int[] { 1 };
P.Vars["ep.drawskip.logSeq"] = ProbePlugin.Instance.Log.LastSeq;
static void ThrowOnce()
{
    var arm = (int[])P.Vars["ep.drawskip.arm"];
    if (System.Threading.Interlocked.Exchange(ref arm[0], 0) == 1) { throw new InvalidOperationException("ep.drawskip injected"); }
}
var h = new Harmony("ep.drawskip");
h.Patch(typeof(GUI).GetMethod("Draw", BindingFlags.Public | BindingFlags.Static), prefix: new HarmonyMethod(((Action)ThrowOnce).Method));
return "armed, simulation=" + GameMain.HasGameplaySimulation;

//// step wait=1
new Harmony("ep.drawskip").UnpatchSelf();
int before = (int)P.Vars["ep.drawskip.before"];
int after = GameScreen.SkippedDrawPasses;
P.Vars["ep.drawskip.after"] = after;
var arm = (int[])P.Vars["ep.drawskip.arm"];
if (arm[0] != 0) { return "FAIL: the injected exception never fired (GUI.Draw not reached?)"; }
if (after != before + 1) { return $"FAIL: expected 1 skipped draw pass, got {after - before}"; }
return "skipped once";

//// step wait=2
// No follow-up failures: the sprite batch and render target were reset.
int afterOne = (int)P.Vars["ep.drawskip.after"];
int now = GameScreen.SkippedDrawPasses;
long seq = (long)P.Vars["ep.drawskip.logSeq"];
var logged = ProbePlugin.Instance.Log.Since(seq, 50, out _, null, errorsOnly: false).Any(m => m.Text.Contains("ep.drawskip injected"));
foreach (var k in new[] { "ep.drawskip.before", "ep.drawskip.arm", "ep.drawskip.logSeq", "ep.drawskip.after" }) { P.Vars.TryRemove(k, out _); }
if (now != afterOne) { return $"FAIL: {now - afterOne} more draw passes were skipped after the injected one"; }
if (!logged) { return "FAIL: the skipped pass was not logged to the console"; }
return "PASS: one HUD pass skipped and logged, no further skips in 2 s";
