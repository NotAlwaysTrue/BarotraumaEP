using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;

namespace Barotrauma;

// A remote player's body and view target have the same owner for self-exclusion.
internal sealed class PlayerPositionIndex
{
    private readonly WorldPositionIndex<Character> positions = new();
    private readonly List<Character> remotePlayers = new();

    internal void Clear()
    {
        positions.Clear();
        remotePlayers.Clear();
    }

    internal void Capture(bool snapshot)
    {
        Clear();
        foreach (var player in Character.CharacterList)
        {
            if (!player.IsRemotePlayer) { continue; }
            remotePlayers.Add(player);
            if (!snapshot) { continue; }
            positions.Add(player.WorldPosition, player);
            if (player.ViewTarget is { } target) { positions.Add(target.WorldPosition, player); }
        }
#if SERVER
        foreach (var client in GameMain.Server.ConnectedClients)
        {
            if (client.SpectatePos is { } camera) { positions.Add(camera, null); }
        }
#endif
        positions.Build();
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

    internal float NearestSquared(Vector2 position, Character exclude, float best = float.MaxValue) =>
        positions.NearestSquared(position, exclude, best);
}
