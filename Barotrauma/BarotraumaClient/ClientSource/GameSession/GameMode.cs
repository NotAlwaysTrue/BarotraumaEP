using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
namespace Barotrauma
{
    partial class GameMode
    {
        // Update hooks that need the main thread, for example to build GUI.
        private static ImmutableHashSet<PluginGameModeUpdateDelegate> mainThreadUpdateHooks = ImmutableHashSet<PluginGameModeUpdateDelegate>.Empty;
        private static readonly Dictionary<PluginGameModeUpdateDelegate, float> pendingUpdateHookTime = new();

        public virtual void HUDScaleChanged() { }

        private void InvokeUpdateHook(PluginGameModeUpdateDelegate hook, float deltaTime)
        {
            if (!ThreadManager.IsClientSimulationThread)
            {
                hook(this, deltaTime);
                return;
            }
            if (!mainThreadUpdateHooks.Contains(hook))
            {
                try
                {
                    hook(this, deltaTime);
                    return;
                }
                catch (InvalidOperationException e) when (e.Message == ThreadManager.SimulationInvokeError)
                {
                    ImmutableInterlocked.Update(ref mainThreadUpdateHooks, static (hooks, h) => hooks.Add(h), hook);
                    DebugConsole.NewMessage($"The plugin update hook {hook.Method.DeclaringType?.FullName}.{hook.Method.Name} needs the main thread, it runs on the world handoff from now on. {e.StackTrace.CleanupStackTrace()}", Color.Orange);
                }
            }
            lock (pendingUpdateHookTime)
            {
                bool posted = pendingUpdateHookTime.TryGetValue(hook, out float pendingTime);
                pendingUpdateHookTime[hook] = pendingTime + deltaTime;
                if (posted) { return; }
            }
            if (!GameMain.TryPostWorldWork(() => hook(this, TakePendingUpdateHookTime(hook)), () => TakePendingUpdateHookTime(hook), onMainThread: true))
            {
                TakePendingUpdateHookTime(hook);
            }
        }

        private static float TakePendingUpdateHookTime(PluginGameModeUpdateDelegate hook)
        {
            lock (pendingUpdateHookTime)
            {
                pendingUpdateHookTime.Remove(hook, out float time);
                return time;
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
