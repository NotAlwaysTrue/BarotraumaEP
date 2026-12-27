using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace Barotrauma;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class SimulationThreadAttribute : Attribute { }

[AttributeUsage(AttributeTargets.Method)]
internal sealed class SnapshotDrawAttribute : Attribute { }

[AttributeUsage(AttributeTargets.Method)]
internal sealed class DispatchesPresentationValuesAttribute : Attribute { }

[AttributeUsage(AttributeTargets.Method)]
internal sealed class GuiReceiverUpdateAttribute : Attribute
{
    public GuiReceiverUpdateAttribute(string canLimitToReceiver) { }
}

// Publish multi-field values in one operation so a worker never reads a torn value.
internal sealed record GuiPublishedValue<T>(T Value) where T : struct;

internal static class GuiThreadOwnership
{
    private static readonly ConcurrentDictionary<string, long> lastWarning = new();

    // The client build puts this test before the body of a public GUI operation.
    // Main-thread calls never allocate a command or look up a method.
    internal static bool OnSimulationThread => ThreadManager.IsClientSimulationThread;
    internal static bool RequiresReadHandoff(object receiver) =>
        OnSimulationThread && pending?.MayAffect(receiver) == true;

    [ThreadStatic] private static CommandBatch pending;

    private sealed class CommandBatch
    {
        internal readonly GameMain.WorldStamp World = GameMain.WorldStamp.Capture();
        private List<Action> commands = new();
        private HashSet<object> affectedReceivers;
        private Plugins.OptimizationState scopedUpdates;
        private bool mayAffectAnyReceiver;
        private bool complete;

        internal bool Append(Action command, object affectedReceiver)
        {
            lock (this)
            {
                if (commands == null) { return false; }
                commands.Add(command);
                if (affectedReceiver == null)
                {
                    mayAffectAnyReceiver = true;
                }
                else if (!mayAffectAnyReceiver)
                {
                    affectedReceivers ??= new(ReferenceEqualityComparer.Instance);
                    affectedReceivers.Add(affectedReceiver);
                    if (affectedReceiver is GUIButton or GUITextBlock)
                    {
                        scopedUpdates ??= Plugins.ModCompability.Optimizations;
                        var scope = affectedReceiver is GUIButton
                            ? Plugins.Optimization.ButtonEnabled
                            : Plugins.Optimization.TextLayout;
                        if ((scopedUpdates.Blocked & scope) != 0)
                        {
                            mayAffectAnyReceiver = true;
                        }
                        else if (affectedReceiver is GUIButton button)
                        {
                            button.TrackEnabledChildren(affectedReceivers);
                        }
                    }
                }
                return true;
            }
        }

        internal bool MayAffect(object receiver)
        {
            lock (this)
            {
                // A hook can change the effects of a setter between enqueue and delivery.
                return !complete && (mayAffectAnyReceiver || affectedReceivers?.Contains(receiver) == true ||
                    (scopedUpdates != null && !ReferenceEquals(scopedUpdates, Plugins.ModCompability.Optimizations)));
            }
        }

        internal void Discard()
        {
            lock (this)
            {
                commands = null;
                affectedReceivers = null;
                scopedUpdates = null;
                complete = true;
            }
        }

        internal void Apply()
        {
            List<Action> batch;
            lock (this)
            {
                batch = commands;
                commands = null;
            }
            if (batch == null) { return; }
            try
            {
                foreach (Action command in batch)
                {
                    if (!World.IsCurrent) { break; }
                    command();
                }
            }
            finally
            {
                Discard();
            }
        }
    }

    internal static void Post(Action command, object affectedReceiver = null)
    {
        if (!OnSimulationThread) { command(); return; }
        if (pending != null && pending.World.IsCurrent && pending.Append(command, affectedReceiver)) { return; }
        var batch = new CommandBatch();
        batch.Append(command, affectedReceiver);
        pending = batch;
        if (!GameMain.TryPostGuiWorldWork(batch.Apply, batch.Discard)) { batch.Discard(); }
    }

    internal static T Read<T>(Func<T> read)
    {
        if (!OnSimulationThread) { return read(); }
        var simulation = GameplaySimulation.CurrentStep ??
            throw new InvalidOperationException("Reading live GUI state requires a gameplay world handoff.");
        var preceding = pending;
        pending = null;
        T result = default;
        ExceptionDispatchInfo failure = null;
        var world = GameMain.WorldStamp.Capture();
        simulation.RunExclusive(() =>
        {
            try
            {
                preceding?.Apply();
                if (world.IsCurrent) { result = read(); }
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        }, guiQuery: true);
        failure?.Throw();
        return result;
    }

    internal static object Invoke(object receiver, RuntimeMethodHandle body, RuntimeTypeHandle owner,
        object[] arguments, bool deferred, bool affectsOnlyReceiver)
    {
        var method = MethodBase.GetMethodFromHandle(body, owner);
        object Execute() => method.Invoke(receiver, BindingFlags.DoNotWrapExceptions, null, arguments, null);
        if (!deferred) { return Read(Execute); }
        Post(() => Execute(), affectsOnlyReceiver ? receiver : null);
        return null;
    }

    internal static void Check([CallerMemberName] string operation = "")
    {
        if (ThreadManager.Current is not { } threads ||
            Thread.CurrentThread == threads.MainThread) { return; }
        // During StartRound the loader builds the new world's controls while the main
        // thread draws the previous round's summary. Child tasks do not inherit this scope.
        if (CampaignMode.IsLoadingRoundOnCurrentThread) { return; }
        var stack = new StackTrace(1);
        MethodBase caller = null;
        foreach (var frame in stack.GetFrames())
        {
            var method = frame.GetMethod();
            if (method?.DeclaringType is not { } type || type == typeof(GuiThreadOwnership) ||
                typeof(GUIComponent).IsAssignableFrom(type) || typeof(RectTransform).IsAssignableFrom(type) ||
                type == typeof(GUI)) { continue; }
            caller = method;
            break;
        }
        string source = $"{caller?.DeclaringType?.Assembly.GetName().Name}/{caller?.DeclaringType?.FullName}.{caller?.Name}";
        string message = $"GUI {operation} requires the main thread. Caller {source}, thread {Environment.CurrentManagedThreadId}, round {GameMain.GameSession?.RoundWorldRevision}.";
        string key = source + "/" + operation;
        long now = Stopwatch.GetTimestamp();
        if (lastWarning.TryAdd(key, now) || (lastWarning.TryGetValue(key, out long previous) &&
            now - previous >= Stopwatch.Frequency * 10 && lastWarning.TryUpdate(key, now, previous)))
        {
            Console.Error.WriteLine(message);
        }
        throw new InvalidOperationException(message);
    }
}
