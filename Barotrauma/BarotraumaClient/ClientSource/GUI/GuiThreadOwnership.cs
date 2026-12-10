using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Barotrauma;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class SimulationThreadAttribute : Attribute { }

[AttributeUsage(AttributeTargets.Method)]
internal sealed class SnapshotDrawAttribute : Attribute { }

[AttributeUsage(AttributeTargets.Method)]
internal sealed class DispatchesPresentationValuesAttribute : Attribute { }

internal static class GuiThreadOwnership
{
    private static readonly ConcurrentDictionary<string, long> lastWarning = new();

    internal static void Check([CallerMemberName] string operation = "")
    {
        if (ThreadManager.Current is not { } threads ||
            Thread.CurrentThread == threads.MainThread) { return; }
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
