using System.Collections.Generic;
using System.Threading;
using Barotrauma.Plugins;

namespace Barotrauma
{
    public static class CrossThread
    {
        public delegate void TaskDelegate();

        // Keep the original task and queue available for plugins that enqueue directly.
        private sealed class Task
        {
            public TaskDelegate Deleg;
            public ManualResetEvent Mre;
            public bool Done;

            public Task(TaskDelegate d)
            {
                Deleg = d;
                Mre = new ManualResetEvent(false);
                Done = false;
            }

            public void PerformWait()
            {
                if (!Done) { Mre.WaitOne(); }
            }
        }
        private static readonly List<Task> enqueuedTasks;

        static CrossThread() { enqueuedTasks = new List<Task>(); }

        public static void ProcessTasks()
        {
            ThreadManager.Current?.ProcessMainThreadTasks();
            // Leave unprocessed requests queued if a legacy callback throws.
            while (true)
            {
                Task task;
                lock (enqueuedTasks)
                {
                    if (enqueuedTasks.Count == 0) { return; }
                    task = enqueuedTasks[0];
                    enqueuedTasks.RemoveAt(0);
                }
                try { task.Deleg(); }
                finally
                {
                    task.Mre.Set();
                    task.Done = true;
                }
            }
        }

        /// <summary>Queues work for the main thread without waiting for it.</summary>
        /// <returns>False if the main thread is not available.</returns>
        public static bool TryPostExecutionOnMainThread(TaskDelegate deleg)
        {
            return ThreadManager.Current?.TryPostToMainThread(() => deleg()) == true;
        }

        public static void RequestExecutionOnMainThread(TaskDelegate deleg)
        {
            if (LuaCsCompatibility.IsHttpCallback(deleg.Method))
            {
                ThreadManager.Current?.TryInvokeOnMainThread(() => deleg());
                return;
            }

            if (ThreadManager.Current is { } manager)
            {
                manager.InvokeOnMainThread(() => deleg());
            }
            else
            {
                deleg();
            }
        }

        public static void AddOnMainThread<T>(this List<T> list, T element)
        {
            RequestExecutionOnMainThread(() => { list.Add(element); });
        }

        public static void AddRangeOnMainThread<T>(this List<T> list, IEnumerable<T> elements)
        {
            RequestExecutionOnMainThread(() => { list.AddRange(elements); });
        }

        public static void RemoveOnMainThread<T>(this List<T> list, T element)
        {
            RequestExecutionOnMainThread(() => { list.Remove(element); });
        }

        public static void ClearOnMainThread<T>(this List<T> list)
        {
            RequestExecutionOnMainThread(() => { list.Clear(); });
        }
    }
}
