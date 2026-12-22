using System;
using System.Threading;

namespace Barotrauma;

// One producer and one consumer. The producer owns its writable slot and the
// consumer owns its readable slot. Exchanging with the middle slot transfers
// ownership without allowing either side to touch the other side's slot.
internal sealed class PresentationFrameBuffer<T> where T : class
{
    private const int Published = 4;
    private const int SlotMask = Published - 1;
    private readonly T[] slots;
    private int writable;
    private int middle = 1;
    private int readable = 2;
    private bool hasReadFrame;
    private bool sampledThisCycle;

    internal PresentationFrameBuffer(Func<T> create)
    {
        slots = new[] { create(), create(), create() };
    }

    internal T Writable => slots[writable];

    // Only used while the producer is between steps.
    internal bool HasUnreadPublication => (Volatile.Read(ref middle) & Published) != 0;

    // Only the exchange can tell us whether a publication was actually displaced.
    internal bool Publish()
    {
        int previous = Interlocked.Exchange(ref middle, writable | Published);
        writable = previous & SlotMask;
        return (previous & Published) != 0;
    }

    // Main-thread only. Nested consumers cannot release the readable slot by
    // asking for a frame again while the producer publishes subsequent ticks.
    internal void BeginReadCycle() => sampledThisCycle = false;

    internal T ReadForCycle(out bool firstRead, out bool consumed)
    {
        consumed = false;
        firstRead = !sampledThisCycle;
        if (!firstRead) { return hasReadFrame ? slots[readable] : null; }
        sampledThisCycle = true;
        if ((Volatile.Read(ref middle) & Published) != 0)
        {
            readable = Interlocked.Exchange(ref middle, readable) & SlotMask;
            consumed = true;
            hasReadFrame = true;
        }
        return hasReadFrame ? slots[readable] : null;
    }
}
