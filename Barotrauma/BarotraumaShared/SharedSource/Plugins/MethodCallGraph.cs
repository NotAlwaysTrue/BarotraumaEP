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
        // Native consumers declare boundaries for callbacks that run outside the
        // scanned IL. A third-party worker has no such contract. An indirect call
        // can hide the patched body behind a delegate or an uninspected override.
        bool external = method.Module.Assembly != game && method.Module.Assembly != typeof(ThreadManager).Assembly;
        Type? thisType = !method.IsStatic && body.ExceptionHandlingClauses.Count == 0 &&
            method.DeclaringType is { IsClass: true, IsGenericType: false } type ? type : null;
        HashSet<int>? branchTargets = null;
        OpCode previous = default;
        for (int offset = 0; offset < il.Length;)
        {
            int instruction = offset;
            var opcode = ReadOpcode(il, ref offset);
            if (external && opcode == OpCodes.Calli) { incomplete = true; return; }
            if (opcode.OperandType == OperandType.InlineMethod)
            {
                var called = method.Module.ResolveMethod(BitConverter.ToInt32(il, offset),
                    method.DeclaringType?.GetGenericArguments(), method.IsGenericMethod ? method.GetGenericArguments() : null);
                if (called == null) { incomplete = true; }
                else if (external && (called.DeclaringType is not { } owner || UnknownDispatch(called, owner, opcode) ||
                    (!assemblies.Contains(called.Module.Assembly) && !IsRuntimeHelper(called))))
                {
                    incomplete = true;
                    return;
                }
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

    private static bool IsRuntimeHelper(MethodBase method) =>
        method.Module.Assembly == typeof(object).Assembly ||
        method.Module.Assembly == typeof(System.Collections.Concurrent.ConcurrentDictionary<,>).Assembly;

    private static bool UnknownDispatch(MethodBase target, Type owner, OpCode opcode) =>
        ((opcode == OpCodes.Callvirt || opcode == OpCodes.Ldvirtftn) && target.IsVirtual && !target.IsFinal && !owner.IsSealed) ||
        (typeof(Delegate).IsAssignableFrom(owner) && target.Name is "Invoke" or "DynamicInvoke") ||
        (typeof(MethodBase).IsAssignableFrom(owner) && target.Name == "Invoke") ||
        (typeof(PropertyInfo).IsAssignableFrom(owner) && target.Name is "GetValue" or "SetValue") ||
        (typeof(Type).IsAssignableFrom(owner) && target.Name == "InvokeMember") ||
        (typeof(System.Threading.SynchronizationContext).IsAssignableFrom(owner) && target.Name == "Send") ||
        MayInvokeRuntimeCallback(target, owner);

    // A runtime helper can invoke a delegate without a visible Invoke instruction
    // in the plugin (ForEach, a value factory, SpinUntil, etc.).
    private static bool MayInvokeRuntimeCallback(MethodBase target, Type owner)
    {
        if (!IsRuntimeHelper(target)) { return false; }
        if (target.Name == "get_Value" && owner.IsGenericType &&
            (owner.GetGenericTypeDefinition() == typeof(Lazy<>) ||
             owner.GetGenericTypeDefinition() == typeof(System.Threading.ThreadLocal<>))) { return true; }
        return target.GetParameters().Any(p => typeof(Delegate).IsAssignableFrom(p.ParameterType));
    }

    // A callback can post to the main thread and wait for a signal instead
    // of calling InvokeOnMainThread. The executor cannot pump that queue.
    private static bool IsBlockingWait(MethodBase target, Type owner) =>
        owner.Assembly == typeof(object).Assembly &&
        (owner.Namespace is "System.Threading" or "System.Threading.Tasks" or "System.Runtime.CompilerServices") &&
        target.Name is "Wait" or "WaitOne" or "WaitAll" or "WaitAny" or "SignalAndWait" or "Join"
            or "GetResult" or "get_Result";

    // Follow executed calls in the callback module and the game. Merely
    // taking a delegate address does not execute its body on this thread.
    internal static bool NeedsMainThread(MethodInfo root, HashSet<MethodBase>? callbackTargets = null)
    {
        var pending = new Stack<MethodBase>();
        var seen = new HashSet<MethodBase>();
        pending.Push(root);
        callbackTargets?.Add(root);
        while (pending.TryPop(out var method))
        {
            if (!seen.Add(method)) { continue; }
            // Bound expansion of recursive generic helpers with fresh type arguments.
            if (method is DynamicMethod || seen.Count > 256) { return true; }
            try
            {
                // The body of an async callback is in its state machine, not in
                // the entry IL. Even the part before the first await can block.
                if (method.IsDefined(typeof(System.Runtime.CompilerServices.StateMachineAttribute), inherit: false) ||
                    method.GetMethodBody()?.GetILAsByteArray() is not { } il) { return true; }
                for (int offset = 0; offset < il.Length;)
                {
                    int instruction = offset;
                    OpCode opcode = ReadOpcode(il, ref offset);
                    if (opcode == OpCodes.Calli || opcode == OpCodes.Jmp) { return true; }
                    if (opcode == OpCodes.Call || opcode == OpCodes.Callvirt || opcode == OpCodes.Newobj)
                    {
                        var target = method.Module.ResolveMethod(BitConverter.ToInt32(il, offset),
                            method.DeclaringType?.GetGenericArguments(), method.IsGenericMethod ? method.GetGenericArguments() : null);
                        if (target?.DeclaringType is not { } owner) { return true; }
                        if ((owner == typeof(ThreadManager) && target.Name is
                            nameof(ThreadManager.InvokeOnMainThread) or nameof(ThreadManager.TryInvokeOnMainThread)
                            or nameof(ThreadManager.ProcessMainThreadTasks) or nameof(ThreadManager.Shutdown)) ||
                            (owner == typeof(CrossThread) && target.Name != nameof(CrossThread.TryPostExecutionOnMainThread)))
                        {
                            return true;
                        }
#if CLIENT
                        if (owner == typeof(GUI) || typeof(GUIComponent).IsAssignableFrom(owner)) { return true; }
#endif
                        // Dispatch through an unknown receiver can hide a synchronous
                        // main-thread wait even if the declared method is empty.
                        if (UnknownDispatch(target, owner, opcode) || IsBlockingWait(target, owner)) { return true; }
                        callbackTargets?.Add(target);
                        if (owner == typeof(ThreadManager.WorkScope) && target.Name == nameof(ThreadManager.WorkScope.RunParallel))
                        {
                            // Reentry runs inline on the callback executor. It is
                            // only safe if the iteration itself can run there.
                            if (NestedIteration(method, il, instruction) is not { } iteration ||
                                (iteration.Module != root.Module && iteration.Module.Assembly != game)) { return true; }
                            callbackTargets?.Add(iteration);
                            pending.Push(iteration);
                        }
                        if (target.Module == root.Module || target.Module.Assembly == game)
                        {
                            pending.Push(target);
                        }
                        else if (target.Module.Assembly != typeof(ThreadManager).Assembly && !IsRuntimeHelper(target))
                        {
                            // Helpers supplied by another plugin are outside this analysis.
                            return true;
                        }
                    }
                    offset += OperandSize(opcode, il, offset);
                }
            }
            catch (Exception e) when (e is ArgumentException or BadImageFormatException or InvalidOperationException
                or NotSupportedException or MissingMemberException or TypeLoadException or FileNotFoundException or FileLoadException)
            {
                return true;
            }
        }
        return false;
    }

    // Only inspect this pattern for the synchronous RunParallel argument.
    // Taking a delegate address for a nonblocking post is not an invocation.
    private static MethodBase? NestedIteration(MethodBase caller, byte[] il, int call)
    {
        var instructions = new List<(int Start, OpCode Code, int Operand)>();
        for (int offset = 0; offset < call;)
        {
            int start = offset;
            var code = ReadOpcode(il, ref offset);
            instructions.Add((start, code, offset));
            offset += OperandSize(code, il, offset);
        }

        // A direct delegate ends with ldftn, newobj. Roslyn may instead
        // cache a lambda in a generated static field and branch on a hit.
        int count = instructions.Count;
        int cacheBranch = -1;
        if (count >= 9 && instructions[^1].Code == OpCodes.Stsfld && instructions[^2].Code == OpCodes.Dup &&
            instructions[^6].Code == OpCodes.Pop && instructions[^8].Code == OpCodes.Dup &&
            instructions[^9].Code == OpCodes.Ldsfld)
        {
            var branch = instructions[^7];
            int displacement;
            if (branch.Code == OpCodes.Brtrue_S) { displacement = (sbyte)il[branch.Operand]; }
            else if (branch.Code == OpCodes.Brtrue) { displacement = BitConverter.ToInt32(il, branch.Operand); }
            else { return null; }
            int field = BitConverter.ToInt32(il, instructions[^1].Operand);
            if (instructions[^6].Start + displacement != call || BitConverter.ToInt32(il, instructions[^9].Operand) != field ||
                caller.Module.ResolveField(field, caller.DeclaringType?.GetGenericArguments(), caller.IsGenericMethod ? caller.GetGenericArguments() : null) is not
                    { DeclaringType: { } cache, FieldType: { } fieldType } || fieldType != typeof(Action<int>) ||
                !cache.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)) { return null; }
            cacheBranch = branch.Start;
            count -= 2;
        }
        if (count < 2 || instructions[count - 1].Code != OpCodes.Newobj || instructions[count - 2].Code != OpCodes.Ldftn)
        {
            return null;
        }
        int first = cacheBranch < 0 ? instructions[count - 2].Start : instructions[^9].Start;
        if (ReadBranchTargets(il, cacheBranch).Any(target => target > first && target <= call)) { return null; }
        return caller.Module.ResolveMethod(BitConverter.ToInt32(il, instructions[count - 2].Operand),
            caller.DeclaringType?.GetGenericArguments(), caller.IsGenericMethod ? caller.GetGenericArguments() : null);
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

    private static HashSet<int> ReadBranchTargets(byte[] il, int skip = -1)
    {
        var targets = new HashSet<int>();
        for (int offset = 0; offset < il.Length;)
        {
            int start = offset;
            var opcode = ReadOpcode(il, ref offset);
            int end = offset + OperandSize(opcode, il, offset);
            if (start == skip) { offset = end; continue; }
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
