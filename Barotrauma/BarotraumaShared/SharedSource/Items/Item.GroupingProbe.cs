using System;
using System.Collections.Generic;
using System.Diagnostics;
using Barotrauma.Items.Components;

namespace Barotrauma;

public partial class Item
{
    private static readonly bool itemGroupingProbeEnabled =
        Array.Exists(Environment.GetCommandLineArgs(),
            static arg => arg.Equals("-itemparallelprobe", StringComparison.OrdinalIgnoreCase));
    private static int itemGroupingProbeCountdown;

    internal static void SampleItemGroupingPrototype()
    {
        if (!itemGroupingProbeEnabled || ItemList.Count == 0) { return; }
        if (itemGroupingProbeCountdown > 0)
        {
            itemGroupingProbeCountdown--;
            return;
        }
        itemGroupingProbeCountdown = 299;

        var started = Stopwatch.GetTimestamp();
        string sample;
        try
        {
            sample = BuildItemGroupingSample(started);
        }
        catch (InvalidOperationException)
        {
            sample = "[ItemParallelProbe] sample skipped: topology changed during collection.";
        }
        DebugConsole.NewMessage(sample);
    }

    private static string BuildItemGroupingSample(long started)
    {
        Item[] items = ItemList.ToArray();
        var index = new Dictionary<Item, int>(items.Length, ReferenceEqualityComparer.Instance);
        var group = new int[items.Length];
        var groupSize = new int[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            index.Add(items[i], i);
            group[i] = i;
            groupSize[i] = 1;
        }

        int Find(int i)
        {
            while (i != group[i])
            {
                group[i] = group[group[i]];
                i = group[i];
            }
            return i;
        }

        void Link(int i, Item target)
        {
            if (target == null || !index.TryGetValue(target, out int j)) { return; }
            i = Find(i);
            j = Find(j);
            if (i == j) { return; }
            if (groupSize[i] < groupSize[j]) { (i, j) = (j, i); }
            group[j] = i;
            groupSize[i] += groupSize[j];
        }

        for (int i = 0; i < items.Length; i++)
        {
            Item item = items[i];
            Link(i, item.ParentInventory?.Owner as Item);
            foreach (MapEntity entity in item.linkedTo) { Link(i, entity as Item); }
            if (item.Connections is not { } connections) { continue; }
            foreach (Connection connection in connections)
            {
                // Recipients refresh a cache on read. Inspect raw edges without touching that cache.
                foreach (Wire wire in connection.Wires) { Link(i, wire.Item); }
                foreach (var bridge in connection.CircuitBoxConnections)
                {
                    Link(i, bridge.Connection.Item);
                    Link(i, bridge.CircuitBox.Item);
                }
            }
        }

        var external = new bool[items.Length];
        int active = 0;
        int externalItems = 0;
        for (int i = 0; i < items.Length; i++)
        {
            Item item = items[i];
            if (item.IsActive && !item.IsDisabled && !item.IsInRemoveQueue) { active++; }
            foreach (ItemComponent component in item.components)
            {
                // DLC or other extension assemblies are treated conservatively as external.
                if (component.GetType().Assembly == typeof(ItemComponent).Assembly) { continue; }
                external[Find(i)] = true;
                externalItems++;
                break;
            }
        }

        int externalGroups = 0;
        int groups = 0;
        int largest = 0;
        int externalGroupItems = 0;
        int unlinked = 0;
        for (int i = 0; i < items.Length; i++)
        {
            if (group[i] != i) { continue; }
            int size = groupSize[i];
            if (size > 1)
            {
                groups++;
                largest = Math.Max(largest, size);
            }
            else if (!external[i])
            {
                unlinked++;
            }
            if (external[i])
            {
                externalGroups++;
                externalGroupItems += size;
            }
        }

        double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        // This is a topology census, not a safety decision or a change to the scheduler.
        return FormattableString.Invariant(
            $"[ItemParallelProbe] items={items.Length} active={active} linkedGroups={groups} largestGroup={largest} externalItems={externalItems} externalGroups={externalGroups} externalGroupItems={externalGroupItems} unlinkedNonExternal={unlinked} sampleMs={elapsedMs:F3} mode=serial");
    }
}
