using System;
using System.Runtime.CompilerServices;

namespace Barotrauma;

public partial class Item
{
    private static readonly PlayerRangeGrid passiveItemPlayers = new();
    private bool hasCustomItemComponent, hasConfiguredStatusEffect;
    private float skippedUpdateTime, timeToPassiveUpdate;
    private bool onPassiveSchedule;

    internal static float PreparePassiveUpdates(float deltaTime)
    {
#if SERVER
        if (GameMain.Server?.ServerSettings is not { } settings) { return 0; }
#else
        ref readonly var settings = ref GameSettings.CurrentConfig;
#endif
        float interval = settings.PassiveItemUpdateInterval;
        float radius = settings.PassiveItemMaxDistance;
        if (!float.IsFinite(interval) || interval <= deltaTime || !float.IsFinite(radius) || radius < 0) { return 0; }

        passiveItemPlayers.Reset(radius);
        var localPlayer = Character.Controlled;
        if (localPlayer is { Removed: false }) { passiveItemPlayers.Add(localPlayer.WorldPosition); }
        if (GameMain.NetworkMember?.ConnectedClients is { } clients)
        {
            for (int i = 0; i < clients.Count; i++)
            {
                var client = clients[i];
                if (client.InGame && client.Character is { Removed: false } player && player != localPlayer)
                {
                    passiveItemPlayers.Add(player.WorldPosition);
                }
            }
        }
        return interval;
    }

    // Only the zero-interval path can elide a call. A pending passive update must
    // still clear or apply its accumulated time, even when the item is inactive.
    internal bool CanSkipInactiveUpdate() =>
        !IsActive && !onPassiveSchedule && !hasCustomItemComponent &&
        skippedUpdateTime == 0 && GetType() == typeof(Item);

    // Keep the call site observable when Harmony installs a hook after warmup.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void UpdateOnSchedule(float deltaTime, Camera cam, float interval)
    {
        if (interval == 0 && !onPassiveSchedule)
        {
#if SERVER
            using var immediateTiming = ServerEntityTimings.Measure(this);
#endif
            Update(deltaTime, cam);
            return;
        }
        if (interval > 0 && IsActive && !IsDisabled && !IsInRemoveQueue && !hasCustomItemComponent &&
            (!hasConfiguredStatusEffect || !passiveItemPlayers.Contains(GetRootInventoryOwner().WorldPosition)))
        {
            if (!onPassiveSchedule)
            {
                // Run immediately on entry, then spread deadlines across the interval by entity ID.
                timeToPassiveUpdate = ((ID * 40503u) & 0xffff) * (1f / 65536f) * interval;
                onPassiveSchedule = true;
            }
            else
            {
                timeToPassiveUpdate = Math.Min(timeToPassiveUpdate, interval) - deltaTime;
                if (timeToPassiveUpdate > 0)
                {
                    skippedUpdateTime += deltaTime;
                    if (StepTrace.Current is { } trace) { trace.Pending.PassiveSkips++; }
                    return;
                }
                timeToPassiveUpdate += interval;
            }
        }
        else
        {
            onPassiveSchedule = false;
            if (!IsActive || IsDisabled || IsInRemoveQueue) { skippedUpdateTime = 0; }
        }

        deltaTime += skippedUpdateTime;
        skippedUpdateTime = 0;
#if SERVER
        using var scheduledTiming = ServerEntityTimings.Measure(this);
#endif
        Update(deltaTime, cam);
    }
}
