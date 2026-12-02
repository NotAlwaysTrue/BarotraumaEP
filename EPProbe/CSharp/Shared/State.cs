using System;
using System.Linq;
using System.Text.Json.Nodes;
using Barotrauma;
using Barotrauma.Networking;

namespace EPProbe;

internal static class State
{
    public static object Snapshot(ProbePlugin plugin)
    {
        var o = new JsonObject
        {
            ["side"] = ProbePlugin.Side,
            ["screen"] = Screen.Selected?.GetType().Name,
            ["frames"] = Dumper.Dump(plugin.Frames.Snapshot(), 2),
        };

        GameSession session = GameMain.GameSession;
        if (session != null)
        {
            o["session"] = new JsonObject
            {
                ["gameMode"] = session.GameMode?.GetType().Name,
                ["preset"] = session.GameMode?.Preset?.Identifier.Value,
                ["roundRunning"] = session.IsRunning,
                ["roundSeconds"] = session.IsRunning ? Math.Round(session.RoundDuration, 1) : null,
                ["submarine"] = Submarine.MainSub?.Info?.Name,
                ["level"] = Level.Loaded == null ? null : $"{Level.Loaded.Type} seed={Level.Loaded.Seed}",
            };
        }

        o["entities"] = new JsonObject
        {
            ["characters"] = Character.CharacterList.Count,
            ["charactersAlive"] = Character.CharacterList.Count(c => !c.IsDead),
            ["items"] = Item.ItemList.Count,
            ["submarines"] = Submarine.Loaded.Count,
            ["hulls"] = Hull.HullList.Count,
        };

#if CLIENT
        Character me = Character.Controlled;
        if (me != null)
        {
            o["controlled"] = new JsonObject
            {
                ["name"] = me.Name,
                ["species"] = me.SpeciesName.Value,
                ["id"] = me.ID,
                ["worldPosition"] = me.WorldPosition.ToString(),
                ["hull"] = me.CurrentHull?.DisplayName?.Value,
                ["health"] = Math.Round(me.Vitality, 1),
                ["selectedItem"] = me.SelectedItem?.Prefab.Identifier.Value,
                ["heldItems"] = new JsonArray(me.HeldItems.Select(i => (JsonNode)i.Prefab.Identifier.Value).ToArray()),
            };
        }
        o["consoleOpen"] = DebugConsole.IsOpen;
        o["paused"] = GameMain.Instance?.Paused;
        o["modal"] = Modal();
        GameClient client = GameMain.Client;
        if (client != null)
        {
            o["network"] = new JsonObject
            {
                ["role"] = "client",
                ["connected"] = client.ClientPeer?.ServerConnection != null,
                ["myName"] = client.Name,
                ["myId"] = client.SessionId,
                ["isHost"] = client.IsServerOwner,
                ["otherClients"] = client.ConnectedClients.Count,
                ["midRoundSyncing"] = client.MidRoundSyncing,
            };
        }
#else
        GameServer server = GameMain.Server;
        if (server != null)
        {
            o["network"] = new JsonObject
            {
                ["role"] = "server",
                ["name"] = server.ServerName,
                ["port"] = server.ServerSettings?.Port,
                ["clients"] = new JsonArray(server.ConnectedClients.Select(c => (JsonNode)new JsonObject
                {
                    ["name"] = c.Name,
                    ["id"] = c.SessionId,
                    ["inGame"] = c.InGame,
                    ["character"] = c.Character?.Name,
                }).ToArray()),
            };
        }
#endif
        if (GameMain.GameSession?.Campaign is CampaignMode campaign)
        {
            o["campaign"] = new JsonObject
            {
                ["save"] = GameMain.GameSession.DataPath.SavePath,
                ["isTestSave"] = TestSaves.IsTestPath(GameMain.GameSession.DataPath.SavePath),
                ["location"] = campaign.Map?.CurrentLocation?.DisplayName.Value,
                ["selectedDestination"] = campaign.Map?.SelectedLocation?.DisplayName.Value,
                ["levelType"] = Level.Loaded?.Type.ToString(),
                ["levelTransitionRunning"] = CoroutineManager.IsCoroutineRunning("LevelTransition"),
                ["availableTransition"] = Level.Loaded == null ? null : Try(() => campaign.GetAvailableTransition().ToString()),
            };
        }
#if SERVER
        o["serverGuard"] = ServerGuard.Status();
#endif
        var jobs = FrameTasks.RunningJobs.Select(j => (JsonNode)$"#{j.Id} {j.Name} ({j.WaitForWhat ?? "running"})").ToArray();
        if (jobs.Length > 0) { o["jobs"] = new JsonArray(jobs); }
        if (FrameTasks.ActiveWatchers.Count > 0) { o["watchers"] = FrameTasks.ActiveWatchers.Count; }
        return o;
    }

    private static string Try(Func<string> f)
    {
        try { return f(); }
        catch (Exception e) { return "error: " + e.Message; }
    }

#if CLIENT
    /// <summary>What currently takes the player's input away: pause/settings menu, message boxes, chat/text box focus, console, campaign UI...</summary>
    private static JsonObject Modal()
    {
        var m = new JsonObject
        {
            ["pauseMenu"] = GUI.PauseMenuOpen,
            ["settingsMenu"] = GUI.SettingsMenuOpen,
            ["console"] = DebugConsole.IsOpen,
            ["inputBlockingMenu"] = GUI.InputBlockingMenuOpen,
            ["tabMenu"] = GameSession.IsTabMenuOpen,
            ["messageBoxes"] = GUIMessageBox.MessageBoxes.Count,
        };
        if (GUIMessageBox.VisibleBox is GUIComponent box)
        {
            string text = (box as GUIMessageBox)?.Text?.Text.SanitizedValue;
            string header = (box as GUIMessageBox)?.Header?.Text.SanitizedValue;
            m["topMessageBox"] = new JsonObject
            {
                ["type"] = box.UserData?.GetType().Name ?? box.GetType().Name,
                ["userData"] = box.UserData as string,
                ["header"] = header,
                ["text"] = text == null ? null : (text.Length > 200 ? text.Substring(0, 200) + "…" : text),
                ["buttons"] = box is GUIMessageBox mb ? new JsonArray(mb.Buttons.Select(b => (JsonNode)b.Text?.Value).ToArray()) : null,
            };
        }
        var subscriber = GUI.KeyboardDispatcher?.Subscriber;
        ChatBox chat = ChatBox.GetChatBox();
        m["chatOpen"] = chat != null && subscriber == chat.InputBox;
        m["chatBoxVisible"] = chat?.ToggleOpen;
        m["focusedTextBox"] = subscriber?.GetType().Name;
        if (GameMain.GameSession?.Campaign is CampaignMode c)
        {
            m["campaignUI"] = c.ShowCampaignUI || c.ForceMapUI;
            m["slideshow"] = c.SlideshowPlayer != null && !c.SlideshowPlayer.Finished;
        }
        m["characterControlsDisabled"] = Character.DisableControls;
        bool blocked = GUI.PauseMenuOpen || GUI.SettingsMenuOpen || DebugConsole.IsOpen || GUIMessageBox.MessageBoxes.Count > 0
                       || subscriber != null || GUI.InputBlockingMenuOpen;
        m["anyBlocking"] = blocked;
        return m;
    }
#else
    private static JsonObject Modal() => null;
#endif
}
