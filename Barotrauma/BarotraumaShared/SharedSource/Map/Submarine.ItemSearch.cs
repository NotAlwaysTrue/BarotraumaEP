using Barotrauma.Plugins;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Barotrauma;

public partial class Submarine
{
    // Keep a membership stamp instead of retaining disconnected ships or their items.
    private sealed class ItemMembership
    {
        internal long Revision;
    }

    private readonly ItemMembership itemMembership = new();

    internal void InvalidateItemMembership()
    {
        if (itemMembership != null) { Interlocked.Increment(ref itemMembership.Revision); }
    }

    // The list is published by copy-on-write. An old world's key and its version
    // enumerator must be collectible even when this sub survives a level change.
    private ConditionalWeakTable<List<Item>, ItemSearchIndex> itemSearchIndexes;
    private int fillingItemSearch;
    private int itemSearchCapacityHint;

    private sealed class ItemSearchIndex
    {
        private readonly List<(ItemMembership Membership, long Revision)> members = new();
        private readonly List<(int Start, int Count)> ranges = new();
        private List<Item>.Enumerator stamp;
        private object patchRevision;
        private int count;

        internal bool TryCopy(Submarine owner, List<Item> items, object revision, List<Item> destination)
        {
            if (patchRevision != revision || !CheckMembers(owner, capture: false)) { return false; }

            // List<T> is public. An in-place sort or replacement can preserve its size.
            var probe = stamp;
            try { probe.MoveNext(); }
            catch (InvalidOperationException) { return false; }

            var source = CollectionsMarshal.AsSpan(items);
            CollectionsMarshal.SetCount(destination, count);
            var target = CollectionsMarshal.AsSpan(destination);
            int offset = 0;
            foreach (var (start, length) in ranges)
            {
                if (length == 1) { target[offset] = source[start]; }
                else { source.Slice(start, length).CopyTo(target.Slice(offset, length)); }
                offset += length;
            }
            return true;
        }

        private bool CheckMembers(Submarine owner, bool capture)
        {
            int index = 0;
            if (!Check(owner)) { return false; }
            foreach (var sub in owner.connectedSubs)
            {
                if (sub == null || sub == owner || sub.TeamID != owner.TeamID) { continue; }
                if (sub.Info == null || owner.Info == null) { return false; }
                if (sub.Info.Type == owner.Info.Type && !Check(sub)) { return false; }
            }
            return index == members.Count;

            bool Check(Submarine sub)
            {
                var membership = sub.itemMembership;
                if (membership == null) { return false; }
                long version = Volatile.Read(ref membership.Revision);
                if (capture) { members.Add((membership, version)); }
                return index < members.Count && members[index++] == (membership, version);
            }
        }

        internal bool Begin(Submarine owner, List<Item> items)
        {
            patchRevision = null;
            members.Clear();
            ranges.Clear();
            stamp = items.GetEnumerator();
            return CheckMembers(owner, capture: true);
        }

        internal void AddRange(int start, int end) => ranges.Add((start, end - start));

        internal void Complete(int itemCount, object revision)
        {
            count = itemCount;
            patchRevision = revision;
        }
    }

    // Copy a snapshot in ItemList order. Never publish a shared list to an objective.
    internal void FillItemSearch(List<Item> destination)
    {
        List<Item> items = Item.ItemList;
        destination.Clear();
        var state = ModCompability.Optimizations;
        // A concurrent or nested request must not read a partially built index.
        const int MinimumItemsForIndex = 256;
        if (items.Count < MinimumItemsForIndex || (state.Blocked & Optimization.ItemSearch) != 0 ||
            Interlocked.CompareExchange(ref fillingItemSearch, 1, 0) != 0)
        {
            ScanItemSearch(items, destination, null);
            return;
        }
        try
        {
            itemSearchIndexes ??= new();
            var index = itemSearchIndexes.GetValue(items, static _ => new ItemSearchIndex());
            if (index.TryCopy(this, items, state.ItemSearchRevision, destination)) { return; }
            if (!index.Begin(this, items)) { index = null; }
            ScanItemSearch(items, destination, index);
            index?.Complete(destination.Count, state.ItemSearchRevision);
        }
        finally { Volatile.Write(ref fillingItemSearch, 0); }
    }

    private void ScanItemSearch(List<Item> items, List<Item> destination, ItemSearchIndex index)
    {
        if (destination.Capacity == 0)
        {
            destination.EnsureCapacity(Math.Min(items.Count, itemSearchCapacityHint));
        }

        bool onlyThisSub = connectedSubs.Count == 1 && connectedSubs.Contains(this);
        int start = -1;
        for (int i = 0; i < items.Count; i++)
        {
            Item item = items[i];
            if (onlyThisSub ? item?.Submarine == this : IsEntityFoundOnThisSub(item, includingConnectedSubs: true))
            {
                destination.Add(item);
                if (start < 0) { start = i; }
            }
            else if (start >= 0)
            {
                index?.AddRange(start, i);
                start = -1;
            }
        }
        if (start >= 0) { index?.AddRange(start, items.Count); }

        // Limit speculative allocation on a cold search to 64 KiB of references on x64.
        int count = Math.Min(destination.Count, 8192);
        itemSearchCapacityHint = Math.Min(count + count / 8, 8192);
    }
}
