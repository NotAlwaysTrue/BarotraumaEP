var gone = (System.Collections.IList)typeof(ClientTracker).GetField("gone", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
var e = gone[gone.Count - 1];
var wr = (WeakReference<Barotrauma.Networking.GameClient>)e.GetType().GetField("Ref").GetValue(e);
wr.TryGetTarget(out var c);
if (c == null) return "collected";
var r = new { lobbyAlive = GameMain.NetLobbyScreen != null, fromLobby = GameMain.NetLobbyScreen == null ? null : P.RefPath(GameMain.NetLobbyScreen, c), fromModDownload = GameMain.ModDownloadScreen == null ? null : P.RefPath(GameMain.ModDownloadScreen, c) };
c = null;
return r;
