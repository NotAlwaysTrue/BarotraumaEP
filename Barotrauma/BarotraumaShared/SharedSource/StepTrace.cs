using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Barotrauma;

// Opt in with EP_STEP_TRACE=<output directory>. One writer per simulation.
// Keep the last completed steps in memory and write only once the worker has stopped.
internal sealed class StepTrace : IDisposable
{
    private static readonly string directory = Environment.GetEnvironmentVariable("EP_STEP_TRACE");
    private static readonly bool enabled = !string.IsNullOrWhiteSpace(directory);
    [ThreadStatic] private static StepTrace current;
    internal static StepTrace Current => enabled ? current : null;
    internal static StepTrace Create() => enabled ? new StepTrace() : null;

    internal readonly record struct Phase(long Ticks, long ThreadBytes)
    {
        internal static Phase Start() => new(Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread());

        internal Phase Elapsed() => new(Stopwatch.GetTimestamp() - Ticks, GC.GetAllocatedBytesForCurrentThread() - ThreadBytes);
    }

    internal struct Stages
    {
        public Phase GameSession, Particles, Level, Characters, StatusEffects, MapEntities, AnimationAndRagdolls, Submarines, Physics;
        public Phase Tasks, Coroutines;
    }

    // Outpost generation runs its own power and item loop outside MapEntity.UpdateAll.
    // Keep its cost in the enclosing step without counting it as scheduled gameplay.
    internal sealed class OutpostWarmup : IDisposable
    {
        private StepTrace owner;
        private Phase start;
        public long Ticks, ThreadBytes;
        public int PowerUpdates, ItemUpdates;

        internal OutpostWarmup Begin(StepTrace trace)
        {
            owner = trace;
            start = Phase.Start();
            current = null;
            return this;
        }

        public void Dispose()
        {
            if (owner == null) { return; }
            current = owner;
            owner = null;
            var elapsed = start.Elapsed();
            Ticks += elapsed.Ticks;
            ThreadBytes += elapsed.ThreadBytes;
        }
    }

    internal struct Sample
    {
        public long Step, Frequency, Deadline, Attempt, Acquired, Completed, DiscardedClockTicks;
        public long ThreadAllocatedBytes;
        public double GcPauseMilliseconds;
        public int Gen0Collections, Gen1Collections, Gen2Collections;
        public Stages Stages;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public OutpostWarmup Outpost;
        public long Networking, NetworkSend;
        public long Items, Power, Topology, Distribution, Conditions, Schedule, ProjectSpecific;
        public bool Send;
        public int Visited, EarlyReturns, PassiveSkips, Updated, ComponentUpdates, BrokenUpdates;
        public int Physics, EffectCalls, SignalSends, SignalReceivers, Sources, Groups;
        public Dictionary<string, int> ComponentTypes;
        public long ComponentLoopTicks;
        public Plugins.Optimization BlockedOptimizations;
        public int FirstSearches, RepeatSearches, ReusedSearches, SearchCandidates, SearchChecked, SearchPaths;
        public long FirstSearchTicks, RepeatSearchTicks, SearchFilterTicks;
    }

    private readonly Sample[] ring = new Sample[8192];
    private int next, count;
    private long allocatedAtStart;
    private TimeSpan pauseAtStart;
    private int gen0AtStart, gen1AtStart, gen2AtStart;
    private int componentDepth;
    internal Sample Pending;

    private StepTrace() { }

    internal void Begin(long step, long deadline, long attempt, long acquired, long discardedClockTicks = 0)
    {
        Pending = new Sample
        {
            Step = step, Frequency = Stopwatch.Frequency, Deadline = deadline,
            Attempt = attempt, Acquired = acquired, DiscardedClockTicks = discardedClockTicks,
            BlockedOptimizations = Plugins.ModCompability.Optimizations.Blocked,
            ComponentTypes = step % 60 == 0 ? new Dictionary<string, int>() : null
        };
        componentDepth = 0;
        pauseAtStart = GC.GetTotalPauseDuration();
        gen0AtStart = GC.CollectionCount(0);
        gen1AtStart = GC.CollectionCount(1);
        gen2AtStart = GC.CollectionCount(2);
        allocatedAtStart = GC.GetAllocatedBytesForCurrentThread();
        current = this;
    }

    internal void MarkSend() => Pending.Send = true;

    internal OutpostWarmup BeginOutpostWarmup() => (Pending.Outpost ??= new OutpostWarmup()).Begin(this);

    internal void RecordSearch(bool first, bool reused, int count, long ticks)
    {
        if (first)
        {
            Pending.FirstSearches++;
            Pending.FirstSearchTicks += ticks;
        }
        else
        {
            Pending.RepeatSearches++;
            Pending.RepeatSearchTicks += ticks;
        }
        if (reused) { Pending.ReusedSearches++; }
        Pending.SearchCandidates += count;
    }

    // Sample one step per second at 60 Hz. Nested item updates are already timed by their caller.
    internal long BeginComponents() => componentDepth++ == 0 ? Stopwatch.GetTimestamp() : 0;

    internal void EndComponents(long start)
    {
        if (--componentDepth == 0) { Pending.ComponentLoopTicks += Stopwatch.GetTimestamp() - start; }
    }

    internal void CountComponent(Type type)
    {
        if (Pending.ComponentTypes is not { } types) { return; }
        string name = type.FullName ?? type.Name;
        types[name] = types.GetValueOrDefault(name) + 1;
    }

    internal void RecordItems(long start, long topologyEnd, long powerEnd, long conditionsEnd, long scheduleEnd, long end)
    {
        Pending.Items = end - start;
        Pending.Power = powerEnd - start;
        Pending.Topology = topologyEnd == 0 ? 0 : topologyEnd - start;
        Pending.Distribution = Pending.Power - Pending.Topology;
        Pending.Conditions = conditionsEnd - powerEnd;
        Pending.Schedule = scheduleEnd - conditionsEnd;
        Pending.ProjectSpecific = end - scheduleEnd;
    }

    internal void Complete(long end)
    {
        Pending.Completed = end;
        Pending.ThreadAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedAtStart;
        // Process-wide deltas can include a collection spanning a step boundary.
        // They overlap the stage timings and must not be added to them.
        Pending.GcPauseMilliseconds = (GC.GetTotalPauseDuration() - pauseAtStart).TotalMilliseconds;
        Pending.Gen0Collections = GC.CollectionCount(0) - gen0AtStart;
        Pending.Gen1Collections = GC.CollectionCount(1) - gen1AtStart;
        Pending.Gen2Collections = GC.CollectionCount(2) - gen2AtStart;
        ring[next] = Pending;
        next = (next + 1) % ring.Length;
        count = Math.Min(count + 1, ring.Length);
        current = null;
    }

    internal void Cancel() => current = null;

    public void Dispose()
    {
        if (current == this) { current = null; }
        if (count == 0) { return; }
        try
        {
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, $"steps-{Environment.ProcessId}-{Guid.NewGuid():N}.jsonl");
            using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write));
            var options = new JsonSerializerOptions { IncludeFields = true };
            int first = (next + ring.Length - count) % ring.Length;
            for (int i = 0; i < count; i++)
            {
                writer.WriteLine(JsonSerializer.Serialize(ring[(first + i) % ring.Length], options));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine($"Could not save step trace: {error.Message}");
        }
        count = 0;
    }
}
