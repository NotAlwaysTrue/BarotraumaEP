using System;
using System.IO;
using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace EPProbe;

/// <summary>
/// Test-only plugin: exposes the running game to an agent over HTTP on 127.0.0.1.
/// Port and token are written to %LOCALAPPDATA%\EPProbe\&lt;side&gt;.json; tools/probe.ps1 reads it.
/// Requests that touch game state run on the main thread (post-update hook); /ping and /log do not.
/// </summary>
public sealed class ProbePlugin : IBarotraumaPlugin
{
    internal static readonly IDebugConsole Console = PluginServiceProvider.GetService<IDebugConsole>();
    private static readonly ISimpleHookService Hooks = PluginServiceProvider.GetService<ISimpleHookService>();

#if CLIENT
    internal const string Side = "client";
    private const int PreferredPort = ProbeIdentity.ClientPort;
#else
    internal const string Side = "server";
    private const int PreferredPort = ProbeIdentity.ServerPort;
#endif

    private static readonly Identifier LogHandlerId = ProbeIdentity.LogHandlerId.ToIdentifier();

    internal static ProbePlugin Instance { get; private set; }

    internal readonly LogBuffer Log = new LogBuffer(50000);
    internal readonly MainThreadQueue Queue = new MainThreadQueue();
    internal readonly FrameStats Frames = new FrameStats(300);
    internal readonly DateTime StartTime = DateTime.UtcNow;

    /// <summary>EPProbe's own patches (owner = this assembly's full name, like plugin patches made through IHarmonyProvider).</summary>
    internal HarmonyLib.Harmony Harmony { get; private set; }

    private ProbeServer server;
    private string infoFile;
    private volatile bool disposed;

    public void Init()
    {
        Instance = this;
        RoslynResolver.Install();
        // Backfill what was printed before we loaded (other plugins' load messages, content errors).
        foreach (ColoredText old in DebugConsole.Messages.ToArray()) { Log.Add(old); }
        foreach (ColoredText old in DebugConsole.queuedMessages.ToArray()) { Log.Add(old); }
        DebugConsole.MessageHandler.RegisterOverwriteExisting(LogHandlerId, Log.Add);
        // DeregisterHook does not work in 1.15 (vanilla bug); the hook checks `disposed` and the game drops PluginData on unload.
        Hooks.RegisterHook<PluginOnPostUpdateDelegate>(OnPostUpdate);
        Harmony = new HarmonyLib.Harmony(typeof(ProbePlugin).Assembly.FullName);
        try { UnloadGuard.Install(Harmony); }
        catch (Exception e) { Console.ThrowError("unload guard failed", e); }
#if CLIENT
        try { ClientTweaks.Apply(Harmony); }
        catch (Exception e) { Console.ThrowError("client tweaks failed", e); }
#else
        try { ServerGuard.Install(Harmony); }
        catch (Exception e) { Console.ThrowError("server settings guard failed", e); }
#endif
        // Forks add routes, help text and setup in their own files (see Extensions.cs).
        ProbeExtensions.Init(this);

        string token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        server = new ProbeServer(this, token);
        int port = server.Start(PreferredPort);

        infoFile = Path.Combine(ProbeIdentity.DataDir, Side + ".json");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(infoFile));
            File.WriteAllText(infoFile, new System.Text.Json.Nodes.JsonObject
            {
                ["side"] = Side,
                ["port"] = port,
                ["token"] = token,
                ["pid"] = Environment.ProcessId,
                ["started"] = StartTime.ToString("o"),
            }.ToJsonString());
        }
        catch (Exception e)
        {
            Console.ThrowError($"could not write {infoFile}", e);
        }

        Console.NewMessage($"listening on 127.0.0.1:{port} ({Side}). TEST TOOL - do not ship.", Color.Magenta);
    }

    public void OnContentLoaded()
    {
    }

    public void Dispose()
    {
        disposed = true;
        server?.Stop();
        server = null;
        Queue.CancelAll();
        ProbeExtensions.Dispose();
        FrameTasks.Clear();
        DebugConsole.MessageHandler.TryDeregister(LogHandlerId);
        RoslynResolver.Uninstall();
#if CLIENT
        ClientTweaks.Revert();
#else
        try { ServerGuard.OnProbeDispose(); }
        catch (Exception e) { Console.ThrowError("server settings guard cleanup failed", e); }
#endif
        Harmony?.UnpatchSelf();
        Harmony = null;
        Log.Close();
        try
        {
            if (infoFile != null && File.Exists(infoFile)) { File.Delete(infoFile); }
        }
        catch (IOException) { }
        Snippets.Vars.Clear();
        Instance = null;
        Console.NewMessage($"stopped ({Side}).", Color.Magenta);
    }

    private void OnPostUpdate(float deltaTime)
    {
        if (disposed) { return; }
        Frames.Tick();
        Queue.RunPending();
        FrameTasks.Update();
        ProbeExtensions.Update();
#if CLIENT
        ClientTracker.Update();
#endif
    }
}
