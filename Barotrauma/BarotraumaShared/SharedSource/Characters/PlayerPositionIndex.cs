using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;

namespace Barotrauma;

// Balanced 2-D k-d tree for exact nearest-player queries with different cutoffs.
// A remote player's body and view target have the same owner for self-exclusion.
internal sealed class PlayerPositionIndex
{
    private readonly record struct Sample(Vector2 Position, Character Owner);
    private readonly List<Sample> samples = new();
    private readonly List<Character> remotePlayers = new();
    private readonly IComparer<int> byX, byY;
    private int[] xOrder = Array.Empty<int>(), yOrder = Array.Empty<int>(), scratch = Array.Empty<int>(), nodes = Array.Empty<int>();

    internal PlayerPositionIndex()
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

    internal void Clear()
    {
        samples.Clear();
        remotePlayers.Clear();
    }
    private void Add(Vector2 position, Character owner) => samples.Add(new(position, owner));

    internal void Capture(bool snapshot)
    {
        Clear();
        foreach (var player in Character.CharacterList)
        {
            if (!player.IsRemotePlayer) { continue; }
            remotePlayers.Add(player);
            if (!snapshot) { continue; }
            Add(player.WorldPosition, player);
            if (player.ViewTarget is { } target) { Add(target.WorldPosition, player); }
        }
#if SERVER
        foreach (var client in GameMain.Server.ConnectedClients)
        {
            if (client.SpectatePos is { } camera) { Add(camera, null); }
        }
#endif
        Build();
    }

    // In a mutable update only the spectator points are indexed. Read body and periscope
    // positions live; a previous character's update may just have moved either of them.
    internal float LiveNearestSquared(Vector2 position, Character exclude, float best) =>
        NearestBodySquared(remotePlayers, position, exclude, NearestSquared(position, exclude, best));

    private static float NearestBodySquared(List<Character> candidates, Vector2 position, Character exclude, float best)
    {
        foreach (var player in candidates)
        {
            if (player == exclude || !player.IsRemotePlayer) { continue; }
            best = Math.Min(best, Vector2.DistanceSquared(player.WorldPosition, position));
            if (player.ViewTarget is { } target) { best = Math.Min(best, Vector2.DistanceSquared(target.WorldPosition, position)); }
        }
        return best;
    }

    internal static float UnbatchedNearestSquared(Vector2 position, Character exclude, float best)
    {
        best = NearestBodySquared(Character.CharacterList, position, exclude, best);
#if SERVER
        foreach (var client in GameMain.Server.ConnectedClients)
        {
            if (client.SpectatePos is { } camera) { best = Math.Min(best, Vector2.DistanceSquared(camera, position)); }
        }
#endif
        return best;
    }

    private void Build()
    {
        int count = samples.Count;
        if (count < 2) { return; }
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

    internal float NearestSquared(Vector2 position, Character exclude, float best = float.MaxValue)
    {
        if (samples.Count == 1)
        {
            var sample = samples[0];
            return sample.Owner == exclude ? best : Math.Min(best, Vector2.DistanceSquared(position, sample.Position));
        }
        Search(0, samples.Count, true);
        return best;

        void Search(int start, int end, bool x)
        {
            if (start >= end || best == 0) { return; }
            int mid = start + (end - start) / 2;
            var sample = samples[nodes[mid]];
            if (sample.Owner != exclude)
            {
                best = Math.Min(best, Vector2.DistanceSquared(position, sample.Position));
            }
            float delta = x ? position.X - sample.Position.X : position.Y - sample.Position.Y;
            if (delta < 0)
            {
                Search(start, mid, !x);
                if (delta * delta < best) { Search(mid + 1, end, !x); }
            }
            else
            {
                Search(mid + 1, end, !x);
                if (delta * delta < best) { Search(start, mid, !x); }
            }
        }
    }
}
