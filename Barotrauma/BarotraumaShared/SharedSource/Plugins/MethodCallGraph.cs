#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace Barotrauma.Plugins;

// Follow original managed bodies, without running a transpiler or creating a detour.
internal sealed class MethodCallGraph
{
    private readonly record struct MethodId(Module Module, int Token)
    {
        internal MethodId(MethodBase method) : this(method.Module, method.MetadataToken) { }
    }

    private const BindingFlags DeclaredMethods = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private static readonly Assembly game = typeof(MethodCallGraph).Assembly;
    private static readonly OpCode[] opcodes = ReadOpcodes();
    private static readonly Lazy<ILookup<MethodId, MethodInfo>> overrides = new(() => game.GetTypes()
        .SelectMany(type => type.GetMethods(DeclaredMethods))
        .Where(method => method.IsVirtual && !method.IsStatic)
        .ToLookup(method => new MethodId(method.GetBaseDefinition())));

    private readonly HashSet<MethodId> methods = new();
    private readonly HashSet<MethodId> virtualSlots = new();
    private readonly Dictionary<MethodId, HashSet<Type>> virtualReceivers = new();
    private readonly List<MethodInfo> interfaceCalls = new();
    private readonly HashSet<Assembly> assemblies;
    private bool incomplete;

    internal MethodCallGraph(MethodBase[] roots)
    {
        assemblies = roots.Select(method => method.Module.Assembly).ToHashSet();
        assemblies.Add(game);
        assemblies.Add(typeof(ThreadManager).Assembly);
        var pending = new Stack<MethodBase>(roots);
        while (pending.TryPop(out var method))
        {
            if (method is DynamicMethod)
            {
                incomplete = true;
                continue;
            }
            if (!methods.Add(new MethodId(method)) || !assemblies.Contains(method.Module.Assembly)) { continue; }
            try
            {
                ReadCalls(method, pending);
            }
            catch (Exception e) when (e is ArgumentException or BadImageFormatException or InvalidOperationException
                or NotSupportedException or MissingMethodException or TypeLoadException or ReflectionTypeLoadException
                or FileNotFoundException or FileLoadException)
            {
                incomplete = true;
            }
        }
    }

    internal bool Reaches(MethodBase method)
    {
        if (incomplete) { return true; }
        if (method is DynamicMethod) { return false; }
        if (methods.Contains(new MethodId(method))) { return true; }
        if (method is not MethodInfo info) { return false; }
        if (info.IsVirtual)
        {
            var slot = new MethodId(info.GetBaseDefinition());
            if (virtualSlots.Contains(slot) ||
                (virtualReceivers.TryGetValue(slot, out var receivers) &&
                 receivers.Any(receiver => receiver.IsAssignableFrom(info.DeclaringType)))) { return true; }
        }
        if (info.DeclaringType is not { IsInterface: false, ContainsGenericParameters: false } type) { return false; }

        foreach (var called in interfaceCalls)
        {
            var iface = called.DeclaringType!;
            if (iface.ContainsGenericParameters || !iface.IsAssignableFrom(type)) { continue; }
            var map = type.GetInterfaceMap(iface);
            var calledId = new MethodId(called);
            var targetId = new MethodId(info);
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
            {
                if (new MethodId(map.InterfaceMethods[i]) == calledId && new MethodId(map.TargetMethods[i]) == targetId)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private void ReadCalls(MethodBase method, Stack<MethodBase> pending)
    {
        var body = method.GetMethodBody();
        if (body?.GetILAsByteArray() is not { } il) { return; }
        Type? thisType = !method.IsStatic && body.ExceptionHandlingClauses.Count == 0 &&
            method.DeclaringType is { IsClass: true, IsGenericType: false } type ? type : null;
        HashSet<int>? branchTargets = null;
        OpCode previous = default;
        for (int offset = 0; offset < il.Length;)
        {
            int instruction = offset;
            var opcode = ReadOpcode(il, ref offset);
            if (opcode.OperandType == OperandType.InlineMethod)
            {
                var called = method.Module.ResolveMethod(BitConverter.ToInt32(il, offset),
                    method.DeclaringType?.GetGenericArguments(), method.IsGenericMethod ? method.GetGenericArguments() : null);
                if (called == null) { incomplete = true; }
                else if ((opcode == OpCodes.Callvirt || opcode == OpCodes.Ldvirtftn) &&
                    called is MethodInfo { IsVirtual: true, IsFinal: false } virtualMethod)
                {
                    // A parameterless call immediately after ldarg.0 uses this unless a branch
                    // can enter at the call and supply a different receiver.
                    if (thisType == null || previous != OpCodes.Ldarg_0 ||
                        virtualMethod.DeclaringType is not { IsClass: true } declaringType ||
                        !declaringType.IsAssignableFrom(thisType) || virtualMethod.GetParameters().Length != 0 ||
                        (branchTargets ??= ReadBranchTargets(il)).Contains(instruction) ||
                        !TryAddThisDispatchTargets(virtualMethod, thisType, pending))
                    {
                        pending.Push(called);
                        AddDispatchTargets(virtualMethod, pending);
                    }
                }
                else { pending.Push(called); }
            }

            previous = opcode;
            offset += OperandSize(opcode, il, offset);
        }
    }

    private bool TryAddThisDispatchTargets(MethodInfo called, Type receiver, Stack<MethodBase> pending)
    {
        if (called.Module.Assembly != game) { return false; }
        var definition = called.GetBaseDefinition();
        if (definition.DeclaringType == receiver) { return false; }
        var slot = new MethodId(definition);
        var implementations = overrides.Value[slot];
        // If the receiver declares an override, the ancestor body can only be reached by an
        // explicit base call (which will be discovered when the override's body is read).
        if (!implementations.Any(method => method.DeclaringType == receiver && !method.IsAbstract)) { return false; }
        if (!virtualReceivers.TryGetValue(slot, out var receivers))
        {
            virtualReceivers.Add(slot, receivers = new HashSet<Type>());
        }
        if (receivers.Add(receiver))
        {
            foreach (var implementation in implementations)
            {
                if (receiver.IsAssignableFrom(implementation.DeclaringType)) { pending.Push(implementation); }
            }
        }
        return true;
    }

    private void AddDispatchTargets(MethodInfo called, Stack<MethodBase> pending)
    {
        if (called.DeclaringType is { IsInterface: true })
        {
            if (!interfaceCalls.Contains(called)) { interfaceCalls.Add(called); }
            return;
        }

        var slot = new MethodId(called.GetBaseDefinition());
        if (virtualSlots.Add(slot) && called.Module.Assembly == game)
        {
            foreach (var implementation in overrides.Value[slot]) { pending.Push(implementation); }
        }
    }

    // Follow executed calls inside the callback's module. Taking the address of
    // a UI delegate (ldftn) does not execute its body on the caller's thread.
    internal static bool CallsBoundary(MethodInfo root, Func<MethodBase, bool> isBoundary)
    {
        var pending = new Stack<MethodBase>();
        var seen = new HashSet<MethodBase>();
        pending.Push(root);
        while (pending.TryPop(out var method))
        {
            if (!seen.Add(method) || method is DynamicMethod) { continue; }
            try
            {
                var patches = Harmony.GetPatchInfo(method);
                if (patches != null)
                {
                    foreach (var patch in patches.Prefixes.Concat(patches.Postfixes).Concat(patches.Finalizers))
                    {
                        pending.Push(patch.PatchMethod);
                    }
                    if (patches.Transpilers.Count != 0 || patches.ILManipulators.Count != 0) { continue; }
                }
                if (method.GetMethodBody()?.GetILAsByteArray() is not { } il) { continue; }
                for (int offset = 0; offset < il.Length;)
                {
                    OpCode opcode = ReadOpcode(il, ref offset);
                    if (opcode == OpCodes.Call || opcode == OpCodes.Callvirt || opcode == OpCodes.Newobj)
                    {
                        var target = method.Module.ResolveMethod(BitConverter.ToInt32(il, offset),
                            method.DeclaringType?.GetGenericArguments(), method.IsGenericMethod ? method.GetGenericArguments() : null);
                        if (target != null)
                        {
                            if (isBoundary(target)) { return true; }
                            if (target.Module == method.Module && (opcode != OpCodes.Callvirt ||
                                !target.IsVirtual || target.IsFinal || target.DeclaringType?.IsSealed == true))
                            {
                                pending.Push(target);
                            }
                        }
                    }
                    offset += OperandSize(opcode, il, offset);
                }
            }
            catch (Exception e) when (e is ArgumentException or BadImageFormatException or InvalidOperationException
                or NotSupportedException or MissingMemberException or TypeLoadException or FileNotFoundException or FileLoadException)
            {
                // Some mod methods have no inspectable managed body.
            }
        }
        return false;
    }

    private static OpCode ReadOpcode(byte[] il, ref int offset)
    {
        int instruction = il[offset++];
        if (instruction == 0xfe) { instruction = 256 + il[offset++]; }
        return opcodes[instruction];
    }

    private static int OperandSize(OpCode opcode, byte[] il, int offset) => opcode.OperandType switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, offset),
        _ => 4
    };

    private static HashSet<int> ReadBranchTargets(byte[] il)
    {
        var targets = new HashSet<int>();
        for (int offset = 0; offset < il.Length;)
        {
            var opcode = ReadOpcode(il, ref offset);
            int end = offset + OperandSize(opcode, il, offset);
            switch (opcode.OperandType)
            {
                case OperandType.ShortInlineBrTarget:
                    targets.Add(end + (sbyte)il[offset]);
                    break;
                case OperandType.InlineBrTarget:
                    targets.Add(end + BitConverter.ToInt32(il, offset));
                    break;
                case OperandType.InlineSwitch:
                    for (int entry = offset + 4; entry < end; entry += 4)
                    {
                        targets.Add(end + BitConverter.ToInt32(il, entry));
                    }
                    break;
            }
            offset = end;
        }
        return targets;
    }

    private static OpCode[] ReadOpcodes()
    {
        var table = new OpCode[512];
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is OpCode opcode)
            {
                int value = (ushort)opcode.Value;
                table[(value & 0xff) + (value > 255 ? 256 : 0)] = opcode;
            }
        }
        return table;
    }
}
