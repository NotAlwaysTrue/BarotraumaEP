var gone = (System.Collections.IList)typeof(ClientTracker).GetField("gone", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
var e = gone[gone.Count - 1];
var wr = (WeakReference<Barotrauma.Networking.GameClient>)e.GetType().GetField("Ref").GetValue(e);
wr.TryGetTarget(out var c);
if (c == null) return (object)"collected";
var roots = new Dictionary<string, object> {
  ["KeyboardDispatcher"] = GUI.KeyboardDispatcher, ["ServerListScreen"] = GameMain.ServerListScreen, ["MainMenuScreen"] = GameMain.MainMenuScreen,
  ["ModDownloadScreen"] = GameMain.ModDownloadScreen, ["GameScreen"] = GameMain.GameScreen,
  ["Coroutines"] = typeof(CoroutineManager).GetField("Coroutines", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null),
  ["MessageBoxes"] = GUIMessageBox.MessageBoxes, ["Character.CharacterList"] = Character.CharacterList, ["Item.ItemList"] = Item.ItemList,
  ["Screen.Selected"] = Screen.Selected, ["GUI.updateList"] = GUI.updateList,
};
var r = roots.ToDictionary(kv => kv.Key, kv => kv.Value == null ? "null" : P.RefPath(kv.Value, c, 10, 300000, 3000));
c = null;
return r;
