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

    /// <summary>%LOCALAPPDATA%\&lt;Name&gt;: info files (&lt;side&gt;.json), server-backup\, shots\.</summary>
    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Name);

    /// <summary>The same folder as shown in messages and help.</summary>
    public const string DataDirDisplay = @"%LOCALAPPDATA%\" + Name;
}
