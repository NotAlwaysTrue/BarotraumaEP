#if DEBUG || EPPROBE
using System;
using System.Diagnostics;
using System.Threading;

namespace Barotrauma;

// Read-only statistics for testing (DEBUG or EPPROBE builds only).
internal sealed partial class ParallelPatchExecutor
{
    [ThreadStatic] private static long invokeStarted;
    private long requestStarted;

    /// <summary>Patch callbacks forwarded from parallel code.</summary>
    internal long Invocations;
    /// <summary>Stopwatch ticks the calling threads spent in Invoke: queueing, running and waking up.</summary>
    internal long CallerTicks;
    /// <summary>Stopwatch ticks this executor spent running the callbacks.</summary>
    internal long RunTicks;

    partial void InvokeStarting() => invokeStarted = Stopwatch.GetTimestamp();

    partial void InvokeFinished()
    {
        Interlocked.Increment(ref Invocations);
        Interlocked.Add(ref CallerTicks, Stopwatch.GetTimestamp() - invokeStarted);
    }

    partial void RequestStarting() => requestStarted = Stopwatch.GetTimestamp();

    partial void RequestFinished() => Interlocked.Add(ref RunTicks, Stopwatch.GetTimestamp() - requestStarted);

    internal void ResetStatistics()
    {
        Interlocked.Exchange(ref Invocations, 0);
        Interlocked.Exchange(ref CallerTicks, 0);
        Interlocked.Exchange(ref RunTicks, 0);
    }

    internal string DescribeStatistics()
    {
        long count = Interlocked.Read(ref Invocations);
        double caller = Interlocked.Read(ref CallerTicks) * 1000.0 / Stopwatch.Frequency;
        double run = Interlocked.Read(ref RunTicks) * 1000.0 / Stopwatch.Frequency;
        return count == 0 ? "no forwarded callbacks" :
            $"{count} forwarded callbacks, callers waited {caller:0.###} ms ({caller * 1000 / count:0.#} us each), " +
            $"executor ran them for {run:0.###} ms";
    }
}
#endif
