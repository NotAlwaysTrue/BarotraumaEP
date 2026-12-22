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

        internal void Accumulate(ref Phase total)
        {
            var elapsed = Elapsed();
            total = new(total.Ticks + elapsed.Ticks, total.ThreadBytes + elapsed.ThreadBytes);
        }
    }

    // Count recursive callbacks, but only time the outermost call of each kind.
    internal struct Callback
    {
        public int Calls;
        public Phase Total;
        private int depth;
        private Phase start;

        internal void Enter()
        {
            Calls++;
            if (depth++ == 0) { start = Phase.Start(); }
        }

        internal void Leave()
        {
            if (--depth == 0) { start.Accumulate(ref Total); }
        }
    }

    internal readonly ref struct CallbackScope
    {
        private readonly ref Callback callback;
        private readonly bool active;

        internal CallbackScope(ref Callback callback)
        {
            this.callback = ref callback;
            active = true;
            callback.Enter();
        }

        public void Dispose()
        {
            if (active) { callback.Leave(); }
        }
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
        public Phase NearbySearch, ContainerScan, DelayedSignalLookup;
        public int NearbyQueries, NearbyCharacters, NearbyItems, NearbyPowered, NearbyTargetsAdded;
        public int NearbyFilterVisits, NearbyFilterHits;
        public int ContainerScans, ContainerEntries, DelayedLookups, DelayedDuplicates;
        public int RelayFormats;
        public long RelayFormatBytes;
        public Callback AppliedEffects, SignalDelivery;
        public int SafetySearches, SafetyCandidates;
        public long SafetySearchTicks;
        public int PathSearches, PathStartShortcuts, PathEndShortcuts, PathCandidates;
#if SERVER
        public Phase PositionPrepare, PositionParallelSelection, PositionLiveSelection, PositionQueue, PositionTrial, PositionWrite;
        public int PositionSelected, PositionQueued, PositionAttempts, PositionWritten, PositionOverflows, PositionErrors, PositionBytes;
#elif CLIENT
        public long PresentationTicks;
        public bool FullPresentation, ReplacedUnread;
#endif
    }

    private readonly Sample[] ring = new Sample[8192];
    private int next, count;
    private long allocatedAtStart;
    private TimeSpan pauseAtStart;
    private int gen0AtStart, gen1AtStart, gen2AtStart;
    private int componentDepth;
    internal Sample Pending;

#if CLIENT
    // Main thread only. Never write draw timings into the worker's pending step.
    internal static bool Enabled => enabled;
    private readonly record struct DrawEvent(long At, string Event, long? Step, long Ticks, int Count);
    private readonly DrawEvent[] draws = new DrawEvent[32768];
    private int nextDraw, drawCount;

    internal void RecordDraw(string name, long? step = null, long ticks = 0, int count = 0) =>
        AppendDraw(new DrawEvent(Stopwatch.GetTimestamp(), name, step, ticks, count));

    // An uncapped client can poll the same veto repeatedly while waiting for a
    // handoff. Keep the first timestamp and the exact count within one millisecond.
    internal void RecordDrawVeto(string reason)
    {
        long now = Stopwatch.GetTimestamp();
        if (drawCount > 0)
        {
            ref DrawEvent last = ref draws[nextDraw == 0 ? draws.Length - 1 : nextDraw - 1];
            if (last.Event == reason && last.Count > 0 && now - last.At < Stopwatch.Frequency / 1000)
            {
                last = last with { Count = last.Count + 1 };
                return;
            }
        }
        AppendDraw(new DrawEvent(now, reason, null, 0, 1));
    }

    private void AppendDraw(DrawEvent sample)
    {
        draws[nextDraw] = sample;
        nextDraw = (nextDraw + 1) % draws.Length;
        drawCount = Math.Min(drawCount + 1, draws.Length);
    }
#endif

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
        Pending.SignalSends = Pending.SignalDelivery.Calls;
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
            string suffix = $"{Environment.ProcessId}-{Guid.NewGuid():N}.jsonl";
            var options = new JsonSerializerOptions { IncludeFields = true };
            Write("steps", ring, next, count);
#if CLIENT
            if (drawCount > 0) { Write("draws", draws, nextDraw, drawCount); }
            drawCount = 0;
#endif

            void Write<T>(string name, T[] samples, int cursor, int length)
            {
                string path = Path.Combine(directory, $"{name}-{suffix}");
                using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write));
                int first = (cursor + samples.Length - length) % samples.Length;
                for (int i = 0; i < length; i++)
                {
                    writer.WriteLine(JsonSerializer.Serialize(samples[(first + i) % samples.Length], options));
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine($"Could not save step trace: {error.Message}");
        }
        count = 0;
    }
}
