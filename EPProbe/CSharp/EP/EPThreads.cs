using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using Barotrauma;

namespace EPProbe;

/// <summary>EP only: what ThreadManager / CoreWorkers / ParallelPatchExecutor expose about threads. Read-only.</summary>
internal static class EPThreads
{
    private static JsonObject Describe(Thread t) => t == null ? null : new JsonObject
    {
        ["managedThreadId"] = t.ManagedThreadId,
        ["name"] = t.Name,
        ["alive"] = t.IsAlive,
    };

    /// <summary>
    /// How many selected cores currently run compute workers. A dedicated thread (e.g. the Harmony patch executor
    /// after its first dispatched callback) takes a core away from compute until that thread exits. Main thread.
    /// </summary>
    public static JsonObject ComputeLanes()
    {
        CoreWorkers w = ThreadManager.Current?.workers;
        if (w == null) { return null; }
        lock (w.gate)
        {
            return new JsonObject
            {
                ["compute"] = w.computeWorkers.Select(c => c.Lane).Distinct().Count(),
                ["computeThreads"] = w.computeWorkers.Length,
                ["selected"] = w.lanes.Length,
                ["dedicatedThreads"] = w.dedicated.Count,
            };
        }
    }

    public static JsonObject Snapshot()
    {
        Thread current = Thread.CurrentThread;
        string[] args = Environment.GetCommandLineArgs();
        var o = new JsonObject
        {
            ["environmentProcessorCount"] = Environment.ProcessorCount,
            ["coreArguments"] = new JsonArray(args
                .Select((a, i) => (a, i))
                .Where(x => x.a.Equals("-corecount", StringComparison.OrdinalIgnoreCase) || x.a.Equals("-forceusecore", StringComparison.OrdinalIgnoreCase))
                .Select(x => (JsonNode)(x.a + " " + (x.i + 1 < args.Length ? args[x.i + 1] : "")))
                .ToArray()),
            ["currentThread"] = Describe(current),
            // Evaluated on the thread that runs this snapshot (normally the main thread, where it is always false).
            ["shouldDispatchParallelPatchHere"] = ThreadManager.ShouldDispatchParallelPatch,
            ["onPatchExecutorHere"] = ParallelPatchExecutor.OnExecutor,
            ["computeWorkerHere"] = CoreWorkers.IsComputeWorker,
        };

        ThreadManager tm = ThreadManager.Current;
        if (tm == null)
        {
            o["threadManager"] = null;
            return o;
        }
        o["mainThread"] = Describe(tm.MainThread);
        o["currentIsMain"] = current == tm.MainThread;
        o["startupWarning"] = tm.StartupWarning;
        lock (tm.gate)
        {
            o["scopes"] = new JsonArray(tm.scopes.Select(s => (JsonNode)s.Name).OrderBy(n => n.GetValue<string>(), StringComparer.Ordinal).ToArray());
        }

        CoreWorkers w = tm.workers;
        lock (w.gate)
        {
            o["workers"] = new JsonObject
            {
                ["hybrid"] = w.lanes.Select(l => l.Core.Performance).Distinct().Count() > 1,
                ["lanes"] = new JsonArray(w.lanes.Select(l => (JsonNode)new JsonObject
                {
                    ["core"] = l.Core.Id,
                    ["performance"] = l.Core.Performance,
                    ["logicalCpus"] = string.Join(",", l.Core.LogicalCpus),
                    ["compute"] = w.computeWorkers.Any(c => c.Lane == l),
                    ["dedicatedSlot"] = w.dedicatedLanes.Contains(l),
                    ["dedicatedThreadsOnCore"] = l.Dedicated,
                    // A core's compute threads (one per hyperthread with -enablehyperthreading) start on their first RunParallel batch.
                    ["computeThreads"] = new JsonArray(w.computeCandidates.Where(c => c.Lane == l).Select(c => (JsonNode)Describe(c.thread)).ToArray()),
                }).ToArray()),
                ["dedicatedThreads"] = new JsonArray(w.dedicated.Select(d => (JsonNode)new JsonObject
                {
                    ["nativeThreadId"] = d.Id,
                    ["core"] = d.Lane.Core.Id,
                }).ToArray()),
            };
        }

        ParallelPatchExecutor p = tm.patches;
        lock (p.gate)
        {
            o["patchExecutor"] = new JsonObject
            {
                // Created with the ThreadManager; it reserves a core on the first callback dispatched from a parallel section.
                ["thread"] = Describe(p.thread),
                ["queued"] = p.requests.Count,
                ["closed"] = p.closed,
            };
        }
        return o;
    }
}
