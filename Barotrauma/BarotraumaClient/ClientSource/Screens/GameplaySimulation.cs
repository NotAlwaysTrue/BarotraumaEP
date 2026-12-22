using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using Microsoft.Xna.Framework.Input;

namespace Barotrauma;

internal sealed class GameplaySimulation : IDisposable
{
    private const int BetweenSteps = 0;
    private const int RunningStep = 1;
    private const int Stopping = 2;
    private const int AtHandoff = 3;
    private const int AwaitingExclusive = 4;
    private const int Presenting = 5;
    [ThreadStatic] private static GameplaySimulation currentStep;
    internal static GameplaySimulation CurrentStep => currentStep;
    internal static MessageBoxInput.InputState CurrentMessageBoxInput => currentStep?.messageBoxInput ?? default;
    private MessageBoxInput.InputState messageBoxInput;
    private Action pendingExclusive;
    private ClientSimulationTick suspendedTick;
    private bool pauseAfterStep;
    private long tickStart;
    private readonly StepTrace trace = StepTrace.Create();
    internal StepTrace Trace => trace;
    private long exclusiveRequested;
    private readonly object stepGate = new();
    private bool stopRequested, abandonStep;
    private bool stepWaitingForDraw;
    private int stateBeforePresentation;
    private sealed class WorldReplacedException : Exception { }

    [SimulationThread]
    internal void ProcessSimulationSpawns(EntitySpawner spawner)
    {
        while (!spawner.ProcessSpawnPhase(onMainThread: false))
        {
            RunExclusive(() => spawner.ProcessSpawnPhase(onMainThread: true));
        }
    }

    private bool isComponentUpdate;
    internal bool IsGuiQuery { get; private set; }

    internal T RunExclusive<T>(Func<T> construct)
    {
        T result = default;
        RunExclusive(() => { result = construct(); });
        return result;
    }

    internal void RunExclusive(Action construct, bool componentUpdate = false, bool guiQuery = false)
    {
        lock (stepGate)
        {
            isComponentUpdate = componentUpdate;
            IsGuiQuery = guiQuery;
            pendingExclusive = construct;
            exclusiveRequested = System.Diagnostics.Stopwatch.GetTimestamp();
            Volatile.Write(ref state, AwaitingExclusive);
            Monitor.PulseAll(stepGate);
            while (state == AwaitingExclusive) { Monitor.Wait(stepGate); }
            pendingExclusive = null;
            if (abandonStep) { throw new WorldReplacedException(); }
            messageBoxInput = MessageBoxInput.ReadLatest();
        }
    }

    internal bool NeedsExclusiveAccess => Volatile.Read(ref state) == AwaitingExclusive;
    internal bool BetweenSimulationSteps => Volatile.Read(ref state) == BetweenSteps;
    internal bool IsRunningStep => Volatile.Read(ref state) == RunningStep;

    internal bool HasFollowupRequest(long deadline)
    {
        // Give the released worker a chance to publish its dependent request.
        // Never sleep for an OS timer tick on the rendering thread.
        long idleDeadline = Math.Min(deadline, Stopwatch.GetTimestamp() + Stopwatch.Frequency / 5000);
        var wait = new SpinWait();
        while (Stopwatch.GetTimestamp() < idleDeadline)
        {
            switch (Volatile.Read(ref state))
            {
                case AwaitingExclusive: return true;
                case RunningStep: wait.SpinOnce(sleep1Threshold: -1); break;
                default: return false;
            }
        }
        return false;
    }

    internal void ProcessExclusiveWork()
    {
        if (Volatile.Read(ref state) != AwaitingExclusive) { return; }
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        GameMain.PerformanceCounter?.AddElapsedTicks(IsGuiQuery ? "GUI:QueryWait" : isComponentUpdate ? "GUI:ItemUpdateWait" : "GUI:SpawnWait", start - exclusiveRequested);
        try { pendingExclusive(); }
        finally { GameMain.PerformanceCounter?.AddElapsedTicks(IsGuiQuery ? "GUI:QueryExclusive" : isComponentUpdate ? "GUI:ItemUpdateExclusive" : "GUI:SpawnExclusive", System.Diagnostics.Stopwatch.GetTimestamp() - start); }
    }

    internal void ResumeExclusiveStep(bool abandon = false)
    {
        lock (stepGate)
        {
            abandonStep = abandon;
            Volatile.Write(ref state, RunningStep);
            Monitor.PulseAll(stepGate);
        }
    }

    private sealed record InputSample(PlayerInput.PlatformSample Value);
    private readonly record struct InputEvent(PlayerInput.PlatformSample Sample, Action Command, bool Handoff = false, Action Discard = null);

    private readonly GameScreen screen;
    private readonly ThreadManager.WorkScope scope;
    private readonly PlayerInput.PlatformSample initialInput;
    private readonly ConcurrentQueue<InputEvent> inputEvents = new();
    private InputSample latestInput;
    private bool handoffRequested;
    private int state;
    private int completedSteps;

    internal GameplaySimulation(GameScreen screen, PlayerInput.PlatformSample initialInput, Action<Exception> onFailure)
    {
        this.screen = screen;
        this.initialInput = initialInput;
        latestInput = new InputSample(initialInput);
        scope = ThreadManager.Instance.StartClientSimulation(Step, onFailure);
    }

    internal void SupplyInput(PlayerInput.PlatformSample sample)
    {
        PlayerInput.PlatformSample previous = latestInput.Value;
        if (sample == previous) { return; }
        if (sample.Active != previous.Active || sample.Keyboard != previous.Keyboard ||
            HasMouseEdge(sample.Mouse, previous.Mouse))
        {
            inputEvents.Enqueue(new InputEvent(sample, null));
        }
        Volatile.Write(ref latestInput, new InputSample(sample));
    }

    internal void PostCommand(Action command, Action discard = null) =>
        inputEvents.Enqueue(new InputEvent(default, command, Discard: discard));

    internal bool TryPauseAtHandoff()
    {
        if (!handoffRequested)
        {
            handoffRequested = true;
            inputEvents.Enqueue(new InputEvent(Volatile.Read(ref latestInput).Value, null, Handoff: true));
        }
        return Volatile.Read(ref state) == AtHandoff;
    }

    internal void ResumeAfterHandoff()
    {
        handoffRequested = false;
        Volatile.Write(ref state, BetweenSteps);
    }

    // A draw is read immediately or left on the display. It must not enqueue a
    // marker behind input edges and wait for another simulation tick to service it.
    internal bool TryBeginPresentation(bool required = false)
    {
        lock (stepGate)
        {
            if (required)
            {
                // The worker may be synchronously dispatching an ordinary main-thread
                // task as well as a world handoff. Let the client service both queues.
                if (state == RunningStep && !stopRequested) { Monitor.Wait(stepGate, 1); }
                if (stopRequested || state is not (BetweenSteps or AtHandoff)) { return false; }
            }
            else if (state != BetweenSteps || stopRequested || handoffRequested || stepWaitingForDraw) { return false; }
            stateBeforePresentation = state;
            Volatile.Write(ref state, Presenting);
            return true;
        }
    }

    internal void EndPresentation(bool resume)
    {
        lock (stepGate)
        {
            if (!resume) { stopRequested = true; }
            Volatile.Write(ref state, resume ? stateBeforePresentation : Stopping);
            Monitor.PulseAll(stepGate);
        }
    }

    internal void WaitForPresentationOpportunity()
    {
        lock (stepGate)
        {
            // A simulation step can need a main-thread callback before it ends.
            if (state == RunningStep) { Monitor.Wait(stepGate, 1); }
        }
    }

    private static bool HasMouseEdge(MouseState current, MouseState previous) =>
        current.LeftButton != previous.LeftButton ||
        current.RightButton != previous.RightButton ||
        current.MiddleButton != previous.MiddleButton ||
        current.XButton1 != previous.XButton1 ||
        current.XButton2 != previous.XButton2 ||
        current.ScrollWheelValue != previous.ScrollWheelValue ||
        current.HorizontalScrollWheelValue != previous.HorizontalScrollWheelValue;

    [SimulationThread]
    private void Step(ClientSimulationTick tick, CancellationToken stopping)
    {
        long attempt = Stopwatch.GetTimestamp();
        lock (stepGate)
        {
            while (state == Presenting && !stopRequested)
            {
                stepWaitingForDraw = true;
                Monitor.Wait(stepGate);
            }
            stepWaitingForDraw = false;
            if (stopRequested || state != BetweenSteps) { return; }
            Volatile.Write(ref state, RunningStep);
        }
        long acquired = Stopwatch.GetTimestamp();
        trace?.Begin(tick.Number, tick.Deadline, attempt, acquired, tick.DiscardedClockTicks);
        currentStep = this;
        try
        {
            messageBoxInput = MessageBoxInput.ReadLatest();
            if (tick.Number == 1) { PlayerInput.InitializeSimulationInput(initialInput); }
            tickStart = System.Diagnostics.Stopwatch.GetTimestamp();
            suspendedTick = tick;
            pauseAfterStep = ApplyInputEvents();
            Timing.TotalTime += Timing.Step;
            Timing.TotalTimeUnpaused += Timing.Step;
            // A spawn handoff suspends this stack at the queue head. Returning from
            // Update also runs Harmony postfixes, so return only after the full step.
            screen.Update(Timing.Step);
            FinishStep();
            long end = Stopwatch.GetTimestamp();
            trace?.Complete(end);
            var counter = GameMain.PerformanceCounter;
            counter?.AddElapsedTicks("Simulation:CompleteStep", end - tickStart);
            counter?.AddElapsedTicks("Simulation:StartDelay", attempt - tick.Deadline);
            counter?.AddElapsedTicks("Simulation:WorldWait", acquired - attempt);
        }
        catch (WorldReplacedException) when (abandonStep) { }
        finally
        {
            trace?.Cancel();
            currentStep = null;
            lock (stepGate)
            {
                Volatile.Write(ref state, stopRequested ? Stopping : pauseAfterStep ? AtHandoff : BetweenSteps);
                Monitor.PulseAll(stepGate);
            }
        }
    }

    private void FinishStep()
    {
        var phase = trace == null ? default : StepTrace.Phase.Start();
        CoroutineManager.UpdateSimulationThread((float)Timing.Step);
        if (trace != null) { trace.Pending.Stages.Coroutines = phase.Elapsed(); }
        screen.RefreshGameplayProjection();
        screen.CapturePresentation(suspendedTick);
        Interlocked.Increment(ref completedSteps);
    }

    [SimulationThread]
    private bool ApplyInputEvents()
    {
        // Read the newest sample first. The producer queues a button or key
        // transition before publishing the sample as the newest state.
        PlayerInput.PlatformSample sample = Volatile.Read(ref latestInput).Value;
        bool appliedEdge = false;
        bool pauseAtHandoff = false;
        while (inputEvents.TryPeek(out InputEvent next))
        {
            if (next.Command == null && !next.Handoff && appliedEdge) { break; }
            inputEvents.TryDequeue(out next);
            if (next.Handoff)
            {
                sample = next.Sample;
                pauseAtHandoff = true;
                break;
            }
            if (next.Command is { } command)
            {
                command();
            }
            else
            {
                PlayerInput.ApplyPlatformSample(Timing.Step, next.Sample);
                appliedEdge = true;
            }
        }
        if (!appliedEdge) { PlayerInput.ApplyPlatformSample(Timing.Step, sample); }
        return pauseAtHandoff;
    }

    internal int TakeCompletedSteps() => Interlocked.Exchange(ref completedSteps, 0);

    public void Dispose() => Stop(flushCommands: true);

    internal void Stop(bool flushCommands)
    {
        // A stop can arrive before the worker reaches its first special queue
        // entry. Service each requested handoff until the current step has ended.
        Exception failure = null;
        while (true)
        {
            lock (stepGate)
            {
                stopRequested = true;
                while (state == RunningStep) { Monitor.Wait(stepGate); }
                if (state != AwaitingExclusive) { break; }
            }
            var world = GameMain.WorldStamp.Capture();
            try
            {
                if (flushCommands)
                {
                    ProcessExclusiveWork();
                    MessageBoxInput.Publish();
                }
            }
            catch (Exception error) { failure = error; }
            finally { ResumeExclusiveStep(abandon: !flushCommands || failure != null || !world.IsCurrent); }
        }
        scope.Dispose();
        trace?.Dispose();
        MessageBoxInput.Clear();
        while (inputEvents.TryDequeue(out InputEvent next))
        {
            if (next.Discard != null) { next.Discard(); }
            else if (flushCommands) { next.Command?.Invoke(); }
        }
        if (failure != null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw(); }
    }
}
