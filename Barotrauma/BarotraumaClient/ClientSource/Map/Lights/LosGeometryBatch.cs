using System;
using System.Collections.Generic;
using System.Threading;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Barotrauma.Lights;

internal sealed class LosGeometryBatch
{
    // Capturing and dispatching small batches costs more than direct projection.
    private const int MinimumParallelSegments = 1024;
    private const int SegmentsPerJob = 32;
    private readonly List<ConvexHull.LosSegment> segments = new();
    private VertexPositionColor[] shadows = Array.Empty<VertexPositionColor>();
    private VertexPositionTexture[] penumbras = Array.Empty<VertexPositionTexture>();

    internal VertexPositionColor[] Shadows => shadows;
    internal VertexPositionTexture[] Penumbras => penumbras;
    internal int ShadowCount { get; private set; }
    internal int PenumbraCount { get; private set; }

    private readonly HashSet<ConvexHull> seen = new(ReferenceEqualityComparer.Instance);
    private readonly bool useWorkers = !AppContext.TryGetSwitch("ProjectEP.ParallelLosGeometry", out bool enabled) || enabled;

    internal void Build(List<ConvexHull> hulls, Rectangle view, Vector2 viewpoint)
    {
        ShadowCount = PenumbraCount = 0;
        // A patch may observe the order of any visibility test, transform or vertex write.
        // Call the public methods in order if there is no stable, native frame to capture.
        var threads = ThreadManager.Current;
        bool capture = useWorkers && hulls.Count >= MinimumParallelSegments && threads != null &&
            Thread.CurrentThread == threads.MainThread && !threads.Process.Stopping.IsCancellationRequested &&
            ModCompability.CanCapturePositions();
        bool distinct = true;
        try
        {
            foreach (var hull in hulls)
            {
                if (!hull.Intersects(view)) { continue; }
                Vector2 offset = hull.ParentEntity?.Submarine?.DrawPosition ?? Vector2.Zero;
                Vector2 localView = viewpoint - offset;
                if (!capture)
                {
                    hull.CalculateLosVertices(localView);
                    Append(hull);
                }
                else
                {
                    // External hull lists can contain the same output arrays more than once.
                    distinct &= seen.Add(hull);
                    segments.Add(hull.CaptureLosSegment(localView, offset));
                }
            }

            if (distinct && segments.Count >= MinimumParallelSegments && ModCompability.CanCapturePositions())
            {
                int jobs = (segments.Count + SegmentsPerJob - 1) / SegmentsPerJob;
                threads.Process.RunParallel("LOS shadow geometry", 0, jobs, CalculateJob);
            }
            else
            {
                foreach (var segment in segments) { segment.CalculateVertices(); }
            }

            // RunParallel joins before returning. Each occluder owns its output arrays.
            foreach (var segment in segments) { Append(segment.Hull); }
        }
        finally
        {
            segments.Clear();
            seen.Clear();
        }
    }

    private void CalculateJob(int index)
    {
        int start = index * SegmentsPerJob;
        int end = Math.Min(start + SegmentsPerJob, segments.Count);
        for (int i = start; i < end; i++) { segments[i].CalculateVertices(); }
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
