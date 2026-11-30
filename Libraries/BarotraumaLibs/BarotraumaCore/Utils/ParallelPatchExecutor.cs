using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Barotrauma;

// Owned by ThreadManager. A callback borrows its caller's argument frame until Invoke returns.
internal sealed class ParallelPatchExecutor : IDisposable
{
    [ThreadStatic] internal static ParallelPatchExecutor? Caller;
    [ThreadStatic] internal static bool OnExecutor;

    private readonly CoreWorkers? workers;
    private readonly BlockingCollection<Request> requests = new();
    private readonly object gate = new();
    private Thread? thread;
    private bool closed;

    internal ParallelPatchExecutor(CoreWorkers? workers) => this.workers = workers;

    private sealed class Request(Action<nint> callback, nint frame)
    {
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ExecutionContext? context = ExecutionContext.Capture();

        internal void Run(ExecutionContext clean)
        {
            try
            {
                ExecutionContext.Run(context ?? clean, static state => ((Request)state!).Call(), this);
                Done.SetResult();
            }
            catch (Exception e) { Done.SetException(e); }
        }

        private void Call() => callback(frame);
    }

    internal void Invoke(Action<nint> callback, nint frame)
    {
        var request = new Request(callback, frame);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            thread ??= Start();
            requests.Add(request);
        }

        // Even Thread.Interrupt must not let the caller unwind while the executor owns its frame.
        bool interrupted = false;
        while (!request.Done.Task.IsCompleted)
        {
            try { request.Done.Task.GetAwaiter().GetResult(); }
            catch (ThreadInterruptedException) { interrupted = true; }
        }
        request.Done.Task.GetAwaiter().GetResult();
        if (interrupted) { throw new ThreadInterruptedException(); }
    }

    private Thread Start()
    {
        var worker = new Thread(() =>
        {
            Action? release;
            try { release = workers?.EnterDedicated(); }
            catch (Exception error)
            {
                foreach (var request in requests.GetConsumingEnumerable()) { request.Done.SetException(error); }
                return;
            }
            try
            {
                OnExecutor = true;
                var clean = ExecutionContext.Capture()!;
                foreach (var request in requests.GetConsumingEnumerable()) { request.Run(clean); }
            }
            finally { release?.Invoke(); }
        }) { Name = "EP Harmony patches", IsBackground = true };
        worker.UnsafeStart();
        return worker;
    }

    public void Dispose()
    {
        lock (gate)
        {
            closed = true;
            requests.CompleteAdding();
        }
        thread?.Join();
        requests.Dispose();
    }
}
