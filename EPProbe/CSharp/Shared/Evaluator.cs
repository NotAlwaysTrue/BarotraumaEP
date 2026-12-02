using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace EPProbe;

/// <summary>
/// Compiles a C# snippet against every assembly currently loaded (game, plugins, framework) and runs it on the main thread.
/// Access checks are off both at compile time (Roslyn TopLevelBinderFlags.IgnoreAccessibility) and at run time
/// (IgnoresAccessChecksTo for every referenced assembly), so private game members can be used directly.
/// Each snippet goes into its own collectible AssemblyLoadContext.
/// </summary>
internal static class Evaluator
{
    private static readonly string[] DefaultUsings =
    {
        "System", "System.Linq", "System.Collections.Generic", "System.Reflection", "System.Text",
        "Barotrauma", "Barotrauma.Items.Components", "Barotrauma.Networking", "Barotrauma.Plugins",
        "Microsoft.Xna.Framework", "HarmonyLib", typeof(ProbePlugin).Namespace,
    };

    private static readonly ConcurrentDictionary<string, MetadataReference> RefCache = new ConcurrentDictionary<string, MetadataReference>();
    private static int counter;

    /// <param name="withPlugins">false: compile without references to other plugins' assemblies (a snippet then cannot keep them alive)</param>
    public static JsonObject Run(ProbePlugin plugin, string code, int depth, bool withPlugins = true)
    {
        if (string.IsNullOrWhiteSpace(code)) { return ProbeServer.Error("empty body"); }

        // Split leading using directives from the body.
        var usings = new List<string>(DefaultUsings.Select(u => $"using {u};"));
        var bodyLines = new List<string>();
        bool header = true;
        foreach (string raw in code.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.Trim();
            if (header && line.Length == 0) { continue; }
            if (header && line.StartsWith("using ", StringComparison.Ordinal) && line.EndsWith(";", StringComparison.Ordinal)
                && !line.StartsWith("using var ", StringComparison.Ordinal) && !line.Contains('('))
            {
                usings.Add(line);
                continue;
            }
            header = false;
            bodyLines.Add(raw);
        }
        string body = string.Join("\n", bodyLines).Trim();
        if (!body.Contains(';'))
        {
            body = $"return (object)({body});";
        }

        var loaded = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location) && File.Exists(a.Location))
            .GroupBy(a => a.GetName().Name)
            .Select(Preferred)
            .Where(a => withPlugins || !IsOtherPlugin(a))
            .ToList();

        string asmName = $"{ProbeIdentity.SnippetAssemblyPrefix}{System.Threading.Interlocked.Increment(ref counter)}";
        var sb = new StringBuilder();
        foreach (string u in usings.Distinct()) { sb.AppendLine(u); }
        foreach (Assembly a in loaded)
        {
            sb.AppendLine($"[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo(\"{a.GetName().Name}\")]");
        }
        sb.AppendLine("namespace System.Runtime.CompilerServices { [System.AttributeUsage(System.AttributeTargets.Assembly, AllowMultiple = true)] internal sealed class IgnoresAccessChecksToAttribute : System.Attribute { public IgnoresAccessChecksToAttribute(string assemblyName) { } } }");
        sb.AppendLine("public static class __Snippet {");
        sb.AppendLine("public static object __Run() {");
        sb.AppendLine("#line 1");
        sb.AppendLine(body);
        sb.AppendLine("#line hidden");
        sb.AppendLine("; return null; } }");

        var options = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: OptimizationLevel.Debug,
            allowUnsafe: true,
            metadataImportOptions: MetadataImportOptions.All,
            nullableContextOptions: NullableContextOptions.Disable);
        options = WithIgnoreAccessibility(options).WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic>
        {
            ["CS0436"] = ReportDiagnostic.Suppress, // our IgnoresAccessChecksToAttribute vs the plugins' copies
            ["CS1701"] = ReportDiagnostic.Suppress,
            ["CS1702"] = ReportDiagnostic.Suppress,
            ["CS0162"] = ReportDiagnostic.Suppress, // the appended "return null;"
        });

        var tree = CSharpSyntaxTree.ParseText(sb.ToString(), new CSharpParseOptions(LanguageVersion.Latest));
        var refs = loaded.Select(a => RefCache.GetOrAdd(a.Location, p => MetadataReference.CreateFromFile(p))).ToList();
        var refToAssembly = new Dictionary<MetadataReference, Assembly>();
        for (int i = 0; i < refs.Count; i++) { refToAssembly[refs[i]] = loaded[i]; }
        var compilation = CSharpCompilation.Create(asmName, new[] { tree }, refs, options);

        using var ms = new MemoryStream();
        var emit = compilation.Emit(ms);
        var diagnostics = emit.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error || (d.Severity == DiagnosticSeverity.Warning && d.Id != "CS0162" && d.Id != "CS1701" && d.Id != "CS1702"))
            .Select(d => (JsonNode)d.ToString().Replace(asmName, "snippet"))
            .ToArray();
        if (!emit.Success)
        {
            return new JsonObject { ["ok"] = false, ["stage"] = "compile", ["errors"] = new JsonArray(diagnostics) };
        }

        // Which plugin assemblies the snippet really uses (Roslyn only emits references to used assemblies).
        var usedPlugins = new List<Assembly>();
        try
        {
            foreach (MetadataReference used in compilation.GetUsedAssemblyReferences())
            {
                if (refToAssembly.TryGetValue(used, out Assembly a) && IsOtherPlugin(a)) { usedPlugins.Add(a); }
            }
        }
        catch (Exception) { /* diagnostics only */ }

        ms.Position = 0;
        var context = new SnippetLoadContext(asmName);
        Assembly snippet = context.LoadFromStream(ms);
        SnippetRegistry.Add(asmName, context, snippet, usedPlugins, body);
        MethodInfo run = snippet.GetType("__Snippet").GetMethod("__Run");

        long before = plugin.Log.LastSeq;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        object result;
        try
        {
            result = run.Invoke(null, null);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            return new JsonObject
            {
                ["ok"] = false, ["stage"] = "run", ["exception"] = e.InnerException.ToString(),
                ["output"] = Output(plugin, before),
            };
        }
        finally
        {
            context.Unload();
        }
        var o = new JsonObject
        {
            ["ok"] = true,
            ["ms"] = Math.Round(watch.Elapsed.TotalMilliseconds, 2),
            ["result"] = Dumper.Dump(result, depth),
            ["resultType"] = result?.GetType().FullName,
            ["output"] = Output(plugin, before),
        };
        if (diagnostics.Length > 0) { o["warnings"] = new JsonArray(diagnostics); }
        if (usedPlugins.Count > 0)
        {
            o["usesPlugins"] = new JsonArray(usedPlugins.Select(a => (JsonNode)a.GetName().Name).ToArray());
        }
        return o;
    }

    /// <summary>
    /// Several assemblies can share a name: a reloaded plugin's new copy next to the old one that is still unloading.
    /// Prefer the default context (game, libraries), otherwise the most recently loaded copy (GetAssemblies is in load order).
    /// </summary>
    internal static Assembly Preferred(IEnumerable<Assembly> sameName)
    {
        Assembly best = null;
        foreach (Assembly a in sameName)
        {
            if (AssemblyLoadContext.GetLoadContext(a) == AssemblyLoadContext.Default) { return a; }
            best = a;
        }
        return best;
    }

    /// <summary>An assembly loaded by the game's plugin loader, other than EPProbe itself.</summary>
    internal static bool IsOtherPlugin(Assembly a) =>
        a != typeof(Evaluator).Assembly && AssemblyLoadContext.GetLoadContext(a) is Barotrauma.Plugins.PluginLoadContext;

    private static JsonArray Output(ProbePlugin plugin, long before) =>
        new JsonArray(plugin.Log.Since(before, 500, out _).Select(e => (JsonNode)(e.IsError ? "ERROR: " + e.Text : e.Text)).ToArray());

    private static CSharpCompilationOptions WithIgnoreAccessibility(CSharpCompilationOptions options)
    {
        // Internal Roslyn API (BinderFlags.IgnoreAccessibility = 1 << 22). Same trick LuaCs used.
        PropertyInfo prop = typeof(CSharpCompilationOptions).GetProperty("TopLevelBinderFlags", BindingFlags.Instance | BindingFlags.NonPublic);
        prop?.SetValue(options, Enum.ToObject(prop.PropertyType, 1u << 22));
        return options;
    }

    internal sealed class SnippetLoadContext : AssemblyLoadContext
    {
        public SnippetLoadContext(string name) : base(name, isCollectible: true) { }

        protected override Assembly Load(AssemblyName name)
        {
            // Reuse what is already loaded (game, plugins in their own contexts, EPProbe itself).
            return Preferred(AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic && a.GetName().Name == name.Name));
        }
    }
}

/// <summary>
/// Weak records of the compiled eval snippets, so unload diagnostics can tell which snippet assemblies are still alive
/// (something keeps a delegate/object of theirs) and which plugin assemblies they reference.
/// </summary>
internal static class SnippetRegistry
{
    internal sealed class Record
    {
        public string Name;
        public DateTime Time;
        public string CodeHead;
        public WeakReference<AssemblyLoadContext> Context;
        public WeakReference<Assembly> Assembly;
        public List<WeakReference<Assembly>> UsedPlugins;
        public string[] UsedPluginNames;

        public bool Alive => Context.TryGetTarget(out _);

        public bool Uses(Assembly plugin) => UsedPlugins.Any(w => w.TryGetTarget(out Assembly a) && a == plugin);
    }

    private static readonly object Sync = new object();
    private static readonly List<Record> Records = new List<Record>();

    public static void Add(string name, AssemblyLoadContext context, Assembly snippet, List<Assembly> usedPlugins, string code)
    {
        string head = code.Replace("\r", "").Replace("\n", " ");
        if (head.Length > 120) { head = head.Substring(0, 120) + "…"; }
        lock (Sync)
        {
            Records.RemoveAll(r => !r.Alive);
            if (Records.Count > 2000) { Records.RemoveAt(0); }
            Records.Add(new Record
            {
                Name = name,
                Time = DateTime.Now,
                CodeHead = head,
                Context = new WeakReference<AssemblyLoadContext>(context),
                Assembly = new WeakReference<Assembly>(snippet),
                UsedPlugins = usedPlugins.Select(a => new WeakReference<Assembly>(a)).ToList(),
                UsedPluginNames = usedPlugins.Select(a => a.GetName().Name).ToArray(),
            });
        }
    }

    /// <summary>Snippet assemblies whose load context has not been collected yet.</summary>
    public static List<Record> Alive()
    {
        lock (Sync)
        {
            Records.RemoveAll(r => !r.Alive);
            return Records.ToList();
        }
    }

    /// <summary>Is this assembly one of the eval snippets?</summary>
    public static bool IsSnippet(Assembly a) => a != null && AssemblyLoadContext.GetLoadContext(a) is Evaluator.SnippetLoadContext;

    public static Record Find(Assembly a)
    {
        lock (Sync)
        {
            return Records.FirstOrDefault(r => r.Assembly.TryGetTarget(out Assembly x) && x == a);
        }
    }

    /// <summary>
    /// Full collections so unloaded (and no longer referenced) collectible contexts really go away.
    /// Waiting for finalizers happens on a helper thread with a time limit, like the game's PluginUnloadVerifier:
    /// on the main thread GC.WaitForPendingFinalizers can deadlock (a finalizer waiting for the main thread), which froze
    /// the client in the first test. On the main thread (waitFinalizers: false) only GC.Collect is called.
    /// </summary>
    public static void ForceCollect(int rounds = 3, bool waitFinalizers = true)
    {
        for (int i = 0; i < rounds; i++)
        {
            GC.Collect();
            if (!waitFinalizers) { continue; }
            var t = new System.Threading.Thread(() =>
            {
                try { GC.WaitForPendingFinalizers(); }
                catch (System.Threading.ThreadInterruptedException) { }
            }) { IsBackground = true, Name = ProbeIdentity.Name + " finalizer wait" };
            t.Start();
            if (!t.Join(3000)) { t.Interrupt(); break; }
        }
        GC.Collect();
    }
}
