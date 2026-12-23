using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Barotrauma;

namespace EPProbe;

/// <summary>
/// Finds a chain of instance fields from a root object to an object matching a predicate (breadth-first, so the shortest
/// chain). Static fields are not roots here: it answers "what does this object keep alive", not "who holds this object".
/// Weak references (WeakReference, ConditionalWeakTable) are not followed: their handles are IntPtr fields.
/// Main thread; bounded by depth, node count and time.
/// </summary>
internal static class RefPath
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private static readonly Dictionary<Type, FieldInfo[]> FieldCache = new Dictionary<Type, FieldInfo[]>();

    private static FieldInfo[] FieldsOf(Type t)
    {
        if (FieldCache.TryGetValue(t, out FieldInfo[] cached)) { return cached; }
        var list = new List<FieldInfo>();
        for (Type x = t; x != null && x != typeof(object); x = x.BaseType)
        {
            foreach (FieldInfo f in x.GetFields(Fields))
            {
                Type ft = f.FieldType;
                if (ft.IsPrimitive || ft.IsEnum || ft.IsPointer || ft == typeof(string) || ft == typeof(IntPtr) || ft == typeof(UIntPtr)) { continue; }
                list.Add(f);
            }
        }
        FieldInfo[] result = list.ToArray();
        FieldCache[t] = result;
        return result;
    }

    private static bool Opaque(object o) =>
        o is string || o is Type || o is MemberInfo || o is Assembly || o is Module || o is Pointer
        || o.GetType().IsPrimitive || o.GetType().IsEnum;

    private static string Clean(string fieldName)
    {
        int lt = fieldName.IndexOf('<'), gt = fieldName.IndexOf(">k__BackingField", StringComparison.Ordinal);
        return lt == 0 && gt > 0 ? fieldName.Substring(1, gt - 1) : fieldName;
    }

    private static IEnumerable<(object child, string via)> Children(object o)
    {
        if (o is Array arr)
        {
            Type et = arr.GetType().GetElementType();
            if (et.IsPrimitive || et.IsEnum || et.IsPointer || et == typeof(string)) { yield break; }
            int i = 0;
            foreach (object v in arr)
            {
                if (i >= 200000) { yield break; }
                yield return (v, $"[{i}]");
                i++;
            }
            yield break;
        }
        foreach (FieldInfo f in FieldsOf(o.GetType()))
        {
            object v;
            try { v = f.GetValue(o); }
            catch (Exception) { continue; }
            yield return (v, "." + Clean(f.Name));
        }
    }

    public static string TypeName(Type t)
    {
        if (t == null) { return "?"; }
        if (!t.IsGenericType) { return t.Name; }
        string n = t.Name;
        int tick = n.IndexOf('`');
        return (tick > 0 ? n.Substring(0, tick) : n) + "<" + string.Join(",", t.GetGenericArguments().Select(TypeName)) + ">";
    }

    /// <summary>Shortest field chain from <paramref name="root"/> to an object for which <paramref name="isTarget"/> is true, or null.</summary>
    public static string Find(object root, Func<object, bool> isTarget, int maxDepth, int maxNodes, int maxMs, out int visited, out bool truncated)
    {
        visited = 0;
        truncated = false;
        if (root == null) { return null; }
        var parent = new Dictionary<object, (object from, string via)>(ReferenceEqualityComparer.Instance) { [root] = (null, null) };
        var queue = new Queue<(object o, int depth)>();
        queue.Enqueue((root, 0));
        var watch = Stopwatch.StartNew();
        while (queue.Count > 0)
        {
            var (o, depth) = queue.Dequeue();
            visited++;
            if (depth >= maxDepth) { truncated = true; continue; }
            if (parent.Count > maxNodes || watch.ElapsedMilliseconds > maxMs) { truncated = true; break; }
            foreach (var (child, via) in Children(o))
            {
                if (child == null || parent.ContainsKey(child)) { continue; }
                parent[child] = (o, via);
                bool hit;
                try { hit = isTarget(child); }
                catch (Exception) { hit = false; }
                if (hit) { return Build(child, parent); }
                if (!Opaque(child)) { queue.Enqueue((child, depth + 1)); }
            }
        }
        return null;
    }

    private static string Build(object hit, Dictionary<object, (object from, string via)> parent)
    {
        var steps = new List<string>();
        object cur = hit;
        while (true)
        {
            var (from, via) = parent[cur];
            if (from == null) { break; }
            steps.Add($"{via}({TypeName(cur.GetType())})");
            cur = from;
        }
        steps.Reverse();
        var sb = new StringBuilder(TypeName(cur.GetType()));
        foreach (string s in steps) { sb.Append(s); }
        return sb.ToString();
    }

    /// <summary>Predicate: the object is of a type from <paramref name="asm"/> (or is a Type / member / delegate from it).</summary>
    public static Func<object, bool> FromAssembly(Assembly asm) => o =>
        o.GetType().Assembly == asm
        || (o is Type t && t.Assembly == asm)
        || (o is MemberInfo mi && mi.Module.Assembly == asm)
        || (o is Delegate d && d.Method.Module.Assembly == asm);

    /// <summary>Predicate from what an eval passes: Assembly, Type (instances of it), string (type full name or assembly name), Func, or the object itself.</summary>
    public static Func<object, bool> Predicate(object target)
    {
        switch (target)
        {
            case null: throw new ArgumentNullException(nameof(target));
            case Func<object, bool> f: return f;
            case Assembly asm: return FromAssembly(asm);
            case Type ty: return o => ty.IsInstanceOfType(o);
            case string s:
                return o =>
                {
                    Type t = o.GetType();
                    return t.FullName == s || t.Name == s || t.Assembly.GetName().Name == s;
                };
            default: return o => ReferenceEquals(o, target);
        }
    }
}

public static partial class P
{
    /// <summary>
    /// Shortest chain of instance fields from <paramref name="root"/> to something matching <paramref name="target"/>
    /// (Assembly, Type, type/assembly name string, Func&lt;object,bool&gt;, or an object). Answers "what does root keep alive";
    /// for "who holds X" take a dump (dotnet-gcdump / dotnet-dump gcroot). Main thread; limited by depth/nodes/time.
    /// </summary>
    public static string RefPath(object root, object target, int maxDepth = 12, int maxNodes = 400000, int maxMs = 5000)
    {
        string path = EPProbe.RefPath.Find(root, EPProbe.RefPath.Predicate(target), maxDepth, maxNodes, maxMs, out int visited, out bool truncated);
        return path ?? $"no path found ({visited} objects visited{(truncated ? ", search truncated by depth/node/time limits" : ", searched everything reachable")})";
    }

#if CLIENT
    /// <summary>Old GameClient objects (GameMain.Client was replaced or set to null) that are still alive after a GC.</summary>
    public static JsonArray DisconnectedClients(string pluginAssembly = null)
    {
        Assembly asm = pluginAssembly == null ? null
            : AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == pluginAssembly);
        return ClientTracker.Report(asm);
    }
#endif
}

#if CLIENT
/// <summary>
/// Remembers (weakly) every GameClient that stops being GameMain.Client, whoever did it (P.Disconnect, the lobby/pause menu,
/// a lost connection), so diagnostics can tell when an old one is still alive. A live old GameClient keeps its
/// EntityEventManager (pending entity events -> entities -> their components) and UI reachable.
/// </summary>
internal static class ClientTracker
{
    private sealed class Entry
    {
        public WeakReference<Barotrauma.Networking.GameClient> Ref;
        public string Name;
        public DateTime Gone;
        public string How;
    }

    private static readonly List<Entry> gone = new List<Entry>();
    private static WeakReference<Barotrauma.Networking.GameClient> current;

    /// <summary>Every frame (main thread).</summary>
    public static void Update()
    {
        Barotrauma.Networking.GameClient now = GameMain.Client, prev = null;
        current?.TryGetTarget(out prev);
        if (prev != null && !ReferenceEquals(prev, now))
        {
            Note(prev, now == null ? "GameMain.Client set to null" : "GameMain.Client replaced by a new GameClient");
        }
        if (!ReferenceEquals(prev, now)) { current = now == null ? null : new WeakReference<Barotrauma.Networking.GameClient>(now); }
    }

    /// <summary>Record <paramref name="client"/> as no longer in use (no-op if already recorded).</summary>
    public static void Note(Barotrauma.Networking.GameClient client, string how)
    {
        if (client == null) { return; }
        gone.RemoveAll(e => !e.Ref.TryGetTarget(out _));
        if (gone.Any(e => e.Ref.TryGetTarget(out var c) && ReferenceEquals(c, client))) { return; }
        string name;
        try { name = client.Name; }
        catch (Exception) { name = "?"; }
        gone.Add(new Entry { Ref = new WeakReference<Barotrauma.Networking.GameClient>(client), Name = name, Gone = DateTime.Now, How = how });
        while (gone.Count > 20) { gone.RemoveAt(0); }
    }

    /// <summary>
    /// Main thread. Collects, then lists old GameClients still alive; with <paramref name="plugin"/>, also the field chain
    /// from each one to the first object of that plugin it keeps alive.
    /// </summary>
    public static JsonArray Report(Assembly plugin)
    {
        SnippetRegistry.ForceCollect(1, waitFinalizers: false);   // main thread: never wait for finalizers here
        var result = new JsonArray();
        gone.RemoveAll(e => !e.Ref.TryGetTarget(out _));
        foreach (Entry e in gone)
        {
            if (!e.Ref.TryGetTarget(out var client)) { continue; }
            var o = new JsonObject
            {
                ["name"] = e.Name,
                ["goneAt"] = e.Gone.ToString("HH:mm:ss"),
                ["secondsAgo"] = Math.Round((DateTime.Now - e.Gone).TotalSeconds, 1),
                ["how"] = e.How,
                ["isCurrentClient"] = ReferenceEquals(client, GameMain.Client),
            };
            if (plugin != null)
            {
                string path = RefPath.Find(client, RefPath.FromAssembly(plugin), 12, 400000, 5000, out int visited, out bool truncated);
                o["pathToPlugin"] = path ?? $"none found ({visited} objects{(truncated ? ", truncated" : "")})";
            }
            result.Add(o);
        }
        return result;
    }
}
#endif
