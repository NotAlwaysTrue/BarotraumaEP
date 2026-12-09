using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Diagnostics;
using System.Collections.Generic;
using Barotrauma.Plugins;
namespace Barotrauma
{
    partial class GameMode
    {
        internal static readonly bool RouteGuiCallbacks =
            Environment.GetEnvironmentVariable("BAROTRAUMA_GUI_ROUTING") == "1";

        private sealed class CallbackRoute
        {
            private sealed record Decision(HarmonyPatchTransactions Source, long Revision, bool UsesGui);
            private Decision cached;

            internal bool UsesGui(MethodInfo entry)
            {
                var source = HarmonyPatchTransactions.Active;
                long revision = source?.Revision ?? 0;
                if (source?.IsUpdating == true) { return false; }
                var previous = Volatile.Read(ref cached);
                if (previous != null && previous.Source == source && previous.Revision == revision) { return previous.UsesGui; }
                bool result = MethodCallGraph.CallsBoundary(entry, IsGuiBoundary);
                if (source?.IsUpdating == true || (source?.Revision ?? 0) != revision) { return false; }
                Volatile.Write(ref cached, new Decision(source, revision, result));
                return result;
            }
        }

        private static readonly ConditionalWeakTable<MethodInfo, CallbackRoute> callbackRoutes = new();
        private static readonly ConditionalWeakTable<PluginGameModeUpdateDelegate, Delegate[]> updateTargets = new();

        private static bool IsGuiBoundary(MethodBase method)
        {
            if (method.Module == typeof(GUI).Module && method.IsDefined(typeof(DispatchesPresentationValuesAttribute), false) &&
                HarmonyLib.Harmony.GetPatchInfo(method) == null)
            {
                return false;
            }
            var type = method.DeclaringType;
            return type != null && (typeof(GUIComponent).IsAssignableFrom(type) ||
                typeof(RectTransform).IsAssignableFrom(type) || type == typeof(GUI) ||
                type == typeof(GraphicsDevice) || type == typeof(SpriteBatch) ||
                (type == typeof(Item) && method.IsConstructor));
        }

        internal static bool CallsGui(MethodInfo entry) =>
            RouteGuiCallbacks && callbackRoutes.GetValue(entry, static _ => new CallbackRoute()).UsesGui(entry);

        internal static bool UpdateHookUsesGui(PluginGameModeUpdateDelegate hook)
        {
            if (!RouteGuiCallbacks) { return false; }
            foreach (var target in updateTargets.GetValue(hook, static entry => entry.GetInvocationList()))
            {
                if (CallsGui(target.Method)) { return true; }
            }
            return false;
        }

        public virtual void HUDScaleChanged() { }

        private sealed class PendingUpdates(GameMain.WorldStamp world, Submarine outpost, Location location)
        {
            internal bool IsCurrent => world.IsCurrent && Level.Loaded?.StartOutpost == outpost &&
                Level.Loaded?.StartLocation == location;
            internal readonly List<(PluginGameModeUpdateDelegate Hook, float DeltaTime, long Posted)> Calls = new();
        }

        private readonly object updateLock = new();
        private PendingUpdates pendingUpdates;

        internal (int Count, long OldestTicks) PendingGuiUpdates()
        {
            lock (updateLock)
            {
                return pendingUpdates is { Calls.Count: > 0 } batch
                    ? (batch.Calls.Count, Stopwatch.GetTimestamp() - batch.Calls[0].Posted) : default;
            }
        }

        private void InvokeUpdateHook(PluginGameModeUpdateDelegate hook, float deltaTime)
        {
            if (!ThreadManager.IsClientSimulationThread || !UpdateHookUsesGui(hook))
            {
                hook(this, deltaTime);
                return;
            }
            // One outstanding world handoff for this visit. A callback may consume
            // input or issue a command, so preserve every call and its delta.
            PendingUpdates request;
            lock (updateLock)
            {
                if (pendingUpdates is { IsCurrent: true } existing)
                {
                    existing.Calls.Add((hook, deltaTime, Stopwatch.GetTimestamp()));
                    return;
                }
                request = new PendingUpdates(GameMain.WorldStamp.Capture(), Level.Loaded?.StartOutpost, Level.Loaded?.StartLocation);
                request.Calls.Add((hook, deltaTime, Stopwatch.GetTimestamp()));
                pendingUpdates = request;
            }
            if (!GameMain.TryPostWorldWork(Run, Discard, onMainThread: true))
            {
                Discard();
                DebugConsole.AddWarning($"Could not enqueue GUI update hook {hook.Method}.");
            }

            void Run()
            {
                lock (updateLock)
                {
                    if (!ReferenceEquals(pendingUpdates, request)) { return; }
                    pendingUpdates = null;
                }
                long entered = Stopwatch.GetTimestamp();
                try
                {
                    foreach (var call in request.Calls)
                    {
                        if (!request.IsCurrent) { break; }
                        if (!PluginData.GetHooks<PluginGameModeUpdateDelegate>().TryGetValue(call.Hook, out var registered) ||
                            !ReferenceEquals(registered, call.Hook)) { continue; }
                        GameMain.PerformanceCounter?.AddElapsedTicks("GUI:UpdateHookWait", Stopwatch.GetTimestamp() - call.Posted);
                        call.Hook(this, call.DeltaTime);
                    }
                }
                finally
                {
                    GameMain.PerformanceCounter?.AddElapsedTicks("GUI:UpdateBatchExclusive", Stopwatch.GetTimestamp() - entered);
                }
            }

            void Discard()
            {
                lock (updateLock)
                {
                    if (ReferenceEquals(pendingUpdates, request)) { pendingUpdates = null; }
                }
            }
        }

        public void Draw(SpriteBatch spriteBatch)
        {
            DrawGameModeSpecific(spriteBatch);
            foreach (var hook in PluginData.GetHooks<PluginGameModeDrawDelegate>())
            {
                hook(this, spriteBatch);
            }
        }

        protected virtual void DrawGameModeSpecific(SpriteBatch spriteBatch)
        {
        }
    }
}
