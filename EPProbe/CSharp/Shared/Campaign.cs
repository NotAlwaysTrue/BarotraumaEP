using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EPProbe;

/// <summary>
/// Test campaigns on dedicated EPProbe_* saves (never the user's own saves; see TestSaves).
/// Multi-frame procedures (loading a level, transitions, fixtures) run as jobs: the call returns "job #N" at once,
/// progress via P.Job(N) / GET /jobs, and the log gets "job #N ... done|failed".
/// </summary>
public static partial class P
{
    /// <summary>Lists EPProbe_* save files (single player, multiplayer, client download folder).</summary>
    public static JsonObject TestSaves() => EPProbe.TestSaves.List();

    /// <summary>Delete EPProbe_* saves: all, or only <paramref name="name"/>. Other saves are never touched.</summary>
    public static JsonObject DeleteTestSaves(string name = null) => EPProbe.TestSaves.Delete(name);

    /// <summary>Job status (null id = most recent job).</summary>
    public static JsonObject Job(int? id = null)
    {
        FrameTasks.Job j = id is int i ? FrameTasks.FindJob(i) : FrameTasks.LastJob();
        return j == null ? new JsonObject { ["error"] = "no such job" } : FrameTasks.Describe(j);
    }

    public static string CancelJob(int id)
    {
        FrameTasks.Job j = FrameTasks.FindJob(id) ?? throw new ArgumentException("no such job");
        FrameTasks.CancelJob(j, "cancelled by P.CancelJob");
        return $"job #{id}: {j.State}";
    }

    private static string StartJob(string name, IEnumerable<object> steps)
    {
        if (FrameTasks.RunningJobs.Any(j => j.Name.StartsWith("campaign", StringComparison.Ordinal) || j.Name.StartsWith("fixture", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("another campaign job is running: " + string.Join(", ", FrameTasks.RunningJobs.Select(j => $"#{j.Id} {j.Name}")));
        }
        FrameTasks.Job job = FrameTasks.StartJob(name, steps);
        return $"job #{job.Id} {name} started; poll P.Job({job.Id}) or GET /jobs, or /waitlog?contains=job%20%23{job.Id}%20";
    }

    private static bool RoundReady(Level previous)
    {
        if (CoroutineManager.IsCoroutineRunning("LevelTransition")) { return false; }
        if (Level.Loaded == null || Level.Loaded == previous) { return false; }
#if CLIENT
        // Nobody presses "any key" on the loading screen; the game world does not update until it closes.
        if (GameMain.Instance.LoadingScreenOpen) { GameMain.waitForKeyHit = false; return false; }
        // The first campaign round shows a slideshow that waits for input; the camera transition after it then returns control.
        if (GameMain.GameSession?.Campaign?.SlideshowPlayer is SlideshowPlayer show && !show.Finished) { show.Finish(); }
        if (CoroutineManager.IsCoroutineRunning("SinglePlayerCampaign.DoInitialCameraTransition")) { return false; }
        // After a level transition the round summary stays up and the player has no character until it is closed
        // (vanilla closes it by removing the message box once its Close button is shown, as Esc does).
        GUIComponent summary = GUIMessageBox.MessageBoxes.FirstOrDefault(m => m.UserData is RoundSummary);
        if (summary != null)
        {
            if (summary.UserData is RoundSummary rs && rs.ContinueButton is { Visible: true }) { GUIMessageBox.MessageBoxes.Remove(summary); }
            return false;
        }
        return GameMain.GameSession?.IsRunning == true && Screen.Selected == GameMain.GameScreen && Character.Controlled != null;
#else
        return GameMain.Server?.GameStarted == true && GameMain.GameSession?.IsRunning == true;
#endif
    }

    private static string Where()
    {
        CampaignMode c = GameMain.GameSession?.Campaign;
        if (c == null || Level.Loaded == null) { return "no level"; }
        string loc = Level.Loaded.Type == LevelData.LevelType.Outpost
            ? $"outpost level at {c.Map.CurrentLocation?.DisplayName.Value}"
            : $"{Level.Loaded.Type} {Level.Loaded.StartLocation?.DisplayName.Value} -> {Level.Loaded.EndLocation?.DisplayName.Value}";
        bool docked = Submarine.MainSub != null && Submarine.MainSub.DockedTo.Any(s => s.Info?.IsOutpost == true);
        return $"{loc}; sub {Submarine.MainSub?.Info?.Name}{(docked ? " docked to outpost" : "")}";
    }

    /// <summary>
    /// Leave the current level the normal way (vanilla LoadNewLevel: round end, save to the test save, next round),
    /// so cross-level behaviour (SaveCreatures, per-round data, ...) can be tested.
    /// Outpost level: picks a destination (<paramref name="destination"/> = location name substring, else a random adjacent one) and departs.
    /// Connection level: moves the sub to the level end (docks to the end outpost if there is one) and proceeds.
    /// Single player (client) or the server side of a multiplayer campaign. Only on EPProbe test saves.
    /// </summary>
    public static string CampaignNextLevel(string destination = null)
    {
        if (GameMain.NetworkMember?.IsClient == true) { throw new InvalidOperationException("multiplayer client: run P.CampaignNextLevel() on the server side"); }
        EPProbe.TestSaves.RequireTestSession();
        CampaignMode campaign = GameMain.GameSession.Campaign;
        if (!GameMain.GameSession.IsRunning || Level.Loaded == null) { throw new InvalidOperationException("round not running"); }
        return StartJob("campaign next level", NextLevelSteps(campaign, destination));
    }

    private static IEnumerable<object> NextLevelSteps(CampaignMode campaign, string destination)
    {
        Level previous = Level.Loaded;
        yield return "from: " + Where();
        Map map = campaign.Map;
        if (Level.Loaded.Type == LevelData.LevelType.Outpost)
        {
            if (destination != null)
            {
                Location target = map.CurrentLocation.Connections.Select(c => c.OtherLocation(map.CurrentLocation))
                    .FirstOrDefault(l => l.DisplayName.Value.IndexOf(destination, StringComparison.OrdinalIgnoreCase) >= 0)
                    ?? throw new ArgumentException($"no adjacent location matching '{destination}'; adjacent: " +
                        string.Join(", ", map.CurrentLocation.Connections.Select(c => c.OtherLocation(map.CurrentLocation).DisplayName.Value)));
                map.SelectLocation(target);
            }
            else if (map.SelectedLocation == null || map.SelectedLocation == map.CurrentLocation)
            {
                map.SelectRandomLocation(preferUndiscovered: true);
            }
            yield return $"destination: {map.SelectedLocation?.DisplayName.Value}";
        }
        else
        {
            MoveMainSubToEnd();
            yield return "moved the sub to the level end";
            yield return new FrameTasks.Delay(0.3);
        }
        Submarine leavingSub = null;
        CampaignMode.TransitionType transition = CampaignMode.TransitionType.None;
        bool startedByGame = false;
        yield return new FrameTasks.Until("a level transition to become available", () =>
        {
            // the game itself may start the transition (e.g. docked to the end outpost)
            if (CoroutineManager.IsCoroutineRunning("LevelTransition") || Level.Loaded != previous) { startedByGame = true; return true; }
            transition = campaign.GetAvailableTransition(out _, out leavingSub);
            return transition != CampaignMode.TransitionType.None;
        }, 10);
        if (startedByGame)
        {
            yield return "the game started the transition itself";
        }
        else
        {
            yield return $"transition {transition} (leaving sub {leavingSub?.Info?.Name})";
            campaign.LoadNewLevel();
        }
        yield return new FrameTasks.Until("the next round to start", () => RoundReady(previous), 240);
        AfterRoundStart(campaign);
        yield return "now: " + Where();
        yield return new FrameTasks.JobResult(Where());
    }

    /// <summary>Teleport the main sub to the end of the level; dock it to the end outpost when there is one (as "teleportsub endoutpost" does).</summary>
    private static void MoveMainSubToEnd()
    {
        Submarine sub = Submarine.MainSub ?? throw new InvalidOperationException("no main sub");
        Level level = Level.Loaded;
        if (level.EndOutpost != null)
        {
            sub.SetPosition(level.EndExitPosition - Vector2.UnitY * sub.Borders.Height);
            DockingPort mine = DockingPort.List.FirstOrDefault(d => d.Item.Submarine == sub);
            DockingPort theirs = DockingPort.List.FirstOrDefault(d => d.Item.Submarine == level.EndOutpost);
            if (mine != null && theirs != null) { mine.Dock(theirs); }
        }
        else
        {
            // Submarine.AtEndExit measures against EndExitPosition (EndPosition can be far away / outside the level)
            sub.SetPosition(level.EndExitPosition);
        }
    }

#if CLIENT
    /// <summary>
    /// Leave any session without saving and drop campaign coroutines that would otherwise survive into the next session
    /// (a camera transition waiting for a loading screen sets Character.Controlled = null when it finally runs).
    /// </summary>
    private static void LeaveSession()
    {
        if (GameMain.GameSession != null) { GameMain.QuitToMainMenu(save: false); }
        CoroutineManager.StopCoroutines("SinglePlayerCampaign.DoInitialCameraTransition");
        CoroutineManager.StopCoroutines("LevelTransition");
        GUIMessageBox.CloseAll();
    }
#endif

    /// <summary>Client: skip the campaign intro slideshow and close the round summary so the round is playable at once.</summary>
    private static void AfterRoundStart(CampaignMode campaign)
    {
#if CLIENT
        try { campaign.SlideshowPlayer?.Finish(); } catch (Exception) { }
        GUIMessageBox.MessageBoxes.RemoveAll(mb => mb.UserData is RoundSummary);
        campaign.ShowCampaignUI = false;
#endif
    }

#if CLIENT
    /// <summary>
    /// New single-player campaign in a test save EPProbe_&lt;name&gt;.save (replaced if it exists), like the main menu's
    /// "New game": sub copied to the save temp folder, default crew, campaign tutorial off. First round = docked at the start outpost.
    /// </summary>
    public static string StartTestCampaign(string name = "Test", string submarine = "Humpback", string seed = null)
    {
        string path = EPProbe.TestSaves.PathFor(name, multiplayer: false);
        SubmarineInfo sub = FindSub(submarine);
        LeaveSession();
        EPProbe.TestSaves.DeleteForNew(path);
        return StartJob("campaign start " + Path.GetFileName(path), StartSteps(path, sub, seed ?? ToolBox.RandomSeed(8)));
    }

    private static IEnumerable<object> StartSteps(string path, SubmarineInfo sub, string seed)
    {
        Directory.CreateDirectory(SaveUtil.TempPath);
        string tempSub = Path.Combine(SaveUtil.TempPath, sub.Name + ".sub");
        File.Copy(sub.FilePath, tempSub, overwrite: true);
        var settings = CampaignSettings.Empty;
        settings.TutorialEnabled = false;
        GameMain.GameSession = new GameSession(new SubmarineInfo(tempSub), CampaignDataPath.CreateRegular(path), GameModePreset.SinglePlayerCampaign, settings, seed);
        ((SinglePlayerCampaign)GameMain.GameSession.GameMode).LoadNewLevel();
        yield return $"campaign created: {path}, sub {sub.Name}, seed {seed}";
        yield return new FrameTasks.Until("the first round to start", () => RoundReady(null), 240);
        AfterRoundStart(GameMain.GameSession.Campaign);
        yield return "now: " + Where();
        yield return new FrameTasks.JobResult(Where());
    }

    /// <summary>Load EPProbe_&lt;name&gt;.save (single player) like the main menu's "Load game".</summary>
    public static string LoadTestSave(string name)
    {
        string path = EPProbe.TestSaves.PathFor(name, multiplayer: false);
        if (!File.Exists(path)) { throw new FileNotFoundException($"no test save {path}; P.TestSaves() lists them, P.BuildFixture(..) creates fixtures"); }
        LeaveSession();
        return StartJob("campaign load " + Path.GetFileName(path), LoadSteps(path));
    }

    private static IEnumerable<object> LoadSteps(string path)
    {
        SaveUtil.LoadGame(CampaignDataPath.CreateRegular(path));   // single player: also starts loading the level
        yield return "loading " + path;
        yield return new FrameTasks.Until("the round to start", () => RoundReady(null), 240);
        AfterRoundStart(GameMain.GameSession.Campaign);
        yield return "now: " + Where();
        yield return new FrameTasks.JobResult(Where());
    }

    /// <summary>Vanilla "Save and quit" (pause menu) on a test campaign: saves the sub's current state into the test save, back to the main menu.</summary>
    public static string CampaignSaveAndQuit()
    {
        EPProbe.TestSaves.RequireTestSession();
        string path = GameMain.GameSession.DataPath.SavePath;
        GameMain.QuitToMainMenu(save: true);
        return "saved to " + path + ", main menu";
    }

    private static SubmarineInfo FindSub(string submarine) =>
        SubmarineInfo.SavedSubmarines.FirstOrDefault(s => s.Name.Equals(submarine, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"submarine '{submarine}' not found");

    // ---------- fixtures ----------

    /// <summary>Fixture names for P.BuildFixture.</summary>
    public static readonly string[] Fixtures = { "Outpost", "AtSea", "Cargo" };

    /// <summary>
    /// (Re)build test saves that open straight into a known situation (single player, Humpback):
    ///   Outpost - new campaign, first round, docked at the start outpost.
    ///   AtSea   - departed from the start outpost: the save loads at the start of the next level, sub in open water.
    ///   Cargo   - like Outpost, plus a steel cabinet in the main sub's largest hull, filled with CargoItems.
    /// "all" builds them one after the other. Each ends at the main menu; load with P.LoadTestSave("Outpost") etc.
    /// </summary>
    public static string BuildFixture(string name = "all", string submarine = "Humpback")
    {
        var names = name.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? Fixtures.ToList()
            : new List<string> { Fixtures.FirstOrDefault(f => f.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"unknown fixture '{name}'; known: {string.Join(", ", Fixtures)}") };
        SubmarineInfo sub = FindSub(submarine);
        LeaveSession();
        return StartJob("fixture " + string.Join("+", names), FixtureSteps(names, sub));
    }

    private static IEnumerable<object> FixtureSteps(List<string> names, SubmarineInfo sub)
    {
        var built = new List<string>();
        foreach (string fixture in names)
        {
            string path = EPProbe.TestSaves.PathFor(fixture, multiplayer: false);
            EPProbe.TestSaves.DeleteForNew(path);
            yield return $"--- {fixture}";
            foreach (object step in StartSteps(path, sub, ProbeIdentity.FixtureSeed))
            {
                if (step is not FrameTasks.JobResult) { yield return step; }
            }
            yield return new FrameTasks.Delay(2);
            if (fixture == "AtSea")
            {
                foreach (object step in NextLevelSteps(GameMain.GameSession.Campaign, null))
                {
                    if (step is not FrameTasks.JobResult) { yield return step; }
                }
                yield return new FrameTasks.Delay(2);
            }
            if (fixture == "Cargo")
            {
                yield return FillCargo();
                yield return new FrameTasks.Delay(1);
            }
            string where = Where();
            GameMain.QuitToMainMenu(save: true);
            CoroutineManager.StopCoroutines("SinglePlayerCampaign.DoInitialCameraTransition");
            yield return $"saved {path} ({where})";
            built.Add($"{fixture}: {where}");
            yield return new FrameTasks.Until("main menu", () => Screen.Selected == GameMain.MainMenuScreen && GameMain.GameSession == null, 30);
        }
        yield return new FrameTasks.JobResult(built);
    }

    /// <summary>Items added by the Cargo fixture (identifier, count) into a new steel cabinet in the sub.</summary>
    public static readonly (string id, int count)[] CargoItems =
    {
        ("steel", 12), ("copper", 8), ("plastic", 8), ("fpgacircuit", 4), ("weldingfueltank", 2), ("oxygentank", 3), ("antibleeding1", 6),
    };

    private static string FillCargo()
    {
        // At the start outpost the crew stands in the outpost, so place the cabinet in the main sub's largest hull.
        Submarine sub = Submarine.MainSub ?? throw new InvalidOperationException("no main sub");
        Hull hull = Hull.HullList.Where(h => h.Submarine == sub).OrderByDescending(h => h.Volume).FirstOrDefault()
            ?? throw new InvalidOperationException("the main sub has no hulls");
        ItemPrefab cabinetPrefab = ItemPrefab.Find(null, "steelcabinet".ToIdentifier()) ?? throw new InvalidOperationException("steelcabinet prefab missing");
        // Item(prefab, position, sub): position is relative to the sub (Hull.Position is too), as the spawn queue does.
        var cabinet = new Item(cabinetPrefab, hull.Position, sub);
        var report = new List<string> { $"steelcabinet #{cabinet.ID} in hull '{hull.DisplayName.Value}' of {sub.Info.Name}" };
        foreach (var (id, count) in CargoItems)
        {
            ItemPrefab p = ItemPrefab.Find(null, id.ToIdentifier());
            if (p == null) { report.Add($"no prefab {id}"); continue; }
            int put = 0;
            for (int i = 0; i < count; i++)
            {
                var it = new Item(p, hull.Position, sub);
                if (cabinet.OwnInventory.TryPutItem(it, null)) { put++; } else { it.Remove(); }
            }
            report.Add($"{id} x{put}");
        }
        return "cargo: " + string.Join(", ", report);
    }
#endif

#if SERVER
    /// <summary>
    /// Multiplayer test campaign on this DedicatedServer, saved as Multiplayer/EPProbe_&lt;name&gt;.save (replaced if it exists).
    /// serversettings.xml and Data/karmasettings.xml are backed up first and the server's writes to them are suppressed;
    /// P.ServerEndTestCampaign() (or P.ServerEndRound()) restores lobby mode/sub and the files byte-for-byte.
    /// Starts the first round right away (connected clients join it). The user's own campaign saves are never loaded or written;
    /// if a campaign of the user was loaded in the lobby it is unloaded (not saved) and has to be picked again in the lobby.
    /// </summary>
    public static string ServerStartTestCampaign(string name = "MP", string submarine = null, string seed = null)
    {
        var server = GameMain.Server ?? throw new InvalidOperationException("no server");
        if (server.GameStarted) { throw new InvalidOperationException("a round is running: P.ServerEndRound() first"); }
        string path = EPProbe.TestSaves.PathFor(name, multiplayer: true);
        SubmarineInfo sub = submarine == null
            ? GameMain.NetLobbyScreen.SelectedSub
            : SubmarineInfo.SavedSubmarines.FirstOrDefault(s => s.Name.Equals(submarine, StringComparison.OrdinalIgnoreCase));
        if (sub == null) { throw new ArgumentException($"submarine '{submarine}' not found"); }
        string previous = GameMain.GameSession?.Campaign != null ? GameMain.GameSession.DataPath.SavePath : null;
        string guard = ServerGuard.Begin("test campaign " + Path.GetFileName(path));
        try
        {
            EPProbe.TestSaves.DeleteForNew(path);
            var settings = CampaignSettings.Empty;
            settings.TutorialEnabled = false;
            ServerGuard.TestCampaign = path;
            Barotrauma.MultiPlayerCampaign.StartNewCampaign(path, sub.FilePath, seed ?? ToolBox.RandomSeed(8), settings);
        }
        catch (Exception)
        {
            ServerGuard.TestCampaign = null;
            ServerGuard.End();
            throw;
        }
        return $"test campaign {path} with {sub.Name}; round starting (wait for /state session.roundRunning). {guard}" +
               (previous != null && !EPProbe.TestSaves.IsTestPath(previous) ? $". The lobby had campaign {Path.GetFileName(previous)} loaded; it was not saved and must be re-selected in the lobby later." : "");
    }

    /// <summary>Load an existing Multiplayer/EPProbe_&lt;name&gt;.save and start its round (same guard as ServerStartTestCampaign).</summary>
    public static string ServerLoadTestCampaign(string name = "MP")
    {
        var server = GameMain.Server ?? throw new InvalidOperationException("no server");
        if (server.GameStarted) { throw new InvalidOperationException("a round is running: P.ServerEndRound() first"); }
        string path = EPProbe.TestSaves.PathFor(name, multiplayer: true);
        if (!File.Exists(path)) { throw new FileNotFoundException("no test save " + path); }
        string guard = ServerGuard.Begin("test campaign " + Path.GetFileName(path));
        ServerGuard.TestCampaign = path;
        Barotrauma.MultiPlayerCampaign.LoadCampaign(CampaignDataPath.CreateRegular(path), null);
        return $"loaded {path}; round starting. {guard}";
    }

    /// <summary>End the test campaign round (no extra save), unload it, restore lobby mode/sub and the settings files (byte-identical check).</summary>
    public static JsonObject ServerEndTestCampaign()
    {
        var o = new JsonObject();
        if (GameMain.Server.GameStarted)
        {
            GameMain.Server.EndGame();
            o["round"] = "ended";
        }
        if (GameMain.GameSession?.Campaign != null && EPProbe.TestSaves.IsTestPath(GameMain.GameSession.DataPath.SavePath))
        {
            GameMain.GameSession = null;
            o["session"] = "test campaign unloaded";
        }
        ServerGuard.TestCampaign = null;
        o["restore"] = ServerGuard.End();
        return o;
    }

    /// <summary>Manual recovery: restore serversettings.xml / karmasettings.xml from the pending backup (e.g. after a crash mid-test).</summary>
    public static JsonObject ServerRestoreSettingsBackup() => ServerGuard.RestoreFiles();

    public static JsonObject ServerGuardStatus() => ServerGuard.Status();
#endif
}
