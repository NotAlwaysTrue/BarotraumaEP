using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace Barotrauma;

// A callback borrows its caller's argument frame until Invoke returns.
internal sealed partial class ParallelPatchExecutor : IDisposable
{
    [ThreadStatic] internal static ParallelPatchExecutor? Caller;
    [ThreadStatic] internal static bool OnExecutor;
    [ThreadStatic] private static Request? spareRequest;

    private readonly CoreWorkers? workers;
    private readonly Queue<Request> requests = new();
    private bool hasPending;
    private bool waiting;
    private readonly object gate = new();
    private readonly Thread thread;
    private bool closed;

    internal ParallelPatchExecutor(CoreWorkers? workers)
    {
        this.workers = workers;
        thread = new Thread(Run)
        {
            Name = "EP Harmony patches",
            IsBackground = true
        };
        thread.UnsafeStart();
    }

    // Implemented in ParallelPatchExecutor.Diagnostics.cs (DEBUG or EPPROBE builds only).
    // Without an implementation the compiler removes the calls.
    partial void InvokeStarting();
    partial void InvokeFinished();
    partial void RequestStarting();
    partial void RequestFinished();

    private sealed class Request
    {
        private const int Pending = 0;
        private const int Waiting = 1;
        private const int Completed = 2;
        private readonly SemaphoreSlim wake = new(0, 1);
        private int state;
        private Action<nint>? callback;
        private nint frame;
        private ExecutionContext? context;
        private ExceptionDispatchInfo? failure;

        internal void Prepare(Action<nint> action, nint arguments)
        {
            callback = action;
            frame = arguments;
            context = ExecutionContext.Capture();
        }

        internal void Run(ExecutionContext clean)
        {
            Exception? error = null;
            try
            {
                ExecutionContext.Run(context ?? clean, static state => ((Request)state!).Call(), this);
            }
            catch (Exception exception) { error = exception; }
            Complete(error);
        }

        private void Call() => callback!(frame);

        internal void Complete(Exception? error)
        {
            failure = error == null ? null : ExceptionDispatchInfo.Capture(error);
            if (Interlocked.Exchange(ref state, Completed) == Waiting) { wake.Release(); }
        }

        internal void Wait()
        {
            // Most patches return before the caller needs to park. The state transition
            // determines whether the executor needs to wake it.
            var spin = new SpinWait();
            while (Volatile.Read(ref state) == Pending && !spin.NextSpinWillYield) { spin.SpinOnce(); }
            bool interrupted = false;
            if (Interlocked.CompareExchange(ref state, Waiting, Pending) != Completed)
            {
                while (true)
                {
                    try
                    {
                        wake.Wait();
                        break;
                    }
                    catch (ThreadInterruptedException) { interrupted = true; }
                }
            }
            failure?.Throw();
            if (interrupted) { throw new ThreadInterruptedException(); }
        }

        internal void Reset()
        {
            callback = null;
            frame = 0;
            context = null;
            failure = null;
            state = Pending;
        }
    }

    internal void Invoke(Action<nint> callback, nint frame)
    {
        // A synchronous caller needs at most one outstanding request. Clear the spare
        // until the executor has released the caller's frame.
        InvokeStarting();
        Request request = spareRequest ?? new Request();
        spareRequest = null;
        request.Prepare(callback, frame);
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                requests.Enqueue(request);
                Volatile.Write(ref hasPending, true);
                if (waiting) { Monitor.Pulse(gate); }
            }
            request.Wait();
        }
        finally
        {
            request.Reset();
            spareRequest = request;
            InvokeFinished();
        }
    }

    private Request? Take()
    {
        var spin = new SpinWait();
        while (!Volatile.Read(ref hasPending) && !Volatile.Read(ref closed) && spin.Count < 18)
        {
            spin.SpinOnce(sleep1Threshold: -1);
        }
        lock (gate)
        {
            while (requests.Count == 0 && !closed)
            {
                waiting = true;
                try { Monitor.Wait(gate); }
                finally { waiting = false; }
            }
            if (requests.Count == 0) { return null; }
            Request next = requests.Dequeue();
            if (requests.Count == 0) { Volatile.Write(ref hasPending, false); }
            return next;
        }
    }

    private void Run()
    {
        if (Take() is not { } first) { return; }
        // Set affinity on the executor itself so it does not retain its creator's mask.
        try { workers?.BindPatchExecutor(); }
        catch (Exception error)
        {
            first.Complete(error);
            while (Take() is { } request) { request.Complete(error); }
            return;
        }

        OnExecutor = true;
        var clean = ExecutionContext.Capture()!;
        RequestStarting();
        first.Run(clean);
        RequestFinished();
        while (Take() is { } request)
        {
            RequestStarting();
            request.Run(clean);
            RequestFinished();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            Volatile.Write(ref closed, true);
            Monitor.Pulse(gate);
        }
        thread.Join();
    }
}
