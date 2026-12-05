#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Barotrauma
{
    public abstract class CoroutineStatus
    {
        public static CoroutineStatus Running => EnumCoroutineStatus.Running;
        public static CoroutineStatus Success => EnumCoroutineStatus.Success;
        public static CoroutineStatus Failure => EnumCoroutineStatus.Failure;

        public abstract bool CheckFinished(float deltaTime);
        public abstract bool EndsCoroutine(CoroutineHandle handle);
    }

    sealed class EnumCoroutineStatus : CoroutineStatus
    {
        private enum StatusValue
        {
            Running, Success, Failure
        }

        private readonly StatusValue value;

        private EnumCoroutineStatus(StatusValue value) { this.value = value; }

        public new static readonly EnumCoroutineStatus Running = new EnumCoroutineStatus(StatusValue.Running);
        public new static readonly EnumCoroutineStatus Success = new EnumCoroutineStatus(StatusValue.Success);
        public new static readonly EnumCoroutineStatus Failure = new EnumCoroutineStatus(StatusValue.Failure);

        public override bool CheckFinished(float deltaTime)
        {
            return true;
        }

        public override bool EndsCoroutine(CoroutineHandle handle)
        {
            if (value == StatusValue.Failure)
            {
                DebugConsole.ThrowError("Coroutine \"" + handle.Name + "\" has failed");
            }
            return value != StatusValue.Running;
        }

        public override bool Equals(object? obj)
        {
            return obj is EnumCoroutineStatus other && value == other.value;
        }

        public override int GetHashCode()
        {
            return value.GetHashCode();
        }

        public override string ToString()
        {
            return value.ToString();
        }
    }
    
    sealed class WaitForSeconds : CoroutineStatus
    {
        public readonly float TotalTime;

        private float timer;
        private readonly bool ignorePause;

        public WaitForSeconds(float time, bool ignorePause = true)
        {
            timer = time;
            TotalTime = time;
            this.ignorePause = ignorePause;
        }

        public override bool CheckFinished(float deltaTime) 
        {
#if !SERVER
            if (ignorePause || !CoroutineManager.Paused)
            {
                timer -= deltaTime;
            }
#else
            timer -= deltaTime;
#endif
            return timer <= 0.0f;
        }

        public override bool EndsCoroutine(CoroutineHandle handle)
        {
            return false;
        }
    }

    public enum CoroutineThread
    {
        Main,

        // The main thread owns simulation work when there is no separate world loop.
        Simulation
    }

    public sealed class CoroutineHandle
    {
        public readonly IEnumerator<CoroutineStatus> Coroutine;
        public readonly string Name;
        public CoroutineThread ExecutionThread { get; }

        public Exception? Exception;
        public volatile bool AbortRequested;
        public CoroutineHandle(IEnumerator<CoroutineStatus> coroutine, string name = "")
            : this(CoroutineThread.Main, coroutine, string.IsNullOrWhiteSpace(name) ? (coroutine.ToString() ?? "") : name)
        {
        }

        internal CoroutineHandle(CoroutineThread executionThread, IEnumerator<CoroutineStatus> coroutine, string name)
        {
            Coroutine = coroutine;
            Name = name;
            ExecutionThread = executionThread;
        }

    }

    // Keeps track of all running coroutines, and runs them till the end.
    public static class CoroutineManager
    {
        static readonly List<CoroutineHandle> Coroutines = new List<CoroutineHandle>();

        private static float mainDeltaTime;
        private static bool mainPaused;

        public static float DeltaTime =>
#if CLIENT
            ThreadManager.IsClientSimulationThread ? (float)Timing.Step :
#endif
            mainDeltaTime;

        public static bool Paused =>
#if CLIENT
            !ThreadManager.IsClientSimulationThread &&
#endif
            mainPaused;

        public static CoroutineHandle StartCoroutine(CoroutineThread thread, IEnumerable<CoroutineStatus> func, string name = "")
        {
            if (thread is not (CoroutineThread.Main or CoroutineThread.Simulation))
            {
                throw new ArgumentOutOfRangeException(nameof(thread));
            }
            ArgumentNullException.ThrowIfNull(func);
            var handle = new CoroutineHandle(thread, EnumerateOnOwner(func).GetEnumerator(),
                string.IsNullOrWhiteSpace(name) ? func.GetType().ToString() : name);
            lock (Coroutines)
            {
                Coroutines.Add(handle);
            }

            return handle;
        }

        // Keep the existing entry points for compiled plugins. Their original lane is Main.
        public static CoroutineHandle StartCoroutine(IEnumerable<CoroutineStatus> func, string name = "") =>
            StartCoroutine(CoroutineThread.Main, func, name);

        public static CoroutineHandle Invoke(Action action, float delay = 0f) =>
            Invoke(CoroutineThread.Main, action, delay);

        public static CoroutineHandle Invoke(CoroutineThread thread, Action action, float delay = 0f) =>
            StartCoroutine(thread, DoInvokeAfter(action, delay));

        private static IEnumerable<CoroutineStatus> EnumerateOnOwner(IEnumerable<CoroutineStatus> source)
        {
            foreach (CoroutineStatus status in source)
            {
                yield return status;
            }
        }

        private static IEnumerable<CoroutineStatus> DoInvokeAfter(Action? action, float delay)
        {
            if (action == null)
            {
                yield return CoroutineStatus.Failure;
                yield break;
            }

            if (delay > 0.0f)
            {
                yield return new WaitForSeconds(delay);
            }

            action();

            yield return CoroutineStatus.Success;
        }


        public static bool IsCoroutineRunning(string name)
        {
            lock (Coroutines)
            {
                return Coroutines.Any(c => !c.AbortRequested && c.Name == name);
            }
        }

        public static bool IsCoroutineRunning(CoroutineHandle? handle)
        {
            if (handle == null) { return false; }
            lock (Coroutines)
            {
                return Coroutines.Contains(handle) && !handle.AbortRequested;
            }
        }

        public static void StopCoroutines(string name)
        {
            lock (Coroutines)
            {
                // The owner disposes canceled iterators on its next pass.
                foreach (CoroutineHandle coroutine in Coroutines)
                {
                    if (coroutine.Name == name)
                    {
                        coroutine.AbortRequested = true;
                    }
                }
            }
        }

        public static void StopCoroutines(CoroutineHandle? handle)
        {
            if (handle == null) { return; }
            lock (Coroutines)
            {
                if (Coroutines.Contains(handle))
                {
                    handle.AbortRequested = true;
                }
            }
        }

        private static bool PerformCoroutineStep(CoroutineHandle handle, float deltaTime)
        {
            if (handle.AbortRequested) { return true; }
            CoroutineStatus? current = handle.Coroutine.Current;
            if (current != null)
            {
                if (current.EndsCoroutine(handle)) { return true; }
                if (!current.CheckFinished(deltaTime)) { return false; }
            }
            return !handle.Coroutine.MoveNext();
        }

        private static bool IsDone(CoroutineHandle handle, float deltaTime)
        {
#if !DEBUG
            try
            {
#endif
                return PerformCoroutineStep(handle, deltaTime);
#if !DEBUG
            }
            catch (Exception e) when (CanReport(e))
            {
                ReportFailure(handle, e);
                return true;
            }
#endif
        }

        private static void DisposeCoroutine(CoroutineHandle handle)
        {
#if !DEBUG
            try
            {
#endif
                handle.Coroutine.Dispose();
#if !DEBUG
            }
            catch (Exception e) when (CanReport(e))
            {
                ReportFailure(handle, e);
            }
#endif
        }

#if !DEBUG
        private static bool CanReport(Exception error) =>
#if CLIENT && WINDOWS
            error is not SharpDX.SharpDXException;
#else
            true;
#endif

        private static void ReportFailure(CoroutineHandle handle, Exception error)
        {
            DebugConsole.ThrowError("Coroutine " + handle.Name + " threw an exception: " + error.Message + "\n" + error.StackTrace.CleanupStackTrace());
            handle.Exception ??= error;
        }
#endif

        private static readonly List<CoroutineHandle> mainCoroutinePass = new List<CoroutineHandle>();
#if CLIENT
        private static readonly List<CoroutineHandle> simulationCoroutinePass = new List<CoroutineHandle>();

        internal static void UpdateSimulationThread(float deltaTime)
        {
            if (!ThreadManager.IsClientSimulationThread)
            {
                throw new InvalidOperationException("Only the client simulation thread can advance the simulation coroutine scheduler.");
            }
            Advance(simulationCoroutinePass, deltaTime, includeMain: false, includeSimulation: true);
        }
#endif

        // Public entry point of the main scheduler. LuaCs hooks its think event and Timer into a Harmony postfix on
        // this method, so the dedicated server loop must call it (not UpdateMainThread) and it must not be inlined.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Update(bool paused, float deltaTime) => UpdateMainThread(paused, deltaTime);

        internal static void UpdateMainThread(bool paused, float deltaTime)
        {
            if (Thread.CurrentThread != ThreadManager.Instance.MainThread)
            {
                throw new InvalidOperationException("Only the main thread can advance the main coroutine scheduler.");
            }
            mainPaused = paused;
            mainDeltaTime = deltaTime;
#if CLIENT
            bool ownsSimulation = !GameMain.HasGameplaySimulation &&
                (!paused || !GameMain.IsSingleplayer || Screen.Selected != GameMain.GameScreen);
#else
            const bool ownsSimulation = true;
#endif
            Advance(mainCoroutinePass, deltaTime, includeMain: true, includeSimulation: ownsSimulation);
        }

        private static void Advance(List<CoroutineHandle> pass, float deltaTime, bool includeMain, bool includeSimulation)
        {
            if (pass.Count != 0)
            {
                throw new InvalidOperationException("The coroutine scheduler cannot advance recursively.");
            }
            // Do not optimize this as a for loop directly over the Coroutines list!
            // Coroutines are able to spawn new coroutines!
            lock (Coroutines)
            {
                foreach (var coroutine in Coroutines)
                {
                    if (coroutine.ExecutionThread == CoroutineThread.Simulation ? includeSimulation : includeMain)
                    {
                        pass.Add(coroutine);
                    }
                }
            }
            try
            {
                foreach (var coroutine in pass)
                {
                    if (!IsDone(coroutine, deltaTime)) { continue; }
                    lock (Coroutines)
                    {
                        Coroutines.Remove(coroutine);
                    }
                    DisposeCoroutine(coroutine);
                }
            }
            finally
            {
                pass.Clear();
            }
        }

        public static void ListCoroutines()
        {
            lock (Coroutines)
            {
                DebugConsole.NewMessage("***********");
                DebugConsole.NewMessage($"{Coroutines.Count(c => !c.AbortRequested)} coroutine(s)");
                foreach (var c in Coroutines)
                {
                    if (!c.AbortRequested)
                    {
                        DebugConsole.NewMessage($"- {c.Name} [{c.ExecutionThread}]");
                    }
                }
            }
        }
    }
}
