#if SERVER
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace EPProbe;

/// <summary>
/// EP server only: a flooding stress scene for the Hull/Gap batch, and an offline serial-vs-parallel comparison.
/// Both refuse to run outside a probe-started sandbox round (P.ServerStartSandbox: the server guard is active).
/// </summary>
internal static class EPScene
{
    private static string Refuse(bool spawnsSubs)
    {
        GameServer server = GameMain.Server;
        if (server == null) { return "server only"; }
        if (!server.GameStarted || GameMain.GameSession?.IsRunning != true) { return "no round is running"; }
        if (!ServerGuard.Suppressing) { return "not a probe-started test round: start one with P.ServerStartSandbox()"; }
        if (GameMain.GameSession.GameMode is CampaignMode) { return "refusing in a campaign (also a test campaign): use a sandbox round"; }
        if (spawnsSubs && server.ConnectedClients.Count > 0) { return "clients are connected: extra submarines are not synced to clients"; }
        return null;
    }

    /// <summary>
    /// Make the Hull/Gap batch have work: optionally load extra copies of a submarine next to the main sub, freeze all
    /// submarines in place, open doors, breach a fraction of the wall sections (creates gaps to the outside and between
    /// rooms) and fill the hulls with water. Main thread.
    /// </summary>
    public static JsonObject Stress(int extraSubs, float flood, float breach, bool openDoors, bool freeze, string subName)
    {
        if (Refuse(extraSubs > 0) is string why) { return new JsonObject { ["ok"] = false, ["error"] = why }; }
        Submarine main = Submarine.MainSub;
        if (main == null) { return new JsonObject { ["ok"] = false, ["error"] = "no main submarine" }; }
        int gapsBefore = Gap.GapList.Count;
        int hullsBefore = Hull.HullList.Count;

        // Every loaded submarine: player subs, and in a sandbox also the level's ruins, wrecks, beacon and outposts.
        var targets = new HashSet<Submarine>(Submarine.Loaded);
        var spawned = new JsonArray();
        if (extraSubs > 0)
        {
            SubmarineInfo info = subName == null ? main.Info
                : SubmarineInfo.SavedSubmarines.FirstOrDefault(s => s.Name.Equals(subName, StringComparison.OrdinalIgnoreCase) || s.DisplayName.Value.Equals(subName, StringComparison.OrdinalIgnoreCase));
            if (info == null) { return new JsonObject { ["ok"] = false, ["error"] = $"submarine '{subName}' not found in SubmarineInfo.SavedSubmarines" }; }
            for (int k = 1; k <= Math.Min(extraSubs, 32); k++)
            {
                // In a row to the right of everything loaded so far (also over repeated calls), at the main sub's depth.
                float right = Submarine.Loaded.Max(s => s.WorldPosition.X + s.Borders.Width / 2f);
                Submarine sub = Submarine.Load(info, unloadPrevious: false);
                sub.SetPosition(new Vector2(right + 2000f + sub.Borders.Width / 2f, main.WorldPosition.Y));
                targets.Add(sub);
                spawned.Add((JsonNode)$"{sub.Info.Name} #{sub.ID} at {sub.WorldPosition}");
            }
        }

        int frozen = 0;
        if (freeze)
        {
            foreach (Submarine sub in targets)
            {
                if (sub.PhysicsBody != null && sub.PhysicsBody.BodyType != BodyType.Static)
                {
                    sub.PhysicsBody.LinearVelocity = Vector2.Zero;
                    sub.PhysicsBody.BodyType = BodyType.Static;
                    frozen++;
                }
            }
        }

        int doors = 0;
        if (openDoors)
        {
            foreach (Item item in Item.ItemList.ToList())
            {
                if (!targets.Contains(item.Submarine) || item.GetComponent<Door>() is not Door door || door.IsOpen) { continue; }
                door.TrySetState(open: true, isNetworkMessage: false, sendNetworkMessage: false);
                doors++;
            }
        }

        int sections = 0, breached = 0;
        if (breach > 0)
        {
            foreach (Structure wall in Structure.WallList.ToList())
            {
                if (!targets.Contains(wall.Submarine) || !wall.HasBody || wall.Prefab.Platform || wall.Indestructible) { continue; }
                for (int i = 0; i < wall.SectionCount; i++)
                {
                    sections++;
                    // Deterministic selection: the same scene for the same submarine and fraction.
                    if (((wall.ID * 7919 + i * 104729) & 0x3FF) >= breach * 1024f) { continue; }
                    if (wall.SectionIsLeaking(i)) { continue; }
                    wall.SetDamage(i, wall.MaxHealth, createNetworkEvent: false, isNetworkEvent: false, createExplosionEffect: false);
                    breached++;
                }
            }
        }

        int flooded = 0;
        if (flood > 0)
        {
            foreach (Hull hull in Hull.HullList)
            {
                if (!targets.Contains(hull.Submarine)) { continue; }
                hull.WaterVolume = hull.Volume * Math.Min(flood, Hull.MaxCompress);
                flooded++;
            }
        }

        return new JsonObject
        {
            ["submarines"] = new JsonArray(targets.Select(s => (JsonNode)$"{s.Info.Name} #{s.ID}").ToArray()),
            ["spawned"] = spawned,
            ["frozen"] = frozen,
            ["doorsOpened"] = doors,
            ["wallSections"] = sections,
            ["sectionsBreached"] = breached,
            ["hullsFlooded"] = flooded,
            ["hulls"] = $"{hullsBefore} -> {Hull.HullList.Count}",
            ["gaps"] = $"{gapsBefore} -> {Gap.GapList.Count}",
            ["workloadNow"] = EPParallel.Workload(),
            ["thresholds"] = EPParallel.ThresholdsJson(),
            ["note"] = "the automatic paths decide per update step; measure with GET /ep/window. Pending flood sources build up over a few seconds (lethal pressure).",
        };
    }

    // ---- serial vs parallel ----

    private sealed class Snapshot
    {
        public readonly List<(object Owner, FieldInfo Field, object Value)> Values = new List<(object, FieldInfo, object)>();
    }

    private static readonly Dictionary<Type, FieldInfo[]> fieldCache = new Dictionary<Type, FieldInfo[]>();
    private static readonly MethodInfo containsRefs = typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.IsReferenceOrContainsReferences));

    private static FieldInfo[] Fields(Type t)
    {
        if (fieldCache.TryGetValue(t, out FieldInfo[] f)) { return f; }
        f = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(x => Copyable(x.FieldType)).ToArray();
        fieldCache[t] = f;
        return f;
    }

    private static bool Copyable(Type t)
    {
        if (t.IsArray) { Type e = t.GetElementType(); return t.GetArrayRank() == 1 && (e.IsPrimitive || e.IsEnum); }
        return t.IsValueType && !(bool)containsRefs.MakeGenericMethod(t).Invoke(null, null);
    }

    /// <summary>Every value-type and primitive-array field declared by Hull and Gap (water, waves, pressure, oxygen, flow,
    /// update counters, timers ...).</summary>
    private static Snapshot Take(List<Hull> hulls, List<Gap> gaps)
    {
        var s = new Snapshot();
        foreach (object o in hulls.Cast<object>().Concat(gaps))
        {
            foreach (FieldInfo f in Fields(o is Hull ? typeof(Hull) : typeof(Gap)))
            {
                object v = f.GetValue(o);
                s.Values.Add((o, f, v is Array a ? a.Clone() : v));
            }
        }
        return s;
    }

    private static void Restore(Snapshot s)
    {
        foreach (var (owner, field, value) in s.Values)
        {
            if (value is Array saved && field.GetValue(owner) is Array current && current.Length == saved.Length && current.GetType() == saved.GetType())
            {
                Array.Copy(saved, current, saved.Length);
            }
            else
            {
                field.SetValue(owner, value is Array a ? a.Clone() : value);
            }
        }
    }

    private static string Label(object o) => o is Hull h ? $"Hull #{h.ID}" : o is Gap g ? $"Gap #{g.ID}" : o.ToString();

    private static bool Same(object a, object b)
    {
        if (a is Array x && b is Array y)
        {
            if (x.Length != y.Length) { return false; }
            return StructuralComparisons.StructuralEqualityComparer.Equals(x, y);
        }
        return Equals(a, b);
    }

    private static JsonObject Diff(Snapshot a, Snapshot b, int maxListed)
    {
        int fields = 0, different = 0;
        var owners = new HashSet<object>();
        var listed = new JsonArray();
        for (int i = 0; i < a.Values.Count; i++)
        {
            fields++;
            if (Same(a.Values[i].Value, b.Values[i].Value)) { continue; }
            different++;
            owners.Add(a.Values[i].Owner);
            if (listed.Count < maxListed)
            {
                listed.Add((JsonNode)$"{Label(a.Values[i].Owner)}.{a.Values[i].Field.Name}: {Show(a.Values[i].Value)} vs {Show(b.Values[i].Value)}");
            }
        }
        return new JsonObject
        {
            ["fieldsCompared"] = fields,
            ["fieldsDifferent"] = different,
            ["entitiesDifferent"] = owners.Count,
            ["firstDifferences"] = listed,
        };
    }

    private static string Show(object v) => v is float[] f ? $"float[{f.Length}] sum={f.Sum():R}" : v is Array a ? $"{a.GetType().Name}[{a.Length}]" : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);

    private static double TotalWater(List<Hull> hulls) => hulls.Sum(h => (double)h.WaterVolume);

    /// <summary>
    /// Offline comparison inside one main-thread call: from the same starting state, run `steps` update steps of the
    /// water simulation (hulls, then gaps in a fixed per-step order) once through the serial loops of
    /// MapEntity.UpdateAll and once through HullGapUpdateBatch with checkWorkload=false, then compare every
    /// value field of every Hull and Gap. The serial run is done twice to show the harness itself is deterministic.
    /// The world is restored to the starting state afterwards (only Hull/Gap value fields; see docs/EP.md for limits).
    /// </summary>
    public static JsonObject Compare(int steps, int seed)
    {
        if (Refuse(false) is string why) { return new JsonObject { ["ok"] = false, ["error"] = why }; }
        steps = Math.Clamp(steps, 1, 600);
        List<Hull> hulls = Hull.HullList;
        List<Gap> gaps = Gap.GapList;
        int hullCount = hulls.Count, gapCount = gaps.Count;
        float dt = (float)Timing.Step;
        var orders = new List<int[]>();
        var rng = new Random(seed);
        for (int s = 0; s < steps; s++)
        {
            int[] order = Enumerable.Range(0, gapCount).ToArray();
            for (int i = order.Length - 1; i > 0; i--) { int j = rng.Next(i + 1); (order[i], order[j]) = (order[j], order[i]); }
            orders.Add(order);
        }

        Snapshot start = Take(hulls, gaps);
        double water0 = TotalWater(hulls);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        RunSerial(hulls, gaps, orders, dt);
        double serialMs = sw.Elapsed.TotalMilliseconds;
        Snapshot serial = Take(hulls, gaps);
        double waterSerial = TotalWater(hulls);
        Restore(start);

        RunSerial(hulls, gaps, orders, dt);
        Snapshot serial2 = Take(hulls, gaps);
        Restore(start);

        int hullParallel = 0, gapParallel = 0;
        EPParallel.Suspended = true;
        sw.Restart();
        try
        {
            HullGapUpdateBatch batch = MapEntity.hullGapUpdateBatch;
            foreach (int[] order in orders)
            {
                if (batch.TryUpdateHulls(hulls, gaps, dt, null, checkWorkload: false)) { hullParallel++; }
                else { foreach (Hull h in hulls) { h.Update(dt, null); } }
                if (batch.TryUpdate(hulls, gaps, dt, order, checkWorkload: false)) { gapParallel++; }
                else { SerialGaps(gaps, order, dt); }
            }
        }
        finally { EPParallel.Suspended = false; }
        double parallelMs = sw.Elapsed.TotalMilliseconds;
        Snapshot parallel = Take(hulls, gaps);
        double waterParallel = TotalWater(hulls);
        Restore(start);
        Snapshot restored = Take(hulls, gaps);

        bool listsChanged = hulls.Count != hullCount || gaps.Count != gapCount;
        JsonObject harness = Diff(serial, serial2, 5);
        JsonObject result = Diff(serial, parallel, 20);
        JsonObject moved = Diff(start, serial, 3);
        bool identical = result["fieldsDifferent"].GetValue<int>() == 0;
        return new JsonObject
        {
            ["steps"] = steps,
            ["seed"] = seed,
            ["hulls"] = hullCount,
            ["gaps"] = gapCount,
            ["parallelSteps"] = new JsonObject { ["hull"] = hullParallel, ["gap"] = gapParallel },
            ["totalWater"] = new JsonObject { ["start"] = Math.Round(water0, 3), ["serial"] = Math.Round(waterSerial, 3), ["parallel"] = Math.Round(waterParallel, 3) },
            ["ms"] = new JsonObject { ["serial"] = Math.Round(serialMs, 2), ["batch"] = Math.Round(parallelMs, 2) },
            ["computeLanes"] = EPThreads.ComputeLanes(),
            ["sceneChanged"] = moved,
            ["harnessDeterministic"] = harness["fieldsDifferent"].GetValue<int>() == 0,
            ["harness"] = harness,
            ["serialVsParallel"] = result,
            ["identical"] = identical,
            ["restored"] = Diff(start, restored, 3)["fieldsDifferent"].GetValue<int>() == 0,
            ["listsChanged"] = listsChanged,
            ["verdict"] = hullParallel + gapParallel == 0 ? "INCONCLUSIVE: the batch never took the parallel path"
                : identical ? "IDENTICAL" : "DIFFERENT",
        };
    }

    private static void RunSerial(List<Hull> hulls, List<Gap> gaps, List<int[]> orders, float dt)
    {
        foreach (int[] order in orders)
        {
            // Same as MapEntity.UpdateAll when the batch declines.
            foreach (Hull h in hulls) { h.Update(dt, null); }
            SerialGaps(gaps, order, dt);
        }
    }

    private static void SerialGaps(List<Gap> gaps, int[] order, float dt)
    {
        foreach (Gap g in gaps) { g.ResetWaterFlowThisFrame(); }
        var snapshot = order.Select(i => gaps[i]).ToList();
        foreach (Gap g in snapshot) { g.Update(dt, null); }
    }
}
#endif
