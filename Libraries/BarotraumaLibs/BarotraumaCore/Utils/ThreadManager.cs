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
    [ThreadStatic] private static bool serialFallback;
    private static readonly object initializationGate = new();
    private static ThreadManager? current;
    public static ThreadManager? Current => Volatile.Read(ref current);
    public static ThreadManager Instance => Current ?? throw new InvalidOperationException("ThreadManager is not initialized.");

    private readonly object gate = new object();
    private readonly Queue<Action> mainQueue = new Queue<Action>();
    private readonly HashSet<WorkScope> scopes = new HashSet<WorkScope>();
    private readonly CoreWorkers? workers;
    private Action? restoreMainAffinity;
    private readonly Func<Action<int>, bool>? parallelWorkAllowed;
    private readonly ParallelPatchExecutor patches;
    private bool stopping;
    private bool dispatchClosed;

    public Thread MainThread { get; } = Thread.CurrentThread;
    public WorkScope Process { get; }
    public string? StartupWarning { get; }

    private ThreadManager(string[] args, Func<Action<int>, bool>? parallelWorkAllowed)
    {
        this.parallelWorkAllowed = parallelWorkAllowed;
        var (cores, automatic) = PhysicalCore.Select(args, out string? warning);
        if (cores.Length > 0) { workers = new CoreWorkers(cores, automatic); }
        patches = new ParallelPatchExecutor(workers);
        Process = CreateScope("Process");

        // Bind only the game loop. Keep all selected cores available to the worker scheduler.
        if (cores.Length > 0)
        {
            try { restoreMainAffinity = PhysicalCore.BindMainThread(cores, automatic); }
            catch (Exception error) when (PhysicalCore.IsAffinityError(error))
            {
                warning = $"Could not set main thread CPU affinity. Keeping the existing affinity. {error.Message}";
            }
        }
        StartupWarning = warning;
        if (warning != null) { Console.Error.WriteLine($"Warning: {warning}"); }
    }

    public static ThreadManager Initialize() => Initialize(Array.Empty<string>());

    public static ThreadManager Initialize(string[] args) => Initialize(args, null);

    public static ThreadManager Initialize(string[] args, Func<Action<int>, bool>? parallelWorkAllowed)
    {
        lock (initializationGate)
        {
            if (Current != null)
            {
                throw new InvalidOperationException("ThreadManager is already initialized.");
            }
            var manager = new ThreadManager(args, parallelWorkAllowed);
            Volatile.Write(ref current, manager);
            return manager;
        }
    }

    public WorkScope CreateScope(string name)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopping, this);
            var scope = new WorkScope(name, this);
            scopes.Add(scope);
            return scope;
        }
    }

    public WorkScope StartScopedThread(string name, Action<CancellationToken> action, bool background = true)
    {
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

        var restore = restoreMainAffinity;
        restoreMainAffinity = null;
        try { restore?.Invoke(); }
        catch (Exception error) when (PhysicalCore.IsAffinityError(error))
        {
            Console.Error.WriteLine($"Could not restore main thread CPU affinity. {error.Message}");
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

    internal readonly ref struct ParallelUpdate
    {
        private readonly ParallelPatchExecutor? previous;

        internal ParallelUpdate(ParallelPatchExecutor? executor)
        {
            previous = ParallelPatchExecutor.Caller;
            ParallelPatchExecutor.Caller = ParallelPatchExecutor.OnExecutor ? null : executor;
        }

        public void Dispose() => ParallelPatchExecutor.Caller = previous;
    }

    public static void InvokeParallelPatch(Action<nint> callback, nint frame) =>
        ParallelPatchExecutor.Caller!.Invoke(callback, frame);

    private void RemoveScope(WorkScope scope)
    {
        lock (gate)
        {
            scopes.Remove(scope);
        }
    }

    public sealed class WorkScope : IDisposable
    {
        private readonly object gate = new object();
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly Dictionary<Task, Task> tasks = new();
        private readonly ThreadManager? manager;
        private Task? stopCompletion;
        private int finalized;

        public string Name { get; }
        public CancellationToken Stopping { get; }

        // Standalone scheduler callers can own a scope without bootstrapping a game process.
        public WorkScope(string name) : this(name, null) { }

        internal WorkScope(string name, ThreadManager? manager)
        {
            Name = name;
            this.manager = manager;
            Stopping = stop.Token;
        }

        public Thread StartThread(string name, Action<CancellationToken> action, bool background = true)
        {
            EnsureOutsideParallelWork();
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
                        try { release = manager?.workers?.EnterDedicated(); }
                        catch (Exception error) { ready.SetException(error); return; }
                        ready.SetResult();
                        if (context == null) { action(Stopping); }
                        else { ExecutionContext.Run(context, _ => action(Stopping), null); }
                    }
                    catch (OperationCanceledException) when (Stopping.IsCancellationRequested)
                    {
                        // Cooperative cancellation ends this thread normally.
                    }
                    finally
                    {
                        try { release?.Invoke(); }
                        finally { exited.SetResult(); }
                    }
                }) { Name = name, IsBackground = background };

                // Shutdown takes this same lock before collecting the work it must wait for.
                // Enter the caller's context only after publishing readiness. AsyncLocal
                // callbacks can synchronously call back into the requesting thread.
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
                EnsureOutsideParallelWork();
            }
            ArgumentNullException.ThrowIfNull(action);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Schedule(name, () => completion.Task);
            try
            {
                var owner = manager ?? Current;
                if (!onPatchExecutor && (serialFallback || owner?.parallelWorkAllowed?.Invoke(action) == false))
                {
                    // A callback kept on the caller can itself enter RunParallel.
                    // Its iteration may be the reason this chain requires the caller.
                    bool previous = serialFallback;
                    serialFallback = true;
                    try
                    {
                        Stopping.ThrowIfCancellationRequested();
                        for (int i = start; i < end; i++)
                        {
                            Stopping.ThrowIfCancellationRequested();
                            action(i);
                        }
                    }
                    finally
                    {
                        serialFallback = previous;
                    }
                    return;
                }

                var executor = owner?.patches;
                // Legacy callers (notably background texture loading) can still use the CLR
                // pool. Only the main thread may borrow the dedicated lanes.
                if (!onPatchExecutor && (manager?.workers is null || Thread.CurrentThread != manager.MainThread))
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
            RequestStop();
            FinishStop(null);
        }
    }
}
