using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EPProbe;

/// <summary>Short helpers for /eval snippets (namespace EPProbe is imported by default).</summary>
public static partial class P
{
    /// <summary>Survives between evals until EPProbe is unloaded. Do not keep game objects here across rounds.</summary>
    public static ConcurrentDictionary<string, object> Vars => Snippets.Vars;

    public static void Log(object message) => ProbePlugin.Console.NewMessage($"{message}", Color.Magenta);

    /// <summary>Runs console command(s) and returns what they printed synchronously.</summary>
    public static List<string> Cmd(string command)
    {
        ProbePlugin plugin = ProbePlugin.Instance;
        long before = plugin?.Log.LastSeq ?? 0;
        DebugConsole.ExecuteCommand(command);
        return plugin == null ? new List<string>() : plugin.Log.Since(before, 1000, out _).Select(e => e.Text).ToList();
    }

    /// <summary>Items whose prefab identifier matches (case-insensitive). No argument = all items.</summary>
    public static List<Item> Items(string identifier = null) =>
        Barotrauma.Item.ItemList.Where(i => identifier == null || i.Prefab.Identifier == identifier).ToList();

    public static List<Character> Chars() => Character.CharacterList.ToList();

#if CLIENT
    public static Character Me => Character.Controlled;

    /// <summary>
    /// Close the pause menu the way its buttons do (private GUI.TogglePauseMenu(GUIButton, object)). GameMain.QuitToMainMenu
    /// alone leaves it open and drawn over the main menu, where GUI.TogglePauseMenu() can no longer close it.
    /// </summary>
    public static void ClosePauseMenu()
    {
        if (!GUI.PauseMenuOpen) { return; }
        HarmonyLib.AccessTools.Method(typeof(GUI), "TogglePauseMenu", new[] { typeof(GUIButton), typeof(object) })
            ?.Invoke(null, new object[] { null, null });
    }

    /// <summary>Single-player test round (like the sub editor's Test button): crew spawned, you control one.</summary>
    public static string StartTestRound(string submarine = "Humpback")
    {
        SubmarineInfo sub = SubmarineInfo.SavedSubmarines.FirstOrDefault(s => s.Name.Equals(submarine, StringComparison.OrdinalIgnoreCase))
                            ?? throw new ArgumentException($"submarine '{submarine}' not found");
        var session = new GameSession(sub, CampaignDataPath.Empty, GameModePreset.TestMode, CampaignSettings.Empty);
        GameMain.GameScreen.Select();
        session.StartRound(null, mirrorLevel: false);
        return $"round started in {sub.Name}, controlling {Character.Controlled?.Name}";
    }

    /// <summary>Leave the current single-player round and return to the main menu (no save).</summary>
    public static string QuitToMenu()
    {
        ClosePauseMenu();
        GameMain.QuitToMainMenu(save: false);
        return "main menu";
    }

    /// <summary>Spawn an item at the controlled character (or in its inventory). Returns the item (next frame it exists in ItemList).</summary>
    public static string Give(string identifier, int count = 1, bool inventory = true)
    {
        ItemPrefab prefab = ItemPrefab.Find(null, identifier.ToIdentifier()) ?? throw new ArgumentException($"no item '{identifier}'");
        Character me = Character.Controlled ?? throw new InvalidOperationException("no controlled character");
        for (int i = 0; i < count; i++)
        {
            if (inventory) { Entity.Spawner.AddItemToSpawnQueue(prefab, me.Inventory); }
            else { Entity.Spawner.AddItemToSpawnQueue(prefab, me.WorldPosition); }
        }
        return $"queued {count} x {prefab.Identifier}";
    }

    /// <summary>
    /// Join the local DedicatedServer (127.0.0.1). The password is read from the game folder's serversettings.xml
    /// inside this process and handed to the client peer; it is never printed or returned.
    /// </summary>
    public static string ConnectLocal(int port = 27015, string name = "ProbeClient")
    {
        if (GameMain.Client != null)
        {
            // Never overwrite a live GameClient: its peer would keep running and the object would stay reachable.
            ClientTracker.Note(GameMain.Client, "replaced by P.ConnectLocal");
            GameMain.QuitToMainMenu(save: false);
        }
        if (GameMain.GameSession != null) { GameMain.QuitToMainMenu(save: false); }
        GUIMessageBox.CloseAll();
        string password = "";
        try { password = System.Xml.Linq.XDocument.Load("serversettings.xml").Root?.Attribute("password")?.Value ?? ""; }
        catch (Exception) { /* no settings file: no password */ }
        GameMain.Client = new Barotrauma.Networking.GameClient(name,
            new Barotrauma.Networking.LidgrenEndpoint(System.Net.IPAddress.Loopback, port), "localhost", Option<int>.None());
        GameMain.Client.ClientPeer.AutomaticallyAttemptedPassword = password;
        return "connecting to 127.0.0.1:" + port + (password.Length > 0 ? " (saved password supplied)" : "") + "; poll /state network.connected and screen";
    }

    private const string SavedPermissionsKey = "client.savedPermissions";

    /// <summary>
    /// ConnectLocal joins as the server owner (all permissions). This makes the client believe it has none
    /// (client memory only; the server still grants everything): IsCommandPermitted etc. then behave as for a
    /// normal player. P.SimulateNonAdmin(false) restores. Reconnecting also resets it (the server resends permissions).
    /// </summary>
    public static string SimulateNonAdmin(bool on = true)
    {
        var client = GameMain.Client ?? throw new InvalidOperationException("not connected");
        if (on)
        {
            Vars.TryAdd(SavedPermissionsKey, (client.permissions, client.permittedConsoleCommands.ToList()));
            client.permissions = Barotrauma.Networking.ClientPermissions.None;
            client.permittedConsoleCommands.Clear();
            return "client now believes it has no permissions; P.SimulateNonAdmin(false) restores";
        }
        if (Vars.TryRemove(SavedPermissionsKey, out object saved))
        {
            var (perms, commands) = ((Barotrauma.Networking.ClientPermissions, List<Identifier>))saved;
            client.permissions = perms;
            client.permittedConsoleCommands.Clear();
            client.permittedConsoleCommands.AddRange(commands);
            return "permissions restored: " + perms;
        }
        return "nothing to restore";
    }

    /// <summary>
    /// Leave the server the way the lobby's / pause menu's Quit button does (GameMain.QuitToMainMenu(save: false)):
    /// CleanUpReferencesToGameSession (NetLobbyScreen released and nulled, Submarine/MapEntity/CharacterHUD... statics),
    /// GameClient.Quit (peer closed, disconnect handling), GameMain.Client = null, main menu.
    /// Old versions only called Quit and set GameMain.Client = null, which skipped the static cleanup.
    /// The old GameClient is tracked weakly: P.DisconnectedClients() / /plugin/unload suspects show it if it stays alive.
    /// </summary>
    public static string Disconnect()
    {
        Vars.TryRemove(SavedPermissionsKey, out _);
        if (GameMain.Client == null && GameMain.GameSession == null) { return "not connected"; }
        ClientTracker.Note(GameMain.Client, "P.Disconnect");
        ClosePauseMenu();
        GameMain.QuitToMainMenu(save: false);
        // The chat box / lobby chat input may still be the keyboard subscriber (its OnEnterMessage points at the old client).
        GUI.KeyboardDispatcher.Subscriber = null;
        GUIMessageBox.CloseAll();
        return "disconnected";
    }
#else
    /// <summary>
    /// Start a sandbox round on this server. The lobby's mode (the user's real server is set to campaign) is
    /// remembered and restored by ServerEndRound, because the server saves its settings on exit.
    /// serversettings.xml / karmasettings.xml are backed up and the server's own writes to them are suppressed until
    /// ServerEndRound (see ServerGuard).
    /// </summary>
    public static string ServerStartSandbox()
    {
        var lobby = GameMain.NetLobbyScreen;
        string guard = ServerGuard.Begin("sandbox round");
        lobby.SelectedModeIdentifier = "sandbox".ToIdentifier();
        var result = GameMain.Server.TryStartGame();
        return $"TryStartGame: {result} (mode was {ServerGuard.OriginalMode}, now sandbox; call P.ServerEndRound() when done). {guard}";
    }

    /// <summary>End the round (sandbox or test campaign), restore lobby mode/sub and the backed-up settings files.</summary>
    public static object ServerEndRound()
    {
        if (ServerGuard.TestCampaign != null) { return ServerEndTestCampaign(); }
        if (GameMain.Server.GameStarted) { GameMain.Server.EndGame(); }
        return RestoreMode();
    }

    /// <summary>Put the lobby mode/sub back to what it was before ServerStartSandbox / ServerStartTestCampaign and restore the settings files. Call before closing the server.</summary>
    public static object RestoreMode() => ServerGuard.End();
#endif

    /// <summary>Record a not-yet-deployed DLL as approved under its install path (see Approvals.PreApprove). Returns the MD5.</summary>
    public static string PreApprove(string builtDll, string installedPath) => Approvals.PreApprove(builtDll, installedPath);

    public static JsonNode Dump(object value, int depth = 3) => Dumper.Dump(value, depth);
}

internal static class Snippets
{
    public static readonly ConcurrentDictionary<string, object> Vars = new ConcurrentDictionary<string, object>();
}
