using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Barotrauma;

namespace EPProbe;

/// <summary>
/// Ring buffer of console messages with increasing sequence numbers. Thread safe.
/// Optional capture filters (/logconfig): keep only messages containing one of Keep, drop messages containing one of Drop
/// (errors are always kept), and tee every message (unfiltered) to a file. Filtered-out messages still consume no seq.
/// </summary>
internal sealed class LogBuffer
{
    internal readonly record struct Entry(long Seq, string Time, string Text, string Color, bool IsError, bool IsCommand);

    private readonly Entry[] entries;
    private long nextSeq = 1;
    private readonly object sync = new object();

    private string[] keep = Array.Empty<string>();
    private string[] drop = Array.Empty<string>();
    private string teePath;
    private System.IO.StreamWriter tee;
    private long filteredOut;

    public LogBuffer(int capacity) { entries = new Entry[capacity]; }

    public int Capacity => entries.Length;

    public long LastSeq { get { lock (sync) { return nextSeq - 1; } } }

    private static readonly System.Text.RegularExpressions.Regex Markup = new System.Text.RegularExpressions.Regex("‖color:[^‖]*‖", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Removes the game's rich-text color tags (added e.g. by AddContentPackageInfoToMessage).</summary>
    private static string StripMarkup(string text) => text == null ? null : Markup.Replace(text, "");

    private static bool ContainsAny(string text, string[] needles)
    {
        if (text == null) { return false; }
        foreach (string n in needles) { if (text.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0) { return true; } }
        return false;
    }

    public void Add(ColoredText msg)
    {
        string text = StripMarkup(msg.Text);
        lock (sync)
        {
            if (tee != null)
            {
                try { tee.WriteLine($"{msg.Time} {(msg.IsError ? "ERROR " : "")}{text}"); }
                catch (Exception) { CloseTee(); }
            }
            if (!msg.IsError)
            {
                if ((keep.Length > 0 && !ContainsAny(text, keep)) || (drop.Length > 0 && ContainsAny(text, drop)))
                {
                    filteredOut++;
                    return;
                }
            }
            long seq = nextSeq++;
            entries[seq % entries.Length] = new Entry(seq, msg.Time, text, $"#{msg.Color.R:X2}{msg.Color.G:X2}{msg.Color.B:X2}", msg.IsError, msg.IsCommand);
        }
    }

    /// <summary>Change the capture filters. null = leave as is; "" = clear. Several needles separated by '|'.</summary>
    public void Configure(string keepSpec, string dropSpec, string filePath, bool closeFile)
    {
        static string[] Split(string spec) => spec.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lock (sync)
        {
            if (keepSpec != null) { keep = Split(keepSpec); }
            if (dropSpec != null) { drop = Split(dropSpec); }
            if (closeFile) { CloseTee(); }
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                CloseTee();
                string full = System.IO.Path.GetFullPath(filePath);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full));
                tee = new System.IO.StreamWriter(full, append: true, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
                teePath = full;
            }
        }
    }

    private void CloseTee()
    {
        try { tee?.Dispose(); } catch (Exception) { }
        tee = null;
        teePath = null;
    }

    public void Close() { lock (sync) { CloseTee(); } }

    public object Config()
    {
        lock (sync)
        {
            return new
            {
                capacity = entries.Length,
                lastSeq = nextSeq - 1,
                keep = keep,
                drop = drop,
                file = teePath,
                filteredOut,
                note = "errors are always kept; the file gets every message unfiltered",
            };
        }
    }

    /// <summary>Entries with Seq &gt; since, oldest first, at most max. Also returns the first seq still available.</summary>
    public List<Entry> Since(long since, int max, out long oldestAvailable, string contains = null, bool errorsOnly = false)
    {
        var result = new List<Entry>();
        lock (sync)
        {
            long last = nextSeq - 1;
            oldestAvailable = Math.Max(1, last - entries.Length + 1);
            for (long seq = Math.Max(since + 1, oldestAvailable); seq <= last && result.Count < max; seq++)
            {
                Entry e = entries[seq % entries.Length];
                if (errorsOnly && !e.IsError) { continue; }
                if (contains != null && (e.Text == null || !ContainsAny(e.Text, contains.Split('|', StringSplitOptions.RemoveEmptyEntries)))) { continue; }
                result.Add(e);
            }
        }
        return result;
    }
}

/// <summary>Work posted from HTTP threads, executed on the game's main thread in the post-update hook.</summary>
internal sealed class MainThreadQueue
{
    private sealed class Work
    {
        public Func<object> Action;
        public TaskCompletionSource<object> Completion;
        public int Cancelled;
    }

    private readonly ConcurrentQueue<Work> queue = new ConcurrentQueue<Work>();
    public int MainThreadId { get; private set; } = -1;

    /// <summary>Runs on the main thread. Throws TimeoutException if the main loop does not pick it up in time (e.g. loading).</summary>
    public object Invoke(Func<object> action, int timeoutMs)
    {
        var work = new Work { Action = action, Completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously) };
        queue.Enqueue(work);
        if (!work.Completion.Task.Wait(timeoutMs))
        {
            // Not started yet: make sure it never runs late. If it already started, wait for it to finish.
            if (Interlocked.Exchange(ref work.Cancelled, 1) == 0)
            {
                throw new TimeoutException($"main thread did not run the request within {timeoutMs} ms (loading screen, modal wait or frozen game?)");
            }
            work.Completion.Task.Wait();
        }
        return work.Completion.Task.GetAwaiter().GetResult();
    }

    public void RunPending()
    {
        MainThreadId = Environment.CurrentManagedThreadId;
        int budget = 64;
        while (budget-- > 0 && queue.TryDequeue(out Work work))
        {
            if (Interlocked.Exchange(ref work.Cancelled, 1) != 0) { continue; }
            try { work.Completion.SetResult(work.Action()); }
            catch (Exception e) { work.Completion.SetException(e); }
        }
    }

    public void CancelAll()
    {
        while (queue.TryDequeue(out Work work))
        {
            if (Interlocked.Exchange(ref work.Cancelled, 1) == 0)
            {
                work.Completion.TrySetException(new ObjectDisposedException(ProbeIdentity.Name + " was unloaded"));
            }
        }
    }
}

/// <summary>Wall-clock interval between post-update hook calls (update ticks, not draw frames).</summary>
internal sealed class FrameStats
{
    private readonly double[] samples;
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private double lastMs = -1;
    private long count;
    private readonly object sync = new object();

    public FrameStats(int capacity) { samples = new double[capacity]; }

    public long TickCount { get { lock (sync) { return count; } } }

    /// <summary>Milliseconds since the last tick (large = main loop stalled or loading).</summary>
    public double MsSinceLastTick { get { lock (sync) { return lastMs < 0 ? -1 : watch.Elapsed.TotalMilliseconds - lastMs; } } }

    public void Tick()
    {
        lock (sync)
        {
            double now = watch.Elapsed.TotalMilliseconds;
            if (lastMs >= 0) { samples[count % samples.Length] = now - lastMs; count++; }
            lastMs = now;
        }
    }

    public object Snapshot()
    {
        lock (sync)
        {
            int n = (int)Math.Min(count, samples.Length);
            if (n == 0) { return new { samples = 0 }; }
            double[] s = samples.Take(n).OrderBy(x => x).ToArray();
            double avg = s.Average();
            return new
            {
                samples = n,
                avgMs = Math.Round(avg, 2),
                p50Ms = Math.Round(s[n / 2], 2),
                p95Ms = Math.Round(s[Math.Min(n - 1, (int)(n * 0.95))], 2),
                maxMs = Math.Round(s[n - 1], 2),
                ticksPerSecond = Math.Round(1000.0 / avg, 1),
                totalTicks = count,
            };
        }
    }
}

/// <summary>
/// The dedicated server's deps.json does not list Roslyn. Resolve Microsoft.CodeAnalysis* into the default context:
/// first from the program folder (a server installed next to the client, same files the client uses), then from
/// EPProbe's own copy in &lt;mod&gt;/Roslyn/ (standalone servers, e.g. EP). On the client the default context already
/// resolves Roslyn from deps.json, so this never fires there. The bundled copy is kept out of the plugin DLL's folder
/// on purpose: the PluginLoadContext would otherwise load it as a private second copy.
/// </summary>
internal static class RoslynResolver
{
    private static bool installed;

    /// <summary>&lt;mod&gt;/Roslyn, from &lt;mod&gt;/bin/&lt;platform&gt;/&lt;side&gt;/EPProbe&lt;Side&gt;.dll.</summary>
    private static string BundledDir()
    {
        string dir = Path.GetDirectoryName(typeof(RoslynResolver).Assembly.Location);
        for (int i = 0; i < 3 && dir != null; i++) { dir = Path.GetDirectoryName(dir); }
        return dir == null ? null : Path.Combine(dir, "Roslyn");
    }

    public static void Install()
    {
        if (installed) { return; }
        AssemblyLoadContext.Default.Resolving += Resolve;
        installed = true;
    }

    public static void Uninstall()
    {
        if (!installed) { return; }
        AssemblyLoadContext.Default.Resolving -= Resolve;
        installed = false;
    }

    private static Assembly Resolve(AssemblyLoadContext context, AssemblyName name)
    {
        if (name.Name == null || !name.Name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)) { return null; }
        string file = name.Name + ".dll";
        string path = Path.Combine(AppContext.BaseDirectory, file);
        if (File.Exists(path)) { return context.LoadFromAssemblyPath(path); }
        string bundled = BundledDir();
        path = bundled == null ? null : Path.Combine(bundled, file);
        return path != null && File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
    }
}
