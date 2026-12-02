using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EPProbe;

/// <summary>
/// Common eval helpers distilled from the acceptance snippets: find entities, reflect into types that the snippet should not
/// reference at compile time (so the eval assembly never holds another plugin), spawn, teleport, watch values every frame.
/// </summary>
public static partial class P
{
    // ---------- finding things ----------

    /// <summary>
    /// One item: by entity ID (number or "#123"), else by prefab identifier or name (case-insensitive), nearest to the
    /// controlled character (client) / first found. Items inside inventories are included; <paramref name="free"/> = only loose ones.
    /// </summary>
    public static Item Item(object query, bool free = false)
    {
        switch (query)
        {
            case Item it: return it;
            case int or ushort or long:
                return Entity.FindEntityByID(Convert.ToUInt16(query)) as Item ?? throw new ArgumentException($"no item with ID {query}");
        }
        string q = query?.ToString()?.Trim() ?? throw new ArgumentNullException(nameof(query));
        if (ushort.TryParse(q.TrimStart('#'), out ushort id)) { return Item(id); }
        var matches = Items(q, free);
        if (matches.Count == 0) { throw new ArgumentException($"no item '{q}'"); }
        Vector2? from = Origin();
        return from is Vector2 o ? matches.OrderBy(i => Vector2.DistanceSquared(i.WorldPosition, o)).First() : matches[0];
    }

    /// <summary>Items whose identifier equals (or, failing that, whose name contains) <paramref name="query"/>.</summary>
    public static List<Item> Items(string query, bool free)
    {
        var byId = Barotrauma.Item.ItemList.Where(i => !i.Removed && i.Prefab.Identifier == query && (!free || i.ParentInventory == null)).ToList();
        if (byId.Count > 0) { return byId; }
        return Barotrauma.Item.ItemList.Where(i => !i.Removed && (!free || i.ParentInventory == null)
            && (i.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || i.Prefab.Identifier.Value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
    }

    /// <summary>A character by entity ID, name (substring) or species; "me" = controlled (client).</summary>
    public static Character Char(object query)
    {
        switch (query)
        {
            case Character c: return c;
            case int or ushort or long:
                return Entity.FindEntityByID(Convert.ToUInt16(query)) as Character ?? throw new ArgumentException($"no character with ID {query}");
        }
        string q = query?.ToString()?.Trim() ?? throw new ArgumentNullException(nameof(query));
#if CLIENT
        if (q.Equals("me", StringComparison.OrdinalIgnoreCase)) { return Character.Controlled ?? throw new InvalidOperationException("no controlled character"); }
#endif
        if (ushort.TryParse(q.TrimStart('#'), out ushort id)) { return Char(id); }
        return Character.CharacterList.FirstOrDefault(c => !c.Removed && c.Name.Equals(q, StringComparison.OrdinalIgnoreCase))
            ?? Character.CharacterList.FirstOrDefault(c => !c.Removed && c.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
            ?? Character.CharacterList.FirstOrDefault(c => !c.Removed && c.SpeciesName == q)
            ?? throw new ArgumentException($"no character '{q}'");
    }

    /// <summary>Entity by ID (items, characters, structures, hulls...).</summary>
    public static Entity ById(int id) => Entity.FindEntityByID((ushort)id);

    /// <summary>The item component whose type name (or full name) is <paramref name="typeName"/>, e.g. P.Comp(item, "Reactor"), also plugin components.</summary>
    public static ItemComponent Comp(object item, string typeName)
    {
        Item it = Item(item);
        return it.Components.FirstOrDefault(c => c.GetType().Name.Equals(typeName, StringComparison.OrdinalIgnoreCase) || c.GetType().FullName == typeName)
            ?? throw new ArgumentException($"{it.Prefab.Identifier} #{it.ID} has no component '{typeName}'; it has: {string.Join(", ", it.Components.Select(c => c.GetType().Name))}");
    }

    /// <summary>Where "near" is: the controlled character (client), else the first client's character (server), else the main sub.</summary>
    private static Vector2? Origin()
    {
#if CLIENT
        if (Character.Controlled != null) { return Character.Controlled.WorldPosition; }
#else
        Character c = GameMain.Server?.ConnectedClients.Select(x => x.Character).FirstOrDefault(x => x != null && !x.Removed);
        if (c != null) { return c.WorldPosition; }
#endif
        return Submarine.MainSub?.WorldPosition;
    }

    // ---------- reflection (no compile-time reference to plugin types needed) ----------

    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;

    /// <summary>A loaded type by full name (or simple name if unique). Prefers the newest copy (reloaded plugins).</summary>
    public static Type Type(string name)
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic).Reverse().ToList();
        foreach (Assembly a in assemblies)
        {
            Type t = a.GetType(name, throwOnError: false);
            if (t != null) { return t; }
        }
        var bySimple = new List<Type>();
        foreach (Assembly a in assemblies)
        {
            Type[] types;
            try { types = a.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(x => x != null).ToArray(); }
            bySimple.AddRange(types.Where(t => t.Name == name));
            if (bySimple.Count > 0) { break; }   // newest assembly that has it
        }
        return bySimple.Count == 1 ? bySimple[0] : throw new ArgumentException(bySimple.Count == 0 ? $"type '{name}' not found" : $"type name '{name}' is ambiguous: {string.Join(", ", bySimple.Select(t => t.FullName))}");
    }

    /// <summary>
    /// Read a field/property (any visibility), dotted paths allowed: P.Get(item, "GetComponent... no; P.Get(comp, "temperature"),
    /// P.Get(P.Type("PerformanceEnhancement.Bridge"), "Runtime.Scheduler.PriorityItemCount"). A Type as target = static member.
    /// Indexers: "Items[0]" on lists/arrays/dictionaries with int or string keys.
    /// </summary>
    public static object Get(object target, string path)
    {
        object cur = target;
        foreach (string part in path.Split('.'))
        {
            cur = GetOne(cur, part);
        }
        return cur;
    }

    private static object GetOne(object target, string part)
    {
        string name = part;
        string index = null;
        int b = part.IndexOf('[');
        if (b >= 0 && part.EndsWith("]")) { name = part.Substring(0, b); index = part.Substring(b + 1, part.Length - b - 2); }
        object value = target;
        if (name.Length > 0)
        {
            (Type type, object instance) = Split(target);
            MemberInfo m = FindMember(type, name) ?? throw new MissingMemberException(type.FullName, name);
            value = m switch
            {
                FieldInfo f => f.GetValue(f.IsStatic ? null : instance),
                PropertyInfo p => p.GetValue(p.GetMethod?.IsStatic == true ? null : instance),
                _ => throw new MissingMemberException(type.FullName, name),
            };
        }
        if (index == null) { return value; }
        switch (value)
        {
            case IList list when int.TryParse(index, out int i): return list[i];
            case IDictionary dict:
                foreach (DictionaryEntry e in dict) { if (string.Equals(e.Key?.ToString(), index.Trim('"'), StringComparison.Ordinal)) { return e.Value; } }
                throw new KeyNotFoundException(index);
            case IEnumerable seq when int.TryParse(index, out int n): return seq.Cast<object>().ElementAt(n);
            default: throw new InvalidOperationException($"cannot index {value?.GetType().Name ?? "null"} with [{index}]");
        }
    }

    /// <summary>Set a field/property (any visibility; last path segment is set). The value is converted (string/number/enum names).</summary>
    public static object Set(object target, string path, object value)
    {
        int dot = path.LastIndexOf('.');
        object owner = dot < 0 ? target : Get(target, path.Substring(0, dot));
        string name = dot < 0 ? path : path.Substring(dot + 1);
        (Type type, object instance) = Split(owner);
        MemberInfo m = FindMember(type, name) ?? throw new MissingMemberException(type.FullName, name);
        switch (m)
        {
            case FieldInfo f:
                f.SetValue(f.IsStatic ? null : instance, ConvertTo(value, f.FieldType));
                return f.GetValue(f.IsStatic ? null : instance);
            case PropertyInfo p:
                MethodInfo setter = p.SetMethod ?? throw new InvalidOperationException($"{type.Name}.{name} has no setter");
                p.SetValue(setter.IsStatic ? null : instance, ConvertTo(value, p.PropertyType));
                return p.GetMethod == null ? null : p.GetValue(p.GetMethod.IsStatic ? null : instance);
            default:
                throw new MissingMemberException(type.FullName, name);
        }
    }

    /// <summary>Call a method (any visibility) by name; overload picked by argument count and convertibility. A Type as target = static method.</summary>
    public static object Call(object target, string method, params object[] args)
    {
        args ??= Array.Empty<object>();
        (Type type, object instance) = Split(target);
        var candidates = new List<MethodInfo>();
        for (Type t = type; t != null; t = t.BaseType)
        {
            candidates.AddRange(t.GetMethods(All | BindingFlags.DeclaredOnly).Where(x => x.Name == method));
        }
        foreach (MethodInfo mi in candidates.OrderBy(x => x.GetParameters().Length))
        {
            ParameterInfo[] ps = mi.GetParameters();
            if (args.Length > ps.Length || ps.Take(args.Length).Count() != args.Length) { continue; }
            if (ps.Skip(args.Length).Any(p => !p.IsOptional)) { continue; }
            if (mi.ContainsGenericParameters) { continue; }
            object[] converted = new object[ps.Length];
            bool ok = true;
            for (int i = 0; i < ps.Length && ok; i++)
            {
                if (i >= args.Length) { converted[i] = ps[i].DefaultValue == DBNull.Value ? null : ps[i].DefaultValue; continue; }
                try { converted[i] = ConvertTo(args[i], ps[i].ParameterType); }
                catch (Exception) { ok = false; }
            }
            if (!ok) { continue; }
            try { return mi.Invoke(mi.IsStatic ? null : instance, converted); }
            catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
        }
        throw new MissingMethodException($"{type.FullName}.{method} with {args.Length} compatible argument(s) not found; candidates: " +
            string.Join("; ", candidates.Select(c => $"{c.Name}({string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name))})")));
    }

    /// <summary>Names of fields/properties/methods of an object or type (any visibility), optionally filtered.</summary>
    public static List<string> Members(object target, string contains = null)
    {
        (Type type, _) = Split(target);
        return type.GetMembers(All)
            .Where(m => m is FieldInfo or PropertyInfo or MethodInfo && !(m is MethodInfo mi && mi.IsSpecialName))
            .Where(m => contains == null || m.Name.IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0)
            .Select(m => m switch
            {
                FieldInfo f => $"{(f.IsStatic ? "static " : "")}{f.FieldType.Name} {f.Name}",
                PropertyInfo p => $"{p.PropertyType.Name} {p.Name} {{ {(p.GetMethod != null ? "get; " : "")}{(p.SetMethod != null ? "set; " : "")}}}",
                MethodInfo mi => $"{(mi.IsStatic ? "static " : "")}{mi.ReturnType.Name} {mi.Name}({string.Join(", ", mi.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name))})",
                _ => m.Name,
            })
            .Distinct().OrderBy(s => s).ToList();
    }

    private static (Type, object) Split(object target) => target switch
    {
        null => throw new ArgumentNullException(nameof(target)),
        Type t => (t, null),
        string s when s.Contains('.') && !s.Contains(' ') => (Type(s), null),
        _ => (target.GetType(), target),
    };

    private static MemberInfo FindMember(Type type, string name)
    {
        for (Type t = type; t != null; t = t.BaseType)
        {
            MemberInfo m = (MemberInfo)t.GetField(name, All | BindingFlags.DeclaredOnly) ?? t.GetProperty(name, All | BindingFlags.DeclaredOnly);
            if (m != null) { return m; }
        }
        // case-insensitive fallback
        for (Type t = type; t != null; t = t.BaseType)
        {
            MemberInfo m = t.GetMembers(All | BindingFlags.DeclaredOnly).FirstOrDefault(x => (x is FieldInfo or PropertyInfo) && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (m != null) { return m; }
        }
        return null;
    }

    private static object ConvertTo(object value, Type type)
    {
        if (value == null) { return type.IsValueType ? Activator.CreateInstance(type) : null; }
        if (type.IsInstanceOfType(value)) { return value; }
        Type u = Nullable.GetUnderlyingType(type) ?? type;
        if (u.IsEnum) { return value is string s ? Enum.Parse(u, s, ignoreCase: true) : Enum.ToObject(u, value); }
        if (u == typeof(Identifier)) { return value.ToString().ToIdentifier(); }
        if (value is string str && u != typeof(string))
        {
            var conv = System.ComponentModel.TypeDescriptor.GetConverter(u);
            if (conv.CanConvertFrom(typeof(string))) { return conv.ConvertFromInvariantString(str); }
        }
        return Convert.ChangeType(value, u, CultureInfo.InvariantCulture);
    }

    // ---------- spawning / moving ----------

    /// <summary>
    /// Spawn <paramref name="count"/> items through the game's spawn queue (in multiplayer the server's queue syncs them to clients).
    /// where: null/"me" = controlled character's inventory (client; server: first client's character), a Character (inventory),
    /// an Item (its container inventory; if it has none, next to it), an Inventory, a Vector2 world position, "near:&lt;char&gt;",
    /// "cursor" (client). Items appear next frame; their IDs are then in P.LastSpawned.
    /// Multiplayer client: not possible (only the server spawns); call it on the server.
    /// </summary>
    public static string Spawn(string identifier, object where = null, int count = 1, float? condition = null, int? quality = null)
    {
        if (GameMain.NetworkMember?.IsClient == true) { throw new InvalidOperationException("multiplayer client cannot spawn; run P.Spawn on the server side (probe.ps1 server /eval)"); }
        ItemPrefab prefab = ItemPrefab.Find(null, identifier.ToIdentifier())
            ?? ItemPrefab.Prefabs.FirstOrDefault(p => p.Name.Value.Equals(identifier, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"no item prefab '{identifier}'");
        LastSpawnedIds.Clear();
        void Done(Item it) { lock (LastSpawnedIds) { LastSpawnedIds.Add(it.ID); } }
        string desc;
        object target = ResolveWhere(where, forItems: true);
        for (int i = 0; i < count; i++)
        {
            switch (target)
            {
                case Inventory inv:
                    Entity.Spawner.AddItemToSpawnQueue(prefab, inv, condition, quality, Done);
                    break;
                case Vector2 pos:
                    Entity.Spawner.AddItemToSpawnQueue(prefab, pos, condition, quality, Done);
                    break;
            }
        }
        desc = target switch
        {
            Inventory inv => $"into {(inv.Owner is Character ch ? ch.Name : inv.Owner?.ToString())}",
            Vector2 pos => $"at {pos.X:0},{pos.Y:0}",
            _ => "?",
        };
        return $"queued {count} x {prefab.Identifier} {desc}; IDs in P.LastSpawned next frame";
    }

    private static readonly List<ushort> LastSpawnedIds = new List<ushort>();

    /// <summary>IDs of the entities spawned by the last P.Spawn / P.SpawnChar (filled when the spawn queue runs).</summary>
    public static List<ushort> LastSpawned { get { lock (LastSpawnedIds) { return LastSpawnedIds.ToList(); } } }

    /// <summary>
    /// Spawn a character through the spawn queue (server-synced in multiplayer). species: "human", "crawler", ...
    /// where as for P.Spawn (positions only: a character/item means next to it; default near the controlled character).
    /// name: for humans (CharacterInfo). team: CharacterTeamType name (Team1, Team2, FriendlyNPC, None) applied on spawn.
    /// </summary>
    public static string SpawnChar(string species, object where = null, string name = null, string team = null)
    {
        if (GameMain.NetworkMember?.IsClient == true) { throw new InvalidOperationException("multiplayer client cannot spawn; run P.SpawnChar on the server side"); }
        Identifier sp = species.ToIdentifier();
        if (CharacterPrefab.FindBySpeciesName(sp) == null) { throw new ArgumentException($"no species '{species}'"); }
        object target = ResolveWhere(where, forItems: false);
        Vector2 pos = target is Vector2 v ? v : throw new ArgumentException("SpawnChar needs a position-like 'where'");
        CharacterTeamType? teamType = team == null ? null : Enum.Parse<CharacterTeamType>(team, ignoreCase: true);
        LastSpawnedIds.Clear();
        void Done(Character c)
        {
            lock (LastSpawnedIds) { LastSpawnedIds.Add(c.ID); }
            if (teamType is CharacterTeamType t) { c.SetOriginalTeamAndChangeTeam(t, processImmediately: true); }
        }
        if (name != null || sp == CharacterPrefab.HumanSpeciesName)
        {
            var info = new CharacterInfo(sp, name ?? "");
            Entity.Spawner.AddCharacterToSpawnQueue(sp, pos, info, Done);
        }
        else
        {
            Entity.Spawner.AddCharacterToSpawnQueue(sp, pos, Done);
        }
        return $"queued {species}{(name != null ? $" '{name}'" : "")} at {pos.X:0},{pos.Y:0}{(teamType != null ? $" team {teamType}" : "")}; ID in P.LastSpawned next frame";
    }

    /// <summary>Inventory or world position for a spawn "where".</summary>
    private static object ResolveWhere(object where, bool forItems)
    {
        switch (where)
        {
            case null:
            {
#if CLIENT
                Character me = Character.Controlled;
#else
                Character me = GameMain.Server?.ConnectedClients.Select(c => c.Character).FirstOrDefault(c => c != null && !c.Removed);
#endif
                if (me != null) { return forItems ? me.Inventory : me.WorldPosition + new Vector2(100, 0); }
                return Submarine.MainSub?.WorldPosition ?? throw new InvalidOperationException("nowhere to spawn: no character, no sub");
            }
            case Vector2 v: return v;
            case Inventory inv: return forItems ? inv : (object)((inv.Owner as Entity)?.WorldPosition ?? throw new ArgumentException("inventory has no owner"));
            case Character c: return forItems ? c.Inventory : c.WorldPosition + new Vector2(100, 0);
            case Item it: return forItems && it.OwnInventory != null ? it.OwnInventory : it.WorldPosition;
            case Entity e: return e.WorldPosition;
            case string s:
            {
                s = s.Trim();
#if CLIENT
                if (s.Equals("cursor", StringComparison.OrdinalIgnoreCase))
                {
                    return Screen.Selected?.Cam?.ScreenToWorld(PlayerInput.MousePosition) ?? throw new InvalidOperationException("no camera");
                }
#endif
                if (s.Equals("me", StringComparison.OrdinalIgnoreCase)) { return ResolveWhere(null, forItems); }
                if (s.StartsWith("near:", StringComparison.OrdinalIgnoreCase)) { return Char(s.Substring(5)).WorldPosition + new Vector2(100, 0); }
                if (s.StartsWith("item:", StringComparison.OrdinalIgnoreCase)) { return ResolveWhere(Item(s.Substring(5)), forItems); }
                return ResolveWhere(Char(s), forItems);
            }
            default: throw new ArgumentException($"unsupported 'where': {where.GetType().Name}");
        }
    }

    /// <summary>
    /// Teleport a character (default: the controlled one on the client; on the server pass who) to a target:
    /// Vector2 world position, Item / Character / Hull / any Entity, or a query string (item identifier/ID, "char:name").
    /// The client camera jumps along. In multiplayer, positions are server-authoritative: teleport on the server side.
    /// </summary>
    public static string TeleportTo(object target, object who = null)
    {
#if CLIENT
        Character c = who == null ? Character.Controlled ?? throw new InvalidOperationException("no controlled character") : Char(who);
        if (GameMain.Client != null) { throw new InvalidOperationException("multiplayer client: positions come from the server; call P.TeleportTo on the server side"); }
#else
        Character c = Char(who ?? throw new ArgumentException("server: pass who (character or client name)"));
#endif
        Vector2 pos = target switch
        {
            Vector2 v => v,
            Hull h => h.WorldPosition,
            Entity e => e.WorldPosition,
            string s when s.StartsWith("char:", StringComparison.OrdinalIgnoreCase) => Char(s.Substring(5)).WorldPosition,
            _ => Item(target).WorldPosition,
        };
        c.TeleportTo(pos);
        c.AnimController.ResetPullJoints();
#if CLIENT
        if (c == Character.Controlled && Screen.Selected?.Cam is Camera cam)
        {
            cam.Position = pos;
            cam.UpdateTransform(interpolate: false);
        }
#endif
        return $"{c.Name} -> {pos.X:0},{pos.Y:0} (hull {c.CurrentHull?.DisplayName.Value ?? "none"})";
    }

    /// <summary>
    /// End the round the right way for this side: single player = GameSession.EndRound (toMenu: then main menu);
    /// multiplayer client = ask the server ("endround" console command, needs permission); server = P.ServerEndRound().
    /// </summary>
    public static object EndRound(bool toMenu = false)
    {
#if CLIENT
        if (GameMain.Client != null)
        {
            GameMain.Client.SendConsoleCommand("endround");
            return "asked the server to end the round (endround)";
        }
        if (GameMain.GameSession?.IsRunning == true)
        {
            if (GameMain.GameSession.Campaign != null) { EPProbe.TestSaves.RequireTestSession(); }
            GameMain.GameSession.EndRound("");
        }
        if (toMenu) { return QuitToMenu(); }
        return "round ended";
#else
        return ServerEndRound();
#endif
    }

    // ---------- every frame ----------

    /// <summary>
    /// Call <paramref name="func"/> every update tick for <paramref name="frames"/> ticks or <paramref name="seconds"/>
    /// (default 5 s, at most 600 s) and record its results (as JSON, never live objects): null results are skipped,
    /// unchanged results too (distinct). Read with P.Watch(id) or GET /watch?id=. The delegate is dropped when it ends,
    /// so nothing keeps the eval (or a plugin it uses) alive. Returns the watcher id.
    /// Example: P.EveryFrame(() => GUI.messages.Select(m => m.Text).ToList(), seconds: 5)
    /// </summary>
    public static int EveryFrame(Func<object> func, int frames = 0, double seconds = 0, string name = null, bool distinct = true, bool keepNull = false, int max = 2000, int depth = 2) =>
        FrameTasks.AddWatcher(func, frames, seconds, name, distinct, keepNull, max, depth).Id;

    /// <summary>Records of a watcher (by id, or name: latest with that name). last &gt; 0: only the last N.</summary>
    public static JsonObject Watch(object idOrName, int last = 0)
    {
        FrameTasks.Watcher w = idOrName is string s ? FrameTasks.Find(s) : FrameTasks.Find(Convert.ToInt32(idOrName));
        return w == null ? new JsonObject { ["error"] = $"no watcher {idOrName}" } : FrameTasks.Describe(w, true, last);
    }

    public static bool StopWatch(int id) => FrameTasks.Stop(id);

    /// <summary>Stop all watchers (they keep their records).</summary>
    public static List<string> StopAll() => FrameTasks.StopWhere(_ => true, "stopped by P.StopAll");

    // ---------- misc ----------

    /// <summary>Current screen hint/notification texts (GUI.AddMessage), e.g. inside P.EveryFrame.</summary>
#if CLIENT
    public static List<string> Messages() => GUI.messages.Select(m => m.Text).ToList();

    /// <summary>Close all message boxes (round summary, verification prompts, ...). Returns their texts.</summary>
    public static List<string> CloseMessageBoxes()
    {
        var texts = GUIMessageBox.MessageBoxes.Select(m => (m as GUIMessageBox)?.Text?.Text.SanitizedValue ?? m.UserData?.ToString() ?? m.GetType().Name).ToList();
        GUIMessageBox.CloseAll();
        GUIMessageBox.MessageBoxes.Clear();
        return texts;
    }

    /// <summary>Screen position (game pixels) of a world position / entity, as /input uses it.</summary>
    public static Vector2 ToScreen(object target)
    {
        Camera cam = Screen.Selected?.Cam ?? throw new InvalidOperationException("no camera on this screen");
        Vector2 world = target switch
        {
            Vector2 v => v,
            Entity e => e.WorldPosition,
            _ => Item(target).WorldPosition,
        };
        return cam.WorldToScreen(world);
    }
#endif
}
