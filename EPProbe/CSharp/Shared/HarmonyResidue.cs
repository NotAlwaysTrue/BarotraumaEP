using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace EPProbe;

/// <summary>
/// What HarmonyX 2.16 / MonoMod.RuntimeDetour 25 keep in global (static) state after patches are removed, and cleanup of
/// the part that pins an unloading plugin.
///
/// Where the state lives (decompiled from the game's 0Harmony.dll 2.16.0 and MonoMod.*.dll):
///   - HarmonyLib.Public.Patching.PatchManager.PatchInfos   Dictionary&lt;MethodBase, PatchInfo&gt;   (Harmony.GetAllPatchedMethods)
///   - HarmonyLib.Public.Patching.PatchManager.MethodPatchers Dictionary&lt;MethodBase, MethodPatcher&gt;; ManagedMethodPatcher keeps
///     the MonoMod ILHook on the original (field ilHook) and the last Cecil body.
///   Unpatch/UnpatchSelf only removes Patch objects from the PatchInfo arrays and re-applies the ILHook with no patches; the
///   dictionary keys stay forever. For a game method that is harmless (the entry holds only the game method). When the
///   ORIGINAL is a plugin method (an eval or another plugin patched a plugin's own method), the key, the patcher, and below
///   MonoMod's per-method state hold the plugin's RuntimeMethodInfo, which pins its collectible load context:
///   - MonoMod.RuntimeDetour.DetourManager.detourStates       ConcurrentDictionary&lt;MethodBase, ManagedDetourState&gt; (never removed;
///     the state has Source, SourceClone (a DMD of the plugin method) and the root node's sync proxy whose signature has the
///     plugin's `this` type)
///   - MonoMod.Utils.DynamicReferenceManager.cells            the root node's sync info cell (DataScope never disposed)
///   - MonoMod.RuntimeDetour.TrampolinePool.pool              keyed by MethodSignature (plugin types in the signature)
/// Other static caches that can hold plugin members (listed by Scan, never cleaned): HarmonyLib.PatchTools.objectReferences
/// (reverse patches), Transpilers.DelegateCache (Transpilers.EmitDelegate closures), DelegateTypeFactory.TypeCache,
/// AccessTools.addHandlerCache, Traverse's AccessCache, MonoMod DynamicData / Extensions caches.
/// </summary>
internal static class HarmonyResidue
{
    private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private const int MaxPerSource = 40;

    private static Type FindType(string fullName)
    {
        Type t = typeof(Harmony).Assembly.GetType(fullName, false);
        if (t != null) { return t; }
        foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!a.GetName().Name.StartsWith("MonoMod", StringComparison.Ordinal)) { continue; }
            t = a.GetType(fullName, false);
            if (t != null) { return t; }
        }
        return null;
    }

    private static object Static(string typeName, string field) => FindType(typeName)?.GetField(field, AnyStatic)?.GetValue(null);

    private static object Field(object o, string field)
    {
        for (Type t = o?.GetType(); t != null; t = t.BaseType)
        {
            FieldInfo f = t.GetField(field, AnyInstance | BindingFlags.DeclaredOnly);
            if (f != null) { return f.GetValue(o); }
        }
        return null;
    }

    private static IDictionary PatchInfos => Static("HarmonyLib.Public.Patching.PatchManager", "PatchInfos") as IDictionary;
    private static IDictionary MethodPatchers => Static("HarmonyLib.Public.Patching.PatchManager", "MethodPatchers") as IDictionary;
    private static IDictionary DetourStates => Static("MonoMod.RuntimeDetour.DetourManager", "detourStates") as IDictionary;

    /// <summary>The method is declared in (or its signature / generic arguments use types of) an assembly matching <paramref name="bad"/>.</summary>
    internal static bool MethodUses(MethodBase m, Func<Assembly, bool> bad)
    {
        if (m == null) { return false; }
        try
        {
            if (bad(m.Module.Assembly) || UnloadGuard.TypeUses(m.DeclaringType, bad)) { return true; }
            if (m is MethodInfo mi)
            {
                if (UnloadGuard.TypeUses(mi.ReturnType, bad)) { return true; }
                if (mi.IsGenericMethod && mi.GetGenericArguments().Any(a => UnloadGuard.TypeUses(a, bad))) { return true; }
            }
            return m.GetParameters().Any(p => UnloadGuard.TypeUses(p.ParameterType, bad));
        }
        catch (Exception) { return false; }
    }

    private static bool OriginalIn(MethodBase m, Assembly asm)
    {
        if (m == null) { return false; }
        try { return m.Module.Assembly == asm || UnloadGuard.TypeUses(m.DeclaringType, a => a == asm); }
        catch (Exception) { return false; }
    }

    private static int PatchCount(object patchInfo)
    {
        if (patchInfo is not PatchInfo pi) { return -1; }
        return (pi.prefixes?.Length ?? 0) + (pi.postfixes?.Length ?? 0) + (pi.transpilers?.Length ?? 0)
               + (pi.finalizers?.Length ?? 0) + (pi.ilmanipulators?.Length ?? 0);
    }

    internal static string Describe(MethodBase m)
    {
        try { return $"{m.DeclaringType?.FullName}.{m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name))})"; }
        catch (Exception) { return m?.Name ?? "?"; }
    }

    /// <summary>Object or (up to <paramref name="depth"/> levels of) its instance fields reference something matching <paramref name="bad"/>.</summary>
    private static bool Holds(object o, Func<Assembly, bool> bad, int depth)
    {
        if (o == null || o is string || o.GetType().IsPrimitive) { return false; }
        if (o is MethodBase mb) { return MethodUses(mb, bad); }
        if (UnloadGuard.References(o, bad)) { return true; }
        if (depth <= 0 || o is Type || o is MemberInfo || o is Assembly || o is Module || o is IEnumerable) { return false; }
        for (Type t = o.GetType(); t != null && t != typeof(object); t = t.BaseType)
        {
            foreach (FieldInfo f in t.GetFields(AnyInstance | BindingFlags.DeclaredOnly))
            {
                if (f.FieldType.IsPrimitive || f.FieldType.IsPointer || f.FieldType == typeof(string)) { continue; }
                object v;
                try { v = f.GetValue(o); }
                catch (Exception) { continue; }
                if (Holds(v, bad, depth - 1)) { return true; }
            }
        }
        return false;
    }

    /// <summary>
    /// Main thread. HarmonyX / MonoMod static state that references an assembly matching <paramref name="bad"/>
    /// (the unloading plugin or eval snippets that use it). One line per entry.
    /// </summary>
    public static List<string> Scan(Func<Assembly, bool> bad)
    {
        var found = new List<string>();

        void Dict(string label, IDictionary d, Func<object, object, string> describe, int depth = 1)
        {
            if (d == null) { return; }
            int n = 0;
            lock (d)
            {
                foreach (DictionaryEntry e in d)
                {
                    if (!Holds(e.Key, bad, depth) && !Holds(e.Value, bad, depth)) { continue; }
                    if (++n > MaxPerSource) { found.Add($"{label}: more entries not listed"); break; }
                    found.Add($"{label}[{describe(e.Key, e.Value)}]");
                }
            }
        }

        void Try(string label, Action a)
        {
            try { a(); }
            catch (Exception e) { found.Add($"{label}: scan failed ({e.GetType().Name}: {e.Message})"); }
        }

        string KeyText(object k) => k is MethodBase m ? Describe(m) : k is Type t ? t.FullName : k?.ToString();

        Try("PatchManager.PatchInfos", () => Dict("HarmonyX PatchManager.PatchInfos", PatchInfos, (k, v) =>
        {
            int c = PatchCount(v);
            return $"{KeyText(k)}: original is a plugin method, {c} patch(es){(c == 0 ? " (EMPTY entry left by Unpatch; " + ProbeIdentity.Name + " purges these when the plugin unloads)" : "")}";
        }, depth: 0));
        Try("PatchManager.MethodPatchers", () => Dict("HarmonyX PatchManager.MethodPatchers (keeps the MonoMod ILHook)", MethodPatchers, (k, v) => KeyText(k), depth: 0));
        Try("DetourManager.detourStates", () => Dict("MonoMod DetourManager.detourStates (per-method state, never removed by MonoMod)", DetourStates, (k, v) => KeyText(k), depth: 0));
        Try("TrampolinePool.pool", () => Dict("MonoMod TrampolinePool (keyed by signature)", Static("MonoMod.RuntimeDetour.TrampolinePool", "pool") as IDictionary, (k, v) => k?.ToString()));
        Try("PatchTools.objectReferences", () => Dict("HarmonyX PatchTools.objectReferences (reverse patches, never removed)", Static("HarmonyLib.PatchTools", "objectReferences") as IDictionary, (k, v) => KeyText(k)));
        Try("Transpilers.DelegateCache", () => Dict("HarmonyX Transpilers.DelegateCache (Transpilers.EmitDelegate closures, never removed)", Static("HarmonyLib.Transpilers", "DelegateCache") as IDictionary, (k, v) => $"#{k} {(v as Delegate)?.Method.DeclaringType?.FullName}.{(v as Delegate)?.Method.Name}"));
        Try("DelegateTypeFactory.TypeCache", () => Dict("HarmonyX DelegateTypeFactory.TypeCache", Static("HarmonyLib.DelegateTypeFactory", "TypeCache") as IDictionary, (k, v) => KeyText(k), depth: 0));
        Try("AccessTools.addHandlerCache", () => Dict("HarmonyX AccessTools.addHandlerCache", Static("HarmonyLib.AccessTools", "addHandlerCache") as IDictionary, (k, v) => KeyText(k), depth: 0));
        Try("Traverse.Cache", () =>
        {
            object cache = Static("HarmonyLib.Traverse", "Cache");
            if (cache == null) { return; }
            foreach (FieldInfo f in cache.GetType().GetFields(AnyInstance))
            {
                if (f.GetValue(cache) is IDictionary d) { Dict($"HarmonyX Traverse AccessCache.{f.Name}", d, (k, v) => KeyText(k), depth: 0); }
            }
        });
        Try("DynamicData", () =>
        {
            Dict("MonoMod DynamicData._CacheMap", Static("MonoMod.Utils.DynamicData", "_CacheMap") as IDictionary, (k, v) => KeyText(k), depth: 0);
            Dict("MonoMod DynamicData._DataStaticMap", Static("MonoMod.Utils.DynamicData", "_DataStaticMap") as IDictionary, (k, v) => KeyText(k), depth: 0);
        });
        Try("Extensions._GetLdftnPointerCache", () => Dict("MonoMod Extensions._GetLdftnPointerCache", Static("MonoMod.Utils.Extensions", "_GetLdftnPointerCache") as IDictionary, (k, v) => KeyText(k), depth: 0));
        Try("DynamicReferenceManager.cells", () =>
        {
            if (Static("MonoMod.Utils.DynamicReferenceManager", "cells") is not Array cells) { return; }
            int n = 0;
            for (int i = 0; i < cells.Length; i++)
            {
                object cell = cells.GetValue(i);
                if (cell == null || !Holds(cell, bad, 3)) { continue; }
                if (++n > MaxPerSource) { found.Add("MonoMod DynamicReferenceManager.cells: more entries not listed"); break; }
                object value = Field(cell, "Value") ?? Field(cell, "value");
                found.Add($"MonoMod DynamicReferenceManager.cells[{i}] ({value?.GetType().Name ?? cell.GetType().Name})");
            }
        });
        return found;
    }

    /// <summary>
    /// Main thread, after a plugin's patches were removed (postfix of PluginLoader.UnloadPlugin). For every patched ORIGINAL
    /// method that belongs to <paramref name="plugin"/> and has no patches left: dispose Harmony's ILHook on it, remove the
    /// PatchInfos / MethodPatchers entries, and, if MonoMod has no other detour or IL hook on it, drop MonoMod's per-method
    /// state (root detour undone, sync-proxy reference cell freed) and trampoline-pool signatures with the plugin's types.
    /// Game methods and methods that still have patches (another plugin's) are never touched. Returns what was done.
    /// </summary>
    public static List<string> Purge(Assembly plugin)
    {
        var done = new List<string>();
        IDictionary infos = PatchInfos, patchers = MethodPatchers;
        if (infos == null || patchers == null)
        {
            done.Add("HarmonyX internals not found (Harmony version changed?): nothing purged");
            return done;
        }

        List<MethodBase> empty, stillPatched;
        lock (infos)
        {
            var mine = infos.Keys.OfType<MethodBase>().Where(m => OriginalIn(m, plugin)).ToList();
            empty = mine.Where(m => PatchCount(infos[m]) == 0).ToList();
            stillPatched = mine.Where(m => PatchCount(infos[m]) != 0).ToList();
        }
        foreach (MethodBase m in stillPatched)
        {
            done.Add($"{Describe(m)}: left alone, still has {PatchCount(infos[m])} patch(es) (owners: {OwnersOf(infos[m] as PatchInfo)})");
        }

        bool anyMonoModPurged = false;
        foreach (MethodBase m in empty)
        {
            try
            {
                object patcher;
                lock (patchers) { patcher = patchers.Contains(m) ? patchers[m] : null; }
                string hook = "";
                if (patcher != null)
                {
                    FieldInfo f = patcher.GetType().GetField("ilHook", AnyInstance);
                    if (f?.GetValue(patcher) is IDisposable ilHook)
                    {
                        ilHook.Dispose();   // undoes MonoMod's IL hook: the method runs its original body
                        f.SetValue(patcher, null);
                        hook = ", ILHook disposed";
                    }
                    lock (patchers) { patchers.Remove(m); }
                }
                lock (infos) { infos.Remove(m); }
                string mono = PurgeDetourState(m);
                anyMonoModPurged |= mono.StartsWith(", MonoMod state removed", StringComparison.Ordinal);
                done.Add($"{Describe(m)}: empty Harmony entry removed{hook}{mono}");
            }
            catch (Exception e)
            {
                done.Add($"{Describe(m)}: purge failed: {e.GetType().Name}: {e.Message}");
            }
        }

        if (anyMonoModPurged)
        {
            try
            {
                if (Static("MonoMod.RuntimeDetour.TrampolinePool", "pool") is IDictionary pool)
                {
                    // ConcurrentDictionary: no lock needed; values are bags of weak references (only a reuse pool).
                    var keys = pool.Keys.Cast<object>().Where(k => Holds(k, a => a == plugin, 1)).ToList();
                    foreach (object k in keys) { pool.Remove(k); }
                    if (keys.Count > 0) { done.Add($"MonoMod TrampolinePool: {keys.Count} signature(s) with the plugin's types removed"); }
                }
            }
            catch (Exception e) { done.Add($"TrampolinePool cleanup failed: {e.Message}"); }
        }
        return done;
    }

    private static string OwnersOf(PatchInfo pi)
    {
        if (pi == null) { return "?"; }
        return string.Join(", ", new[] { pi.prefixes, pi.postfixes, pi.transpilers, pi.finalizers, pi.ilmanipulators }
            .Where(a => a != null).SelectMany(a => a).Select(p => p.owner).Distinct());
    }

    /// <summary>Drop MonoMod's ManagedDetourState for <paramref name="m"/> if nothing is hooked on it any more.</summary>
    private static string PurgeDetourState(MethodBase m)
    {
        IDictionary states = DetourStates;
        if (states == null) { return ", MonoMod detourStates not found"; }
        object key = null, state = null;
        foreach (DictionaryEntry e in states)
        {
            if (e.Key is MethodBase k && (k == m || SameHandle(k, m))) { key = k; state = e.Value; break; }
        }
        if (state == null) { return ", no MonoMod state"; }

        bool idle = Field(state, "noConfigChain") == null
                    && Field(Field(state, "detourGraph"), "ListHead") == null
                    && Field(Field(state, "ilhookGraph"), "ListHead") == null
                    && Field(state, "noConfigIlhooks") is ICollection { Count: 0 };
        if (!idle) { return ", MonoMod state kept (other MonoMod hooks/detours on it)"; }

        object root = Field(state, "detourList");
        if (Field(root, "Next") != null) { return ", MonoMod state kept (detour chain not empty)"; }
        // Undo the root trampoline detour (NextTrampoline -> source clone) and free the sync proxy's reference cell.
        try { root?.GetType().GetMethod("Remove", AnyInstance, null, Type.EmptyTypes, null)?.Invoke(root, null); }
        catch (Exception) { /* already undone */ }
        try { (Field(root, "syncProxyRefScope") as IDisposable)?.Dispose(); }
        catch (Exception) { /* cell already freed */ }
        states.Remove(key);
        return ", MonoMod state removed";
    }

    private static bool SameHandle(MethodBase a, MethodBase b)
    {
        try { return a.MethodHandle.Equals(b.MethodHandle); }
        catch (Exception) { return false; }
    }
}
