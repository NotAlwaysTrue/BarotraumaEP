using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Barotrauma;

namespace EPProbe;

/// <summary>
/// EPProbe's own campaign saves. Every file EPProbe creates, loads, saves or deletes has a file name starting with
/// <see cref="Prefix"/>; anything else (the user's own saves) is refused. Folders are the game's own
/// (SaveUtil.GetSaveFolder: %LOCALAPPDATA%\Daedalic Entertainment GmbH\Barotrauma[\Multiplayer], or the custom SavePath).
/// </summary>
internal static class TestSaves
{
    public const string Prefix = ProbeIdentity.TestSavePrefix;

    /// <summary>"x" -> "EPProbe_x". Only letters, digits, '_' and '-'.</summary>
    public static string FileBase(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) { name = "Test"; }
        name = name.Trim();
        if (name.EndsWith(".save", StringComparison.OrdinalIgnoreCase)) { name = name.Substring(0, name.Length - 5); }
        if (!name.StartsWith(Prefix, StringComparison.Ordinal)) { name = Prefix + name; }
        foreach (char c in name)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-')) { throw new ArgumentException($"test save name '{name}': only letters, digits, '_' and '-'"); }
        }
        return name;
    }

    public static string Folder(bool multiplayer) =>
        Path.GetFullPath(SaveUtil.GetSaveFolder(multiplayer ? SaveUtil.SaveType.Multiplayer : SaveUtil.SaveType.Singleplayer));

    public static string PathFor(string name, bool multiplayer) => Path.Combine(Folder(multiplayer), FileBase(name) + ".save");

    /// <summary>True only for an EPProbe_*.save in one of the game's save folders (or the client's download folder).</summary>
    public static bool IsTestPath(string path)
    {
        if (string.IsNullOrEmpty(path)) { return false; }
        string full = Path.GetFullPath(path);
        if (!Path.GetFileName(full).StartsWith(Prefix, StringComparison.Ordinal)) { return false; }
        string dir = Path.GetDirectoryName(full);
        return AllFolders().Any(f => string.Equals(Path.GetFullPath(f), dir, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> AllFolders()
    {
        yield return Folder(false);
        yield return Folder(true);
        yield return Path.GetFullPath(SaveUtil.CampaignDownloadFolder);
    }

    /// <summary>Throws unless the running session's save path is a test save: protects the user's own campaigns from EPProbe writes.</summary>
    public static void RequireTestSession()
    {
        GameSession s = GameMain.GameSession ?? throw new InvalidOperationException("no game session");
        if (s.Campaign == null) { throw new InvalidOperationException("not a campaign"); }
        if (!IsTestPath(s.DataPath.SavePath))
        {
            throw new InvalidOperationException($"the running campaign is not a {ProbeIdentity.Name} test save (its save would be written); refusing. Use P.StartTestCampaign/P.LoadTestSave.");
        }
    }

    /// <summary>All EPProbe_* files in the save folders (saves, *_CharacterData.xml, and the hidden backups .EPProbe_*.bkN).</summary>
    public static List<string> Files()
    {
        var list = new List<string>();
        foreach (string folder in AllFolders().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(folder)) { continue; }
            // SaveUtil backups are hidden files named ".<save>.save.bkN" / ".<save>_CharacterData.xml.bkN".
            list.AddRange(System.IO.Directory.EnumerateFiles(folder, "*" + Prefix + "*", SearchOption.TopDirectoryOnly)
                .Where(f => Path.GetFileName(f).TrimStart('.').StartsWith(Prefix, StringComparison.Ordinal)));
        }
        return list;
    }

    public static JsonObject List()
    {
        var arr = new JsonArray();
        foreach (string f in Files().OrderBy(f => f))
        {
            var info = new FileInfo(f);
            arr.Add(new JsonObject
            {
                ["path"] = f,
                ["bytes"] = info.Length,
                ["modified"] = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
            });
        }
        return new JsonObject
        {
            ["singleplayerFolder"] = Folder(false),
            ["multiplayerFolder"] = Folder(true),
            ["files"] = arr,
            ["currentSession"] = GameMain.GameSession?.DataPath.SavePath,
        };
    }

    /// <summary>
    /// Delete EPProbe_* files. <paramref name="name"/> null = all; otherwise only that save (and its backups / character data).
    /// The save of the running session is skipped.
    /// </summary>
    public static JsonObject Delete(string name = null)
    {
        string only = name == null ? null : FileBase(name);
        string current = GameMain.GameSession?.DataPath.SavePath;
        string currentBase = string.IsNullOrEmpty(current) ? null : Path.GetFileNameWithoutExtension(current);
        var deleted = new JsonArray();
        var skipped = new JsonArray();
        foreach (string f in Files())
        {
            string file = Path.GetFileName(f);
            bool backup = file.StartsWith(".", StringComparison.Ordinal);
            file = file.TrimStart('.');
            if (!file.StartsWith(Prefix, StringComparison.Ordinal)) { continue; }   // paranoia: never anything else
            if (backup && !file.Contains(".bk", StringComparison.Ordinal)) { continue; }
            if (only != null && !BelongsTo(file, only)) { continue; }
            if (currentBase != null && IsTestPath(current) && BelongsTo(file, currentBase) && GameMain.GameSession != null)
            {
                skipped.Add((JsonNode)(f + " (save of the running session)"));
                continue;
            }
            try
            {
                File.Delete(f);
                deleted.Add((JsonNode)f);
            }
            catch (Exception e)
            {
                skipped.Add((JsonNode)($"{f} ({e.Message})"));
            }
        }
        return new JsonObject { ["deleted"] = deleted, ["skipped"] = skipped };
    }

    /// <summary>EPProbe_x.save, EPProbe_x.save.bk1, EPProbe_x_CharacterData.xml(.bk1) belong to EPProbe_x.</summary>
    private static bool BelongsTo(string file, string fileBase) =>
        file.Equals(fileBase + ".save", StringComparison.Ordinal)
        || file.StartsWith(fileBase + ".save.bk", StringComparison.Ordinal)
        || file.StartsWith(fileBase + "_CharacterData.xml", StringComparison.Ordinal);

    /// <summary>Remove one test save (all its files) before creating it anew.</summary>
    public static void DeleteForNew(string path)
    {
        if (!IsTestPath(path)) { throw new InvalidOperationException($"not a test save path: {path}"); }
        Delete(Path.GetFileNameWithoutExtension(path));
    }
}
