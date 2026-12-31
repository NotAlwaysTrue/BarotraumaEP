using Barotrauma.Plugins;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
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

    // ItemList is permanent on this branch. Retain only indices, never items or a level.
    // The original enumerator stays before its first element, so Current is always null.
    private List<Item>.Enumerator stamp;
    private readonly List<int> matches = new();

    private bool Unchanged()
    {
        var probe = stamp;
        try { probe.MoveNext(); }
        catch (InvalidOperationException) { return false; }
        return true;
    }

    private OptimizationState patchState;
    private ImmutableHashSet<Identifier> selector;
    private long revision;
    private int buildOn = FirstBuild;
    private int requests;
    private bool rejected;

    internal static bool CanFilter(List<Item> items, OptimizationState state)
    {
        const Optimization veto = Optimization.NearbyItemCandidates | Optimization.NearbyItemPosition;
        return Enabled && ModCompability.IsMainThread &&
            GameMain.GameSession is { IsRunning: true, Level: { } level } && level == Level.Loaded &&
            ReferenceEquals(items, Item.ItemList) && items.Count >= 256 && (state.Blocked & veto) == 0 &&
            !HarmonyPatchTransactions.LoadingPlugin && PluginData.LoadedPluginData.IsEmpty &&
            ModCompability.CanCapturePositions() && HarmonyPatchTransactions.Active?.IsCurrent(state.Revision) == true;
    }

    // Null requests the original live scan. Order and duplicate entries are significant.
    internal List<int> Select(List<Item> items, ImmutableHashSet<Identifier> identifiers, OptimizationState state)
    {
        if (identifiers.KeyComparer != EqualityComparer<Identifier>.Default) { return null; }
        long current = Volatile.Read(ref tagRevision);
        bool sameFilter = ReferenceEquals(patchState, state) && selector == identifiers;
        if (!sameFilter || revision != current || !Unchanged())
        {
            // Back off if the last build expired before two more queries could reuse it.
            if (!sameFilter) { buildOn = FirstBuild; }
            else if (requests >= buildOn)
            {
                buildOn = requests < buildOn + MinimumReuses ? Math.Min(buildOn * 2, 32) : FirstBuild;
            }
            patchState = state;
            selector = identifiers;
            stamp = items.GetEnumerator();
            revision = current;
            matches.Clear();
            requests = 0;
            rejected = false;
        }

        if (rejected) { return null; }
        if (requests < buildOn + MinimumReuses) { requests++; }
        if (requests < buildOn) { return null; }
        if (requests == buildOn)
        {
            // A failed build must never make a partially populated list visible.
            rejected = true;
            // Keep the full scan for common tags and cap storage per effect.
            int limit = Math.Min(items.Count / 8, 1024);
            using var enumerator = identifiers.GetEnumerator();
            enumerator.MoveNext();
            Identifier id = enumerator.Current;
            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item?.GetType() != typeof(Item) || item.Prefab == null) { return null; }
                if (!item.HasIdentifierOrTag(id)) { continue; }
                if (matches.Count == limit)
                {
                    matches.Clear();
                    return null;
                }
                matches.Add(i);
            }
            rejected = false;
        }
        return revision == Volatile.Read(ref tagRevision) &&
            HarmonyPatchTransactions.Active?.IsCurrent(state.Revision) == true ? matches : null;
    }
}
