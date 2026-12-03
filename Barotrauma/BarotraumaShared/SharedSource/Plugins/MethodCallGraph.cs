#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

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
        if (info.IsVirtual && virtualSlots.Contains(new MethodId(info.GetBaseDefinition()))) { return true; }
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
        if (method.GetMethodBody()?.GetILAsByteArray() is not { } il) { return; }
        for (int offset = 0; offset < il.Length;)
        {
            int instruction = il[offset++];
            if (instruction == 0xfe) { instruction = 256 + il[offset++]; }
            var opcode = opcodes[instruction];
            if (opcode.OperandType == OperandType.InlineMethod)
            {
                var called = method.Module.ResolveMethod(BitConverter.ToInt32(il, offset),
                    method.DeclaringType?.GetGenericArguments(), method.IsGenericMethod ? method.GetGenericArguments() : null);
                if (called == null) { incomplete = true; }
                else
                {
                    pending.Push(called);
                    if ((opcode == OpCodes.Callvirt || opcode == OpCodes.Ldvirtftn) &&
                        called is MethodInfo { IsVirtual: true, IsFinal: false } virtualMethod)
                    {
                        AddDispatchTargets(virtualMethod, pending);
                    }
                }
            }

            offset += opcode.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, offset),
                _ => 4
            };
        }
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
