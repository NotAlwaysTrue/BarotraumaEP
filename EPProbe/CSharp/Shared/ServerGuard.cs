#if SERVER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;

namespace EPProbe;

/// <summary>
/// Protects the user's real server configuration while EPProbe runs test rounds on the local DedicatedServer.
///
/// Begin (ServerStartSandbox / ServerStartTestCampaign):
///   1. copies serversettings.xml and Data/karmasettings.xml (game folder, the files ServerSettings.SaveSettings writes)
///      to %LOCALAPPDATA%\EPProbe\server-backup\ with a manifest (SHA-256 per file). If a manifest from an unfinished
///      test is still there, that older backup is kept: it holds the user's original files.
///   2. remembers the lobby mode and selected submarine;
///   3. suppresses ServerSettings.SaveSettings and KarmaManager.Save (they rewrite those files, e.g. on quit) until End.
/// End (ServerEndRound / ServerEndTestCampaign / RestoreMode): restores lobby mode and sub, stops suppressing, writes the
/// backed-up bytes back where they differ and verifies the SHA-256; the manifest is then marked done.
/// If the server dies mid-test: tools/restore-server-settings.ps1 (server not running) or P.ServerRestoreSettingsBackup().
/// The password is never read or printed: files are copied as bytes.
/// </summary>
internal static class ServerGuard
{
    public static bool Suppressing { get; private set; }
    public static int SuppressedWrites { get; private set; }
    public static string OriginalMode { get; private set; }
    private static SubmarineInfo originalSub;
    private static SubmarineInfo originalShuttle;
    private static string reason;

    /// <summary>Name of the running MP test campaign (set by ServerStartTestCampaign), null otherwise.</summary>
    public static string TestCampaign;

    public static string BackupDir => Path.Combine(ProbeIdentity.DataDir, "server-backup");
    private static string ManifestPath => Path.Combine(BackupDir, "manifest.json");

    /// <summary>Relative to the game folder (the server's working directory).</summary>
    private static readonly string[] GuardedFiles = { "serversettings.xml", Path.Combine("Data", "karmasettings.xml") };

    public static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ServerSettings), nameof(ServerSettings.SaveSettings)),
            prefix: new HarmonyMethod(typeof(ServerGuard), nameof(SavePrefix)));
        harmony.Patch(AccessTools.Method(typeof(KarmaManager), nameof(KarmaManager.Save)),
            prefix: new HarmonyMethod(typeof(ServerGuard), nameof(SavePrefix)));
    }

    private static bool SavePrefix()
    {
        if (!Suppressing) { return true; }
        SuppressedWrites++;
        return false;
    }

    public static bool BackupPending => File.Exists(ManifestPath);

    /// <summary>Back up the files (unless an unfinished backup exists), remember the lobby, start suppressing writes.</summary>
    public static string Begin(string why)
    {
        string note;
        if (BackupPending)
        {
            note = $"kept the existing pending backup in {BackupDir} (from an unfinished test; it holds the original files)";
        }
        else
        {
            Directory.CreateDirectory(BackupDir);
            var files = new JsonArray();
            foreach (string rel in GuardedFiles)
            {
                string src = Path.GetFullPath(rel);
                bool exists = File.Exists(src);
                var entry = new JsonObject { ["path"] = src, ["exists"] = exists };
                if (exists)
                {
                    byte[] bytes = File.ReadAllBytes(src);
                    string copy = Path.Combine(BackupDir, Path.GetFileName(rel));
                    File.WriteAllBytes(copy, bytes);
                    entry["backup"] = copy;
                    entry["sha256"] = Sha(bytes);
                    entry["bytes"] = bytes.Length;
                }
                files.Add(entry);
            }
            var manifest = new JsonObject
            {
                ["created"] = DateTime.Now.ToString("o"),
                ["reason"] = why,
                ["pid"] = Environment.ProcessId,
                ["files"] = files,
            };
            File.WriteAllText(ManifestPath, manifest.ToJsonString());
            note = $"backed up {string.Join(", ", GuardedFiles)} to {BackupDir}";
        }
        if (OriginalMode == null)
        {
            OriginalMode = GameMain.NetLobbyScreen.SelectedModeIdentifier.Value;
            originalSub = GameMain.NetLobbyScreen.SelectedSub;
            originalShuttle = GameMain.NetLobbyScreen.SelectedShuttle;
        }
        reason = why;
        Suppressing = true;
        return note + "; server settings writes suppressed until P.ServerEndRound()";
    }

    /// <summary>Restore lobby mode/sub, stop suppressing, restore and verify the files.</summary>
    public static JsonObject End()
    {
        var o = new JsonObject();
        var lobby = GameMain.NetLobbyScreen;
        if (OriginalMode != null)
        {
            lobby.SelectedModeIdentifier = OriginalMode.ToIdentifier();
            if (originalSub != null && lobby.SelectedSub != originalSub) { lobby.SelectedSub = originalSub; }
            if (originalShuttle != null && lobby.SelectedShuttle != originalShuttle) { lobby.SelectedShuttle = originalShuttle; }
            o["lobbyMode"] = $"restored to {OriginalMode}";
            o["lobbySub"] = lobby.SelectedSub?.Name;
        }
        else
        {
            o["lobbyMode"] = $"unchanged ({lobby.SelectedModeIdentifier})";
        }
        OriginalMode = null;
        originalSub = null;
        originalShuttle = null;
        bool was = Suppressing;
        Suppressing = false;
        o["suppressedWrites"] = SuppressedWrites;
        SuppressedWrites = 0;
        o["files"] = BackupPending ? RestoreFiles() : (JsonNode)(was ? "no pending backup (already restored?)" : "nothing to restore");
        reason = null;
        return o;
    }

    /// <summary>Write the backed-up bytes back where the current file differs; verify; mark the manifest done when all match.</summary>
    public static JsonObject RestoreFiles()
    {
        if (!BackupPending) { return new JsonObject { ["ok"] = true, ["note"] = "no pending backup" }; }
        var manifest = JsonNode.Parse(File.ReadAllText(ManifestPath)).AsObject();
        var result = new JsonArray();
        bool allOk = true;
        foreach (JsonNode n in manifest["files"].AsArray())
        {
            string path = n["path"].GetValue<string>();
            bool existed = n["exists"].GetValue<bool>();
            var r = new JsonObject { ["path"] = path };
            try
            {
                if (!existed)
                {
                    if (File.Exists(path)) { File.Delete(path); r["action"] = "deleted (did not exist before)"; }
                    else { r["action"] = "absent as before"; }
                    r["identical"] = !File.Exists(path);
                }
                else
                {
                    string want = n["sha256"].GetValue<string>();
                    byte[] backup = File.ReadAllBytes(n["backup"].GetValue<string>());
                    if (Sha(backup) != want) { throw new IOException("backup copy is corrupt (hash mismatch)"); }
                    string now = File.Exists(path) ? Sha(File.ReadAllBytes(path)) : null;
                    if (now == want) { r["action"] = "unchanged"; }
                    else
                    {
                        File.WriteAllBytes(path, backup);
                        r["action"] = now == null ? "re-created from backup" : "restored from backup (had changed)";
                    }
                    r["identical"] = Sha(File.ReadAllBytes(path)) == want;
                }
            }
            catch (Exception e)
            {
                r["error"] = e.Message;
                r["identical"] = false;
            }
            allOk &= r["identical"]?.GetValue<bool>() == true;
            result.Add(r);
        }
        if (allOk)
        {
            File.Move(ManifestPath, Path.Combine(BackupDir, $"manifest.done-{DateTime.Now:yyyyMMdd-HHmmss}.json"), overwrite: true);
        }
        return new JsonObject { ["ok"] = allOk, ["byteIdentical"] = allOk, ["details"] = result };
    }

    public static JsonObject Status() => new JsonObject
    {
        ["suppressing"] = Suppressing,
        ["suppressedWrites"] = SuppressedWrites,
        ["reason"] = reason,
        ["backupPending"] = BackupPending,
        ["backupDir"] = BackupDir,
        ["originalMode"] = OriginalMode,
        ["testCampaign"] = TestCampaign,
    };

    /// <summary>EPProbe is being unloaded mid-test: the suppressing patch goes away, so restore what we can now.</summary>
    public static void OnProbeDispose()
    {
        if (!Suppressing && !BackupPending) { return; }
        TestCampaign = null;
        JsonObject r = End();
        ProbePlugin.Console.NewMessage(ProbeIdentity.Name + " unloaded during a server test: " + r.ToJsonString(), Microsoft.Xna.Framework.Color.Magenta);
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
#endif
