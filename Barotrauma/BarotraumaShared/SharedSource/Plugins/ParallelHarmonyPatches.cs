using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using MonoMod.Utils;
using Cecil = Mono.Cecil.Cil;

namespace Barotrauma.Plugins;

// Hook HarmonyX's wrapper generator before plugins load. Harmony still owns argument binding,
// skip-original decisions, result handling and exception blocks around each runtime callback.
internal sealed class ParallelHarmonyPatches : IDisposable
{
    private readonly List<ILHook> hooks = new();
    private readonly HarmonyPatchTransactions transactions;

    internal ParallelHarmonyPatches()
    {
        var type = typeof(Harmony).Assembly.GetType("HarmonyLib.Public.Patching.HarmonyManipulator", throwOnError: true);
        var context = AccessTools.DeclaredField(type, "ctx");
        var original = AccessTools.DeclaredField(type, "original");
        var methods = AccessTools.GetDeclaredMethods(type);
        try
        {
            Install(methods.Single(m => m.Name == "WritePrefixes"), 1, prefix: true);
            Install(methods.Single(m => m.Name == "WritePostfixes"), 2);
            Install(methods.Single(m => m.Name.StartsWith("<WriteFinalizers>g__WriteFinalizerCalls|", StringComparison.Ordinal)), 1);
            transactions = new HarmonyPatchTransactions(wrapsCallbacks: true);
        }
        catch { Dispose(); throw; }

        void Install(MethodInfo generator, int expected, bool prefix = false)
        {
            hooks.Add(new ILHook(generator, body =>
            {
                var cursor = new ILCursor(body);
                int count = 0;
                while (cursor.TryGotoNext(MoveType.After,
                    i => i.MatchLdsfld(typeof(Cecil.OpCodes), nameof(Cecil.OpCodes.Call)),
                    i => i.MatchLdloc(out _),
                    i => i.Operand is Mono.Cecil.MethodReference m && m.DeclaringType.FullName == "HarmonyLib.Internal.Util.ILEmitter" &&
                         m.Name == "Emit" && m.Parameters.Count == 2 && m.Parameters[1].ParameterType.FullName == typeof(MethodInfo).FullName))
                {
                    // The generator currently has [emitter, Call, patchMethod] on its stack.
                    cursor.Index--;
                    cursor.Emit(Cecil.OpCodes.Ldarg_0);
                    cursor.Emit(Cecil.OpCodes.Ldfld, context);
                    if (prefix)
                    {
                        cursor.Emit(Cecil.OpCodes.Ldarg_0);
                        cursor.Emit(Cecil.OpCodes.Ldfld, original);
                    }
                    else
                    {
                        cursor.Emit(Cecil.OpCodes.Ldnull);
                    }
                    cursor.Emit(Cecil.OpCodes.Call, AccessTools.DeclaredMethod(typeof(ParallelHarmonyPatches),
                        prefix ? nameof(WrapPrefix) : nameof(Wrap)));
                    cursor.Index++;
                    count++;
                }
                if (count != expected)
                {
                    throw new InvalidOperationException($"Unsupported HarmonyX wrapper generator {generator.Name}: expected {expected} callback sites, found {count}.");
                }
            }));
        }
    }

    public void Dispose()
    {
        transactions?.Dispose();
        for (int i = hooks.Count - 1; i >= 0; i--) { hooks[i].Dispose(); }
    }

    private static MethodInfo WrapPrefix(MethodInfo patch, ILContext owner, MethodBase original) =>
        Wrap(patch, owner, LuaCsCompatibility.TryCreateGapOxygenSkip(patch, original));

    private static MethodInfo Wrap(MethodInfo patch, ILContext owner, Func<bool> skip = null)
    {
        var parameters = patch.GetParameters().Select(p => p.ParameterType).ToArray();
        var result = patch.ReturnType;
        var wrapper = new DynamicMethod("EP_Dispatch_" + patch.Name, result, parameters, typeof(ParallelHarmonyPatches), true);
        var il = wrapper.GetILGenerator();
        var parallel = il.DefineLabel();
        if (skip != null)
        {
            var runPatch = il.DefineLabel();
            var skipCell = owner.GetReferenceCell(owner.AddReference(skip));
            DynamicReferenceManager.EmitLoadTypedReference(il, skipCell, typeof(Func<bool>));
            il.Emit(OpCodes.Callvirt, AccessTools.DeclaredMethod(typeof(Func<bool>), nameof(Func<bool>.Invoke)));
            il.Emit(OpCodes.Brfalse, runPatch);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(runPatch);
        }
        il.Emit(OpCodes.Call, AccessTools.PropertyGetter(typeof(ThreadManager), nameof(ThreadManager.ShouldDispatchParallelPatch)));
        il.Emit(OpCodes.Brtrue, parallel);
        for (int i = 0; i < parameters.Length; i++) { il.Emit(OpCodes.Ldarg, (short)i); }
        il.Emit(OpCodes.Call, patch);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(parallel);
        bool hasResult = result != typeof(void);
        var frame = il.DeclareLocal(typeof(nint));
        var pins = new LocalBuilder[parameters.Length];
        var returnValue = hasResult ? il.DeclareLocal(result) : null;
        il.Emit(OpCodes.Ldc_I4, checked((parameters.Length + (hasResult ? 1 : 0)) * IntPtr.Size));
        il.Emit(OpCodes.Localloc);
        il.Emit(OpCodes.Stloc, frame);

        // Pass actual locations. Two ref arguments can alias each other or a field visible
        // through __instance. Copying them into an object array would change patch semantics.
        for (int i = 0; i < parameters.Length; i++)
        {
            var type = parameters[i];
            var pin = pins[i] = il.DeclareLocal(type.IsByRef ? type : type.MakeByRefType(), pinned: true);
            il.Emit(type.IsByRef ? OpCodes.Ldarg : OpCodes.Ldarga, (short)i);
            il.Emit(OpCodes.Stloc, pin);
            LoadSlot(il, frame, i);
            il.Emit(OpCodes.Ldloc, pin);
            il.Emit(OpCodes.Conv_I);
            il.Emit(OpCodes.Stind_I);
        }
        if (hasResult)
        {
            LoadSlot(il, frame, parameters.Length);
            il.Emit(OpCodes.Ldloca, returnValue);
            il.Emit(OpCodes.Conv_I);
            il.Emit(OpCodes.Stind_I);
        }

        var callback = MakeCallback(patch, parameters);
        var cell = owner.GetReferenceCell(owner.AddReference(callback));
        DynamicReferenceManager.EmitLoadTypedReference(il, cell, typeof(Action<nint>));
        il.Emit(OpCodes.Ldloc, frame);
        il.Emit(OpCodes.Call, AccessTools.DeclaredMethod(typeof(ThreadManager), nameof(ThreadManager.InvokeParallelPatch)));
        foreach (var pin in pins)
        {
            il.Emit(OpCodes.Ldloc, pin);
            il.Emit(OpCodes.Conv_I);
            il.Emit(OpCodes.Call, AccessTools.DeclaredMethod(typeof(ParallelHarmonyPatches), nameof(KeepPinned)));
        }
        if (hasResult) { il.Emit(OpCodes.Ldloc, returnValue); }
        il.Emit(OpCodes.Ret);
        return wrapper;
    }

    // The caller's typed arguments and result stay visible to the GC throughout the synchronous dispatch.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void KeepPinned(nint location) { }

    private static Action<nint> MakeCallback(MethodInfo patch, Type[] parameters)
    {
        var thunk = new DynamicMethod("EP_Invoke_" + patch.Name, typeof(void), [typeof(nint)], typeof(ParallelHarmonyPatches), true);
        var il = thunk.GetILGenerator();
        if (patch.ReturnType != typeof(void)) { LoadSlot(il, null, parameters.Length); il.Emit(OpCodes.Ldind_I); }
        for (int i = 0; i < parameters.Length; i++)
        {
            LoadSlot(il, null, i);
            il.Emit(OpCodes.Ldind_I);
            if (!parameters[i].IsByRef) { il.Emit(OpCodes.Ldobj, parameters[i]); }
        }
        il.Emit(OpCodes.Call, patch);
        if (patch.ReturnType.IsByRef) { il.Emit(OpCodes.Stind_I); }
        else if (patch.ReturnType != typeof(void)) { il.Emit(OpCodes.Stobj, patch.ReturnType); }
        il.Emit(OpCodes.Ret);
        return thunk.CreateDelegate<Action<nint>>();
    }

    private static void LoadSlot(ILGenerator il, LocalBuilder frame, int index)
    {
        if (frame == null) { il.Emit(OpCodes.Ldarg_0); }
        else { il.Emit(OpCodes.Ldloc, frame); }
        il.Emit(OpCodes.Ldc_I4, checked(index * IntPtr.Size));
        il.Emit(OpCodes.Add);
    }
}
