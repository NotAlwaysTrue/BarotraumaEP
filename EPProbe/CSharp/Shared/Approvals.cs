using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Barotrauma;

namespace EPProbe;

/// <summary>
/// Plugin approvals (Data/approvedassemblies.xml, keyed by DLL path + MD5). The game reads that file once at startup and
/// rewrites it from memory on every approval, so the client and the dedicated server would overwrite each other's
/// entries. Everything here first merges the file back into memory, then saves through the game's own code path.
/// </summary>
internal static class Approvals
{
    /// <summary>Re-read the file so entries written by the other process since our startup are kept.</summary>
    public static void MergeFromDisk()
    {
        string file = ContentPackageManager.ApprovedAssembliesFilePath;
        if (!File.Exists(file)) { return; }
        XDocument doc = XDocument.Load(file);
        foreach (XElement e in doc.Root?.Elements() ?? Enumerable.Empty<XElement>())
        {
            string path = e.GetAttributeString("filePath", "");
            string hash = e.GetAttributeString("hash", "");
            if (path.Length > 0 && hash.Length > 0)
            {
                ContentPackageManager.ApprovedAssemblies[path] = Md5Hash.StringAsHash(hash);
            }
        }
    }

    /// <summary>Approve local packages (same as "I understand the risks" in the mod menu), keeping other approvals.</summary>
    public static void Approve(IEnumerable<ContentPackage> packages)
    {
        MergeFromDisk();
        ContentPackageManager.ApproveContentPackages(packages);
    }

    /// <summary>
    /// Approve a DLL that is not installed yet: <paramref name="builtDll"/> is hashed and recorded under
    /// <paramref name="installedPath"/>, so the game does not ask on its next start once the identical file is deployed there.
    /// Used before redeploying a plugin while the game is running. Returns the hash.
    /// </summary>
    public static string PreApprove(string builtDll, string installedPath)
    {
        Md5Hash hash = Md5Hash.CalculateForFile(builtDll, Md5Hash.StringHashOptions.BytePerfect);
        MergeFromDisk();
        ContentPackageManager.ApprovedAssemblies[installedPath.Replace('\\', '/')] = hash;
        ContentPackageManager.ApproveContentPackages(Enumerable.Empty<ContentPackage>());   // saves the file
        return hash.StringRepresentation;
    }
}
