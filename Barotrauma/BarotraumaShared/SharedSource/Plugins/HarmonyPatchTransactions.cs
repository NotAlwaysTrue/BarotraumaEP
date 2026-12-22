#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using MonoMod.RuntimeDetour;

namespace Barotrauma.Plugins;

internal sealed class HarmonyPatchTransactions : IDisposable
{
    private sealed record PatchSet(Patch[] Prefixes, Patch[] Postfixes, Patch[] Transpilers,
        Patch[] Finalizers, Patch[] ILManipulators)
    {
        internal static readonly PatchSet Empty = new([], [], [], [], []);
        internal bool RewritesBody => Transpilers.Length != 0 || ILManipulators.Length != 0;
        internal bool HasPatches => RewritesBody || Prefixes.Length != 0 || Postfixes.Length != 0 || Finalizers.Length != 0;

        internal static PatchSet Capture(PatchInfo info) =>
            new(info.prefixes, info.postfixes, info.transpilers, info.finalizers, info.ilmanipulators);

        internal IEnumerable<Patch> All() => Prefixes.Concat(Postfixes).Concat(Transpilers).Concat(Finalizers).Concat(ILManipulators);

        internal PatchSet Without(HashSet<Patch> removed)
        {
            return new PatchSet(Filter(Prefixes), Filter(Postfixes), Filter(Transpilers), Filter(Finalizers), Filter(ILManipulators));

            Patch[] Filter(Patch[] patches) => Array.FindAll(patches, patch => !removed.Contains(patch));
        }

        internal void Restore(PatchInfo info)
        {
            info.prefixes = Prefixes;
            info.postfixes = Postfixes;
            info.transpilers = Transpilers;
            info.finalizers = Finalizers;
            info.ilmanipulators = ILManipulators;
        }
    }

    private delegate MethodInfo? UpdateWrapper(MethodBase method, PatchInfo info);
    private static readonly Action<MethodBase, MethodBase> registerReplacement =
        AccessTools.DeclaredMethod(typeof(PatchManager), "AddReplacementOriginal")
            .CreateDelegate<Action<MethodBase, MethodBase>>();
    private static readonly object patchLock = AccessTools.DeclaredField(typeof(PatchProcessor), "locker").GetValue(null)!;
    [ThreadStatic] private static Dictionary<MethodBase, HashSet<Patch>>? loadPatches;
    private static HarmonyPatchTransactions? active;
    private readonly ConcurrentDictionary<MethodBase, PatchSet> installed = new();
    private readonly Hook hook;
    private readonly UpdateWrapper updateWrapper;
    private long revision;
    private int updatesInProgress;
    private int bodyRewriteCount;
    private OptimizationState? optimizationState;
    private object itemSearchRevision = new();

    internal static HarmonyPatchTransactions? Active => Volatile.Read(ref active);
    internal long Revision => Volatile.Read(ref revision);
    internal bool IsUpdating => Volatile.Read(ref updatesInProgress) != 0;
    internal bool HasBodyRewrites => Volatile.Read(ref bodyRewriteCount) != 0;

    internal HarmonyPatchTransactions()
    {
        var functions = typeof(Harmony).Assembly.GetType("HarmonyLib.PatchFunctions", throwOnError: true);
        var rebuild = AccessTools.DeclaredMethod(functions, "UpdateWrapper", [typeof(MethodBase), typeof(PatchInfo)]);
        foreach (var method in Harmony.GetAllPatchedMethods())
        {
            if (PatchManager.GetPatchInfo(method) is { } info)
            {
                var patches = PatchSet.Capture(info);
                if (patches.HasPatches && installed.TryAdd(method, patches) && patches.RewritesBody)
                {
                    bodyRewriteCount++;
                }
            }
        }
        hook = new Hook(rebuild, Rebuild);
        updateWrapper = rebuild.CreateDelegate<UpdateWrapper>();
        PatchManager.ResolvePatcher += QueryMethodPatcher.Resolve;
        Volatile.Write(ref active, this);
    }

    internal static void RunPluginLoad(Action load)
    {
        HarmonyPatchTransactions? transactions = Active;
        if (transactions == null)
        {
            load();
            return;
        }

        // Synchronous plugin callbacks can use arbitrary Harmony owners, including shared owners.
        var previousScope = loadPatches;
        var added = new Dictionary<MethodBase, HashSet<Patch>>();
        loadPatches = added;
        try
        {
            load();
        }
        catch (Exception loadFailure)
        {
            loadPatches = previousScope;
            transactions.Rollback(added, loadFailure);
            throw;
        }
        finally
        {
            loadPatches = previousScope;
        }
    }

    private void Rollback(Dictionary<MethodBase, HashSet<Patch>> added, Exception loadFailure)
    {
        List<Exception>? failures = null;
        foreach (var (method, patches) in added)
        {
            lock (patchLock)
            {
                var info = PatchManager.GetPatchInfo(method);
                if (info == null || !installed.TryGetValue(method, out var current) || !current.All().Any(patches.Contains)) { continue; }

                try
                {
                    current.Without(patches).Restore(info);
                    if (updateWrapper(method, info) is { } restored) { registerReplacement(method, restored); }
                }
                catch (Exception rollbackFailure)
                {
                    failures ??= [loadFailure];
                    failures.Add(new InvalidOperationException($"Could not roll back plugin patches on {method}.", rollbackFailure));
                }
            }
        }
        if (failures != null) { throw new AggregateException(failures); }
    }

    private MethodInfo? Rebuild(UpdateWrapper rebuild, MethodBase method, PatchInfo info)
    {
        Interlocked.Increment(ref updatesInProgress);
        try
        {
            return Apply(rebuild, method, info);
        }
        finally
        {
            Interlocked.Decrement(ref updatesInProgress);
        }
    }

    private MethodInfo? Apply(UpdateWrapper rebuild, MethodBase method, PatchInfo info)
    {
        if (!installed.TryGetValue(method, out var previous)) { previous = PatchSet.Empty; }
        MethodInfo? result;
        try
        {
            // Remove guarded LuaCs prefixes before Harmony can emit a call to an unavailable game member.
            LuaCsCompatibility.FilterPriorityPrefixes(method, info);
            result = rebuild(method, info);
        }
        catch (Exception installationFailure)
        {
            // Harmony edits PatchInfo and removes the current managed detour before emitting its replacement.
            previous.Restore(info);
            if (previous.HasPatches)
            {
                try
                {
                    if (rebuild(method, info) is { } restored) { registerReplacement(method, restored); }
                }
                catch (Exception recoveryFailure)
                {
                    // A chain that can no longer be emitted must not poison later registrations.
                    PatchSet.Empty.Restore(info);
                    Publish(method, previous, PatchSet.Empty);
                    throw new AggregateException($"Could not restore the previous Harmony patches on {method}.",
                        installationFailure, recoveryFailure);
                }
            }
            throw;
        }

        var committed = PatchSet.Capture(info);
        Publish(method, previous, committed);
        if (loadPatches is { } scope)
        {
            foreach (Patch patch in committed.All().Except<Patch>(previous.All(), ReferenceEqualityComparer.Instance))
            {
                if (!scope.TryGetValue(method, out var patches))
                {
                    scope.Add(method, patches = new HashSet<Patch>(ReferenceEqualityComparer.Instance));
                }
                patches.Add(patch);
            }
        }
        return result;
    }

    private void Publish(MethodBase method, PatchSet previous, PatchSet committed)
    {
        if (committed.HasPatches) { installed[method] = committed; }
        else { installed.TryRemove(method, out _); }
        if (committed.RewritesBody != previous.RewritesBody)
        {
            Interlocked.Add(ref bodyRewriteCount, committed.RewritesBody ? 1 : -1);
        }
        // A hook can be installed and removed between two searches. Invalidate any list
        // it could have seen, while leaving unrelated modules' storage alone.
        if (Volatile.Read(ref optimizationState) != null &&
            (ModCompability.Boundaries.AffectedBy(method) & Optimization.ItemSearch) != 0)
        {
            Volatile.Write(ref itemSearchRevision, new object());
        }
        Interlocked.Increment(ref revision);
    }

    internal bool HasConflict(ParallelPatchContract contract)
    {
        foreach (var (method, patches) in installed)
        {
            if (contract.ConflictsWith(method, patches.RewritesBody)) { return true; }
        }
        return false;
    }

    internal bool IsCurrent(long expectedRevision) =>
        !IsUpdating && Revision == expectedRevision && Active == this;

    internal OptimizationState GetOptimizationState()
    {
        if (IsUpdating) { return OptimizationState.Unavailable; }
        long observed = Revision;
        var state = Volatile.Read(ref optimizationState);
        if (state == null || state.Revision != observed)
        {
            var blocked = ModCompability.Boundaries.Unresolved;
            foreach (var entry in installed)
            {
                // A patch on a callee can change membership outside the tag APIs.
                blocked |= Optimization.NearbyItemCandidates;
                blocked |= ModCompability.Boundaries.AffectedBy(entry.Key);
            }
            state = new OptimizationState(observed, blocked, Volatile.Read(ref itemSearchRevision));
            Volatile.Write(ref optimizationState, state);
        }
        return IsCurrent(observed) ? state : OptimizationState.Unavailable;
    }

    public void Dispose()
    {
        Interlocked.CompareExchange(ref active, null, this);
        PatchManager.ResolvePatcher -= QueryMethodPatcher.Resolve;
        hook.Dispose();
    }
}
