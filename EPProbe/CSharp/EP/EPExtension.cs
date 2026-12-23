using System;
using System.Text.Json.Nodes;
using System.Threading;
using Barotrauma;

namespace EPProbe;

/// <summary>EP-specific additions: routes under /ep and the P.EP helpers. See docs/EP.md.</summary>
internal sealed class EPExtension : IProbeExtension
{
    public string Help => @"GET  /ep                           (GET or POST) EP overview: threads (ThreadManager, CoreWorkers, patch executor), forced modes, Hull/Gap batch
                                   path counts since load, RunParallel batches since load, thresholds and the current workload.
GET  /ep/window?ms=3000&threads=0  (GET or POST) measure a window (not on the main thread while waiting, max 120000 ms): update steps, per-module
                                   timings (server: avg / max per step, independent of the perf monitor's Drain), Hull/Gap steps
                                   parallel vs serial with the serial reasons, RunParallel batches; threads=1 also lists the
                                   threads that ran parallel iterations. With EP's hooks (Debug, or Release with EPPROBE): EP's own
                                   serial reasons, per compute thread load and the patch executor's cost.
POST /ep/force?hull=auto|parallel|serial&gap=auto|parallel|serial
                                   force the Hull water / Gap batch path (parallel = checkWorkload:false, still subject to the
                                   safety checks; serial = skip the batch). Omitted = unchanged. Returns previous and current.
               eval: P.EP.Status() P.EP.Threads() P.EP.BeginWindow(threads) P.EP.EndWindow() P.EP.Force(hull, gap)
                     P.EP.Workload() P.EP.Stress(...) P.EP.Compare(steps, seed) (server, probe-started sandbox only). docs/EP.md";

    public void Init(ProbePlugin plugin)
    {
        EPHooks.Detect();
        EPParallel.Install(plugin.Harmony);
#if SERVER
        EPTimings.Install(plugin.Harmony);
#endif
    }

    public void Update() => EPWindow.Sample();

    public void Dispose()
    {
        EPWindow.Reset();
        EPParallel.Reset();
    }

    public (int Status, JsonNode Body)? Handle(ProbePlugin plugin, Request r)
    {
        // Read routes take GET or POST: tools/probe.ps1 only defaults to GET for the built-in read routes.
        bool read = r.Method is "GET" or "POST";
        switch (r.Path)
        {
            case "/ep" when read:
                return Routes.Ok(Routes.Main(plugin, r, P.EP.Status));
            case "/ep/window" when read:
            {
                int ms = Math.Clamp(r.GetInt("ms", 3000), 0, 120000);
                bool threads = r.GetBool("threads");
                Routes.Main(plugin, r, () => EPWindow.Begin(threads));
                Thread.Sleep(ms);
                return Routes.Ok(Routes.Main(plugin, r, EPWindow.End));
            }
            case "/ep/force" when r.Method == "POST":
            {
                JsonNode result = Routes.Main(plugin, r, () => P.EP.Force(r.Get("hull"), r.Get("gap")));
                return (result is JsonObject o && o["ok"]?.GetValue<bool>() == false ? 400 : 200, Routes.Ok(result).Item2);
            }
            default:
                return null;
        }
    }
}

public static partial class P
{
    /// <summary>EP-only readouts and helpers (EPProbe). See docs/EP.md.</summary>
    public static class EP
    {
        /// <summary>Overview: threads, forced modes, path counts and RunParallel batches since load, thresholds, workload.</summary>
        public static JsonObject Status()
        {
            var o = new JsonObject
            {
                ["patchesInstalled"] = EPParallel.Installed,
                ["patchError"] = EPParallel.InstallError,
                ["forced"] = new JsonObject { ["hull"] = EPParallel.HullMode.ToString(), ["gap"] = EPParallel.GapMode.ToString() },
                ["windowActive"] = EPWindow.Active,
                ["epHooks"] = EPHooks.Describe(),
                ["threads"] = EPThreads.Snapshot(),
                ["sinceLoad"] = new JsonObject
                {
                    ["hullWaterBatch"] = EPParallel.Hulls.Since(null),
                    ["gapBatch"] = EPParallel.Gaps.Since(null),
                    ["runParallel"] = EPParallel.SitesSince(null, windowMax: false),
                    ["note"] = "serialReasons are only collected during windows; with EP's hooks they are EP's own, see /ep/window",
                },
                ["thresholds"] = EPParallel.ThresholdsJson(),
                ["workload"] = EPParallel.Workload(),
            };
#if SERVER
            o["modulesSinceLoad"] = EPTimings.SinceLoad();
#endif
            return o;
        }

        public static JsonObject Threads() => EPThreads.Snapshot();

        public static JsonObject Workload() => EPParallel.Workload();

        /// <summary>Start a measuring window (ends with EndWindow; read per update step by the post-update hook).
        /// threads: also record which threads run the RunParallel iterations (wraps each batch's body).</summary>
        public static string BeginWindow(bool threads = false) => EPWindow.Begin(threads);

        public static JsonObject EndWindow() => EPWindow.End();

        /// <summary>Force the batch paths: "auto" (EP decides), "parallel" (checkWorkload: false; the safety checks
        /// still apply), "serial" (the batch is skipped). null leaves a path unchanged. Restorable with Force("auto", "auto").</summary>
        public static JsonObject Force(string hull = null, string gap = null)
        {
            var previous = new JsonObject { ["hull"] = EPParallel.HullMode.ToString(), ["gap"] = EPParallel.GapMode.ToString() };
            try
            {
                EPParallel.Mode h = EPParallel.ParseMode(hull, EPParallel.HullMode);
                EPParallel.Mode g = EPParallel.ParseMode(gap, EPParallel.GapMode);
                EPParallel.HullMode = h;
                EPParallel.GapMode = g;
            }
            catch (ArgumentException e)
            {
                return new JsonObject { ["ok"] = false, ["error"] = e.Message };
            }
            return new JsonObject
            {
                ["previous"] = previous,
                ["current"] = new JsonObject { ["hull"] = EPParallel.HullMode.ToString(), ["gap"] = EPParallel.GapMode.ToString() },
            };
        }

#if SERVER
        /// <summary>Stress scene for the Hull/Gap batch (probe-started sandbox round only): extraSubs copies of subName
        /// (default: the main sub's design) next to the main sub; it then acts on every loaded submarine (incl. the level's
        /// ruins, beacon, outposts): freeze = static bodies (they stay at their depth), openDoors, breach = fraction of wall sections broken (0..1, deterministic selection),
        /// flood = water per hull as a fraction of its volume (up to 1.05).</summary>
        public static JsonObject Stress(int extraSubs = 0, float flood = 1f, float breach = 0.5f, bool openDoors = true, bool freeze = true, string subName = null)
            => EPScene.Stress(extraSubs, flood, breach, openDoors, freeze, subName);

        /// <summary>Serial vs parallel water simulation from the same state, offline in this call (probe-started sandbox
        /// round only). The world's Hull/Gap state is restored afterwards.</summary>
        public static JsonObject Compare(int steps = 60, int seed = 1) => EPScene.Compare(steps, seed);
#endif
    }
}
