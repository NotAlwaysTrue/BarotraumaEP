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

    internal PresentationFrameBuffer(Func<T> create)
    {
        slots = new[] { create(), create(), create() };
    }

    internal T Writable => slots[writable];

    internal void Publish() =>
        writable = Interlocked.Exchange(ref middle, writable | Published) & SlotMask;

    // The caller can use the result until its next read.
    internal T ReadLatest()
    {
        if ((Volatile.Read(ref middle) & Published) != 0)
        {
            readable = Interlocked.Exchange(ref middle, readable) & SlotMask;
            hasReadFrame = true;
        }
        return hasReadFrame ? slots[readable] : null;
    }
}
