using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace EPProbe;

/// <summary>
/// Compile-time extension point for forks of the probe. Any non-abstract class in this assembly that implements
/// <see cref="IProbeExtension"/> and has a parameterless constructor is created once in <see cref="ProbePlugin.Init"/>,
/// so a fork can add routes, help text and its own setup in NEW source files without editing the upstream ones.
/// Not a plugin-to-plugin API: extensions are compiled into the probe assembly. eval helpers need no hook here:
/// <c>P</c> is a partial class, a fork adds members in its own file.
/// </summary>
internal interface IProbeExtension
{
    /// <summary>Lines appended to GET /help (same layout as <see cref="Routes.Help"/>), or null.</summary>
    string Help => null;

    /// <summary>Called once during plugin Init, after the probe's own Harmony patches and before the HTTP port opens.
    /// Patches made here (with <see cref="ProbePlugin.Harmony"/>) are in place before any round runs.</summary>
    void Init(ProbePlugin plugin) { }

    /// <summary>Called on the main thread at the end of every update step, after queued requests ran.</summary>
    void Update() { }

    /// <summary>Called during plugin Dispose, before the probe's Harmony patches are removed.</summary>
    void Dispose() { }

    /// <summary>Handle a request the built-in routes did not match. Runs on the HTTP thread (use
    /// <see cref="Routes.Main"/> for game state). Return null when the route is not this extension's.</summary>
    (int Status, JsonNode Body)? Handle(ProbePlugin plugin, Request r) => null;
}

internal static class ProbeExtensions
{
    private static IProbeExtension[] loaded = Array.Empty<IProbeExtension>();

    /// <summary>Full names of the extensions that were created (for /help and diagnostics).</summary>
    public static IEnumerable<string> Names => loaded.Select(e => e.GetType().FullName);

    public static string Help
    {
        get
        {
            string extra = string.Concat(loaded.Select(e => SafeHelp(e)).Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => "\n" + h.TrimEnd()));
            return extra.Length == 0 ? "" : "\nExtensions:" + extra;
        }
    }

    public static void Init(ProbePlugin plugin)
    {
        var list = new List<IProbeExtension>();
        Type[] types;
        try { types = typeof(IProbeExtension).Assembly.GetTypes(); }
        catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
        foreach (Type t in types.Where(t => typeof(IProbeExtension).IsAssignableFrom(t) && t.IsClass && !t.IsAbstract).OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            try
            {
                var ext = (IProbeExtension)Activator.CreateInstance(t, nonPublic: true);
                ext.Init(plugin);
                list.Add(ext);
            }
            catch (Exception e)
            {
                ProbePlugin.Console.ThrowError($"extension {t.FullName} failed to initialize", e.GetBaseException());
            }
        }
        loaded = list.ToArray();
    }

    private static readonly HashSet<IProbeExtension> failedUpdate = new HashSet<IProbeExtension>();

    public static void Update()
    {
        foreach (IProbeExtension ext in loaded)
        {
            if (failedUpdate.Contains(ext)) { continue; }
            try { ext.Update(); }
            catch (Exception e)
            {
                // Once per extension: an error every update step would flood the console.
                failedUpdate.Add(ext);
                ProbePlugin.Console.ThrowError($"extension {ext.GetType().FullName} update failed; its Update is no longer called", e);
            }
        }
    }

    public static void Dispose()
    {
        foreach (IProbeExtension ext in loaded.Reverse())
        {
            try { ext.Dispose(); }
            catch (Exception e) { ProbePlugin.Console.ThrowError($"extension {ext.GetType().FullName} dispose failed", e); }
        }
        loaded = Array.Empty<IProbeExtension>();
        failedUpdate.Clear();
    }

    public static (int, JsonNode)? Handle(ProbePlugin plugin, Request r)
    {
        // Exceptions propagate like those of the built-in routes (TimeoutException -> 504, others -> 500).
        foreach (IProbeExtension ext in loaded)
        {
            if (ext.Handle(plugin, r) is (int, JsonNode) result) { return result; }
        }
        return null;
    }

    private static string SafeHelp(IProbeExtension ext)
    {
        try { return ext.Help; }
        catch (Exception e) { return $"({ext.GetType().Name}: help failed: {e.Message})"; }
    }
}
