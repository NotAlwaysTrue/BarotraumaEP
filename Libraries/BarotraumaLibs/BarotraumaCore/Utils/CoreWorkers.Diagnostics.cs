#if DEBUG || EPPROBE
using System;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace Barotrauma;

// Read-only statistics for testing (DEBUG or EPPROBE builds only).
internal sealed partial class CoreWorkers
{
    [ThreadStatic] private static long iterationsOnThread;

    static partial void CountIterations(long count) => iterationsOnThread += count;

    private sealed partial class Lane
    {
        /// <summary>Batches this core's compute threads were woken for (they may find no work left).</summary>
        internal long Batches;
        /// <summary>Loop iterations this core's compute threads ran.</summary>
        internal long Iterations;
        /// <summary>Stopwatch ticks this core's compute threads spent in batches, summed over its threads.</summary>
        internal long BusyTicks;

        internal void ResetStatistics()
        {
            Interlocked.Exchange(ref Batches, 0);
            Interlocked.Exchange(ref Iterations, 0);
            Interlocked.Exchange(ref BusyTicks, 0);
        }
    }

    // A core can run more than one compute thread (one per hyperthread); each adds to its core's Lane.
    private sealed partial class ComputeWorker
    {
        [ThreadStatic] private static long batchStarted;

        partial void BatchStarting()
        {
            batchStarted = Stopwatch.GetTimestamp();
            iterationsOnThread = 0;
        }

        partial void BatchFinished()
        {
            Interlocked.Increment(ref Lane.Batches);
            Interlocked.Add(ref Lane.Iterations, iterationsOnThread);
            Interlocked.Add(ref Lane.BusyTicks, Stopwatch.GetTimestamp() - batchStarted);
        }
    }
    internal void ResetStatistics()
    {
        foreach (Lane lane in lanes) { lane.ResetStatistics(); }
    }

    /// <summary>One line per compute thread that ran: core, batches, iterations, busy time.</summary>
    internal string DescribeStatistics()
    {
        var text = new StringBuilder();
        foreach (Lane lane in lanes)
        {
            long batches = Interlocked.Read(ref lane.Batches);
            if (batches == 0) { continue; }
            double busy = Interlocked.Read(ref lane.BusyTicks) * 1000.0 / Stopwatch.Frequency;
            text.AppendLine($"core {lane.Core.Id}: {batches} batches, {Interlocked.Read(ref lane.Iterations)} iterations, busy {busy:0.###} ms");
        }
        return text.Length == 0 ? "no batches" : text.ToString().TrimEnd();
    }
}
#endif
