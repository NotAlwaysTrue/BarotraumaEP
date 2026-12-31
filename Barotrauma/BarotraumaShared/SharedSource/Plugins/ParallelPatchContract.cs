#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Barotrauma.Plugins;

// EP supplies execution boundaries. Individual mods need no declaration or special handling.
internal sealed class ParallelPatchContract
{
    private sealed record Decision(HarmonyPatchTransactions Source, long Revision, bool Allowed, MethodBase? GuardedWorker)
    {
        // Subscribing or swapping the LuaCs publisher does not rebuild Harmony.
        // Cache the game method only, never a plugin instance or its previous vote.
        internal bool CanRunNow() => Allowed && (GuardedWorker == null || Source.WorkerIsIdle(GuardedWorker)) &&
            IsCurrent(Source, Revision);
    }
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

    internal bool ConflictsWith(MethodBase method, bool requiresSerial) =>
        originalEntries.Contains(method) || reordered.Value.Reaches(method) ||
        (requiresSerial && workers.Value.Reaches(method));

    internal static bool CanRunWorker(Action<int> action)
    {
        var source = HarmonyPatchTransactions.Active;
        if (source == null || source.IsUpdating) { return false; }
        long revision = source.Revision;
        if (!source.HasSerialPatches) { return IsCurrent(source, revision); }

        foreach (var worker in action.GetInvocationList())
        {
            var contract = workerDelegates.GetValue(worker.Method, static method => new([], [], [method]));
            if (!contract.CanRun()) { return false; }
        }
        return IsCurrent(source, revision);
    }

    private static bool IsCurrent(HarmonyPatchTransactions source, long revision) =>
        source == HarmonyPatchTransactions.Active && !source.IsUpdating && revision == source.Revision;

    internal bool CanRun()
    {
        if (missingBoundary) { return false; }
        if (HarmonyPatchTransactions.Active is not { } source || source.IsUpdating) { return false; }
        long revision = source.Revision;
        if (Volatile.Read(ref cached) is { } previous && previous.Source == source && previous.Revision == revision)
        {
            return previous.CanRunNow();
        }

        bool allowed = !source.HasConflict(this, out var guardedWorker);
        if (!IsCurrent(source, revision)) { return false; }
        var decision = new Decision(source, revision, allowed, guardedWorker);
        Volatile.Write(ref cached, decision);
        return decision.CanRunNow();
    }
}
