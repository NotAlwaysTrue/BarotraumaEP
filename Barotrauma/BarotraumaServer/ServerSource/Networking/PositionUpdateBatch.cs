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
    private HarmonyPatchTransactions source;
    private long revision;

    private static readonly ParallelPatchContract selectionContract = new(
        originalEntries:
        [
            AccessTools.DeclaredMethod(typeof(Character), nameof(Character.GetPositionUpdateInterval), [typeof(Client)]),
            AccessTools.DeclaredMethod(typeof(Item), nameof(Item.GetPositionUpdateInterval), [typeof(Client)])
        ],
        reordered:
        [
            AccessTools.DeclaredMethod(typeof(Viewer), nameof(Viewer.Capture)),
            AccessTools.DeclaredMethod(typeof(Character), nameof(Character.GetPositionUpdateInterval), [typeof(Client)]),
            AccessTools.DeclaredMethod(typeof(Item), nameof(Item.GetPositionUpdateInterval), [typeof(Client)]),
            AccessTools.PropertyGetter(typeof(Item), nameof(Item.DelayPositionUpdatesUntil)),
            AccessTools.PropertyGetter(typeof(Item), nameof(Item.ParentInventory))
        ],
        workers: [AccessTools.DeclaredMethod(typeof(PositionUpdateBatch), nameof(Select))]);

    internal void Prepare(IReadOnlyList<Client> clients)
    {
        now = NetTime.Now;
        // Clean even inactive viewers and single-client servers. Workers only read these dictionaries.
        if (Timing.TotalTime >= nextPositionCleanup)
        {
            nextPositionCleanup = Timing.TotalTime + 5.0;
            foreach (var client in clients)
            {
                var timestamps = client.PositionUpdateLastSent;
                foreach (Entity entity in timestamps.Keys)
                {
                    if (entity.Removed) { timestamps.Remove(entity); }
                }
            }
        }

        source = HarmonyPatchTransactions.Active;
        if (clients.Count < 2 || source == null) { return; }
        revision = source.Revision;
        if (!selectionContract.CanRun()) { return; }
        foreach (var client in clients)
        {
            if (!client.InGame || client.NeedsMidRoundSync) { continue; }
            recipients.Add(client);
            try { client.PositionSelection.View = Viewer.Capture(client); }
            catch (Exception e) { DebugConsole.ThrowError($"Failed to capture the position viewer for {client.Name}.", e); }
        }
        if (recipients.Count < 2) { return; }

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
        if ((long)recipients.Count * (characters.Count + items.Count) < minimumParallelChecks ||
            !IsCurrent())
        {
            return;
        }
        ThreadManager.Instance.Process.RunParallel("Select client position updates", 0, recipients.Count, index =>
        {
            var selection = recipients[index].PositionSelection;
            if (selection.View is not { } viewer) { return; }
            Select(viewer);
            selection.Ready = true;
        });
    }

    // A plugin may be reloaded while an earlier recipient's packet is being written.
    private bool IsCurrent() => source != null && source == HarmonyPatchTransactions.Active &&
        !source.IsUpdating && source.Revision == revision;

    private void Select(Viewer viewer)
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
            AddIfDue(target.Entity, Character.CalculatePositionUpdateInterval(MathF.Sqrt(distanceSquared), target.SlowCorpse));
        }
        foreach (var sub in submarines) { due.Add((sub, false)); }
        foreach (var item in items)
        {
            AddIfDue(item.Entity, Item.CalculatePositionUpdateInterval(item.Interval,
                viewer.Spectating ? null : Vector2.DistanceSquared(viewer.Position, item.Position)));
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
            if (client.NeedsMidRoundSync) { return; }
            if (!selection.Ready || !IsCurrent())
            {
                // Never reuse a partial worker result. Hooks see live targets in the original send order.
                EnqueueLive(client);
                return;
            }
            if (selection.Due.Count == 0) { return; }

            // Preserve backlog and insertion order without repeatedly scanning the pending queue.
            alreadyQueued.Clear();
            alreadyQueued.UnionWith(client.PendingPositionUpdates);
            foreach (var (entity, resetTimestamp) in selection.Due)
            {
                if (resetTimestamp) { client.PositionUpdateLastSent.Remove(entity); }
                if (alreadyQueued.Add(entity)) { client.PendingPositionUpdates.Enqueue(entity); }
            }
        }
        finally
        {
            selection.Clear();
        }
    }

    private void EnqueueLive(Client client)
    {
        alreadyQueued.Clear();
        alreadyQueued.UnionWith(client.PendingPositionUpdates);
        foreach (Character target in Character.CharacterList)
        {
            try
            {
                if (!target.Enabled) { continue; }
                var viewer = client.Character;
                if (client.SpectatePos is { } spectator)
                {
                    if (viewer != target && DistanceSquared(spectator, target) >= MathUtils.Pow2(target.Params.DisableDistance)) { continue; }
                }
                else
                {
                    float distance = DistanceSquared(viewer.WorldPosition, target);
                    if (viewer.ViewTarget != null && viewer.ViewTarget != viewer)
                    {
                        distance = Math.Min(distance, DistanceSquared(viewer.ViewTarget.WorldPosition, target));
                    }
                    if (distance >= MathUtils.Pow2(target.Params.DisableDistance)) { continue; }
                }
                AddIfDue(target, target.GetPositionUpdateInterval(client));
            }
            catch (Exception e)
            {
                DebugConsole.ThrowErrorOnce("Character.GetPositionUpdateInterval",
                    $"Failed to select character {target.ID} for {client.Name}.", e);
            }
        }
        foreach (Submarine sub in Submarine.Loaded)
        {
            try
            {
                if (sub.Info.IsOutpost || sub.DockedTo.Any(other => other.ID < sub.ID) ||
                    sub.PhysicsBody == null || sub.PhysicsBody.BodyType == BodyType.Static) { continue; }
                if (alreadyQueued.Add(sub)) { client.PendingPositionUpdates.Enqueue(sub); }
            }
            catch (Exception e)
            {
                DebugConsole.ThrowErrorOnce("Submarine.PositionUpdate", $"Failed to select submarine {sub.ID} for {client.Name}.", e);
            }
        }
        foreach (Item item in Item.ItemList)
        {
            try
            {
                if (item.PositionUpdateInterval == float.PositiveInfinity || item.DelayPositionUpdatesUntil > NetTime.Now) { continue; }
                AddIfDue(item, item.GetPositionUpdateInterval(client));
            }
            catch (Exception e)
            {
                DebugConsole.ThrowErrorOnce("Item.GetPositionUpdateInterval",
                    $"Failed to select item {item.ID} for {client.Name}.", e);
            }
        }

        static float DistanceSquared(Vector2 from, Character target)
        {
            float distance = Vector2.DistanceSquared(from, target.WorldPosition);
            return target.ViewTarget != null && target.ViewTarget != target
                ? Math.Min(distance, Vector2.DistanceSquared(from, target.ViewTarget.WorldPosition)) : distance;
        }

        void AddIfDue(Entity entity, float interval)
        {
            client.PositionUpdateLastSent.TryGetValue(entity, out float lastSent);
            if (lastSent > NetTime.Now) { client.PositionUpdateLastSent.Remove(entity); }
            else if (lastSent > NetTime.Now - interval) { return; }
            if (alreadyQueued.Add(entity)) { client.PendingPositionUpdates.Enqueue(entity); }
        }
    }

    internal void Clear()
    {
        source = null;
        foreach (var client in recipients) { client.PositionSelection.Clear(); }
        recipients.Clear();
        characters.Clear();
        submarines.Clear();
        items.Clear();
        alreadyQueued.Clear();
    }
}
