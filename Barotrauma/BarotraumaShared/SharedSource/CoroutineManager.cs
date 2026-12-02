#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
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

    public sealed class CoroutineHandle
    {
        public readonly IEnumerator<CoroutineStatus> Coroutine;
        public readonly string Name;

        public Exception? Exception;
        public volatile bool AbortRequested;
        internal bool WorldOwned { get; init; }

        public CoroutineHandle(IEnumerator<CoroutineStatus> coroutine, string name = "")
        {
            Coroutine = coroutine;
            Name = string.IsNullOrWhiteSpace(name) ? (coroutine.ToString() ?? "") : name;
            Exception = null;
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

        public static CoroutineHandle StartCoroutine(IEnumerable<CoroutineStatus> func, string name = "") =>
            Register(func, name, worldOwned: false);

        internal static CoroutineHandle StartWorldCoroutine(IEnumerable<CoroutineStatus> func, string name = "") =>
            Register(func, name, worldOwned: true);

        private static CoroutineHandle Register(IEnumerable<CoroutineStatus> func, string name, bool worldOwned)
        {
            var handle = new CoroutineHandle(func.GetEnumerator(), name) { WorldOwned = worldOwned };
            lock (Coroutines)
            {
                Coroutines.Add(handle);
            }

            return handle;
        }

        public static CoroutineHandle Invoke(Action action, float delay = 0f)
        {
            return StartCoroutine(DoInvokeAfter(action, delay));
        }

        internal static CoroutineHandle InvokeWorld(Action action, float delay = 0f) =>
            StartWorldCoroutine(DoInvokeAfter(action, delay));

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
                return Coroutines.Any(c => c.Name == name);
            }
        }

        public static bool IsCoroutineRunning(CoroutineHandle handle)
        {
            lock (Coroutines)
            {
                return Coroutines.Contains(handle);
            }
        }

        public static void StopCoroutines(string name)
        {
            lock (Coroutines)
            {
                HandleCoroutineStopping(c => c.Name == name);
                Coroutines.RemoveAll(c => c.Name == name);
            }
        }

        public static void StopCoroutines(CoroutineHandle handle)
        {
            lock (Coroutines)
            {
                HandleCoroutineStopping(c => c == handle);
                Coroutines.RemoveAll(c => c == handle);
            }
        }

        private static void HandleCoroutineStopping(Func<CoroutineHandle, bool> filter)
        {
            // No lock here because all callers lock for us
            foreach (CoroutineHandle coroutine in Coroutines)
            {
                if (filter(coroutine))
                {
                    coroutine.AbortRequested = true;
                }
            }
        }

        private static bool PerformCoroutineStep(CoroutineHandle handle, float deltaTime)
        {
            if (handle.AbortRequested) { return true; }
            var current = handle.Coroutine.Current;
            if (current != null)
            {
                if (current.EndsCoroutine(handle)) { return true; }
                if (!current.CheckFinished(deltaTime)) { return false; }
            }
            if (!handle.Coroutine.MoveNext()) { return true; }
            return false;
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
            catch (Exception e)
            {
#if CLIENT && WINDOWS
                if (e is SharpDX.SharpDXException) { throw; }
#endif
                DebugConsole.ThrowError("Coroutine " + handle.Name + " threw an exception: " + e.Message + "\n" + e.StackTrace.CleanupStackTrace());
                handle.Exception = e;
                return true;
            }
#endif
        }
        // Updating just means stepping through all the coroutines
        private static readonly List<CoroutineHandle> mainCoroutinePass = new List<CoroutineHandle>();
#if CLIENT
        private static readonly List<CoroutineHandle> worldCoroutinePass = new List<CoroutineHandle>();

        internal static void UpdateWorld(float deltaTime) =>
            Advance(worldCoroutinePass, deltaTime, includeRegular: false, includeWorld: true);
#endif

        public static void Update(bool paused, float deltaTime)
        {
            mainPaused = paused;
            mainDeltaTime = deltaTime;
#if CLIENT
            bool includeWorld = !GameMain.HasGameplaySimulation &&
                (!paused || !GameMain.IsSingleplayer || Screen.Selected != GameMain.GameScreen);
#else
            const bool includeWorld = true;
#endif
            Advance(mainCoroutinePass, deltaTime, includeRegular: true, includeWorld: includeWorld);
        }

        private static void Advance(List<CoroutineHandle> pass, float deltaTime, bool includeRegular, bool includeWorld)
        {
            // Do not optimize this as a for loop directly over the Coroutines list!
            // Coroutines are able to spawn new coroutines!
            lock (Coroutines)
            {
                foreach (var coroutine in Coroutines)
                {
                    if (coroutine.WorldOwned ? includeWorld : includeRegular) { pass.Add(coroutine); }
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
                DebugConsole.NewMessage($"{Coroutines.Count} coroutine(s)");
                foreach (var c in Coroutines)
                {
                    DebugConsole.NewMessage($"- {c.Name}");
                }
            }
        }
    }
}
