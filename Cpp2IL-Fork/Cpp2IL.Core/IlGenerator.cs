using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils.AsmResolver;

namespace Cpp2IL.Core;

public static class IlGenerator
{
    private const string HelpersNamespace = "Cpp2ILInjected";
    private const string HelpersTypeName = "Cpp2ILHelpers";
    private const string NoteIssueMethodName = "NoteDecompilerIssue";

    /// <summary>
    /// Cpp2ILHelpers is the last type still injected into all 150 assemblies once the attribute types are
    /// dropped, and its 149 twins account for the remaining CS0433 - 5.207 methods. Skipping the injection
    /// makes GenerateIl fall back to Console.WriteLine for the markers, which is a corlib method and so has
    /// no twin. BodyScan matches the callee name against NoteDecompilerIssue or WriteLine, so the marker
    /// measurement stays intact either way.
    /// </summary>
    public static readonly bool SkipHelpersType = Environment.GetEnvironmentVariable("CPP2IL_NO_HELPERS") != "0";

    // Emits an unfused .ctor call as newobj instead of a call. On by default (CPP2IL_CTOR_NEWOBJ=0
    // disables) - `.ctor` cannot be named as a C# member, so a call to one never compiles.
    private static readonly bool ConstructAsNewobj = Environment.GetEnvironmentVariable("CPP2IL_CTOR_NEWOBJ") != "0";

    // Casts an untyped local to what the use site expects. On by default (CPP2IL_CAST_UNTYPED=0 disables).
    private static readonly bool CastUntypedLocals = Environment.GetEnvironmentVariable("CPP2IL_CAST_UNTYPED") != "0";

    // Restores the castclass il2cpp inlined, where the value's own type says the cast went missing. On by
    // default (CPP2IL_CAST_MISMATCH=0 disables) once measured with the class read below: STRICT
    // 11,363 -> 11,677, and it empties the "cannot convert 'System.Delegate' to 'System.Action'" shape,
    // 264 methods, on its own. Clean types and class-level errors both unchanged.
    private static readonly bool CastMismatchedValues = Environment.GetEnvironmentVariable("CPP2IL_CAST_MISMATCH") != "0";

    // Reads an object's class off the object where the callee's parameter is a System.Type. On by default
    // (CPP2IL_KLASS_TYPE=0 disables): it empties the "cannot convert 'System.Delegate' to 'System.Type'"
    // shape, 228 methods, and fires at 314 argument positions.
    private static readonly bool KlassArgumentsAsType = Environment.GetEnvironmentVariable("CPP2IL_KLASS_TYPE") != "0";

    // Pushes null rather than a native zero where a reference is expected. On by default, worth 45 methods.
    private static readonly bool PlaceholderNull = Environment.GetEnvironmentVariable("CPP2IL_PLACEHOLDER_NULL") != "0";

    // Loads typeof(T) as the bare handle where the slot is a RuntimeTypeHandle, instead of resolving it to
    // a Type that the call being built then cannot take. On by default (CPP2IL_TYPE_HANDLE=0 disables):
    // 594 argument positions over 88 refused methods, none in a body that runs.
    private static readonly bool TypeHandleAsHandle = Environment.GetEnvironmentVariable("CPP2IL_TYPE_HANDLE") != "0";

    // Emits default(T) rather than the literal 0 where a zero constant reaches a struct-typed slot. On by
    // default (CPP2IL_ZERO_STRUCT=0 disables): 67 argument positions over 37 refused methods.
    private static readonly bool ZeroAsDefaultStruct = Environment.GetEnvironmentVariable("CPP2IL_ZERO_STRUCT") != "0";

    // Lets the two above name a struct that lives in another assembly. Separate switch because it widens
    // PushPlaceholderZero everywhere it is already called from, not just at the site added for it
    // (CPP2IL_REF_STRUCT_DEFAULT=0 disables).
    private static readonly bool ReferencedStructsAsDefault = Environment.GetEnvironmentVariable("CPP2IL_REF_STRUCT_DEFAULT") != "0";

    // Reads the primitive out of a single-field wrapper struct before arithmetic. On by default: without it
    // the IL is invalid and the JIT refuses the method. CPP2IL_UNWRAP_STRUCTS=0 disables.
    private static readonly bool UnwrapValueStructs = Environment.GetEnvironmentVariable("CPP2IL_UNWRAP_STRUCTS") != "0";

    // The same repair one step out, for a struct that holds its whole value in several overlapping fields
    // rather than in one. See UnionValueField.
    //
    // Measured at -50 STRICT on the first attempt, and the cost was not the ldfld this adds. Reading the
    // IL of out_w34 says every local a union member is read off was zeroed at entry and is fine; the CS0165
    // family came from the WRITE back, StackCoercion's wrapper local, which filled one member of a
    // three-name struct and then read it whole. 329 EntityRef sites and 20 Color32 ones, 174 methods,
    // against 62 methods the report counted as recoverable - and -50 = +12 repaired - 62 lost, which is the
    // whole of the deficit. Both write sites now zero a multi-field struct first, which C# reads as the
    // assignment it could not infer and which the member covering the struct overwrites byte for byte.
    // Measured after the fix: 13.231, adica +11 fata de 13.220 - deci pornit implicit
    // (CPP2IL_UNION_STRUCTS=0 il opreste), iar CS0165 a disparut cu totul, nu doar a scazut.
    // StackCoercion citeste acelasi comutator pentru jumatatea lui. Vezi UnionValueField.
    private static readonly bool UnwrapUnionStructs = Environment.GetEnvironmentVariable("CPP2IL_UNION_STRUCTS") != "0";

    // Types each side of a comparison from the other. Measured worse; kept so the experiment can be redone.
    private static readonly bool ComparisonTypes = Environment.GetEnvironmentVariable("CPP2IL_CMP_TYPES") == "1";

    // Gives a read out of an il2cpp runtime structure the width its use site asks for, instead of always a
    // native int. On by default (CPP2IL_META_ZERO=0 disables).
    private static readonly bool MetadataZeroWidth = Environment.GetEnvironmentVariable("CPP2IL_META_ZERO") != "0";

    // In a comparison, gives the width to the side that could not be recovered, and only to that side.
    // On by default (CPP2IL_CMP_ZERO=0 disables).
    private static readonly bool ComparisonZeroWidth = Environment.GetEnvironmentVariable("CPP2IL_CMP_ZERO") != "0";

    // Does an ordering comparison of native ints on int64. On by default (CPP2IL_NINT_CMP=0 disables).
    private static readonly bool NativeIntOrdering = Environment.GetEnvironmentVariable("CPP2IL_NINT_CMP") != "0";

    // Lets a fabricated zero standing opposite a typeof operand be pushed as a reference rather than as a
    // native int. On by default (CPP2IL_TYPE_HANDLE=0 disables).
    private static readonly bool TypeOperandComparisons = Environment.GetEnvironmentVariable("CPP2IL_TYPE_HANDLE") != "0";

    // Reads or writes a backing field owned by another type through its property. On by default (CPP2IL_BACKING_PROP=0).
    private static readonly bool RouteBackingFields = Environment.GetEnvironmentVariable("CPP2IL_BACKING_PROP") != "0";

    /// <summary>
    /// Puts by-ref where C# puts it - on the argument, not on the value. On by default
    /// (CPP2IL_REF_ARGS=0 disables). One switch rather than two because the emission and the typing it
    /// depends on are a single decision: <see cref="Analysis.LocalVariables"/> stops calling a
    /// pointer-carrying register a byref local only because <see cref="TryLoadByReference"/> now supplies
    /// the address the call site needs, and either half on its own would trade one compile error for another.
    /// </summary>
    public static readonly bool ByRefAtCallSite = Environment.GetEnvironmentVariable("CPP2IL_REF_ARGS") != "0";

    /// <summary>
    /// Emits an explicit initobj per local at method entry. The runtime already zeroes them because
    /// InitializeLocals is set, but the decompiled C# cannot prove it and every read becomes CS0165.
    /// Costs about 22% more output, so it is only worth it when the output is meant to be recompiled.
    /// </summary>
    public static readonly bool InitialiseLocals = Environment.GetEnvironmentVariable("CPP2IL_INIT_LOCALS") == "1";

    /// <summary>
    /// Zeroeste un local de tip nativ inline, cu ldc.i4.0 urmat de conv.i, in loc sa cheme
    /// System.IntPtr::get_Zero. On by default (CPP2IL_NINT_ZERO_INLINE=0 revine la apel).
    /// Apelul se rezolva la rulare catre ciotul de mscorlib pe care il emite Cpp2IL, unde proprietatea
    /// nu exista, iar recensamantul a numarat 18.255 de metode care cad cu
    /// "MissingMethodException: Method not found: 'IntPtr System.IntPtr.get_Zero()'" - 89% din toata
    /// categoria "membru inexistent". Perechea inline nu depinde de niciun membru din afara si da acelasi
    /// zero. Decompilatorul o randeaza ca o conversie EXPLICITA, nu ca "IntPtr x = 0;": conv.i trece prin
    /// TypeAnalysis.HandleConversion, care pune ExpectedType pe literal, iar Convert() taie pe ramura
    /// CastTo fiindca IsSigned(ElementType.I) este true. Verificat si in iesire, nu doar in sursa
    /// decompilatorului: tiparul exista deja in out_sa4 (343 din primele 1.067 de corpuri scanate) si
    /// jurnalele de compilare nu contin niciun "Cannot implicitly convert type 'int' to 'System.IntPtr'".
    /// </summary>
    private static readonly bool InlineNativeIntZero = Environment.GetEnvironmentVariable("CPP2IL_NINT_ZERO_INLINE") != "0";

    /// <summary>
    /// Inchide blocul de avertismente diagnostice cu un terminator, ca sirul de IL sa nu cada peste
    /// sfarsitul metodei. On by default (CPP2IL_DIAG_TERMINATOR=0 lasa blocul neterminat).
    /// Avertismentele se adauga dupa ultimul ret al corpului, deci ultima instructiune a metodei ajunge
    /// sa fie un call, iar un corp care nu se termina cu un terminator nu este IL valid si runtime-ul il
    /// refuza intreg, inainte sa ruleze ceva. Masurat pe recensamant: din 12.003 corpuri refuzate, 8.999
    /// au ultima instructiune ne-terminator si 8.497 poarta exact blocul asta - in timp ce din 29.742 de
    /// corpuri pe care runtime-ul le-a acceptat (rulate sau care au aruncat), niciunul nu are coada asta.
    /// </summary>
    private static readonly bool TerminateDiagnosticBlock = Environment.GetEnvironmentVariable("CPP2IL_DIAG_TERMINATOR") != "0";

    public static void InjectHelpersType(ApplicationAnalysisContext appContext)
    {
        if (SkipHelpersType)
            return;

        var helpersType = appContext.InjectTypeIntoSharedAssembly(
            HelpersNamespace,
            HelpersTypeName,
            appContext.SystemTypes.SystemObjectType,
            TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Abstract | TypeAttributes.Sealed);

        helpersType.InjectMethodToAllAssemblies(
            NoteIssueMethodName,
            appContext.SystemTypes.SystemVoidType,
            MethodAttributes.Public | MethodAttributes.Static,
            [appContext.SystemTypes.SystemStringType]);
    }

    /// <summary>
    /// True for the single instance field a primitive struct stores itself in - System.Int32::m_value and
    /// friends. Its type is the primitive itself, which no user-defined struct can claim, so the test does
    /// not catch a real field. String and object are excluded: their internal fields hold something other
    /// than the value (length, sync block) and dropping a read of them would change what the code does.
    /// </summary>
    private static bool IsPrimitiveBackingField(FieldAnalysisContext field)
    {
        if (field.IsStatic)
            return false;

        if (field.DeclaringType.FullName is "System.Boolean" or "System.Byte" or "System.SByte"
            or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32"
            or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double"
            or "System.Char" or "System.IntPtr" or "System.UIntPtr"
            && field.FieldType.FullName == field.DeclaringType.FullName)
            return true;

        if (field.DeclaringType.ToTypeSignature() is not CorLibTypeSignature { ElementType: var owner })
            return false;

        if (owner is AsmResolver.PE.DotNet.Metadata.Tables.ElementType.String or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.Object)
            return false;

        return field.FieldType.ToTypeSignature() is CorLibTypeSignature { ElementType: var value } && value == owner;
    }

    /// <summary>
    /// il2cpp compares a reference or a pointer against literal 0, and emitting that 0 as an int gives C#
    /// like <c>x == 0</c>, which does not compile - CS0019, and the largest single cause of it by far.
    /// A reference gets ldnull, restoring the null test the source had. A pointer keeps its numeric
    /// identity but is widened to native int, so the comparison is IntPtr against IntPtr rather than int;
    /// substituting null there would change the meaning, since 0 really is IntPtr.Zero.
    /// Anything else, including bitwise arithmetic on pointers, is left exactly as it was.
    /// </summary>
    // Diagnostic-only (env CPP2IL_ZERODIAG=1): names the operand kinds compared against literal 0 that the
    // rewrite below declines to touch, so the remaining shapes can be found rather than guessed at. One line
    // per distinct kind. Zero cost when off.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> UnhandledZeroOperands = new();

    private static void ReportUnhandledZeroComparison(IOperand operand)
    {
        if (Environment.GetEnvironmentVariable("CPP2IL_ZERODIAG") != "1")
            return;

        var kind = operand.GetType().Name;
        if (UnhandledZeroOperands.TryAdd(kind, 0))
            Console.Error.WriteLine($"[zerodiag] operand comparat cu 0, netratat: {kind}");
    }

    // Diagnostic-only (env CPP2IL_METADIAG=1): counts the reads out of il2cpp runtime structures that end
    // as a fabricated zero, by structure and by offset. Zero cost when off.
    //
    // Intrebarea pentru care a fost scris e inchisa: 0x132 e octetul corect, si nu fiindca diagnosticul
    // l-a numarat de 5.240 de ori fata de zero la 0x135, ci fiindca sursa libil2cpp a versiunii exacte a
    // jocului (Unity 2021.3.25f1, IL2CPP 29) spune ca ClassInlines::InitFromCodegen e exact
    // `if (klass->initialized_and_no_error) return klass;`, iar campul ala e bitul 0 al octetului de la
    // 0x132. 0x135 n-a fost niciodata candidat. Vezi Il2CppClassUsefulOffsets pentru derivarea completa.
    //
    // Ramane util pentru orice alta structura runtime pe care nu am citit-o inca din sursa.
    // Zero cost when off.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long[]> MetadataReads = new();
    private static int _metaDiagHooked;

    private static void ReportMetadataRead(TypeAnalysisContext baseType, long addend)
    {
        if (Environment.GetEnvironmentVariable("CPP2IL_METADIAG") != "1")
            return;

        if (System.Threading.Interlocked.Exchange(ref _metaDiagHooked, 1) == 0)
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                Console.WriteLine("==== METADATA-READ DIAG (structura+offset: cate ori) ====");
                foreach (var entry in MetadataReads.OrderByDescending(e => e.Value[0]))
                    Console.WriteLine($"  {entry.Key,-52} {entry.Value[0],8}");
            };

        var key = $"{baseType.GetType().Name}+0x{addend:X}";
        System.Threading.Interlocked.Increment(ref MetadataReads.GetOrAdd(key, _ => new long[1])[0]);
    }

    private static bool TryEmitZeroAgainstNonInt(Instruction instruction, int operandIndex, CilInstructionCollection instructions)
    {
        if (instruction.OpCode is not (OpCode.CheckEqual or OpCode.CheckNotEqual))
            return false;

        if (instruction.Operands[operandIndex] is not Immediate { UnsignedValue: 0 })
            return false;

        TypeAnalysisContext? otherType;
        switch (instruction.Operands[operandIndex == 1 ? 2 : 1])
        {
            // A local whose type was never resolved is declared as object further down, so the comparison is
            // against a reference either way and the literal 0 cannot stand. Treating it as one here is what
            // makes the untyped half of these comparisons compile at all.
            case LocalVariable { Type: null }:
                instructions.Add(CilOpCodes.Ldnull);
                return true;

            case LocalVariable local:
                otherType = local.Type;
                break;

            // Fields carry a declared type just as locals do, and a field compared against 0 is the same
            // situation; leaving them out is what kept the pointer comparisons unfixed.
            case FieldReference fieldRef:
                otherType = fieldRef.Field.FieldType;
                break;

            // A string is a reference, so the 0 is a null test whatever the other side looks like.
            case StringLiteral:
                instructions.Add(CilOpCodes.Ldnull);
                return true;

            // These are all emitted as a native int further down - a raw memory read, the address of
            // something, a method pointer, a class pointer - so the zero they are compared against has to be
            // native int too, or the comparison reads as IntPtr against int and does not compile.
            case MemoryOperand or AddressOf or RuntimeMethodInfoAnalysisContext or RuntimeClassTypeAnalysisContext:
                instructions.Add(CilOpCodes.Ldc_I4_0);
                instructions.Add(CilOpCodes.Conv_I);
                return true;

            default:
                ReportUnhandledZeroComparison(instruction.Operands[operandIndex == 1 ? 2 : 1]);
                return false;
        }

        if (otherType is null)
            return false;

        if (!otherType.IsValueType)
        {
            instructions.Add(CilOpCodes.Ldnull);
            return true;
        }

        // il2cpp metadata resolves System.IntPtr as an ordinary struct rather than the native int primitive,
        // so the signature check alone misses it and the comparison stays IntPtr against int. Match the name
        // as well, otherwise the largest pointer-comparison shape never gets fixed.
        if (otherType.ToTypeSignature() is CorLibTypeSignature { ElementType: AsmResolver.PE.DotNet.Metadata.Tables.ElementType.I or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U }
            || otherType.FullName is "System.IntPtr" or "System.UIntPtr")
        {
            instructions.Add(CilOpCodes.Ldc_I4_0);
            instructions.Add(CilOpCodes.Conv_I);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Internal fields the runtime reads directly but C# cannot name, so a plain ldfld gives CS1061. They
    /// need two different treatments, and confusing them is the worst outcome: one has a public equivalent
    /// and must be mapped onto it, the other is native plumbing and must be dropped, because mapping it to
    /// anything would compile and then behave differently. The caller has already pushed the instance.
    /// Anything not listed here keeps its ldfld, so an unknown field still shows up as an error rather than
    /// being quietly guessed at.
    /// </summary>
    private static bool TryEmitInternalFieldRead(FieldAnalysisContext field, MethodDefinition definition, CilInstructionCollection instructions)
    {
        var module = definition.DeclaringModule!;
        var factory = module.CorLibTypeFactory;

        // String stores its length in a private field; the public equivalent is Length.
        if (field.Name is "_stringLength" or "m_stringLength"
            && field.DeclaringType.ToTypeSignature() is CorLibTypeSignature { ElementType: AsmResolver.PE.DotNet.Metadata.Tables.ElementType.String })
        {
            instructions.Add(CilOpCodes.Callvirt, factory.CorLibScope
                .CreateTypeReference("System", "String")
                .CreateMemberReference("get_Length", MethodSignature.CreateInstance(factory.Int32)));
            return true;
        }

        // System.RuntimeTypeHandle::value is a private IntPtr field; the public equivalent is Value.
        if (field.Name == "value" && field.DeclaringType.FullName == "System.RuntimeTypeHandle")
        {
            var handleType = factory.CorLibScope.CreateTypeReference("System", "RuntimeTypeHandle");
            var handleSig = handleType.ToTypeSignature(true);
            var handleScratch = ScratchLocal(definition, handleSig);
            instructions.Add(CilOpCodes.Stloc, handleScratch);
            instructions.Add(CilOpCodes.Ldloca, handleScratch);
            instructions.Add(CilOpCodes.Call, handleType.CreateMemberReference("get_Value",
                MethodSignature.CreateInstance(factory.IntPtr)));
            return true;
        }

        // Standard BCL generic collections inline private `_size`/`_count` reads; map back to public Count.
        if ((field.Name == "_size" && field.DeclaringType.FullName is string listName
                && (listName.StartsWith("System.Collections.Generic.List`1", StringComparison.Ordinal)
                    || listName.StartsWith("System.Collections.Generic.Queue`1", StringComparison.Ordinal)
                    || listName.StartsWith("System.Collections.Generic.Stack`1", StringComparison.Ordinal)
                    || listName.StartsWith("System.Collections.Generic.SortedList`2", StringComparison.Ordinal)))
            || (field.Name == "_count" && field.DeclaringType.FullName is string setName
                && setName.StartsWith("System.Collections.Generic.HashSet`1", StringComparison.Ordinal)))
        {
            var ownerType = field.DeclaringType is GenericInstanceTypeAnalysisContext git ? git.GenericType : field.DeclaringType;
            var getter = ownerType.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == "get_Count" && m.Parameters.Count == 0);
            if (getter != null)
            {
                MethodAnalysisContext targetGetter = field.DeclaringType is GenericInstanceTypeAnalysisContext instance
                    ? new ConcreteGenericMethodAnalysisContext(getter, instance.GenericArguments, [])
                    : getter;
                instructions.Add(CilOpCodes.Callvirt, targetGetter.ToMethodDescriptor());
                return true;
            }
        }

        // System.ArraySegment<T> private fields `_array`/`_offset`/`_count` -> public Array/Offset/Count properties.
        if (field.Name is "_array" or "_offset" or "_count"
            && field.DeclaringType.FullName is string segName
            && segName.StartsWith("System.ArraySegment`1", StringComparison.Ordinal))
        {
            var ownerType = field.DeclaringType is GenericInstanceTypeAnalysisContext git ? git.GenericType : field.DeclaringType;
            var getterName = field.Name switch
            {
                "_array" => "get_Array",
                "_offset" => "get_Offset",
                _ => "get_Count",
            };
            var getter = ownerType.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == getterName && m.Parameters.Count == 0);
            if (getter != null)
            {
                MethodAnalysisContext targetGetter = field.DeclaringType is GenericInstanceTypeAnalysisContext instance
                    ? new ConcreteGenericMethodAnalysisContext(getter, instance.GenericArguments, [])
                    : getter;
                var segScratch = ScratchLocal(definition, field.DeclaringType.ToTypeSignature());
                instructions.Add(CilOpCodes.Stloc, segScratch);
                instructions.Add(CilOpCodes.Ldloca, segScratch);
                instructions.Add(CilOpCodes.Call, targetGetter.ToMethodDescriptor());
                return true;
            }
        }

        // System.Nullable<T> private fields `hasValue`/`value` -> public HasValue/Value properties.
        if (field.Name is "hasValue" or "has_value" or "value"
            && field.DeclaringType.FullName is string nullableName
            && nullableName.StartsWith("System.Nullable`1", StringComparison.Ordinal))
        {
            var ownerType = field.DeclaringType is GenericInstanceTypeAnalysisContext git ? git.GenericType : field.DeclaringType;
            var getterName = field.Name == "value" ? "get_Value" : "get_HasValue";
            var getter = ownerType.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == getterName && m.Parameters.Count == 0);
            if (getter != null)
            {
                MethodAnalysisContext targetGetter = field.DeclaringType is GenericInstanceTypeAnalysisContext instance
                    ? new ConcreteGenericMethodAnalysisContext(getter, instance.GenericArguments, [])
                    : getter;
                var nullableScratch = ScratchLocal(definition, field.DeclaringType.ToTypeSignature());
                instructions.Add(CilOpCodes.Stloc, nullableScratch);
                instructions.Add(CilOpCodes.Ldloca, nullableScratch);
                instructions.Add(CilOpCodes.Call, targetGetter.ToMethodDescriptor());
                return true;
            }
        }

        // UnityEngine.Object::m_CachedPtr is the native object pointer. Nothing in C# corresponds to it, so
        // discard the instance and yield a null pointer, the same shape the runtime-metadata reads produce.
        if (field.Name == "m_CachedPtr")
        {
            instructions.Add(CilOpCodes.Pop);
            instructions.Add(CilOpCodes.Ldc_I4_0);
            instructions.Add(CilOpCodes.Conv_I);
            return true;
        }

        return false;
    }

    public static void GenerateIl(MethodAnalysisContext context, MethodDefinition definition)
    {
        var assembly = context.DeclaringType!.DeclaringAssembly;
        var module = definition.DeclaringModule!;
        var factory = module.CorLibTypeFactory;

        // The helper now lives in one shared assembly rather than a copy per assembly, so look there first
        // and fall back to a local copy for runs that still inject per-assembly. Without this the lookup
        // silently misses and every marker degrades into a Console.WriteLine.
        var helpersHost = assembly.AppContext.AssembliesByName.TryGetValue(ApplicationAnalysisContext.SharedInjectedAssemblyName, out var sharedHost)
            ? sharedHost
            : assembly;

        var noteIssueContext = helpersHost
            .GetTypeByFullName($"{HelpersNamespace}.{HelpersTypeName}")?.Methods.FirstOrDefault(m => m.Name == NoteIssueMethodName);

        var writeLine = noteIssueContext != null
            // A definition from another module cannot be called directly; importing turns it into a member
            // reference carrying the assembly reference. Same-module definitions pass through unchanged.
            ? module.DefaultImporter.ImportMethod(noteIssueContext.ToMethodDescriptor())
            : factory.CorLibScope
                .CreateTypeReference("System", "Console")
                .CreateMemberReference("WriteLine", MethodSignature.CreateStatic(factory.Void, [factory.String]));

        // Change branch targets to instructions
        foreach (var instruction in context.ControlFlowGraph!.Blocks.SelectMany(block => block.Instructions))
        {
            if (instruction.Operands.Count > 0 && instruction.Operands[0] is Block target)
            {
                if (target.Instructions.Count > 0)
                    instruction.SetOperand(0, target.Instructions[0]);
            }
        }

        var body = new CilMethodBody()
        {
            InitializeLocals = true, // Without this ILSpy does: CompilerServices.Unsafe.SkipInit(out object obj);
            ComputeMaxStackOnBuild = false // There's stack imbalance somewhere, but this works for now
        };

        definition.CilMethodBody = body;

        // Make sure context.Locals actually has all locals (idk why it doesn't sometimes)
        foreach (var operand in context.ControlFlowGraph.Instructions.SelectMany(i => i.Operands))
        {
            LocalVariable? local = null;

            if (operand is FieldReference field)
                local = field.Local;

            if (operand is LocalVariable local2)
                local = local2;

            if (operand is MemoryOperand memory && memory.Base is LocalVariable local3)
                local = local3;

            var elementOperand = operand is AddressOf { Target: ArrayAccess elementAddress } ? elementAddress : operand;

            if (elementOperand is ArrayAccess arrayAccess)
            {
                local = arrayAccess.Array;

                if (arrayAccess.Index is LocalVariable index && !context.Locals.Contains(index))
                    context.Locals.Add(index);
            }

            if (operand is ArrayLength arrayLength)
                local = arrayLength.Array;

            if (operand is AddressOf { Target: LocalVariable addressed })
                local = addressed;

            if (operand is AddressOf { Target: FieldReference addressedField })
                local = addressedField.Local;

            if (local != null && !context.Locals.Contains(local))
                context.Locals.Add(local);
        }

        TypeArithmeticDestinations(context);

        // Map ISIL locals to IL
        Dictionary<LocalVariable, CilLocalVariable> locals = [];
        foreach (var local in context.Locals)
        {
            TypeSignature ilType;

            // Use object if type couldn't be determined, or if it's void, which no locals sig can hold
            if (local.Type != null && local.Type != context.AppContext.SystemTypes.SystemVoidType)
                ilType = local.Type.ToTypeSignature();
            else
                ilType = module.CorLibTypeFactory.Object;

            var ilLocal = new CilLocalVariable(ilType);
            body.LocalVariables.Add(ilLocal);
            locals.Add(local, ilLocal);
        }

        // The runtime already zeroes these because InitializeLocals is set, but the decompiled C# declares
        // them without an initialiser and the compiler cannot prove assignment across recovered control
        // flow, so every read becomes CS0165 - thousands of methods, over obj, obj2, num, flag and the rest.
        // An explicit initobj at entry states what already happens at runtime, which costs two instructions
        // per local and changes nothing about behaviour.
        // Off by default because it costs two instructions per local, about 22% more output, which buys
        // nothing for a run meant to be read rather than recompiled.
        // Held rather than emitted, because in a constructor these cannot go first - see the call to
        // EmitLocalInitialisation once the body exists.
        var localInitialisation = new List<CilInstruction>();

        if (InitialiseLocals)
        {
            foreach (var ilLocal in body.LocalVariables)
            {
                // Not a managed pointer: `initobj byte&` is legal IL but has no C# form, and the decompiler
                // renders it as `ref byte ptr = default(ref byte);` - invalid twice over, and by volume the
                // biggest syntax problem in the output (1,907 occurrences, and with it the whole
                // CS8172/CS1510/CS1073 family). A byref has nothing meaningful to be zeroed to anyway.
                if (ilLocal.VariableType is ByReferenceTypeSignature)
                    continue;

                // Nor a native int. `initobj System.IntPtr` is legal IL, but the decompiler renders it as
                // `IntPtr x = 0;` and C# has no implicit int-to-IntPtr conversion, so it does not compile -
                // 5,887 occurrences of that one line. The zeroing was never needed anyway: the body sets
                // InitializeLocals, so the runtime has already done it, and this whole pass exists only to
                // convince the C# compiler's definite-assignment check, which a native int does not need.
                // A native int is zeroed differently. `initobj System.IntPtr` is legal IL, but the
                // decompiler renders it as `IntPtr x = 0;` and C# has no implicit int-to-IntPtr
                // conversion - 5,887 occurrences of that one line. Skipping it outright then left the
                // local unassigned as far as the C# compiler could tell, which is CS0165 on 162 methods.
                // Reading IntPtr.Zero is the same zero, and it decompiles to something C# accepts.
                if (ilLocal.VariableType is CorLibTypeSignature { ElementType: AsmResolver.PE.DotNet.Metadata.Tables.ElementType.I
                    or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U })
                {
                    // Acelasi zero, dar fara sa promita un membru din afara. Apelul de mai jos cere
                    // System.IntPtr::get_Zero, iar la rulare "System.IntPtr" se leaga de ciotul de
                    // mscorlib emis de Cpp2IL, care nu are proprietatea: 18.255 de metode cad cu
                    // MissingMethodException inainte sa execute o instructiune proprie, adica 89% din
                    // toata categoria "membru inexistent" a recensamantului si 25% din corpus.
                    // ldc.i4.0 urmat de conv.i nu se leaga de nimic, si este exact ce ar fi emis un
                    // compilator C# oricum, fiindca proprietatea este [Intrinsic] si se plieaza.
                    // Decompilatorul il da ca o conversie explicita - `(IntPtr)0`, nu `IntPtr x = 0;` -
                    // deci constrangerea care a impus apelul ramane respectata: conv.i intra in
                    // TypeAnalysis.HandleConversion, care pune ExpectedType pe literal, iar Convert()
                    // iese pe ramura CastTo pentru ca IsSigned(ElementType.I) este true.
                    if (InlineNativeIntZero)
                    {
                        localInitialisation.Add(new CilInstruction(CilOpCodes.Ldc_I4_0));
                        localInitialisation.Add(new CilInstruction(CilOpCodes.Conv_I));
                        localInitialisation.Add(new CilInstruction(CilOpCodes.Stloc, ilLocal));
                        continue;
                    }

                    var zero = module.CorLibTypeFactory.CorLibScope
                        .CreateTypeReference("System", "IntPtr")
                        .CreateMemberReference("get_Zero", MethodSignature.CreateStatic(module.CorLibTypeFactory.IntPtr));

                    localInitialisation.Add(new CilInstruction(CilOpCodes.Call, zero));
                    localInitialisation.Add(new CilInstruction(CilOpCodes.Stloc, ilLocal));
                    continue;
                }

                localInitialisation.Add(new CilInstruction(CilOpCodes.Ldloca, ilLocal));
                localInitialisation.Add(new CilInstruction(CilOpCodes.Initobj, ilLocal.VariableType.ToTypeDefOrRef()));
            }
        }

        /* foreach (var instruction in context.ControlFlowGraph!.Instructions)
        {
            body.Instructions.Add(CilOpCodes.Ldstr, instruction.ToString());
            body.Instructions.Add(CilOpCodes.Call, _importer!.ImportMethod(_writeLine!));
        }
        body.Instructions.Add(CilOpCodes.Ldstr, "-------------------------------------------------------------------------");
        body.Instructions.Add(CilOpCodes.Call, _importer!.ImportMethod(_writeLine!)); */

        // Generate IL
        Dictionary<Instruction, List<CilInstruction>> instructionMap = [];
        Dictionary<Block, CilInstruction> blockEntryMap = [];
        List<(CilInstruction BranchInstruction, Block TargetBlock)> pendingBlockBranchFixups = [];

        var catchDispatch = context.ControlFlowGraph!.Instructions.FirstOrDefault(i => i.NativeCatchDispatch && i.OpCode == OpCode.ConditionalJump);
        var catchTarget = catchDispatch == null ? null : TryResolveJumpTargetBlock(catchDispatch, context.ControlFlowGraph);

        foreach (var block in context.ControlFlowGraph!.Blocks)
        {
            if (block == context.ControlFlowGraph.EntryBlock || block == context.ControlFlowGraph.ExitBlock)
                continue;

            if (block.Instructions.Count == 0)
                continue;

            foreach (var instruction in block.Instructions)
            {
                if (ReferenceEquals(instruction, catchDispatch))
                {
                    var dispatchGate = new CilInstruction(CilOpCodes.Nop);
                    body.Instructions.Add(dispatchGate);
                    instructionMap.Add(instruction, [dispatchGate]);
                    if (!blockEntryMap.ContainsKey(block)) blockEntryMap[block] = dispatchGate;
                    continue;
                }
                var generated = GenerateInstructions(instruction, context, definition, locals, writeLine);
                if (instruction.NativeCatchProtected && catchTarget != null && context.NativeCatchType != null &&
                    generated.Count > 0 && instruction.OpCode is OpCode.Call or OpCode.CallVoid or OpCode.Newobj or OpCode.Move &&
                    generated.Any(il => il.OpCode.Code is CilCode.Call or CilCode.Callvirt or CilCode.Newobj or CilCode.Ldfld or CilCode.Stfld))
                {
                    var gate = new CilInstruction(CilOpCodes.Nop);
                    var start = generated[0];
                    var caught = new CilInstruction(CilOpCodes.Pop);
                    var continuation = new CilInstruction(CilOpCodes.Nop);
                    var recover = new CilInstruction(CilOpCodes.Leave, new CilInstructionLabel());
                    body.Instructions.Insert(body.Instructions.Count - generated.Count, gate);
                    body.Instructions.Add(CilOpCodes.Leave, new CilInstructionLabel(continuation));
                    body.Instructions.Add(caught);
                    body.Instructions.Add(recover);
                    body.Instructions.Add(continuation);
                    body.ExceptionHandlers.Add(new CilExceptionHandler
                    {
                        HandlerType = CilExceptionHandlerType.Exception,
                        TryStart = new CilInstructionLabel(start),
                        TryEnd = new CilInstructionLabel(caught),
                        HandlerStart = new CilInstructionLabel(caught),
                        HandlerEnd = new CilInstructionLabel(continuation),
                        ExceptionType = context.NativeCatchType.ToTypeSignature().ToTypeDefOrRef()
                    });
                    pendingBlockBranchFixups.Add((recover, catchTarget));
                    generated.Insert(0, gate);
                }
                instructionMap.Add(instruction, generated);

                if (!blockEntryMap.ContainsKey(block) && generated.Count > 0)
                    blockEntryMap[block] = generated[0];
            }

            var lastInstruction = block.Instructions.Last();
            
            if (lastInstruction.OpCode == OpCode.ConditionalJump)
            {
                var trueTarget = TryResolveJumpTargetBlock(lastInstruction, context.ControlFlowGraph);
                var falseSuccessor = block.Successors.FirstOrDefault(s => s != trueTarget && s != context.ControlFlowGraph.ExitBlock);
                if (falseSuccessor == null) continue;
                var bridge = new CilInstruction(CilOpCodes.Br, new CilInstructionLabel());
                definition.CilMethodBody!.Instructions.Add(bridge);
                pendingBlockBranchFixups.Add((bridge, falseSuccessor));
            }

            else if (lastInstruction.OpCode != OpCode.Jump
                     && lastInstruction.OpCode != OpCode.Return
                     && lastInstruction.OpCode != OpCode.IndirectJump
                     && lastInstruction.OpCode != OpCode.Throw
                     && lastInstruction.OpCode != OpCode.Interrupt)
            {
                var successor = block.Successors.FirstOrDefault(s => s != context.ControlFlowGraph.ExitBlock);
                if (successor == null) continue;
                var bridge = new CilInstruction(CilOpCodes.Br, new CilInstructionLabel());
                definition.CilMethodBody!.Instructions.Add(bridge);
                pendingBlockBranchFixups.Add((bridge, successor));
            }
        }
        // Set IL branch targets
        foreach (var kvp in instructionMap)
        {
            var instruction = kvp.Key;
            var il = kvp.Value;

            if (instruction != catchDispatch && instruction.OpCode is (OpCode.Jump or OpCode.ConditionalJump))
            {
                var ilBranch = il.First(i => i.OpCode == CilOpCodes.Br || i.OpCode == CilOpCodes.Brtrue);

                if (instruction.Operands[0] is Block targetBlock)
                {
                    context.AddWarning($"Branch target block not in cfg: {instruction} ({targetBlock})");
                    ilBranch.OpCode = CilOpCodes.Nop;
                    ilBranch.Operand = null;
                    continue;
                }

                var target = (Instruction)instruction.Operands[0];

                if (!instructionMap.ContainsKey(target))
                {
                    context.AddWarning($"Branch target not in ISIL to IL map: {instruction} --- {target}");
                    ilBranch.OpCode = CilOpCodes.Nop;
                    ilBranch.Operand = null;
                    continue;
                }

                ilBranch.Operand = new CilInstructionLabel(instructionMap[target][0]);
            }
        }
        
        foreach (var (branchInstruction, targetBlock) in pendingBlockBranchFixups)
        {
            var target = ResolveBlockEntryInstruction(targetBlock, blockEntryMap);
            if (target == null)
            {
                context.AddWarning($"Unable to resolve branch target block: {targetBlock}");
                branchInstruction.OpCode = CilOpCodes.Nop;
                branchInstruction.Operand = null;
                continue;
            }

            branchInstruction.Operand = new CilInstructionLabel(target);
        }

        if (catchTarget != null) Analysis.ManagedCatchRegions.Combine(body);
        EmitLocalInitialisation(body, localInitialisation);

        // Both body-wide rather than per instruction, because the box and the unbox that have to agree
        // about an untyped local are emitted at unrelated sites and neither can see the other. The order
        // is what makes the first one safe: it asks for the arithmetic's common type, and the second
        // retargets each of those unboxes at the box that actually filled the local.
        Analysis.StackCoercion.UnboxArithmeticOperands(body);
        Analysis.StackCoercion.AgreeWithBox(body);

        // Last of the three, and after the zeroing prologue exists rather than before: it reads the
        // conversions the two above and the per-group reconciliation left behind, and a local it widens
        // has to have its initobj renamed along with it.
        Analysis.IntegerWidening.Widen(body);

        // The method header declares how deep the evaluation stack goes, and the runtime rejects the whole
        // body when the declared depth is too small - "Stack overflow at offset 0", before a single
        // instruction runs. It is why every recovered method that takes an argument is refused by the JIT
        // while the zero-argument getters work: the getters happen to fit in the default.
        //
        // AsmResolver can compute it, but throws where the stack does not balance, which recovered bodies
        // routinely do not. So compute it when possible and fall back to a depth that is certainly enough
        // otherwise - over-declaring costs a little stack space and is always accepted, while
        // under-declaring costs the entire method.
        SetMaxStack(body);

        // Add analysis warnings
        var instructions = body.Instructions;
        var instructionsBeforeWarnings = instructions.Count;
        foreach (var warning in context.AnalysisWarnings)
        {
            instructions.Add(CilOpCodes.Ldstr, Diagnostic("Warning: " + warning));
            instructions.Add(CilOpCodes.Call, writeLine);
        }

        // Blocul de mai sus se adauga DUPA ultimul ret al corpului, deci ultima instructiune a metodei
        // devine un call, iar sirul de IL cade peste sfarsitul metodei. Nu este o chestiune de stil:
        // un corp care nu se inchide cu un terminator nu este IL valid, iar runtime-ul refuza intreaga
        // metoda cu InvalidProgramException inainte sa execute ceva. Din 12.003 corpuri refuzate de
        // recensamant, 8.999 au ultima instructiune ne-terminator; din 29.742 pe care runtime-ul le-a
        // acceptat, niciunul. Separarea este completa, si asta este singura cauza care o explica.
        //
        // Terminatorul este `ldnull; throw` si nu `ret` fiindca nu depinde de semnatura: un ret ar cere
        // o valoare de tipul de retur pe stiva, pe cand perechea asta este valida pentru orice metoda.
        // Blocul ramane inaccesibil - nimic nu sare in el, vine dupa ret - deci nu se executa niciodata
        // si nu minte despre comportament; doar inchide sirul ca sa poata fi verificat.
        if (TerminateDiagnosticBlock && instructions.Count > instructionsBeforeWarnings)
        {
            instructions.Add(CilOpCodes.Ldnull);
            instructions.Add(CilOpCodes.Throw);

            // SetMaxStack a rulat inainte de blocul asta, si blocul cere adancime 1 (ldstr si ldnull
            // impinge cate o valoare). Un corp care este doar `ret` a declarat 0, iar sub-declararea
            // costa toata metoda - acelasi motiv pentru care exista SetMaxStack.
            if (body.MaxStack < 1)
                body.MaxStack = 1;
        }
        else if (instructions.Count > 0 && instructions[^1].OpCode.Code is not (
            CilCode.Ret or CilCode.Throw or CilCode.Rethrow
            or CilCode.Br or CilCode.Br_S
            or CilCode.Leave or CilCode.Leave_S
            or CilCode.Endfinally or CilCode.Endfilter))
        {
            // ECMA-335 requires every CIL method body to end on an unconditional control-flow terminator.
            // A trailing conditional branch (e.g. dead RGCTX init check in generic methods like CinemachineExtension.GetExtraState<T>)
            // crashes ILSpy's FlattenBasicBlocks ("Basic block has to end with unconditional control flow"), wiping out the entire method body!
            if (definition.Signature?.ReturnsValue == true)
                PushDefaultOf(context.ReturnType, definition, instructions);
            instructions.Add(CilOpCodes.Ret);
            if (body.MaxStack < 1)
                body.MaxStack = 1;
        }

        Analysis.DumpDiag.MaybeDump(context, definition);
    }

    // Explicit zeroing of every local, inserted only once the body exists so it can go in the right place.
    // Everywhere but a constructor that place is the start; in a constructor the base call has to stay
    // first. The decompiler recognises `: base(...)` by the constructor call being the opening instruction,
    // and with anything ahead of it the chain is not recognised and is written as `base._ctor();` - not
    // callable C#, and 503 occurrences of it in the output.
    private static void EmitLocalInitialisation(CilMethodBody body, List<CilInstruction> initialisation)
    {
        if (initialisation.Count == 0)
            return;

        var at = 0;

        if (body.Owner.IsConstructor)
            for (var i = 0; i < body.Instructions.Count; i++)
                if (body.Instructions[i].OpCode == CilOpCodes.Call
                    && body.Instructions[i].Operand is IMethodDescriptor { Name.Value: ".ctor" })
                {
                    at = i + 1;
                    break;
                }

        body.Instructions.InsertRange(at, initialisation);
    }

    // True when the value being returned is an exception and the method's own return type is not one, which
    // means the lifter dropped a throw rather than the source really returning it. A method that genuinely
    // returns an exception - a factory, or anything returning System.Object - is left alone.
    private static bool ReturnsMisplacedException(IOperand returned, TypeAnalysisContext? returnType)
    {
        if (returned is not (LocalVariable or FieldReference) || returnType == null || IsException(returnType))
            return false;

        var returnedType = returned switch
        {
            LocalVariable local => local.Type,
            FieldReference field => field.ResultType,
            _ => null,
        };

        return returnedType != null && IsException(returnedType);
    }

    // Walks the base chain rather than matching a name: the throw helpers build ArgumentException,
    // InvalidCastException and others besides the two common ones.
    internal static bool IsException(TypeAnalysisContext type)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            if (current.FullName == "System.Exception")
                return true;

            // A cycle in a recovered base chain would otherwise hang the whole run.
            if (ReferenceEquals(current.BaseType, current))
                return false;
        }

        return false;
    }

    // The type one side of a comparison should be loaded as, read off the other side. Null when the other
    // side carries no type either, which leaves the caller to pick a default.
    private static TypeAnalysisContext? ComparisonOperandType(Instruction instruction, int otherIndex, MethodAnalysisContext context)
        => instruction.Operands[otherIndex] switch
        {
            LocalVariable { Type: { } type } => type,
            FieldReference field => field.ResultType,
            StringLiteral => context.AppContext.SystemTypes.SystemStringType,
            FloatLiteral => context.AppContext.SystemTypes.SystemSingleType,
            DoubleLiteral => context.AppContext.SystemTypes.SystemDoubleType,
            // Not a declared type but the one the loader will actually push, which is what the other side
            // has to match: an immediate in int range becomes ldc.i4, anything wider ldc.i8.
            Immediate { Value: >= int.MinValue and <= int.MaxValue } => context.AppContext.SystemTypes.SystemInt32Type,
            Immediate => context.AppContext.SystemTypes.SystemInt64Type,
            // Likewise for a type operand: LoadOperand turns it into typeof(T), so what the other side has
            // to match is a System.Type. This is the whole of the `IntPtr == Type` family - il2cpp tested
            // the Il2CppClass* it had just loaded against NULL, and where the load beside it never
            // recovered, that NULL is fabricated and lands as a native int. Pushed as a reference the test
            // reads `typeof(T) != null`, which compiles and claims exactly as little as the pointer
            // comparison it replaces. The synthetic il2cpp handles are excluded because they are not
            // emitted as typeof at all - each one IS a pointer, and PushPlaceholderZero already covers them.
            TypeAnalysisContext typeOperand when TypeOperandComparisons && !IsUnrecoverableOperand(typeOperand)
                => context.AppContext.SystemTypes.SystemTypeType,
            _ => null,
        };


    // Puts the primitive left by the arithmetic back into the wrapper the destination is declared as. Emits
    // nothing at all when the destination is not a wrapper, which is the overwhelmingly common case.
    private static void RewrapValueStruct(IOperand destination, MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals, IMethodDescriptor writeLine, CilInstructionCollection instructions)
    {
        if (!UnwrapValueStructs || destination is not LocalVariable { Type: { } destinationType } local)
            return;

        // No width is asked for: what a store puts back is the whole register, so a union is written
        // through the member that covers it rather than through one of its halves.
        if (ArithmeticValueField(destinationType, 0) is not { } field || !locals.TryGetValue(local, out var ilLocal))
            return;

        // The value has to be parked while the destination's address goes underneath it: stfld wants the
        // address first. A scratch slot per field type is enough, and it is reused across the method.
        var scratch = ScratchLocal(method, field.FieldType.ToTypeSignature());

        // What the arithmetic left on the stack is whatever width its operands ended up with, which is not
        // always the field's - inference regularly settles on int32 for a value that is really a long. IL
        // has no implicit widening, so storing one into the other is invalid and the JIT refuses the method.
        // The conversion states the width the field actually has.
        if (field.FieldType.ToTypeSignature() is CorLibTypeSignature { ElementType: var fieldElement })
            switch (fieldElement)
            {
                case AsmResolver.PE.DotNet.Metadata.Tables.ElementType.I8 or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U8:
                    instructions.Add(CilOpCodes.Conv_I8);
                    break;
                case AsmResolver.PE.DotNet.Metadata.Tables.ElementType.R4:
                    instructions.Add(CilOpCodes.Conv_R4);
                    break;
                case AsmResolver.PE.DotNet.Metadata.Tables.ElementType.R8:
                    instructions.Add(CilOpCodes.Conv_R8);
                    break;
            }

        instructions.Add(CilOpCodes.Stloc, scratch);

        // Filling one member of a union leaves the others unwritten under C#'s per-name definite assignment,
        // and the Ldloc at the end reads the local whole - see StackCoercion, where the same shape on a
        // freshly made local is the whole CS0165 family. Here the local is one InitialiseLocals already
        // zeroed, so this only matters when that pass is off; two instructions on the handful of union
        // rewrap sites is worth not depending on another switch for correctness. The member written covers
        // the struct exactly, so the zero is overwritten byte for byte and the value is unchanged.
        if (MultiFieldStruct(destinationType))
        {
            instructions.Add(CilOpCodes.Ldloca, ilLocal);
            instructions.Add(CilOpCodes.Initobj, destinationType.ToTypeSignature().ToTypeDefOrRef());
        }

        instructions.Add(CilOpCodes.Ldloca, ilLocal);
        instructions.Add(CilOpCodes.Ldloc, scratch);
        instructions.Add(CilOpCodes.Stfld, field.ToFieldDescriptor());

        // StoreToOperand runs next and expects a value to store, so hand it the wrapper it just filled in.
        instructions.Add(CilOpCodes.Ldloc, ilLocal);
    }

    // Always a fresh slot. Reusing one that merely has the right type would silently clobber a real local
    // holding a live value, which is a correctness bug traded for a handful of bytes.
    private static CilLocalVariable ScratchLocal(MethodDefinition method, TypeSignature type)
    {
        var created = new CilLocalVariable(type);
        method.CilMethodBody!.LocalVariables.Add(created);
        return created;
    }

    // Boxes a primitive result before it is stored into a local that has no type, so the store is legal and
    // the matching unbox on the way out lines up. Emits nothing when the destination is typed.
    private static void BoxIntoUntypedLocal(IOperand destination, TypeAnalysisContext? resultType, CilInstructionCollection instructions)
    {
        if (!UnwrapValueStructs || destination is not LocalVariable { Type: null } || resultType == null)
            return;

        if (resultType.ToTypeSignature() is not CorLibTypeSignature { ElementType: not AsmResolver.PE.DotNet.Metadata.Tables.ElementType.Object })
            return;

        instructions.Add(CilOpCodes.Box, resultType.ToTypeSignature().ToTypeDefOrRef());
    }

    // The primitive an arithmetic instruction leaves on the stack: the operand's own type, or the primitive
    // inside it once a wrapper has been unwrapped. The same field the operand load will read, so the width
    // the destination is typed at and the width actually pushed cannot come apart.
    private static TypeAnalysisContext? ArithmeticResultType(Instruction instruction, MethodAnalysisContext context)
    {
        for (var i = 1; i < instruction.Operands.Count; i++)
        {
            if (OperandType(instruction.Operands[i]) is not { } operandType)
                continue;

            if (ArithmeticValueField(operandType, OperationBits(instruction, i, context)) is { } wrapped)
                return wrapped.FieldType;

            if (operandType.ToTypeSignature() is CorLibTypeSignature)
                return operandType;
        }

        return null;
    }

    /// <summary>
    /// Gives a local that only inference failed to type the type its arithmetic plainly produces, so it is
    /// declared as that primitive rather than as <c>object</c>.
    ///
    /// The alternative - declaring it <c>object</c> and boxing on the way in - makes the store legal and the
    /// next read illegal: `xor` then receives a boxed reference and an int64, which is how Quantum's
    /// comparison operators ended up returning the same answer for every input. A local that holds the
    /// result of `a.RawValue - b.RawValue` is a long; saying so once removes the box, the unbox, and the
    /// mismatch between them.
    ///
    /// Runs after every analysis pass has settled, so filling in a type here cannot feed back into field
    /// resolution or call resolution and change what they decided.
    /// </summary>
    private static void TypeArithmeticDestinations(MethodAnalysisContext context)
    {
        if (!UnwrapValueStructs)
            return;

        var shiftLocals = new HashSet<LocalVariable>();
        foreach (var instruction in context.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode is OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.ShiftRightUnsigned)
            {
                foreach (var op in instruction.Operands)
                    if (op is LocalVariable lv)
                        shiftLocals.Add(lv);
            }
        }

        for (var round = 0; round < 8; round++)
        {
            var changed = false;

            foreach (var instruction in context.ControlFlowGraph!.Instructions)
            {
                if (instruction.OpCode is not (OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide
                    or OpCode.Modulo or OpCode.And or OpCode.Or or OpCode.Xor or OpCode.ShiftLeft or OpCode.ShiftRight
                    or OpCode.ShiftRightUnsigned or OpCode.Negate))
                    continue;

                if (instruction.Operands.Count < 2 || instruction.Operands[0] is not LocalVariable { Type: null } destination)
                    continue;

                var resultType = instruction.NativeFloatBits switch
                {
                    32 => context.AppContext.SystemTypes.SystemSingleType,
                    64 => context.AppContext.SystemTypes.SystemDoubleType,
                    _ => ArithmeticResultType(instruction, context),
                };

                if (resultType != null
                    && shiftLocals.Contains(destination)
                    && resultType.FullName is "System.Single" or "System.Double")
                {
                    resultType = context.AppContext.SystemTypes.SystemInt64Type;
                }

                if (resultType != null)
                {
                    destination.Type = resultType;
                    changed = true;
                }
            }

            if (!changed)
                break;
        }
    }

    // Loads a local's address rather than its value when the local is a struct, so a field store lands on
    // the local itself. Returns whether it did; a reference-typed local needs no such thing, since the
    // value on the stack already IS the object being written into.
    private static bool LoadLocalAddressIfStruct(LocalVariable local, MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals)
    {
        if (local.Type is not { IsValueType: true } || local.IsThis || !locals.TryGetValue(local, out var ilLocal))
            return false;

        // A parameter is not in the locals map; LoadLocal resolves those, and ldarga is its business.
        method.CilMethodBody!.Instructions.Add(CilOpCodes.Ldloca, ilLocal);
        return true;
    }

    // The type a loaded operand leaves on the stack, which is what decides whether it needs unwrapping.
    private static TypeAnalysisContext? OperandType(IOperand operand) => operand switch
    {
        LocalVariable local => local.Type,
        FieldReference field => field.ResultType,
        _ => null,
    };

    /// <summary>
    /// The single primitive instance field a wrapper struct stores its whole value in - Photon Quantum's
    /// <c>FP</c> is a <c>long RawValue</c>, and the game is full of these. il2cpp keeps such a struct in a
    /// register exactly as if it were the primitive, so the lifter sees `add` on two of them and emits
    /// `ldarg; ldarg; add` against the struct type. That is invalid IL: the JIT refuses the method outright,
    /// which is why 607 of the 1,285 fuzzable methods with parameters throw InvalidProgramException and every
    /// argument-taking FP method fails. Reading the field first is what the original source compiled to.
    /// </summary>
    private static FieldAnalysisContext? SingleValueField(TypeAnalysisContext? type)
    {
        if (type is not { IsValueType: true } || type.IsEnumType || type.ToTypeSignature() is CorLibTypeSignature)
            return null;

        FieldAnalysisContext? only = null;

        foreach (var field in type.Fields)
        {
            if (field.IsStatic)
                continue;

            // Two fields and there is no single value to unwrap to - a vector, a struct of structs. A union,
            // where the second field is another name for the first, is UnionValueField's.
            if (only != null)
                return null;

            only = field;
        }

        return only != null
            && (only.Attributes & FieldAttributes.FieldAccessMask) == FieldAttributes.Public
            && only.FieldType.ToTypeSignature() is CorLibTypeSignature
            ? only
            : null;
    }

    /// <summary>
    /// The member of an explicit-layout union struct that is the register itself, at the width the machine
    /// used it.
    ///
    /// <see cref="SingleValueField"/> stops at two fields because there is no single value to unwrap to. A
    /// union is the case where there is more than one name for the same value: Quantum's <c>EntityRef</c> is
    /// <c>{ int Index @0; int Version @4; ulong Raw @0 }</c>, so the eight bytes il2cpp keeps in one register
    /// are <c>Raw</c> read whole and <c>Index</c> read as its low half. Both are real fields of the type, so
    /// nothing is reinterpreted and no cast is invented - the only question is which member the original
    /// source named, and the width the opcode ran at answers it.
    ///
    /// Picking the narrowest member the operation still fits in is what keeps the two apart, and both ways of
    /// getting it wrong are silent. Taking the whole register everywhere turns <c>e.Index &lt; f._capacity</c>
    /// into a comparison that also weighs Version's bits - wrong for every entity that has ever been
    /// recycled, and it compiles. Taking the low half everywhere turns <c>Raw &gt;&gt; 32</c>, which is how
    /// Quantum reads Version out, into <c>Index &gt;&gt; 32</c>, which IL masks straight back to
    /// <c>Index</c>.
    ///
    /// A member covering the struct exactly has to exist, every instance field has to be a primitive of known
    /// width, and the layout has to be explicit - together that is what says the fields really do overlay one
    /// register rather than sit side by side. 11 of the 1,073 multi-field value types in the recovered
    /// assemblies match, EntityRef and Unity's Color32 among them; a plain two-field struct such as
    /// <c>{int A; int B}</c> has no eight-byte member at offset 0 and is left alone. Of the 11, EntityRef is
    /// the only one this game reaches an arithmetic opcode with - 144 sites across 38 files, which is the
    /// whole of the CS0019 shapes naming EntityRef against an int.
    /// </summary>
    private static FieldAnalysisContext? UnionValueField(TypeAnalysisContext? type, int registerBits)
    {
        if (!UnwrapUnionStructs || type is not { IsValueType: true } || type.IsEnumType
            || type.ToTypeSignature() is CorLibTypeSignature
            || (type.Attributes & TypeAttributes.LayoutMask) != TypeAttributes.ExplicitLayout)
            return null;

        // The struct's own size, taken from the fields rather than from a declared one: a field whose width
        // cannot be stated could be hiding anything, and then nothing can be said about what the register
        // held either.
        var extent = 0;

        foreach (var field in type.Fields)
        {
            if (field.IsStatic)
                continue;

            if (field.Offset < 0 || PrimitiveWidth(field.FieldType) is not { } width)
                return null;

            extent = Math.Max(extent, field.Offset + width);
        }

        FieldAnalysisContext? whole = null;
        FieldAnalysisContext? narrowest = null;
        var narrowestWidth = int.MaxValue;

        foreach (var field in type.Fields)
        {
            // Only an integer at offset 0: a member further in is a piece of the register rather than a view
            // of it, and a float one is not what an integer opcode was reading.
            if (field.IsStatic || field.Offset != 0 || !IsIntegerType(field.FieldType))
                continue;

            var width = PrimitiveWidth(field.FieldType)!.Value;

            // Nothing on the evaluation stack is narrower than int32, so a member below that width is not a
            // register the arithmetic could have run on: byte 0 of a union is one byte of the value, not a
            // narrower way of holding all of it. Without this floor `<< 4` would read a shift of the whole
            // register off UdpByteConverter's Byte0 and throw seven eighths of it away.
            if (width < 4)
                continue;

            if (width == extent)
                whole ??= field;

            if (width * 8 >= registerBits && width < narrowestWidth)
            {
                narrowest = field;
                narrowestWidth = width;
            }
        }

        // No member is the whole register, so this is not a union and the fields are simply adjacent.
        if (whole == null)
            return null;

        // Nothing said how wide the operation was, and then the honest answer is the register itself.
        return registerBits > 0 ? narrowest ?? whole : whole;
    }

    // The field an arithmetic opcode should read a struct through: the one value a wrapper holds, or the
    // member of a union that is the register at this width. The single-field case is tried first, so a type
    // that already unwrapped keeps unwrapping through exactly the field it always did.
    private static FieldAnalysisContext? ArithmeticValueField(TypeAnalysisContext? type, int registerBits)
        => SingleValueField(type) ?? UnionValueField(type, registerBits);

    // Whether writing one member of this struct leaves the rest unassigned as far as C# is concerned, which
    // counts names rather than bytes: a union's members overlap, and that overlap is precisely what the
    // compiler does not model. A wrapper has one field and is whole the moment that field is written.
    private static bool MultiFieldStruct(TypeAnalysisContext type)
    {
        var fields = 0;

        foreach (var field in type.Fields)
            if (!field.IsStatic && ++fields > 1)
                return true;

        return false;
    }

    // The width in bytes of a primitive, or null for anything whose layout its element type does not settle -
    // native int included, since that is the one width that is not written down.
    private static int? PrimitiveWidth(TypeAnalysisContext type)
    {
        if (type.ToTypeSignature() is not CorLibTypeSignature { ElementType: var element })
            return null;

        return element switch
        {
            AsmResolver.PE.DotNet.Metadata.Tables.ElementType.Boolean
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.I1
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U1 => 1,
            AsmResolver.PE.DotNet.Metadata.Tables.ElementType.Char
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.I2
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U2 => 2,
            AsmResolver.PE.DotNet.Metadata.Tables.ElementType.I4
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U4
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.R4 => 4,
            AsmResolver.PE.DotNet.Metadata.Tables.ElementType.I8
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U8
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.R8 => 8,
            _ => null,
        };
    }

    private static bool IsIntegerType(TypeAnalysisContext type)
        => type.ToTypeSignature() is CorLibTypeSignature
        {
            ElementType: AsmResolver.PE.DotNet.Metadata.Tables.ElementType.I1
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U1
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.I2
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U2
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.I4
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U4
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.I8
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U8
        };

    // Boolean si Char stau langa cele fara semn pentru ca si ele se largesc umpland cu zero; ce decide
    // conversia e daca bitul de sus al valorii inguste inseamna semn, nu daca tipul e un numar.
    private static bool IsUnsignedIntegerType(TypeAnalysisContext type)
        => type.ToTypeSignature() is CorLibTypeSignature
        {
            ElementType: AsmResolver.PE.DotNet.Metadata.Tables.ElementType.Boolean
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.Char
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U1
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U2
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U4
                or AsmResolver.PE.DotNet.Metadata.Tables.ElementType.U8
        };

    /// <summary>
    /// Ce tip lasa pe stiva incarcarea unui operand impreuna cu despachetarea care o urmeaza. Nu e acelasi
    /// lucru cu <see cref="OperandType"/>: un FP incarcat ca struct pleaca de acolo ca int64, pentru ca
    /// <see cref="UnwrapValueStruct"/> ii citeste RawValue-ul imediat dupa. Fara pasul asta o deplasare pe
    /// un FP ar parea ingusta si ar primi o largire in plus peste una care s-a facut deja.
    /// </summary>
    private static TypeAnalysisContext? StackTypeOfOperand(Instruction instruction, int operandIndex, MethodAnalysisContext context)
    {
        var loaded = OperandType(instruction.Operands[operandIndex]);

        return UnwrapValueStructs && ArithmeticValueField(loaded, OperationBits(instruction, operandIndex, context)) is { } field
            ? field.FieldType
            : loaded;
    }

    /// <summary>
    /// Conversia care aduce valoarea deplasata la latimea pe care masina chiar a folosit-o, sau null cand
    /// nu e nimic de reparat. Vezi <see cref="ISIL.Instruction.NativeOperandBits"/> pentru de ce latimea
    /// lipseste din ISIL si de unde vine inapoi.
    ///
    /// Numai pe directia de largire. Liftul spune 64, pe stiva sta un intreg de 32 sau mai ingust, deci
    /// deplasarea ar rula pe 32 si ar taia exact bitii pe care o deplasare la stanga ii scoate sus - ce a
    /// facut masina cu 65536 in FP::op_Implicit. Directia cealalta, masina pe 32 si stiva pe 64, exista si
    /// ea, dar acolo a taia inseamna sa arunci biti pe care altcineva i-a largit intentionat, si nu am
    /// masurat-o, deci ramane pe dinafara.
    ///
    /// Unde e deja pe 64 nu se emite nimic, deci metodele care ies corecte azi raman neatinse. Iar unde
    /// destinatia e tot un int32, largirea se intoarce printr-un conv.i4 la stocare si rezultatul e acelasi
    /// ca inainte, fiindca bitii de jos ai unei deplasari la stanga nu depind de latime - deci pasul asta nu
    /// poate strica o metoda, doar s-o lase cum era.
    ///
    /// Semnul il da tipul declarat, nu binarul, si asta e limita care ramane: masina spune prin movsxd sau
    /// mov/movzx daca a largit cu semn sau cu zero, dar exact acea instructiune e cea pe care liftul o
    /// pierde, fiindca dupa GetFullRegister ambii ei operanzi au acelasi nume si ea devine un Move de la
    /// registru la el insusi. Deci un camp int32 incarcat cu mov si deplasat pe 64 primeste aici conv.i8
    /// unde masina a umplut cu zero. Se repara abia cand extensiile inceteaza sa mai fie Move-uri.
    /// </summary>
    private static CilOpCode? ShiftWidening(Instruction instruction, TypeAnalysisContext? stackType)
    {
        if (instruction.NativeOperandBits != 64)
            return null;

        if (instruction.OpCode is not (OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.ShiftRightUnsigned))
            return null;

        if (stackType == null || !IsIntegerType(stackType) || PrimitiveWidth(stackType) is not { } width || width >= 8)
            return null;

        return IsUnsignedIntegerType(stackType) ? CilOpCodes.Conv_U8 : CilOpCodes.Conv_I8;
    }

    /// <summary>
    /// How wide the machine ran this instruction, in bits, or 0 where nothing about the site says - which
    /// <see cref="UnionValueField"/> reads as the whole register. Only a union struct ever consults this;
    /// every other operand has one width and so has no choice to make.
    /// </summary>
    private static int OperationBits(Instruction instruction, int operandIndex, MethodAnalysisContext context)
    {
        if (instruction.Operands.Count < 3)
            return 0;

        // A shift's second operand is the count rather than a value, so it says nothing about the type of the
        // first - but it is a lower bound on its width, and a tight one. IL masks a shift count to the width
        // of what it shifts, so a count of 32 taken off a 32-bit member would hand that member back
        // unchanged; only a wider member can have been what the machine shifted.
        if (instruction.OpCode is OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.ShiftRightUnsigned)
            return instruction.Operands[2] is Immediate { Value: >= 0 and < 64 } count ? (int)count.Value + 1 : 0;

        // Everywhere else the opposite operand is what the register was compared or combined with, and a
        // register only meets a value of its own width: `EntityRef < frame._capacity` is a 32-bit compare
        // against an int32 field, which is the source having written `entityRef.Index`.
        return ComparisonOperandType(instruction, operandIndex == 1 ? 2 : 1, context) is { } other
               && PrimitiveWidth(other) is { } width
            ? width * 8
            : 0;
    }

    // Reads the wrapper's value out so the arithmetic opcode gets the primitive it needs. The operand is
    // already on the stack, so this only ever appends the read.
    private static void UnwrapValueStruct(IOperand operand, TypeAnalysisContext? loadedType, int registerBits,
        CilInstructionCollection instructions)
    {
        if (!UnwrapValueStructs || operand is Immediate or FloatLiteral or DoubleLiteral)
            return;

        if (ArithmeticValueField(loadedType, registerBits) is { } field)
            instructions.Add(CilOpCodes.Ldfld, field.ToFieldDescriptor());
    }
    /// <summary>
    /// True for an operand <see cref="LoadOperand"/> cannot turn into a value at all and stands in for with
    /// a fabricated zero - a read out of an il2cpp runtime structure, or an address computation that never
    /// resolved. Whether the stand-in is marked or silent makes no difference here; what matters is that it
    /// describes nothing about the program, so the width it is pushed at is free to be chosen.
    /// </summary>
    private static bool IsUnrecoverableOperand(IOperand operand) => operand switch
    {
        // A whole-register read loads the register own local, which really is a value - so it is not a
        // placeholder, and its type must not be second-guessed.
        MemoryOperand { Index: null, Addend: 0, Scale: 0, Base: LocalVariable } => false,
        MemoryOperand => true,
        RuntimeClassTypeAnalysisContext or RgctxTableTypeAnalysisContext
            or MethodRgctxTableTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext
            or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext => true,
        _ => false,
    };

    /// <summary>
    /// The width to load one side of a comparison at, but only where that side is a fabricated zero.
    ///
    /// This is the narrow half of what <see cref="ComparisonTypes"/> did, and the difference is the whole
    /// point. Typing every operand from its opposite cost 251 strict methods because it also spoke about
    /// real values: an untyped local picked up an unbox.any int32 from <see cref="CastUntypedLocal"/>, and
    /// an AddressOf operand met the value-type branch at the top of <see cref="LoadOperand"/> and was
    /// rewritten from the address to the value, turning a pointer comparison into a value comparison.
    /// Nothing is claimed about a real operand here - the type is handed only to a value already admitted
    /// not to exist, where the width is free and native int is simply the least likely answer.
    ///
    /// Where both sides are fabricated the comparison relates nothing to nothing, and int32 is picked so
    /// the meaningless test at least compiles: IntPtr against IntPtr is 200 of the counted offending lines,
    /// and IntPtr carries no ordering operators in the corlib these assemblies are rebuilt against.
    /// </summary>
    private static TypeAnalysisContext? PlaceholderComparisonType(Instruction instruction, int index, MethodAnalysisContext context)
    {
        if (!ComparisonZeroWidth || !IsUnrecoverableOperand(instruction.Operands[index]))
            return null;

        var otherIndex = index == 1 ? 2 : 1;
        var other = instruction.Operands[otherIndex];

        // Against a literal 0, TryEmitZeroAgainstNonInt has already paired the two sides up: it pushes that
        // literal as a native int precisely because this side is one. Retyping this side would unpair them
        // and turn a comparison that compiles into one that does not.
        if (instruction.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual && other is Immediate { UnsignedValue: 0 })
            return null;

        if (IsUnrecoverableOperand(other))
            return context.AppContext.SystemTypes.SystemInt32Type;

        return ComparisonOperandType(instruction, otherIndex, context);
    }

    /// <summary>
    /// True where a comparison is an ordering between native ints, which C# cannot spell: IntPtr carries no
    /// ordering operators in the corlib these assemblies are rebuilt against, so clt on two native ints
    /// prints as IntPtr against IntPtr and does not compile - the CS0019 ordering family, 556 methods.
    ///
    /// What follows is a widening, not a retyping: the emitted comparison is signed and conv.i8
    /// sign-extends, so the int64 comparison answers the same for every input on a 32- or a 64-bit target.
    /// Nothing is asserted about the operands beyond what they already are.
    ///
    /// Both sides have to be integers for the widening to mean anything, and at least one an actual native
    /// int, or there is nothing to repair and two instructions would be spent saying so.
    /// </summary>
    private static bool IsNativeIntOrdering(Instruction instruction, TypeAnalysisContext? leftType, TypeAnalysisContext? rightType)
    {
        if (!NativeIntOrdering)
            return false;

        if (instruction.OpCode is not (OpCode.CheckGreater or OpCode.CheckLess
            or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual))
            return false;

        var left = EmittedIntegerKind(instruction.Operands[1], leftType);
        var right = EmittedIntegerKind(instruction.Operands[2], rightType);

        if (left == IntegerKind.NotInteger || right == IntegerKind.NotInteger)
            return false;

        return left == IntegerKind.Native || right == IntegerKind.Native;
    }

    private enum IntegerKind { NotInteger, Sized, Native }

    /// <summary>
    /// What <see cref="LoadOperand"/> will leave on the stack for this operand, as far as widening cares.
    /// Deliberately conservative: anything not provably an integer is left alone, because a conv.i8 over a
    /// reference or a managed pointer would be a second error rather than a fix for the first.
    /// </summary>
    private static IntegerKind EmittedIntegerKind(IOperand operand, TypeAnalysisContext? expectedType)
    {
        // A fabricated zero is whatever PushPlaceholderZero was told to make it, and a native int when it
        // was told nothing.
        if (IsUnrecoverableOperand(operand))
            return expectedType == null ? IntegerKind.Native : IntegerKindOf(expectedType);

        return operand switch
        {
            Immediate => IntegerKind.Sized,
            LocalVariable { Type: { } type } => IntegerKindOf(type),
            FieldReference field => IntegerKindOf(field.ResultType),
            _ => IntegerKind.NotInteger,
        };
    }

    private static IntegerKind IntegerKindOf(TypeAnalysisContext type) => type.FullName switch
    {
        // il2cpp metadata resolves IntPtr as an ordinary struct rather than the native int primitive, so
        // the name is the only thing that identifies it - the same reason TryEmitZeroAgainstNonInt has to
        // match on it by name.
        "System.IntPtr" or "System.UIntPtr" => IntegerKind.Native,
        "System.SByte" or "System.Byte" or "System.Int16" or "System.UInt16" or "System.Int32"
            or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Char" => IntegerKind.Sized,
        _ => IntegerKind.NotInteger,
    };

    private static void SetMaxStack(CilMethodBody body)
    {
        try
        {
            // Two separate reasons the old call was wrong, and the parameterless overload fixes both.
            // It recalculates offsets first: left stale, the walk follows branches to an address where the
            // target no longer sits, measures a path the body does not have, and can come back short -
            // everything inserted after emission, StackCoercion included, moves every offset behind it.
            // And it throws on an unbalanced stack instead of returning a depth computed from a stack it
            // already knows does not close, which is the too-small number the runtime rejects, returned
            // silently, so the fallback below never got a chance to run.
            body.MaxStack = body.ComputeMaxStack();
        }
        catch (Exception)
        {
            // One push per instruction is an upper bound no real body can exceed, since no CIL instruction
            // pushes more than one value. Eight keeps a trivial body from declaring nothing at all, and the
            // ceiling is the header field's own: MaxStack is a ushort, so a body with more than 65,535
            // instructions would otherwise wrap to a tiny number and be refused for the original reason.
            body.MaxStack = Math.Min(ushort.MaxValue, Math.Max(8, body.Instructions.Count));
        }
    }

    // Limit so we don't run into the 16mb limit (see AsmResolver issue #775)
    private static string Diagnostic(string message) 
        => message.Length <= 250 ? message : message[..250] + "…";
    
    private static Block? TryResolveJumpTargetBlock(Instruction jumpInstruction, ISILControlFlowGraph cfg)
    {
        if (jumpInstruction.Operands.Count == 0)
            return null;

        if (jumpInstruction.Operands[0] is Block targetBlock)
            return targetBlock;

        if (jumpInstruction.Operands[0] is Instruction targetInstruction)
            return cfg.FindBlockByInstruction(targetInstruction);

        return null;
    }

    private static CilInstruction? ResolveBlockEntryInstruction(Block block,
        Dictionary<Block, CilInstruction> blockEntryMap, HashSet<Block>? visited = null)
    {
        if (blockEntryMap.TryGetValue(block, out var target))
            return target;

        visited ??= [];
        if (!visited.Add(block))
            return null;

        foreach (var successor in block.Successors)
        {
            var resolved = ResolveBlockEntryInstruction(successor, blockEntryMap, visited);
            if (resolved != null)
                return resolved;
        }
        return null;
    }

    private static List<CilInstruction> GenerateInstructions(Instruction instruction, MethodAnalysisContext context,
        MethodDefinition method, Dictionary<LocalVariable, CilLocalVariable> locals, IMethodDescriptor writeLine)
    {
        var body = method.CilMethodBody!;
        var instructions = body.Instructions;
        var currentCount = instructions.Count;
        var startIndex = instructions.Count;

        var module = method.DeclaringModule!;

        switch (instruction.OpCode)
        {
            case OpCode.Invalid:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Invalid instruction: {instruction}"));
                instructions.Add(CilOpCodes.Call, writeLine);
                break;

            case OpCode.NotImplemented:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Not implemented instruction: {instruction.Operands[0]}"));
                instructions.Add(CilOpCodes.Call, writeLine);
                break;

            case OpCode.Interrupt:
            case OpCode.Nop:
                instructions.Add(CilOpCodes.Nop);
                break;

            case OpCode.RectGet:
            case OpCode.RectSet:
            {
                var array=(ArrayTypeAnalysisContext)instruction.Operands[1];
                var element=array.ElementType.ToTypeSignature();
                bool store=instruction.OpCode==OpCode.RectSet;
                var parameters=Enumerable.Repeat<TypeSignature>(module.CorLibTypeFactory.Int32,array.Rank).ToList();
                LoadOperand(instruction.Operands[2],method,locals,writeLine,array);
                for(int i=0;i<array.Rank;i++)
                {
                    LoadOperand(instruction.Operands[3+i],method,locals,writeLine,context.AppContext.SystemTypes.SystemInt32Type);
                    instructions.Add(CilOpCodes.Conv_I4);
                }
                if(store)
                {
                    parameters.Add(element);
                    LoadOperand(instruction.Operands[3+array.Rank],method,locals,writeLine,array.ElementType);
                }
                var signature=MethodSignature.CreateInstance(store?module.CorLibTypeFactory.Void:element,parameters.ToArray());
                var owner=array.ToTypeSignature().ToTypeDefOrRef();
                instructions.Add(CilOpCodes.Call,owner.CreateMemberReference(store?"Set":"Get",signature));
                if(!store) StoreToOperand(instruction.Operands[0],method,locals,writeLine);
                break;
            }

            case OpCode.Move:
                if (instruction.Operands[0] is FieldReference field) // stfld takes instance before value so LoadOperand StoreToOperand doesn't work
                {
                    // for a.b.c the store lands on the innermost field
                    var written = field.InnerPath.Length > 0 ? field.InnerPath[^1] : field.Field;

                    // Writing System.Double::m_value / System.Int32::m_value on a primitive local is just
                    // assigning directly to that local; emitting stfld produces invalid C# (CS1061).
                    if (field.InnerPath.Length == 0 && IsPrimitiveBackingField(written))
                    {
                        LoadOperand(instruction.Operands[1], method, locals, writeLine, written.FieldType);
                        StoreToOperand(field.Local, method, locals, writeLine);
                        break;
                    }

                    // Route compiler-generated backing field writes through the property setter (including same-type
                    // and static auto-properties, skipping only the property's own accessors so auto-properties stay intact).
                    if (field.InnerPath.Length == 0
                        && TryFindBackingPropertySetter(written, method) is { } setter)
                    {
                        if (!written.IsStatic)
                            LoadLocal(field.Local, method, locals);
                        LoadOperand(instruction.Operands[1], method, locals, writeLine, written.FieldType);
                        instructions.Add(written.IsStatic ? CilOpCodes.Call : CilOpCodes.Callvirt, setter.ToMethodDescriptor());
                        break;
                    }

                    if (field.Field.IsStatic)
                    {
                        if (field.InnerPath.Length > 0)
                        {
                            // Nested struct field inside a static field (e.g. `LTDescr.newVect.y = val`):
                            // must take address via `ldsflda` on the outer static field instead of loading the dummy StaticFieldStorage local!
                            instructions.Add(CilOpCodes.Ldsflda, field.Field.ToFieldDescriptor());
                            for (var nested = 0; nested < field.InnerPath.Length - 1; nested++)
                                instructions.Add(CilOpCodes.Ldflda, field.InnerPath[nested].ToFieldDescriptor());
                        }
                    }
                    else
                    {
                        // The same reasoning the InnerPath below already applies, one level up: a struct
                        // loaded by value is a copy, and stfld into a copy writes somewhere that is thrown
                        // away - and at runtime it is worse than useless, because the value on the stack is
                        // not a reference, so the store faults. FPMatrix3x3::get_Zero sets five fields on a
                        // copy and returns the untouched original; nine Quantum methods failed exactly here.
                        if (!LoadLocalAddressIfStruct(field.Local, method, locals))
                            LoadLocal(field.Local, method, locals);

                        if (field.InnerPath.Length > 0)
                        {
                            // ldflda, not ldfld: writing through a copy of the struct would be discarded
                            instructions.Add(CilOpCodes.Ldflda, field.Field.ToFieldDescriptor());

                            for (var nested = 0; nested < field.InnerPath.Length - 1; nested++)
                                instructions.Add(CilOpCodes.Ldflda, field.InnerPath[nested].ToFieldDescriptor());
                        }
                    }

                    LoadOperand(instruction.Operands[1], method, locals, writeLine, written.FieldType);
                    instructions.Add(written.IsStatic ? CilOpCodes.Stsfld : CilOpCodes.Stfld, written.ToFieldDescriptor());
                    break;
                }

                // stelem needs array and index before the value, so like stfld it can't go through LoadOperand/StoreToOperand.
                // This also lets ILSpy handle it as a proper array initializer
                if (instruction.Operands[0] is ArrayAccess { Array.Type: SzArrayTypeAnalysisContext { ElementType: { } stored } } target)
                {
                    LoadLocal(target.Array, method, locals);
                    LoadOperand(target.Index, method, locals, writeLine);
                    LoadOperand(instruction.Operands[1], method, locals, writeLine, stored);
                    instructions.Add(CilOpCodes.Stelem, stored.ToTypeSignature().ToTypeDefOrRef());
                    break;
                }

                LoadOperand(instruction.Operands[1], method, locals, writeLine, DestinationType(instruction.Operands[0]));
                StoreToOperand(instruction.Operands[0], method, locals, writeLine);
                break;

            case OpCode.NewArr:
                if (instruction.Operands is [_, SzArrayTypeAnalysisContext { ElementType: { } newArrayElement }, { } length])
                {
                    LoadOperand(length, method, locals, writeLine);
                    instructions.Add(CilOpCodes.Newarr, newArrayElement.ToTypeSignature().ToTypeDefOrRef());
                }
                else
                    instructions.Add(CilOpCodes.Ldnull);

                StoreToOperand(instruction.Operands[0], method, locals, writeLine);
                break;

            case OpCode.Newobj:
                // Try and fuse our Newobj + the follow up constructor CallVoid into one IL newobj.
                // If we can't, just fall back to an Ldnull.
                if (FindConstructorCall(context, instruction) is { Operands: [MethodAnalysisContext constructor, _, ..] } constructorCall)
                {
                    if (ConstructAsNewobj && constructor.Parameters.Count > 0
                        && instruction.Operands[1] is TypeAnalysisContext actualType
                        && constructor.DeclaringType != null && IsSameTypeName(constructor.DeclaringType, actualType)
                        && CanConstructAtCall(context, instruction, constructorCall))
                        break; // The normal .ctor call emitter constructs after the argument calculations.

                    bool useSyntheticDefaultArgs = false;
                    // When IL2CPP folds an empty/trivial derived constructor onto a base constructor (e.g. Object..ctor),
                    // restore the allocated type's matching constructor so C# gets `new PlayerData()` instead of `new object()`.
                    if (instruction.Operands is [_, TypeAnalysisContext allocatedForCtor]
                        && constructor.DeclaringType != null
                        && !IsSameTypeName(constructor.DeclaringType, allocatedForCtor))
                    {
                        if (FindMatchingConstructor(allocatedForCtor, constructor.Parameters.Count) is { } concreteCtor)
                        {
                            constructor = concreteCtor;
                        }
                        else if (constructor.Parameters.Count == 0
                                 && FindSingleDefaultableConstructor(allocatedForCtor) is { } singleCtor)
                        {
                            // E.g. compiler-generated iterator <X>d__N..ctor(int <>1__state) folded onto Object..ctor()
                            constructor = singleCtor;
                            useSyntheticDefaultArgs = true;
                        }
                    }

                    if (useSyntheticDefaultArgs)
                    {
                        for (var i = 0; i < constructor.Parameters.Count; i++)
                            PushPlaceholderZero(constructor.Parameters[i].ParameterType, method, instructions);
                    }
                    else
                    {
                        // Operands run [ctor, newObject, arguments..., methodInfo], so take only as many as
                        // the constructor declares (i.e. drop methodInfo)
                        var constructorArgs = constructorCall.Operands.Skip(ConstructorReceiverIndex(constructorCall) + 1).Take(constructor.Parameters.Count).ToList();
                        for (var i = 0; i < constructorArgs.Count; i++)
                            LoadOperand(constructorArgs[i], method, locals, writeLine, constructor.Parameters[i].ParameterType);
                    }

                    instructions.Add(CilOpCodes.Newobj, constructor.ToMethodDescriptor());
                    StoreToOperand(instruction.Operands[0], method, locals, writeLine);

                    constructorCall.OpCode = OpCode.Nop;
                    constructorCall.SetOperands();
                }
                else if (instruction.Operands is [_, TypeAnalysisContext allocatedType])
                {
                    if (FindMatchingConstructor(allocatedType, 0) is { } parameterlessCtor)
                    {
                        // Nothing to fuse with, so the allocation was self-contained. The type is still right, so construct it bare.
                        instructions.Add(CilOpCodes.Newobj, parameterlessCtor.ToMethodDescriptor());
                        StoreToOperand(instruction.Operands[0], method, locals, writeLine);
                    }
                    else if (FindSingleDefaultableConstructor(allocatedType) is { } singleCtor)
                    {
                        for (var i = 0; i < singleCtor.Parameters.Count; i++)
                            PushPlaceholderZero(singleCtor.Parameters[i].ParameterType, method, instructions);
                        instructions.Add(CilOpCodes.Newobj, singleCtor.ToMethodDescriptor());
                        StoreToOperand(instruction.Operands[0], method, locals, writeLine);
                    }
                    else
                    {
                        instructions.Add(CilOpCodes.Ldnull);
                        StoreToOperand(instruction.Operands[0], method, locals, writeLine);
                    }
                }
                else
                {
                    instructions.Add(CilOpCodes.Ldnull);
                    StoreToOperand(instruction.Operands[0], method, locals, writeLine);
                }
                break;

            case OpCode.Box:
                if (instruction.Operands is [_, TypeAnalysisContext boxedType, var boxedValue])
                {
                    // il2cpp_value_box takes the value by address, but IL boxes it by value
                    LoadOperand(boxedValue is AddressOf { Target: LocalVariable byRef } ? byRef : boxedValue, method, locals, writeLine, boxedType);
                    instructions.Add(CilOpCodes.Box, boxedType.ToTypeSignature().ToTypeDefOrRef());
                }
                else
                    instructions.Add(CilOpCodes.Ldnull);

                StoreToOperand(instruction.Operands[0], method, locals, writeLine);
                break;

            case OpCode.IsInstance:
                if (instruction.Operands is [_, TypeAnalysisContext isInstType, var isInstObj])
                {
                    LoadOperand(isInstObj, method, locals, writeLine);
                    instructions.Add(CilOpCodes.Isinst, isInstType.ToTypeSignature().ToTypeDefOrRef());
                }
                else
                    instructions.Add(CilOpCodes.Ldnull);

                StoreToOperand(instruction.Operands[0], method, locals, writeLine);
                break;

            case OpCode.Pack:
                EmitPack(instruction, method, locals, writeLine);
                break;

            case OpCode.Throw:
                if (instruction.Operands is [TypeAnalysisContext exceptionType]
                    && exceptionType.Methods.FirstOrDefault(m => m.Name == ".ctor" && m.Parameters.Count == 0) is { } exceptionCtor)
                    instructions.Add(CilOpCodes.Newobj, exceptionCtor.ToMethodDescriptor());
                else if (instruction.Operands is [LocalVariable or FieldReference])
                    LoadOperand(instruction.Operands[0], method, locals, writeLine); // an already-constructed exception
                else
                    instructions.Add(CilOpCodes.Ldnull);

                instructions.Add(CilOpCodes.Throw);
                break;

            case OpCode.Phi:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Phi opcodes should not exist at this point in decompilation ({instruction})"));
                instructions.Add(CilOpCodes.Call, writeLine);
                break;

            case OpCode.Call:
            case OpCode.CallVoid:
                if (instruction.Operands[0] is not MethodAnalysisContext targetMethod)
                {
                    if (instruction.Operands[0] is Immediate targetAddress)
                    {
                        Analysis.MarkerDiag.RecordMnf(targetAddress.UnsignedValue, context.AppContext, instruction.OpCode == OpCode.CallVoid);
                        instructions.Add(CilOpCodes.Ldstr, $"Method not found @{targetAddress.UnsignedValue:X}");
                    }
                    else // Probably key function. Just the target, the full operand dump is huge and blows the 16MB #US heap limit
                        instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Unknown call target operand: {instruction.Operands[0]}"));

                    instructions.Add(CilOpCodes.Call, writeLine);
                    break;
                }

                var importedMethod = targetMethod.ToMethodDescriptor();

                // A .ctor that reaches us as a plain call is a construction that never got fused with an
                // allocation: il2cpp creates delegates (and a handful of other runtime types) with no ISIL
                // Newobj at all, so FindConstructorCall has nothing to pair the call with. Emitted as a
                // call it decompiles to `x._ctor(...)` - `.ctor` is not a nameable C# member - which is the
                // largest remaining compile-error cause, 2,880 methods. newobj says what actually happened.
                if (targetMethod is { Name: ".ctor" } && ConstructAsNewobj && !IsChainedConstructorCall(context, instruction))
                {
                    var receiverOperand = ConstructorReceiverIndex(instruction);
                    var constructorArgIndex = receiverOperand + 1;
                    var suppliedArgs = instruction.Operands.Count - constructorArgIndex;

                    for (var i = 0; i < targetMethod.Parameters.Count; i++)
                    {
                        var parameterType = targetMethod.Parameters[i].ParameterType;

                        if (i < suppliedArgs)
                            LoadOperand(instruction.Operands[constructorArgIndex + i], method, locals, writeLine, parameterType);
                        else
                            PushDefaultOf(parameterType, method, instructions);
                    }

                    instructions.Add(CilOpCodes.Newobj, importedMethod);

                    // The receiver is the local il2cpp allocated into, so it is where the new object goes.
                    if (instruction.Operands.Count > receiverOperand)
                        StoreToOperand(instruction.Operands[receiverOperand], method, locals, writeLine);
                    else
                        instructions.Add(CilOpCodes.Pop);

                    break;
                }

                var thisParamIndex = instruction.OpCode == OpCode.Call ? 2 : 1;

                if (!targetMethod.IsStatic) // Load 'this' param
                {
                    if ((instruction.Operands.Count - 1) >= thisParamIndex)
                    {
                        var thisOp = instruction.Operands[thisParamIndex];
                        var thisExpectedType = targetMethod.DeclaringType is { IsValueType: true } vtDecl
                            && (thisOp is AddressOf || (thisOp is LocalVariable thisLv && thisLv.Type?.FullName == vtDecl.FullName))
                            ? new ByRefTypeAnalysisContext(vtDecl)
                            : targetMethod.DeclaringType;
                        LoadOperand(thisOp, method, locals, writeLine, thisExpectedType);
                    }
                    else
                    {
                        instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Non static method called without 'this' param ({instruction})"));
                        instructions.Add(CilOpCodes.Call, writeLine);
                        instructions.Add(CilOpCodes.Ldnull);
                    }
                }

                // Load normal params
                var callParamIndex = instruction.OpCode == OpCode.Call ? (targetMethod.IsStatic ? 2 : 3) : (targetMethod.IsStatic ? 1 : 2);
                // A call whose target was only identified after lifting still carries the operands the
                // unknown-callee convention gave it, which may be fewer than the method actually takes.
                // The stack still has to match the signature, so anything missing gets a placeholder.
                var availableArgs = instruction.Operands.Count - callParamIndex;
                for (var i = 0; i < targetMethod.Parameters.Count; i++)
                {
                    var parameterType = targetMethod.Parameters[i].ParameterType;

                    if (i < availableArgs)
                        LoadOperand(instruction.Operands[callParamIndex + i], method, locals, writeLine, parameterType);
                    else
                        PushDefaultOf(parameterType, method, instructions);
                }

                instructions.Add(CilOpCodes.Call, importedMethod);

                // the lifter's guess at whether the callee returns anything can disagree with the
                // signature we later resolved, so go by the signature and balance the stack
                if (!targetMethod.IsVoid)
                {
                    if (instruction.OpCode == OpCode.Call)
                        StoreToOperand(instruction.Operands[1], method, locals, writeLine);
                    else
                        instructions.Add(CilOpCodes.Pop);
                }

                break;

            case OpCode.IndirectCall:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Indirect call: {instruction.Operands[0]} (should have been resolved before IL gen)"));
                instructions.Add(CilOpCodes.Call, writeLine);
                break;

            case OpCode.Return:
                // Returning an exception from a method that does not return one is not what the original
                // did - it threw. il2cpp emits its null and bounds checks as a branch that builds the
                // exception and hands it to a throw helper, and where the lifter loses the helper call the
                // tail looks like an ordinary return of the value that was just constructed. Restoring the
                // throw is both what the source said and the only form that compiles: 968 methods return a
                // NullReferenceException and 77 an IndexOutOfRangeException, all CS0029.
                if (!context.IsVoid && instruction.Operands.Count == 1
                    && ReturnsMisplacedException(instruction.Operands[0], context.ReturnType))
                {
                    LoadOperand(instruction.Operands[0], method, locals, writeLine);
                    instructions.Add(CilOpCodes.Throw);
                    break;
                }

                if (!context.IsVoid)
                {
                    if (instruction.Operands.Count == 1)
                        LoadOperand(instruction.Operands[0], method, locals, writeLine, context.ReturnType);
                    else
                        instructions.Add(CilOpCodes.Ldnull); // ret still pops a value even if we lost track of it
                }
                instructions.Add(CilOpCodes.Ret);
                break;

            case OpCode.Jump:
                instructions.Add(CilOpCodes.Br, new CilInstructionLabel());
                break;

            case OpCode.ConditionalJump:
                LoadOperand(instruction.Operands[1], method, locals, writeLine);
                instructions.Add(CilOpCodes.Brtrue, new CilInstructionLabel());
                break;

            case OpCode.IndirectJump:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Indirect jump: {instruction.Operands[0]} (should have been resolved before IL gen)"));
                instructions.Add(CilOpCodes.Call, writeLine);
                break;

            case OpCode.ShiftStack:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Stack shift: {instruction} (stack analysis should have removed these)"));
                instructions.Add(CilOpCodes.Call, writeLine);
                break;

            case OpCode.CheckEqual:
            case OpCode.CheckGreater:
            case OpCode.CheckLess:
            case OpCode.CheckNotEqual:
            case OpCode.CheckGreaterOrEqual:
            case OpCode.CheckLessOrEqual:

            case OpCode.Add:
            case OpCode.Subtract:
            case OpCode.Multiply:
            case OpCode.Divide:
            case OpCode.Modulo:

            case OpCode.ShiftLeft:
            case OpCode.ShiftRight:
            case OpCode.ShiftRightUnsigned:

            case OpCode.And:
            case OpCode.Or:
            case OpCode.Xor:
                if (instruction.OpCode == OpCode.Multiply && instruction.SignedWideningMultiply is { } signedProduct)
                {
                    for (var input = 1; input <= 2; input++)
                    {
                        LoadOperand(instruction.Operands[input], method, locals, writeLine, context.AppContext.SystemTypes.SystemInt32Type);
                        instructions.Add(signedProduct ? CilOpCodes.Conv_I4 : CilOpCodes.Conv_U4);
                        instructions.Add(signedProduct ? CilOpCodes.Conv_I8 : CilOpCodes.Conv_U8);
                    }
                    instructions.Add(CilOpCodes.Mul);
                    StoreToOperand(instruction.Operands[0], method, locals, writeLine);
                    break;
                }
                // klass pointer read => GetType
                if (instruction.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual
                    && TryEmitExactTypeComparison(instruction, method, locals, writeLine))
                    break;

                var isBitwise = instruction.OpCode is OpCode.And or OpCode.Or or OpCode.Xor
                    or OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.ShiftRightUnsigned;

                // IEEE-754 sign-bit flip `float ^ 0x80000000` or `double ^ 0x8000000000000000` -> `-x` (`neg`).
                if (instruction.OpCode == OpCode.Xor && TryEmitFloatSignBitNegate(instruction, context, method, locals, writeLine))
                    break;

                // Float arithmetic on a promoted integer operand needs an explicit conversion, so both
                // operands are coerced to the (float) result type. Never coerce bitwise ops to float.
                var floatConversion = isBitwise ? null : FloatArithmeticConversion(instruction);

                // What the result is typed as is what the operands have to be, and telling the operand
                // loader so is what lets an unrecovered value be pushed at the right width and an untyped
                // local be cast instead of staying `object`. Only for arithmetic: a comparison's result is
                // bool, which says nothing at all about the two things being compared.
                var isComparison = instruction.OpCode is >= OpCode.CheckEqual and <= OpCode.CheckLessOrEqual;

                var leftType = !isComparison
                    ? DestinationType(instruction.Operands[0])
                    : ComparisonTypes
                        ? ComparisonOperandType(instruction, 2, context) ?? context.AppContext.SystemTypes.SystemInt32Type
                        // Only the side that could not be recovered is spoken for; see
                        // PlaceholderComparisonType for why the wider version of this was harmful.
                        : PlaceholderComparisonType(instruction, 1, context);
                if (isBitwise && leftType?.FullName is "System.Single" or "System.Double")
                    leftType = leftType.FullName == "System.Double"
                        ? context.AppContext.SystemTypes.SystemInt64Type
                        : context.AppContext.SystemTypes.SystemInt32Type;
                var operandType = leftType;

                var rightType = instruction.OpCode switch
                {
                    // A shift's second operand is the count, always an int32, never the result type.
                    OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.ShiftRightUnsigned => null,
                    _ when isComparison => ComparisonTypes
                        ? ComparisonOperandType(instruction, 1, context) ?? leftType
                        : PlaceholderComparisonType(instruction, 2, context),
                    _ => operandType,
                };

                // Hoisted above the loads because the widening has to know what both sides will be before
                // either of them is emitted. It never collides with TryEmitZeroAgainstNonInt below, which
                // emits one side by itself: that only ever fires on == and !=, and this only on orderings.
                var wideningConversion = IsNativeIntOrdering(instruction, leftType, rightType) ? CilOpCodes.Conv_I8 : (CilOpCode?)null;

                bool unsignedOrder = isComparison && instruction.UnsignedComparisonBits != 0;
                if (unsignedOrder)
                {
                    floatConversion = null;
                    wideningConversion = instruction.UnsignedComparisonBits == 32 ? CilOpCodes.Conv_U4 : CilOpCodes.Conv_U8;
                }
                if (!TryEmitZeroAgainstNonInt(instruction, 1, instructions))
                {
                    LoadOperand(instruction.Operands[1], method, locals, writeLine, leftType);
                    UnwrapValueStruct(instruction.Operands[1], OperandType(instruction.Operands[1]),
                        OperationBits(instruction, 1, context), instructions);
                    if (isBitwise && OperandType(instruction.Operands[1])?.FullName is "System.Single" or "System.Double")
                        instructions.Add(OperandType(instruction.Operands[1])?.FullName == "System.Double" ? CilOpCodes.Conv_I8 : CilOpCodes.Conv_I4);
                    if (floatConversion is { } conv1)
                        instructions.Add(conv1);
                    if (wideningConversion is { } widen1)
                        instructions.Add(widen1);

                    // Doar operandul 1, niciodata contorul: la o deplasare operandul 2 e numarul de biti, iar
                    // CIL cere acolo int32 sau nativ, deci un conv pe el ar face instructiunea invalida.
                    if (ShiftWidening(instruction, StackTypeOfOperand(instruction, 1, context)) is { } widenShift)
                        instructions.Add(widenShift);
                }

                if (!TryEmitZeroAgainstNonInt(instruction, 2, instructions))
                {
                    LoadOperand(instruction.Operands[2], method, locals, writeLine, rightType);
                    UnwrapValueStruct(instruction.Operands[2], OperandType(instruction.Operands[2]),
                        OperationBits(instruction, 2, context), instructions);
                    if (isBitwise && OperandType(instruction.Operands[2])?.FullName is "System.Single" or "System.Double")
                        instructions.Add(OperandType(instruction.Operands[2])?.FullName == "System.Double" ? CilOpCodes.Conv_I8 : CilOpCodes.Conv_I4);
                    if (floatConversion is { } conv2)
                        instructions.Add(conv2);
                    if (wideningConversion is { } widen2)
                        instructions.Add(widen2);
                }

                switch (instruction.OpCode)
                {
                    case OpCode.CheckEqual: instructions.Add(CilOpCodes.Ceq); break;
                    case OpCode.CheckGreater: instructions.Add(unsignedOrder ? CilOpCodes.Cgt_Un : CilOpCodes.Cgt); break;
                    case OpCode.CheckLess: instructions.Add(unsignedOrder ? CilOpCodes.Clt_Un : CilOpCodes.Clt); break;

                    // a != b  ==  (a == b) == 0
                    case OpCode.CheckNotEqual:
                        instructions.Add(CilOpCodes.Ceq);
                        instructions.Add(CilOpCodes.Ldc_I4_0);
                        instructions.Add(CilOpCodes.Ceq);
                        break;
                    // a >= b  ==  !(a < b)
                    case OpCode.CheckGreaterOrEqual:
                        instructions.Add(unsignedOrder ? CilOpCodes.Clt_Un : CilOpCodes.Clt);
                        instructions.Add(CilOpCodes.Ldc_I4_0);
                        instructions.Add(CilOpCodes.Ceq);
                        break;
                    // a <= b  ==  !(a > b)
                    case OpCode.CheckLessOrEqual:
                        instructions.Add(unsignedOrder ? CilOpCodes.Cgt_Un : CilOpCodes.Cgt);
                        instructions.Add(CilOpCodes.Ldc_I4_0);
                        instructions.Add(CilOpCodes.Ceq);
                        break;

                    case OpCode.Add: instructions.Add(CilOpCodes.Add); break;
                    case OpCode.Subtract: instructions.Add(CilOpCodes.Sub); break;
                    case OpCode.Multiply: instructions.Add(CilOpCodes.Mul); break;
                    case OpCode.Divide: instructions.Add(CilOpCodes.Div); break;
                    case OpCode.Modulo: instructions.Add(CilOpCodes.Rem); break;

                    case OpCode.ShiftLeft: instructions.Add(CilOpCodes.Shl); break;
                    case OpCode.ShiftRight: instructions.Add(CilOpCodes.Shr); break;

                    // The lifter kept x86's `shr` apart from its `sar`, so the zero fill the hardware
                    // actually performed survives to here instead of being replaced by a sign extension
                    // the original code never asked for.
                    case OpCode.ShiftRightUnsigned: instructions.Add(CilOpCodes.Shr_Un); break;

                    case OpCode.And: instructions.Add(CilOpCodes.And); break;
                    case OpCode.Or: instructions.Add(CilOpCodes.Or); break;
                    case OpCode.Xor: instructions.Add(CilOpCodes.Xor); break;
                }

                // The operands were unwrapped to their primitive, so the result is a primitive too, and the
                // destination is not. Rewrapping keeps both halves consistent; without it the store is the
                // invalid IL the unwrap was there to remove.
                if (!isComparison)
                    RewrapValueStruct(instruction.Operands[0], method, locals, writeLine, instructions);

                // A local the inference never typed is declared `object`, and a primitive cannot be stored
                // into one unboxed - that is invalid IL, so the JIT refuses the whole method. It is the
                // reason arithmetic-carrying methods are unrunnable even when they compile: FPVector2::Dot
                // multiplies two longs and stores the result into an `object` slot. Boxing is also what the
                // reads further down already assume, since CastUntypedLocal unboxes them again.
                BoxIntoUntypedLocal(instruction.Operands[0], ArithmeticResultType(instruction, context), instructions);

                StoreToOperand(instruction.Operands[0], method, locals, writeLine);
                break;

            case OpCode.FloatTruncate or OpCode.FloatFloor or OpCode.FloatCeiling or OpCode.FloatFraction or OpCode.FloatSquareRoot:
            {
                var factory = module.CorLibTypeFactory;
                var systemMath = factory.CorLibScope.CreateTypeReference("System", "Math");
                LoadOperand(instruction.Operands[1], method, locals, writeLine);
                instructions.Add(CilOpCodes.Conv_R8);
                if (instruction.OpCode == OpCode.FloatFraction)
                {
                    // modf preserves the sign of a zero fraction and returns signed zero for infinity.
                    var value = new CilLocalVariable(factory.Double);
                    body.LocalVariables.Add(value);
                    var ordinary = new CilInstruction(CilOpCodes.Ldloc, value);
                    var endFraction = new CilInstruction(CilOpCodes.Nop);
                    instructions.Add(CilOpCodes.Dup);
                    instructions.Add(CilOpCodes.Stloc, value);
                    instructions.Add(CilOpCodes.Call, systemMath.CreateMemberReference("Abs", MethodSignature.CreateStatic(factory.Double, [factory.Double])));
                    instructions.Add(CilOpCodes.Ldc_R8, double.PositiveInfinity);
                    instructions.Add(CilOpCodes.Bne_Un, new CilInstructionLabel(ordinary));
                    instructions.Add(CilOpCodes.Ldc_R8, 1.0);
                    instructions.Add(CilOpCodes.Ldloc, value);
                    instructions.Add(CilOpCodes.Div);
                    instructions.Add(CilOpCodes.Br, new CilInstructionLabel(endFraction));
                    instructions.Add(ordinary);
                    instructions.Add(CilOpCodes.Ldc_R8, 1.0);
                    instructions.Add(CilOpCodes.Rem);
                    instructions.Add(endFraction);
                }
                else
                {
                    string operation = instruction.OpCode switch { OpCode.FloatFloor => "Floor", OpCode.FloatCeiling => "Ceiling", OpCode.FloatSquareRoot => "Sqrt", _ => "Truncate" };
                    instructions.Add(CilOpCodes.Call, systemMath.CreateMemberReference(operation, MethodSignature.CreateStatic(factory.Double, [factory.Double])));
                }
                if (instruction.NativeFloatBits == 32) instructions.Add(CilOpCodes.Conv_R4);
                StoreToOperand(instruction.Operands[0], method, locals, writeLine);
                break;
            }
            case OpCode.ArmFloatToSigned:
            {
                // FCVTZS saturates both ends and maps NaN to zero.
                bool wide = instruction.NativeOperandBits == 64;
                var convert = new CilInstruction(wide ? CilOpCodes.Conv_I8 : CilOpCodes.Conv_I4);
                var ordered = new CilInstruction(CilOpCodes.Dup);
                var belowUpper = new CilInstruction(CilOpCodes.Dup);
                var endConversion = new CilInstruction(CilOpCodes.Nop);
                double bound = wide ? 9223372036854775808.0 : 2147483648.0;
                LoadOperand(instruction.Operands[1], method, locals, writeLine);
                instructions.Add(CilOpCodes.Conv_R8);
                instructions.Add(CilOpCodes.Dup);
                instructions.Add(CilOpCodes.Dup);
                instructions.Add(CilOpCodes.Beq, new CilInstructionLabel(ordered));
                instructions.Add(CilOpCodes.Pop);
                instructions.Add(CilOpCodes.Ldc_I4_0);
                if (wide) instructions.Add(CilOpCodes.Conv_I8);
                instructions.Add(CilOpCodes.Br, new CilInstructionLabel(endConversion));
                instructions.Add(ordered);
                instructions.Add(CilOpCodes.Ldc_R8, bound);
                instructions.Add(CilOpCodes.Blt, new CilInstructionLabel(belowUpper));
                instructions.Add(CilOpCodes.Pop);
                if (wide) instructions.Add(CilOpCodes.Ldc_I8, long.MaxValue);
                else instructions.Add(CilOpCodes.Ldc_I4, int.MaxValue);
                instructions.Add(CilOpCodes.Br, new CilInstructionLabel(endConversion));
                instructions.Add(belowUpper);
                instructions.Add(CilOpCodes.Ldc_R8, -bound);
                instructions.Add(CilOpCodes.Bgt, new CilInstructionLabel(convert));
                instructions.Add(CilOpCodes.Pop);
                if (wide) instructions.Add(CilOpCodes.Ldc_I8, long.MinValue);
                else instructions.Add(CilOpCodes.Ldc_I4, int.MinValue);
                instructions.Add(CilOpCodes.Br, new CilInstructionLabel(endConversion));
                instructions.Add(convert);
                instructions.Add(endConversion);
                StoreToOperand(instruction.Operands[0], method, locals, writeLine);
                break;
            }
            case OpCode.ArmUnsignedDivide:
                var quotientType = instruction.NativeOperandBits == 64
                    ? context.AppContext.SystemTypes.SystemUInt64Type : context.AppContext.SystemTypes.SystemUInt32Type;
                var widthConversion = instruction.NativeOperandBits == 64 ? CilOpCodes.Conv_U8 : CilOpCodes.Conv_U4;
                LoadOperand(instruction.Operands[1], method, locals, writeLine, quotientType);
                instructions.Add(widthConversion);
                LoadOperand(instruction.Operands[2], method, locals, writeLine, quotientType);
                instructions.Add(widthConversion);
                // ARM returns zero for division by zero. CIL div.un throws.
                var divide = new CilInstruction(CilOpCodes.Div_Un);
                var done = new CilInstruction(CilOpCodes.Nop);
                instructions.Add(CilOpCodes.Dup);
                instructions.Add(CilOpCodes.Brtrue, new CilInstructionLabel(divide));
                instructions.Add(CilOpCodes.Pop);
                instructions.Add(CilOpCodes.Pop);
                instructions.Add(CilOpCodes.Ldc_I4_0);
                instructions.Add(widthConversion);
                instructions.Add(CilOpCodes.Br, new CilInstructionLabel(done));
                instructions.Add(divide);
                instructions.Add(done);
                BoxIntoUntypedLocal(instruction.Operands[0], quotientType, instructions);
                StoreToOperand(instruction.Operands[0], method, locals, writeLine);
                break;

            case OpCode.Not:
            case OpCode.Negate:
                LoadOperand(instruction.Operands[1], method, locals, writeLine);

                if (instruction.OpCode == OpCode.Negate)
                    instructions.Add(CilOpCodes.Neg);
                else if (IsBoolean(instruction.Operands[1], context) || IsBoolean(instruction.Operands[0], context))
                {
                    instructions.Add(CilOpCodes.Ldc_I4_0);
                    instructions.Add(CilOpCodes.Ceq);
                }
                else
                {
                    var notSrcType = OperandType(instruction.Operands[1]);
                    if (notSrcType is ByRefTypeAnalysisContext brNot)
                        notSrcType = brNot.ElementType;
                    if (notSrcType?.FullName is "System.Single" or "System.Double")
                        instructions.Add(notSrcType.FullName == "System.Double" ? CilOpCodes.Conv_I8 : CilOpCodes.Conv_I4);
                    instructions.Add(CilOpCodes.Not);
                }

                StoreToOperand(instruction.Operands[0], method, locals, writeLine);
                break;

            default:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Unknown instruction: {instruction}"));
                instructions.Add(CilOpCodes.Call, writeLine);
                break;
        }

        // Everything above emits the load one site asks for and the store another asks for, with no notion
        // of what is on the stack in between, so the two regularly disagree about type. This is where the
        // pair is reconciled, on the group that was just emitted rather than on the body: that group starts
        // and ends with an empty stack by construction, which is what makes the walk exact.
        Analysis.StackCoercion.Reconcile(body, startIndex);

        return instructions.ToList().GetRange(startIndex, instructions.Count - startIndex); // Return added IL
    }

    /// <summary>
    /// Recovers IEEE-754 sign-bit flip <c>x ^ 0x80000000</c> (32-bit float) or <c>x ^ 0x8000000000000000</c>
    /// (64-bit double) back into exact CIL <c>neg</c> (<c>-x</c>) instead of emitting illegal bitwise <c>xor</c> on floats.
    /// </summary>
    private static bool TryEmitFloatSignBitNegate(
        Instruction instruction,
        MethodAnalysisContext context,
        MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals,
        IMethodDescriptor writeLine)
    {
        if (instruction.Operands.Count < 3)
            return false;

        static bool IsFloatSignMask(IOperand op, bool isDouble) =>
            op is Immediate imm && (isDouble ? imm.UnsignedValue == 0x8000000000000000UL : (imm.UnsignedValue == 0x80000000UL || imm.Value == int.MinValue));

        var op1 = instruction.Operands[1];
        var op2 = instruction.Operands[2];
        var t1 = OperandType(op1)?.FullName;
        var t2 = OperandType(op2)?.FullName;
        var destType = DestinationType(instruction.Operands[0])?.FullName;

        IOperand? floatOperand = null;
        if (t1 is "System.Single" or "System.Double" && IsFloatSignMask(op2, t1 == "System.Double"))
            floatOperand = op1;
        else if (t2 is "System.Single" or "System.Double" && IsFloatSignMask(op1, t2 == "System.Double"))
            floatOperand = op2;
        else if (destType is "System.Single" or "System.Double" && IsFloatSignMask(op2, destType == "System.Double"))
            floatOperand = op1;
        else if (destType is "System.Single" or "System.Double" && IsFloatSignMask(op1, destType == "System.Double"))
            floatOperand = op2;

        if (floatOperand == null)
            return false;

        var instructions = method.CilMethodBody!.Instructions;
        LoadOperand(floatOperand, method, locals, writeLine);
        instructions.Add(CilOpCodes.Neg);
        StoreToOperand(instruction.Operands[0], method, locals, writeLine);
        return true;
    }
    

    // A local the inference never typed is declared `object`, so every use of it as anything else - a
    // receiver, an arithmetic operand, an argument - fails to compile even though the site using it knows
    // exactly what the type has to be. The cast just states what the caller already established, and it is
    // what turns `obj.get_position_Injected(...)` (CS1061 on object) into
    // `((Transform)obj).get_position_Injected(...)`.
    //
    // unbox.any rather than castclass: it is correct for reference types, value types and generic
    // parameters alike, and decompiles to the same `(T)x` in every case. A byref or pointer target is
    // skipped - neither is castable, and a managed pointer is not what an untyped local is standing in for.
    private static void CastUntypedLocal(LocalVariable local, TypeAnalysisContext? expectedType, CilInstructionCollection instructions)
    {
        if (!CastUntypedLocals || local.Type != null || expectedType == null)
            return;

        if (expectedType is ByRefTypeAnalysisContext || expectedType.FullName is "System.Object" or "System.Void")
            return;

        // A context with no AsmResolver type behind it cannot be named in IL at all, and ToTypeSignature
        // throws rather than returning null. The cast is an improvement, never a requirement - the local
        // still loads correctly without it - so a type we cannot name is a reason to skip it, not to fail
        // the whole method.
        if (expectedType.GetExtraData<TypeDefinition>("AsmResolverType") == null && expectedType is not ReferencedTypeAnalysisContext)
            return;

        instructions.Add(CilOpCodes.Unbox_Any, expectedType.ToTypeSignature().ToTypeDefOrRef());
    }

    /// <summary>
    /// Puts back the cast il2cpp inlined. A C# <c>(Foo)x</c> leaves no castclass in the binary: the check
    /// becomes a class-pointer compare and the cast itself becomes a plain move of the object, so the value
    /// reaching the destination still carries the type it had before the cast - <c>System.Delegate</c> for
    /// everything Delegate.Combine produced, the object's own type for the rest. The destination is declared
    /// as the cast's target, so the store is a mismatch: <c>this.DeeplinkOpened = delegate4;</c> against an
    /// Action field, 292 sites for plain Action and about 450 counting the generic Action&lt;T&gt;s.
    ///
    /// castclass is the instruction that was lost, and it re-checks exactly what the excised guard checked,
    /// so this restores the program rather than papering over the mismatch: on the path the guard admits,
    /// the value really is a Foo and the cast costs nothing at runtime.
    ///
    /// Only where a cast could have been written. A conversion between two unrelated types is not a lost
    /// cast but a typing mistake further up, and C# rejects it outright (CS0030), so a sibling mismatch is
    /// left visible instead of being traded for a different error.
    /// </summary>
    private static void CastMismatchedValue(IOperand operand, TypeAnalysisContext? expectedType, CilInstructionCollection instructions)
    {
        if (!CastMismatchedValues || expectedType == null || SourceType(operand) is not { } sourceType)
            return;

        if (!IsCastableReference(sourceType) || !IsCastableReference(expectedType))
            return;

        if (IsAssignableTo(sourceType, expectedType) || !CastExists(sourceType, expectedType))
            return;

        // The same guard CastUntypedLocal uses: a context with no AsmResolver type behind it cannot be named
        // in IL at all, and ToTypeSignature throws rather than returning null.
        if (expectedType.GetExtraData<TypeDefinition>("AsmResolverType") == null && expectedType is not ReferencedTypeAnalysisContext)
            return;

        instructions.Add(CilOpCodes.Castclass, expectedType.ToTypeSignature().ToTypeDefOrRef());
    }

    /// <summary>
    /// The static type of the value an operand loads, for the two shapes that carry one. Everything else -
    /// an address, a raw memory read, a literal - either has no type that could disagree with the use site
    /// or is already loaded as exactly what the use site asked for.
    /// </summary>
    private static TypeAnalysisContext? SourceType(IOperand operand) => operand switch
    {
        // `this` is the declaring type by definition, so it never needs converting to reach one.
        LocalVariable { IsThis: false, Type: { } type } => type,
        FieldReference field => field.ResultType,
        _ => null,
    };

    // Ordinary reference types only. A value type needs a conversion rather than a cast, an array is
    // assignable by covariance rules the hierarchy walk below cannot see, and the synthetic il2cpp contexts
    // and generic parameters are not types a castclass could name.
    private static bool IsCastableReference(TypeAnalysisContext type) =>
        !type.IsValueType
        && type is not (ByRefTypeAnalysisContext or PointerTypeAnalysisContext or SzArrayTypeAnalysisContext
            or ArrayTypeAnalysisContext or GenericParameterTypeAnalysisContext or RuntimeClassTypeAnalysisContext
            or RgctxTableTypeAnalysisContext or MethodRgctxTableTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext
            or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext);

    // Whether C# would accept an explicit cast between the two at all: a downcast, or anything involving an
    // interface or System.Object. Two unrelated classes have no conversion in either direction.
    private static bool CastExists(TypeAnalysisContext from, TypeAnalysisContext to) =>
        from.FullName == "System.Object" || from.IsInterface || to.IsInterface || IsAssignableTo(to, from);

    /// <summary>
    /// Whether a value of <paramref name="from"/> can be stored as <paramref name="to"/> with no cast.
    ///
    /// Where a link cannot be resolved the answer is "not known to be assignable", which costs a castclass
    /// that does nothing at runtime when the value does fit. The opposite default would leave the mismatch
    /// in place, and the mismatch is the error being fixed.
    /// </summary>
    private static bool IsAssignableTo(TypeAnalysisContext from, TypeAnalysisContext to)
        => to.FullName == "System.Object" || Reaches(from, to.FullName, [], 0);

    private static bool Reaches(TypeAnalysisContext type, string? target, HashSet<string> seen, int depth)
    {
        // A recovered base chain can cycle and an interface list fans out, so both are bounded.
        if (depth > 16 || target == null || type.FullName is not { } name || !seen.Add(name))
            return false;

        if (name == target)
            return true;

        foreach (var iface in type.InterfaceContexts)
            if (iface != null && Reaches(iface, target, seen, depth + 1))
                return true;

        // A generic instance has no definition behind it, so its base type and its interface list both come
        // back empty. The open form has them, and the ancestry a cast is decided on is the same for every
        // instantiation: Action<string> is a Delegate because Action`1 is.
        if (type is GenericInstanceTypeAnalysisContext { GenericType: { } openForm } && Reaches(openForm, target, seen, depth + 1))
            return true;

        return type.BaseType is { } baseType && !ReferenceEquals(baseType, type) && Reaches(baseType, target, seen, depth + 1);
    }

    /// <summary>
    /// Loads an object's class where the callee asked for a <see cref="System.Type"/>.
    ///
    /// il2cpp hands these methods an <c>Il2CppClass*</c>, and for the object being tested it reads that
    /// pointer straight off the object - <c>[obj + 0]</c>, the first field of every Il2CppObject. The read
    /// does survive lifting, as a zero-offset memory operand, but the general case below loads such an
    /// operand as its base local, so the object arrives where its class was wanted: an <c>x as Action</c>
    /// comes out as <c>RuntimeTypeHandle.type_is_assignable_from(typeof(Action), someDelegate)</c>, CS1503,
    /// and that one callee accounts for 922 of these arguments.
    ///
    /// GetType() is the class pointer the native code passed, which makes this a recovery rather than a
    /// silencing - and it is the same substitution <see cref="TryEmitExactTypeComparison"/> already makes for
    /// the sibling shape, where the check is a compare instead of a call.
    /// </summary>
    private static bool TryLoadClassOfObject(IOperand operand, TypeAnalysisContext? expectedType, MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals)
    {
        if (!KlassArgumentsAsType || expectedType?.FullName != "System.Type")
            return false;

        // The shape IsKlassPointerLoad matches, with an untyped base admitted as well: a slot nothing could
        // type is emitted as System.Object, and GetType() is valid on that. A byref base is excluded because
        // there the zero offset is a real dereference of a managed pointer rather than a class read, and so
        // are the il2cpp runtime structures, whose reads are already handled as metadata.
        if (operand is not MemoryOperand { Index: null, Addend: 0, Scale: 0, Base: LocalVariable objLocal })
            return false;

        if (objLocal.Type is { } baseType && (baseType.IsValueType || baseType is ByRefTypeAnalysisContext || IsRuntimeMetadata(baseType)))
            return false;

        var corLibScope = method.DeclaringModule!.CorLibTypeFactory.CorLibScope;

        LoadLocal(objLocal, method, locals);
        method.CilMethodBody!.Instructions.Add(CilOpCodes.Callvirt, corLibScope
            .CreateTypeReference("System", "Object")
            .CreateMemberReference("GetType", MethodSignature.CreateInstance(
                corLibScope.CreateTypeReference("System", "Type").ToTypeSignature(false))));

        return true;
    }

    // il2cpp inlines property accessors, so the game's own code reads <X>k__BackingField directly. That
    // name is not a C# identifier, the decompiler prints a sanitised spelling of it, and across assemblies
    // that spelling matches nothing - the largest remaining CS1061 shape. The property it backs carries the
    // name the original source actually used, so route the read back through it: `runner.Game`.
    //
    // Only across types. Inside the declaring type a direct field access is exactly what the original
    // source compiles to, and leaving it alone is what lets the decompiler collapse the pair back into
    // `{ get; set; }` - renaming the field instead would break that and make the output less like the
    // original project, not more.
    //
    // Value types are skipped: an instance call on one needs the address, and the receiver here is a value.
    private static bool IsSameTypeName(TypeAnalysisContext a, TypeAnalysisContext b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is GenericInstanceTypeAnalysisContext gitA && b is GenericInstanceTypeAnalysisContext gitB)
        {
            if (!ReferenceEquals(gitA.GenericType, gitB.GenericType) || gitA.GenericArguments.Count != gitB.GenericArguments.Count)
                return false;
            for (var i = 0; i < gitA.GenericArguments.Count; i++)
                if (!IsSameTypeName(gitA.GenericArguments[i], gitB.GenericArguments[i]))
                    return false;
            return true;
        }
        return a.FullName == b.FullName;
    }

    private static MethodAnalysisContext? FindMatchingConstructor(TypeAnalysisContext allocatedType, int paramCount)
    {
        var defType = allocatedType is GenericInstanceTypeAnalysisContext git ? git.GenericType : allocatedType;
        var matches = defType.Methods
            .Where(m => m is { IsStatic: false, Name: ".ctor" } && m.Parameters.Count == paramCount)
            .ToList();

        if (matches.Count != 1)
            return null;

        return allocatedType is GenericInstanceTypeAnalysisContext instance
            ? new ConcreteGenericMethodAnalysisContext(matches[0], instance.GenericArguments, [])
            : matches[0];
    }

    private static MethodAnalysisContext? FindSingleDefaultableConstructor(TypeAnalysisContext allocatedType)
    {
        var defType = allocatedType is GenericInstanceTypeAnalysisContext git ? git.GenericType : allocatedType;
        var ctors = defType.Methods
            .Where(m => m is { IsStatic: false, Name: ".ctor" } && m.Parameters.Count > 0)
            .ToList();

        if (ctors.Count != 1)
            return null;

        return allocatedType is GenericInstanceTypeAnalysisContext instance
            ? new ConcreteGenericMethodAnalysisContext(ctors[0], instance.GenericArguments, [])
            : ctors[0];
    }

    /// <summary>
    /// 为 <see cref="OpCode.Pack"/> 发射合法 CIL：
    /// 优先调用与展平分量类型完全匹配的公开构造函数（如 <c>new Vector3(x, y, z)</c> / <c>new Color(r, g, b, a)</c>）；
    /// 否则使用 <c>initobj + stfld</c> 逐字段写入目标局部。
    /// </summary>
    private static void EmitPack(Instruction instruction, MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals, IMethodDescriptor writeLine)
    {
        var instructions = method.CilMethodBody!.Instructions;
        if (instruction.Operands.Count < 2 || instruction.Operands[0] is not LocalVariable dest)
            return;

        var destType = dest.Type;
        var elemCount = instruction.Operands.Count - 1;
        var paths = destType != null ? Utils.Arm64CallingConventionResolver.GetHfaFieldPaths(destType) : null;

        if (destType == null || paths == null || paths.Length != elemCount)
        {
            // 回退：若目标尚未获知 HFA 类型，则将首个分量作为标量存入
            LoadOperand(instruction.Operands[1], method, locals, writeLine, destType);
            StoreToOperand(dest, method, locals, writeLine);
            return;
        }

        // 优先匹配公开全标量构造函数（Vector2/3/4, Color, Quaternion, Rect 等）
        var defType = destType is GenericInstanceTypeAnalysisContext git ? git.GenericType : destType;
        MethodAnalysisContext? matchingCtor = null;
        foreach (var ctor in defType.Methods)
        {
            if (ctor.IsStatic || ctor.Name != ".ctor" || ctor.Parameters.Count != elemCount)
                continue;
            if ((ctor.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public)
                continue;

            var allMatch = true;
            for (var k = 0; k < elemCount; k++)
            {
                if (ctor.Parameters[k].ParameterType.FullName != paths[k][^1].FieldType.FullName)
                {
                    allMatch = false;
                    break;
                }
            }
            if (allMatch)
            {
                matchingCtor = destType is GenericInstanceTypeAnalysisContext inst
                    ? new ConcreteGenericMethodAnalysisContext(ctor, inst.GenericArguments, [])
                    : ctor;
                break;
            }
        }

        if (matchingCtor != null)
        {
            for (var k = 0; k < elemCount; k++)
                LoadOperand(instruction.Operands[k + 1], method, locals, writeLine, paths[k][^1].FieldType);
            instructions.Add(CilOpCodes.Newobj, matchingCtor.ToMethodDescriptor());
            StoreToOperand(dest, method, locals, writeLine);
            return;
        }

        // 无匹配公开构造函数时（如 Plane 等嵌套结构），在目标槽位上 initobj 并逐字段 stfld
        if (!locals.TryGetValue(dest, out var ilLocal))
        {
            ilLocal = ScratchLocal(method, destType.ToTypeSignature());
            instructions.Add(CilOpCodes.Ldloca, ilLocal);
            instructions.Add(CilOpCodes.Initobj, destType.ToTypeSignature().ToTypeDefOrRef());
            for (var k = 0; k < elemCount; k++)
            {
                instructions.Add(CilOpCodes.Ldloca, ilLocal);
                var p = paths[k];
                for (var j = 0; j < p.Length - 1; j++)
                    instructions.Add(CilOpCodes.Ldflda, p[j].ToFieldDescriptor());
                LoadOperand(instruction.Operands[k + 1], method, locals, writeLine, p[^1].FieldType);
                instructions.Add(CilOpCodes.Stfld, p[^1].ToFieldDescriptor());
            }
            instructions.Add(CilOpCodes.Ldloc, ilLocal);
            StoreToOperand(dest, method, locals, writeLine);
            return;
        }

        instructions.Add(CilOpCodes.Ldloca, ilLocal);
        instructions.Add(CilOpCodes.Initobj, destType.ToTypeSignature().ToTypeDefOrRef());
        for (var k = 0; k < elemCount; k++)
        {
            instructions.Add(CilOpCodes.Ldloca, ilLocal);
            var p = paths[k];
            for (var j = 0; j < p.Length - 1; j++)
                instructions.Add(CilOpCodes.Ldflda, p[j].ToFieldDescriptor());
            LoadOperand(instruction.Operands[k + 1], method, locals, writeLine, p[^1].FieldType);
            instructions.Add(CilOpCodes.Stfld, p[^1].ToFieldDescriptor());
        }
    }

    private static bool IsAccessorAccessibleFrom(MethodAnalysisContext accessor, TypeAnalysisContext ownerType, MethodDefinition callerMethod)
    {
        var access = accessor.Attributes & MethodAttributes.MemberAccessMask;
        if (access == MethodAttributes.Public)
            return true;

        var callerTypeName = callerMethod.DeclaringType?.FullName;
        if (callerTypeName == ownerType.FullName)
            return true;

        var callerAsm = callerMethod.DeclaringModule?.Assembly?.Name?.ToString();
        var ownerAsm = ownerType.DeclaringAssembly?.Definition?.AssemblyName?.Name;
        if (access is MethodAttributes.Assembly or MethodAttributes.FamORAssem && callerAsm == ownerAsm)
            return true;

        return false;
    }

    private static bool TryEmitBackingFieldRead(FieldAnalysisContext field, MethodDefinition method, CilInstructionCollection instructions)
    {
        if (!RouteBackingFields || field.DeclaringType.IsValueType)
            return false;

        if (BackedPropertyName(field.Name) is not { } propertyName)
            return false;

        // Leave the property's own getter/setter untouched so the decompiler still recognizes the auto-property.
        if (field.DeclaringType.FullName == method.DeclaringType?.FullName
            && (method.Name == "get_" + propertyName || method.Name == "set_" + propertyName))
            return false;

        var ownerType = field.DeclaringType is GenericInstanceTypeAnalysisContext git ? git.GenericType : field.DeclaringType;
        var getter = ownerType.Methods.FirstOrDefault(m => m.IsStatic == field.IsStatic && m.Name == "get_" + propertyName && m.Parameters.Count == 0);

        if (getter == null || !IsAccessorAccessibleFrom(getter, ownerType, method))
            return false;

        MethodAnalysisContext targetGetter = field.DeclaringType is GenericInstanceTypeAnalysisContext instance
            ? new ConcreteGenericMethodAnalysisContext(getter, instance.GenericArguments, [])
            : getter;

        instructions.Add(field.IsStatic ? CilOpCodes.Call : CilOpCodes.Callvirt, targetGetter.ToMethodDescriptor());
        return true;
    }

    private static MethodAnalysisContext? TryFindBackingPropertySetter(FieldAnalysisContext field, MethodDefinition method)
    {
        if (!RouteBackingFields || field.DeclaringType.IsValueType)
            return null;

        if (BackedPropertyName(field.Name) is not { } propertyName)
            return null;

        // Leave the property's own getter/setter untouched so the decompiler still recognizes the auto-property.
        if (field.DeclaringType.FullName == method.DeclaringType?.FullName
            && (method.Name == "get_" + propertyName || method.Name == "set_" + propertyName))
            return null;

        var ownerType = field.DeclaringType is GenericInstanceTypeAnalysisContext git ? git.GenericType : field.DeclaringType;
        var setter = ownerType.Methods.FirstOrDefault(m => m.IsStatic == field.IsStatic && m.Name == "set_" + propertyName && m.Parameters.Count == 1);
        if (setter == null || !IsAccessorAccessibleFrom(setter, ownerType, method))
            return null;

        return field.DeclaringType is GenericInstanceTypeAnalysisContext instance
            ? new ConcreteGenericMethodAnalysisContext(setter, instance.GenericArguments, [])
            : setter;
    }

    // "<Game>k__BackingField" -> "Game"
    private static string? BackedPropertyName(string fieldName)
    {
        const string suffix = ">k__BackingField";

        if (fieldName.Length <= suffix.Length + 1 || fieldName[0] != '<' || !fieldName.EndsWith(suffix, StringComparison.Ordinal))
            return null;

        return fieldName.Substring(1, fieldName.Length - suffix.Length - 1);
    }

    // typeof(T) -> typeof(T).TypeHandle.Value, turning a System.Type on the stack into the IntPtr the
    // destination wants. Value is an instance property on a struct, so the handle has to be in a local
    // first to have an address to call it on; one such local is created per method and reused.
    private static void EmitTypeHandleValue(MethodDefinition method, CilInstructionCollection instructions, IResolutionScope corLibScope)
    {
        var handleType = corLibScope.CreateTypeReference("System", "RuntimeTypeHandle");
        var handleSignature = handleType.ToTypeSignature(true);

        instructions.Add(CilOpCodes.Callvirt, corLibScope
            .CreateTypeReference("System", "Type")
            .CreateMemberReference("get_TypeHandle", MethodSignature.CreateInstance(handleSignature)));

        var handleLocal = method.CilMethodBody!.LocalVariables
            .FirstOrDefault(l => l.VariableType is TypeDefOrRefSignature { FullName: "System.RuntimeTypeHandle" });

        if (handleLocal == null)
        {
            handleLocal = new CilLocalVariable(handleSignature);
            method.CilMethodBody.LocalVariables.Add(handleLocal);
        }

        instructions.Add(CilOpCodes.Stloc, handleLocal);
        instructions.Add(CilOpCodes.Ldloca, handleLocal);
        instructions.Add(CilOpCodes.Call, handleType.CreateMemberReference("get_Value",
            MethodSignature.CreateInstance(method.DeclaringModule!.CorLibTypeFactory.IntPtr)));
    }
    private static int ConstructorReceiverIndex(Instruction constructorCall) => constructorCall.OpCode == OpCode.CallVoid ? 1 : 2;

    // `: base(...)` and `: this(...)` are the only constructor calls that genuinely are calls on an object
    // that already exists - the one being constructed - so they must stay calls. They appear only inside a
    // constructor, and only on its own `this`, which is exactly what this checks: anything else named
    // .ctor is constructing a new object.
    private static bool IsChainedConstructorCall(MethodAnalysisContext context, Instruction call)
    {
        if (context.Name != ".ctor")
            return false;

        var receiver = ConstructorReceiverIndex(call);

        return call.Operands.Count > receiver && call.Operands[receiver] is LocalVariable { IsThis: true };
    }

    private static bool CanConstructAtCall(MethodAnalysisContext context, Instruction allocation, Instruction call)
    {
        var graph = context.ControlFlowGraph!;
        var block = graph.Blocks.FirstOrDefault(b => b.Instructions.Contains(allocation));
        if (block == null || allocation.Operands[0] is not LocalVariable receiver)
            return false;

        int start = block.Instructions.IndexOf(allocation) + 1;
        var visited = new HashSet<Block>();
        bool computedArgument = false;
        while (visited.Add(block))
        {
            for (int i = start; i < block.Instructions.Count; i++)
            {
                var current = block.Instructions[i];
                if (current == call)
                    return computedArgument;
                if (current.OpCode is OpCode.Nop or OpCode.Jump)
                    continue;
                if (current.OpCode is not (OpCode.Move or OpCode.Xor or OpCode.Or or OpCode.And
                    or OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.ShiftLeft or OpCode.ShiftRightUnsigned)
                    || current.Destination is not LocalVariable destination || destination == receiver
                    || current.Operands.Skip(1).Any(op => op is not (LocalVariable or Immediate) || op == receiver))
                    return false;
                computedArgument |= call.Operands.Skip(ConstructorReceiverIndex(call) + 1).Contains(destination);
            }
            if (block.Successors.Count != 1)
                return false;
            block = block.Successors.First();
            if (block.Predecessors.Count != 1)
                return false;
            start = 0;
        }
        return false;
    }

    // Try find the follow up CallVoid for a constructor, after a Newobj.
    private static Instruction? FindConstructorCall(MethodAnalysisContext context, Instruction newobj)
    {
        var newObject = newobj.Operands[0];

        // The allocation and the constructor call routinely end up in different blocks
        var instructions = context.ControlFlowGraph!.Instructions;
        var index = instructions.IndexOf(newobj);

        if (index < 0)
            return null;

        for (var i = index + 1; i < instructions.Count; i++)
        {
            var candidate = instructions[i];

            if (candidate is not { OpCode: OpCode.Call or OpCode.CallVoid, Operands: [MethodAnalysisContext { Name: ".ctor" }, ..] })
                continue;

            var receiver = ConstructorReceiverIndex(candidate);

            if (candidate.Operands.Count > receiver && ReferenceEquals(candidate.Operands[receiver], newObject))
                return candidate;
        }

        return null;
    }

    private static CilOpCode? FloatArithmeticConversion(Instruction instruction)
    {
        if (instruction.OpCode is not (OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide or OpCode.Modulo))
            return null;

        return (instruction.Operands[0] as LocalVariable)?.Type?.FullName switch
        {
            "System.Single" => CilOpCodes.Conv_R4,
            "System.Double" => CilOpCodes.Conv_R8,
            _ => null,
        };
    }


    /// <summary>
    /// A struct that can be named in IL and zeroed with initobj: a real value type, not one of the
    /// synthetic il2cpp contexts (each of those IS a pointer), and not a primitive, whose stand-in is the
    /// literal the caller would have emitted anyway.
    ///
    /// A type from another assembly counts. The check used to insist on an AsmResolverType, which only a
    /// type this run rebuilt ever carries, and that excluded exactly the parameters this matters for -
    /// Vector2, Color, CancellationToken are all references out. ReferencedTypeAnalysisContext is let
    /// through the same way, and for the same reason, as in CastMismatchedValue.
    /// </summary>
    private static bool IsNamedValueType(TypeAnalysisContext? expectedType) =>
        expectedType is { IsValueType: true }
        && expectedType.ToTypeSignature() is not CorLibTypeSignature
        && expectedType is not (RuntimeClassTypeAnalysisContext or RgctxTableTypeAnalysisContext
            or MethodRgctxTableTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext
            or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext or ByRefTypeAnalysisContext)
        && (expectedType.GetExtraData<TypeDefinition>("AsmResolverType") != null
            // An enum is its underlying integer once on the stack, so a literal 0 already fits one and
            // rewriting it would be three instructions buying nothing. IntPtr the same: il2cpp metadata
            // resolves it as an ordinary struct rather than the primitive, and the zero it holds is the
            // one the emitter already writes below.
            || (ReferencedStructsAsDefault && expectedType is ReferencedTypeAnalysisContext
                && !expectedType.IsEnumType
                && expectedType.FullName is not ("System.IntPtr" or "System.UIntPtr")));

    // The stand-in pushed wherever a value could not be recovered. It used to be `ldc.i4.0; conv.i`
    // unconditionally, which is a native int, and the decompiler prints that as `(IntPtr)0`. Where the
    // surrounding code is ordinary integer maths the result does not compile - `num = (int)((IntPtr)0 & 16)`
    // - and that is the CS0019 `IntPtr & int` family, 694 methods, plus the `IntPtr >= IntPtr`
    // comparisons, 556 more. A zero is a zero in any width, so give it the one the use site expects and the
    // arithmetic around it stays writable.
    private static void PushPlaceholderZero(TypeAnalysisContext? expectedType, MethodDefinition method, CilInstructionCollection instructions)
    {
        // A struct is not a number, and a native zero standing in for one is invalid IL, not merely ugly
        // C#: the JIT refuses the whole method. That is what makes `FPMatrix2x2.get_Zero` and a large share
        // of the Quantum maths unrunnable - 120 of 157 fuzzable methods there throw InvalidProgramException.
        // A zeroed local of the right type is the stand-in that actually has that type.
        if (expectedType != null && IsNamedValueType(expectedType))
        {
            var zeroed = ScratchLocal(method, expectedType.ToTypeSignature());

            instructions.Add(CilOpCodes.Ldloca, zeroed);
            instructions.Add(CilOpCodes.Initobj, expectedType.ToTypeSignature().ToTypeDefOrRef());
            instructions.Add(CilOpCodes.Ldloc, zeroed);
            return;
        }

        // A reference is compared and assigned as a reference, so its stand-in has to be null; a native zero
        // there is the same CS0019 in a different disguise. The synthetic il2cpp types are excluded: they
        // are not value types either, but each one IS a pointer and is emitted as one.
        if (PlaceholderNull && expectedType is { IsValueType: false } and not (RuntimeClassTypeAnalysisContext
            or RgctxTableTypeAnalysisContext or MethodRgctxTableTypeAnalysisContext
            or StaticFieldStorageTypeAnalysisContext or RuntimeMethodInfoAnalysisContext
            or RuntimeFieldInfoAnalysisContext or ByRefTypeAnalysisContext))
        {
            instructions.Add(CilOpCodes.Ldnull);
            return;
        }

        instructions.Add(CilOpCodes.Ldc_I4_0);

        switch (expectedType?.FullName)
        {
            // Already an int32 on the stack, and widening it would break the comparison it feeds.
            case "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16"
                or "System.Int32" or "System.UInt32" or "System.Char" or "System.Boolean":
                return;
            case "System.Int64" or "System.UInt64":
                instructions.Add(CilOpCodes.Conv_I8);
                return;
            case "System.Single":
                instructions.Add(CilOpCodes.Conv_R4);
                return;
            case "System.Double":
                instructions.Add(CilOpCodes.Conv_R8);
                return;
            default:
                // A pointer, or nothing known - keep the native int this has always been.
                instructions.Add(CilOpCodes.Conv_I);
                return;
        }
    }

    /// <summary>
    /// 按精确参数下标解析 ISIL 局部变量对应的托管参数；避免混淆包中空参数名或重复参数名碰撞。
    /// 仅当 <see cref="LocalVariable.ParameterIndex"/> 未设置（如手工构造的单测）且名称唯一匹配时才按名兜底。
    /// </summary>
    private static AsmResolver.DotNet.Collections.Parameter? TryResolveParameter(LocalVariable local, MethodDefinition method)
    {
        if (local.IsThis || local.IsMethodInfo)
            return null;

        if (local.ParameterIndex >= 0)
            return local.ParameterIndex < method.Parameters.Count ? method.Parameters[local.ParameterIndex] : null;

        if (string.IsNullOrEmpty(local.Name))
            return null;

        AsmResolver.DotNet.Collections.Parameter? matched = null;
        foreach (var p in method.Parameters)
        {
            if (p.Name == local.Name)
            {
                if (matched != null)
                    return null;
                matched = p;
            }
        }

        return matched;
    }

    /// <summary>
    /// The IL type an ISIL local is actually stored in, whether it became a parameter or a local slot.
    /// </summary>
    private static TypeSignature? IlTypeOf(LocalVariable local, MethodDefinition method, Dictionary<LocalVariable, CilLocalVariable> locals)
    {
        if (local.IsThis)
            return null;

        if (TryResolveParameter(local, method) is { } parameter)
            return parameter.ParameterType;

        return locals.TryGetValue(local, out var ilLocal) ? ilLocal.VariableType : null;
    }

    /// <summary>
    /// Pushes the address of a fresh slot of <paramref name="referent"/>. The zeroing is not decoration:
    /// `ref x` demands a definitely-assigned variable where `out x` does not, and nothing here knows which
    /// of the two the callee declared, so the slot is given a value before its address is taken.
    /// </summary>
    private static void EmitAddressOfScratch(TypeAnalysisContext referent, MethodDefinition method, CilInstructionCollection instructions)
    {
        var signature = referent.ToTypeSignature();
        var scratch = new CilLocalVariable(signature);
        method.CilMethodBody!.LocalVariables.Add(scratch);

        instructions.Add(CilOpCodes.Ldloca, scratch);
        instructions.Add(CilOpCodes.Initobj, signature.ToTypeDefOrRef());
        instructions.Add(CilOpCodes.Ldloca, scratch);
    }

    /// <summary>
    /// Loads an argument for a by-ref parameter as the managed pointer the signature demands.
    ///
    /// il2cpp keeps that pointer in a register, and a register becomes an ordinary local here, so the
    /// argument arrives as a value: emitted as one it decompiles to `f(x)` against `f(out T)`, which is
    /// CS1620 - 622 methods across the two argument positions, and the single largest shape once the
    /// `_Injected` accessors il2cpp inlined are counted. C# spells by-ref at the call site rather than on
    /// the value, so that is where it goes back.
    ///
    /// Where the local is the slot itself, its address is exactly what the native code computed and the
    /// data flow survives - a write by the callee is visible to every later read, which is what makes this
    /// a recovery and not a silencing. Where it is not, nothing at this site can be addressed without
    /// claiming something false about it, so a slot is materialised: the `ref` is then right and only the
    /// identity of the variable is lost, which was already lost when the lea did not survive lifting.
    /// </summary>
    private static bool TryLoadByReference(IOperand operand, TypeAnalysisContext referent, MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals)
    {
        // Already an address: the ldloca/ldelema in the switch produce the pointer directly.
        if (operand is AddressOf)
            return false;

        // Nothing can be a slot of these, so leave the operand to be emitted the way it always was.
        if (referent is ByRefTypeAnalysisContext || referent.FullName is "System.Void")
            return false;

        var instructions = method.CilMethodBody!.Instructions;

        if (operand is LocalVariable local && IlTypeOf(local, method, locals) is { } ilType)
        {
            // The local already carries a managed pointer - it is one of this method's own ref parameters,
            // or a copy of one - so its value is the argument.
            if (ilType is ByReferenceTypeSignature)
            {
                LoadLocal(local, method, locals);
                return true;
            }

            // Only when the slot's type is the referent exactly: ldloca on anything else yields the wrong
            // managed pointer type, trading CS1620 for a conversion error rather than fixing anything.
            if (ilType.FullName == referent.ToTypeSignature().FullName)
            {
                if (TryResolveParameter(local, method) is { } parameter)
                    instructions.Add(CilOpCodes.Ldarga, parameter);
                else
                    instructions.Add(CilOpCodes.Ldloca, locals[local]);

                return true;
            }
        }

        EmitAddressOfScratch(referent, method, instructions);
        return true;
    }

    private static void LoadOperand(IOperand operand, MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals, IMethodDescriptor writeLine,
        TypeAnalysisContext? expectedType = null)
    {
        var instructions = method.CilMethodBody!.Instructions;

        var module = method.DeclaringModule!;

        // A by-ref parameter has to be handed the address of a variable, and that has to be decided here,
        // before anything below turns the operand into a value. Deliberately ahead of the null rewrite too:
        // a byref is not a value type, so a literal 0 argument would otherwise become `f(null)`.
        if (ByRefAtCallSite && expectedType is ByRefTypeAnalysisContext { ElementType: { } byRefReferent }
            && TryLoadByReference(operand, byRefReferent, method, locals))
            return;

        // The mirror: il2cpp passes a value type wider than a register by address even where the parameter
        // is declared by value, so the address-of the native code did is not the language's `ref` - the
        // callee wants the value in that slot. Reading it here is what the original source wrote, and it is
        // also what lets an untyped slot pick up the cast below. Emitted as an address it decompiles to
        // `f(ref x)` against a by-value parameter - CS1615, 535 methods, and CS8373 where the callee is a
        // property setter and the decompiler prints the call as an assignment.
        // IntPtr is excluded: there the pointer itself is what the parameter is declared to hold, so the
        // address really is the argument. And only where the slot is the parameter's own type, or has no
        // type at all and so picks up the cast below - reading a slot typed as something else would swap
        // CS1615 for a conversion error, which is movement rather than progress.
        if (ByRefAtCallSite && operand is AddressOf { Target: LocalVariable passedIndirectly }
            && expectedType is { IsValueType: true } && expectedType.FullName is not ("System.IntPtr" or "System.UIntPtr")
            && (passedIndirectly.Type == null || passedIndirectly.Type.FullName == expectedType.FullName))
            operand = passedIndirectly;
        else if (ByRefAtCallSite && operand is AddressOf { Target: FieldReference passedFieldIndirectly }
            && expectedType is { IsValueType: true } && expectedType.FullName is not ("System.IntPtr" or "System.UIntPtr")
            && passedFieldIndirectly.ResultType.FullName == expectedType.FullName)
            operand = passedFieldIndirectly;

        // A null reference reaches us as an integer zero, which would otherwise be emitted as a literal 0
        // and read back as a cast from a number.
        if (expectedType is { IsValueType: false } && IsZeroConstant(operand))
        {
            instructions.Add(CilOpCodes.Ldnull);
            return;
        }

        // The same rewrite one type over: a zeroed struct also reaches us as an integer zero, because
        // `xor reg,reg` in front of the call is all il2cpp emits for default(T). Left as ldc.i4.0 the
        // argument is an int32 where the callee declared a struct, and the runtime refuses the caller -
        // Vector2, Color and CancellationToken are the shapes that show up. PushPlaceholderZero already
        // knows how to write the stand-in with the right type; what it does not do is reach a type from
        // another assembly, and almost every struct parameter here is one, so the reference case is let
        // through the same way CastMismatchedValue lets it through. Only zero: a non-zero constant is
        // not a struct value this pass could honestly invent.
        if (ZeroAsDefaultStruct && IsZeroConstant(operand)
            && expectedType is { IsValueType: true, IsEnumType: false }
            && expectedType.FullName is not ("System.IntPtr" or "System.UIntPtr")
            && IsNamedValueType(expectedType))
        {
            PushPlaceholderZero(expectedType, method, instructions);
            return;
        }

        // Ahead of the switch because it replaces the load rather than adding to it: what the callee asked
        // for is the object's class, and the switch would load the object.
        if (TryLoadClassOfObject(operand, expectedType, method, locals))
            return;

        switch (operand)
        {
            case Immediate immediate when expectedType != null && Is32BitOrSmallerIntegerOrEnum(expectedType)
                && immediate.UnsignedValue <= uint.MaxValue:
                instructions.Add(CilOpCodes.Ldc_I4, unchecked((int)(uint)immediate.UnsignedValue));
                break;
            case Immediate { Value: >= int.MinValue and <= int.MaxValue } immediate:
                instructions.Add(CilOpCodes.Ldc_I4, (int)immediate.Value);
                break;
            case Immediate immediate:
                instructions.Add(CilOpCodes.Ldc_I8, immediate.Value);
                break;
            case FloatLiteral f:
                instructions.Add(CilOpCodes.Ldc_R4, f.Value);
                break;
            case DoubleLiteral d:
                instructions.Add(CilOpCodes.Ldc_R8, d.Value);
                break;
            case StringLiteral s:
                instructions.Add(CilOpCodes.Ldstr, s.Value);
                break;
            case LocalVariable local:
                LoadLocal(local, method, locals);
                CastUntypedLocal(local, expectedType, instructions);
                break;
            case ArrayLength arrayLength:
                LoadLocal(arrayLength.Array, method, locals);
                if (arrayLength.Array.Type?.FullName == "System.Array")
                {
                    // ldlen requires a zero-based vector on the stack; the abstract System.Array base
                    // (what a length read lands on when the element type is unknown) is not one, so use
                    // its Length property instead, which is valid on any array.
                    var arrayGetLength = module.CorLibTypeFactory.CorLibScope
                        .CreateTypeReference("System", "Array")
                        .CreateMemberReference("get_Length", MethodSignature.CreateInstance(module.CorLibTypeFactory.Int32));
                    instructions.Add(CilOpCodes.Callvirt, arrayGetLength);
                }
                else
                {
                    instructions.Add(CilOpCodes.Ldlen);
                    instructions.Add(CilOpCodes.Conv_I4);
                }
                break;
            case AddressOf { Target: LocalVariable addressed }:
                if (addressed.IsThis)
                    instructions.Add(CilOpCodes.Ldarga, method.Parameters.ThisParameter!);
                else if (TryResolveParameter(addressed, method) is { } addrParam)
                    instructions.Add(CilOpCodes.Ldarga, addrParam);
                else
                    instructions.Add(CilOpCodes.Ldloca, locals[addressed]);
                break;
            case AddressOf { Target: FieldReference fieldAddress }:
                if (fieldAddress.Field.IsStatic)
                {
                    instructions.Add(CilOpCodes.Ldsflda, fieldAddress.Field.ToFieldDescriptor());
                }
                else
                {
                    if (fieldAddress.Local.Type?.IsValueType == true)
                    {
                        if (fieldAddress.Local.IsThis)
                            instructions.Add(CilOpCodes.Ldarg_0);
                        else if (TryResolveParameter(fieldAddress.Local, method) is { } fieldAddrParam)
                            instructions.Add(CilOpCodes.Ldarga, fieldAddrParam);
                        else
                            instructions.Add(CilOpCodes.Ldloca, locals[fieldAddress.Local]);
                    }
                    else
                        LoadLocal(fieldAddress.Local, method, locals);
                    instructions.Add(CilOpCodes.Ldflda, fieldAddress.Field.ToFieldDescriptor());
                }
                foreach (var nestedAddr in fieldAddress.InnerPath)
                    instructions.Add(CilOpCodes.Ldflda, nestedAddr.ToFieldDescriptor());
                break;
            case AddressOf { Target: ArrayAccess elementAddress }:
                LoadLocal(elementAddress.Array, method, locals);
                LoadOperand(elementAddress.Index, method, locals, writeLine);
                instructions.Add(CilOpCodes.Ldelema,
                    ((SzArrayTypeAnalysisContext)elementAddress.Array.Type!).ElementType.ToTypeSignature().ToTypeDefOrRef());
                break;
            case ArrayAccess arrayAccess:
                LoadLocal(arrayAccess.Array, method, locals);
                LoadOperand(arrayAccess.Index, method, locals, writeLine);
                instructions.Add(CilOpCodes.Ldelem,
                    ((SzArrayTypeAnalysisContext)arrayAccess.Array.Type!).ElementType.ToTypeSignature().ToTypeDefOrRef());
                break;
            case FieldReference field:
                if (field.Field.IsStatic)
                {
                    if (!TryEmitBackingFieldRead(field.Field, method, instructions))
                        instructions.Add(CilOpCodes.Ldsfld, field.Field.ToFieldDescriptor());
                    foreach (var nested in field.InnerPath)
                        instructions.Add(CilOpCodes.Ldfld, nested.ToFieldDescriptor());
                    break;
                }

                LoadLocal(field.Local, method, locals);

                // Reading System.Int32::m_value off an int is how il2cpp stores the value, but in C# the
                // local already IS the value, and the field is not accessible - the decompiled source gets
                // CS1061. The load is a no-op, so emit nothing for it.
                if (!IsPrimitiveBackingField(field.Field)
                    && !TryEmitBackingFieldRead(field.Field, method, instructions)
                    && !TryEmitInternalFieldRead(field.Field, method, instructions))
                    instructions.Add(CilOpCodes.Ldfld, field.Field.ToFieldDescriptor());

                // a.b.c: keep reading into the value-type field that was loaded
                foreach (var nested in field.InnerPath)
                    if (!IsPrimitiveBackingField(nested))
                        instructions.Add(CilOpCodes.Ldfld, nested.ToFieldDescriptor());

                break;
            case MemoryOperand memory:
                if (memory.Index == null && memory.Addend == 0 && memory.Scale == 0
                    && memory.Base is LocalVariable local2)
                {
                    LoadLocal(local2, method, locals);

                    // A load through a managed pointer (byref) dereferences it to yield the referent.
                    if (local2.Type is ByRefTypeAnalysisContext { ElementType: { } referent })
                        instructions.Add(referent.IsValueType
                            ? new CilInstruction(CilOpCodes.Ldobj, referent.ToTypeSignature().ToTypeDefOrRef())
                            : new CilInstruction(CilOpCodes.Ldind_Ref));
                    break;
                }
                // Reads out of il2cpp's own runtime structures (class and method info, rgctx tables,
                // static field storage) have no C# counterpart. Later passes consume the resolved
                // *type* of the operand rather than the pointer that is loaded here, so nothing is
                // actually lost and there is no issue to report.
                //
                // The stand-in used to be a native int unconditionally, and that is a claim the metadata
                // layout contradicts: what these reads fetch is `flags` bytes and `type` enums - see the
                // byte-wide flags1/flags2 in Il2CppClassUsefulOffsets - never a pointer. The value cannot
                // be recovered either way, but its width can be right, and where the use site says int the
                // arithmetic around it stays writable: `num = (IntPtr)0 & 16` is CS0019 where `num = 0 & 16`
                // is not, and the bit-test shapes alone are 613 of the counted offending lines.
                if (memory.Base is LocalVariable { Type: { } baseType } && IsRuntimeMetadata(baseType))
                {
                    ReportMetadataRead(baseType, memory.Addend);

                    if (MetadataZeroWidth)
                    {
                        PushPlaceholderZero(expectedType, method, instructions);
                        break;
                    }

                    instructions.Add(CilOpCodes.Ldc_I4_0);
                    instructions.Add(CilOpCodes.Conv_I);
                    break;
                }

                Analysis.MarkerDiag.Record(memory, method);
                instructions.Add(CilOpCodes.Ldstr, Diagnostic("Unmanaged memory load: " + operand));
                instructions.Add(CilOpCodes.Call, writeLine);
                PushPlaceholderZero(expectedType, method, instructions);
                break;
            case RuntimeMethodInfoAnalysisContext runtimeMethod:
                // A delegate constructor takes its target as a native pointer, which is exactly ldftn.
                if (expectedType?.FullName == "System.IntPtr")
                {
                    instructions.Add(CilOpCodes.Ldftn, runtimeMethod.RepresentedMethod.ToMethodDescriptor());
                    break;
                }

                //Not fully implemented, these basically shouldn't actually ever exist in the final IL.
                PushPlaceholderZero(expectedType, method, instructions);
                break;
            case RuntimeFieldInfoAnalysisContext runtimeField:
                // fieldof(F), e.g. the handle InitializeArray takes.
                if (expectedType?.FullName == "System.RuntimeFieldHandle")
                {
                    instructions.Add(CilOpCodes.Ldtoken, runtimeField.RepresentedField.ToFieldDescriptor());
                    break;
                }

                PushPlaceholderZero(expectedType, method, instructions);
                break;
            case RuntimeClassTypeAnalysisContext or RgctxTableTypeAnalysisContext
                or MethodRgctxTableTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext:
                PushPlaceholderZero(expectedType, method, instructions);
                break;
            case TypeAnalysisContext type:
                //typeof(T)
                var corLibScope = module.CorLibTypeFactory.CorLibScope;

                // Where the slot IS the handle, ldtoken is already the whole argument: the GetTypeFromHandle
                // the native code performs is the call this operand is being loaded for, and emitting one
                // here as well leaves `ldtoken T; call GetTypeFromHandle; call GetTypeFromHandle` - the
                // second handed a Type where it declared a RuntimeTypeHandle. The runtime refuses the body
                // over it, and no decompiler pass can see it because both calls decompile to typeof(T).
                // 594 argument positions across 88 of the refused methods, and none in any body that runs.
                // The fieldof(F) case above already does exactly this for System.RuntimeFieldHandle.
                if (TypeHandleAsHandle && expectedType?.FullName == "System.RuntimeTypeHandle")
                {
                    instructions.Add(CilOpCodes.Ldtoken, type.ToTypeSignature().ToTypeDefOrRef());
                    break;
                }

                var typeFromHandle = corLibScope
                    .CreateTypeReference("System", "Type")
                    .CreateMemberReference("GetTypeFromHandle", MethodSignature.CreateStatic(
                        corLibScope.CreateTypeReference("System", "Type").ToTypeSignature(false),
                        [corLibScope.CreateTypeReference("System", "RuntimeTypeHandle").ToTypeSignature(true)]));

                instructions.Add(CilOpCodes.Ldtoken, type.ToTypeSignature().ToTypeDefOrRef());
                instructions.Add(CilOpCodes.Call, typeFromHandle);

                // What il2cpp actually loads here is an Il2CppClass*, and where the destination holds one the
                // code goes on to use it as a pointer. A System.Type stored into an IntPtr is the top
                // compile error in the output (1,530 methods, CS0029), and the nearest thing C# can say is
                // the type handle's Value - also a pointer identifying the type, and a real expression
                // rather than a diagnostic.
                //
                // The destination is usually typed RuntimeClassTypeAnalysisContext rather than
                // System.IntPtr: that synthetic type IS the class pointer, and it is only lowered to IntPtr
                // when the local signature is written. Checking for System.IntPtr alone matched nothing.
                if (expectedType is RuntimeClassTypeAnalysisContext || expectedType?.FullName == "System.IntPtr")
                    EmitTypeHandleValue(method, instructions, corLibScope);

                break;
            default:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic("Unknown operand: " + operand));
                instructions.Add(CilOpCodes.Call, writeLine);
                instructions.Add(CilOpCodes.Ldnull);
                break;
        }

        CastMismatchedValue(operand, expectedType, instructions);
    }
    
    private static bool TryEmitExactTypeComparison(Instruction instruction, MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals, IMethodDescriptor writeLine)
    {
        var left = instruction.Operands[1];
        var right = instruction.Operands[2];

        IOperand typeOperand;
        LocalVariable objLocal;

        if (left is TypeAnalysisContext && IsKlassPointerLoad(right, out var rightLocal))
            (typeOperand, objLocal) = (left, rightLocal);
        else if (right is TypeAnalysisContext && IsKlassPointerLoad(left, out var leftLocal))
            (typeOperand, objLocal) = (right, leftLocal);
        else
            return false;

        var module = method.DeclaringModule!;
        var instructions = method.CilMethodBody!.Instructions;

        var getType = module.CorLibTypeFactory.CorLibScope
            .CreateTypeReference("System", "Object")
            .CreateMemberReference("GetType", MethodSignature.CreateInstance(
                module.CorLibTypeFactory.CorLibScope.CreateTypeReference("System", "Type").ToTypeSignature(false)));

        LoadLocal(objLocal, method, locals);
        instructions.Add(CilOpCodes.Callvirt, getType);
        LoadOperand(typeOperand, method, locals, writeLine); // emits typeof(T)
        instructions.Add(CilOpCodes.Ceq);

        if (instruction.OpCode == OpCode.CheckNotEqual)
        {
            instructions.Add(CilOpCodes.Ldc_I4_0);
            instructions.Add(CilOpCodes.Ceq);
        }

        StoreToOperand(instruction.Operands[0], method, locals, writeLine);
        return true;
    }
    
    private static bool IsKlassPointerLoad(IOperand operand, out LocalVariable local)
    {
        if (operand is MemoryOperand { Index: null, Addend: 0, Scale: 0, Base: LocalVariable { Type.IsValueType: false } baseLocal })
        {
            local = baseLocal;
            return true;
        }

        local = null!;
        return false;
    }

    private static void PushDefaultOf(TypeAnalysisContext type, MethodDefinition method, CilInstructionCollection instructions)
    {
        //TODO Remove this, we should be handling arguments correctly in ISIL resolution, this is a hack to emit balanced stacks.
        //TODO At the *very* least we should emit a console.writeline saying that we did this.

        // A byref is not a value type but null is not a stand-in for one either: the callee is handed the
        // address of a variable, so the placeholder has to be a variable, not the absence of one.
        if (ByRefAtCallSite && type is ByRefTypeAnalysisContext { ElementType: { } referent }
            && referent is not ByRefTypeAnalysisContext && referent.FullName is not "System.Void")
        {
            EmitAddressOfScratch(referent, method, instructions);
            return;
        }

        if (!type.IsValueType)
        {
            instructions.Add(CilOpCodes.Ldnull);
            return;
        }

        switch (type.FullName)
        {
            case "System.Single": instructions.Add(CilOpCodes.Ldc_R4, 0f); break;
            case "System.Double": instructions.Add(CilOpCodes.Ldc_R8, 0d); break;
            case "System.Int64" or "System.UInt64": instructions.Add(CilOpCodes.Ldc_I8, 0L); break;
            default: instructions.Add(CilOpCodes.Ldc_I4_0); break;
        }
    }

    private static bool Is32BitOrSmallerIntegerOrEnum(TypeAnalysisContext type)
    {
        if (type.FullName is "System.Boolean" or "System.SByte" or "System.Byte"
            or "System.Int16" or "System.UInt16" or "System.Char"
            or "System.Int32" or "System.UInt32")
            return true;

        if (type.IsEnumType)
        {
            var underlying = type.Fields.FirstOrDefault(f => !f.IsStatic)?.FieldType.FullName;
            return underlying is not ("System.Int64" or "System.UInt64");
        }

        return false;
    }

    private static bool IsBoolean(IOperand operand, MethodAnalysisContext context) =>
        DestinationType(operand)?.FullName == "System.Boolean";

    private static bool IsZeroConstant(IOperand operand) => operand is Immediate { Value: 0 };
    
    private static TypeAnalysisContext? DestinationType(IOperand destination) =>
        destination switch
        {
            LocalVariable local => local.Type,
            FieldReference { InnerPath: { Length: > 0 } path } => path[^1].FieldType,
            FieldReference field => field.Field.FieldType,
            ArrayAccess { Array.Type: SzArrayTypeAnalysisContext array } => array.ElementType,
            AddressOf { Target: var inner } => DestinationType(inner),
            _ => null
        };

    private static void LoadLocal(LocalVariable local, MethodDefinition method, Dictionary<LocalVariable, CilLocalVariable> locals)
    {
        var instructions = method.CilMethodBody!.Instructions;

        if (local.IsThis)
        {
            instructions.Add(CilOpCodes.Ldarg_0);
            return;
        }

        var parameter = TryResolveParameter(local, method);

        if (parameter != null)
            instructions.Add(CilOpCodes.Ldarg, parameter);
        else
            instructions.Add(CilOpCodes.Ldloc, locals[local]);
    }

    private static void StoreToOperand(IOperand operand, MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals, IMethodDescriptor writeLine)
    {
        var instructions = method.CilMethodBody!.Instructions;

        switch (operand)
        {
            case LocalVariable local:
                if (TryResolveParameter(local, method) is { } paramSlot)
                    instructions.Add(CilOpCodes.Starg, paramSlot);
                else if (locals.TryGetValue(local, out var localSlot))
                    instructions.Add(CilOpCodes.Stloc, localSlot);
                else
                    instructions.Add(CilOpCodes.Pop);
                break;

            case AddressOf { Target: LocalVariable or FieldReference or ArrayAccess } addressedTarget:
                // Value-type constructor calls (newobj) pass &stackSlot as the receiver; storing the
                // constructed value directly back into that target local/field/element recovers the assignment.
                StoreToOperand(addressedTarget.Target, method, locals, writeLine);
                break;

            case FieldReference field:
                // for a.b.c the store lands on the innermost field; the ones before it only get us there
                var storedField = field.InnerPath.Length > 0 ? field.InnerPath[^1] : field.Field;
                var fieldDescriptor = storedField.ToFieldDescriptor();

                if (field.Field.IsStatic && field.InnerPath.Length == 0)
                {
                    instructions.Add(CilOpCodes.Stsfld, fieldDescriptor);
                    break;
                }

                // stfld wants the object underneath the value, but the value is already on the stack, so
                // park it in a temporary while we load the object (or ldsflda for nested static struct field).
                var scratch = new CilLocalVariable(fieldDescriptor.Signature!.FieldType);
                method.CilMethodBody!.LocalVariables.Add(scratch);

                instructions.Add(CilOpCodes.Stloc, scratch);
                if (field.Field.IsStatic)
                {
                    instructions.Add(CilOpCodes.Ldsflda, field.Field.ToFieldDescriptor());
                    for (var nested = 0; nested < field.InnerPath.Length - 1; nested++)
                        instructions.Add(CilOpCodes.Ldflda, field.InnerPath[nested].ToFieldDescriptor());
                }
                else
                {
                    if (!LoadLocalAddressIfStruct(field.Local, method, locals))
                        LoadLocal(field.Local, method, locals);

                    if (field.InnerPath.Length > 0)
                    {
                        // ldflda, not ldfld: writing through a copy of the struct would be discarded
                        instructions.Add(CilOpCodes.Ldflda, field.Field.ToFieldDescriptor());

                        for (var nested = 0; nested < field.InnerPath.Length - 1; nested++)
                            instructions.Add(CilOpCodes.Ldflda, field.InnerPath[nested].ToFieldDescriptor());
                    }
                }

                instructions.Add(CilOpCodes.Ldloc, scratch);
                instructions.Add(CilOpCodes.Stfld, fieldDescriptor);
                break;

            case ArrayAccess arrayAccess:
                // stelem needs array and index before the value, so the same trick as stfld
                var elementType = ((SzArrayTypeAnalysisContext)arrayAccess.Array.Type!).ElementType;
                var elementScratch = new CilLocalVariable(elementType.ToTypeSignature());
                method.CilMethodBody!.LocalVariables.Add(elementScratch);

                instructions.Add(CilOpCodes.Stloc, elementScratch);
                LoadLocal(arrayAccess.Array, method, locals);
                LoadOperand(arrayAccess.Index, method, locals, writeLine);
                instructions.Add(CilOpCodes.Ldloc, elementScratch);
                instructions.Add(CilOpCodes.Stelem, elementType.ToTypeSignature().ToTypeDefOrRef());
                break;

            case MemoryOperand memory:
                if (memory.Index == null && memory.Addend == 0 && memory.Scale == 0
                    && memory.Base is LocalVariable local2)
                {
                    // Can pointer assignments just be ignored because it's C#? (Move [local], 123)
                    instructions.Add(CilOpCodes.Stloc, locals[local2]);
                    break;
                }
                instructions.Add(CilOpCodes.Pop);
                break;

            default:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Store into unknown operand: {operand}"));
                instructions.Add(CilOpCodes.Call, writeLine);
                instructions.Add(CilOpCodes.Pop);
                break;
        }
    }

    /// <summary>
    /// True for the il2cpp runtime structures that carry no value expressible in C#: class and
    /// method info, rgctx tables, and static field storage. Reads out of these exist only so the
    /// native code can find metadata, and the information they carry is already on the operand type.
    /// </summary>
    private static bool IsRuntimeMetadata(TypeAnalysisContext type) => type is
        RgctxTableTypeAnalysisContext
        or MethodRgctxTableTypeAnalysisContext
        or RuntimeClassTypeAnalysisContext
        or RuntimeMethodInfoAnalysisContext
        or RuntimeFieldInfoAnalysisContext
        or StaticFieldStorageTypeAnalysisContext;

}
