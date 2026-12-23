#if CLIENT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Barotrauma;
using EventInput;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace EPProbe;

/// <summary>
/// Virtual keyboard and mouse. While active, PlayerInput reads these states instead of the real devices and the
/// game behaves as if its window had focus, so agents can walk, aim, click UI and type without screen automation,
/// even while the user works in other windows. The user's real keyboard/mouse are ignored by the game meanwhile.
/// Turns itself off after <see cref="IdleOff"/> without scripts, or with "release".
///
/// Script (POST /input body), one step per line, coordinates in game pixels (see /ui, /state screen size):
///   move X Y | click [left|right|middle] [X Y] | dblclick [X Y] | down left|right|KEY | up left|right|KEY
///   key KEY [seconds] (tap or hold, e.g. "key W 2") | keys KEY1+KEY2 [seconds] (chord) | scroll N
///   type TEXT (into the focused text box) | wait SECONDS | frames N
///   clickui TEXT [#index] [right] (click the visible UI element whose text contains TEXT) | waitui TEXT [seconds]
///   moveworld X Y | clickworld X Y [right] [hold=S] | moveitem Q | clickitem Q [right] [hold=S] (Q: item ID/identifier/name)
///   aim X Y|item Q|char Q [sec] | fire X Y|item Q|char Q [sec] (hold the Aim binding, track the target, press Shoot)
///   chat TEXT (ActiveChat key, type, Enter) | quittomenu (Esc, pause menu "Quit", "Yes")
///   release (all up, virtual input off)
/// While connected to a server, click/clickui/clickworld/clickitem hold the button 0.15 s unless hold= is given.
/// KEY = Microsoft.Xna.Framework.Input.Keys name (W, A, S, D, E, Space, Enter, Escape, LeftShift, Tab, F3, D1...).
/// </summary>
internal static class Input
{
    private static readonly TimeSpan IdleOff = TimeSpan.FromSeconds(120);

    private static readonly object Gate = new object();
    private static bool active;
    private static DateTime lastUse;
    private static Point mouse = new Point(100, 100);
    private static bool leftDown, rightDown, middleDown;
    private static int scrollValue;
    private static readonly HashSet<Keys> keysDown = new HashSet<Keys>();

    // MonoGame's Keyboard.GetState() returns a state built from this list (the SDL platform mutates it on key
    // events). Mods that read Keyboard.GetState() directly bypass PlayerInput, so while virtual input is active
    // the list is swapped for one holding the virtual keys. A field swap also works where the JIT inlined GetState.
    private static readonly System.Reflection.FieldInfo KeyboardKeysField = AccessTools.Field(typeof(Keyboard), "_keys");
    private static readonly List<Keys> virtualKeyList = new List<Keys>();
    private static List<Keys> realKeyList;

    private sealed class Job
    {
        public IEnumerator<object> Steps;
        public readonly List<string> Log = new List<string>();
        public readonly Stopwatch Watch = Stopwatch.StartNew();
        public readonly TaskCompletionSource<JsonObject> Done = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private static Job job;

    public static bool Active => active;

    public static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(PlayerInput), nameof(PlayerInput.Update)),
            prefix: new HarmonyMethod(typeof(Input), nameof(UpdatePrefix)));
        harmony.Patch(AccessTools.Method(typeof(PlayerInput), nameof(PlayerInput.UpdateVariable)),
            prefix: new HarmonyMethod(typeof(Input), nameof(UpdateVariablePrefix)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(GameMain), nameof(GameMain.WindowActive)),
            prefix: new HarmonyMethod(typeof(Input), nameof(WindowActivePrefix)));
        harmony.Patch(AccessTools.Method(typeof(GUI), nameof(GUI.Draw)),
            postfix: new HarmonyMethod(typeof(Ui), nameof(Ui.DrawPostfix)));
    }

    public static void Shutdown()
    {
        lock (Gate)
        {
            job?.Done.TrySetException(new OperationCanceledException(ProbeIdentity.Name + " unloaded"));
            job = null;
            ReleaseAll();
        }
    }

    // ---------- HTTP side ----------

    public static JsonObject Run(string script, int timeoutMs)
    {
        List<string> lines = (script ?? "").Replace("\r", "").Split('\n').Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("#")).ToList();
        var j = new Job();
        j.Steps = Execute(lines, j).GetEnumerator();
        lock (Gate)
        {
            if (job != null) { throw new InvalidOperationException("another input script is running"); }
            job = j;
            active = true;
            lastUse = DateTime.UtcNow;
        }
        try
        {
            if (!j.Done.Task.Wait(timeoutMs)) { throw new TimeoutException("input script did not finish in time; log: " + string.Join(" | ", j.Log)); }
            return j.Done.Task.Result;
        }
        finally
        {
            lock (Gate)
            {
                if (job == j) { job = null; }
                lastUse = DateTime.UtcNow;
            }
        }
    }

    public static JsonObject Status() => new JsonObject
    {
        ["active"] = active,
        ["mouse"] = new JsonArray(mouse.X, mouse.Y),
        ["buttons"] = $"{(leftDown ? "L" : "")}{(rightDown ? "R" : "")}{(middleDown ? "M" : "")}",
        ["keys"] = new JsonArray(keysDown.Select(k => (JsonNode)k.ToString()).ToArray()),
        ["screen"] = new JsonArray(GameMain.GraphicsWidth, GameMain.GraphicsHeight),
    };

    // ---------- main thread: PlayerInput.Update replacement ----------

    private static bool UpdatePrefix(double deltaTime)
    {
        lock (Gate)
        {
            if (active && job == null && DateTime.UtcNow - lastUse > IdleOff) { ReleaseAll(); }
            if (!active) { return true; }
            if (job != null) { Advance(job); }
            if (!active) { return true; }   // "release" step
        }

        PlayerInput.timeSincePrimaryClick += deltaTime;
        PlayerInput.timeSinceSecondaryClick += deltaTime;
        PlayerInput.wasWindowActive = true;
        PlayerInput.allowInput = true;

        PlayerInput.oldMouseState = PlayerInput.mouseState;
        PlayerInput.mouseState = PlayerInput.latestMouseState = MouseNow();
        PlayerInput.oldKeyboardState = PlayerInput.keyboardState;
        PlayerInput.keyboardState = new KeyboardState(keysDown.ToArray());
        SwapKeyboardList(true);
        PlayerInput.MouseSpeedPerSecond = PlayerInput.MouseSpeed / (float)Math.Max(deltaTime, 1e-4);

        PlayerInput.primaryDoubleClicked = false;
        if (PlayerInput.PrimaryMouseButtonClicked())
        {
            PlayerInput.primaryDoubleClicked = DoubleClick(ref PlayerInput.lastPrimaryClickPosition, ref PlayerInput.timeSincePrimaryClick);
        }
        if (PlayerInput.PrimaryMouseButtonDown()) { PlayerInput.lastPrimaryClickPosition = PlayerInput.mouseState.Position; }
        PlayerInput.secondaryDoubleClicked = false;
        if (PlayerInput.SecondaryMouseButtonClicked())
        {
            PlayerInput.secondaryDoubleClicked = DoubleClick(ref PlayerInput.lastSecondaryClickPosition, ref PlayerInput.timeSinceSecondaryClick);
        }
        if (PlayerInput.SecondaryMouseButtonDown()) { PlayerInput.lastSecondaryClickPosition = PlayerInput.mouseState.Position; }
        return false;
    }

    // Same rule as the game's local function in PlayerInput.Update.
    private static bool DoubleClick(ref Point lastClickPosition, ref double timeSinceClick)
    {
        bool doubleClicked = false;
        float dist = (PlayerInput.mouseState.Position - lastClickPosition).ToVector2().Length();
        if (timeSinceClick < 0.4f && dist < PlayerInput.MaxDoubleClickDistance)
        {
            doubleClicked = true;
            timeSinceClick = 0.4f;
        }
        else if (timeSinceClick < 0.4f)
        {
            lastClickPosition = PlayerInput.mouseState.Position;
        }
        if (!doubleClicked && dist < PlayerInput.MaxDoubleClickDistance) { timeSinceClick = 0.0; }
        return doubleClicked;
    }

    private static bool UpdateVariablePrefix()
    {
        if (!active) { return true; }
        PlayerInput.latestMouseState = MouseNow();
        return false;
    }

    private static bool WindowActivePrefix(ref bool __result)
    {
        if (!active) { return true; }
        __result = GameMain.Instance != null && !GameMain.IsExiting;
        return false;
    }

    private static MouseState MouseNow() => new MouseState(mouse.X, mouse.Y, scrollValue,
        leftDown ? ButtonState.Pressed : ButtonState.Released,
        middleDown ? ButtonState.Pressed : ButtonState.Released,
        rightDown ? ButtonState.Pressed : ButtonState.Released,
        ButtonState.Released, ButtonState.Released);

    private static void ReleaseAll()
    {
        leftDown = rightDown = middleDown = false;
        keysDown.Clear();
        active = false;
        SwapKeyboardList(false);
    }

    private static void SwapKeyboardList(bool useVirtual)
    {
        if (KeyboardKeysField == null) { return; }
        if (useVirtual)
        {
            virtualKeyList.Clear();
            virtualKeyList.AddRange(keysDown);
            if (realKeyList == null)
            {
                realKeyList = KeyboardKeysField.GetValue(null) as List<Keys> ?? new List<Keys>();
                KeyboardKeysField.SetValue(null, virtualKeyList);
            }
        }
        else if (realKeyList != null)
        {
            KeyboardKeysField.SetValue(null, realKeyList);
            realKeyList = null;
        }
    }

    private static void Advance(Job j)
    {
        try
        {
            if (!j.Steps.MoveNext())
            {
                j.Done.TrySetResult(new JsonObject
                {
                    ["ok"] = true,
                    ["ms"] = j.Watch.ElapsedMilliseconds,
                    ["log"] = new JsonArray(j.Log.Select(l => (JsonNode)l).ToArray()),
                    ["input"] = Status(),
                });
                job = null;
            }
        }
        catch (Exception e)
        {
            leftDown = rightDown = middleDown = false;
            keysDown.Clear();
            j.Done.TrySetResult(new JsonObject
            {
                ["ok"] = false,
                ["error"] = e.Message,
                ["log"] = new JsonArray(j.Log.Select(l => (JsonNode)l).ToArray()),
            });
            job = null;
        }
    }

    // ---------- script steps (run on the main thread, one yield = one frame) ----------

    private static IEnumerable<object> Execute(List<string> lines, Job j)
    {
        foreach (string line in lines)
        {
            string[] a = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string op = a[0].ToLowerInvariant();
            string rest = line.Length > a[0].Length ? line.Substring(a[0].Length).Trim() : "";
            switch (op)
            {
                case "move":
                    mouse = new Point(Int(a, 1), Int(a, 2));
                    yield return null;
                    break;
                case "click":
                case "dblclick":
                {
                    // optional "hold=SECONDS": keep the button down that long (some multiplayer UIs miss a one-frame click)
                    string holdArg = a.Skip(1).FirstOrDefault(x => x.StartsWith("hold=", StringComparison.OrdinalIgnoreCase));
                    double hold = holdArg != null ? double.Parse(holdArg.Substring(5), CultureInfo.InvariantCulture) : (op == "click" ? DefaultHold : 0);
                    a = a.Where(x => x != holdArg).ToArray();
                    string button = a.Length > 1 && !IsNumber(a[1]) ? a[1].ToLowerInvariant() : "left";
                    int xi = a.Length > 1 ? Array.FindIndex(a, 1, IsNumber) : -1;
                    if (xi > 0) { mouse = new Point(Int(a, xi), Int(a, xi + 1)); yield return null; }
                    int times = op == "dblclick" ? 2 : 1;
                    for (int t = 0; t < times; t++)
                    {
                        SetButton(button, true); yield return null;
                        var held = Stopwatch.StartNew();
                        while (held.Elapsed.TotalSeconds < hold) { yield return null; }
                        SetButton(button, false); yield return null;
                    }
                    j.Log.Add($"{op} {button} at {mouse.X},{mouse.Y} (under mouse: {Ui.Describe(GUI.MouseOn)})");
                    break;
                }
                case "down":
                case "up":
                    if (IsButton(a[1])) { SetButton(a[1], op == "down"); }
                    else if (op == "down") { keysDown.Add(Key(a[1])); }
                    else { keysDown.Remove(Key(a[1])); }
                    yield return null;
                    break;
                case "key":
                case "keys":
                {
                    Keys[] ks = a[1].Split('+').Select(Key).ToArray();
                    double seconds = a.Length > 2 ? Num(a, 2) : 0;
                    foreach (Keys k in ks) { keysDown.Add(k); }
                    var w = Stopwatch.StartNew();
                    do { yield return null; } while (w.Elapsed.TotalSeconds < seconds);
                    foreach (Keys k in ks) { keysDown.Remove(k); }
                    // Text boxes take editing keys through the keyboard dispatcher, not the keyboard state.
                    if (ks.Length == 1 && GUI.KeyboardDispatcher?.Subscriber is IKeyboardSubscriber sub)
                    {
                        if (ks[0] == Keys.Back) { sub.ReceiveCommandInput('\b'); }
                        else if (ks[0] is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Delete or Keys.Home or Keys.End)
                        {
                            sub.ReceiveSpecialInput(ks[0]);
                        }
                    }
                    yield return null;
                    break;
                }
                case "scroll":
                    // scroll N [X Y]: positive = up, negative = down. The wheel only works on the element under the mouse,
                    // so with X Y the mouse moves there first (one frame) and the wheel turns on the next.
                    if (a.Length >= 4 && IsNumber(a[2]) && IsNumber(a[3]))
                    {
                        mouse = new Point(Int(a, 2), Int(a, 3));
                        yield return null;
                    }
                    scrollValue += Int(a, 1) * 120;
                    j.Log.Add($"scroll {Int(a, 1)} at {mouse.X},{mouse.Y} (under mouse: {GUI.MouseOn?.GetType().Name ?? "none"})");
                    yield return null;
                    break;
                case "type":
                {
                    IKeyboardSubscriber sub = GUI.KeyboardDispatcher?.Subscriber ?? throw new InvalidOperationException("type: no text box has focus (click it first)");
                    sub.ReceiveTextInput(rest);
                    j.Log.Add($"typed {rest.Length} chars into {sub.GetType().Name}");
                    yield return null;
                    break;
                }
                case "wait":
                {
                    var w = Stopwatch.StartNew();
                    double seconds = Num(a, 1);
                    while (w.Elapsed.TotalSeconds < seconds) { yield return null; }
                    break;
                }
                case "frames":
                    for (int i = Int(a, 1); i > 0; i--) { yield return null; }
                    break;
                case "clickui":
                case "waitui":
                {
                    ParseUiArgs(rest, out string text, out int index, out bool right, out double timeout, out double? uiHold);
                    if (op == "waitui" && timeout <= 0) { timeout = 10; }
                    var w = Stopwatch.StartNew();
                    GUIComponent target;
                    while ((target = Ui.Find(text, index)) == null)
                    {
                        if (w.Elapsed.TotalSeconds >= timeout) { throw new InvalidOperationException($"{op}: no visible UI element with text '{text}'" + (index > 0 ? $" #{index}" : "")); }
                        yield return null;
                    }
                    if (op == "waitui") { j.Log.Add($"waitui found {Ui.Describe(target)}"); break; }
                    Rectangle r = target.Rect;
                    mouse = r.Center;
                    yield return null;   // hover first: GUI.MouseOn is updated from the mouse position
                    foreach (object f in Press(right ? "right" : "left", uiHold ?? DefaultHold)) { yield return f; }
                    j.Log.Add($"clickui '{text}' -> {Ui.Describe(target)} at {mouse.X},{mouse.Y}");
                    break;
                }
                case "moveworld":
                case "clickworld":
                case "moveitem":
                case "clickitem":
                {
                    string holdArg = a.Skip(1).FirstOrDefault(x => x.StartsWith("hold=", StringComparison.OrdinalIgnoreCase));
                    double hold = holdArg != null ? double.Parse(holdArg.Substring(5), CultureInfo.InvariantCulture) : DefaultHold;
                    var args = a.Skip(1).Where(x => x != holdArg).ToList();
                    bool right = args.Count > 0 && args[^1].Equals("right", StringComparison.OrdinalIgnoreCase);
                    if (right) { args.RemoveAt(args.Count - 1); }
                    bool isItem = op.EndsWith("item", StringComparison.Ordinal);
                    Func<Vector2> world = isItem ? ItemTarget(string.Join(" ", args)) : WorldTarget(args.ToArray(), 0);
                    string what = isItem ? Describe(P.Item(string.Join(" ", args))) : $"world {world().X:0},{world().Y:0}";
                    mouse = ToScreen(world(), j, what);
                    yield return null;   // hover
                    mouse = ToScreen(world(), j, null);
                    if (op.StartsWith("click", StringComparison.Ordinal))
                    {
                        foreach (object f in Press(right ? "right" : "left", hold)) { yield return f; }
                    }
                    j.Log.Add($"{op} {what} at screen {mouse.X},{mouse.Y} (under mouse: {Ui.Describe(GUI.MouseOn)}; character focus: {Describe(Character.Controlled?.FocusedItem)})");
                    break;
                }
                case "aim":
                case "fire":
                {
                    // aim X Y [sec] | aim item Q [sec] | aim char Q [sec]  (same for fire)
                    var args = a.Skip(1).ToList();
                    double seconds = op == "aim" ? 1 : 0.2;
                    if (args.Count >= 3 && double.TryParse(args[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
                    {
                        seconds = sec;
                        args.RemoveAt(args.Count - 1);
                    }
                    Func<Vector2> world;
                    if (args.Count >= 2 && args[0].Equals("item", StringComparison.OrdinalIgnoreCase)) { world = ItemTarget(string.Join(" ", args.Skip(1))); }
                    else if (args.Count >= 2 && args[0].Equals("char", StringComparison.OrdinalIgnoreCase))
                    {
                        Character c = P.Char(string.Join(" ", args.Skip(1)));
                        world = () => c.WorldPosition;
                    }
                    else { world = WorldTarget(args.ToArray(), 0); }
                    if (Character.Controlled == null) { throw new InvalidOperationException($"{op}: no controlled character"); }
                    var aimBind = Binding(InputType.Aim);
                    SetBinding(aimBind, true);
                    var w = Stopwatch.StartNew();
                    while (w.Elapsed.TotalSeconds < 0.3) { mouse = ToScreen(world(), j, null); yield return null; }   // raise the weapon
                    if (op == "fire")
                    {
                        var shoot = Binding(InputType.Shoot);
                        SetBinding(shoot, true);
                        w.Restart();
                        do { mouse = ToScreen(world(), j, null); yield return null; } while (w.Elapsed.TotalSeconds < seconds);
                        SetBinding(shoot, false);
                        yield return null;
                    }
                    else
                    {
                        w.Restart();
                        do { mouse = ToScreen(world(), j, null); yield return null; } while (w.Elapsed.TotalSeconds < seconds);
                    }
                    SetBinding(aimBind, false);
                    yield return null;
                    j.Log.Add($"{op} at world {world().X:0},{world().Y:0} (screen {mouse.X},{mouse.Y}) holding {Character.Controlled?.HeldItems.FirstOrDefault()?.Prefab.Identifier.Value ?? "nothing"}");
                    break;
                }
                case "chat":
                {
                    ChatBox chat = ChatBox.GetChatBox() ?? throw new InvalidOperationException("chat: no chat box (not in a round / lobby?)");
                    if (GUI.KeyboardDispatcher?.Subscriber != chat.InputBox)
                    {
                        // Default key map: ActiveChat = T (opens the chat in the active mode); Chat/RadioChat are unbound.
                        var bind = new[] { InputType.ActiveChat, InputType.Chat, InputType.RadioChat }.Select(Binding)
                            .FirstOrDefault(b => b.MouseButton != MouseButton.None || b.Key != Keys.None)
                            ?? throw new InvalidOperationException("chat: no chat key bound");
                        if (GUI.KeyboardDispatcher?.Subscriber != null) { GUI.KeyboardDispatcher.Subscriber = null; }   // the game only opens the chat when nothing has keyboard focus
                        SetBinding(bind, true); yield return null;
                        SetBinding(bind, false); yield return null;
                        var w = Stopwatch.StartNew();
                        while (GUI.KeyboardDispatcher?.Subscriber != chat.InputBox)
                        {
                            if (w.Elapsed.TotalSeconds > 2) { throw new InvalidOperationException("chat: the chat input box did not get focus after pressing the Chat key"); }
                            yield return null;
                        }
                    }
                    chat.InputBox.ReceiveTextInput(rest);
                    yield return null;
                    keysDown.Add(Keys.Enter); yield return null;
                    keysDown.Remove(Keys.Enter); yield return null;
                    j.Log.Add($"chat: sent {rest.Length} chars (input box now '{chat.InputBox.Text}', focused: {GUI.KeyboardDispatcher?.Subscriber == chat.InputBox})");
                    break;
                }
                case "quittomenu":
                {
                    // The way a player does it: Esc -> pause menu -> "Quit" -> "Yes" in the verification prompt.
                    if (Screen.Selected == GameMain.MainMenuScreen) { j.Log.Add("quittomenu: already in the main menu"); break; }
                    if (!GUI.PauseMenuOpen)
                    {
                        keysDown.Add(Keys.Escape); yield return null;
                        keysDown.Remove(Keys.Escape); yield return null;
                        var w = Stopwatch.StartNew();
                        while (!GUI.PauseMenuOpen)
                        {
                            if (w.Elapsed.TotalSeconds > 2) { throw new InvalidOperationException("quittomenu: Escape did not open the pause menu (a message box or the chat may have taken it)"); }
                            yield return null;
                        }
                        j.Log.Add("pause menu open");
                    }
                    string quitText = TextManager.Get("PauseMenuQuit").Value;
                    GUIComponent quit = null;
                    var wq = Stopwatch.StartNew();
                    while ((quit = Ui.Find(quitText, 0, exact: true)) == null)
                    {
                        if (wq.Elapsed.TotalSeconds > 3) { throw new InvalidOperationException($"quittomenu: no '{quitText}' button in the pause menu"); }
                        yield return null;
                    }
                    mouse = quit.Rect.Center; yield return null;
                    foreach (object f in Press("left", DefaultHold)) { yield return f; }
                    j.Log.Add($"clicked {Ui.Describe(quit)}");
                    var wv = Stopwatch.StartNew();
                    GUIMessageBox prompt = null;
                    while (wv.Elapsed.TotalSeconds < 3 && Screen.Selected != GameMain.MainMenuScreen)
                    {
                        prompt = GUIMessageBox.MessageBoxes.OfType<GUIMessageBox>().LastOrDefault(m => m.UserData as string == "verificationprompt");
                        if (prompt != null) { break; }
                        yield return null;
                    }
                    if (prompt != null)
                    {
                        yield return null;   // let it lay out
                        GUIButton yes = prompt.Buttons[0];
                        mouse = yes.Rect.Center; yield return null;
                        foreach (object f in Press("left", DefaultHold)) { yield return f; }
                        j.Log.Add($"confirmed {Ui.Describe(yes)}");
                    }
                    var wm = Stopwatch.StartNew();
                    while (Screen.Selected != GameMain.MainMenuScreen)
                    {
                        if (wm.Elapsed.TotalSeconds > 30) { throw new InvalidOperationException("quittomenu: not in the main menu after 30 s"); }
                        yield return null;
                    }
                    j.Log.Add("main menu");
                    break;
                }
                case "release":
                    ReleaseAll();
                    j.Log.Add("released, virtual input off");
                    yield break;
                default:
                    throw new InvalidOperationException($"unknown step '{line}'");
            }
        }
    }

    /// <summary>Multiplayer UIs can miss a one-frame click: while connected to a server, clicks hold 0.15 s unless hold= says otherwise.</summary>
    private static double DefaultHold => GameMain.Client != null ? 0.15 : 0;

    /// <summary>Press and release a mouse button, holding it <paramref name="hold"/> seconds (0 = one frame).</summary>
    private static IEnumerable<object> Press(string button, double hold)
    {
        SetButton(button, true); yield return null;
        var held = Stopwatch.StartNew();
        while (held.Elapsed.TotalSeconds < hold) { yield return null; }
        SetButton(button, false); yield return null;
    }

    private static Func<Vector2> WorldTarget(string[] a, int i)
    {
        if (a.Length < i + 2 || !IsNumber(a[i]) || !IsNumber(a[i + 1])) { throw new InvalidOperationException("expected world coordinates X Y"); }
        var v = new Vector2(float.Parse(a[i], CultureInfo.InvariantCulture), float.Parse(a[i + 1], CultureInfo.InvariantCulture));
        return () => v;
    }

    private static Func<Vector2> ItemTarget(string query)
    {
        Item item = P.Item(query);
        return () => item.WorldPosition;
    }

    private static string Describe(Item item) => item == null ? "nothing" : $"{item.Prefab.Identifier} #{item.ID}";

    /// <summary>World position to game pixels (current camera); logs once if it is off screen.</summary>
    private static Point ToScreen(Vector2 world, Job j, string what)
    {
        Camera cam = Screen.Selected?.Cam ?? throw new InvalidOperationException("no camera on this screen");
        Vector2 sp = cam.WorldToScreen(world);
        var p = new Point((int)Math.Round(sp.X), (int)Math.Round(sp.Y));
        if (what != null && (p.X < 0 || p.Y < 0 || p.X >= GameMain.GraphicsWidth || p.Y >= GameMain.GraphicsHeight))
        {
            j.Log.Add($"warning: {what} is off screen ({p.X},{p.Y}); teleport closer (P.TeleportTo) first");
        }
        return p;
    }

    private static KeyOrMouse Binding(InputType input) => GameSettings.CurrentConfig.KeyMap.Bindings[input];

    private static void SetBinding(KeyOrMouse bind, bool down)
    {
        switch (bind.MouseButton)
        {
            case MouseButton.PrimaryMouse: leftDown = down; return;
            case MouseButton.SecondaryMouse: rightDown = down; return;
            case MouseButton.MiddleMouse: middleDown = down; return;
            case MouseButton.None:
                if (down) { keysDown.Add(bind.Key); } else { keysDown.Remove(bind.Key); }
                return;
            default:
                throw new InvalidOperationException($"binding {bind.MouseButton} is not supported by virtual input");
        }
    }

    private static void ParseUiArgs(string rest, out string text, out int index, out bool right, out double timeout, out double? hold)
    {
        index = 0; right = false; timeout = 0; hold = null;
        var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 1)
        {
            string last = words[^1];
            if (last.StartsWith("hold=", StringComparison.OrdinalIgnoreCase)
                && double.TryParse(last.Substring(5), NumberStyles.Float, CultureInfo.InvariantCulture, out double h)) { hold = h; }
            else if (last.StartsWith("#") && int.TryParse(last.Substring(1), out int i)) { index = i; }
            else if (last.Equals("right", StringComparison.OrdinalIgnoreCase)) { right = true; }
            else if (double.TryParse(last, NumberStyles.Float, CultureInfo.InvariantCulture, out double s)) { timeout = s; }
            else { break; }
            words.RemoveAt(words.Count - 1);
        }
        text = string.Join(" ", words).Trim('"');
    }

    private static bool IsButton(string s) => s.ToLowerInvariant() is "left" or "right" or "middle";

    private static void SetButton(string button, bool down)
    {
        switch (button.ToLowerInvariant())
        {
            case "left": leftDown = down; break;
            case "right": rightDown = down; break;
            case "middle": middleDown = down; break;
            default: throw new InvalidOperationException($"unknown mouse button '{button}'");
        }
    }

    private static Keys Key(string name) =>
        Enum.TryParse(name, ignoreCase: true, out Keys k) ? k : throw new InvalidOperationException($"unknown key '{name}' (use Microsoft.Xna.Framework.Input.Keys names)");

    private static bool IsNumber(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    private static int Int(string[] a, int i) => i < a.Length && int.TryParse(a[i], out int v) ? v : throw new InvalidOperationException($"missing number in '{string.Join(" ", a)}'");
    private static double Num(string[] a, int i) => i < a.Length && double.TryParse(a[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : throw new InvalidOperationException($"missing number in '{string.Join(" ", a)}'");
}

/// <summary>What is on screen: the GUI components the game drew last frame (GUI.updateList).</summary>
internal static class Ui
{
    public static string TextOf(GUIComponent c)
    {
        try
        {
            return c switch
            {
                GUIButton b => b.Text?.Value,
                GUITickBox t => t.Text?.Value,
                GUITextBox tb => tb.Text,
                GUIDropDown d => d.Text?.Value,
                GUITextBlock tbl => tbl.Text?.SanitizedValue,
                _ => null,
            };
        }
        catch (Exception) { return null; }
    }

    // GUI.updateList is cleared and rebuilt during the update, so the plugin hooks can see it empty.
    // Keep what was actually drawn in the last frame instead.
    private static volatile GUIComponent[] lastDrawn = Array.Empty<GUIComponent>();

    internal static void DrawPostfix()
    {
        lock (GUI.mutex) { lastDrawn = GUI.updateList.ToArray(); }
    }

    public static IEnumerable<GUIComponent> Visible() =>
        lastDrawn.Where(c => c.Visible && c.Rect.Width > 0 && c.Rect.Height > 0);

    private static bool Clickable(GUIComponent c) => c is GUIButton or GUITickBox or GUITextBox or GUIDropDown;

    /// <summary>Visible element whose text contains <paramref name="text"/>; a text block inside a button resolves to the button.</summary>
    public static GUIComponent Find(string text, int index, bool exact = false)
    {
        var matches = new List<GUIComponent>();
        foreach (GUIComponent c in Visible())
        {
            string t = TextOf(c);
            if (t == null || t.IndexOf(text, StringComparison.OrdinalIgnoreCase) < 0) { continue; }
            GUIComponent target = c;
            for (GUIComponent p = c; p != null; p = p.Parent)
            {
                if (Clickable(p)) { target = p; break; }
            }
            if (!matches.Contains(target)) { matches.Add(target); }
        }
        if (exact) { matches = matches.Where(m => string.Equals(TextOf(m)?.Trim(), text, StringComparison.OrdinalIgnoreCase)).ToList(); }
        // Exact matches first, then shorter texts (so "Start" prefers "Start" over "Start a new campaign").
        matches = matches.OrderBy(m => string.Equals(TextOf(m)?.Trim(), text, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                         .ThenBy(m => TextOf(m)?.Length ?? int.MaxValue).ToList();
        return index < matches.Count ? matches[index] : null;
    }

    private static GUIComponent ClickableAncestor(GUIComponent c)
    {
        for (GUIComponent p = c.Parent; p != null; p = p.Parent) { if (Clickable(p)) { return p; } }
        return null;
    }

    public static string Describe(GUIComponent c)
    {
        if (c == null) { return "nothing"; }
        string t = TextOf(c);
        return $"{c.GetType().Name}{(string.IsNullOrEmpty(t) ? "" : $" '{Trim(t)}'")} [{c.Rect.X},{c.Rect.Y} {c.Rect.Width}x{c.Rect.Height}]";
    }

    private static string Trim(string s) => s.Length > 60 ? s.Substring(0, 60) + "…" : s.Replace("\n", " ");

    /// <summary>GET /ui: visible elements with text (or all clickable ones), centers in game pixels.</summary>
    /// <param name="type">only elements whose type name contains this (e.g. Button)</param>
    /// <param name="clickableOnly">only buttons / tick boxes / text boxes / drop-downs</param>
    public static JsonObject Dump(string contains, bool all, int max, string type = null, bool clickableOnly = false)
    {
        var list = new JsonArray();
        int count = 0;
        foreach (GUIComponent c in Visible())
        {
            string t = TextOf(c);
            bool clickable = Clickable(c);
            if (!all && string.IsNullOrWhiteSpace(t) && !clickable) { continue; }
            if (clickableOnly && !clickable) { continue; }
            if (type != null && c.GetType().Name.IndexOf(type, StringComparison.OrdinalIgnoreCase) < 0) { continue; }
            // A button's own label block repeats the button's text: list only the button.
            if (!all && !clickable && t != null && ClickableAncestor(c) is GUIComponent owner && TextOf(owner) == t) { continue; }
            if (contains != null && (t == null || t.IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0)) { continue; }
            if (++count > max) { continue; }
            var o = new JsonObject
            {
                ["type"] = c.GetType().Name,
                ["center"] = new JsonArray(c.Rect.Center.X, c.Rect.Center.Y),
                ["rect"] = new JsonArray(c.Rect.X, c.Rect.Y, c.Rect.Width, c.Rect.Height),
            };
            if (!string.IsNullOrEmpty(t)) { o["text"] = Trim(t); }
            if (clickable) { o["clickable"] = true; }
            if (!c.Enabled) { o["enabled"] = false; }
            if (c is GUITickBox tick) { o["selected"] = tick.Selected; }
            if (c is GUITextBox box)
            {
                o["text"] = Trim(box.Text ?? "");
                o["focused"] = GUI.KeyboardDispatcher?.Subscriber == box;
            }
            if (c.UserData != null && c.UserData is not GUIComponent) { o["userData"] = Trim(c.UserData.ToString() ?? ""); }
            list.Add(o);
        }
        return new JsonObject
        {
            ["screenSize"] = new JsonArray(GameMain.GraphicsWidth, GameMain.GraphicsHeight),
            ["screen"] = Screen.Selected?.GetType().Name,
            ["mouseOn"] = Describe(GUI.MouseOn),
            ["focusedTextBox"] = GUI.KeyboardDispatcher?.Subscriber?.GetType().Name,
            ["messageBoxes"] = GUIMessageBox.MessageBoxes.Count,
            ["count"] = count,
            ["elements"] = list,
        };
    }
}
#endif
