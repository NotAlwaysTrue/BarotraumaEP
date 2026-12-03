#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;

namespace Barotrauma.Plugins;

// EP supplies execution boundaries. Individual mods need no declaration or special handling.
internal sealed class ParallelPatchContract
{
    private sealed record Decision(HarmonyPatchTransactions Source, long Revision, bool Allowed);
    private static readonly ConditionalWeakTable<MethodInfo, ParallelPatchContract> workerDelegates = new();

    private readonly HashSet<MethodBase> originalEntries;
    private readonly bool missingBoundary;
    private readonly Lazy<MethodCallGraph> reordered;
    private readonly Lazy<MethodCallGraph> workers;
    private Decision? cached;

    internal ParallelPatchContract(MethodBase?[] originalEntries, MethodBase?[] reordered, MethodBase?[] workers)
    {
        missingBoundary = originalEntries.Any(method => method == null) ||
            reordered.Any(method => method == null) || workers.Any(method => method == null);
        this.originalEntries = new HashSet<MethodBase>(originalEntries.OfType<MethodBase>());
        this.reordered = new(() => new MethodCallGraph(reordered.OfType<MethodBase>().ToArray()));
        this.workers = new(() => new MethodCallGraph(workers.OfType<MethodBase>().ToArray()));
    }

    internal bool ConflictsWith(MethodBase method, bool rewritesBody) =>
        originalEntries.Contains(method) || reordered.Value.Reaches(method) ||
        (rewritesBody && workers.Value.Reaches(method));

    internal static bool CanRunWorker(Action<int> action)
    {
        if (HarmonyPatchTransactions.Active is { } source)
        {
            if (source.IsUpdating) { return false; }
            if (!source.HasBodyRewrites) { return true; }
        }

        foreach (var worker in action.GetInvocationList())
        {
            var contract = workerDelegates.GetValue(worker.Method, static method => new([], [], [method]));
            if (!contract.CanRun()) { return false; }
        }
        return true;
    }

    internal bool CanRun()
    {
        if (missingBoundary) { return false; }
        if (HarmonyPatchTransactions.Active is not { } source)
        {
            // Also support hosts that call a batch before the normal Program entry point.
            foreach (var method in Harmony.GetAllPatchedMethods())
            {
                if (Harmony.GetPatchInfo(method) is { Owners.Count: > 0 } info &&
                    ConflictsWith(method, info.Transpilers.Count != 0 || info.ILManipulators.Count != 0))
                {
                    return false;
                }
            }
            return true;
        }

        if (source.IsUpdating) { return false; }
        long revision = source.Revision;
        if (Volatile.Read(ref cached) is { } previous && previous.Source == source && previous.Revision == revision)
        {
            return previous.Allowed;
        }

        bool allowed = !source.HasConflict(this);
        if (source.IsUpdating || revision != source.Revision) { return false; }
        Volatile.Write(ref cached, new Decision(source, revision, allowed));
        return allowed;
    }
}
