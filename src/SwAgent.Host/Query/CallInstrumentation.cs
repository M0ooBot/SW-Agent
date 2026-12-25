using Mono.Cecil;
using Mono.Cecil.Cil;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Query;

/// <summary>
/// Times the SolidWorks and Kit members a compiled script calls (DESIGN.md §13.1). Each call instruction is pointed at a
/// generated static method with the same stack signature, which calls the member between <see cref="ScriptCallProbe.Enter"/> and,
/// in a <c>finally</c>, <see cref="ScriptCallProbe.Exit"/>. The arguments, `ref` and `out` arguments, the receiver (the same COM
/// object), the return value and any exception pass through as they are, and line numbers are unchanged.
/// </summary>
/// <remarks>
/// Not timed, and left as written: dynamic and reflection calls, delegates made from a member, and calls with a <c>constrained</c>
/// prefix, on value types or on generic types. A script that cannot be rewritten runs as compiled.
/// </remarks>
internal static class CallInstrumentation
{
    private const string TypeName = "<SwAgent>Calls";

    /// <summary>The assemblies whose members are timed: the SolidWorks interop and Kit.</summary>
    internal static bool Timed(string assembly) =>
        assembly.StartsWith("SolidWorks.Interop.", StringComparison.Ordinal) || assembly == typeof(Kit).Assembly.GetName().Name;

    /// <summary>The image and PDB with the calls instrumented, or those given when there is nothing to do or rewriting fails.</summary>
    internal static (byte[] Image, byte[] Symbols, CallTimingMode Mode) Rewrite(byte[] image, byte[] symbols,
        Func<string, bool>? timed = null)
    {
#pragma warning disable CA1031 // Timing is diagnostics: a script that cannot be rewritten runs as compiled.
        try
        {
            return Instrument(image, symbols, timed ?? Timed);
        }
        // Not out of memory: the compile server ends after one.
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return (image, symbols, CallTimingMode.RewriteFailed);
        }
#pragma warning restore CA1031
    }

    private static (byte[] Image, byte[] Symbols, CallTimingMode Mode) Instrument(byte[] image, byte[] symbols, Func<string, bool> timed)
    {
        using var input = new MemoryStream(image, writable: false);
        using var inputSymbols = new MemoryStream(symbols, writable: false);
        using var module = ModuleDefinition.ReadModule(input, new ReaderParameters
        {
            ReadingMode = ReadingMode.Immediate,
            ReadSymbols = true,
            SymbolStream = inputSymbols,
            SymbolReaderProvider = new PortablePdbReaderProvider(),
        });
        var probe = new Probe(module);
        var thunks = new Dictionary<string, MethodDefinition>(StringComparer.Ordinal);
        var holder = new TypeDefinition("", TypeName,
            TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            module.TypeSystem.Object);
        // Only methods without type parameters are rewritten: each can be prepared before the script runs (ScriptPreparation).
        foreach (var method in module.GetTypes().Where(type => !type.HasGenericParameters).SelectMany(type => type.Methods)
            .Where(method => method.HasBody && !method.HasGenericParameters).ToArray())
        {
            foreach (var instruction in method.Body.Instructions)
            {
                if (instruction.OpCode != OpCodes.Call && instruction.OpCode != OpCodes.Callvirt ||
                    instruction.Operand is not MethodReference target || !CanTime(instruction, target, timed))
                    continue;
                var key = instruction.OpCode.Name + " " + target.FullName;
                if (!thunks.TryGetValue(key, out var thunk))
                {
                    thunk = Thunk(module, probe, target, instruction.OpCode, thunks.Count);
                    holder.Methods.Add(thunk);
                    thunks.Add(key, thunk);
                }
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = thunk;
            }
        }
        if (thunks.Count == 0)
            return (image, symbols, CallTimingMode.NothingToTime);
        module.Types.Add(holder);
        using var output = new MemoryStream();
        using var outputSymbols = new MemoryStream();
        module.Write(output, new WriterParameters
        {
            WriteSymbols = true,
            SymbolStream = outputSymbols,
            SymbolWriterProvider = new PortablePdbWriterProvider(),
        });
        return (output.ToArray(), outputSymbols.ToArray(), CallTimingMode.Timed);
    }

    private static bool CanTime(Instruction instruction, MethodReference target, Func<string, bool> timed)
    {
        var declaring = target.DeclaringType;
        // A call with a receiver and no virtual dispatch is a value type's or a base class's; its receiver is not a plain argument.
        return declaring is not (GenericInstanceType or ArrayType) &&
            !(instruction.OpCode == OpCodes.Call && target.HasThis) &&
            target.CallingConvention != MethodCallingConvention.VarArg &&
            // A thunk has no type parameters to pass on.
            !(target is GenericInstanceMethod generic && generic.GenericArguments.Any(argument => argument.ContainsGenericParameter)) &&
            instruction.Previous?.OpCode.OpCodeType != OpCodeType.Prefix &&
            declaring.Scope is AssemblyNameReference assembly && timed(assembly.Name) &&
            // Kit's properties (ctx.Sw, a result's fields) are not work, and would crowd the list.
            !(assembly.Name == typeof(Kit).Assembly.GetName().Name &&
                (target.Name.StartsWith("get_", StringComparison.Ordinal) || target.Name.StartsWith("set_", StringComparison.Ordinal)));
    }

    private static MethodDefinition Thunk(ModuleDefinition module, Probe probe, MethodReference target, OpCode call, int index)
    {
        var generic = target as GenericInstanceMethod;
        var thunk = new MethodDefinition("Call" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
        thunk.ReturnType = Close(target.ReturnType, generic);
        if (target.HasThis)
            thunk.Parameters.Add(new ParameterDefinition(target.DeclaringType));
        foreach (var parameter in target.Parameters)
            thunk.Parameters.Add(new ParameterDefinition(Close(parameter.ParameterType, generic)));

        var body = thunk.Body;
        var il = body.GetILProcessor();
        var returns = thunk.ReturnType.MetadataType != MetadataType.Void;
        var result = returns ? new VariableDefinition(thunk.ReturnType) : null;
        if (result is not null)
        {
            body.Variables.Add(result);
            body.InitLocals = true;
        }
        var kit = ((AssemblyNameReference)target.DeclaringType.Scope).Name == typeof(Kit).Assembly.GetName().Name;
        il.Emit(OpCodes.Call, kit ? probe.EnterKit : probe.Enter);
        var first = il.Create(OpCodes.Nop);
        il.Append(first);
        foreach (var parameter in thunk.Parameters)
            il.Emit(OpCodes.Ldarg, parameter);
        il.Emit(call, target);
        if (result is not null)
            il.Emit(OpCodes.Stloc, result);
        var end = result is null ? il.Create(OpCodes.Ret) : il.Create(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Leave, end);
        var handler = il.Create(OpCodes.Ldstr, Name(target));
        il.Append(handler);
        il.Emit(OpCodes.Call, kit ? probe.ExitKit : probe.Exit);
        il.Emit(OpCodes.Endfinally);
        il.Append(end);
        if (result is not null)
            il.Emit(OpCodes.Ret);
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = first,
            TryEnd = handler,
            HandlerStart = handler,
            HandlerEnd = end,
        });
        return thunk;
    }

    // Type and member names of the SolidWorks and Kit API only: never anything the script declares.
    private static string Name(MethodReference target)
    {
        var type = target.DeclaringType;
        var name = type.Name;
        while (type.DeclaringType is { } outer)
        {
            name = outer.Name + "." + name;
            type = outer;
        }
        return name + "." + target.Name;
    }

    // A generic member's signature with the call's type arguments in place.
    private static TypeReference Close(TypeReference type, GenericInstanceMethod? method) => type switch
    {
        _ when method is null => type,
        GenericParameter { Type: GenericParameterType.Method } parameter => method.GenericArguments[parameter.Position],
        ByReferenceType reference => new ByReferenceType(Close(reference.ElementType, method)),
        ArrayType { IsVector: true } array => new ArrayType(Close(array.ElementType, method)),
        GenericInstanceType instance => Instantiate(instance, method),
        RequiredModifierType modifier => new RequiredModifierType(modifier.ModifierType, Close(modifier.ElementType, method)),
        _ => type,
    };

    private static GenericInstanceType Instantiate(GenericInstanceType type, GenericInstanceMethod method)
    {
        var closed = new GenericInstanceType(type.ElementType);
        foreach (var argument in type.GenericArguments)
            closed.GenericArguments.Add(Close(argument, method));
        return closed;
    }

    private sealed class Probe
    {
        internal Probe(ModuleDefinition module)
        {
            var name = typeof(ScriptCallProbe).Assembly.GetName();
            var assembly = new AssemblyNameReference(name.Name, name.Version);
            module.AssemblyReferences.Add(assembly);
            var type = new TypeReference(typeof(ScriptCallProbe).Namespace, nameof(ScriptCallProbe), module, assembly);
            Enter = Method(nameof(ScriptCallProbe.Enter));
            Exit = Method(nameof(ScriptCallProbe.Exit), module.TypeSystem.String);
            EnterKit = Method(nameof(ScriptCallProbe.EnterKit));
            ExitKit = Method(nameof(ScriptCallProbe.ExitKit), module.TypeSystem.String);

            MethodReference Method(string method, params TypeReference[] parameters)
            {
                var reference = new MethodReference(method, module.TypeSystem.Void, type);
                foreach (var parameter in parameters)
                    reference.Parameters.Add(new ParameterDefinition(parameter));
                return reference;
            }
        }

        internal MethodReference Enter { get; }

        internal MethodReference Exit { get; }

        internal MethodReference EnterKit { get; }

        internal MethodReference ExitKit { get; }
    }
}
