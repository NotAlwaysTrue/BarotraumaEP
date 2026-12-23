#nullable enable

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;
using Mono.Cecil;

namespace Barotrauma.Plugins;

internal static class LuaCsCompatibility
{
    private const string UpdatePriorityOwner = "LuaCsForBarotrauma.UpdatePriority";
    private const string UpdatePriorityServiceName = "Barotrauma.LuaCs.UpdatePriorityService";
    private const string EventPatchesServiceName = "Barotrauma.LuaCs.HarmonyEventPatchesService";

    // The fast path omits the whole callback, so a matching dictionary shape alone
    // isn't sufficient. Check the audited empty-subscriber behavior, independent of
    // assembly version, token numbering and compiler-generated closure numbering.
    private static bool HasKnownOxygenBehavior(MethodInfo prefix, Type service, Type key)
    {
        string path = prefix.Module.Assembly.Location;
        if (string.IsNullOrEmpty(path)) { return false; }
        using var module = ModuleDefinition.ReadModule(path);
        if (module.Mvid != prefix.Module.ModuleVersionId ||
            module.LookupToken(prefix.MetadataToken) is not MethodDefinition callback ||
            module.LookupToken(service.MetadataToken) is not TypeDefinition publisher ||
            module.LookupToken(key.MetadataToken) is not TypeDefinition keyType) { return false; }

        var publish = publisher.Methods.SingleOrDefault(m => m.Name == "PublishEvent" && m.HasGenericParameters);
        var convert = keyType.Methods.SingleOrDefault(m => m.Name == "op_Implicit" &&
            m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == typeof(Type).FullName);
        if (publish == null || convert == null) { return false; }

        // Cecil renders member references by signature. Changes to any of these
        // methods turn off only the optimization, never the event or plugin.
        var lines = new List<string>();
        foreach (var method in new[] { callback, publish, convert })
        {
            if (!method.HasBody) { return false; }
            lines.Add(method.FullName);
            foreach (var instruction in method.Body.Instructions) { lines.Add(instruction.ToString()); }
            foreach (var handler in method.Body.ExceptionHandlers)
            {
                lines.Add($"{handler.HandlerType}:{handler.CatchType?.FullName}:{handler.TryStart?.Offset}:" +
                    $"{handler.TryEnd?.Offset}:{handler.HandlerStart?.Offset}:{handler.HandlerEnd?.Offset}");
            }
        }
        string code = Regex.Replace(string.Join("\n", lines), "DisplayClass[0-9]+_", "DisplayClass_");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))) ==
            "C5A1D4B586DA8FE1C733240F8B62D82C8694ADB800A9CD8ABB761819DCA9CBA1";
    }

    internal static Func<bool>? TryCreateGapOxygenSkip(MethodInfo prefix, MethodBase original)
    {
        if (original.DeclaringType != typeof(Gap) || original.Name != "UpdateOxygen" ||
            prefix.Name != "Gap_UpdateOxygen_Pre" || prefix.DeclaringType is not { } patches ||
            patches.FullName != EventPatchesServiceName || prefix.ReturnType != typeof(bool) ||
            !prefix.IsStatic || patches.Assembly.GetName().Name != PriorityAssembly)
        {
            return null;
        }

        try
        {
            var serviceType = patches.Assembly.GetType("Barotrauma.LuaCs.EventService");
            var eventType = patches.Assembly.GetType("Barotrauma.LuaCs.Events.IEventGapOxygenUpdate");
            if (serviceType == null || eventType == null) { return null; }
            var serviceField = AccessTools.DeclaredField(patches, "_eventService");
            var subscribers = AccessTools.DeclaredField(serviceType, "_subscribers");
            var disposed = AccessTools.DeclaredProperty(serviceType, "IsDisposed");
            if (serviceField == null || !serviceField.IsStatic || subscribers == null || disposed == null ||
                !subscribers.FieldType.IsGenericType || subscribers.FieldType.GetGenericTypeDefinition() != typeof(ConcurrentDictionary<,>))
            {
                return null;
            }

            var dictionaryType = subscribers.FieldType;
            var keyType = dictionaryType.GenericTypeArguments[0];
            var bucketType = dictionaryType.GenericTypeArguments[1];
            var keyConstructor = keyType.GetConstructor([typeof(Type)]);
            var tryGetValue = dictionaryType.GetMethod("TryGetValue", [keyType, bucketType.MakeByRefType()]);
            var isEmpty = bucketType.GetProperty("IsEmpty");
            if (keyConstructor == null || tryGetValue == null || isEmpty == null ||
                keyType.DeclaringType != serviceType || !HasKnownOxygenBehavior(prefix, serviceType, keyType)) { return null; }

            // Read the live publisher and its typed event bucket. Lua aliases and C# subscriptions
            // share this bucket, and a reload can clear it or replace the publisher entirely.
            var publisher = Expression.Variable(serviceField.FieldType);
            var bucket = Expression.Variable(bucketType);
            var service = Expression.Convert(publisher, serviceType);
            var eventKey = Expression.Constant(keyConstructor.Invoke([eventType]), keyType);
            var hasBucket = Expression.Call(Expression.Field(service, subscribers), tryGetValue, eventKey, bucket);
            var idle = Expression.Lambda<Func<bool>>(Expression.Block([publisher, bucket],
                Expression.Assign(publisher, Expression.Field(null, serviceField)),
                Expression.AndAlso(Expression.TypeEqual(publisher, serviceType),
                    Expression.AndAlso(Expression.Not(Expression.Property(service, disposed)),
                        Expression.OrElse(Expression.Not(hasBucket), Expression.Property(bucket, isEmpty)))))).Compile();

            // The file check cannot see runtime changes to the publisher or prefix.
            // Recheck the module on patch revisions, not at every oxygen transfer.
            if (HarmonyPatchTransactions.Active is not { } source) { return null; }
            long verifiedAt = -1;
            return () =>
            {
                long revision = source.Revision;
                if (System.Threading.Volatile.Read(ref verifiedAt) != revision)
                {
                    if (source.HasPatchesIn(prefix.Module) || !source.IsCurrent(revision)) { return false; }
                    System.Threading.Volatile.Write(ref verifiedAt, revision);
                }
                return source.IsCurrent(revision) && idle() && source.IsCurrent(revision);
            };
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException or
            MemberAccessException or TypeLoadException or TargetInvocationException or IOException or
            BadImageFormatException or UnauthorizedAccessException or AmbiguousMatchException)
        {
            // Keep the regular Harmony wrapper if the LuaCs adapter cannot be bound.
            return null;
        }
    }

#if CLIENT
    private const string PriorityAssembly = "LuaCsForBarotraumaPluginClient";
#else
    private const string PriorityAssembly = "LuaCsForBarotraumaPluginServer";
#endif
    private const string MapPrefix = "MapEntity_UpdateAll_Pre";
    private const string MapPrefixSignature = "System.Boolean " + UpdatePriorityServiceName +
        "::" + MapPrefix + "(System.Single,Barotrauma.Camera)";

    internal static bool IsPriorityPrefix(MemberReference method) =>
        method is MethodReference && method.Name == MapPrefix && method.FullName == MapPrefixSignature;

    internal static bool CoversUpdatePriorityReference(ModuleDefinition module, MethodDefinition caller, MemberReference member)
    {
        if (module.Assembly.Name.Name != PriorityAssembly ||
            !caller.IsPrivate || !caller.IsStatic || caller.HasGenericParameters || !IsPriorityPrefix(caller) ||
            member is not FieldReference || member.DeclaringType.Scope.Name != typeof(MapEntity).Assembly.GetName().Name ||
            member.FullName != "System.Collections.Generic.List`1<Barotrauma.Gap> Barotrauma.MapEntity::gapUpdateList")
        {
            return false;
        }

        return caller.CustomAttributes.Any(a => a.AttributeType.FullName == typeof(HarmonyPrefix).FullName) &&
            caller.CustomAttributes.Any(a => a.AttributeType.FullName == typeof(HarmonyPatch).FullName &&
                a.ConstructorArguments.Count == 2 && a.ConstructorArguments[0].Value is TypeReference target &&
                target.FullName == typeof(MapEntity).FullName && target.Scope.Name == member.DeclaringType.Scope.Name &&
                a.ConstructorArguments[1].Value is nameof(MapEntity.UpdateAll));
    }

    // LuaCs registers prefixes synchronously from a second assembly. Limit the filter
    // to this load, and check both copies dynamically instead of pinning release IDs.
    [ThreadStatic] private static PriorityGuard? loading;
    private static WeakReference<Assembly>? disabledPriorityAssembly;

    private sealed class PriorityGuard(Assembly plugin)
    {
        internal readonly Guid ModuleId = plugin.ManifestModule.ModuleVersionId;
        internal Type? Service;
    }

    internal static void FilterPriorityPrefixes(MethodBase original, PatchInfo info)
    {
        if (loading is not { } guard || original.Name != nameof(MapEntity.UpdateAll) ||
            (original.DeclaringType != typeof(MapEntity) && original.DeclaringType != typeof(Character))) { return; }

        bool map = original.DeclaringType == typeof(MapEntity);
        info.prefixes = Array.FindAll(info.prefixes, patch =>
        {
            var method = patch.PatchMethod;
            if (method.DeclaringType?.FullName != UpdatePriorityServiceName ||
                method.Module.Assembly.GetName().Name != PriorityAssembly) { return true; }

            if (patch.owner != UpdatePriorityOwner || method.Module.ModuleVersionId != guard.ModuleId ||
                method.Name != (map ? MapPrefix : "Character_UpdateAll_Pre") ||
                !method.IsStatic || method.ReturnType != typeof(bool) || !IsUpdateSignature(method) ||
                !IsUpdateSignature(original))
            {
                throw new InvalidOperationException($"Unexpected LuaCs UpdatePriority registration: {method} on {original}.");
            }
            if (map) { guard.Service = method.DeclaringType; }
            return false;
        });

        static bool IsUpdateSignature(MethodBase method) => method.GetParameters() is
            [{ ParameterType: var delta }, { ParameterType: var camera }] && delta == typeof(float) && camera == typeof(Camera);
    }

    private sealed class UnverifiedPriorityException : Exception { }

    internal static bool InitializePlugin(Assembly plugin, bool required, Action initialize)
    {
        if (!required)
        {
            HarmonyPatchTransactions.RunPluginLoad(() =>
            {
                try { initialize(); }
                finally
                {
                    if (IsLuaCsAssembly(plugin.GetName().Name)) { DisableUpdatePriority(plugin, null); }
                }
            });
            return true;
        }
        if (plugin.GetName().Name != PriorityAssembly || HarmonyPatchTransactions.Active == null) { return false; }

        var previous = loading;
        var guard = new PriorityGuard(plugin);
        loading = guard;
        try
        {
            // Roll back other registrations from this Init if the required filter was not observed.
            HarmonyPatchTransactions.RunPluginLoad(() =>
            {
                bool verified;
                try { initialize(); }
                finally { verified = DisableUpdatePriority(plugin, guard); }
                if (!verified) { throw new UnverifiedPriorityException(); }
            });
            if (guard.Service != null) { disabledPriorityAssembly = new(guard.Service.Assembly); }
            return true;
        }
        catch (UnverifiedPriorityException) { return false; }
        finally { loading = previous; }
    }

    private static bool DisableUpdatePriority(Assembly plugin, PriorityGuard? guard)
    {
        MethodInfo[] updates =
        [
            AccessTools.DeclaredMethod(typeof(MapEntity), nameof(MapEntity.UpdateAll), [typeof(float), typeof(Camera)]),
            AccessTools.DeclaredMethod(typeof(Character), nameof(Character.UpdateAll), [typeof(float), typeof(Camera)])
        ];
        var installed = updates.Select(FindPrefix).FirstOrDefault(prefix => prefix != null);
        Type? serviceType = guard?.Service ?? installed?.DeclaringType;
        if (serviceType == null)
        {
            // On re-enable the surviving copy may not install the prefixes again.
            return guard == null || (disabledPriorityAssembly?.TryGetTarget(out var previous) == true &&
                previous.ManifestModule.ModuleVersionId == guard.ModuleId);
        }

        disabledPriorityAssembly = null;
        bool verified = guard == null || (guard.Service != null && installed == null);
        try { FindActiveService(serviceType)?.Dispose(); }
        catch (Exception e)
        {
            verified = false;
            DebugConsole.AddWarning($"Could not dispose LuaCs UpdatePriorityService: {e.Message}", pluginAssembly: plugin);
        }

        // Preserve cleanup for unguarded builds and partially initialized services.
        var harmony = new Harmony(UpdatePriorityOwner);
        foreach (var update in updates)
        {
            if (FindPrefix(update) is { } prefix) { harmony.Unpatch(update, prefix); }
        }

        if (!verified || updates.Any(update => FindPrefix(update) != null)) { return false; }
        DebugConsole.AddWarning("Disabled LuaCs UpdatePriorityService because it uses an incompatible simulation update path in BarotraumaEP.",
            pluginAssembly: plugin);
        return true;

        MethodInfo? FindPrefix(MethodInfo update) => Harmony.GetPatchInfo(update)?.Prefixes
            .FirstOrDefault(patch => patch.owner == UpdatePriorityOwner &&
                patch.PatchMethod.DeclaringType?.FullName == UpdatePriorityServiceName &&
                patch.PatchMethod.Module.Assembly.GetName().Name == plugin.GetName().Name)?.PatchMethod;
    }

    internal static bool IsHttpCallback(MethodInfo method)
    {
        // The source callback is a lambda inside NetworkingService.HttpRequest.
        if (!method.Name.StartsWith("<HttpRequest>", StringComparison.Ordinal) ||
            !IsLuaCsAssembly(method.Module.Assembly.GetName().Name)) { return false; }

        Type? declaringType = method.DeclaringType;
        while (declaringType?.DeclaringType is { } outerType)
        {
            declaringType = outerType;
        }
        return declaringType?.FullName == "Barotrauma.LuaCs.NetworkingService";
    }

    private static bool IsLuaCsAssembly(string? name) =>
        name is "LuaCsForBarotraumaPluginClient" or "LuaCsForBarotraumaPluginServer";

    private static IDisposable? FindActiveService(Type serviceType)
    {
        const BindingFlags privateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        object? setup = serviceType.Assembly.GetType("Barotrauma.LuaCsSetup")?
            .GetField("_luaCsSetup", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        object? provider = setup?.GetType().GetField("_servicesProvider", privateInstance)?.GetValue(setup);
        return provider?.GetType().GetField("_systemInstances", privateInstance)?.GetValue(provider) is IEnumerable systems
            ? systems.OfType<IDisposable>().FirstOrDefault(system => system.GetType() == serviceType)
            : null;
    }
}
