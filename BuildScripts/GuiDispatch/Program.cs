using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class Program
{
    private const string ImplementationPrefix = "<GuiThread>";
    private const string Component = "Barotrauma.GUIComponent";
    private const string Layout = "Barotrauma.RectTransform";
    private const string Gui = "Barotrauma.GUI";

    public static void Main(string[] args)
    {
        string path = Path.GetFullPath(args[0]);
        using var resolver = new DefaultAssemblyResolver();
        foreach (string directory in File.ReadLines(args[1]).Select(Path.GetDirectoryName).OfType<string>().Distinct())
        {
            resolver.AddSearchDirectory(directory);
        }
        bool symbols = File.Exists(Path.ChangeExtension(path, ".pdb"));
        using var assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters
        {
            AssemblyResolver = resolver, InMemory = true, ReadSymbols = symbols
        });
        var module = assembly.MainModule;
        var boundary = module.GetType("Barotrauma.GuiThreadOwnership");
        var test = boundary.Methods.Single(m => m.Name == "get_OnSimulationThread");
        var fence = boundary.Methods.Single(m => m.Name == "RequiresReadHandoff");
        var invoke = boundary.Methods.Single(m => m.Name == "Invoke");
        var types = module.GetTypes().Where(IsGuiType).ToArray();
        int count = 0;
        foreach (var type in types)
        {
            foreach (var member in type.Methods.Where(IsEntry).ToArray())
            {
                Wrap(member, ReadsAtomicField(member) ? fence : test, invoke);
                count++;
            }
        }
        if (count == 0) { throw new InvalidDataException("No GUI entry points found."); }
        string directoryName = Path.Combine(Path.GetDirectoryName(path)!, "gui-dispatch");
        Directory.CreateDirectory(directoryName);
        string output = Path.Combine(directoryName, Path.GetFileName(path));
        assembly.Write(output, new WriterParameters
        {
            WriteSymbols = symbols,
            SymbolWriterProvider = symbols ? new PortablePdbWriterProvider() : null
        });
        Console.WriteLine($"Generated main-thread dispatch for {count} GUI entry points.");
    }

    private static bool IsGuiType(TypeDefinition type)
    {
        if (type.FullName == Gui) { return true; }
        var module = type.Module;
        for (TypeDefinition? ancestor = type; ancestor != null;)
        {
            if (ancestor.FullName is Component or Layout) { return true; }
            var parent = ancestor.BaseType?.GetElementType();
            ancestor = parent?.Scope == module ? module.GetType(parent.FullName) : null;
        }
        return false;
    }

    private static bool IsEntry(MethodDefinition method)
    {
        if (!method.HasBody || method.IsConstructor || !method.IsPublic ||
            method.CustomAttributes.Any(a => a.AttributeType.Name == "DispatchesPresentationValuesAttribute"))
        {
            return false;
        }
        // Drawing consumes an active SpriteBatch owned by the rendering phase.
        if (method.Parameters.Any(p => p.ParameterType.FullName == "Microsoft.Xna.Framework.Graphics.SpriteBatch")) { return false; }
        if (method.DeclaringType.FullName != Gui) { return true; }
        // Static screen metrics and arithmetic helpers can be read without accessing a widget.
        return method.ReturnType.MetadataType == MetadataType.Void ||
            method.IsGetter && method.DeclaringType.Properties.Any(p => p.GetMethod == method && p.SetMethod != null) ||
            method.ReturnType.FullName.StartsWith("Barotrauma.GUI", StringComparison.Ordinal) ||
            method.Parameters.Any(p => p.ParameterType.FullName is Component or Layout);
    }

    private static TypeReference ClosedOwner(TypeDefinition owner)
    {
        if (!owner.HasGenericParameters) { return owner; }
        var instance = new GenericInstanceType(owner);
        foreach (var parameter in owner.GenericParameters) { instance.GenericArguments.Add(parameter); }
        return instance;
    }

    // A single atomic field load cannot call UI code. Only a pending command
    // that may affect its receiver requires a handoff.
    private static bool ReadsAtomicField(MethodDefinition method)
    {
        if (!method.IsGetter || method.ReturnType.IsGenericParameter) { return false; }
        var type = method.ReturnType;
        if (type.IsValueType && type.MetadataType is not (MetadataType.Boolean or MetadataType.Char or
            MetadataType.SByte or MetadataType.Byte or MetadataType.Int16 or MetadataType.UInt16 or
            MetadataType.Int32 or MetadataType.UInt32 or MetadataType.Single or MetadataType.IntPtr or MetadataType.UIntPtr))
        {
            return false;
        }
        var codes = method.Body.Instructions.Where(i => i.OpCode != OpCodes.Nop).Select(i => i.OpCode.Code);
        return method.IsStatic
            ? codes.SequenceEqual(new[] { Code.Ldsfld, Code.Ret })
            : codes.SequenceEqual(new[] { Code.Ldarg_0, Code.Ldfld, Code.Ret });
    }

    private static bool WritesInstanceField(MethodDefinition method) =>
        method.IsSetter && !method.IsStatic &&
        method.Body.Instructions.Where(i => i.OpCode != OpCodes.Nop).Select(i => i.OpCode.Code)
            .SequenceEqual(new[] { Code.Ldarg_0, Code.Ldarg_1, Code.Stfld, Code.Ret });

    private static MethodReference Close(MethodDefinition implementation, MethodDefinition entry)
    {
        MethodReference reference = implementation;
        if (entry.DeclaringType.HasGenericParameters)
        {
            reference = new MethodReference(implementation.Name, implementation.ReturnType, ClosedOwner(entry.DeclaringType))
            {
                HasThis = implementation.HasThis, CallingConvention = implementation.CallingConvention
            };
            foreach (var parameter in implementation.Parameters) { reference.Parameters.Add(new ParameterDefinition(parameter.ParameterType)); }
            foreach (var parameter in implementation.GenericParameters) { reference.GenericParameters.Add(new GenericParameter(parameter.Name, reference)); }
        }
        if (!entry.HasGenericParameters) { return reference; }
        var generic = new GenericInstanceMethod(reference);
        foreach (var parameter in entry.GenericParameters) { generic.GenericArguments.Add(parameter); }
        return generic;
    }

    private static MethodDefinition Companion(MethodDefinition entry, string prefix)
    {
        var body = new MethodDefinition(prefix + entry.Name,
            MethodAttributes.Private | MethodAttributes.HideBySig | (entry.IsStatic ? MethodAttributes.Static : 0), entry.ReturnType);
        entry.DeclaringType.Methods.Add(body);
        foreach (var parameter in entry.GenericParameters)
        {
            var copy = new GenericParameter(parameter.Name, body) { Attributes = parameter.Attributes };
            foreach (var constraint in parameter.Constraints) { copy.Constraints.Add(new GenericParameterConstraint(constraint.ConstraintType)); }
            body.GenericParameters.Add(copy);
        }
        foreach (var p in entry.Parameters) { body.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, p.ParameterType)); }
        return body;
    }

    private static void Forward(ILProcessor il, MethodDefinition entry, MethodReference target)
    {
        if (entry.HasThis) { il.Emit(OpCodes.Ldarg_0); }
        foreach (var p in entry.Parameters) { il.Emit(OpCodes.Ldarg, p); }
        il.Emit(OpCodes.Call, target);
        il.Emit(OpCodes.Ret);
    }

    private static void Wrap(MethodDefinition entry, MethodDefinition test, MethodDefinition invoke)
    {
        bool writesInstanceField = WritesInstanceField(entry);
        var body = Companion(entry, ImplementationPrefix);
        // A late hook on the original implementation must still see calls
        // through an already compiled wrapper.
        body.ImplAttributes |= entry.ImplAttributes & MethodImplAttributes.NoInlining;
        // Preserve compiler-generated backing fields, virtual slots and the public signature.
        body.Body = entry.Body;
        foreach (var point in entry.DebugInformation.SequencePoints) { body.DebugInformation.SequencePoints.Add(point); }
        entry.DebugInformation.SequencePoints.Clear();
        body.DebugInformation.Scope = entry.DebugInformation.Scope;
        entry.DebugInformation.Scope = null;
        entry.Body = new MethodBody(entry);
        var il = entry.Body.GetILProcessor();
        var dispatch = Companion(entry, "<DispatchGui>");
        dispatch.ImplAttributes |= MethodImplAttributes.NoInlining;
        var slow = Instruction.Create(OpCodes.Nop);
        if (test.HasParameters) { il.Emit(entry.IsStatic ? OpCodes.Ldnull : OpCodes.Ldarg_0); }
        il.Emit(OpCodes.Call, test);
        il.Emit(OpCodes.Brtrue, slow);
        Forward(il, entry, Close(body, entry));
        il.Append(slow);
        Forward(il, entry, Close(dispatch, entry));
        var scope = entry.CustomAttributes.SingleOrDefault(a => a.AttributeType.Name == "GuiReceiverUpdateAttribute");
        var canLimitToReceiver = scope == null ? null : entry.DeclaringType.Methods.Single(
            m => m.Name == (string)scope.ConstructorArguments[0].Value);
        EmitDispatch(dispatch, Close(body, dispatch), invoke, writesInstanceField, canLimitToReceiver);
    }

    private static void EmitDispatch(MethodDefinition entry, MethodReference implementation, MethodDefinition invoke,
        bool writesInstanceField, MethodDefinition? canLimitToReceiver)
    {
        var module = entry.Module;
        entry.Body = new MethodBody(entry) { InitLocals = true };
        var il = entry.Body.GetILProcessor();
        bool returns = entry.ReturnType.MetadataType != MetadataType.Void;
        bool byReference = entry.Parameters.Any(p => p.ParameterType.IsByReference);
        var arguments = new VariableDefinition(new ArrayType(module.TypeSystem.Object));
        var result = new VariableDefinition(module.TypeSystem.Object);
        entry.Body.Variables.Add(arguments);
        entry.Body.Variables.Add(result);
        il.Emit(OpCodes.Ldc_I4, entry.Parameters.Count);
        il.Emit(OpCodes.Newarr, module.TypeSystem.Object);
        il.Emit(OpCodes.Stloc, arguments);
        foreach (var p in entry.Parameters)
        {
            if (p.IsOut) { continue; }
            il.Emit(OpCodes.Ldloc, arguments);
            il.Emit(OpCodes.Ldc_I4, p.Index);
            il.Emit(OpCodes.Ldarg, p);
            var type = p.ParameterType;
            if (type is ByReferenceType address) { type = address.ElementType; il.Emit(OpCodes.Ldobj, type); }
            if (type.IsValueType || type.IsGenericParameter) { il.Emit(OpCodes.Box, type); }
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(entry.IsStatic ? OpCodes.Ldnull : OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldtoken, implementation);
        il.Emit(OpCodes.Ldtoken, ClosedOwner(entry.DeclaringType));
        il.Emit(OpCodes.Ldloc, arguments);
        il.Emit(!returns && !byReference ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        if (canLimitToReceiver == null)
        {
            il.Emit(writesInstanceField ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        }
        else
        {
            il.Emit(OpCodes.Ldarg_0);
            foreach (var p in entry.Parameters) { il.Emit(OpCodes.Ldarg, p); }
            il.Emit(OpCodes.Call, Close(canLimitToReceiver, entry));
        }
        il.Emit(OpCodes.Call, invoke);
        il.Emit(OpCodes.Stloc, result);
        foreach (var p in entry.Parameters)
        {
            if (p.ParameterType is not ByReferenceType address || p.IsIn) { continue; }
            il.Emit(OpCodes.Ldarg, p);
            il.Emit(OpCodes.Ldloc, arguments);
            il.Emit(OpCodes.Ldc_I4, p.Index);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Unbox_Any, address.ElementType);
            il.Emit(OpCodes.Stobj, address.ElementType);
        }
        if (returns)
        {
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Unbox_Any, entry.ReturnType);
        }
        il.Emit(OpCodes.Ret);
    }
}
