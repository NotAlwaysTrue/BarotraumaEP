#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

namespace Barotrauma.Plugins;

internal static class PluginAbiPreflight
{
    private static readonly string? gameAssemblyName = typeof(GameMain).Assembly.GetName().Name;
    private static readonly string? coreAssemblyName = typeof(Identifier).Assembly.GetName().Name;
    private static readonly string? physicsAssemblyName = typeof(FarseerPhysics.Dynamics.World).Assembly.GetName().Name;

    internal enum Disposition { Required, Optional, DisableLuaCsUpdatePriority }

    internal static IEnumerable<(string Description, Disposition Handling)> FindMissingGameMembers(
        Assembly assembly, Assembly mainPluginAssembly)
    {
        if (string.IsNullOrEmpty(assembly.Location)) { yield break; }

        using ModuleDefinition module = ModuleDefinition.ReadModule(assembly.Location);
        foreach (var use in FindMissingGameMembers(module, assembly, assembly == mainPluginAssembly))
        {
            yield return use;
        }
    }

    internal static IEnumerable<(string Description, Disposition Handling)> FindMissingGameMembers(
        ModuleDefinition module, Assembly assembly, bool isMainAssembly)
    {
        Module runtimeModule = assembly.ManifestModule;
        if (module.Mvid != runtimeModule.ModuleVersionId)
        {
            throw new FileLoadException("The plugin assembly changed while it was being loaded.", assembly.Location);
        }

        ModuleHandle runtimeHandle = runtimeModule.ModuleHandle;
        var missing = new Dictionary<int, MemberReference>();
        foreach (MemberReference member in module.GetMemberReferences())
        {
            if (member.DeclaringType?.GetElementType().Scope is not AssemblyNameReference scope ||
                (!string.Equals(scope.Name, gameAssemblyName, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(scope.Name, coreAssemblyName, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(scope.Name, physicsAssemblyName, StringComparison.OrdinalIgnoreCase))) { continue; }

            int token = member.MetadataToken.ToInt32();
            try
            {
                // Resolve against the assemblies the plugin would actually bind to, including inherited members.
                if (member is FieldReference)
                {
                    // Module.ResolveField's literal-field fallback can mask a missing field on a MemberRef.
                    runtimeHandle.ResolveFieldHandle(token);
                }
                else
                {
                    runtimeHandle.ResolveMethodHandle(token);
                }
            }
            catch (Exception e) when (e is MissingMemberException or TypeLoadException)
            {
                missing.Add(token, member);
            }
            catch (Exception e) when (member.ContainsGenericParameter && (e is ArgumentException or BadImageFormatException))
            {
                // Some open signatures require a caller's generic context to resolve.
            }
        }

        if (missing.Count == 0) { yield break; }

        // A plugin can declare an exact member signature when all uses are guarded by a runtime capability check.
        HashSet<string?> optionalMembers = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(attribute => attribute.Key == "ProjectEP.OptionalGameMember")
            .Select(attribute => attribute.Value)
            .ToHashSet(StringComparer.Ordinal);

        // A single MemberRef token can be shared by both a disabled prefix and live plugin code.
        // Deduplicate repeated instructions only within the same caller.
        var reported = new HashSet<int>();
        bool deferredPriority = false;
        string? directCaller = null;
        foreach (TypeDefinition type in module.GetTypes())
        {
            foreach (MethodDefinition caller in type.Methods)
            {
                if (!caller.HasBody) { continue; }
                reported.Clear();
                foreach (var instruction in caller.Body.Instructions)
                {
                    var reference = instruction.Operand as MemberReference;
                    if (reference is GenericInstanceMethod instance) { reference = instance.ElementMethod; }
                    if (reference == null) { continue; }
                    // Disabling a Harmony registration cannot protect a direct call or a delegate.
                    if (isMainAssembly && LuaCsCompatibility.IsPriorityPrefix(reference))
                    {
                        directCaller ??= caller.FullName;
                    }
                    int token = reference.MetadataToken.ToInt32();
                    if (!missing.TryGetValue(token, out var member) || !reported.Add(token)) { continue; }

                    var handling = Disposition.Required;
                    if (optionalMembers.Contains(member.FullName))
                    {
                        handling = Disposition.Optional;
                    }
                    else if (isMainAssembly && LuaCsCompatibility.CoversUpdatePriorityReference(module, caller, member))
                    {
                        handling = Disposition.DisableLuaCsUpdatePriority;
                        deferredPriority = true;
                    }
                    yield return ($"{member.FullName} referenced by {caller.FullName}", handling);
                }
            }
        }
        if (deferredPriority && directCaller != null)
        {
            yield return ($"LuaCs MapEntity_UpdateAll_Pre also referenced directly by {directCaller}", Disposition.Required);
        }
    }
}
