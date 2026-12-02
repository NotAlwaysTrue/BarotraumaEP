#if SERVER
using System;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Barotrauma;
using HarmonyLib;

namespace EPProbe;

/// <summary>
/// EP server only: per-module update timings from GameMain.PerformanceCounter (ServerPerformanceMetrics), made
/// independent of its periodic Drain.
///
/// Who drains: ServerPerformanceMonitor.PublishIfDue, on the main thread, after the update steps of a loop iteration,
/// at most once a second (also when the HTTP panel is disabled). Drain resets totals/counts/maxima to 0.
/// What we do: a prefix on ServerPerformanceMetrics.Drain (installed at plugin load) adds the counters to our own
/// running totals just before they are reset, so totals + current counters is a monotonic cumulative value.
/// Window statistics are differences of that cumulative value; the per-step maximum is taken from the per-step
/// differences sampled by EPWindow in the post-update hook (so it is exact per update step, independent of Drain).
///
/// What the modules measure (ServerPerformanceModule): Update = one whole update step (GameMain.Run, includes the
/// post-update hooks, i.e. this probe's own work such as /eval); Networking = Server.Update; GameSession, Level,
/// Characters, StatusEffects, MapEntities (MapEntity.UpdateAll incl. the Hull/Gap batch), AnimationAndRagdolls,
/// Submarines, Physics = the parts of GameScreen.Update. Unit: Stopwatch ticks, reported in ms.
/// </summary>
internal static class EPTimings
{
    private static readonly string[] Names = Enum.GetNames<ServerPerformanceModule>();
    public static int Count => Names.Length;
    public static string Name(int i) => Names[i];

    private static readonly long[] flushedTotals = new long[Names.Length];
    private static readonly long[] flushedCounts = new long[Names.Length];
    public static long Drains { get; private set; }

    public static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.DeclaredMethod(typeof(ServerPerformanceMetrics), nameof(ServerPerformanceMetrics.Drain)),
            prefix: new HarmonyMethod(typeof(EPTimings), nameof(DrainPrefix)));
    }

    private static void DrainPrefix(ServerPerformanceMetrics __instance)
    {
        if (!ReferenceEquals(__instance, GameMain.PerformanceCounter)) { return; }
        for (int i = 0; i < Names.Length; i++)
        {
            flushedTotals[i] += __instance.totals[i];
            flushedCounts[i] += __instance.counts[i];
        }
        Drains++;
    }

    /// <summary>Cumulative totals and counts since probe load (main thread).</summary>
    public static void Cumulative(long[] totals, long[] counts)
    {
        ServerPerformanceMetrics m = GameMain.PerformanceCounter;
        for (int i = 0; i < Names.Length; i++)
        {
            totals[i] = flushedTotals[i] + m.totals[i];
            counts[i] = flushedCounts[i] + m.counts[i];
        }
    }

    public static JsonObject Describe(long[] startTotals, long[] startCounts, long[] endTotals, long[] endCounts, long[] maxStepTicks)
    {
        double ms = 1000.0 / Stopwatch.Frequency;
        var o = new JsonObject();
        for (int i = 0; i < Names.Length; i++)
        {
            long n = endCounts[i] - startCounts[i];
            long t = endTotals[i] - startTotals[i];
            var m = new JsonObject
            {
                ["samples"] = n,
                ["avgMs"] = n > 0 ? Math.Round(t * ms / n, 4) : null,
                ["totalMs"] = Math.Round(t * ms, 3),
            };
            if (maxStepTicks != null) { m["maxStepMs"] = Math.Round(maxStepTicks[i] * ms, 4); }
            o[Names[i]] = m;
        }
        return o;
    }

    public static JsonObject SinceLoad()
    {
        var t = new long[Names.Length];
        var c = new long[Names.Length];
        Cumulative(t, c);
        JsonObject o = Describe(new long[Names.Length], new long[Names.Length], t, c, null);
        o["drainsSeen"] = Drains;
        return o;
    }
}
#endif
