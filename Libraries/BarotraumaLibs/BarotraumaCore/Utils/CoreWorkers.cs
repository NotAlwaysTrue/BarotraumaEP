using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Barotrauma;

// Own only threads created by EP. The CLR pool remains available for async I/O and other tasks.
internal sealed partial class CoreWorkers : IDisposable
{
    private sealed partial class Lane(PhysicalCore core)
    {
        internal readonly PhysicalCore Core = core;
        internal int Dedicated;
    }

    private sealed partial class ComputeWorker(Lane lane, int[] affinity)
    {
        internal readonly Lane Lane = lane;
        private SemaphoreSlim? wake;
        private Batch? pending;
        private Thread? thread;
        private bool stopping;

        // Implemented in CoreWorkers.Diagnostics.cs (DEBUG or EPPROBE builds only).
        // Without an implementation the compiler removes the calls.
        partial void BatchStarting();
        partial void BatchFinished();

        // Called under the allocator lock. Report an affinity failure before accepting a batch.
        internal void Start(CoreWorkers scheduler)
        {
            if (thread != null) { return; }
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var signal = new SemaphoreSlim(0, 1);
            stopping = false;
            var worker = new Thread(() =>
            {
                try { scheduler.TryBind(() => PhysicalCore.Bind(affinity)); }
                catch (Exception error) { ready.SetException(error); return; }
                onComputeWorker = true;
                // UnsafeStart gives each lane a clean context for jobs submitted with flow suppressed.
                var workerContext = ExecutionContext.Capture()!;
                ready.SetResult();
                while (true)
                {
                    signal.Wait();
                    Batch? batch = Interlocked.Exchange(ref pending, null);
                    if (Volatile.Read(ref stopping)) { return; }
                    BatchStarting();
                    batch?.Execute(workerContext);
                    BatchFinished();
                }
            })
            {
                IsBackground = true,
                Name = $"EP compute (core {Lane.Core.Id})"
            };
            try
            {
                worker.UnsafeStart();
                ready.Task.GetAwaiter().GetResult();
            }
            catch
            {
                Volatile.Write(ref stopping, true);
                signal.Release();
                if (worker.IsAlive) { worker.Join(); }
                signal.Dispose();
                throw;
            }
            wake = signal;
            thread = worker;
        }

        internal void Enqueue(Batch batch)
        {
            // The owner submits batches synchronously. By the next submission, any unread
            // notification belongs to a completed batch that this lane never joined.
            if (Interlocked.Exchange(ref pending, batch) == null) { wake!.Release(); }
        }

        internal void Stop()
        {
            if (thread == null) { return; }
            Volatile.Write(ref stopping, true);
            if (wake!.CurrentCount == 0) { wake.Release(); }
            thread.Join();
            wake.Dispose();
        }
    }

    private sealed class Batch(int start, int end, int workers, Action<int> action, CancellationToken token, ParallelPatchExecutor patches)
    {
        private const int Finished = -1;
        private int participants;
        private readonly TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ExecutionContext? context = ExecutionContext.Capture();
        private readonly int chunk = (int)Math.Clamp(((long)end - start) / (workers * 8L), 1, 64);
        private long next = start;
        private List<Exception>? failures;

        internal bool IsFinished => Volatile.Read(ref participants) == Finished;

        internal void Execute(ExecutionContext workerContext)
        {
            // Publish participation before taking work. A worker notified after all chunks
            // were claimed can leave without making the caller wait for it.
            int count = Volatile.Read(ref participants);
            while (true)
            {
                if (count == Finished || Volatile.Read(ref next) >= end) { return; }
                int observed = Interlocked.CompareExchange(ref participants, count + 1, count);
                if (observed == count) { break; }
                count = observed;
            }

            try
            {
                ExecutionContext.Run(context ?? workerContext, static state => ((Batch)state!).Run(), this);
            }
            catch (Exception error)
            {
                lock (this) { (failures ??= new List<Exception>()).Add(error); }
            }
            finally
            {
                // Every participant leaves after work is exhausted, canceled, or failed.
                // Close registration atomically when the last one leaves.
                count = Volatile.Read(ref participants);
                while (true)
                {
                    int remaining = count == 1 ? Finished : count - 1;
                    int observed = Interlocked.CompareExchange(ref participants, remaining, count);
                    if (observed == count)
                    {
                        if (remaining == Finished) { completed.SetResult(); }
                        break;
                    }
                    count = observed;
                }
            }
        }

        private void Run()
        {
            using var update = new ThreadManager.ParallelUpdate(patches);
            while (Volatile.Read(ref failures) == null && !token.IsCancellationRequested)
            {
                long first = Interlocked.Add(ref next, chunk) - chunk;
                if (first >= end) { return; }
                long last = Math.Min(first + chunk, end);
                for (long i = first; i < last; i++) { action((int)i); }
                CountIterations(last - first);
            }
        }

        internal void Wait()
        {
            bool interrupted = false;
            while (!completed.Task.IsCompleted)
            {
                try { completed.Task.GetAwaiter().GetResult(); }
                catch (ThreadInterruptedException) { interrupted = true; }
            }
            if (failures != null && !(token.IsCancellationRequested &&
                failures.All(e => e is OperationCanceledException canceled && canceled.CancellationToken == token)))
            {
                throw new AggregateException(failures);
            }
            token.ThrowIfCancellationRequested();
            if (interrupted) { throw new ThreadInterruptedException(); }
        }
    }

    [ThreadStatic] private static bool onComputeWorker;
    static partial void CountIterations(long count);
    internal static bool IsComputeWorker => onComputeWorker;
    private readonly object gate = new();
    private readonly Lane[] lanes;
    private readonly ComputeWorker[] computeCandidates;
    private readonly Lane[] dedicatedLanes;
    private readonly bool spreadDedicated;
    private readonly bool automatic;
    private int affinityDisabled;
    private readonly bool dedicatedSharesComputeLanes;
    private readonly PhysicalCore? renderCore;
    private readonly PhysicalCore? simulationCore;
    private ComputeWorker[] computeWorkers;
    private int runningBatch;
    private sealed class DedicatedThread(int id, Lane lane)
    {
        internal readonly int Id = id;
        internal Lane Lane = lane;
    }
    private readonly List<DedicatedThread> dedicated = new();

    internal CoreWorkers(PhysicalCore[] cores, bool automatic, bool reserveClientCores = false, bool enableHyperthreading = false)
    {
        this.automatic = automatic;
        lanes = cores.Select(c => new Lane(c)).ToArray();
        int fastest = cores.Max(c => c.Performance);
        bool hybrid = automatic && cores.Any(c => c.Performance < fastest);
        Lane[] eligible = hybrid ? lanes.Where(lane => lane.Core.Performance == fastest).ToArray() : lanes;
        Lane[] available = lanes;
        if (reserveClientCores)
        {
            Lane simulation = eligible[0];
            Lane render = eligible.Length > 1 ? eligible[1] : simulation;
            simulationCore = simulation.Core;
            renderCore = render.Core;
            available = lanes.Where(lane => lane != simulation && lane != render).ToArray();
            eligible = eligible.Where(lane => lane != simulation && lane != render).ToArray();
            if (available.Length == 0) { available = new[] { render }; }
        }

        // Give each physical core one worker before using any of its SMT siblings.
        var candidates = new List<ComputeWorker>();
        int maxSiblings = enableHyperthreading ? Math.Max(1, cores.Max(core => core.LogicalCpus.Length)) : 1;
        for (int sibling = 0; sibling < maxSiblings; sibling++)
        {
            foreach (Lane lane in eligible)
            {
                int[] cpus = lane.Core.LogicalCpus;
                if (enableHyperthreading && cpus.Length > 0)
                {
                    if (sibling < cpus.Length) { candidates.Add(new ComputeWorker(lane, [cpus[sibling]])); }
                }
                else if (sibling == 0)
                {
                    candidates.Add(new ComputeWorker(lane, cpus));
                }
            }
        }
        computeCandidates = computeWorkers = candidates.ToArray();
        Lane[] efficiencyLanes = hybrid
            ? available.Where(lane => lane.Core.Performance < fastest).ToArray()
            : Array.Empty<Lane>();
        spreadDedicated = efficiencyLanes.Length > 0;
        // Keep one candidate available for forward progress when the budget permits it.
        Lane? protectedLane = eligible.FirstOrDefault();
        Lane[] unprotected = available.Where(lane => lane != protectedLane).Reverse().ToArray();
        dedicatedLanes = spreadDedicated ? efficiencyLanes : unprotected.Length > 0 ? unprotected : available;
        dedicatedSharesComputeLanes = dedicatedLanes.Any(lane => eligible.Contains(lane) && lane != protectedLane);
    }

    private bool TryBind(Action bind)
    {
        if (Volatile.Read(ref affinityDisabled) != 0) { return false; }
        try
        {
            bind();
            return true;
        }
        catch (Exception error) when (automatic && PhysicalCore.IsAffinityError(error))
        {
            if (Interlocked.Exchange(ref affinityDisabled, 1) == 0)
            {
                Console.Error.WriteLine($"CPU affinity unavailable. Starting subsequent EP threads without pinning: {error.Message}");
            }
            return false;
        }
    }

    internal Action? BindRenderThread()
    {
        var core = renderCore ?? throw new InvalidOperationException("Client cores were not reserved.");
        Action? restore = null;
        TryBind(() => restore = core.BindTemporarily());
        return restore;
    }

    internal void BindSimulationThread()
    {
        var core = simulationCore ?? throw new InvalidOperationException("Client cores were not reserved.");
        TryBind(() => core.Bind());
    }

    internal void BindPatchExecutor()
    {
        // Share the configured budget. Prefer the cores outside the client render and simulation pair.
        var shared = lanes.Where(lane => lane.Core != renderCore && lane.Core != simulationCore).ToArray();
        int[] cpus = (shared.Length > 0 ? shared : lanes).SelectMany(lane => lane.Core.LogicalCpus).ToArray();
        TryBind(() => PhysicalCore.BindWithinBudget(cpus));
    }

    internal Action? EnterDedicated()
    {
        DedicatedThread registration;
        lock (gate)
        {
            var chosen = DedicatedLane(dedicated.Count);
            int id = 0;
            if (!TryBind(() =>
                {
                    id = PhysicalCore.CurrentNativeThreadId;
                    chosen.Core.Bind();
                }))
            {
                return null;
            }
            registration = new DedicatedThread(id, chosen);
            dedicated.Add(registration);
            chosen.Dedicated++;
            RefreshComputeLanes();
        }
        return Release;

        void Release()
        {
            lock (gate)
            {
                int slot = dedicated.IndexOf(registration);
                var tail = dedicated[^1];
                dedicated[slot] = tail;
                dedicated.RemoveAt(dedicated.Count - 1);
                registration.Lane.Dedicated--;
                // Fill the vacated slot so two surviving dedicated threads still share one core.
                if (Volatile.Read(ref affinityDisabled) == 0 && slot < dedicated.Count && tail.Lane != DedicatedLane(slot))
                {
                    var destination = DedicatedLane(slot);
                    try
                    {
                        destination.Core.Bind(tail.Id);
                        tail.Lane.Dedicated--;
                        tail.Lane = destination;
                        destination.Dedicated++;
                    }
                    catch (Win32Exception error)
                    {
                        Console.Error.WriteLine($"Could not move EP dedicated thread {tail.Id} to core {destination.Core.Id}: {error.Message}");
                    }
                }
                RefreshComputeLanes();
            }
        }
    }

    private Lane DedicatedLane(int slot)
    {
        // Fill pairs on homogeneous cores, then spread any overflow evenly.
        int lane = !spreadDedicated && slot < dedicatedLanes.Length * 2 ? slot / 2 : slot % dedicatedLanes.Length;
        return dedicatedLanes[lane];
    }

    private void RefreshComputeLanes()
    {
        if (dedicatedSharesComputeLanes)
        {
            computeWorkers = computeCandidates.Where(worker => worker.Lane == computeCandidates[0].Lane || worker.Lane.Dedicated == 0).ToArray();
        }
    }

    internal bool TryRun(int start, int end, Action<int> action, CancellationToken token, ParallelPatchExecutor patches)
    {
        token.ThrowIfCancellationRequested();
        if (start >= end) { return true; }
        // The lane handoffs belong to one batch at a time. Another authorized caller
        // can run its iterations inline without waiting for the active batch.
        if (Interlocked.CompareExchange(ref runningBatch, 1, 0) != 0) { return false; }
        try
        {
            Batch batch;
            lock (gate)
            {
                int count = (int)Math.Min((long)end - start, computeWorkers.Length);
                if (count == 0) { return false; }
                for (int i = 0; i < count; i++) { computeWorkers[i].Start(this); }
                batch = new Batch(start, end, count, action, token, patches);
                for (int i = 0; i < count && !batch.IsFinished; i++)
                {
                    computeWorkers[i].Enqueue(batch);
                }
            }
            batch.Wait();
            return true;
        }
        finally
        {
            Volatile.Write(ref runningBatch, 0);
        }
    }

    public void Dispose()
    {
        foreach (ComputeWorker worker in computeCandidates) { worker.Stop(); }
    }
}
