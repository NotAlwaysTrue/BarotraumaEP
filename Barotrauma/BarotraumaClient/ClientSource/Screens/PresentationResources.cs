using System;
using System.Collections.Generic;
using System.Threading;

namespace Barotrauma;

// The producer samples Revision before reading any handle. The graphics thread
// retires handles and advances the fence after it has switched to a newer frame.
internal sealed class PresentationResources
{
    private readonly Queue<(long Revision, IDisposable Resource)> retired = new();
    private long revision;
    private int readers;
    private long releaseAfterDraw = -1;

    internal long Revision => Volatile.Read(ref revision);
    internal bool Drawing => readers > 0;
    internal bool HasRetired => retired.Count > 0;

    internal void Retire(IDisposable resource) => retired.Enqueue((Interlocked.Increment(ref revision), resource));

    internal void ReleaseThrough(long completed)
    {
        if (Drawing)
        {
            releaseAfterDraw = Math.Max(releaseAfterDraw, completed);
            return;
        }
        while (retired.TryPeek(out var entry) && entry.Revision <= completed)
        {
            retired.Dequeue().Resource.Dispose();
        }
    }

    internal DrawScope BeginDraw() => new(this);

    internal readonly struct DrawScope : IDisposable
    {
        private readonly PresentationResources resources;
        internal DrawScope(PresentationResources resources)
        {
            this.resources = resources;
            resources.readers++;
        }

        public void Dispose()
        {
            if (--resources.readers == 0 && resources.releaseAfterDraw >= 0)
            {
                long completed = resources.releaseAfterDraw;
                resources.releaseAfterDraw = -1;
                resources.ReleaseThrough(completed);
            }
        }
    }
}
