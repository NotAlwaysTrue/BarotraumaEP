using System;
using System.Collections.Generic;
using Barotrauma.Plugins;

namespace Barotrauma;

// Lives for a single Ragdoll.UpdateAll pass. Only the empty storage survives the pass.
internal sealed class HullFlowIndex
{
    private const int MinimumGaps = 64;
    private const int MinimumRagdolls = 8;
    [ThreadStatic] private static HullFlowIndex instance;

    private readonly Dictionary<Hull, List<Gap>> byHull = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<List<Gap>> spareLists = new();
    private readonly List<Gap> empty = new();
    private readonly List<(Gap Gap, Hull First, Hull Second)> watched = new();
    private List<Gap> source;
    private List<Gap>.Enumerator stamp;
    private bool active, valid;
    internal Ragdoll Recipient;

    internal static HullFlowIndex Begin(int ragdolls)
    {
        if (instance is { active: true })
        {
            // A nested pass may update links or water. Neither pass can use the outer snapshot.
            instance.valid = false;
            return null;
        }
        if (!ModCompability.IsMainThread || ragdolls < MinimumRagdolls || Gap.GapList is not { Count: >= MinimumGaps } ||
            (ModCompability.Optimizations.Blocked & Optimization.HullFlow) != 0) { return null; }

        instance ??= new HullFlowIndex();
        instance.active = instance.valid = true;
        return instance;
    }

    internal static void Invalidate()
    {
        if (instance is { active: true }) { instance.valid = false; }
    }

    internal static List<Gap> Candidates(Ragdoll recipient, Hull hull)
    {
        var index = instance;
        if (index is not { valid: true } || index.Recipient != recipient) { return Gap.GapList; }

        if (index.source == null ? !index.Build() : !index.IsCurrent())
        {
            index.valid = false;
            return Gap.GapList;
        }
        return index.byHull.GetValueOrDefault(hull, index.empty);
    }

    private bool Build()
    {
        source = Gap.GapList;
        // The first in-hull recipient may arrive after a change to the public list.
        if (source is not { Count: >= MinimumGaps }) { return false; }
        stamp = source.GetEnumerator();
        // In widespread flooding avoid collecting even a partial index. This probe
        // only opts out, the complete scan below still enforces the density limit.
        int stride = source.Count / 4;
        if (source[0]?.HasCandidateFlow() == true && source[stride]?.HasCandidateFlow() == true &&
            source[2 * stride]?.HasCandidateFlow() == true && source[3 * stride]?.HasCandidateFlow() == true)
        {
            return false;
        }
        foreach (Gap gap in source)
        {
            if (gap == null || gap.GetType() != typeof(Gap)) { return false; }
            // Only UpdateFlow writes the smoothed force. Never filter by open/disabled state
            // here: both can change between characters without another water update.
            if (!gap.HasCandidateFlow()) { continue; }
            var links = gap.linkedTo;
            // Dense flow makes validating each public link list costlier than a live scan.
            if (links.Count > 2 || watched.Count >= source.Count / 8) { return false; }
            Hull first = links.Count > 0 ? links[0] as Hull : null;
            Hull second = links.Count > 1 ? links[1] as Hull : null;
            if ((links.Count > 0 && first?.GetType() != typeof(Hull)) ||
                (links.Count > 1 && second?.GetType() != typeof(Hull))) { return false; }
            watched.Add((gap, first, second));
        }

        // Avoid allocating and populating per-hull lists when the pass will fall back.
        foreach (var (gap, first, second) in watched)
        {
            if (first != null) { Add(first, gap); }
            if (second != null && second != first) { Add(second, gap); }
        }
        return true;
    }

    private void Add(Hull hull, Gap gap)
    {
        if (!byHull.TryGetValue(hull, out var gaps))
        {
            if (!spareLists.TryPop(out gaps)) { gaps = new List<Gap>(); }
            byHull.Add(hull, gaps);
        }
        gaps.Add(gap);
    }

    private bool IsCurrent()
    {
        if (source != Gap.GapList) { return false; }
        // Check List<T>'s version even for same-size changes such as swapping two gaps.
        var probe = stamp;
        try { probe.MoveNext(); }
        catch (InvalidOperationException) { return false; }

        foreach (var (gap, first, second) in watched)
        {
            var links = gap.linkedTo;
            int count = second != null ? 2 : first != null ? 1 : 0;
            if (links.Count != count || (count > 0 && links[0] != first) ||
                (count > 1 && links[1] != second)) { return false; }
        }
        return true;
    }

    internal void End()
    {
        active = valid = false;
        source = null;
        stamp = default;
        Recipient = null;
        watched.Clear();
        foreach (var gaps in byHull.Values)
        {
            gaps.Clear();
            spareLists.Push(gaps);
        }
        byHull.Clear();
    }
}
