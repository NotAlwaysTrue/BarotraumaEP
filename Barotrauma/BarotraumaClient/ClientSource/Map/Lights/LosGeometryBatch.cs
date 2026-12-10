using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Barotrauma.Lights;

internal sealed class LosGeometryBatch
{
    private const int SegmentsPerJob = 32;
    private readonly List<ConvexHull.LosSegment> segments = new();
    private readonly List<ConvexHull> liveHulls = new();
    private bool needsProjection;
    private VertexPositionColor[] shadows = Array.Empty<VertexPositionColor>();
    private VertexPositionTexture[] penumbras = Array.Empty<VertexPositionTexture>();

    internal VertexPositionColor[] Shadows => shadows;
    internal VertexPositionTexture[] Penumbras => penumbras;
    internal int ShadowCount { get; private set; }
    internal int PenumbraCount { get; private set; }

    private static readonly MethodInfo shadowMethod = AccessTools.Method(typeof(ConvexHull), nameof(ConvexHull.CalculateLosVertices));
    private static readonly MethodInfo penumbraMethod = AccessTools.Method(typeof(ConvexHull), "CalculateLosPenumbraVertices");

    internal void Build(List<ConvexHull> hulls, Rectangle view, Vector2 viewpoint) =>
        BuildGeometry(hulls, view, viewpoint, allowPatchedMethods: true);

    internal void Capture(List<ConvexHull> hulls, Rectangle view, Vector2 viewpoint)
    {
        segments.Clear();
        foreach (var hull in hulls)
        {
            if (!hull.Intersects(view)) { continue; }
            Vector2 offset = hull.ParentEntity?.Submarine?.DrawPosition ?? Vector2.Zero;
            var segment = hull.CaptureLosSegment(viewpoint - offset, offset);
            if (segment.CanProject) { segments.Add(segment); }
        }
        needsProjection = true;
    }

    // The consumer owns this slot until its next frame. Project each published
    // segment straight into its two ranges, without touching live hull buffers.
    internal void PrepareCaptured()
    {
        if (!needsProjection) { return; }
        int count = checked(segments.Count * ConvexHull.LosSegment.VertexCount);
        if (count > shadows.Length) { Array.Resize(ref shadows, Math.Max(count, shadows.Length * 2)); }
        if (count > penumbras.Length) { Array.Resize(ref penumbras, Math.Max(count, penumbras.Length * 2)); }
        int offset = 0;
        foreach (var segment in segments)
        {
            ConvexHull.WriteShadows(segment, shadows.AsSpan(offset, ConvexHull.LosSegment.VertexCount));
            ConvexHull.WritePenumbras(segment, penumbras.AsSpan(offset, ConvexHull.LosSegment.VertexCount));
            offset += ConvexHull.LosSegment.VertexCount;
        }
        ShadowCount = PenumbraCount = count;
        needsProjection = false;
    }

    internal void BuildGeometry(List<ConvexHull> hulls, Rectangle view, Vector2 viewpoint, bool allowPatchedMethods)
    {
        ShadowCount = PenumbraCount = 0;
        // Mods can replace the geometry or touch game state in either original method.
        bool patched = allowPatchedMethods && (Harmony.GetPatchInfo(shadowMethod)?.Owners.Count > 0 ||
                       Harmony.GetPatchInfo(penumbraMethod)?.Owners.Count > 0);
        try
        {
            foreach (var hull in hulls)
            {
                if (!hull.Intersects(view)) { continue; }
                Vector2 offset = hull.ParentEntity?.Submarine?.DrawPosition ?? Vector2.Zero;
                Vector2 localView = viewpoint - offset;
                if (patched)
                {
                    hull.CalculateLosVertices(localView);
                    Append(hull);
                }
                else
                {
                    segments.Add(hull.CaptureLosSegment(localView, offset));
                    liveHulls.Add(hull);
                }
            }

            if (segments.Count >= 2 * SegmentsPerJob)
            {
                int jobs = (segments.Count + SegmentsPerJob - 1) / SegmentsPerJob;
                ThreadManager.Instance.Process.RunParallel("LOS shadow geometry", 0, jobs, CalculateJob);
            }
            else
            {
                CalculateRange(0, segments.Count);
            }

            // RunParallel joins before returning. Each occluder owns its output arrays.
            foreach (var hull in liveHulls) { Append(hull); }
        }
        finally
        {
            segments.Clear();
            liveHulls.Clear();
        }
    }

    private void CalculateJob(int index)
    {
        int start = index * SegmentsPerJob;
        CalculateRange(start, Math.Min(start + SegmentsPerJob, segments.Count));
    }

    private void CalculateRange(int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            liveHulls[i].CalculateShadowVertices(segments[i]);
            liveHulls[i].CalculatePenumbraVertices(segments[i]);
        }
    }

    private void Append(ConvexHull hull)
    {
        ShadowCount = AppendVertices(ref shadows, ShadowCount, hull.ShadowVertices, hull.ShadowVertexCount);
        PenumbraCount = AppendVertices(ref penumbras, PenumbraCount, hull.PenumbraVertices, hull.PenumbraVertexCount);
    }

    private static int AppendVertices<T>(ref T[] destination, int offset, T[] source, int count)
    {
        int end = offset + count;
        if (end > destination.Length) { Array.Resize(ref destination, Math.Max(end, destination.Length * 2)); }
        Array.Copy(source, 0, destination, offset, count);
        return end;
    }
}
