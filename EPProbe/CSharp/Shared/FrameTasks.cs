using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EPProbe;

/// <summary>
/// Work that runs every update tick on the main thread (post-update hook):
/// - watchers (P.EveryFrame): call a function each frame for a limited time and record its results as JSON, so short-lived
///   things (a 3-second screen hint, a value that flickers) can be read afterwards. Results are stored as JSON only, never
///   as live objects. When a watcher ends its delegate is dropped, so the eval snippet (and any plugin it references) can unload.
/// - jobs: EPProbe's own multi-frame procedures (campaign fixtures, level transitions) that wait for loading etc.
/// Everything here lives on the main thread; HTTP routes read it through the main-thread queue.
/// </summary>
internal static class FrameTasks
{
    public const double MaxWatchSeconds = 600;
    private const int MaxFinishedKept = 50;
    private const int MaxErrors = 10;

    internal sealed class Watcher
    {
        public int Id;
        public string Name;
        public Func<object> Func;
        public string Source;               // declaring assembly of the delegate (eval snippet name or plugin)
        public Assembly SourceAssembly;     // dropped with Func
        public int Depth;
        public bool Distinct;
        public bool KeepNull;
        public int MaxRecords;
        public long StartTick;
        public long EndTick;                // update ticks; 0 = by time only
        public double EndSeconds;
        public readonly Stopwatch Watch = Stopwatch.StartNew();
        public long Calls;
        public int Errors;
        public string LastJson;
        public readonly List<JsonObject> Records = new List<JsonObject>();
        public bool Finished;
        public string EndReason;
        public int Dropped;
    }

    internal sealed class Job
    {
        public int Id;
        public string Name;
        public IEnumerator<object> Steps;
        public readonly Stopwatch Watch = Stopwatch.StartNew();
        public readonly List<string> Log = new List<string>();
        public string State = "running";
        public object Result;               // live object only while running; replaced by ResultJson when the job ends
        public JsonNode ResultJson;
        public string Error;
        public double WaitUntil;            // job-local seconds
        public Func<bool> WaitFor;
        public double WaitForDeadline;
        public string WaitForWhat;
    }

    /// <summary>Yield this from a job step to wait some seconds.</summary>
    internal sealed record Delay(double Seconds);

    /// <summary>Yield this from a job step to set the job's result.</summary>
    internal sealed record JobResult(object Value);

    /// <summary>Yield this from a job step to wait until a condition holds (throws TimeoutException after Timeout seconds).</summary>
    internal sealed record Until(string What, Func<bool> Condition, double Timeout);

    private static readonly List<Watcher> watchers = new List<Watcher>();
    private static readonly List<Watcher> finished = new List<Watcher>();
    private static readonly List<Job> jobs = new List<Job>();
    private static int nextId = 1;
    private static long tick;

    public static long Tick => tick;

    // ---------- watchers ----------

    public static Watcher AddWatcher(Func<object> func, int frames, double seconds, string name, bool distinct, bool keepNull, int maxRecords, int depth)
    {
        if (func == null) { throw new ArgumentNullException(nameof(func)); }
        if (frames <= 0 && seconds <= 0) { seconds = 5; }
        seconds = Math.Min(seconds, MaxWatchSeconds);
        frames = (int)Math.Min(frames, MaxWatchSeconds * 120);
        Assembly src = func.Method.Module.Assembly;
        var w = new Watcher
        {
            Id = nextId++,
            Name = name ?? $"watch{nextId - 1}",
            Func = func,
            SourceAssembly = src,
            Source = src.GetName().Name,
            Depth = Math.Clamp(depth, 0, 6),
            Distinct = distinct,
            KeepNull = keepNull,
            MaxRecords = Math.Clamp(maxRecords, 1, 100000),
            StartTick = tick,
            EndTick = frames > 0 ? tick + frames : 0,
            // frames only: still capped by MaxWatchSeconds of wall time
            EndSeconds = seconds > 0 ? seconds : MaxWatchSeconds,
        };
        watchers.Add(w);
        return w;
    }

    public static Watcher Find(int id) => watchers.FirstOrDefault(w => w.Id == id) ?? finished.FirstOrDefault(w => w.Id == id);

    public static Watcher Find(string name) =>
        watchers.LastOrDefault(w => w.Name == name) ?? finished.LastOrDefault(w => w.Name == name);

    public static bool Stop(int id, string reason = "stopped")
    {
        Watcher w = watchers.FirstOrDefault(x => x.Id == id);
        if (w == null) { return false; }
        Finish(w, reason);
        return true;
    }

    /// <summary>Stop watchers whose delegate comes from one of these assemblies (or all when null). Returns their names.</summary>
    public static List<string> StopWhere(Func<Watcher, bool> predicate, string reason)
    {
        var stopped = watchers.Where(predicate).ToList();
        foreach (Watcher w in stopped) { Finish(w, reason); }
        return stopped.Select(w => $"#{w.Id} {w.Name} ({w.Source})").ToList();
    }

    public static IReadOnlyList<Watcher> ActiveWatchers => watchers;

    private static void Finish(Watcher w, string reason)
    {
        w.Finished = true;
        w.EndReason = reason;
        w.Watch.Stop();
        w.Func = null;              // release the snippet / plugin
        w.SourceAssembly = null;
        watchers.Remove(w);
        finished.Add(w);
        while (finished.Count > MaxFinishedKept) { finished.RemoveAt(0); }
    }

    public static JsonObject Describe(Watcher w, bool withRecords, int last = 0)
    {
        var o = new JsonObject
        {
            ["id"] = w.Id,
            ["name"] = w.Name,
            ["source"] = w.Source,
            ["active"] = !w.Finished,
            ["endReason"] = w.EndReason,
            ["calls"] = w.Calls,
            ["errors"] = w.Errors,
            ["seconds"] = Math.Round(w.Watch.Elapsed.TotalSeconds, 2),   // the stopwatch stops when the watcher ends
            ["recordCount"] = w.Records.Count,
        };
        if (w.Dropped > 0) { o["droppedAfterMax"] = w.Dropped; }
        if (withRecords)
        {
            IEnumerable<JsonObject> recs = last > 0 ? w.Records.Skip(Math.Max(0, w.Records.Count - last)) : w.Records;
            o["records"] = new JsonArray(recs.Select(r => (JsonNode)r.DeepClone()).ToArray());
        }
        return o;
    }

    public static JsonObject List() => new JsonObject
    {
        ["active"] = new JsonArray(watchers.Select(w => (JsonNode)Describe(w, false)).ToArray()),
        ["finished"] = new JsonArray(finished.Select(w => (JsonNode)Describe(w, false)).ToArray()),
        ["jobs"] = new JsonArray(jobs.Select(j => (JsonNode)Describe(j)).ToArray()),
    };

    private static void RunWatchers()
    {
        for (int i = watchers.Count - 1; i >= 0; i--)
        {
            Watcher w = watchers[i];
            if ((w.EndTick > 0 && tick >= w.EndTick) || w.Watch.Elapsed.TotalSeconds >= w.EndSeconds)
            {
                Finish(w, "expired");
                continue;
            }
            object value;
            try
            {
                value = w.Func();
                w.Calls++;
            }
            catch (Exception e)
            {
                w.Calls++;
                w.Errors++;
                Record(w, new JsonObject { ["error"] = (e is TargetInvocationException t ? t.InnerException ?? e : e).Message });
                if (w.Errors >= MaxErrors) { Finish(w, $"{MaxErrors} errors"); }
                continue;
            }
            if (value == null && !w.KeepNull) { continue; }
            JsonNode json;
            try { json = Dumper.Dump(value, w.Depth); }
            catch (Exception e) { json = "dump failed: " + e.Message; }
            string text = json?.ToJsonString() ?? "null";
            if (w.Distinct && text == w.LastJson) { continue; }
            w.LastJson = text;
            Record(w, new JsonObject { ["value"] = json });
        }
    }

    private static void Record(Watcher w, JsonObject rec)
    {
        if (w.Records.Count >= w.MaxRecords) { w.Dropped++; return; }
        rec["frame"] = tick - w.StartTick;
        rec["t"] = Math.Round(w.Watch.Elapsed.TotalSeconds, 3);
        w.Records.Add(rec);
    }

    // ---------- jobs ----------

    public static Job StartJob(string name, IEnumerable<object> steps)
    {
        var j = new Job { Id = nextId++, Name = name };
        j.Steps = steps.GetEnumerator();
        jobs.Add(j);
        while (jobs.Count > 30)
        {
            Job old = jobs.FirstOrDefault(x => x.State != "running");
            if (old == null) { break; }
            jobs.Remove(old);
        }
        return j;
    }

    public static Job FindJob(int id) => jobs.FirstOrDefault(j => j.Id == id);

    public static Job LastJob(string name = null) => jobs.LastOrDefault(j => name == null || j.Name == name);

    public static IEnumerable<Job> RunningJobs => jobs.Where(j => j.State == "running");

    public static JsonObject Describe(Job j) => new JsonObject
    {
        ["id"] = j.Id,
        ["name"] = j.Name,
        ["state"] = j.State,
        ["seconds"] = Math.Round(j.Watch.Elapsed.TotalSeconds, 1),
        ["waitingFor"] = j.State == "running" ? j.WaitForWhat : null,
        ["error"] = j.Error,
        ["result"] = j.Result != null ? Dumper.Dump(j.Result, 3) : j.ResultJson?.DeepClone(),
        ["log"] = new JsonArray(j.Log.Select(l => (JsonNode)l).ToArray()),
    };

    public static void CancelJob(Job j, string reason)
    {
        if (j.State != "running") { return; }
        j.State = "cancelled";
        j.Error = reason;
        try { j.Steps.Dispose(); } catch (Exception) { }
        Release(j);
    }

    /// <summary>
    /// A finished job keeps only strings/JSON: the iterator (its locals: sessions, items, characters, GameClient...), the wait
    /// condition and the live result object would otherwise stay reachable from this static list (up to 30 jobs).
    /// </summary>
    private static void Release(Job j)
    {
        if (j.Result != null)
        {
            try { j.ResultJson = Dumper.Dump(j.Result, 3); }
            catch (Exception e) { j.ResultJson = JsonValue.Create("result not serializable: " + e.Message); }
        }
        j.Result = null;
        j.Steps = Enumerable.Empty<object>().GetEnumerator();
        j.WaitFor = null;
    }

    private static void RunJobs()
    {
        foreach (Job j in jobs.ToArray())
        {
            if (j.State != "running") { continue; }
            double now = j.Watch.Elapsed.TotalSeconds;
            if (now < j.WaitUntil) { continue; }
            if (j.WaitFor != null)
            {
                bool ok;
                try { ok = j.WaitFor(); }
                catch (Exception) { ok = false; }
                if (!ok)
                {
                    if (now > j.WaitForDeadline) { Fail(j, new TimeoutException($"timed out waiting for {j.WaitForWhat}")); }
                    continue;
                }
                j.Log.Add($"{now:0.0}s {j.WaitForWhat}: ok");
                j.WaitFor = null;
                j.WaitForWhat = null;
            }
            try
            {
                if (!j.Steps.MoveNext())
                {
                    j.State = "done";
                    try { j.Steps.Dispose(); } catch (Exception) { }
                    Release(j);
                    ProbePlugin.Console.NewMessage($"job #{j.Id} {j.Name} done", Color.Magenta);
                    continue;
                }
                switch (j.Steps.Current)
                {
                    case Delay d:
                        j.WaitUntil = now + d.Seconds;
                        break;
                    case Until u:
                        j.WaitFor = u.Condition;
                        j.WaitForWhat = u.What;
                        j.WaitForDeadline = now + u.Timeout;
                        break;
                    case JobResult r:
                        j.Result = r.Value;
                        break;
                    case string line:
                        j.Log.Add($"{now:0.0}s {line}");
                        break;
                    default:
                        break;
                }
            }
            catch (Exception e)
            {
                Fail(j, e);
            }
        }
    }

    private static void Fail(Job j, Exception e)
    {
        j.State = "failed";
        j.Error = e.Message;
        ProbePlugin.Console.NewMessage($"job #{j.Id} {j.Name} failed: {e.Message}", Color.Magenta);
        try { j.Steps.Dispose(); } catch (Exception) { }
        Release(j);
    }

    // ---------- hook ----------

    public static void Update()
    {
        tick++;
        if (watchers.Count > 0) { RunWatchers(); }
        if (jobs.Count > 0) { RunJobs(); }
    }

    public static void Clear()
    {
        foreach (Watcher w in watchers.ToArray()) { Finish(w, ProbeIdentity.Name + " unloaded"); }
        foreach (Job j in jobs) { CancelJob(j, ProbeIdentity.Name + " unloaded"); }
        watchers.Clear();
        finished.Clear();
        jobs.Clear();
    }
}
