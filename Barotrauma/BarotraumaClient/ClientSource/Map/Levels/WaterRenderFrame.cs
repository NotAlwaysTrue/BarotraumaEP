using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Barotrauma;

internal sealed class WaterRenderFrame
{
    internal readonly record struct Grid(EntityGrid Key, Rectangle Bounds, int FirstSurface, int SurfaceCount);
    internal readonly record struct Surface(Rectangle Bounds, Vector2 PreviousSubPosition, Vector2 SubPosition,
        float WaterLevel, int FirstWave, int WaveCount);

    internal List<Grid> Grids { get; } = new();
    internal List<Surface> Surfaces { get; } = new();
    internal Dictionary<EntityGrid, Vector2> InteriorOffsets { get; } = new();
    private readonly List<float> waveSamples = new();

    internal Vector2 WavePosition { get; private set; }
    internal bool MovingSurfaces { get; private set; }
    internal long Revision { get; private set; }

    internal void Begin(Vector2 wavePosition)
    {
        WavePosition = wavePosition;
        Revision++;
        MovingSurfaces = false;
        Grids.Clear();
        Surfaces.Clear();
        InteriorOffsets.Clear();
        waveSamples.Clear();
    }

    internal void AddSurface(Rectangle bounds, Vector2 previousSubPosition, Vector2 subPosition, float waterLevel,
        ReadOnlySpan<float> waves)
    {
        int firstWave = waveSamples.Count;
        MovingSurfaces |= previousSubPosition != subPosition;
        int end = firstWave + waves.Length;
        waveSamples.EnsureCapacity(end);
        CollectionsMarshal.SetCount(waveSamples, end);
        waves.CopyTo(CollectionsMarshal.AsSpan(waveSamples)[firstWave..]);
        Surfaces.Add(new Surface(bounds, previousSubPosition, subPosition, waterLevel, firstWave, waves.Length));
    }

    internal ReadOnlySpan<float> ReadWaves(Surface surface) =>
        CollectionsMarshal.AsSpan(waveSamples).Slice(surface.FirstWave, surface.WaveCount);
}
