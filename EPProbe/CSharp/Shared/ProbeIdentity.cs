using System;
using System.IO;

namespace EPProbe;

/// <summary>
/// Everything that tells this probe apart from another build of it (e.g. a fork running next to it in another game):
/// name, ports, data folder, test-save prefix. A fork changes the probe's identity here and in tools/ProbeIdentity.ps1
/// (plus the package metadata: ModName in ModBuild.props, name in filelist.xml).
/// </summary>
internal static class ProbeIdentity
{
    /// <summary>Probe name: content package name (must equal ModName / filelist.xml), data folder name, prefix of runtime names.</summary>
    public const string Name = "EPProbe";

    /// <summary>Preferred HTTP ports (127.0.0.1). If taken, the next free one is used; the real port is in the info file.</summary>
    public const int ClientPort = 27190;
    public const int ServerPort = 27191;

    /// <summary>File-name prefix of the probe's own campaign saves; every other save is refused.</summary>
    public const string TestSavePrefix = Name + "_";

    /// <summary>Assembly-name prefix of compiled /eval snippets.</summary>
    public const string SnippetAssemblyPrefix = Name + "Snippet";

    /// <summary>DebugConsole message handler id.</summary>
    public const string LogHandlerId = Name + ".Log";

    /// <summary>
    /// Level seed of campaign fixtures. A value, not a name: keep it unchanged in forks so fixtures stay the same levels.
    /// </summary>
    public const string FixtureSeed = "BTProbe";

    /// <summary>
    /// Slot name: set when this game folder is a slot copy (tools\slot.ps1 writes <see cref="SlotFileName"/> next to the exe), so
    /// several games can run side by side without sharing info files, backups or screenshots. Null for the normal install.
    /// </summary>
    public static string Slot { get; } = ReadSlot();

    /// <summary>Slot marker file in the game folder: lower-case probe name + "-slot.txt" (btprobe-slot.txt), so a fork reads its own.</summary>
    public static string SlotFileName => Name.ToLowerInvariant() + "-slot.txt";

    private static string ReadSlot()
    {
        try
        {
            string file = Path.Combine(AppContext.BaseDirectory, SlotFileName);
            if (!File.Exists(file)) { return null; }
            string name = File.ReadAllText(file).Trim();
            foreach (char c in name) { if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_') { return null; } }
            return name.Length > 0 && name.Length <= 32 ? name : null;
        }
        catch { return null; }
    }

    /// <summary>%LOCALAPPDATA%\&lt;Name&gt; (slot copies: %LOCALAPPDATA%\&lt;Name&gt;\slots\&lt;slot&gt;): info files (&lt;side&gt;.json), server-backup\, shots\.</summary>
    public static string DataDir
    {
        get
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Name);
            return Slot == null ? dir : Path.Combine(dir, "slots", Slot);
        }
    }

    /// <summary>The same folder as shown in messages and help.</summary>
    public static string DataDirDisplay => @"%LOCALAPPDATA%\" + Name + (Slot == null ? "" : @"\slots\" + Slot);
}
