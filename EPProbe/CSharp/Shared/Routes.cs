using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;

namespace EPProbe;

internal static class Routes
{
    public static readonly string Help = $@"{ProbeIdentity.Name} endpoints (all need header X-Probe-Token; tools/probe.ps1 adds it):
GET  /ping                         side, pid, uptime, ticks, msSinceLastTick (large = loading/frozen), memory. Not on main thread.
GET  /log?since=N&max=500&contains=a|b&errors=1
                                   console messages with seq > N (ring of 50000). contains: any of '|'-separated substrings. Not on main thread.
GET  /logconfig  POST /logconfig?keep=a|b&drop=c|d&file=PATH&closefile=1
                                   capture filters for the ring: keep only matching / drop matching (errors always kept; '' clears);
                                   file = also append every message (unfiltered) to PATH. Not on main thread.
GET  /waitlog?contains=text&since=N&timeout=30000(ms)&errors=1
                                   block until a matching message arrives (or timeout). Not on main thread.
GET  /state                        screen, round, submarine, characters, items, network, frame timing.
GET  /plugins                      loaded plugins with Harmony patch counts; plugins still unloading.
GET  /patches?owner=text           patched methods (filter by owner = plugin assembly full name substring).
POST /cmd      body: console command(s), as typed in F3 (';' separates several). Returns the messages it printed.
POST /eval     body: C# statements, run on the main thread. 'return x;' to return a value (dumped as JSON).
               A body without ';' is treated as an expression. Leading 'using X;' lines are honoured.
               Private members are accessible. Helpers: P.Log(..), P.Cmd(..), P.Vars (persists between evals),
               P.Items(""id""), P.Chars(), P.Me (client: Character.Controlled), P.Dump(obj, depth),
               P.Item(q), P.Char(q), P.Comp(item,""Type""), P.Get/Set/Call/Members/Type, P.Spawn, P.SpawnChar, P.TeleportTo,
               P.EndRound, P.EveryFrame/Watch/StopAll, P.StartTestCampaign/LoadTestSave/CampaignNextLevel/BuildFixture,
               P.ServerStartTestCampaign/ServerEndTestCampaign (see README).
               P.Get/P.Set/P.Call/P.Comp/P.Type reach plugin types by reflection (no compile-time reference).
               ?timeout=ms (default 30000) ?depth=N (result dump depth, default 3)
               ?plugins=0 compile without references to other plugins (the snippet can then never hold them in memory)
GET  /watch?id=N|name=X&last=N     P.EveryFrame watcher records; without id/name: list of watchers and jobs.
GET  /jobs?id=N                    {ProbeIdentity.Name} jobs (test campaigns, fixtures, level transitions): state, log, result.
GET  /mods                         'packages': one entry per installed mod {{name,source,enabled,order,plugin}}; 'enabled': details of the enabled ones
               (plugin loaded? needs approval?); installedLocal/installedWorkshop: names only.
POST /mods/enable  /mods/disable  /mods/set
               names in body (one per line) and/or ?names=A|B (both are merged). 'local:'/'workshop:' prefix picks the source.
               Local plugin mods are approved automatically. ?save=0 to not write config_player.xml
               (shared with DedicatedServer). {ProbeIdentity.Name} itself is never removed.
GET  /screenshot?path=&scale=0.5   (client) save the next drawn frame as PNG (default {ProbeIdentity.DataDirDisplay}\shots\).
                                   Not via the update queue: works during loading screens and message boxes.
POST /input    (client) virtual keyboard/mouse script, one step per line (game pixels; see /ui):
               move X Y | click [left|right] [X Y] [hold=S] | dblclick [X Y] | down/up left|right|KEY | key KEY [sec]
               keys LeftControl+C [sec] | scroll N [X Y] | type TEXT | wait SEC | frames N
               clickui TEXT [#i] [right] [hold=S] | waitui TEXT [sec] | release
               moveworld X Y | clickworld X Y [right] [hold=S] | moveitem Q | clickitem Q [right] [hold=S]   (Q = item ID / identifier / name)
               aim X Y|item Q|char Q [sec] | fire X Y|item Q|char Q [sec]   (hold the Aim binding, point, press Shoot)
               chat TEXT (open chat with the Chat key, type, Enter) | quittomenu (pause menu > Quit > Yes)
               In multiplayer click/clickui hold 0.15 s by default (hold=0 for one frame).
               While active the game ignores the real keyboard/mouse and acts focused; off after 120 s idle or 'release'.
GET  /input    (client) virtual input state.
GET  /ui?contains=&type=Button&clickable=1&all=1&max=300   (client) visible UI elements: type, text, center, rect, clickable; mouseOn; focused text box.
POST /plugin/unload?name=cp&wait=5000
                                   unload a plugin the way disabling its content package does (PluginInfoFile.UnloadFile).
                                   Eval leftovers referencing it (incl. eval Harmony patches) are released first; empty Harmony/MonoMod
                                   entries on its own methods are purged after its UnpatchSelf (harmonyResiduePurged); then waits
                                   (forcing GCs) until it is gone and lists suspects (live eval snippets, P.Vars, Harmony patches,
                                   harmonyInternals, client: disconnectedGameClients still alive) if it is not. wait=0: do not wait.
POST /plugin/load?name=cp          load it again (LoadFile + FinalizeLoad). The content package stays enabled throughout.
Main-thread requests take ?timeout=ms (default 15000) and return 504 if the main loop does not pick them up.";

    public static (int, JsonNode) Handle(ProbePlugin plugin, Request r)
    {
        switch (r.Method, r.Path)
        {
            case ("GET", ""):
            case ("GET", "/help"):
                return Ok(new JsonObject { ["help"] = Help + ProbeExtensions.Help });
            case ("GET", "/ping"):
                return Ok(Ping(plugin));
            case ("GET", "/log"):
                return Ok(Log(plugin, r));
            case ("GET", "/waitlog"):
                return WaitLog(plugin, r);
            case ("GET", "/logconfig"):
                return Ok(Dumper.Dump(plugin.Log.Config(), 3));
            case ("POST", "/logconfig"):
                plugin.Log.Configure(r.Get("keep"), r.Get("drop"), r.Get("file"), r.GetBool("closefile"));
                return Ok(Dumper.Dump(plugin.Log.Config(), 3));
            case ("GET", "/watch"):
                return Ok(Main(plugin, r, () => WatchRoute(r)));
            case ("GET", "/jobs"):
                return Ok(Main(plugin, r, () => r.Get("id") is string jid && int.TryParse(jid, out int ji)
                    ? (FrameTasks.FindJob(ji) is FrameTasks.Job job ? FrameTasks.Describe(job) : ProbeServer.Error("no such job"))
                    : FrameTasks.List()));
            case ("GET", "/state"):
                return Ok(Main(plugin, r, () => State.Snapshot(plugin)));
            case ("GET", "/plugins"):
                return Ok(Main(plugin, r, Plugins));
            case ("GET", "/patches"):
                return Ok(Main(plugin, r, () => Patches(r.Get("owner"))));
            case ("POST", "/cmd"):
                return Ok(Main(plugin, r, () => Command(plugin, r.Body)));
            case ("POST", "/eval"):
            {
                int depth = r.GetInt("depth", 3);
                bool withPlugins = r.Get("plugins", "1") != "0";
                JsonNode result = Main(plugin, r, () => Evaluator.Run(plugin, r.Body, depth, withPlugins), 30000);
                return (result is JsonObject o && o["ok"]?.GetValue<bool>() == false ? 400 : 200, result);
            }
#if CLIENT
            case ("GET", "/screenshot"):
            {
                float scale = float.TryParse(r.Get("scale"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float sc) ? sc : 0.5f;
                try { return Ok(Screenshot.Take(r.Get("path"), scale, r.GetInt("timeout", 10000))); }
                catch (Exception e) { return (500, new JsonObject { ["ok"] = false, ["error"] = e.GetBaseException().Message }); }
            }
            case ("POST", "/input"):
                try { return Ok(Input.Run(r.Body, Math.Min(r.GetInt("timeout", 60000), 600000))); }
                catch (Exception e) { return (500, new JsonObject { ["ok"] = false, ["error"] = e.GetBaseException().Message }); }
            case ("GET", "/input"):
                return Ok(Main(plugin, r, Input.Status));
            case ("GET", "/ui"):
                // An unfocused game window does not build its UI; virtual input makes it act focused. Give it two frames.
                if (!Input.Active) { Input.Run("frames 3", 10000); }
                return Ok(Main(plugin, r, () => Ui.Dump(r.Get("contains"), r.Get("all") == "1", r.GetInt("max", 300), r.Get("type"), r.Get("clickable") == "1")));
#endif
            case ("GET", "/mods"):
                return Ok(Main(plugin, r, Mods.List));
            case ("POST", "/mods/enable"):
            case ("POST", "/mods/disable"):
            case ("POST", "/mods/set"):
            {
                string mode = r.Path.Substring("/mods/".Length);
                bool save = r.Get("save", "1") != "0";
                JsonNode result = Main(plugin, r, () => Mods.Change(mode, Mods.ParseNames(r), save), 120000);
                return (result is JsonObject o && o["ok"]?.GetValue<bool>() == false ? 400 : 200, Ok(result).Item2);
            }
            case ("POST", "/plugin/unload"):
            {
                JsonNode result = Main(plugin, r, () => PluginControl(r.Get("name"), load: false));
                int wait = r.GetInt("wait", 5000);
                if (result is JsonObject o && o["ok"]?.GetValue<bool>() != false && wait > 0 && PendingUnload is (PluginInfoFile file, WeakReference<Assembly> asmRef))
                {
                    PendingUnload = null;
                    o["verification"] = UnloadGuard.WaitAndDiagnose(plugin, file, asmRef, Math.Min(wait, 60000));
                }
                PendingUnload = null;
                return Ok(result);
            }
            case ("POST", "/plugin/load"):
                return Ok(Main(plugin, r, () => PluginControl(r.Get("name"), load: true)));
            default:
                return ProbeExtensions.Handle(plugin, r) ?? (404, ProbeServer.Error($"no route {r.Method} {r.Path}. GET /help"));
        }
    }

    internal static (int, JsonNode) Ok(JsonNode node)
    {
        if (node is JsonObject o && !o.ContainsKey("ok")) { o["ok"] = true; }
        return (200, node);
    }

    /// <summary>Run on the main thread (honours ?timeout=ms); the result is dumped to JSON unless it already is JSON.</summary>
    internal static JsonNode Main(ProbePlugin plugin, Request r, Func<object> action, int defaultTimeout = 15000)
    {
        object result = plugin.Queue.Invoke(action, r.GetInt("timeout", defaultTimeout));
        return result as JsonNode ?? Dumper.Dump(result, 4);
    }

    private static JsonObject Ping(ProbePlugin plugin)
    {
        using Process proc = Process.GetCurrentProcess();
        GCMemoryInfo gc = GC.GetGCMemoryInfo();
        const double MB = 1024 * 1024;
        return new JsonObject
        {
            ["side"] = ProbePlugin.Side,
            ["pid"] = Environment.ProcessId,
            ["processStarted"] = proc.StartTime.ToString("yyyy-MM-dd HH:mm:ss"),
            ["uptimeSeconds"] = Math.Round((DateTime.UtcNow - plugin.StartTime).TotalSeconds, 1),
            ["ticks"] = plugin.Frames.TickCount,
            ["msSinceLastTick"] = Math.Round(plugin.Frames.MsSinceLastTick, 1),
            ["lastLogSeq"] = plugin.Log.LastSeq,
            ["memory"] = new JsonObject
            {
                ["workingSetMB"] = Math.Round(proc.WorkingSet64 / MB, 1),
                ["privateMB"] = Math.Round(proc.PrivateMemorySize64 / MB, 1),
                ["gcHeapMB"] = Math.Round(GC.GetTotalMemory(false) / MB, 1),
                ["gcHeapSizeAfterLastGcMB"] = Math.Round(gc.HeapSizeBytes / MB, 1),
                ["gcCommittedMB"] = Math.Round(gc.TotalCommittedBytes / MB, 1),
                ["gcCount"] = $"{GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}",
                ["liveEvalAssemblies"] = SnippetRegistry.Alive().Count,
            },
        };
    }

    private static JsonArray Entries(IEnumerable<LogBuffer.Entry> entries)
    {
        var arr = new JsonArray();
        foreach (var e in entries)
        {
            var o = new JsonObject { ["seq"] = e.Seq, ["time"] = e.Time, ["text"] = e.Text, ["color"] = e.Color };
            if (e.IsError) { o["error"] = true; }
            if (e.IsCommand) { o["command"] = true; }
            arr.Add(o);
        }
        return arr;
    }

    private static JsonObject Log(ProbePlugin plugin, Request r)
    {
        var list = plugin.Log.Since(r.GetLong("since", 0), r.GetInt("max", 500), out long oldest, r.Get("contains"), r.GetBool("errors"));
        return new JsonObject
        {
            ["lastSeq"] = plugin.Log.LastSeq,
            ["oldestAvailable"] = oldest,
            ["messages"] = Entries(list),
        };
    }

    private static (int, JsonNode) WaitLog(ProbePlugin plugin, Request r)
    {
        string contains = r.Get("contains");
        long since = r.GetLong("since", plugin.Log.LastSeq);
        int timeout = Math.Min(r.GetInt("timeout", 30000), 600000);
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var list = plugin.Log.Since(since, 50, out _, contains, r.GetBool("errors"));
            if (list.Count > 0)
            {
                return Ok(new JsonObject { ["found"] = true, ["waitedMs"] = watch.ElapsedMilliseconds, ["messages"] = Entries(list) });
            }
            if (watch.ElapsedMilliseconds > timeout)
            {
                return Ok(new JsonObject { ["found"] = false, ["waitedMs"] = watch.ElapsedMilliseconds, ["lastSeq"] = plugin.Log.LastSeq });
            }
            Thread.Sleep(100);
        }
    }

    private static object Command(ProbePlugin plugin, string command)
    {
        command = command?.Trim();
        if (string.IsNullOrEmpty(command)) { return ProbeServer.Error("empty command"); }
        long before = plugin.Log.LastSeq;
        // NewMessage enqueues and calls MessageHandler synchronously, so output printed during the command is already captured.
        DebugConsole.ExecuteCommand(command);
        var output = plugin.Log.Since(before, 1000, out _);
        return new JsonObject
        {
            ["command"] = command,
            ["output"] = Entries(output),
            ["note"] = "only output printed synchronously; commands that run over several frames keep logging - read /log?since=" + before,
        };
    }

    internal static Dictionary<MethodBase, Patches> AllPatches()
    {
        var map = new Dictionary<MethodBase, Patches>();
        foreach (MethodBase m in Harmony.GetAllPatchedMethods())
        {
            Patches info = Harmony.GetPatchInfo(m);
            if (info != null) { map[m] = info; }
        }
        return map;
    }

    private static IEnumerable<(string kind, Patch patch)> Flatten(Patches p) =>
        p.Prefixes.Select(x => ("prefix", x))
            .Concat(p.Postfixes.Select(x => ("postfix", x)))
            .Concat(p.Transpilers.Select(x => ("transpiler", x)))
            .Concat(p.Finalizers.Select(x => ("finalizer", x)))
            .Concat(p.ILManipulators.Select(x => ("ilmanipulator", x)));

    private static string Describe(MethodBase m) =>
        $"{m.DeclaringType?.FullName}.{m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name))})";

    private static object Plugins()
    {
        var patches = AllPatches();
        var loaded = new JsonArray();
        foreach (PluginLoader.LoadedPlugin lp in PluginLoader.LoadedPlugins)
        {
            string owner = lp.Assembly.FullName;
            int methods = patches.Count(kv => Flatten(kv.Value).Any(x => x.patch.owner == owner));
            loaded.Add(new JsonObject
            {
                ["name"] = lp.Metadata.Name,
                ["contentPackage"] = lp.Info.ContentPackage.Name,
                ["assembly"] = lp.Assembly.GetName().Name,
                ["version"] = lp.Metadata.Version?.ToString(),
                ["gameVersion"] = lp.Metadata.GameVersion?.ToString(),
                ["authors"] = lp.Metadata.Authors,
                ["mains"] = new JsonArray(lp.PluginMains.Select(p => (JsonNode)p.GetType().FullName).ToArray()),
                ["patchedMethods"] = methods,
            });
        }
        var unloading = new JsonArray();
        foreach (PluginLoader.UnloadedPlugin u in PluginLoader.UnloadedPlugins)
        {
            unloading.Add(new JsonObject
            {
                ["contentPackage"] = u.PluginInfoFile.ContentPackage.Name,
                ["stillInMemory"] = u.IsUnloading,
                ["secondsSinceUnload"] = Math.Round((DateTime.Now - u.UnloadTime).TotalSeconds, 1),
            });
        }
        var enabledWithPlugins = new JsonArray();
        foreach (ContentPackage cp in ContentPackageManager.EnabledPackages.All)
        {
            if (cp.Files.OfType<PluginInfoFile>().Any()) { enabledWithPlugins.Add((JsonNode)cp.Name); }
        }
        return new JsonObject
        {
            ["loaded"] = loaded,
            ["unloading"] = unloading,
            ["enabledPackagesWithPluginInfo"] = enabledWithPlugins,
            // Harmony keeps emptied entries (and sometimes stale Owners) after unpatching: count methods with actual patches, like /patches.
            ["totalPatchedMethods"] = patches.Count(kv => Flatten(kv.Value).Any()),
        };
    }

    private static object Patches(string ownerFilter)
    {
        var arr = new JsonArray();
        foreach (var (method, info) in AllPatches())
        {
            var items = Flatten(info)
                .Where(x => ownerFilter == null || x.patch.owner.IndexOf(ownerFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                .Select(x => (JsonNode)new JsonObject
                {
                    ["kind"] = x.kind,
                    ["owner"] = x.patch.owner,
                    ["patch"] = x.patch.PatchMethod == null ? null : $"{x.patch.PatchMethod.DeclaringType?.FullName}.{x.patch.PatchMethod.Name}",
                    ["priority"] = x.patch.priority,
                })
                .ToArray();
            if (items.Length == 0) { continue; }
            arr.Add(new JsonObject { ["method"] = Describe(method), ["patches"] = new JsonArray(items) });
        }
        return new JsonObject { ["count"] = arr.Count, ["methods"] = arr };
    }

    /// <summary>Set by PluginControl(unload) on the main thread, read right after by the HTTP thread of the same request.</summary>
    private static (PluginInfoFile, WeakReference<Assembly>)? PendingUnload;

    private static object WatchRoute(Request r)
    {
        if (r.Get("id") is string id && int.TryParse(id, out int i)) { return P.Watch(i, r.GetInt("last", 0)); }
        if (r.Get("name") is string name) { return P.Watch(name, r.GetInt("last", 0)); }
        return FrameTasks.List();
    }

    private static object PluginControl(string name, bool load)
    {
        if (string.IsNullOrWhiteSpace(name)) { return ProbeServer.Error("?name=<content package name> required"); }
        if (name.Equals(ProbeIdentity.Name, StringComparison.OrdinalIgnoreCase)) { return ProbeServer.Error($"refusing to unload/load {ProbeIdentity.Name} itself"); }
        ContentPackage cp = ContentPackageManager.EnabledPackages.All
            .FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (cp == null) { return ProbeServer.Error($"enabled content package '{name}' not found"); }
        PluginInfoFile file = cp.Files.OfType<PluginInfoFile>().FirstOrDefault();
        if (file == null) { return ProbeServer.Error($"'{cp.Name}' has no PluginInfo"); }
        bool isLoaded = PluginLoader.LoadedPlugins.Any(lp => lp.Info == file);
        if (load)
        {
            if (isLoaded) { return ProbeServer.Error($"'{cp.Name}' is already loaded"); }
            if (PluginLoader.IsPluginFileUnloading(file)) { return ProbeServer.Error($"'{cp.Name}' is still unloading; wait and check /plugins"); }
            file.LoadFile();
            file.FinalizeLoad();
        }
        else
        {
            if (!isLoaded) { return ProbeServer.Error($"'{cp.Name}' is not loaded"); }
            Assembly asm = PluginLoader.LoadedPlugins.First(lp => lp.Info == file).Assembly;
            var released = UnloadGuard.Release(asm);   // also done by the UnloadPlugin prefix; here to report it
            UnloadGuard.LastPurge = new List<string>();
            file.UnloadFile();
            PendingUnload = (file, new WeakReference<Assembly>(asm));
            asm = null;
            return new JsonObject
            {
                ["contentPackage"] = cp.Name,
                ["action"] = "unload",
                ["loadedNow"] = PluginLoader.LoadedPlugins.Any(lp => lp.Info == file),
                ["releasedEvalLeftovers"] = new JsonArray(released.Select(x => (JsonNode)x).ToArray()),
                // empty Harmony/MonoMod entries on the plugin's own methods, removed after its UnpatchSelf
                ["harmonyResiduePurged"] = new JsonArray(UnloadGuard.LastPurge.Select(x => (JsonNode)x).ToArray()),
            };
        }
        return new JsonObject
        {
            ["contentPackage"] = cp.Name,
            ["action"] = load ? "load" : "unload",
            ["loadedNow"] = PluginLoader.LoadedPlugins.Any(lp => lp.Info == file),
            ["note"] = load ? "read /log for the plugin's load message" : "watch /plugins 'unloading' and /log for 'successfully unloaded' / 'could not be fully unloaded'",
        };
    }
}
