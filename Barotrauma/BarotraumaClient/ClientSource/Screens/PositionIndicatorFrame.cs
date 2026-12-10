using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Barotrauma;

internal sealed class PositionIndicatorFrame
{
    private enum Icon { Submarine, Shuttle, Wreck, Cave, Outpost, Ruin, Enemy, Corpse, Beacon }
    private readonly record struct Marker(Vector2 Position, float HideDistance, Icon Icon, Color Color);
    private readonly List<Marker> markers = new();

    internal void Capture(IReadOnlyList<Character> characters)
    {
        markers.Clear();
        foreach (var sub in Submarine.MainSubs)
        {
            if (sub == null || Level.Loaded != null && sub.WorldPosition.Y < Level.MaxEntityDepth) { continue; }
            markers.Add(new(sub.SubBody != null ? sub.WorldPosition : sub.HiddenSubPosition,
                Math.Max(sub.Borders.Width, sub.Borders.Height), sub.Info.HasTag(SubmarineTag.Shuttle) ? Icon.Shuttle : Icon.Submarine,
                (sub == Submarine.MainSub ? Color.LightBlue : GUIStyle.Red) * 0.5f));
        }
        if (!GameMain.DevMode) { return; }
        if (Level.Loaded is { } level)
        {
            foreach (var cave in level.Caves) { markers.Add(new(cave.StartPos.ToVector2(), 3000, Icon.Cave, Color.Yellow * 0.5f)); }
        }
        foreach (var sub in Submarine.Loaded)
        {
            if (Array.IndexOf(Submarine.MainSubs, sub) >= 0) { continue; }
            var (icon, color) = sub.Info.Type switch
            {
                SubmarineType.Outpost => (Icon.Outpost, Color.LightGreen),
                SubmarineType.Wreck => (Icon.Wreck, Color.SaddleBrown),
                SubmarineType.BeaconStation => (Icon.Beacon, Color.Azure),
                SubmarineType.Ruin => (Icon.Ruin, Color.Purple),
                _ => (Icon.Submarine, (sub.TeamID switch
                {
                    CharacterTeamType.Team1 => Color.LightBlue,
                    CharacterTeamType.Team2 => GUIStyle.Red,
                    CharacterTeamType.FriendlyNPC => GUIStyle.Yellow,
                    _ => Color.Green
                }) * 0.5f)
            };
            if (sub.Info.SubmarineClass == SubmarineClass.Transport) { color *= 0.75f; }
            markers.Add(new(sub.WorldPosition, Math.Max(sub.Borders.Width, sub.Borders.Height), icon, color));
        }
        foreach (var character in characters)
        {
            if (character.TeamID != CharacterTeamType.None) { continue; }
            markers.Add(new(character.WorldPosition, 3000, character.IsDead ? Icon.Corpse : Icon.Enemy,
                (character.IsDead ? Color.DarkGray : Color.DarkRed) * 0.5f));
        }
    }

    [SnapshotDraw]
    internal void Draw(SpriteBatch batch, Camera camera)
    {
        foreach (var marker in markers)
        {
            var style = marker.Icon switch
            {
                Icon.Shuttle => GUIStyle.ShuttleIcon,
                Icon.Wreck => GUIStyle.WreckIcon,
                Icon.Cave => GUIStyle.CaveIcon,
                Icon.Outpost => GUIStyle.OutpostIcon,
                Icon.Ruin => GUIStyle.RuinIcon,
                Icon.Enemy => GUIStyle.EnemyIcon,
                Icon.Corpse => GUIStyle.CorpseIcon,
                Icon.Beacon => GUIStyle.BeaconIcon,
                _ => GUIStyle.SubLocationIcon
            };
            if (style.Value?.Sprite is { } sprite)
            {
                GUI.DrawIndicator(batch, marker.Position, camera, marker.HideDistance, sprite, marker.Color);
            }
        }
    }
}
