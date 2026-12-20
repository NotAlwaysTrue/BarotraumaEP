#nullable enable

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using Mono.Cecil;

namespace Barotrauma.Plugins;

internal static class LuaCsCompatibility
{
    private const string UpdatePriorityOwner = "LuaCsForBarotrauma.UpdatePriority";
    private const string UpdatePriorityServiceName = "Barotrauma.LuaCs.UpdatePriorityService";
    private const string EventPatchesServiceName = "Barotrauma.LuaCs.HarmonyEventPatchesService";

    // Workshop 2559634234 client and server builds whose prefix and publisher semantics were checked.
    // LuaCs uses assembly version 1.0.0.0 across releases and exposes no subscription query here.
    private static readonly HashSet<Guid> gapOxygenModules =
    [
        new("ccbfc74d-465d-4bbd-a217-29266ccf03e7"), // Windows client
        new("a97836a7-6ab0-44bd-9a24-7e2799fddb96"), // Windows server
        new("cee25096-c1c4-4572-99e3-6f90e19100f9"), // Linux client
        new("c1de6be9-8fb9-49bb-98bb-b2e5f4fd167a"), // Linux server
        new("8a1d4d6c-ec04-4ebb-ac39-9d80d9bb9619"), // macOS client
        new("601b482f-8461-4bc1-b649-5935b0195f66")  // macOS server
    ];

    internal static Func<bool>? TryCreateGapOxygenSkip(MethodInfo prefix, MethodBase original)
    {
        if (original.DeclaringType != typeof(Gap) || original.Name != "UpdateOxygen" ||
            prefix.Name != "Gap_UpdateOxygen_Pre" || prefix.DeclaringType is not { } patches ||
            patches.FullName != EventPatchesServiceName || prefix.ReturnType != typeof(bool) ||
            !IsLuaCsAssembly(patches.Assembly.GetName().Name) || !gapOxygenModules.Contains(prefix.Module.ModuleVersionId))
        {
            return null;
        }

        try
        {
            var serviceType = patches.Assembly.GetType("Barotrauma.LuaCs.EventService");
            var eventType = patches.Assembly.GetType("Barotrauma.LuaCs.Events.IEventGapOxygenUpdate");
            var serviceField = AccessTools.DeclaredField(patches, "_eventService");
            var subscribers = AccessTools.DeclaredField(serviceType, "_subscribers");
            var disposed = AccessTools.DeclaredProperty(serviceType, "IsDisposed");
            if (serviceType == null || eventType == null || serviceField == null || subscribers == null || disposed == null ||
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
            if (keyConstructor == null || tryGetValue == null || isEmpty == null) { return null; }

            // Read the live publisher and its typed event bucket. Lua aliases and C# subscriptions
            // share this bucket, and a reload can clear it or replace the publisher entirely.
            var publisher = Expression.Variable(serviceField.FieldType);
            var bucket = Expression.Variable(bucketType);
            var service = Expression.Convert(publisher, serviceType);
            var eventKey = Expression.Constant(keyConstructor.Invoke([eventType]), keyType);
            var hasBucket = Expression.Call(Expression.Field(service, subscribers), tryGetValue, eventKey, bucket);
            return Expression.Lambda<Func<bool>>(Expression.Block([publisher, bucket],
                Expression.Assign(publisher, Expression.Field(null, serviceField)),
                Expression.AndAlso(Expression.TypeEqual(publisher, serviceType),
                    Expression.AndAlso(Expression.Not(Expression.Property(service, disposed)),
                        Expression.OrElse(Expression.Not(hasBucket), Expression.Property(bucket, isEmpty)))))).Compile();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException or
            MemberAccessException or TypeLoadException or TargetInvocationException)
        {
            // Keep the regular Harmony wrapper if the LuaCs adapter cannot be bound.
            return null;
        }
    }

    // Workshop 2559634234, 1.0.125 for game 1.15.40.0. The UpdatePriorityService
    // implementation matches across platforms for each side. Do not reuse gapOxygenModules:
    // it covers a different service and different versions.
#if CLIENT
    private const string PriorityAssembly = "LuaCsForBarotraumaPluginClient";
    private static readonly HashSet<Guid> priorityModules =
    [
        new("2b992333-cb69-4d78-bf35-6e86c7f87afc"), // Windows
        new("f59aad75-5754-4ee0-9f99-34e72d3ee36a"), // Linux
        new("5331b7af-c733-446d-b712-d3635d982d66")  // macOS
    ];
#else
    private const string PriorityAssembly = "LuaCsForBarotraumaPluginServer";
    private static readonly HashSet<Guid> priorityModules =
    [
        new("5f5d7645-3862-4439-ab67-8a81b91aebeb"), // Windows
        new("18f49681-ad3b-4426-a083-3aeecda271be"), // Linux
        new("c77f6711-dc63-4f78-ba72-c5812360301e")  // macOS
    ];
#endif

    // The LuaCs service lives in a second assembly which can outlive a plugin reload.
    // Keep evidence of a verified removal without rooting a collectible load context.
    private static WeakReference<Assembly>? disabledPriorityAssembly;

    internal static bool CoversUpdatePriorityReference(ModuleDefinition module, MethodDefinition caller, MemberReference member)
    {
        return module.Assembly.Name.Name == PriorityAssembly && priorityModules.Contains(module.Mvid) &&
            caller.IsStatic && !caller.HasGenericParameters &&
            caller.FullName == "System.Boolean " + UpdatePriorityServiceName + "::MapEntity_UpdateAll_Pre(System.Single,Barotrauma.Camera)" &&
            member is FieldReference && member.DeclaringType.Scope.Name == typeof(MapEntity).Assembly.GetName().Name &&
            member.FullName == "System.Collections.Generic.List`1<Barotrauma.Gap> Barotrauma.MapEntity::gapUpdateList";
    }

    internal static bool DisableUpdatePriority(Assembly pluginAssembly, bool required)
    {
        string? assemblyName = pluginAssembly.GetName().Name;
        if (!IsLuaCsAssembly(assemblyName)) { return !required; }

        MethodInfo[] updateMethods =
        [
            AccessTools.DeclaredMethod(typeof(MapEntity), nameof(MapEntity.UpdateAll), [typeof(float), typeof(Camera)]),
            AccessTools.DeclaredMethod(typeof(Character), nameof(Character.UpdateAll), [typeof(float), typeof(Camera)])
        ];

        // LuaCs installs these patches from a second copy of its assembly in the default load context.
        MethodInfo? mapPrefix = FindPriorityPrefix(updateMethods[0]);
        Type? serviceType = (mapPrefix ?? FindPriorityPrefix(updateMethods[1]))?.DeclaringType;
        if (serviceType == null)
        {
            // On re-enable the surviving copy does not install the prefixes again.
            // Absence alone is insufficient on a first load or after a version change.
            return !required ||
                (disabledPriorityAssembly?.TryGetTarget(out var previous) == true &&
                 previous.ManifestModule.ModuleVersionId == pluginAssembly.ManifestModule.ModuleVersionId);
        }
        disabledPriorityAssembly = null;
        // If preflight deferred a required reference, verify the actual second copy too.
        bool matched = !required || (mapPrefix?.Name == "MapEntity_UpdateAll_Pre" &&
            mapPrefix.Module.ModuleVersionId == pluginAssembly.ManifestModule.ModuleVersionId);

        try
        {
            FindActiveService(serviceType)?.Dispose();
        }
        catch (Exception e)
        {
            matched = false;
            DebugConsole.AddWarning($"Could not dispose LuaCs UpdatePriorityService: {e.Message}", pluginAssembly: pluginAssembly);
        }

        // Initialization can fail after installing the prefixes but before publishing the service instance.
        var harmony = new Harmony(UpdatePriorityOwner);
        foreach (MethodInfo update in updateMethods)
        {
            if (FindPriorityPrefix(update) is { } prefix)
            {
                harmony.Unpatch(update, prefix);
            }
        }

        if (!matched || updateMethods.Any(update => FindPriorityPrefix(update) != null)) { return false; }
        if (required) { disabledPriorityAssembly = new WeakReference<Assembly>(serviceType.Assembly); }
        DebugConsole.AddWarning("Disabled LuaCs UpdatePriorityService because it uses an incompatible simulation update path in BarotraumaEP.",
            pluginAssembly: pluginAssembly);
        return true;

        MethodInfo? FindPriorityPrefix(MethodInfo update) => Harmony.GetPatchInfo(update)?.Prefixes
            .FirstOrDefault(patch => patch.owner == UpdatePriorityOwner &&
                patch.PatchMethod.DeclaringType?.FullName == UpdatePriorityServiceName &&
                patch.PatchMethod.Module.Assembly.GetName().Name == assemblyName)?.PatchMethod;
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
