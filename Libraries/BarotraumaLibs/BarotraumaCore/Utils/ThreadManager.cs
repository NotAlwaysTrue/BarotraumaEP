using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Barotrauma.Debugging;

namespace Barotrauma;

public sealed class ThreadManager : IDisposable
{
    [ThreadStatic] private static bool executingRuntimeParallelWork;
    [ThreadStatic] private static WorkScope? runningSimulationScope;
    public static bool IsClientSimulationThread => runningSimulationScope != null;
    public const string SimulationInvokeError = "Client simulation cannot synchronously invoke the main thread. Use TryPostToMainThread instead.";
    private static readonly object initializationGate = new();
    private static ThreadManager? current;
    public static ThreadManager? Current => Volatile.Read(ref current);
    public static ThreadManager Instance => Current ?? throw new InvalidOperationException("ThreadManager is not initialized.");

    private readonly object gate = new object();
    private readonly Queue<Action> mainQueue = new Queue<Action>();
    private readonly HashSet<WorkScope> scopes = new HashSet<WorkScope>();
    private readonly CoreWorkers? workers;
    private readonly ParallelPatchExecutor patches;
    private readonly Func<Action<int>, bool>? parallelWorkAllowed;
    private WorkScope? clientSimulation;
    private Action? restoreRenderAffinity;
    private bool stopping;
    private bool dispatchClosed;

    public Thread MainThread { get; } = Thread.CurrentThread;
    public WorkScope Process { get; }
    public string? StartupWarning { get; }

    private ThreadManager(string[] args, bool reserveClientCores, Func<Action<int>, bool>? parallelWorkAllowed)
    {
        this.parallelWorkAllowed = parallelWorkAllowed;
        var (cores, option) = PhysicalCore.Select(args, out string? warning);
        StartupWarning = warning;
        if (warning != null) { Console.Error.WriteLine($"Warning: {warning}"); }
        if (cores.Length > 0)
        {
            bool enableHyperthreading = (option is null or "-forceusephysiccore") &&
                args.Contains("-enablehyperthreading", StringComparer.OrdinalIgnoreCase);
            workers = new CoreWorkers(cores, option == null, reserveClientCores, enableHyperthreading);
        }
        patches = new ParallelPatchExecutor(workers);
        Process = CreateScope("Process");
    }

    public static ThreadManager Initialize() => Initialize(Array.Empty<string>());

    public static ThreadManager Initialize(string[] args) => Initialize(args, reserveClientCores: false);

    public static ThreadManager Initialize(string[] args, Func<Action<int>, bool> parallelWorkAllowed) =>
        Initialize(args, reserveClientCores: false, parallelWorkAllowed);

    public static ThreadManager InitializeClient(string[] args) => Initialize(args, reserveClientCores: true);

    public static ThreadManager InitializeClient(string[] args, Func<Action<int>, bool> parallelWorkAllowed) =>
        Initialize(args, reserveClientCores: true, parallelWorkAllowed);

    private static ThreadManager Initialize(string[] args, bool reserveClientCores, Func<Action<int>, bool>? parallelWorkAllowed = null)
    {
        lock (initializationGate)
        {
            if (Current != null)
            {
                throw new InvalidOperationException("ThreadManager is already initialized.");
            }
            var manager = new ThreadManager(args, reserveClientCores, parallelWorkAllowed);
            Volatile.Write(ref current, manager);
            return manager;
        }
    }

    public WorkScope CreateScope(string name) => CreateScope(name, MainThread);

    /// <summary>Allows the specified thread and the main thread to submit requests for this scope.</summary>
    public WorkScope CreateScope(string name, Thread requestThread)
    {
        ArgumentNullException.ThrowIfNull(requestThread);
        if (requestThread != MainThread) { EnsureMainThread(); }
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopping, this);
            var scope = new WorkScope(name, this, requestThread);
            scopes.Add(scope);
            return scope;
        }
    }

    public WorkScope StartScopedThread(string name, Action<CancellationToken> action, bool background = true)
    {
        EnsureMainThread();
        EnsureOutsideParallelWork();
        var scope = CreateScope(name);
        try
        {
            scope.StartThread(name, action, background);
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    /// <summary>Starts the fixed-rate simulation on the reserved client core. Dispose the scope on the main thread.</summary>
    public WorkScope StartClientSimulation(Action<ClientSimulationTick, CancellationToken> update, Action<Exception> onFailure)
    {
        EnsureMainThread();
        EnsureOutsideParallelWork();
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(onFailure);
        if (Volatile.Read(ref clientSimulation) != null)
        {
            throw new InvalidOperationException("The client simulation thread is already registered.");
        }

        var scope = CreateScope("Client simulation");
        try
        {
            restoreRenderAffinity = workers?.BindRenderThread();
            Volatile.Write(ref clientSimulation, scope);
            scope.StartSimulationThread(stopping =>
            {
                try
                {
                    ClientSimulationClock.Run(update, stopping);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    // Shutdown can cancel work dispatched by a simulation step.
                }
                catch (Exception error)
                {
                    if (!TryPostToMainThread(() => onFailure(error)))
                    {
                        DebugConsoleCore.Log($"Client simulation failed: {error}");
                    }
                }
            });
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    public WorkScope? GetSimulationWorkScope()
    {
        var scope = runningSimulationScope;
        if (scope != null && ReferenceEquals(scope, Volatile.Read(ref clientSimulation)))
        {
            return scope.Stopping.IsCancellationRequested ? null : scope;
        }
        return Thread.CurrentThread == MainThread && Volatile.Read(ref clientSimulation) == null &&
            !Process.Stopping.IsCancellationRequested &&
            Environment.ProcessorCount >= 2 ? Process : null;
    }

    public bool TryPostToMainThread(Action action)
    {
        lock (gate)
        {
            if (dispatchClosed)
            {
                return false;
            }
            mainQueue.Enqueue(action);
            return true;
        }
    }

    public void InvokeOnMainThread(Action action)
    {
        if (ParallelPatchExecutor.OnExecutor)
        {
            throw new InvalidOperationException("A parallel patch cannot wait for the main thread. Use TryPostToMainThread to queue work.");
        }
        if (Thread.CurrentThread == MainThread)
        {
            action();
            return;
        }

        if (!TryInvokeOnMainThread(action))
        {
            throw new ObjectDisposedException(nameof(ThreadManager));
        }
    }

    public bool TryInvokeOnMainThread(Action action)
    {
        // The main thread may be joining the parallel update that owns this callback.
        if (ParallelPatchExecutor.OnExecutor) { return false; }
        if (Thread.CurrentThread == MainThread)
        {
            lock (gate)
            {
                if (dispatchClosed) { return false; }
            }
            action();
            return true;
        }

        if (runningSimulationScope != null)
        {
            throw new InvalidOperationException(SimulationInvokeError);
        }

        // The main thread waits for every iteration before it can process its queue again.
        if (IsParallelWork)
        {
            throw new InvalidOperationException("Parallel work cannot synchronously invoke the main thread. Use TryPostToMainThread instead.");
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryPostToMainThread(() =>
        {
            try
            {
                action();
                completion.SetResult();
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        }))
        {
            return false;
        }
        completion.Task.GetAwaiter().GetResult();
        return true;
    }

    public void ProcessMainThreadTasks()
    {
        EnsureMainThread();
        while (true)
        {
            Action? action;
            lock (gate)
            {
                if (!mainQueue.TryDequeue(out action))
                {
                    return;
                }
            }
            try
            {
                action();
            }
            catch (Exception error)
            {
                DebugConsoleCore.Log($"Main-thread work failed: {error}");
            }
        }
    }

    public void Shutdown(Action? pumpServices = null)
    {
        EnsureMainThread();
        EnsureOutsideParallelWork();
        WorkScope[] activeScopes;
        lock (gate)
        {
            if (stopping)
            {
                return;
            }
            stopping = true;
            activeScopes = scopes.ToArray();
        }

        foreach (WorkScope scope in activeScopes)
        {
            scope.RequestStop();
        }
        foreach (WorkScope scope in activeScopes)
        {
            scope.FinishStop(pumpServices);
        }
        patches.Dispose();
        workers?.Dispose();

        while (true)
        {
            ProcessMainThreadTasks();
            lock (gate)
            {
                if (mainQueue.Count == 0)
                {
                    dispatchClosed = true;
                    scopes.Clear();
                    break;
                }
            }
        }
    }

    public void Dispose()
    {
        Shutdown();
        lock (gate)
        {
            if (dispatchClosed)
            {
                Interlocked.CompareExchange(ref current, null, this);
            }
        }
    }

    private void EnsureMainThread() => EnsureMainThread(MainThread);

    private static void EnsureMainThread(Thread mainThread)
    {
        if (Thread.CurrentThread != mainThread)
        {
            throw new InvalidOperationException("This operation belongs to the registered main thread.");
        }
    }

    private static bool IsParallelWork => CoreWorkers.IsComputeWorker || executingRuntimeParallelWork ||
        ParallelPatchExecutor.Caller != null || ParallelPatchExecutor.OnExecutor;

    private static void EnsureOutsideParallelWork()
    {
        if (IsParallelWork)
        {
            throw new InvalidOperationException("Parallel work cannot submit scheduler requests or wait for a scope to stop.");
        }
    }

    public static bool ShouldDispatchParallelPatch => ParallelPatchExecutor.Caller != null;

    // Also used by long-lived calculation threads that perform work outside RunParallel.
    public readonly ref struct ParallelUpdate
    {
        private readonly ParallelPatchExecutor? previous;

        internal ParallelUpdate(ParallelPatchExecutor? executor)
        {
            previous = ParallelPatchExecutor.Caller;
            ParallelPatchExecutor.Caller = ParallelPatchExecutor.OnExecutor ? null : executor;
        }

        public void Dispose() => ParallelPatchExecutor.Caller = previous;
    }

    public ParallelUpdate EnterParallelUpdate() => new(patches);

    public static void InvokeParallelPatch(Action<nint> callback, nint frame) =>
        ParallelPatchExecutor.Caller!.Invoke(callback, frame);

    private void RemoveScope(WorkScope scope)
    {
        lock (gate)
        {
            scopes.Remove(scope);
            if (ReferenceEquals(clientSimulation, scope))
            {
                try
                {
                    restoreRenderAffinity?.Invoke();
                }
                finally
                {
                    restoreRenderAffinity = null;
                    Volatile.Write(ref clientSimulation, null);
                }
            }
        }
    }

    public sealed class WorkScope : IDisposable
    {
        private readonly object gate = new object();
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly Dictionary<Task, Task> tasks = new();
        private readonly ThreadManager? manager;
        private Thread requestThread;
        private Task? stopCompletion;
        private int finalized;

        public string Name { get; }
        public CancellationToken Stopping { get; }

        // Standalone scheduler callers can own a scope without bootstrapping a game process.
        public WorkScope(string name) : this(name, null, Current?.MainThread ?? Thread.CurrentThread) { }

        internal WorkScope(string name, ThreadManager? manager, Thread requestThread)
        {
            Name = name;
            this.manager = manager;
            this.requestThread = requestThread;
            Stopping = stop.Token;
        }

        private void EnsureRequestThread()
        {
            var caller = Thread.CurrentThread;
            if (caller != requestThread && caller != (manager ?? Current)?.MainThread)
            {
                throw new InvalidOperationException("Scheduler requests must come from the main thread or the scope's designated thread.");
            }
            EnsureOutsideParallelWork();
        }

        public Thread StartThread(string name, Action<CancellationToken> action, bool background = true)
            => StartThread(name, action, background, simulation: false);

        internal void StartSimulationThread(Action<CancellationToken> action)
            => StartThread(Name, action, background: true, simulation: true);

        private Thread StartThread(string name, Action<CancellationToken> action, bool background, bool simulation)
        {
            EnsureRequestThread();
            ArgumentNullException.ThrowIfNull(action);
            ExecutionContext? context = ExecutionContext.Capture();
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(stopCompletion != null, this);
                var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var thread = new Thread(() =>
                {
                    Action? release = null;
                    try
                    {
                        try
                        {
                            if (simulation) { manager!.workers?.BindSimulationThread(); }
                            else { release = manager?.workers?.EnterDedicated(); }
                        }
                        catch (Exception error) { ready.SetException(error); return; }
                        ready.SetResult();
                        if (simulation) { runningSimulationScope = this; }
                        if (context == null) { action(Stopping); }
                        else { ExecutionContext.Run(context, _ => action(Stopping), null); }
                    }
                    catch (OperationCanceledException) when (Stopping.IsCancellationRequested)
                    {
                        // Cooperative cancellation ends this thread normally.
                    }
                    finally
                    {
                        if (simulation) { runningSimulationScope = null; }
                        try { release?.Invoke(); }
                        finally { exited.SetResult(); }
                    }
                })
                { Name = name, IsBackground = background };

                // Shutdown takes this same lock before collecting the work it must wait for.
                // Enter the caller's context only after publishing readiness. AsyncLocal
                // callbacks can synchronously call back into the requesting thread.
                if (simulation) { requestThread = thread; }
                thread.UnsafeStart();
                TrackLocked(exited.Task, exited.Task);
                ready.Task.GetAwaiter().GetResult();
                return thread;
            }
        }

        public Task RunBackground(string name, Func<CancellationToken, Task> action, CancellationToken cancellation = default)
            => Schedule(name, () => Task.Run(() => action(Stopping), cancellation));

        public Task RunBackgroundAction(string name, Action<CancellationToken> action)
            => Schedule(name, () => Task.Run(() => action(Stopping)));

        public Task<T> RunBackground<T>(string name, Func<CancellationToken, Task<T>> action)
            => Schedule(name, () => Task.Run(() => action(Stopping)));

        public Task<T> RunBackgroundValue<T>(string name, Func<CancellationToken, T> action)
            => Schedule(name, () => Task.Run(() => action(Stopping)));

        // Keeps an already thread-affine scheduler or asynchronous API on its original executor.
        public T Schedule<T>(string name, Func<T> start) where T : Task
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(stopCompletion != null, this);
                T task = start();
                TrackLocked(task, task);
                return task;
            }
        }

        public void Track(string name, Task task)
        {
            lock (gate)
            {
                if (stopCompletion == null && !tasks.ContainsKey(task))
                {
                    // External operations may depend on a native callback that its SDK
                    // drops at shutdown. Cancel the observation; the SDK owns the operation.
                    TrackLocked(task, task.WaitAsync(Stopping));
                }
            }
        }

        public void RunParallel(string name, int start, int end, Action<int> action)
        {
            // Harmony is a designated executor. A patch can reenter a parallel entry point
            // while its batch is waiting for the patch, so run those iterations inline.
            bool onPatchExecutor = ParallelPatchExecutor.OnExecutor;
            if (!onPatchExecutor)
            {
                EnsureRequestThread();
            }
            ArgumentNullException.ThrowIfNull(action);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Schedule(name, () => completion.Task);
            try
            {
                var owner = manager ?? Current;
                if (!onPatchExecutor && owner?.parallelWorkAllowed?.Invoke(action) == false)
                {
                    // Inline IL cannot be forwarded through the Harmony callback executor.
                    Stopping.ThrowIfCancellationRequested();
                    for (int i = start; i < end; i++)
                    {
                        Stopping.ThrowIfCancellationRequested();
                        action(i);
                    }
                    return;
                }

                var executor = owner?.patches;
                if (!onPatchExecutor && manager?.workers is null)
                {
                    var options = new ParallelOptions { CancellationToken = Stopping };
                    Parallel.For(start, end, options, index => ExecuteRuntimeIteration(index, executor));
                }
                else if (onPatchExecutor || !manager!.workers!.TryRun(start, end, action, Stopping, manager.patches))
                {
                    Stopping.ThrowIfCancellationRequested();
                    for (int i = start; i < end; i++)
                    {
                        Stopping.ThrowIfCancellationRequested();
                        ExecuteRuntimeIteration(i, executor);
                    }
                }
            }
            finally
            {
                // The caller receives loop exceptions directly. Shutdown only waits for the loop to exit.
                completion.SetResult();
            }

            void ExecuteRuntimeIteration(int index, ParallelPatchExecutor? executor)
            {
                using var update = new ParallelUpdate(executor);
                bool previous = executingRuntimeParallelWork;
                executingRuntimeParallelWork = true;
                try
                {
                    action(index);
                }
                finally
                {
                    executingRuntimeParallelWork = previous;
                }
            }
        }

        private void TrackLocked(Task original, Task completion)
        {
            if (tasks.TryGetValue(original, out Task? previous) && previous == completion)
            {
                return;
            }
            // Scheduling an externally observed task takes ownership of its actual lifetime.
            tasks[original] = completion;
            _ = completion.ContinueWith(completed =>
            {
                _ = completed.Exception;
                lock (gate)
                {
                    if (tasks.TryGetValue(original, out Task? registered) && registered == completed)
                    {
                        tasks.Remove(original);
                    }
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        public void RequestStop()
        {
            lock (gate)
            {
                stopCompletion ??= Task.WhenAll(tasks.Values.Append(stop.CancelAsync()));
            }
        }

        internal void FinishStop(Action? pumpServices)
        {
            Task completion;
            lock (gate)
            {
                completion = stopCompletion!;
            }

            while (!completion.IsCompleted)
            {
                if (manager != null && Thread.CurrentThread == manager.MainThread)
                {
                    manager.ProcessMainThreadTasks();
                    pumpServices?.Invoke();
                }
                ((IAsyncResult)completion).AsyncWaitHandle.WaitOne(10);
            }
            _ = completion.Exception;
            if (Interlocked.Exchange(ref finalized, 1) == 0)
            {
                stop.Dispose();
                manager?.RemoveScope(this);
            }
        }

        public void Dispose()
        {
            EnsureOutsideParallelWork();
            if (manager != null && ReferenceEquals(Volatile.Read(ref manager.clientSimulation), this))
            {
                manager.EnsureMainThread();
            }
            RequestStop();
            FinishStop(null);
        }
    }
}
