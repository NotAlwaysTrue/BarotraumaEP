using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Barotrauma;

namespace EPProbe;

/// <summary>
/// Content package list control, so an agent never needs the mod menu.
/// Names: exact content package name, case-insensitive. Local packages win over workshop ones with the same name;
/// prefix "workshop:" or "local:" to choose explicitly.
/// Local packages with plugins are approved (same as clicking "I understand the risks"); workshop ones are not.
/// Client and dedicated server share config_player.xml, so saving here also changes the server's list on its next start.
/// </summary>
internal static class Mods
{
    public static JsonObject List()
    {
        var enabled = new JsonArray();
        foreach (RegularPackage p in ContentPackageManager.EnabledPackages.Regular)
        {
            enabled.Add((JsonNode)Describe(p));
        }
        var local = new JsonArray(ContentPackageManager.LocalPackages.Regular.Select(p => (JsonNode)p.Name).ToArray());
        var workshop = new JsonArray(ContentPackageManager.WorkshopPackages.Regular.Select(p => (JsonNode)p.Name).ToArray());
        // One entry per installed package with its enabled flag, for before/after diffs and restore. "order" is the load order (-1 = disabled).
        var enabledList = ContentPackageManager.EnabledPackages.Regular.ToList();
        var packages = new JsonArray();
        foreach ((string source, IEnumerable<RegularPackage> set) in new[]
                 {
                     ("local", (IEnumerable<RegularPackage>)ContentPackageManager.LocalPackages.Regular),
                     ("workshop", ContentPackageManager.WorkshopPackages.Regular),
                 })
        {
            foreach (RegularPackage p in set)
            {
                int order = enabledList.IndexOf(p);
                packages.Add((JsonNode)new JsonObject
                {
                    ["name"] = p.Name,
                    ["source"] = source,
                    ["enabled"] = order >= 0,
                    ["order"] = order,
                    ["plugin"] = p.Files.OfType<PluginInfoFile>().Any(),
                });
            }
        }
        return new JsonObject
        {
            ["core"] = ContentPackageManager.EnabledPackages.Core?.Name,
            ["packages"] = packages,
            ["enabled"] = enabled,
            ["failed"] = new JsonArray(ContentPackageManager.EnabledPackages.FailedRegular.Select(p => (JsonNode)p.Name).ToArray()),
            ["installedLocal"] = local,
            ["installedWorkshop"] = workshop,
        };
    }

    private static JsonObject Describe(ContentPackage p)
    {
        var o = new JsonObject
        {
            ["name"] = p.Name,
            ["source"] = ContentPackageManager.LocalPackages.Regular.Contains(p) ? "local" : "workshop",
            ["path"] = p.Path,
        };
        PluginInfoFile plugin = p.Files.OfType<PluginInfoFile>().FirstOrDefault();
        if (plugin != null)
        {
            o["plugin"] = true;
            o["pluginLoaded"] = Barotrauma.Plugins.PluginLoader.LoadedPlugins.Any(lp => lp.Info == plugin);
            o["needsApproval"] = plugin.PromptWarning;
        }
        return o;
    }

    private static RegularPackage Find(string spec, List<string> errors)
    {
        spec = spec.Trim();
        string source = null;
        if (spec.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase)) { source = "workshop"; spec = spec.Substring(9).Trim(); }
        else if (spec.StartsWith("local:", StringComparison.OrdinalIgnoreCase)) { source = "local"; spec = spec.Substring(6).Trim(); }
        IEnumerable<RegularPackage> candidates = source switch
        {
            "workshop" => ContentPackageManager.WorkshopPackages.Regular,
            "local" => ContentPackageManager.LocalPackages.Regular,
            _ => ContentPackageManager.LocalPackages.Regular.Concat(ContentPackageManager.WorkshopPackages.Regular),
        };
        RegularPackage found = candidates.FirstOrDefault(p => p.Name.Equals(spec, StringComparison.OrdinalIgnoreCase));
        if (found == null) { errors.Add($"package '{spec}' not found ({source ?? "local or workshop"})"); }
        return found;
    }

    /// <summary>mode: "enable" (append), "disable" (remove), "set" (exact ordered list).</summary>
    public static JsonObject Change(string mode, IEnumerable<string> specs, bool save)
    {
        var errors = new List<string>();
        var targets = specs.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => Find(s, errors)).Where(p => p != null).ToList();
        if (errors.Count > 0)
        {
            return new JsonObject { ["ok"] = false, ["errors"] = new JsonArray(errors.Select(e => (JsonNode)e).ToArray()) };
        }

        List<RegularPackage> current = ContentPackageManager.EnabledPackages.Regular.ToList();
        List<RegularPackage> next = mode switch
        {
            "enable" => current.Concat(targets.Where(t => !current.Contains(t))).ToList(),
            "disable" => current.Where(p => !targets.Contains(p)).ToList(),
            "set" => targets.Distinct().ToList(),
            _ => throw new ArgumentException(mode),
        };
        // Never drop EPProbe itself through this route.
        RegularPackage self = current.FirstOrDefault(p => p.Name.Equals(ProbeIdentity.Name, StringComparison.OrdinalIgnoreCase));
        if (self != null && !next.Contains(self)) { next.Add(self); }

        // Same-name duplicates (e.g. local and workshop Item Push Button) cannot both be enabled.
        var dupes = next.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dupes.Count > 0)
        {
            return new JsonObject { ["ok"] = false, ["errors"] = new JsonArray(dupes.Select(d => (JsonNode)$"two packages named '{d}' would be enabled; disable one (prefix local:/workshop:)").ToArray()) };
        }

        var approved = new JsonArray();
        // 本地和创意工坊的插件 mod 一视同仁: 要启用的都自动批准 (等同菜单里"我了解风险"). 批准记录会保留在游戏的已批准程序集文件里.
        var toApprove = next.Where(p => p.Files.OfType<PluginInfoFile>().Any(f => f.PromptWarning)).ToList();
        if (toApprove.Count > 0)
        {
            Approvals.Approve(toApprove);
            foreach (var p in toApprove) { approved.Add((JsonNode)p.Name); }
        }

        ContentPackageManager.EnabledPackages.SetRegular(next);
        if (save) { GameSettings.SaveCurrentConfig(); }

        JsonObject result = List();
        result["approvedNow"] = approved;
        result["saved"] = save;
        return result;
    }

    public static IEnumerable<string> ParseNames(Request r)
    {
        string names = r.Get("names");
        IEnumerable<string> fromQuery = names == null ? Enumerable.Empty<string>() : names.Split('|');
        IEnumerable<string> fromBody = (r.Body ?? "").Replace("\r", "").Split('\n');
        return fromQuery.Concat(fromBody).Select(s => s.Trim()).Where(s => s.Length > 0);
    }
}
