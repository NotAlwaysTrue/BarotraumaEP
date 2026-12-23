using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using Barotrauma;

namespace EPProbe;

/// <summary>
/// EP only: one measuring window at a time. Begin and End run on the main thread; in between, Sample runs once per
/// update step from the post-update hook. Reports per-module timings (server), Hull/Gap path counts with fallback
/// reasons, RunParallel batches and (threads=true) the threads that ran the parallel iterations.
/// </summary>
internal static class EPWindow
{
    public static bool Active { get; private set; }
    private static bool trackThreads;
    private static long startStamp;
    private static double startGameTime;
    private static long steps;
    private static EPParallel.PathStats hullStart, gapStart;
    private static Dictionary<string, EPParallel.SiteStats> sitesStart;
    private static EPHooks.Snapshot hooksStart;
    private static JsonObject lanesStart;
#if SERVER
    private static long[] startTotals, startCounts, prevTotals, prevCounts, maxStep, curTotals, curCounts;
#endif

    public static string Begin(bool threads)
    {
        string note = Active ? "previous window discarded; " : "";
        Active = true;
        trackThreads = threads;
        startStamp = Stopwatch.GetTimestamp();
        startGameTime = Timing.TotalTime;
        steps = 0;
        hullStart = EPParallel.Hulls.Clone();
        gapStart = EPParallel.Gaps.Clone();
        sitesStart = EPParallel.SitesSnapshot();
        hooksStart = EPHooks.Take();
        lanesStart = EPThreads.ComputeLanes();
        // EP's own decisions replace the probe's after-the-fact recheck.
        EPParallel.Explain = !EPHooks.Decisions;
        if (threads) { EPParallel.ClearThreadsSeen(); }
        EPParallel.TrackThreads = threads;
#if SERVER
        int n = EPTimings.Count;
        startTotals = new long[n]; startCounts = new long[n];
        prevTotals = new long[n]; prevCounts = new long[n];
        curTotals = new long[n]; curCounts = new long[n];
        maxStep = new long[n];
        EPTimings.Cumulative(startTotals, startCounts);
        Array.Copy(startTotals, prevTotals, n);
        Array.Copy(startCounts, prevCounts, n);
#endif
        return note + "window started" + (threads ? " (tracking RunParallel threads)" : "");
    }

    /// <summary>Post-update hook, main thread.</summary>
    public static void Sample()
    {
        if (!Active) { return; }
        steps++;
#if SERVER
        EPTimings.Cumulative(curTotals, curCounts);
        for (int i = 0; i < curTotals.Length; i++)
        {
            if (curCounts[i] > prevCounts[i]) { maxStep[i] = Math.Max(maxStep[i], curTotals[i] - prevTotals[i]); }
        }
        (prevTotals, curTotals) = (curTotals, prevTotals);
        (prevCounts, curCounts) = (curCounts, prevCounts);
#endif
    }

    public static JsonObject End()
    {
        if (!Active) { return new JsonObject { ["ok"] = false, ["error"] = "no window running (P.EP.BeginWindow / GET /ep/window)" }; }
        double seconds = (Stopwatch.GetTimestamp() - startStamp) / (double)Stopwatch.Frequency;
        var o = new JsonObject
        {
            ["wallSeconds"] = Math.Round(seconds, 3),
            ["gameSeconds"] = Math.Round(Timing.TotalTime - startGameTime, 3),
            ["updateSteps"] = steps,
            ["stepsPerSecond"] = seconds > 0 ? Math.Round(steps / seconds, 2) : null,
            ["roundRunning"] = GameMain.GameSession?.IsRunning ?? false,
            ["hullWaterBatch"] = EPParallel.Hulls.Since(hullStart),
            ["gapBatch"] = EPParallel.Gaps.Since(gapStart),
            ["forced"] = new JsonObject { ["hull"] = EPParallel.HullMode.ToString(), ["gap"] = EPParallel.GapMode.ToString() },
            ["runParallel"] = EPParallel.SitesSince(sitesStart, windowMax: true),
            ["computeLanes"] = new JsonObject { ["start"] = lanesStart, ["end"] = EPThreads.ComputeLanes() },
        };
        if (trackThreads) { o["parallelThreads"] = EPParallel.ThreadsSeen(); }
        if (EPHooks.Decisions)
        {
            AddDecisions((JsonObject)o["hullWaterBatch"], EPHooks.DecisionsSince(hull: true, hooksStart));
            AddDecisions((JsonObject)o["gapBatch"], EPHooks.DecisionsSince(hull: false, hooksStart));
        }
        else
        {
            ((JsonObject)o["hullWaterBatch"])["serialReasonsSource"] = "probe (rechecked after the step)";
            ((JsonObject)o["gapBatch"])["serialReasonsSource"] = "probe (rechecked after the step)";
        }
        if (EPHooks.Lanes) { o["computeThreads"] = EPHooks.LanesSince(hooksStart); }
        if (EPHooks.PatchExecutor) { o["patchExecutor"] = EPHooks.PatchExecutorSince(hooksStart); }
#if SERVER
        var endTotals = new long[EPTimings.Count];
        var endCounts = new long[EPTimings.Count];
        EPTimings.Cumulative(endTotals, endCounts);
        o["modules"] = EPTimings.Describe(startTotals, startCounts, endTotals, endCounts, maxStep);
        o["modulesNote"] = "GameMain.PerformanceCounter, made independent of its once-a-second Drain. avgMs = total / samples; maxStepMs = largest single update step. " +
            "Update covers the whole step incl. post-update hooks (this probe's work, e.g. /eval) and lags one step behind the others.";
#endif
        Active = false;
        EPParallel.Explain = false;
        EPParallel.TrackThreads = false;
        return o;
    }

    private static void AddDecisions(JsonObject path, JsonObject ep)
    {
        var reasons = (JsonObject)ep["serialReasons"];
        if (path["forcedSerialSteps"]?.GetValue<long>() is long forced and > 0) { reasons["forced-serial"] = forced; }
        ep.Remove("serialReasons");
        path["serialReasons"] = reasons;
        path["serialReasonsSource"] = "ep";
        foreach (var kv in ep.ToList())
        {
            ep.Remove(kv.Key);
            path["ep" + char.ToUpperInvariant(kv.Key[0]) + kv.Key[1..]] = kv.Value;
        }
    }

    public static void Reset()
    {
        Active = false;
        EPParallel.Explain = false;
        EPParallel.TrackThreads = false;
    }
}
