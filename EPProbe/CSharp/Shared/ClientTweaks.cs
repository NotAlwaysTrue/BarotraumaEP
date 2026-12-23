#if CLIENT
using Barotrauma;
using HarmonyLib;

namespace EPProbe;

/// <summary>
/// Removes the two things that otherwise need a human (or screen automation) while an agent drives the game:
/// - the "press any key to continue" wait after the initial load (the intro videos are skipped by starting the game
///   with -skipintro: they are already playing when a plugin loads);
/// - single-player rounds pausing when the game window loses focus (the user keeps working in other windows).
/// PauseOnFocusLost is only overridden in memory: a prefix on SaveCurrentConfig writes the user's own value
/// back while saving, so config_player.xml never changes because of this.
/// </summary>
internal static class ClientTweaks
{
    private static bool? userPauseOnFocusLost;

    public static void Apply(Harmony harmony)
    {
        GameMain.waitForKeyHit = false;

        harmony.Patch(AccessTools.Method(typeof(GameSettings), nameof(GameSettings.SaveCurrentConfig)),
            prefix: new HarmonyMethod(typeof(ClientTweaks), nameof(SavePrefix)),
            finalizer: new HarmonyMethod(typeof(ClientTweaks), nameof(SaveFinalizer)));
        Screenshot.Install(harmony);
        Input.Install(harmony);

        userPauseOnFocusLost = GameSettings.CurrentConfig.PauseOnFocusLost;
        SetPause(false);
    }

    public static void Revert()
    {
        Screenshot.Cancel();
        Input.Shutdown();
        if (userPauseOnFocusLost is bool original) { SetPause(original); }
        userPauseOnFocusLost = null;
    }

    private static void SetPause(bool value)
    {
        GameSettings.Config config = GameSettings.CurrentConfig;
        config.PauseOnFocusLost = value;
        GameSettings.currentConfig = config;   // direct field write: SetCurrentConfig would also re-apply graphics/audio
    }

    private static void SavePrefix()
    {
        // The user may have toggled the option in the settings menu meanwhile; that new value is theirs.
        if (userPauseOnFocusLost is bool original && GameSettings.CurrentConfig.PauseOnFocusLost == false)
        {
            SetPause(original);
        }
        else if (userPauseOnFocusLost != null)
        {
            userPauseOnFocusLost = GameSettings.CurrentConfig.PauseOnFocusLost;
        }
    }

    private static void SaveFinalizer()
    {
        if (userPauseOnFocusLost != null)
        {
            userPauseOnFocusLost = GameSettings.CurrentConfig.PauseOnFocusLost;
            SetPause(false);
        }
    }
}
#endif
