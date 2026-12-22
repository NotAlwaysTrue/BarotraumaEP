using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma.Plugins;
using FarseerPhysics;
using HarmonyLib;
using Lidgren.Network;
using Microsoft.Xna.Framework;

namespace Barotrauma.Networking;

// Shared world data is captured once per send tick. Packet writing starts after every worker has joined.
internal sealed class PositionUpdateBatch
{
    internal sealed class Selection
    {
        internal readonly List<(Entity Entity, bool ResetTimestamp)> Due = new();
        internal Viewer? View;
        internal bool Ready;

        internal void Clear()
        {
            Due.Clear();
            View = null;
            Ready = false;
        }
    }

    internal readonly record struct Viewer(Client Client, Character Character, Vector2 Position, Vector2? ViewTarget, bool Spectating)
    {
        internal static Viewer Capture(Client client)
        {
            var character = client.Character;
            var spectate = client.SpectatePos;
            return new(client, character, spectate ?? character.WorldPosition, character?.ViewTarget?.WorldPosition, spectate.HasValue);
        }
    }

    private readonly record struct CharacterTarget(Character Entity, Vector2 Position, Vector2? ViewTarget, float RangeSquared, bool SlowCorpse);
    private readonly record struct ItemTarget(Item Entity, Vector2 Position, float Interval);

    private readonly List<Client> recipients = new();
    private readonly List<CharacterTarget> characters = new();
    private readonly List<Submarine> submarines = new();
    private readonly List<ItemTarget> items = new();
    private readonly HashSet<Entity> alreadyQueued = new();
    private double now;
    private double nextPositionCleanup;

    private static readonly ParallelPatchContract selectionContract = new(
        originalEntries:
        [
            AccessTools.DeclaredMethod(typeof(Character), nameof(Character.GetPositionUpdateInterval), [typeof(Client)]),
            AccessTools.DeclaredMethod(typeof(Item), nameof(Item.GetPositionUpdateInterval), [typeof(Client)])
        ],
        reordered: [],
        workers: [AccessTools.DeclaredMethod(typeof(PositionUpdateBatch), nameof(Select))]);

    internal void Prepare(IReadOnlyList<Client> clients)
    {
        now = NetTime.Now;
        bool prune = Timing.TotalTime >= nextPositionCleanup;
        if (prune) { nextPositionCleanup = Timing.TotalTime + 5.0; }
        foreach (var client in clients)
        {
            // Include inactive recipients and finish mutations before parallel selection.
            if (prune)
            {
                var timestamps = client.PositionUpdateLastSent;
                foreach (Entity entity in timestamps.Keys)
                {
                    if (entity.Removed) { timestamps.Remove(entity); }
                }
            }
            if (!client.InGame || client.NeedsMidRoundSync) { continue; }
            recipients.Add(client);
            try { client.PositionSelection.View = Viewer.Capture(client); }
            catch (Exception e) { DebugConsole.ThrowError($"Failed to capture the position viewer for {client.Name}.", e); }
        }
        if (recipients.Count == 0) { return; }

        foreach (var c in Character.CharacterList)
        {
            try
            {
                if (!c.Enabled) { continue; }
                characters.Add(new(c, c.WorldPosition, c.ViewTarget != c ? c.ViewTarget?.WorldPosition : null,
                    MathUtils.Pow2(c.Params.DisableDistance), c.IsDead && !c.AnimController.IsDraggedWithRope));
            }
            catch (Exception e) { DebugConsole.ThrowError($"Failed to capture position target character {c.ID}.", e); }
        }
        foreach (var sub in Submarine.Loaded)
        {
            try
            {
                if (sub.Info.IsOutpost || sub.PhysicsBody == null || sub.PhysicsBody.BodyType == BodyType.Static) { continue; }
                if (!sub.DockedTo.Any(other => other.ID < sub.ID)) { submarines.Add(sub); }
            }
            catch (Exception e) { DebugConsole.ThrowError($"Failed to capture position target submarine {sub.ID}.", e); }
        }
        foreach (var item in Item.ItemList)
        {
            try
            {
                float interval = item.PositionUpdateInterval;
                if (interval == float.PositiveInfinity || item.DelayPositionUpdatesUntil > now) { continue; }
                if (item.body == null || item.ParentInventory != null) { interval = float.PositiveInfinity; }
                items.Add(new(item, interval == float.PositiveInfinity ? default : item.WorldPosition, interval));
            }
            catch (Exception e) { DebugConsole.ThrowError($"Failed to capture position target item {item.ID}.", e); }
        }

        // Small batches and modded interval hooks use the public interval methods on the server thread.
        const int minimumParallelChecks = 256;
        if (recipients.Count < 2 || (long)recipients.Count * (characters.Count + items.Count) < minimumParallelChecks ||
            !selectionContract.CanRun())
        {
            return;
        }
        // Measure dispatch through join on the owner. Worker allocations are not included.
        var trace = StepTrace.Current;
        var start = trace == null ? default : StepTrace.Phase.Start();
        ThreadManager.Instance.Process.RunParallel("Select client position updates", 0, recipients.Count, index =>
        {
            var selection = recipients[index].PositionSelection;
            if (selection.View is not { } viewer) { return; }
            Select(viewer, useSnapshotIntervals: true);
            selection.Ready = true;
        });
        if (trace != null) { start.Accumulate(ref trace.Pending.PositionParallelSelection); }
    }

    private void Select(Viewer viewer, bool useSnapshotIntervals)
    {
        var client = viewer.Client;
        var due = client.PositionSelection.Due;
        foreach (var target in characters)
        {
            float distanceSquared = Character.GetPositionUpdateDistanceSquared(viewer.Position, viewer.ViewTarget, target.Position, target.ViewTarget);
            // Two remote cameras can bring an entity into range. Only the three original distances set its send rate.
            float visibilityDistance = distanceSquared;
            if (viewer.Spectating)
            {
                visibilityDistance = Character.GetPositionUpdateDistanceSquared(viewer.Position, null, target.Position, target.ViewTarget);
            }
            else if (viewer.ViewTarget is { } from && target.ViewTarget is { } to)
            {
                visibilityDistance = Math.Min(visibilityDistance, Vector2.DistanceSquared(from, to));
            }
            if (!(viewer.Spectating && viewer.Character == target.Entity) && visibilityDistance >= target.RangeSquared) { continue; }
            float interval;
            try
            {
                interval = useSnapshotIntervals
                    ? Character.CalculatePositionUpdateInterval(MathF.Sqrt(distanceSquared), target.SlowCorpse)
                    : target.Entity.GetPositionUpdateInterval(client);
            }
            catch (Exception e) when (!useSnapshotIntervals)
            {
                DebugConsole.ThrowErrorOnce("Character.GetPositionUpdateInterval", $"Failed to calculate the position update interval for character {target.Entity.ID} and client {client.Name}.", e);
                continue;
            }
            AddIfDue(target.Entity, interval);
        }
        foreach (var sub in submarines) { due.Add((sub, false)); }
        foreach (var item in items)
        {
            float interval;
            try
            {
                interval = useSnapshotIntervals
                    ? Item.CalculatePositionUpdateInterval(item.Interval, viewer.Spectating ? null : Vector2.DistanceSquared(viewer.Position, item.Position))
                    : item.Entity.GetPositionUpdateInterval(client);
            }
            catch (Exception e) when (!useSnapshotIntervals)
            {
                DebugConsole.ThrowErrorOnce("Item.GetPositionUpdateInterval", $"Failed to calculate the position update interval for item {item.Entity.ID} and client {client.Name}.", e);
                continue;
            }
            AddIfDue(item.Entity, interval);
        }

        void AddIfDue(Entity entity, float interval)
        {
            client.PositionUpdateLastSent.TryGetValue(entity, out float lastSent);
            bool reset = lastSent > now;
            if (!reset && lastSent > now - interval) { return; }
            due.Add((entity, reset));
        }
    }

    internal void EnqueueFor(Client client)
    {
        var selection = client.PositionSelection;
        try
        {
            if (selection.View is null) { return; }
            var trace = StepTrace.Current;
            if (!selection.Ready)
            {
                var start = trace == null ? default : StepTrace.Phase.Start();
                // A worker can fail after adding only part of this viewer's selection.
                selection.Due.Clear();
                // Public interval hooks may depend on live viewer state at packet-writing time.
                Select(Viewer.Capture(client), useSnapshotIntervals: false);
                if (trace != null) { start.Accumulate(ref trace.Pending.PositionLiveSelection); }
            }
            if (selection.Due.Count == 0) { return; }

            // Preserve backlog and insertion order without repeatedly scanning the pending queue.
            var queueStart = trace == null ? default : StepTrace.Phase.Start();
            int backlog = trace == null ? 0 : client.PendingPositionUpdates.Count;
            alreadyQueued.Clear();
            alreadyQueued.UnionWith(client.PendingPositionUpdates);
            foreach (var (entity, resetTimestamp) in selection.Due)
            {
                if (resetTimestamp) { client.PositionUpdateLastSent.Remove(entity); }
                if (alreadyQueued.Add(entity)) { client.PendingPositionUpdates.Enqueue(entity); }
            }
            if (trace != null)
            {
                queueStart.Accumulate(ref trace.Pending.PositionQueue);
                trace.Pending.PositionSelected += selection.Due.Count;
                trace.Pending.PositionQueued += client.PendingPositionUpdates.Count - backlog;
            }
        }
        finally
        {
            selection.Clear();
        }
    }

    internal void Clear()
    {
        foreach (var client in recipients) { client.PositionSelection.Clear(); }
        recipients.Clear();
        characters.Clear();
        submarines.Clear();
        items.Clear();
        alreadyQueued.Clear();
    }
}
