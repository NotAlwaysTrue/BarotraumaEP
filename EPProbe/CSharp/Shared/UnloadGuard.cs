using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;

namespace EPProbe;

/// <summary>
/// Keeps EPProbe's eval leftovers from holding a plugin in memory when it is unloaded (/plugin/unload, or the content
/// package being disabled), and explains what still holds it when it does not unload.
///
/// Before the game unloads a plugin (prefix on PluginLoader.UnloadPlugin):
///   - P.EveryFrame watchers whose delegate comes from that plugin, or from an eval snippet that references it, are stopped;
///   - P.Vars entries whose value is of a type from that plugin or from such a snippet are removed (named in the log);
///   - full GCs, so already-unloaded snippet load contexts with no remaining references are collected.
///   - Harmony patches whose patch method is in an eval snippet that references the plugin, or that sit on one of the
///     plugin's own methods, are removed (eval patches are EPProbe-side leftovers).
/// After the game unloaded it (postfix): empty Harmony/MonoMod entries left on the plugin's own methods are purged
/// (HarmonyResidue.Purge; UnpatchSelf leaves them and they pin the plugin's load context).
/// After the unload (/plugin/unload waits for it): if the plugin's load context is still alive, lists suspects:
/// live eval snippets that reference the plugin, P.Vars entries, Harmony patches still owned by it or by eval snippets,
/// HarmonyX/MonoMod static state that references it, and (client) disconnected GameClient objects that are still alive.
/// </summary>
internal static class UnloadGuard
{
    public static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(PluginLoader), nameof(PluginLoader.UnloadPlugin)),
            prefix: new HarmonyMethod(typeof(UnloadGuard), nameof(UnloadPrefix)),
            postfix: new HarmonyMethod(typeof(UnloadGuard), nameof(UnloadPostfix)));
    }

    /// <summary>What the last plugin unload purged from Harmony/MonoMod (strings only; /plugin/unload reports it).</summary>
    internal static List<string> LastPurge = new List<string>();

    private static void UnloadPrefix(PluginInfoFile pluginInfoFile, out Assembly __state)
    {
        __state = null;
        try
        {
            if (ProbePlugin.Instance == null) { return; }
            Assembly asm = PluginLoader.LoadedPlugins.Where(lp => lp.Info == pluginInfoFile).Select(lp => lp.Assembly).FirstOrDefault();
            if (asm == null || asm == typeof(UnloadGuard).Assembly) { return; }
            __state = asm;
            List<string> released = Release(asm);
            if (released.Count > 0)
            {
                ProbePlugin.Console.NewMessage($"released eval leftovers referencing {asm.GetName().Name} before unload: {string.Join("; ", released)}", Microsoft.Xna.Framework.Color.Magenta);
            }
        }
        catch (Exception e)
        {
            ProbePlugin.Console.ThrowError("unload cleanup failed", e);
        }
    }

    /// <summary>The plugin's transient services (IHarmonyProvider -> UnpatchSelf) have been disposed by now.</summary>
    private static void UnloadPostfix(Assembly __state)
    {
        if (__state == null || ProbePlugin.Instance == null) { return; }
        try
        {
            List<string> purged = HarmonyResidue.Purge(__state);
            LastPurge = purged;
            if (purged.Count > 0)
            {
                ProbePlugin.Console.NewMessage($"Harmony residue on {__state.GetName().Name}'s own methods: {string.Join("; ", purged)}", Microsoft.Xna.Framework.Color.Magenta);
            }
        }
        catch (Exception e)
        {
            ProbePlugin.Console.ThrowError("Harmony residue purge failed", e);
        }
    }

    /// <summary>Drop eval leftovers that reference <paramref name="plugin"/>, then collect. Returns what was released.</summary>
    public static List<string> Release(Assembly plugin)
    {
        var released = new List<string>();
        bool FromPluginOrSnippetUsingIt(Assembly a)
        {
            if (a == null) { return false; }
            if (a == plugin) { return true; }
            SnippetRegistry.Record rec = SnippetRegistry.Find(a);
            return rec != null && rec.Uses(plugin);
        }

        released.AddRange(FrameTasks.StopWhere(w => FromPluginOrSnippetUsingIt(w.SourceAssembly), "plugin " + plugin.GetName().Name + " unloading")
            .Select(s => "EveryFrame " + s));

        // Eval-made Harmony patches: from a snippet that uses the plugin, or (any snippet) on one of the plugin's own methods.
        foreach (var (method, info) in Routes.AllPatches())
        {
            bool onPluginMethod = HarmonyResidue.MethodUses(method, a => a == plugin);
            foreach (Patch p in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers).Concat(info.ILManipulators))
            {
                Assembly pa = p.PatchMethod?.Module.Assembly;
                if (!SnippetRegistry.IsSnippet(pa) || !(onPluginMethod || FromPluginOrSnippetUsingIt(pa))) { continue; }
                try
                {
                    new Harmony(p.owner).Unpatch(method, p.PatchMethod);
                    released.Add($"Harmony patch {HarmonyResidue.Describe(method)} <- {p.PatchMethod.DeclaringType?.Name}.{p.PatchMethod.Name} (eval snippet, owner {p.owner})");
                }
                catch (Exception e)
                {
                    released.Add($"FAILED to unpatch eval patch on {HarmonyResidue.Describe(method)}: {e.Message}");
                }
            }
        }

        foreach (var kv in Snippets.Vars.ToArray())
        {
            if (References(kv.Value, FromPluginOrSnippetUsingIt))
            {
                Snippets.Vars.TryRemove(kv.Key, out _);
                released.Add($"P.Vars[\"{kv.Key}\"]");
            }
        }
        SnippetRegistry.ForceCollect(1, waitFinalizers: false);   // main thread: never wait for finalizers here
        return released;
    }

    /// <summary>Shallow check: the value's type (incl. generic arguments) or, for collections/tuples, the first elements' types.</summary>
    internal static bool References(object value, Func<Assembly, bool> bad, int depth = 0)
    {
        switch (value)
        {
            case null: return false;
            case Type ty: return TypeUses(ty, bad);
            case Assembly asm: return bad(asm);
            case MethodBase mb: return HarmonyResidue.MethodUses(mb, bad);
            case MemberInfo mi: return bad(mi.Module.Assembly) || TypeUses(mi.DeclaringType, bad);
        }
        Type t = value.GetType();
        if (TypeUses(t, bad)) { return true; }
        if (value is Delegate d)
        {
            foreach (Delegate x in d.GetInvocationList())
            {
                if (bad(x.Method.Module.Assembly) || (x.Target != null && References(x.Target, bad, depth + 1))) { return true; }
            }
        }
        if (depth >= 2) { return false; }
        if (value is IDictionary dict)
        {
            int n = 0;
            foreach (DictionaryEntry e in dict)
            {
                if (References(e.Key, bad, depth + 1) || References(e.Value, bad, depth + 1)) { return true; }
                if (++n >= 20) { break; }
            }
        }
        else if (value is IEnumerable seq && value is not string)
        {
            int n = 0;
            foreach (object o in seq)
            {
                if (References(o, bad, depth + 1)) { return true; }
                if (++n >= 20) { break; }
            }
        }
        if (value is ITuple tuple)
        {
            for (int i = 0; i < tuple.Length; i++) { if (References(tuple[i], bad, depth + 1)) { return true; } }
        }
        return false;
    }

    internal static bool TypeUses(Type t, Func<Assembly, bool> bad)
    {
        if (t == null || t.IsGenericParameter) { return false; }
        if (bad(t.Assembly)) { return true; }
        if (t.HasElementType) { return TypeUses(t.GetElementType(), bad); }   // arrays, by-ref, pointers
        return t.IsGenericType && t.GetGenericArguments().Any(a => TypeUses(a, bad));
    }

    /// <summary>
    /// Called on the HTTP thread after /plugin/unload: waits up to <paramref name="timeoutMs"/> for the plugin's load context
    /// to be collected (forcing GCs), then reports suspects if it is still alive.
    /// </summary>
    public static JsonObject WaitAndDiagnose(ProbePlugin plugin, PluginInfoFile file, WeakReference<Assembly> asmRef, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        PluginLoader.UnloadedPlugin entry = null;
        while (true)
        {
            SnippetRegistry.ForceCollect(1);
            entry = PluginLoader.UnloadedPlugins.LastOrDefault(u => u.PluginInfoFile == file);
            if (entry == null || !entry.IsUnloading) { break; }
            if (watch.ElapsedMilliseconds > timeoutMs) { break; }
            Thread.Sleep(100);
        }
        var o = new JsonObject
        {
            ["unloaded"] = entry == null || !entry.IsUnloading,
            ["waitedMs"] = watch.ElapsedMilliseconds,
        };
        if (entry != null && entry.IsUnloading)
        {
            asmRef.TryGetTarget(out Assembly asm);
            o["suspects"] = plugin.Queue.Invoke(() => Suspects(asm), 15000) as JsonNode;
            o["note"] = $"still in memory; the game's own verifier may still log 'could not be fully unloaded'. Suspects that come from {ProbeIdentity.Name} evals are not the plugin's fault.";
        }
        return o;
    }

    /// <summary>Main thread. What might still reference the plugin assembly (all EPProbe-side; the plugin's own leaks are not listed).</summary>
    public static JsonObject Suspects(Assembly asm)
    {
        var o = new JsonObject();
        if (asm == null)
        {
            o["note"] = "assembly object already collected";
            return o;
        }
        string name = asm.GetName().Name;
        var snippets = SnippetRegistry.Alive().Where(r => r.Uses(asm)).ToList();
        o["liveEvalSnippetsUsingIt"] = new JsonArray(snippets.Select(r => (JsonNode)$"{r.Name} {r.Time:HH:mm:ss}: {r.CodeHead}").ToArray());
        o["allLiveEvalSnippets"] = SnippetRegistry.Alive().Count;

        bool Bad(Assembly a) => a == asm || (SnippetRegistry.Find(a)?.Uses(asm) ?? false);
        o["probeVars"] = new JsonArray(Snippets.Vars.Where(kv => References(kv.Value, Bad)).Select(kv => (JsonNode)kv.Key).ToArray());
        o["everyFrame"] = new JsonArray(FrameTasks.ActiveWatchers.Where(w => Bad(w.SourceAssembly)).Select(w => (JsonNode)$"#{w.Id} {w.Name}").ToArray());

        var patches = new JsonArray();
        foreach (var (method, info) in Routes.AllPatches())
        {
            bool onPluginMethod = HarmonyResidue.MethodUses(method, Bad);
            foreach (Patch p in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers).Concat(info.ILManipulators))
            {
                Assembly pa = p.PatchMethod?.Module.Assembly;
                bool fromSnippet = SnippetRegistry.IsSnippet(pa);
                if (pa == asm || p.owner == asm.FullName || fromSnippet || onPluginMethod)
                {
                    patches.Add((JsonNode)$"{method.DeclaringType?.FullName}.{method.Name} <- {p.PatchMethod?.DeclaringType?.FullName}.{p.PatchMethod?.Name} (owner {p.owner}{(fromSnippet ? ", eval snippet" : "")}{(onPluginMethod ? ", patched method is the plugin's own" : "")})");
                }
            }
        }
        o["harmonyPatches"] = patches;
        // HarmonyX/MonoMod global state (e.g. empty PatchInfo entries left by UnpatchSelf on the plugin's own methods).
        o["harmonyInternals"] = new JsonArray(HarmonyResidue.Scan(Bad).Select(x => (JsonNode)x).ToArray());
#if CLIENT
        // A disconnected GameClient that is still alive keeps its entity events, entities and their components reachable.
        o["disconnectedGameClients"] = ClientTracker.Report(asm);
#endif
        o["hint"] = $"clear these (P.Vars.Clear(), P.StopAll(), harmony.UnpatchAll(\"id\")), then GC: the plugin may still unload. Evals that only use reflection (P.Get/P.Call/P.Comp) or /eval?plugins=0 never reference {name}. " +
                    "harmonyInternals with non-empty patches on the plugin's methods belong to another Harmony owner; disconnectedGameClients means the old GameClient is held by something (see 'pathToPlugin'; P.RefPath to dig).";
        return o;
    }
}
