using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;

namespace Barotrauma;

/// <summary>
/// Indexes world-space centers for a batch of distance queries. Capture again after the
/// candidates move or change. Queries on a completed snapshot can run concurrently.
/// Equal-distance targets retain capture order.
/// </summary>
public sealed class WorldPositionIndex<T> where T : class, ISpatialEntity
{
    private readonly record struct Sample(Vector2 Position, T Target);
    private readonly List<Sample> samples = new();
    // For small sets a direct scan avoids the cost of sorting and tree traversal.
    private const int LinearLimit = 12;
    private bool useTree;
    private readonly IComparer<int> byX, byY;
    private int[] xOrder = Array.Empty<int>(), yOrder = Array.Empty<int>(), scratch = Array.Empty<int>(), nodes = Array.Empty<int>();

    public WorldPositionIndex()
    {
        byX = Comparer<int>.Create((a, b) => Compare(a, b, true));
        byY = Comparer<int>.Create((a, b) => Compare(a, b, false));
    }

    private int Compare(int a, int b, bool x)
    {
        var p = samples[a].Position;
        var q = samples[b].Position;
        int order = x ? p.X.CompareTo(q.X) : p.Y.CompareTo(q.Y);
        return order == 0 ? a.CompareTo(b) : order;
    }

    /// <summary>Replaces the snapshot with the current world positions of these candidates.</summary>
    public void Capture(IEnumerable<T> candidates, int expectedQueries = int.MaxValue)
    {
        Clear();
        try
        {
            foreach (T target in candidates) { Add(target.WorldPosition, target); }
            Build(expectedQueries);
        }
        catch
        {
            Clear();
            throw;
        }
    }

    /// <summary>One-off nearest-center query over live world positions, without building a snapshot.</summary>
    public static T FindNearestLive(ReadOnlySpan<T> candidates, Vector2 position)
    {
        T nearest = null;
        float best = float.PositiveInfinity;
        foreach (T candidate in candidates)
        {
            float distance = Vector2.DistanceSquared(position, candidate.WorldPosition);
            if (distance < best)
            {
                best = distance;
                nearest = candidate;
            }
        }
        return nearest;
    }

    public void Clear() => samples.Clear();
    internal void Add(Vector2 position, T target) => samples.Add(new(position, target));

    internal void Build(int expectedQueries = int.MaxValue)
    {
        int count = samples.Count;
        // Sorting on two axes costs O(n log n). Short batches still benefit from
        // reading each entity's world transform once, using a flat snapshot.
        useTree = count > LinearLimit && expectedQueries >= 24 * System.Numerics.BitOperations.Log2((uint)count);
        if (!useTree) { return; }
        if (nodes.Length < count)
        {
            int capacity = Math.Max(count, nodes.Length * 2);
            xOrder = new int[capacity];
            yOrder = new int[capacity];
            scratch = new int[capacity];
            nodes = new int[capacity];
        }
        for (int i = 0; i < count; i++) { xOrder[i] = yOrder[i] = i; }
        Array.Sort(xOrder, 0, count, byX);
        Array.Sort(yOrder, 0, count, byY);
        Split(0, count, xOrder, yOrder, scratch, true);
    }

    private void Split(int start, int end, int[] sorted, int[] other, int[] temp, bool x)
    {
        int mid = start + (end - start) / 2;
        int pivot = nodes[mid] = sorted[mid];
        if (end - start == 1) { return; }

        // Partition the other axis in its existing order. Both child ranges are already sorted.
        int left = start, right = mid + 1;
        for (int i = start; i < end; i++)
        {
            int id = other[i];
            if (id == pivot) { continue; }
            if (Compare(id, pivot, x) < 0) { temp[left++] = id; }
            else { temp[right++] = id; }
        }
        if (start < mid) { Split(start, mid, temp, sorted, other, !x); }
        if (mid + 1 < end) { Split(mid + 1, end, temp, sorted, other, !x); }
    }

    /// <summary>Returns the nearest target, or null and positive infinity if none qualifies.</summary>
    public T FindNearest(Vector2 position, out float distanceSquared, T exclude = null)
    {
        distanceSquared = float.PositiveInfinity;
        int index = SearchNearest(position, exclude, ref distanceSquared, selectTarget: true);
        return index < 0 ? null : samples[index].Target;
    }

    internal float NearestSquared(Vector2 position, T exclude, float best)
    {
        SearchNearest(position, exclude, ref best, selectTarget: false);
        return best;
    }

    private int SearchNearest(Vector2 position, T exclude, ref float limit, bool selectTarget)
    {
        int winner = -1;
        float best = limit;
        if (!useTree)
        {
            for (int i = 0; i < samples.Count; i++)
            {
                var sample = samples[i];
                if (exclude != null && ReferenceEquals(sample.Target, exclude)) { continue; }
                float distance = Vector2.DistanceSquared(position, sample.Position);
                if (distance < best)
                {
                    best = distance;
                    winner = i;
                }
            }
        }
        else
        {
            Search(0, samples.Count, true);
        }
        limit = best;
        return winner;

        void Consider(int index)
        {
            var sample = samples[index];
            if (exclude != null && ReferenceEquals(sample.Target, exclude)) { return; }
            float distance = Vector2.DistanceSquared(position, sample.Position);
            if (distance < best || (selectTarget && distance == best && index < winner))
            {
                best = distance;
                winner = index;
            }
        }

        void Search(int start, int end, bool x)
        {
            if (start >= end || (!selectTarget && best == 0)) { return; }
            int mid = start + (end - start) / 2;
            int index = nodes[mid];
            Consider(index);
            var point = samples[index].Position;
            float delta = x ? position.X - point.X : position.Y - point.Y;
            bool left = delta < 0;
            Search(left ? start : mid + 1, left ? mid : end, !x);
            float planeDistance = delta * delta;
            // A non-finite split must not hide finite candidates on the other side.
            if (float.IsNaN(planeDistance) || planeDistance < best || (selectTarget && planeDistance == best))
            {
                Search(left ? mid + 1 : start, left ? end : mid, !x);
            }
        }
    }

    /// <summary>Replaces matches with the capture indices of centers inside or on the circle, in capture order.</summary>
    public void FindWithin(Vector2 position, float radiusSquared, List<int> matches)
    {
        matches.Clear();
        // For a dense result, scanning once in capture order costs less than
        // traversing the rest of the tree and sorting thousands of indices.
        int sortLimit = Math.Max(8, samples.Count / 16);
        if (useTree)
        {
            Search(0, samples.Count, true);
            if (matches.Count < sortLimit)
            {
                matches.Sort();
                return;
            }
            matches.Clear();
        }
        for (int i = 0; i < samples.Count; i++) { Consider(i); }

        void Consider(int index)
        {
            if (Vector2.DistanceSquared(position, samples[index].Position) <= radiusSquared) { matches.Add(index); }
        }

        void Search(int start, int end, bool x)
        {
            if (start >= end) { return; }
            int mid = start + (end - start) / 2;
            int index = nodes[mid];
            Consider(index);
            var point = samples[index].Position;
            float delta = x ? position.X - point.X : position.Y - point.Y;
            // A NaN split coordinate cannot exclude either side of the plane.
            bool crossesPlane = !(delta * delta > radiusSquared);
            if (delta <= 0 || crossesPlane) { Search(start, mid, !x); }
            // Once the limit is reached only the current left descent can finish.
            if ((delta >= 0 || crossesPlane) && matches.Count < sortLimit) { Search(mid + 1, end, !x); }
        }
    }

    public T this[int captureIndex] => samples[captureIndex].Target;
}
