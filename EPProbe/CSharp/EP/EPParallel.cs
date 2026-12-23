using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;

namespace EPProbe;

/// <summary>
/// EP only. Which path the Hull/Gap water batch took each update step, why it fell back to the serial loop, forcing
/// either path, and every ThreadManager RunParallel batch (count, iterations, wall time, optionally the threads).
///
/// Patches (installed once in plugin Init, i.e. before any round, so the JIT inlining problem of patches made while
/// a round runs does not apply; both targets are large methods with exception handling, which the .NET 8 JIT never
/// inlines anyway):
///   HullGapUpdateBatch.TryUpdateHulls / TryUpdate   prefix + postfix: counts, reasons, forcing via checkWorkload
///   ThreadManager.WorkScope.RunParallel             prefix + postfix: per batch name counts and wall time
/// All of them run on the main thread (the caller of the batches), never inside a parallel section, so EP's
/// ParallelHarmonyPatches calls them inline (ShouldDispatchParallelPatch is false there). None of the targets is in
/// ModCompability's lists, so they do not disable the parallel paths.
/// Cost while idle: a few counter increments per update step. Fallback reasons and thread tracking cost more and are
/// only computed while a window (EPWindow) asks for them.
/// </summary>
internal static class EPParallel
{
    public enum Mode { Auto, Parallel, Serial }

    public static Mode HullMode = Mode.Auto;
    public static Mode GapMode = Mode.Auto;

    /// <summary>Compute a fallback reason for every serial step (EPWindow turns it on).</summary>
    public static bool Explain;
    /// <summary>Wrap RunParallel bodies to record which threads ran the iterations (EPWindow threads=1).</summary>
    public static volatile bool TrackThreads;
    /// <summary>Set while P.EP.Compare drives the batch itself: its calls are not counted.</summary>
    public static bool Suspended;

    public sealed class PathStats
    {
        public long Calls;
        public long Parallel;
        public long Serial;
        public long ForcedSerial;
        public long Forced;     // steps where checkWorkload was turned off by Force(parallel)
        public readonly Dictionary<string, long> Reasons = new Dictionary<string, long>();

        public PathStats Clone()
        {
            var c = new PathStats { Calls = Calls, Parallel = Parallel, Serial = Serial, ForcedSerial = ForcedSerial, Forced = Forced };
            foreach (var kv in Reasons) { c.Reasons[kv.Key] = kv.Value; }
            return c;
        }

        public JsonObject Since(PathStats start)
        {
            var reasons = new JsonObject();
            foreach (var kv in Reasons.OrderByDescending(kv => kv.Value))
            {
                long before = start != null && start.Reasons.TryGetValue(kv.Key, out long b) ? b : 0;
                if (kv.Value - before > 0) { reasons[kv.Key] = kv.Value - before; }
            }
            return new JsonObject
            {
                ["steps"] = Calls - (start?.Calls ?? 0),
                ["parallel"] = Parallel - (start?.Parallel ?? 0),
                ["serial"] = Serial - (start?.Serial ?? 0),
                ["forcedParallelSteps"] = Forced - (start?.Forced ?? 0),
                ["forcedSerialSteps"] = ForcedSerial - (start?.ForcedSerial ?? 0),
                ["serialReasons"] = reasons,
            };
        }
    }

    public sealed class SiteStats
    {
        public long Calls;
        public long Iterations;
        public long Ticks;
        public long MaxTicks;
        public SiteStats Clone() => (SiteStats)MemberwiseClone();
    }

    public sealed class ThreadSeen
    {
        public string Site;
        public int ManagedId;
        public string Name;
        public bool ComputeWorker;
        public bool ShouldDispatchParallelPatch;
        public bool OnPatchExecutor;
        public long Iterations;
    }

    public static readonly PathStats Hulls = new PathStats();
    public static readonly PathStats Gaps = new PathStats();
    private static readonly Dictionary<string, SiteStats> sites = new Dictionary<string, SiteStats>();
    private static readonly ConcurrentDictionary<(string, int), ThreadSeen> threadsSeen = new ConcurrentDictionary<(string, int), ThreadSeen>();

    public static bool Installed { get; private set; }
    public static string InstallError { get; private set; }

    // HullGapUpdateBatch's thresholds are private consts; read them by reflection so a rebuilt EP with new values is
    // reported correctly even before EPProbe is recompiled.
    public static readonly Dictionary<string, int> Thresholds = new Dictionary<string, int>();
    private static int T(string name, int fallback) => Thresholds.TryGetValue(name, out int v) ? v : fallback;

    public static void Install(Harmony harmony)
    {
        try
        {
            foreach (FieldInfo f in typeof(HullGapUpdateBatch).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
            {
                if (f.IsLiteral && f.FieldType == typeof(int)) { Thresholds[f.Name] = (int)f.GetRawConstantValue(); }
            }
            var self = typeof(EPParallel);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(HullGapUpdateBatch), nameof(HullGapUpdateBatch.TryUpdateHulls)),
                prefix: new HarmonyMethod(self, nameof(HullsPrefix)), postfix: new HarmonyMethod(self, nameof(HullsPostfix)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(HullGapUpdateBatch), nameof(HullGapUpdateBatch.TryUpdate)),
                prefix: new HarmonyMethod(self, nameof(GapsPrefix)), postfix: new HarmonyMethod(self, nameof(GapsPostfix)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ThreadManager.WorkScope), nameof(ThreadManager.WorkScope.RunParallel)),
                prefix: new HarmonyMethod(self, nameof(RunParallelPrefix)), postfix: new HarmonyMethod(self, nameof(RunParallelPostfix)));
            Installed = true;
        }
        catch (Exception e)
        {
            InstallError = e.GetBaseException().Message;
            throw;
        }
    }

    public static void Reset()
    {
        HullMode = GapMode = Mode.Auto;
        Explain = false;
        TrackThreads = false;
        Suspended = false;
    }

    // ---- Hull water batch ----

    private static bool HullsPrefix(HullGapUpdateBatch __instance, ref bool checkWorkload, ref bool __result, out int __state)
    {
        if (Suspended) { __state = 0; return true; }
        if (HullMode == Mode.Serial)
        {
            __state = -1;
            __result = false;
            return false;
        }
        if (HullMode == Mode.Parallel && checkWorkload)
        {
            checkWorkload = false;
            __state = -2;
            return true;
        }
        __state = checkWorkload ? __instance.hullRetryFrames : -3;
        return true;
    }

    private static void HullsPostfix(HullGapUpdateBatch __instance, bool __result, List<Hull> hulls, List<Gap> gaps, bool checkWorkload, int __state)
    {
        if (Suspended) { return; }
        PathStats s = Hulls;
        s.Calls++;
        if (__state == -1) { s.ForcedSerial++; }
        if (__state == -2) { s.Forced++; }
        if (__result) { s.Parallel++; return; }
        s.Serial++;
        if (Explain) { Count(s, HullReason(__instance, hulls, gaps, checkWorkload, __state)); }
    }

    private static string HullReason(HullGapUpdateBatch b, List<Hull> hulls, List<Gap> gaps, bool checkWorkload, int preRetry)
    {
        if (preRetry == -1) { return "forced-serial"; }
        int minHulls = checkWorkload ? T("MinimumHulls", 32) : 2;
        if (hulls.Count < minHulls) { return $"hulls<{minHulls}"; }
        if (HullGapUpdateBatch.GetSimulationScope() == null) { return "no-simulation-scope"; }
        if (checkWorkload && preRetry > 0 && b.hullRetryFrames == preRetry - 1) { return "retry-delay (substantial-jobs<2 recently)"; }
        if (checkWorkload)
        {
            int min = T("MinimumHullWaveSamples", 8192);
            if (ActiveWaveSamples(hulls, min) < min) { return $"active-wave-samples<{min}"; }
        }
        if (!ModCompability.CanRunHullUpdatesInParallel()) { return "mod-patches (ModCompability)"; }
        foreach (Hull h in hulls) { if (h == null || !h.CanBatchWaterUpdate) { return "hull-not-batchable (fire, flora, subclass)"; } }
        if (b.topology.Count == 0) { return "topology"; }
        return checkWorkload ? $"substantial-jobs<2 (jobs with >={T("MinimumWaveSamplesPerJob", 512)} samples)" : "non-empty-jobs<2";
    }

    // ---- Gap batch ----

    private static bool GapsPrefix(HullGapUpdateBatch __instance, ref bool checkWorkload, ref bool __result, out int __state)
    {
        if (Suspended) { __state = 0; return true; }
        if (GapMode == Mode.Serial)
        {
            __state = -1;
            __result = false;
            return false;
        }
        if (GapMode == Mode.Parallel && checkWorkload)
        {
            checkWorkload = false;
            __state = -2;
            return true;
        }
        __state = 0;
        return true;
    }

    private static void GapsPostfix(HullGapUpdateBatch __instance, bool __result, List<Hull> hulls, List<Gap> gaps, bool checkWorkload, int __state)
    {
        if (Suspended) { return; }
        PathStats s = Gaps;
        s.Calls++;
        if (__state == -1) { s.ForcedSerial++; }
        if (__state == -2) { s.Forced++; }
        if (__result) { s.Parallel++; return; }
        s.Serial++;
        if (Explain) { Count(s, GapReason(__instance, hulls, gaps, checkWorkload, __state)); }
    }

    private static string GapReason(HullGapUpdateBatch b, List<Hull> hulls, List<Gap> gaps, bool checkWorkload, int state)
    {
        if (state == -1) { return "forced-serial"; }
        int minGaps = checkWorkload ? T("MinimumGaps", 1536) : 2;
        if (gaps.Count < minGaps) { return $"gaps<{minGaps}"; }
        if (HullGapUpdateBatch.GetSimulationScope() == null) { return "no-simulation-scope"; }
        if (checkWorkload)
        {
            int min = T("MinimumFloodSources", 16);
            if (PendingFloodSources(gaps) < min) { return $"flood-sources<{min}"; }
        }
        if (!ModCompability.CanRunGapUpdatesInParallel()) { return "mod-patches (ModCompability)"; }
        foreach (Gap g in gaps) { if (g == null || !g.CanUpdateInParallel) { return "gap-not-parallel-safe (subclass or room/outside change)"; } }
        if (b.topology.Count == 0) { return "topology"; }
        if (b.groupCount < 2) { return "groups<2"; }
        return $"flood-work: fewer than 2 groups with floodSources>={T("MinimumFloodsPerGroup", 16)}";
    }

    private static void Count(PathStats s, string reason)
    {
        s.Reasons.TryGetValue(reason, out long n);
        s.Reasons[reason] = n + 1;
    }

    public static long ActiveWaveSamples(List<Hull> hulls, long stopAt = long.MaxValue)
    {
        long total = 0;
        foreach (Hull h in hulls)
        {
            total += h?.ActiveWaveSamples ?? 0;
            if (total >= stopAt) { break; }
        }
        return total;
    }

    public static int PendingFloodSources(List<Gap> gaps)
    {
        int n = 0;
        foreach (Gap g in gaps) { if (g?.HasPendingFloodPropagation == true) { n++; } }
        return n;
    }

    // ---- RunParallel (every site: hull water, gap simulation, server position updates, client texture compression) ----

    private static void RunParallelPrefix(string name, ref Action<int> action, out long __state)
    {
        __state = Stopwatch.GetTimestamp();
        if (TrackThreads && action != null)
        {
            Action<int> inner = action;
            string site = name ?? "?";
            action = index =>
            {
                Seen(site);
                inner(index);
            };
        }
    }

    private static void RunParallelPostfix(string name, int start, int end, long __state)
    {
        long ticks = Stopwatch.GetTimestamp() - __state;
        lock (sites)
        {
            string key = name ?? "?";
            if (!sites.TryGetValue(key, out SiteStats s)) { sites[key] = s = new SiteStats(); }
            s.Calls++;
            s.Iterations += Math.Max(0, end - start);
            s.Ticks += ticks;
            s.MaxTicks = Math.Max(s.MaxTicks, ticks);
        }
    }

    private static void Seen(string site)
    {
        Thread t = Thread.CurrentThread;
        ThreadSeen seen = threadsSeen.GetOrAdd((site, t.ManagedThreadId), _ => new ThreadSeen
        {
            Site = site,
            ManagedId = t.ManagedThreadId,
            Name = t.Name,
            ComputeWorker = CoreWorkers.IsComputeWorker,
            ShouldDispatchParallelPatch = ThreadManager.ShouldDispatchParallelPatch,
            OnPatchExecutor = ParallelPatchExecutor.OnExecutor,
        });
        Interlocked.Increment(ref seen.Iterations);
    }

    public static Dictionary<string, SiteStats> SitesSnapshot()
    {
        lock (sites) { return sites.ToDictionary(kv => kv.Key, kv => kv.Value.Clone()); }
    }

    public static JsonObject SitesSince(Dictionary<string, SiteStats> start, bool windowMax)
    {
        var o = new JsonObject();
        double msPerTick = 1000.0 / Stopwatch.Frequency;
        foreach (var kv in SitesSnapshot().OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            SiteStats b = start != null && start.TryGetValue(kv.Key, out SiteStats x) ? x : new SiteStats();
            long calls = kv.Value.Calls - b.Calls;
            if (calls <= 0 && start != null) { continue; }
            long ticks = kv.Value.Ticks - b.Ticks;
            o[kv.Key] = new JsonObject
            {
                ["batches"] = calls,
                ["iterations"] = kv.Value.Iterations - b.Iterations,
                ["totalMs"] = Math.Round(ticks * msPerTick, 3),
                ["avgMs"] = calls > 0 ? Math.Round(ticks * msPerTick / calls, 4) : null,
                // the max is kept since load; within a window it is only exact if the max happened in the window
                [windowMax ? "maxMsSinceLoad" : "maxMs"] = Math.Round(kv.Value.MaxTicks * msPerTick, 4),
            };
        }
        return o;
    }

    public static void ClearThreadsSeen() => threadsSeen.Clear();

    public static JsonArray ThreadsSeen()
    {
        var arr = new JsonArray();
        foreach (ThreadSeen s in threadsSeen.Values.OrderBy(s => s.Site, StringComparer.Ordinal).ThenBy(s => s.ManagedId))
        {
            arr.Add(new JsonObject
            {
                ["site"] = s.Site,
                ["managedThreadId"] = s.ManagedId,
                ["name"] = s.Name,
                ["computeWorker"] = s.ComputeWorker,
                ["shouldDispatchParallelPatch"] = s.ShouldDispatchParallelPatch,
                ["onPatchExecutor"] = s.OnPatchExecutor,
                ["iterations"] = Interlocked.Read(ref s.Iterations),
            });
        }
        return arr;
    }

    public static Mode ParseMode(string value, Mode current)
    {
        if (string.IsNullOrWhiteSpace(value)) { return current; }
        return value.Trim().ToLowerInvariant() switch
        {
            "auto" or "default" or "off" => Mode.Auto,
            "parallel" or "p" => Mode.Parallel,
            "serial" or "s" => Mode.Serial,
            _ => throw new ArgumentException($"mode must be auto, parallel or serial, got '{value}'"),
        };
    }

    /// <summary>Current workload against the thresholds (what the automatic path looks at). Main thread.</summary>
    public static JsonObject Workload()
    {
        List<Hull> hulls = Hull.HullList;
        List<Gap> gaps = Gap.GapList;
        long potential = 0;
        int notBatchable = 0;
        foreach (Hull h in hulls)
        {
            potential += h?.WaveY?.Length ?? 0;
            if (h == null || !h.CanBatchWaterUpdate) { notBatchable++; }
        }
        HullGapUpdateBatch b = MapEntity.hullGapUpdateBatch;
        return new JsonObject
        {
            ["hulls"] = hulls.Count,
            ["activeWaveSamples"] = ActiveWaveSamples(hulls),
            ["waveSamplesIfAllHullsHadWater"] = potential,
            ["hullsNotBatchable"] = notBatchable,
            ["gaps"] = gaps.Count,
            ["pendingFloodSources"] = PendingFloodSources(gaps),
            ["gapsNotParallelSafe"] = gaps.Count(g => g == null || !g.CanUpdateInParallel),
            ["modCompatibility"] = new JsonObject
            {
                ["hullsMayRunParallel"] = ModCompability.CanRunHullUpdatesInParallel(),
                ["gapsMayRunParallel"] = ModCompability.CanRunGapUpdatesInParallel(),
            },
            ["batchState"] = new JsonObject
            {
                ["topologyNodes"] = b.topology.Count,
                ["gapGroups"] = b.groupCount,
                ["hullJobs"] = b.hullJobs == null ? null : new JsonArray(b.hullJobs.Select(j => (JsonNode)j.Count).ToArray()),
                ["hullRetryFrames"] = b.hullRetryFrames,
                ["environmentProcessorCount"] = Environment.ProcessorCount,
            },
        };
    }

    public static JsonObject ThresholdsJson() => new JsonObject(Thresholds.OrderBy(kv => kv.Key, StringComparer.Ordinal)
        .Select(kv => KeyValuePair.Create(kv.Key, (JsonNode)kv.Value)));
}
