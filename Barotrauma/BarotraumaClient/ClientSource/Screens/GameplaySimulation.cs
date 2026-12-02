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

    private sealed record InputSample(PlayerInput.PlatformSample Value);
    private readonly record struct InputEvent(PlayerInput.PlatformSample Sample, Action Command);

    private readonly GameScreen screen;
    private readonly ThreadManager.WorkScope scope;
    private readonly PlayerInput.PlatformSample initialInput;
    private readonly ConcurrentQueue<InputEvent> inputEvents = new();
    private readonly ManualResetEventSlim stepFinished = new();
    private InputSample latestInput;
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

    internal void PostCommand(Action command) => inputEvents.Enqueue(new InputEvent(default, command));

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
        try
        {
            if (tick.Number == 1)
            {
                PlayerInput.InitializeSimulationInput(initialInput);
            }
            ApplyInputEvents();
            Timing.TotalTime += Timing.Step;
            Timing.TotalTimeUnpaused += Timing.Step;
            screen.Update(Timing.Step);
            CoroutineManager.UpdateWorld((float)Timing.Step);
            screen.RefreshGameplayProjection();
            screen.CapturePresentation(tick);
            Interlocked.Increment(ref completedSteps);
        }
        finally
        {
            if (Interlocked.CompareExchange(ref state, BetweenSteps, RunningStep) == Stopping)
            {
                stepFinished.Set();
            }
        }
    }

    private void ApplyInputEvents()
    {
        // Read the newest sample first. The producer queues a button or key
        // transition before publishing the sample as the newest state.
        PlayerInput.PlatformSample sample = Volatile.Read(ref latestInput).Value;
        bool appliedEdge = false;
        while (inputEvents.TryPeek(out InputEvent next))
        {
            if (next.Command == null && appliedEdge) { break; }
            inputEvents.TryDequeue(out next);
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
    }

    internal int TakeCompletedSteps() => Interlocked.Exchange(ref completedSteps, 0);

    public void Dispose()
    {
        // Closing a WorkScope cancels its batches. First let an in-flight step
        // finish so that ownership can be transferred without a partial update.
        if (Interlocked.Exchange(ref state, Stopping) == RunningStep)
        {
            stepFinished.Wait();
        }
        scope.Dispose();
        stepFinished.Dispose();
        while (inputEvents.TryDequeue(out InputEvent next)) { next.Command?.Invoke(); }
    }
}
