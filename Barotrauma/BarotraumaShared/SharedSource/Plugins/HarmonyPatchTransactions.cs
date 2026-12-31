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
        internal bool RequiresSerial { get; init; }
        internal Func<bool>? WorkerGuard { get; init; }
        internal MethodBase[] CallbackTargets { get; init; } = [];
        internal bool RewritesBody => Transpilers.Length != 0 || ILManipulators.Length != 0;
        internal bool HasPatches => RewritesBody || Prefixes.Length != 0 || Postfixes.Length != 0 || Finalizers.Length != 0;

        internal static PatchSet Capture(MethodBase original, PatchInfo info, bool wrapped)
        {
            var patches = new PatchSet(info.prefixes, info.postfixes, info.transpilers, info.finalizers, info.ilmanipulators);
            if (!patches.HasPatches) { return patches; }
            // A wrapper generated before this host started still calls the patch directly.
            if (!wrapped || patches.RewritesBody) { return patches with { RequiresSerial = true }; }

            Func<bool>? guard = null;
            var targets = new HashSet<MethodBase>();
            foreach (var patch in patches.Prefixes)
            {
                var callback = patch.PatchMethod;
                if (LuaCsCompatibility.TryCreateGapOxygenSkip(callback, original) is { } idle)
                {
                    // Lua subscribers can call arbitrary main-thread APIs. The verified
                    // prefix is safe to omit only while its live bucket is empty.
                    guard = idle;
                }
                else if (MethodCallGraph.NeedsMainThread(callback, targets))
                {
                    return patches with { RequiresSerial = true };
                }
            }
            foreach (var patch in patches.Postfixes.Concat(patches.Finalizers))
            {
                if (MethodCallGraph.NeedsMainThread(patch.PatchMethod, targets)) { return patches with { RequiresSerial = true }; }
            }
            return patches with { RequiresSerial = guard != null, WorkerGuard = guard, CallbackTargets = targets.ToArray() };
        }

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
    private readonly bool wrapsCallbacks;
    private int serialCount;
    private bool hasInstalledPatches;
    private OptimizationState? optimizationState;
    private object itemSearchRevision = new();
    private bool disposed;

    internal static HarmonyPatchTransactions? Active => Volatile.Read(ref active);
    internal long Revision => Volatile.Read(ref revision);
    internal bool IsUpdating => Volatile.Read(ref updatesInProgress) != 0;
    internal bool HasInstalledPatches => Volatile.Read(ref hasInstalledPatches);
    internal static bool LoadingPlugin => loadPatches != null;
    internal bool IsCurrent(long expectedRevision) =>
        !IsUpdating && Revision == expectedRevision && Active == this;

    internal bool HasSerialPatches => Volatile.Read(ref serialCount) != 0;

    internal HarmonyPatchTransactions(bool wrapsCallbacks = false)
    {
        this.wrapsCallbacks = wrapsCallbacks;
        var functions = typeof(Harmony).Assembly.GetType("HarmonyLib.PatchFunctions", throwOnError: true);
        var rebuild = AccessTools.DeclaredMethod(functions, "UpdateWrapper", [typeof(MethodBase), typeof(PatchInfo)]);
        // Snapshot and subscribe under the same lock HarmonyX uses to edit PatchInfo.
        lock (patchLock)
        {
            if (Active != null) { throw new InvalidOperationException("Harmony patch tracking is already active."); }
            foreach (var method in Harmony.GetAllPatchedMethods())
            {
                if (PatchManager.GetPatchInfo(method) is { } info)
                {
                    var patches = PatchSet.Capture(method, info, wrapped: false);
                    if (patches.HasPatches && installed.TryAdd(method, patches) && patches.RequiresSerial)
                    {
                        serialCount++;
                    }
                }
            }
            hasInstalledPatches = !installed.IsEmpty;
            hook = new Hook(rebuild, Rebuild);
            updateWrapper = rebuild.CreateDelegate<UpdateWrapper>();
            PatchManager.ResolvePatcher += QueryMethodPatcher.Resolve;
            Volatile.Write(ref active, this);
        }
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
        PatchSet committed;
        try
        {
            // Filter verified LuaCs registrations before Harmony emits the missing field access.
            LuaCsCompatibility.FilterPriorityPrefixes(method, info);
            // Resolve callback boundaries before publishing a replacement. A failed
            // analysis must take the same rollback path as a failed wrapper.
            committed = PatchSet.Capture(method, info, wrapsCallbacks);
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
        // Writers hold Harmony's lock. ConcurrentDictionary.IsEmpty can take
        // every stripe lock on a clean game, so publish once per rebuild.
        Volatile.Write(ref hasInstalledPatches, committed.HasPatches || !installed.IsEmpty);
        if (committed.RequiresSerial != previous.RequiresSerial)
        {
            Interlocked.Add(ref serialCount, committed.RequiresSerial ? 1 : -1);
        }
        // A hook can be added and removed before the next query. Never reuse
        // a search result list that such a hook could still hold.
        if (Volatile.Read(ref optimizationState) != null &&
            (ModCompability.Boundaries.AffectedBy(method) & Optimization.ItemSearch) != 0)
        {
            Volatile.Write(ref itemSearchRevision, new object());
        }
        Interlocked.Increment(ref revision);
    }

    // Original game IL does not include calls introduced by a prefix, postfix
    // or finalizer. Resolve those edges against the current patch revision, in
    // either installation order. Track cycles without retaining old plugins.
    private bool CallsSerialPatch(PatchSet current)
    {
        if (current.CallbackTargets.Length == 0 || !HasSerialPatches) { return false; }
        HashSet<PatchSet>? visited = null;
        Stack<PatchSet>? pending = null;
        while (true)
        {
            foreach (var target in current.CallbackTargets)
            {
                if (!installed.TryGetValue(target, out var nested)) { continue; }
                if (nested.RequiresSerial) { return true; }
                if (nested.CallbackTargets.Length == 0) { continue; }
                visited ??= new HashSet<PatchSet>(ReferenceEqualityComparer.Instance) { current };
                if (visited.Add(nested)) { (pending ??= new Stack<PatchSet>()).Push(nested); }
            }
            if (pending == null || !pending.TryPop(out var next)) { return false; }
            current = next;
        }
    }

    internal bool HasConflict(ParallelPatchContract contract, out MethodBase? guardedWorker)
    {
        guardedWorker = null;
        foreach (var (method, patches) in installed)
        {
            bool nested = CallsSerialPatch(patches);
            if (!contract.ConflictsWith(method, patches.RequiresSerial || nested)) { continue; }
            // Only a worker-body conflict can be conditional. Never relax entry
            // or ordering constraints, even if a callback would currently be idle.
            if (nested || patches.WorkerGuard == null || guardedWorker != null ||
                contract.ConflictsWith(method, requiresSerial: false)) { return true; }
            guardedWorker = method;
        }
        return false;
    }

    internal bool WorkerIsIdle(MethodBase target) =>
        installed.TryGetValue(target, out var patches) && patches.WorkerGuard?.Invoke() == true;

    internal bool HasPatchesIn(Module module)
    {
        foreach (var patch in installed)
        {
            if (patch.Key.Module == module) { return true; }
        }
        return false;
    }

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
        lock (patchLock)
        {
            if (disposed) { return; }
            disposed = true;
            Interlocked.CompareExchange(ref active, null, this);
            PatchManager.ResolvePatcher -= QueryMethodPatcher.Resolve;
            hook.Dispose();
            installed.Clear();
            Volatile.Write(ref hasInstalledPatches, false);
        }
    }
}
