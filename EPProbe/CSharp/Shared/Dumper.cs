using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Barotrauma;

namespace EPProbe;

/// <summary>
/// Turns arbitrary objects into bounded JSON. Game objects (Item, Character, ...) are huge cyclic graphs,
/// so only "plain" types are expanded: anonymous types, records/tuples, types from eval snippets, dictionaries, sequences.
/// Everything else is shown as ToString() plus a few identifying properties.
/// </summary>
public static class Dumper
{
    public const int MaxItems = 200;

    public static JsonNode Dump(object value, int depth)
    {
        switch (value)
        {
            case null: return null;
            case JsonNode node: return node.DeepClone();
            case string s: return s;
            case bool b: return b;
            case char c: return c.ToString();
            case Enum e: return e.ToString();
            case byte or sbyte or short or ushort or int or uint or long: return JsonValue.Create(Convert.ToInt64(value));
            case ulong ul: return ul;
            case float f: return float.IsFinite(f) ? f : f.ToString();
            case double d: return double.IsFinite(d) ? d : d.ToString();
            case decimal m: return m;
            case Identifier id: return id.Value;
            case LocalizedString ls: return ls.Value;
            case Type t: return t.FullName;
            case MemberInfo mi: return $"{mi.DeclaringType?.FullName}.{mi.Name}";
            case Exception ex: return ex.ToString();
        }

        Type type = value.GetType();
        if (depth <= 0) { return Short(value); }

        if (value is IDictionary dict)
        {
            var o = new JsonObject();
            int n = 0;
            foreach (DictionaryEntry kv in dict)
            {
                if (n++ >= MaxItems) { o["…"] = $"{dict.Count} entries"; break; }
                string key = kv.Key?.ToString() ?? "null";
                while (o.ContainsKey(key)) { key += "'"; }
                o[key] = Dump(kv.Value, depth - 1);
            }
            return o;
        }
        if (value is IEnumerable seq && !IsGameEntity(type))
        {
            var arr = new JsonArray();
            int n = 0;
            foreach (object item in seq)
            {
                if (n++ >= MaxItems) { arr.Add((JsonNode)$"… (more than {MaxItems})"); break; }
                arr.Add(Dump(item, depth - 1));
            }
            return arr;
        }
        if (IsPlain(type))
        {
            var o = new JsonObject();
            foreach (PropertyInfo p in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (p.GetIndexParameters().Length > 0) { continue; }
                o[p.Name] = SafeGet(() => p.GetValue(value), depth);
            }
            foreach (FieldInfo f in type.GetFields(BindingFlags.Instance | BindingFlags.Public))
            {
                o[f.Name] = SafeGet(() => f.GetValue(value), depth);
            }
            return o;
        }
        return Short(value);
    }

    private static JsonNode SafeGet(Func<object> get, int depth)
    {
        try { return Dump(get(), depth - 1); }
        catch (Exception e) { return $"<{e.GetType().Name}: {e.Message}>"; }
    }

    private static bool IsGameEntity(Type t) => typeof(Entity).IsAssignableFrom(t);

    private static bool IsPlain(Type t)
    {
        if (t.IsDefined(typeof(CompilerGeneratedAttribute), false)) { return true; } // anonymous types
        if (t.FullName != null && t.FullName.StartsWith("System.ValueTuple", StringComparison.Ordinal)) { return true; }
        if (t.FullName != null && t.FullName.StartsWith("System.Tuple", StringComparison.Ordinal)) { return true; }
        if (t.GetMethod("<Clone>$") != null) { return true; } // records
        if (t.Assembly.GetName().Name?.StartsWith(ProbeIdentity.SnippetAssemblyPrefix, StringComparison.Ordinal) == true) { return true; }
        return false;
    }

    private static JsonNode Short(object value)
    {
        string text;
        try { text = value.ToString(); }
        catch (Exception e) { text = $"<ToString threw {e.GetType().Name}>"; }
        switch (value)
        {
            case Item item:
                return new JsonObject
                {
                    ["type"] = "Item", ["id"] = item.ID, ["identifier"] = item.Prefab.Identifier.Value,
                    ["container"] = item.Container?.Prefab.Identifier.Value, ["worldPosition"] = item.WorldPosition.ToString(),
                    ["removed"] = item.Removed,
                };
            case Character c:
                return new JsonObject
                {
                    ["type"] = "Character", ["id"] = c.ID, ["name"] = c.Name, ["species"] = c.SpeciesName.Value,
                    ["dead"] = c.IsDead, ["worldPosition"] = c.WorldPosition.ToString(), ["removed"] = c.Removed,
                };
            case Entity ent:
                return new JsonObject { ["type"] = ent.GetType().Name, ["id"] = ent.ID, ["text"] = text, ["removed"] = ent.Removed };
            default:
                return text;
        }
    }
}
