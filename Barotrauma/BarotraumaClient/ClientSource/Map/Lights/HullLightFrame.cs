using Microsoft.Xna.Framework;
using System.Collections.Generic;

namespace Barotrauma.Lights;

internal sealed class HullLightFrame
{
    internal readonly record struct HullArea(Rectangle Rect, Vector2 PreviousOffset, Vector2 Offset, Color Ambient);
    internal readonly record struct GapGlow(Vector2 Previous, Vector2 Position, Point Size, float Noise);

    internal readonly List<HullArea> Areas = new();
    internal readonly List<GapGlow> Glows = new();
    internal float Time { get; private set; }

    internal void Capture(Dictionary<Hull, Rectangle> visible = null)
    {
        Time = (float)Timing.TotalTime;
        Areas.Clear();
        if (visible != null)
        {
            foreach (var (hull, rect) in visible) { Areas.Add(new(rect, Vector2.Zero, Vector2.Zero, hull.AmbientLight)); }
        }
        else
        {
            foreach (Hull hull in Hull.HullList)
            {
                if (hull.IsHidden) { continue; }
                Areas.Add(new(hull.Rect, hull.Submarine?.PreviousDrawPosition ?? Vector2.Zero,
                    hull.Submarine?.Position ?? Vector2.Zero, hull.AmbientLight));
            }
        }
        Glows.Clear();
        foreach (Gap gap in Gap.GapList)
        {
            if (gap.IsRoomToRoom || gap.Open <= 0 || gap.ConnectedWall == null) { continue; }
            Glows.Add(new(gap.Position + (gap.Submarine?.PreviousDrawPosition ?? Vector2.Zero),
                gap.WorldPosition, gap.Rect.Size, gap.GlowEffectT));
        }
    }
}
