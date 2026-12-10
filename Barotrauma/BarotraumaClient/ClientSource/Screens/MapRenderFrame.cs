using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Barotrauma.Items.Components;

namespace Barotrauma;

internal sealed class MapRenderFrame
{
    internal readonly record struct DamageEntry(Structure Structure, float Depth, int Order);
    private readonly List<MapEntity> front = new(), back = new();
    private readonly List<DamageEntry> damaged = new();
    private readonly List<Hull.PaintSample> paint = new();
    private readonly List<IDrawableComponent> itemComponents = new();
    private readonly Dictionary<Item, Item.DrawState> items = new();
    internal Item.DrawState? GetItem(Item item) => items.TryGetValue(item, out var state) ? state : null;
    internal ReadOnlySpan<IDrawableComponent> GetComponents(Item.DrawState state) =>
        CollectionsMarshal.AsSpan(itemComponents).Slice(state.ComponentStart, state.ComponentCount);
    private readonly Dictionary<Hull, (int Start, int Count, Vector2 Previous, Vector2 Offset)> paintedHulls = new();
    private readonly List<MapEntity> backgrounds = new(), outpostBackgrounds = new(), interior = new();
    private readonly List<Hull> painted = new();
    internal IReadOnlyList<MapEntity> Front => front;
    internal IReadOnlyList<MapEntity> Back => back;
    internal IReadOnlyList<DamageEntry> Damage => damaged;
    internal IReadOnlyList<MapEntity> Backgrounds => backgrounds;
    internal IReadOnlyList<MapEntity> OutpostBackgrounds => outpostBackgrounds;
    internal IReadOnlyList<MapEntity> Interior => interior;
    internal IReadOnlyList<Hull> Painted => painted;

    internal ReadOnlySpan<Hull.PaintSample> GetPaint(Hull hull, float alpha, out Vector2 offset)
    {
        if (!paintedHulls.TryGetValue(hull, out var area)) { offset = default; return default; }
        offset = Vector2.Lerp(area.Previous, area.Offset, alpha);
        return CollectionsMarshal.AsSpan(paint).Slice(area.Start, area.Count);
    }

    internal void Capture(List<MapEntity> visible)
    {
        front.Clear();
        back.Clear();
        damaged.Clear();
        backgrounds.Clear();
        outpostBackgrounds.Clear();
        interior.Clear();
        paint.Clear();
        items.Clear();
        itemComponents.Clear();
        paintedHulls.Clear();
        painted.Clear();
        foreach (var entity in visible)
        {
            if (entity is Item item) { items[item] = item.CaptureDrawState(itemComponents); }
            if (entity is Hull { SupportsPaintedColors: true } hull)
            {
                int start = paint.Count;
                hull.CapturePaint(paint);
                if (paint.Count != start)
                {
                    painted.Add(hull);
                    paintedHulls.Add(hull, (start, paint.Count - start, hull.Submarine?.PreviousDrawPosition ?? Vector2.Zero,
                        hull.Submarine?.Position ?? Vector2.Zero));
                }
            }
            if (entity.DrawOverWater) { front.Add(entity); }
            if (entity.DrawBelowWater)
            {
                back.Add(entity);
                if (entity is not Structure wall || wall.SpriteDepth < 0.9f) { interior.Add(entity); }
                if (entity is Structure s && (s.SpriteDepth >= 0.9f || s.Prefab.BackgroundSprite != null))
                {
                    var group = s.Submarine is { Info.OutpostGenerationParams.DrawBehindSubs: true } ? outpostBackgrounds : backgrounds;
                    group.Add(s);
                }
            }
            if (entity is Structure { DrawDamageEffect: true } structure)
            {
                damaged.Add(new(structure, structure.GetDrawDepth(), damaged.Count));
            }
        }
        damaged.Sort(static (a, b) =>
        {
            int byDepth = b.Depth.CompareTo(a.Depth);
            return byDepth == 0 ? a.Order.CompareTo(b.Order) : byDepth;
        });
    }
}
