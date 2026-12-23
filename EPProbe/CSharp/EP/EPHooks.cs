using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Barotrauma;

namespace EPProbe;

/// <summary>
/// EP only: the read-only diagnostics hooks that EP builds with DEBUG or EPPROBE contain (#if DEBUG || EPPROBE in EP):
///   HullGapUpdateBatch.HullDecisions / GapDecisions   why each Hull/Gap batch step ran parallel or serial
///   ParallelPatchExecutor.Invocations / CallerTicks / RunTicks   forwarded patch callbacks and their cost
///   CoreWorkers lanes: Batches / Iterations / BusyTicks   per compute thread load
/// Found by reflection at plugin load, so the same EPProbe build also runs on EP builds without them (plain Release):
/// then the probe falls back to its own patches. Read on the main thread.
/// Do not call EP's Reset* methods for these while a window runs: the window reports differences.
/// </summary>
internal static class EPHooks
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static FieldInfo hullDecisions, gapDecisions, decisionCounts, decisionLast, decisionBlocker;
    private static string[] decisionNames;
    private static int parallelIndex = -1;
    private static FieldInfo invocations, callerTicks, runTicks;
    private static FieldInfo laneBatches, laneIterations, laneBusyTicks;

    public static bool Decisions => decisionCounts != null;
    public static bool PatchExecutor => runTicks != null;
    public static bool Lanes => laneBusyTicks != null;

    public static void Detect()
    {
        hullDecisions = typeof(HullGapUpdateBatch).GetField("HullDecisions", Instance);
        gapDecisions = typeof(HullGapUpdateBatch).GetField("GapDecisions", Instance);
        Type stats = hullDecisions?.FieldType;
        Type decision = typeof(HullGapUpdateBatch).Assembly.GetType("Barotrauma.HullGapBatchDecision");
        if (gapDecisions != null && stats != null && decision != null)
        {
            decisionCounts = stats.GetField("Counts", Instance);
            decisionLast = stats.GetField("Last", Instance);
            decisionBlocker = stats.GetField("LastBlockerId", Instance);
            decisionNames = Enum.GetNames(decision);
            parallelIndex = Array.IndexOf(decisionNames, "Parallel");
        }

        invocations = typeof(ParallelPatchExecutor).GetField("Invocations", Instance);
        callerTicks = typeof(ParallelPatchExecutor).GetField("CallerTicks", Instance);
        runTicks = invocations != null && callerTicks != null ? typeof(ParallelPatchExecutor).GetField("RunTicks", Instance) : null;

        Type lane = typeof(CoreWorkers).GetNestedType("Lane", BindingFlags.Public | BindingFlags.NonPublic);
        laneBatches = lane?.GetField("Batches", Instance);
        laneIterations = lane?.GetField("Iterations", Instance);
        laneBusyTicks = laneBatches != null && laneIterations != null ? lane.GetField("BusyTicks", Instance) : null;

    }

    public static JsonObject Describe() => new JsonObject
    {
        ["batchDecisions"] = Decisions,
        ["patchExecutor"] = PatchExecutor,
        ["computeThreads"] = Lanes,
        ["note"] = "EP's read-only hooks (EP built as Debug, or Release with EPPROBE). Without them the probe uses its own patches and recomputes serial reasons.",
    };

    // ---- snapshots for windows ----

    public sealed class Snapshot
    {
        public long[] Hull, Gap;
        public long Invocations, CallerTicks, RunTicks;
        public readonly Dictionary<int, (long Batches, long Iterations, long BusyTicks)> Lanes = new();
    }

    public static Snapshot Take()
    {
        var s = new Snapshot();
        if (Decisions)
        {
            s.Hull = (long[])Counts(hullDecisions).Clone();
            s.Gap = (long[])Counts(gapDecisions).Clone();
        }
        ThreadManager tm = ThreadManager.Current;
        if (tm == null) { return s; }
        if (PatchExecutor)
        {
            s.Invocations = (long)invocations.GetValue(tm.patches);
            s.CallerTicks = (long)callerTicks.GetValue(tm.patches);
            s.RunTicks = (long)runTicks.GetValue(tm.patches);
        }
        if (Lanes)
        {
            foreach (CoreWorkers.Lane lane in tm.workers.lanes)
            {
                int core = lane.Core.Id;
                s.Lanes[core] = ((long)laneBatches.GetValue(lane), (long)laneIterations.GetValue(lane), (long)laneBusyTicks.GetValue(lane));
            }
        }
        return s;
    }

    private static object Stats(FieldInfo path) => path.GetValue(MapEntity.hullGapUpdateBatch);
    private static long[] Counts(FieldInfo path) => (long[])decisionCounts.GetValue(Stats(path));

    /// <summary>EP's own serial reasons for one path since start (decision name: steps), the parallel steps it
    /// recorded and the last decision with the blocking hull or gap. Steps the probe forced serial skip the batch, so
    /// EP records nothing for them.</summary>
    public static JsonObject DecisionsSince(bool hull, Snapshot start)
    {
        FieldInfo path = hull ? hullDecisions : gapDecisions;
        long[] now = Counts(path);
        long[] before = hull ? start.Hull : start.Gap;
        var reasons = new JsonObject();
        long parallel = 0;
        foreach (int i in Enumerable.Range(0, now.Length).OrderByDescending(i => now[i] - before[i]))
        {
            long n = now[i] - before[i];
            if (n <= 0) { continue; }
            if (i == parallelIndex) { parallel = n; }
            else { reasons[decisionNames[i]] = n; }
        }
        object stats = Stats(path);
        ushort blocker = (ushort)decisionBlocker.GetValue(stats);
        return new JsonObject
        {
            ["serialReasons"] = reasons,
            ["parallelSteps"] = parallel,
            ["last"] = decisionLast.GetValue(stats).ToString(),
            ["lastBlockerId"] = blocker == Entity.NullEntityID ? null : blocker,
        };
    }

    public static JsonObject PatchExecutorSince(Snapshot start)
    {
        ThreadManager tm = ThreadManager.Current;
        if (tm == null || !PatchExecutor) { return null; }
        double ms = 1000.0 / Stopwatch.Frequency;
        long n = (long)invocations.GetValue(tm.patches) - start.Invocations;
        long caller = (long)callerTicks.GetValue(tm.patches) - start.CallerTicks;
        long run = (long)runTicks.GetValue(tm.patches) - start.RunTicks;
        return new JsonObject
        {
            ["forwardedCallbacks"] = n,
            ["callersWaitedMs"] = Math.Round(caller * ms, 3),
            ["executorRanMs"] = Math.Round(run * ms, 3),
            ["avgWaitUs"] = n > 0 ? Math.Round(caller * ms * 1000 / n, 2) : null,
        };
    }

    public static JsonArray LanesSince(Snapshot start)
    {
        ThreadManager tm = ThreadManager.Current;
        if (tm == null || !Lanes) { return null; }
        double ms = 1000.0 / Stopwatch.Frequency;
        var arr = new JsonArray();
        foreach ((int core, var now) in Take().Lanes.OrderBy(kv => kv.Key).Select(kv => (kv.Key, kv.Value)))
        {
            var before = start.Lanes.TryGetValue(core, out var b) ? b : default;
            long batches = now.Batches - before.Batches;
            if (batches <= 0) { continue; }
            arr.Add(new JsonObject
            {
                ["core"] = core,
                ["batches"] = batches,
                ["iterations"] = now.Iterations - before.Iterations,
                ["busyMs"] = Math.Round((now.BusyTicks - before.BusyTicks) * ms, 3),
            });
        }
        return arr;
    }
}
