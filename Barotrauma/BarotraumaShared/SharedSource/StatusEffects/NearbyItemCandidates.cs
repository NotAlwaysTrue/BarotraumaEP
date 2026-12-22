using Barotrauma.Plugins;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Barotrauma;

// Only cache membership in a sparse, single-identifier filter. Position, hull,
// removal and property objects are read live even for two calls in the same step.
internal sealed class NearbyItemCandidates
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("EP_P1_TARGETS") is null or "" or "1";
    private const int FirstBuild = 3;
    private const int MinimumReuses = 2;
    private static long tagRevision;

    internal static void InvalidateTags()
    {
        if (Enabled) { Interlocked.Increment(ref tagRevision); }
    }

    // The stamp and matches keep the source world alive. Only the weak-keyed
    // value may hold them. The effect keeps its retry delay across list swaps.
    private sealed class Source
    {
        internal readonly object Identity = new();
        internal List<Item>.Enumerator Stamp;
        internal List<Item> Matches;

        internal bool Unchanged()
        {
            // ItemList is public. A sort or an in-place replacement can preserve its count.
            var probe = Stamp;
            try { probe.MoveNext(); }
            catch (InvalidOperationException) { return false; }
            return true;
        }
    }

    private readonly ConditionalWeakTable<List<Item>, Source> sources = new();
    private object sourceIdentity;
    private OptimizationState patchState;
    private ImmutableHashSet<Identifier> selector;
    private long revision;
    private int buildOn = FirstBuild;
    private int requests;
    private bool rejected;

    internal static bool CanFilter(List<Item> items, OptimizationState state)
    {
        const Optimization veto = Optimization.NearbyItemCandidates | Optimization.NearbyItemPosition;
        return items.Count >= 256 && (state.Blocked & veto) == 0 &&
            PluginData.LoadedPluginData.IsEmpty && ThreadManager.Current?.GetSimulationWorkScope() != null;
    }

    internal List<Item> Select(List<Item> items, ImmutableHashSet<Identifier> identifiers,
        OptimizationState state, StepTrace trace)
    {
        if (identifiers.KeyComparer != EqualityComparer<Identifier>.Default) { return items; }
        var source = sources.GetValue(items, static _ => new());
        long current = Volatile.Read(ref tagRevision);
        bool sameFilter = ReferenceEquals(patchState, state) && selector == identifiers;
        if (!sameFilter || revision != current || sourceIdentity != source.Identity || !source.Unchanged())
        {
            // Back off if the last build expired before two more queries could reuse it.
            if (!sameFilter) { buildOn = FirstBuild; }
            else if (requests >= buildOn)
            {
                buildOn = requests < buildOn + MinimumReuses ? Math.Min(buildOn * 2, 32) : FirstBuild;
            }
            patchState = state;
            selector = identifiers;
            sourceIdentity = source.Identity;
            source.Stamp = items.GetEnumerator();
            revision = current;
            source.Matches?.Clear();
            requests = 0;
            rejected = false;
        }

        if (rejected) { return items; }
        if (requests < buildOn + MinimumReuses) { requests++; }
        if (requests < buildOn) { return items; }
        if (requests == buildOn)
        {
            // A failed build must never make a partially populated list visible.
            rejected = true;
            var matches = source.Matches ??= new();
            // Keep the full scan for common tags and cap storage per effect.
            int limit = Math.Min(items.Count / 8, 1024);
            using var enumerator = identifiers.GetEnumerator();
            enumerator.MoveNext();
            Identifier id = enumerator.Current;
            foreach (Item item in items)
            {
                if (trace != null) { trace.Pending.NearbyFilterVisits++; }
                if (item?.GetType() != typeof(Item) || item.Prefab == null) { return items; }
                if (!item.HasIdentifierOrTag(id)) { continue; }
                if (matches.Count == limit)
                {
                    matches.Clear();
                    return items;
                }
                matches.Add(item);
            }
            rejected = false;
        }
        if (trace != null) { trace.Pending.NearbyFilterHits++; }
        return source.Matches;
    }
}
