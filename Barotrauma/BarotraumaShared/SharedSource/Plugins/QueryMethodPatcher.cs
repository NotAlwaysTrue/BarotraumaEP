#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using MonoMod.Utils;

namespace Barotrauma.Plugins;

// The runtime can share generic machine code across reference types, but each
// constructed type has its own static fields. Only publish complete wrappers.
internal static class QueryPatches<T>
{
    internal static volatile Func<Item, IEnumerable<T>>? Components = null;
    internal static volatile Func<Submarine, bool, List<T>, List<T>>? EntityList = null;
    internal static volatile Func<Submarine, bool, IEnumerable<T>, IEnumerable<T>>? Entities = null;
}

// Let Harmony bind the public method's arguments and patch a copy of its body.
// A native detour on the shared entry would also redirect calls for other T.
internal sealed class QueryMethodPatcher : MethodPatcher
{
    private readonly MethodInfo body;
    private readonly FieldInfo slot;

    private QueryMethodPatcher(MethodInfo original, string coreName, string fieldName) : base(original)
    {
        Type[] arguments = original.GetGenericArguments();
        body = AccessTools.DeclaredMethod(original.DeclaringType, coreName).MakeGenericMethod(arguments);
        slot = AccessTools.DeclaredField(typeof(QueryPatches<>).MakeGenericType(arguments), fieldName);
    }

    internal static void Resolve(object? sender, PatchManager.PatcherResolverEventArgs args)
    {
        if (args.Original is not MethodInfo { IsConstructedGenericMethod: true, ContainsGenericParameters: false } method) { return; }
        if (method.DeclaringType == typeof(Item) && method.Name == nameof(Item.GetComponents))
        {
            args.MethodPatcher = new QueryMethodPatcher(method, "GetComponentsCore", nameof(QueryPatches<Item>.Components));
        }
        else if (method.DeclaringType == typeof(Submarine) && method.Name == nameof(Submarine.GetEntities))
        {
            args.MethodPatcher = method.ReturnType.GetGenericTypeDefinition() == typeof(List<>)
                ? new QueryMethodPatcher(method, "GetEntityListCore", nameof(QueryPatches<Item>.EntityList))
                : new QueryMethodPatcher(method, "GetEntitiesCore", nameof(QueryPatches<Item>.Entities));
        }
    }

    public override DynamicMethodDefinition PrepareOriginal() => CopyOriginal();

    public override DynamicMethodDefinition CopyOriginal() => new(body);

    public override MethodBase DetourTo(MethodBase replacement)
    {
        var wrapper = (MethodInfo)replacement;
        var info = PatchManager.GetPatchInfo(Original);
        bool patched = info != null && (info.prefixes.Length != 0 || info.postfixes.Length != 0 ||
            info.transpilers.Length != 0 || info.finalizers.Length != 0 || info.ilmanipulators.Length != 0);
        slot.SetValue(null, patched ? wrapper.CreateDelegate(slot.FieldType) : null);
        return wrapper;
    }
}
