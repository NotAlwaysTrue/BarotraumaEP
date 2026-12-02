using System;
using System.Diagnostics;
using System.Threading;

namespace Barotrauma;

public readonly record struct ClientSimulationTick(long Number, long Deadline, long DiscardedClockTicks)
{
    public const int Rate = 60;
    public const double StepSeconds = 1.0 / Rate;
}

internal static class ClientSimulationClock
{
    internal static void Run(Action<ClientSimulationTick, CancellationToken> update, CancellationToken stopping)
    {
        long frequency = Stopwatch.Frequency;
        long maxDebt = frequency / 4;
        long deadline = Stopwatch.GetTimestamp();
        long step = frequency / ClientSimulationTick.Rate;
        long stepRemainder = frequency % ClientSimulationTick.Rate;
        long remainder = 0;
        long number = 0;
        WaitHandle wake = stopping.WaitHandle;

        while (!stopping.IsCancellationRequested)
        {
            deadline += step;
            remainder += stepRemainder;
            if (remainder >= ClientSimulationTick.Rate)
            {
                deadline++;
                remainder -= ClientSimulationTick.Rate;
            }

            long now = Stopwatch.GetTimestamp();
            while (now < deadline && !stopping.IsCancellationRequested)
            {
                int waitMilliseconds = (int)((deadline - now) * 1000 / frequency);
                if (waitMilliseconds > 1)
                {
                    wake.WaitOne(waitMilliseconds - 1);
                }
                else
                {
                    Thread.Yield();
                }
                now = Stopwatch.GetTimestamp();
            }
            if (stopping.IsCancellationRequested) { return; }

            long discardedTicks = 0;
            if (now - deadline > maxDebt)
            {
                discardedTicks = now - deadline;
                deadline = now;
                remainder = 0;
            }
            update(new ClientSimulationTick(++number, deadline, discardedTicks), stopping);
        }
    }
}
