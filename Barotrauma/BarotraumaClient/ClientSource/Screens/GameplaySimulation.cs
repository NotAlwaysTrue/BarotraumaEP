using System;
using System.Collections.Concurrent;
using System.Threading;
using Microsoft.Xna.Framework.Input;

namespace Barotrauma;

internal sealed class GameplaySimulation : IDisposable
{
    private const int BetweenSteps = 0;
    private const int RunningStep = 1;
    private const int Stopping = 2;
    private const int AtHandoff = 3;

    private sealed record InputSample(PlayerInput.PlatformSample Value);
    private readonly record struct InputEvent(PlayerInput.PlatformSample Sample, Action Command, bool Handoff = false, Action Discard = null);

    private readonly GameScreen screen;
    private readonly ThreadManager.WorkScope scope;
    private readonly PlayerInput.PlatformSample initialInput;
    private readonly ConcurrentQueue<InputEvent> inputEvents = new();
    private readonly ManualResetEventSlim stepFinished = new();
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

    private static bool HasMouseEdge(MouseState current, MouseState previous) =>
        current.LeftButton != previous.LeftButton ||
        current.RightButton != previous.RightButton ||
        current.MiddleButton != previous.MiddleButton ||
        current.XButton1 != previous.XButton1 ||
        current.XButton2 != previous.XButton2 ||
        current.ScrollWheelValue != previous.ScrollWheelValue ||
        current.HorizontalScrollWheelValue != previous.HorizontalScrollWheelValue;

    private void Step(ClientSimulationTick tick, CancellationToken stopping)
    {
        if (Interlocked.CompareExchange(ref state, RunningStep, BetweenSteps) != BetweenSteps) { return; }
        bool pauseAtHandoff = false;
        try
        {
            if (tick.Number == 1)
            {
                PlayerInput.InitializeSimulationInput(initialInput);
            }
            pauseAtHandoff = ApplyInputEvents();
            Timing.TotalTime += Timing.Step;
            Timing.TotalTimeUnpaused += Timing.Step;
            screen.Update(Timing.Step);
            CoroutineManager.UpdateSimulationThread((float)Timing.Step);
            screen.RefreshGameplayProjection();
            screen.CapturePresentation(tick);
            Interlocked.Increment(ref completedSteps);
        }
        finally
        {
            if (Interlocked.CompareExchange(ref state, pauseAtHandoff ? AtHandoff : BetweenSteps, RunningStep) == Stopping)
            {
                stepFinished.Set();
            }
        }
    }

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
        // Finish the current step before its work scope can cancel outstanding batches.
        if (Interlocked.Exchange(ref state, Stopping) == RunningStep) { stepFinished.Wait(); }
        scope.Dispose();
        stepFinished.Dispose();
        while (inputEvents.TryDequeue(out InputEvent next))
        {
            if (next.Discard != null) { next.Discard(); }
            else if (flushCommands) { next.Command?.Invoke(); }
        }
    }
}
