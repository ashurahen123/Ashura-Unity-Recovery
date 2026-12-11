using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cpp2IL.Core.Extensions;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.Il2CppApiFunctions;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;
using LibCpp2IL;

namespace Cpp2IL.Core.Analysis;

// Diagnostic-only (env CPP2IL_FIELDDIAG=1): tallies why a typed-base [local+offset] memory operand
// did or did not resolve to a field, so the biggest field-lookup gap can be found. Zero cost when off.
internal static class FieldDiag
{
    public static readonly bool Enabled = System.Environment.GetEnvironmentVariable("CPP2IL_FIELDDIAG") == "1";
    private static long _candidates, _resolved, _failValueTypeBase, _failBeyondLayout, _failNoExactMatch, _failGenericVt;
    private static long _failEmptyLayout, _failEmptyOnlyNoBackingData;

    // Baze de tip `T*`, numarate separat ca sa se vada cat aduce desfacerea pointerului fata de restul.
    private static long _pointerCandidates, _pointerResolved;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> PointerMissed = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> EmptyLayoutOwners = new();
    private static int _hooked;

    private static void EnsureDump()
    {
        if (System.Threading.Interlocked.Exchange(ref _hooked, 1) == 0)
            System.AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                System.Console.WriteLine("==== FIELD-OFFSET DIAG (typed-base [local+offset]) ====");
                System.Console.WriteLine($"  candidates            : {_candidates}");
                System.Console.WriteLine($"  resolved -> ldfld     : {_resolved}");
                System.Console.WriteLine($"  FAIL value-type base  : {_failValueTypeBase}");
                System.Console.WriteLine($"  FAIL beyond layout    : {_failBeyondLayout}");
                System.Console.WriteLine($"  FAIL no exact match   : {_failNoExactMatch}");
                System.Console.WriteLine($"  FAIL generic vt skip  : {_failGenericVt}");
                System.Console.WriteLine($"  FAIL empty layout     : {_failEmptyLayout}  (of which some field lacked BackingData: {_failEmptyOnlyNoBackingData})");
                System.Console.WriteLine("  -- top 15 owner types with an empty layout --");
                foreach (var kv in EmptyLayoutOwners.OrderByDescending(k => k.Value).Take(15))
                    System.Console.WriteLine($"     {kv.Value,8}  {kv.Key}");
                System.Console.WriteLine("  -- delta to nearest lower field (0x1000 = >0x200 / beyond layout) --");
                foreach (var kv in DeltaToNearestField.OrderByDescending(k => k.Value).Take(20))
                    System.Console.WriteLine($"     delta 0x{kv.Key:X4} : {kv.Value}");
                System.Console.WriteLine("  -- baze `T*` (pointer catre structura) --");
                System.Console.WriteLine($"     candidati : {_pointerCandidates}    rezolvati -> ldfld : {_pointerResolved}");
                System.Console.WriteLine("     top 20 ratari (tip+ofset):");
                foreach (var kv in PointerMissed.OrderByDescending(k => k.Value).Take(20))
                    System.Console.WriteLine($"       {kv.Value,6}  {kv.Key}");
            };
    }

    public static void Candidate() { if (!Enabled) return; EnsureDump(); System.Threading.Interlocked.Increment(ref _candidates); }
    public static void Resolved() { if (!Enabled) return; System.Threading.Interlocked.Increment(ref _resolved); }
    public static void GenericVtSkip() { if (!Enabled) return; System.Threading.Interlocked.Increment(ref _failGenericVt); }
    public static void PointerCandidate() { if (!Enabled) return; EnsureDump(); System.Threading.Interlocked.Increment(ref _pointerCandidates); }
    public static void PointerResolved() { if (!Enabled) return; System.Threading.Interlocked.Increment(ref _pointerResolved); }

    public static void PointerMiss(TypeAnalysisContext pointee, long addend)
    {
        if (!Enabled) return;
        PointerMissed.AddOrUpdate($"{pointee.FullName}*+0x{addend:X}", 1, (_, v) => v + 1);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, long> DeltaToNearestField = new();

    public static void Failure(TypeAnalysisContext owner, long addend)
    {
        if (!Enabled) return;
        if (owner.IsValueType) { System.Threading.Interlocked.Increment(ref _failValueTypeBase); return; }

        long maxOffset = -1;
        long nearestBelow = -1;
        var usableFields = 0;
        var skippedNoBackingData = 0;

        for (var t = owner; t != null; t = t.BaseType)
            foreach (var f in t.Fields)
            {
                if (f.IsStatic) continue;

                if (f.BackingData is not { } bd)
                {
                    skippedNoBackingData++;
                    continue;
                }

                usableFields++;
                if (bd.FieldOffset > maxOffset) maxOffset = bd.FieldOffset;
                if (bd.FieldOffset <= addend && bd.FieldOffset > nearestBelow) nearestBelow = bd.FieldOffset;
            }

        // A base whose whole inheritance chain contributes no usable field offset can never match, so the
        // offset is reported as "beyond layout" regardless of how sound it is. Separate those out, and
        // note whether the fields were absent or merely skipped for want of BackingData.
        if (usableFields == 0)
        {
            System.Threading.Interlocked.Increment(ref _failEmptyLayout);
            if (skippedNoBackingData > 0) System.Threading.Interlocked.Increment(ref _failEmptyOnlyNoBackingData);
            EmptyLayoutOwners.AddOrUpdate(owner.FullName ?? "?", 1, (_, v) => v + 1);
        }

        // Delta from the accessed offset down to the closest real field. 0 would be an exact hit (so
        // it never reaches here); a constant delta of 0x10 is the object header; small varying positive
        // deltas are unpadded inherited fields; a huge delta means the offset is past the whole layout.
        var delta = nearestBelow < 0 ? -1 : addend - nearestBelow;
        var bucket = delta < 0 ? -1 : delta > 0x200 ? 0x1000 : delta;
        DeltaToNearestField.AddOrUpdate(bucket, 1, (_, v) => v + 1);

        if (addend > maxOffset) System.Threading.Interlocked.Increment(ref _failBeyondLayout);
        else System.Threading.Interlocked.Increment(ref _failNoExactMatch);
    }
}

public static class MetadataResolver
{
    public static void ResolveAll(MethodAnalysisContext method)
    {
        FoldConstantBaseAddresses(method);
        if (method.AppContext.InstructionSet is InstructionSets.NewArmV8InstructionSet)
            NeutralizeArm64StackCanaryReads(method.ControlFlowGraph!);
        ResolveStringLiteralAccessors(method);
        ResolveCalls(method);
        ResolveGetter(method);
        ResolveMetadataUsages(method);
    }

    /// <summary>
    /// Folds SSA constant-address calculations (such as cross-block ADRP/GOT address loads followed by
    /// ADD/LDR) so [baseLocal + addend] becomes [effectiveAddress] before metadata resolution, guard
    /// removal, and write-barrier detection run.
    /// </summary>
    private static void FoldConstantBaseAddresses(MethodAnalysisContext method)
    {
        var binary = method.AppContext.Binary;
        var cfg = method.ControlFlowGraph!;

        var constAddrs = new Dictionary<LocalVariable, ulong>();
        bool changed;
        for (var pass = 0; pass < 4; pass++)
        {
            changed = false;
            foreach (var instruction in cfg.Instructions)
            {
                if (instruction.OpCode == OpCode.Move && instruction.Operands is [LocalVariable dst, var src])
                {
                    if (src is Immediate imm)
                    {
                        if (!constAddrs.TryGetValue(dst, out var existing) || existing != imm.UnsignedValue)
                        {
                            constAddrs[dst] = imm.UnsignedValue;
                            changed = true;
                        }
                    }
                    else if (src is LocalVariable srcLocal && constAddrs.TryGetValue(srcLocal, out var copied))
                    {
                        if (!constAddrs.TryGetValue(dst, out var existing) || existing != copied)
                        {
                            constAddrs[dst] = copied;
                            changed = true;
                        }
                    }
                    else if (src is MemoryOperand { Base: null, Index: null, Scale: 0 } absMem
                             && binary.TryResolveGotEntry(unchecked((ulong)absMem.Addend), out var gotTarget))
                    {
                        instruction.SetOperand(1, new Immediate(unchecked((long)gotTarget)));
                        constAddrs[dst] = gotTarget;
                        changed = true;
                    }
                }
                else if (instruction.OpCode == OpCode.Add
                         && instruction.Operands is [LocalVariable addDst, LocalVariable baseLocal, Immediate addImm]
                         && constAddrs.TryGetValue(baseLocal, out var baseVal))
                {
                    var sum = unchecked((ulong)((long)baseVal + addImm.Value));
                    instruction.OpCode = OpCode.Move;
                    instruction.SetOperands(addDst, new Immediate(unchecked((long)sum)));
                    constAddrs[addDst] = sum;
                    changed = true;
                }
                else if (instruction.OpCode == OpCode.Add
                         && instruction.Operands is [LocalVariable addDst2, Immediate addImm2, LocalVariable baseLocal2]
                         && constAddrs.TryGetValue(baseLocal2, out var baseVal2))
                {
                    var sum = unchecked((ulong)((long)baseVal2 + addImm2.Value));
                    instruction.OpCode = OpCode.Move;
                    instruction.SetOperands(addDst2, new Immediate(unchecked((long)sum)));
                    constAddrs[addDst2] = sum;
                    changed = true;
                }

                // Fold any [constLocal + addend] memory operand into [constAddr + addend]
                for (var i = 0; i < instruction.Operands.Count; i++)
                {
                    if (instruction.Operands[i] is MemoryOperand { Base: LocalVariable memBase, Index: null, Scale: 0 } mem
                        && constAddrs.TryGetValue(memBase, out var memBaseVal)
                        && memBaseVal > 0x1000) // ignore null/small integer constants (0, 1, etc.)
                    {
                        var eff = unchecked((long)memBaseVal + mem.Addend);
                        if (instruction.OpCode == OpCode.Move && i == 1
                            && binary.TryResolveGotEntry(unchecked((ulong)eff), out var gotVal))
                        {
                            instruction.SetOperand(i, new Immediate(unchecked((long)gotVal)));
                            if (instruction.Operands[0] is LocalVariable memDst)
                                constAddrs[memDst] = gotVal;
                        }
                        else
                        {
                            instruction.SetOperand(i, new MemoryOperand(addend: eff));
                        }
                        changed = true;
                    }
                }
            }

            if (!changed)
                break;
        }
    }

    private static void ResolveStringLiteralAccessors(MethodAnalysisContext method)
    {
        var libContext = method.AppContext.LibCpp2IlContext;

        var definitions = new Dictionary<LocalVariable, Instruction>();
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
            if (instruction.Destination is LocalVariable destination)
                definitions[destination] = instruction;

        foreach (var instruction in method.ControlFlowGraph.Instructions)
        {
            if (instruction.OpCode != OpCode.Call || instruction.Operands[1] is not LocalVariable result)
                continue;

            for (var i = 2; i < instruction.Operands.Count; i++)
            {
                if (LiteralSlotAddress(instruction.Operands[i], definitions) is not { } address
                    || libContext.GetLiteralByAddress(address) is not { } literal)
                    continue;

                instruction.OpCode = OpCode.Move;
                instruction.SetOperands(result, new StringLiteral(literal));
                break;
            }
        }
    }

    private static ulong? LiteralSlotAddress(IOperand operand, Dictionary<LocalVariable, Instruction> definitions) =>
        operand switch
        {
            Immediate immediate => immediate.UnsignedValue,
            LocalVariable local when definitions.TryGetValue(local, out var definition)
                && definition is { OpCode: OpCode.Move, Operands: [_, Immediate immediate] } => immediate.UnsignedValue,
            _ => null,
        };

    /// <summary>
    /// Resolves <c>Move local, [absoluteAddress]</c> loads of IL2CPP metadata-usage globals into a
    /// strongly-typed operand: a string literal, a <see cref="TypeAnalysisContext"/> (an Il2CppType*/
    /// Il2CppClass* usage) or, for a MethodInfo* usage, a <see cref="RuntimeMethodInfoAnalysisContext"/>
    /// naming the method it refers to (also used to type the local - see <see cref="LocalVariables"/>),
    /// or likewise a <see cref="RuntimeFieldInfoAnalysisContext"/> for a FieldInfo* usage.
    /// </summary>
    private static void ResolveMetadataUsages(MethodAnalysisContext method)
    {
        var libContext = method.AppContext.LibCpp2IlContext;

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode != OpCode.Move)
                continue;

            if (instruction.Operands[0] is not LocalVariable destLocal)
                continue;

            // Floating-point / SIMD vector registers (V0..V31, S/D/Q, xmm/ymm) never hold IL2CPP metadata pointers
            // (Il2CppClass*/Il2CppString*/MethodInfo*/FieldInfo*). Skipping them prevents .rodata float constant-pool
            // loads (e.g. `LDR D0, [0x87CA58]`) from colliding with metadata-usage lookups on Unity 6000 (v39).
            if (IsVectorOrFloatRegister(destLocal.Register.Name))
                continue;

            var address = instruction.Operands[1] switch
            {
                MemoryOperand { Base: null, Index: null, Scale: 0 } memory => (ulong)memory.Addend,
                Immediate immediate => immediate.UnsignedValue,
                _ => 0ul,
            };

            if (address == 0)
                continue;

            // String literal.
            var stringLiteral = libContext.GetLiteralByAddress(address);
            if (stringLiteral != null)
            {
                instruction.SetOperand(1, new StringLiteral(stringLiteral));
                continue;
            }

            // Type metadata usage (Il2CppType* / Il2CppClass*).
            if (method.DeclaringType is { } declaringType)
            {
                var typeGlobal = libContext.GetTypeGlobalByAddress(address);
                if (typeGlobal != null)
                {
                    instruction.SetOperand(1, declaringType.AppContext.ResolveIl2CppType(typeGlobal));
                    continue;
                }
            }

            // Global il2cpp_defaults.*_class pointer (Unity 2021/2022/6000 frequently loads primitive/core
            // Il2CppClass* straight from il2cpp_defaults rather than emitting a metadata-usage slot).
            if (method.AppContext.GetOrCreateKeyFunctionAddresses().TryResolveIl2CppDefaultsClass(address) is { } defaultClass)
            {
                instruction.SetOperand(1, defaultClass);
                continue;
            }

            // Method metadata usage (MethodInfo*). On metadata v27+ GetMethodGlobalByAddress can return
            // any global, so confirm it is actually a method before resolving - the resolver's switch
            // throws on other usage kinds.
            var methodUsage = libContext.GetMethodGlobalByAddress(address);
            if (methodUsage?.Type is MetadataUsageType.MethodDef or MetadataUsageType.MethodRef
                && method.AppContext.ResolveContextForMethod(methodUsage) is { DeclaringType: { } methodDeclaringType } methodContext)
            {
                instruction.SetOperand(1, new RuntimeMethodInfoAnalysisContext(methodContext, methodDeclaringType.DeclaringAssembly));
                continue;
            }

            // Field metadata usage (FieldInfo*), e.g. the RuntimeFieldHandle passed to InitializeArray.
            if (libContext.GetRawFieldGlobalByAddress(address) is { Type: MetadataUsageType.FieldInfo } fieldUsage
                && method.AppContext.ResolveContextForField(fieldUsage.AsField()) is { DeclaringType.DeclaringAssembly: { } fieldAssembly } fieldContext)
                instruction.SetOperand(1, new RuntimeFieldInfoAnalysisContext(fieldContext, fieldAssembly));
        }
    }

    /// <summary>
    /// Replaces every <c>[base + addend]</c> memory operand whose base is a typed local with a
    /// <see cref="FieldReference"/> to the field at that offset. Returns whether any operand was
    /// resolved this pass, so the type/field fixpoint can detect convergence: as more bases become
    /// typed (a field load types its result, which is the base of the next load), more offsets
    /// resolve, so this is re-run until it stops finding new fields.
    /// </summary>
    public static bool ResolveFieldOffsets(MethodAnalysisContext method)
    {
        var changed = false;

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            for (var i = 0; i < instruction.Operands.Count; i++)
            {
                var operand = instruction.Operands[i];

                if (operand is not MemoryOperand memory)
                    continue;

                // Has to be [base (local) + addend (field offset)]
                if (memory.Index != null || memory.Scale != 0)
                    continue;

                if (memory.Base is not LocalVariable local || local?.Type == null)
                    continue;

                // check if static field access
                var staticOwner = (local.Type as StaticFieldStorageTypeAnalysisContext)?.OwnerType;
                var owner = staticOwner ?? local.Type;

                // A managed pointer to a struct addresses the UNBOXED value, whose offsets start at 0,
                // while il2cpp metadata measures field offsets from the boxed form - confirmed in the
                // runtime source (vm/Object.cpp): Unbox(obj) == obj + sizeof(Il2CppObject), and boxing
                // writes at field.offset - sizeof(Il2CppObject). So for a byref-to-struct base the
                // search offset needs the header added back.
                //
                // Only an explicit byref qualifies. A local typed as the value type itself is
                // ambiguous - it may hold a BOXED instance, which is addressed with the raw metadata
                // offset - and shifting those regresses badly, so they keep the existing behaviour.
                // Byref bases, meanwhile, resolve against the byref type today and so never match a
                // field at all, which makes this pure gain for them.
                var byRefStruct = staticOwner == null
                    && owner is ByRefTypeAnalysisContext { ElementType: { IsValueType: true } referentStruct }
                    ? referentStruct
                    : null;

                if (byRefStruct != null)
                    owner = byRefStruct;

                // Un pointer nemanaged catre o structura, `T*`, adreseaza chiar valoarea, deci ofsetul
                // numeste un camp al tipului indicat. Pana acum PointerTypeAnalysisContext nu era desfacut
                // nicaieri aici: `owner` ramanea pointerul, care nu are niciun camp, asa ca fiecare citire
                // de forma [p+ofset] ajungea marker. E o gaura structurala, nu cazuri izolate.
                //
                // Ofsetul se cauta BRUT, fara antetul de obiect. Dovada, din tabela de campuri a acestui
                // binar: Quantum.Transform3D are SIZE 56, cu Position la 0x0 si Rotation la 0x18, iar
                // FPVector3/FPQuaternion sunt siruri de FP de cate 8 octeti. Ofseturile care apar efectiv
                // pe `Quantum.Transform3D*` sunt {8, 10, 18, 20, 28, 30}, adica exact Position.Y,
                // Position.Z, Rotation.X, Y, Z si W citite brut. Cu antetul de 0x10 adaugat ar iesi
                // {18, 20, 28, 30, 38, 40}, iar 0x38 si 0x40 sunt deja dincolo de structura - deci varianta
                // deplasata nu e doar mai putin probabila, e imposibila.
                //
                // Indexarea intr-un sir nu poate fi confundata cu un camp, si asta tine matematic, nu din
                // noroc: elementul n>=1 incepe la n*sizeof(T) >= sizeof(T), iar orice camp al lui T sta la
                // un ofset < sizeof(T), deci potrivirea exacta nu are cum sa il prinda. Nici coborarea in
                // campuri imbricate nu il prinde: daca ultimul camp sta la L si are dimensiunea S, atunci
                // L + S <= sizeof(T), deci restul ramas e addend - L >= sizeof(T) - L >= S, adica la sau
                // dincolo de sfarsitul acelui camp, unde nu mai exista niciun subcamp de potrivit.
                var pointerStruct = staticOwner == null
                    && owner is PointerTypeAnalysisContext { ElementType: { IsValueType: true } pointee }
                    && !pointee.IsEnumType
                    ? pointee
                    : null;

                if (pointerStruct != null)
                {
                    owner = pointerStruct;
                    FieldDiag.PointerCandidate();
                }

                // Only where the metadata really is boxed-relative. Where it is not - see
                // StructOffsetsAreZeroBased - a byref points at the value itself and the offsets already agree,
                // so adding the header would walk past the field the instruction named.
                var searchAddend = byRefStruct != null && !RawNestedOffsets && !ByRefRawOffsets && !StructOffsetsAreZeroBased(byRefStruct)
                    ? memory.Addend + ValueTypeHeaderSize
                    : memory.Addend;

                var genericOwner = owner as GenericInstanceTypeAnalysisContext;
                FieldDiag.Candidate();

                FieldAnalysisContext? field = null;
                FieldAnalysisContext[]? innerPath = null;
                if (genericOwner != null && staticOwner == null)
                {
                    if (GenericInstanceFieldLayout.FindFieldPathAtOffset(genericOwner.GenericType, memory.Addend, genericOwner.GenericArguments, allowNestedDescent: true) is { } genResolved)
                    {
                        field = genResolved.Outer;
                        innerPath = genResolved.Path.Length > 0 ? genResolved.Path : null;
                    }
                    else if (genericOwner.GenericArguments.Any(a => a.IsValueType))
                    {
                        FieldDiag.GenericVtSkip();
                        continue;
                    }
                }
                else if (staticOwner == null && owner.GenericParameters.Count > 0)
                {
                    if (GenericInstanceFieldLayout.FindFieldPathAtOffset(owner, searchAddend, null, allowNestedDescent: true) is { } openGenResolved)
                    {
                        field = openGenResolved.Outer;
                        innerPath = openGenResolved.Path.Length > 0 ? openGenResolved.Path : null;
                    }
                }
                else
                {
                    // an inherited field exists on the base type but sits at the same offset in the
                    // derived layout, so the whole chain is searched
                    for (var candidateOwner = genericOwner?.GenericType ?? owner; candidateOwner != null && field == null; candidateOwner = candidateOwner.BaseType)
                        field = candidateOwner.Fields.FirstOrDefault(f => f.IsStatic == (staticOwner != null)
                            && (f.Attributes & FieldAttributes.Literal) == 0 // consts have no storage but their metadata offset is 0, which would match
                            && f.BackingData?.FieldOffset == searchAddend);
                }

                if (field == null)
                {
                    // The offset can land inside a value-type field, which means the source was a nested
                    // access such as a.b.c. Walk into the containing field and keep going until the
                    // remaining offset lands exactly on a field.
                    if (ResolveNestedField(owner, searchAddend, staticOwner != null) is not { } nested)
                    {
                        FieldDiag.Failure(owner, searchAddend);
                        if (pointerStruct != null)
                            FieldDiag.PointerMiss(pointerStruct, searchAddend);
                        continue;
                    }

                    field = nested.Outer;
                    innerPath = nested.Path;
                }

                // make sure we have a full GIT for field access. open type is bad.
                if (genericOwner != null && field is not ConcreteGenericFieldAnalysisContext)
                    field = new ConcreteGenericFieldAnalysisContext(field, genericOwner);

                instruction.SetOperand(i, new FieldReference(field, local, (int)memory.Addend, innerPath));
                changed = true;
                FieldDiag.Resolved();
                if (pointerStruct != null)
                    FieldDiag.PointerResolved();
            }
        }

        return changed;
    }

    /// <summary>
    /// Resolves a field (or nested value-type field path) at an unboxed byte offset <paramref name="relOffset"/>
    /// inside a concrete struct <paramref name="structType"/> (including generic value types such as
    /// <c>List&lt;T&gt;.Enumerator</c>). Wraps generic fields in <see cref="ConcreteGenericFieldAnalysisContext"/>.
    /// </summary>
    public static bool TryFindUnboxedStructFieldPath(
        TypeAnalysisContext structType,
        int relOffset,
        out FieldAnalysisContext outerField,
        out FieldAnalysisContext[]? innerPath)
    {
        outerField = null!;
        innerPath = null;

        if (!structType.IsValueType || structType.IsEnumType || relOffset < 0)
            return false;

        var genericOwner = structType as GenericInstanceTypeAnalysisContext;
        var searchAddend = !RawNestedOffsets && !ByRefRawOffsets && !StructOffsetsAreZeroBased(structType)
            ? relOffset + ValueTypeHeaderSize
            : relOffset;

        FieldAnalysisContext? field = null;
        if (genericOwner != null)
        {
            if (GenericInstanceFieldLayout.FindFieldPathAtOffset(genericOwner.GenericType, relOffset, genericOwner.GenericArguments, allowNestedDescent: true) is { } genPath)
            {
                field = genPath.Outer;
                innerPath = genPath.Path.Length > 0 ? genPath.Path : null;
            }
            else
            {
                return false;
            }
        }
        else if (structType.GenericParameters.Count > 0)
        {
            if (GenericInstanceFieldLayout.FindFieldPathAtOffset(structType, relOffset, null, allowNestedDescent: true) is { } openPath)
            {
                field = openPath.Outer;
                innerPath = openPath.Path.Length > 0 ? openPath.Path : null;
            }
            else
            {
                return false;
            }
        }
        else
        {
            for (var candidateOwner = structType; candidateOwner != null && field == null; candidateOwner = candidateOwner.BaseType)
                field = candidateOwner.Fields.FirstOrDefault(f => !f.IsStatic
                    && (f.Attributes & FieldAttributes.Literal) == 0
                    && f.BackingData?.FieldOffset == searchAddend);
        }

        if (field == null)
        {
            if (ResolveNestedField(structType, searchAddend, isStatic: false) is not { } nested)
                return false;
            field = nested.Outer;
            innerPath = nested.Path;
        }

        if (genericOwner != null && field is not ConcreteGenericFieldAnalysisContext)
            field = new ConcreteGenericFieldAnalysisContext(field, genericOwner);

        outerField = field;
        return true;
    }

    private static void ResolveCalls(MethodAnalysisContext method)
    {
        foreach (var block in method.ControlFlowGraph!.Blocks)
        {
            if (block.BlockType != BlockType.Call && block.BlockType != BlockType.TailCall)
                continue;

            var callInstruction = block.Instructions[^1];
            if (callInstruction.Operands[0] is not Immediate dest)
                continue;

            var keyFunctionAddresses = method.AppContext.GetOrCreateKeyFunctionAddresses();

            // Resolve a jmp thunk to the key function it forwards to, so every comparison below works on
            // the canonical address. Non-key addresses come back unchanged.
            var target = keyFunctionAddresses.CanonicalizeKeyFunctionAddress(dest.UnsignedValue);

            // If direct target is an ARM64 unconditional 1-instruction `B <realTarget>` trampoline that
            // did not map to a key function, follow up to 2 hops when the destination resolves to a known
            // managed method, key function, or PLT import.
            if (!keyFunctionAddresses.IsKeyFunctionAddress(target)
                && !method.AppContext.MethodsByAddress.ContainsKey(target)
                && method.AppContext.Binary.GetPltSymbolName(target) == null)
            {
                var unwrapped = UnwrapArm64BranchTrampoline(method.AppContext, target);
                if (unwrapped != target)
                {
                    var canonUnwrapped = keyFunctionAddresses.CanonicalizeKeyFunctionAddress(unwrapped);
                    if (keyFunctionAddresses.IsKeyFunctionAddress(canonUnwrapped)
                        || method.AppContext.MethodsByAddress.ContainsKey(canonUnwrapped)
                        || method.AppContext.Binary.GetPltSymbolName(canonUnwrapped) != null)
                    {
                        target = canonUnwrapped;
                    }
                }
            }

            if (keyFunctionAddresses.IsKeyFunctionAddress(target))
            {
                HandleKeyFunction(method.AppContext, callInstruction, target, keyFunctionAddresses);

                if (target == keyFunctionAddresses.il2cpp_codegen_initialize_runtime_metadata_inline
                    && callInstruction is { OpCode: OpCode.Call, Operands: [_, var initResult, var handle, ..] })
                {
                    callInstruction.OpCode = OpCode.Move;
                    callInstruction.SetOperands(initResult, handle);
                }

                continue;
            }

            // Known ELF PLT imports (memcpy/memset/libm math/sincosf/modf/C++ EH) take precedence over
            // multi-candidate ICF aliases in MethodsByAddress (e.g. Unity 6000 sharing memcpy PLT address).
            if (method.AppContext.Binary.GetPltSymbolName(target) is { } directPltName
                && (!method.AppContext.MethodsByAddress.TryGetValue(target, out var pltCollisionMethods) || pltCollisionMethods.Count != 1))
            {
                if (TryResolvePltCall(method, block, callInstruction, directPltName))
                    continue;
            }

            //Non-key function call. Try to find a single match
            if (!method.AppContext.MethodsByAddress.TryGetValue(target, out var targetMethods))
            {
                // Not a managed method at all. It may be one of the runtime helpers built around an exception
                // type, which either throw it themselves or build it and hand it back for the caller to raise.
                if (ThrowHelperRecovery.GetThrownException(method.AppContext, target) is { } thrown)
                {
                    if (callInstruction.Destination is LocalVariable produced && method.ControlFlowGraph!.Instructions.Any(i => i.Sources.Any(s => ReferenceEquals(s, produced))))
                    {
                        callInstruction.OpCode = OpCode.Newobj;
                        callInstruction.SetOperands(produced, thrown);
                    }
                    else
                    {
                        callInstruction.OpCode = OpCode.Throw;
                        callInstruction.SetOperands(thrown);
                    }

                    continue;
                }

                // Otherwise it may be one of the raisers, which throw the exception they are given
                var raisedIndex = callInstruction.OpCode == OpCode.CallVoid ? 1 : 2;

                if (callInstruction.Operands.Count > raisedIndex && ThrowHelperRecovery.IsExceptionRaiser(method.AppContext, target))
                {
                    var raised = callInstruction.Operands[raisedIndex];

                    callInstruction.OpCode = OpCode.Throw;
                    callInstruction.SetOperands(raised);
                    continue;
                }

                // Clang noexcept terminate stub (`BL __cxa_begin_catch; BL _ZSt9terminatev`)
                if (IsClangTerminateHelper(method.AppContext, target))
                {
                    callInstruction.OpCode = OpCode.Nop;
                    callInstruction.SetOperands();
                    continue;
                }

                // Structural ARM64 IL2CPP runtime helpers (class init inline, null check, memory barrier,
                // X0-passthrough metadata init wrappers, static libunwind _Unwind_Resume, generic virtual lookup,
                // Class::IsAssignableFrom, Interlocked.CompareExchange+WriteBarrier, and Object.Equals fast path).
                if (TryResolveArm64RuntimeHelper(method.AppContext, callInstruction, target))
                    continue;

                continue;
            }

            // Duplicated/Shared method bodies are resolved later in ResolveCallsViaMethodInfo/ResolveAmbiguousCalls.
            if (targetMethods is not [{ } singleTargetMethod])
                continue;

            // IL2CPP shared generic bodies (e.g. List<object>.get_Item shared across all reference-type List<T>)
            // frequently appear as a single entry in MethodsByAddress even though callers pass a concrete MethodInfo*
            // (e.g. methodof(List<PlayerDirection>::get_Item)) in the trailing register. Defer them to
            // ResolveCallsViaMethodInfo so the real concrete instantiation is bound before RemapRawArguments drops MethodInfo*.
            if (SpecializeSharedGenerics && HasSharedGenericArgument(singleTargetMethod))
                continue;

            // Unity 2022+ Full Generic Sharing (_gshared) may pass a hidden `il2cppRetVal` pointer before
            // `MethodInfo*` even when only one concrete instantiation lives at this address. Defer those
            // to ResolveCallsViaMethodInfo so the hidden return buffer is bound properly.
            if (singleTargetMethod is ConcreteGenericMethodAnalysisContext
                && !singleTargetMethod.IsVoid
                && method.AppContext.MetadataVersion >= 29
                && singleTargetMethod.AppContext.InstructionSet.CallingConventionResolver?.HasRawArgumentLayout(callInstruction, method.AppContext) == true)
            {
                var defMap = BuildLocalDefinitions(method.ControlFlowGraph!);
                var argBase = callInstruction.OpCode == OpCode.CallVoid ? 1 : 2;
                var expectedInt = CountExpectedIntArgSlots(singleTargetMethod);
                if (argBase + expectedInt < callInstruction.Operands.Count
                    && TryGetAddressedLocal(callInstruction.Operands[argBase + expectedInt], defMap) != null)
                    continue;
            }

            callInstruction.SetOperand(0, singleTargetMethod);
            singleTargetMethod.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(callInstruction, singleTargetMethod, method, block);

            if (!singleTargetMethod.IsVoid
                && singleTargetMethod.AppContext.InstructionSet.CallingConventionResolver is Arm64CallingConventionResolver armCc
                && armCc.ReturnsViaHiddenBuffer(singleTargetMethod))
            {
                var defMap = BuildLocalDefinitions(method.ControlFlowGraph!);
                var sretSlot = callInstruction.Arm64HiddenReturnSlot
                               ?? FindPrecedingArm64SretSlot(block, callInstruction, defMap);
                if (sretSlot != null)
                {
                    var homeMap = new Dictionary<Instruction, Block> { [callInstruction] = block };
                    BindHiddenReturnSlot(method, method.ControlFlowGraph!, callInstruction, homeMap, defMap, singleTargetMethod, sretSlot);
                }
            }
        }

        method.ControlFlowGraph.MergeCallBlocks();
    }

    /// <summary>
    /// Resolves calls whose address maps to more than one method by matching the receiver's known
    /// type against the candidates' declaring types. Runs inside the type/field fixpoint and so
    /// re-fires as receivers become typed - a resolved call types its return value, which can type
    /// the receiver of a further call. Returns whether any call was resolved this pass.
    ///
    /// Conservative by design: it commits only when exactly one non-static candidate's declaring
    /// type matches the receiver's type. Anything still untyped or ambiguous is left for a later
    /// pass, or left unresolved - it never guesses.
    /// </summary>
    public static bool ResolveAmbiguousCalls(MethodAnalysisContext method)
    {
        var changed = false;
        var definitions = BuildLocalDefinitions(method.ControlFlowGraph!);

        foreach (var instruction in method.ControlFlowGraph!.Instructions.ToList())
        {
            if (!instruction.IsCall)
                continue;

            // A resolved call's target is a method/key-function name; only unresolved ones are still numeric.
            if (instruction.Operands[0] is not Immediate target)
                continue;

            if (!method.AppContext.MethodsByAddress.TryGetValue(target.UnsignedValue, out var candidates) || candidates.Count < 2)
                continue;

            // e.g. string.Equals and string.op_Equality, identical params, instance type, and bodies are shared
            // we can't differentiate which is being called but it doesn't matter
            if (AreInterchangeable(candidates))
            {
                var preferred = PreferredOf(candidates);
                instruction.SetOperand(0, preferred);
                preferred.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, preferred, method);
                changed = true;
                continue;
            }

            if (GetReceiver(instruction, definitions) is not { Type: { } receiverType } receiver)
                continue;

            // Prefer picking base ctor if we are a ctor
            var callerIsCtor = method.Name == ".ctor" && receiver.IsThis;

            // Handle methods with shared bodies
            var match = default(MethodAnalysisContext);

            for (var type = receiverType; type != null && match == null; type = type.BaseType)
            {
                var matches = candidates.Where(c => !c.IsStatic && IsSameType(c.DeclaringType, type)).ToList();

                if (matches.Count > 1 && callerIsCtor)
                    matches = matches.Where(c => c.Name == ".ctor").ToList();

                if (matches.Count > 1)
                    break;

                match = matches.SingleOrDefault();
            }

            // Shared empty methods folded across generic instantiations (e.g. List<T>.Enumerator::Dispose())
            if (match == null
                && candidates.All(c => !c.IsStatic && c.IsVoid && c.Parameters.Count == 0 && c.Name == candidates[0].Name))
            {
                var sharedName = candidates[0].Name;
                var defType = receiverType is GenericInstanceTypeAnalysisContext git ? git.GenericType : receiverType;
                var direct = defType.Methods.FirstOrDefault(m => !m.IsStatic && m.IsVoid && m.Parameters.Count == 0 && m.Name == sharedName);
                if (direct != null)
                {
                    match = receiverType is GenericInstanceTypeAnalysisContext instance
                        ? new ConcreteGenericMethodAnalysisContext(direct, instance.GenericArguments, [])
                        : direct;
                }
            }

            // Shared generic method bodies (e.g. List<object>::get_Item / Add shared with List<PlayerDirection>):
            // if all candidates share one non-static generic base method on receiverType's generic definition,
            // specialize directly to the concrete receiver type.
            if (match == null && SpecializeSharedGenerics)
            {
                var baseMethods = candidates
                    .Where(c => !c.IsStatic)
                    .Select(BaseMethodOf)
                    .Distinct()
                    .ToList();

                if (baseMethods is [{ } singleBase] && singleBase.GenericParameters.Count == 0)
                {
                    var ownerInstance = FindMatchingGenericInstanceInHierarchy(receiverType, singleBase.DeclaringType);
                    if (ownerInstance != null && ownerInstance.GenericArguments.Count == singleBase.DeclaringType?.GenericParameters.Count)
                    {
                        match = new ConcreteGenericMethodAnalysisContext(singleBase, ownerInstance.GenericArguments, []);
                    }
                }
            }

            if (match == null)
                continue;

            instruction.SetOperand(0, match);
            match.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, match, method);
            if (match.IsVoid && instruction.OpCode == OpCode.Call)
            {
                instruction.OpCode = OpCode.CallVoid;
                instruction.RemoveOperandAt(1);
            }
            changed = true;
        }

        return changed;
    }

    private static bool AreInterchangeable(List<MethodAnalysisContext> candidates)
    {
        var first = candidates[0];

        return candidates.All(c => c.IsStatic == first.IsStatic
            && ReferenceEquals(c.DeclaringType, first.DeclaringType)
            && ReferenceEquals(c.ReturnType, first.ReturnType)
            && c.Parameters.Count == first.Parameters.Count
            && SameParameterTypes(c, first));
    }

    private static bool SameParameterTypes(MethodAnalysisContext a, MethodAnalysisContext b)
    {
        for (var i = 0; i < a.Parameters.Count; i++)
        {
            if (!ReferenceEquals(a.Parameters[i].ParameterType, b.Parameters[i].ParameterType))
                return false;
        }

        return true;
    }

    // Prefer operators if possible
    private static MethodAnalysisContext PreferredOf(List<MethodAnalysisContext> candidates) =>
        candidates.FirstOrDefault(c => c.Name.StartsWith("op_")) ?? candidates[0];

    // The receiver ('this') of a call is the first integer-slot argument: operand 1 for CallVoid
    // (after the target), operand 2 for Call (after the target and the return value).
    // A value type receiver is passed byref, so it arrives as an AddressOf over the local.
    private static LocalVariable? GetReceiver(Instruction call, Dictionary<LocalVariable, Instruction?>? definitions = null)
    {
        var index = call.OpCode == OpCode.CallVoid ? 1 : 2;
        if (index >= call.Operands.Count)
            return null;

        var op = call.Operands[index];
        if (definitions != null && TryGetAddressedLocal(op, definitions) is { } addressedLocal)
            return addressedLocal;

        return op switch
        {
            LocalVariable local => local,
            AddressOf { Target: LocalVariable addressed } => addressed,
            _ => null
        };
    }

    // Concrete generic method contexts build their declaring type fresh rather than via the
    // GetOrCreate cache, so generic instances also need comparing structurally.
    // TODO Fix this, concrete generic methods should use GetOrCreate
    private static bool IsSameType(TypeAnalysisContext? a, TypeAnalysisContext? b)
    {
        if (ReferenceEquals(a, b))
            return true;

        if (a is not GenericInstanceTypeAnalysisContext leftInstance
            || b is not GenericInstanceTypeAnalysisContext rightInstance
            || !ReferenceEquals(leftInstance.GenericType, rightInstance.GenericType)
            || leftInstance.GenericArguments.Count != rightInstance.GenericArguments.Count)
            return false;

        for (var i = 0; i < leftInstance.GenericArguments.Count; i++)
        {
            if (!IsSameType(leftInstance.GenericArguments[i], rightInstance.GenericArguments[i]))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Resolves any Call (theoretically should always be a CallVoid) target directly after a Newobj to a constructor call.
    /// </summary>
    public static bool ResolveConstructorCalls(MethodAnalysisContext method)
    {
        var definitions = new Dictionary<LocalVariable, Instruction>();
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
            if (instruction.Destination is LocalVariable definition)
                definitions[definition] = instruction;

        var changed = false;

        foreach (var instruction in method.ControlFlowGraph.Instructions.ToList())
        {
            if (!instruction.IsCall || instruction.Operands[0] is not Immediate callTarget)
                continue;

            if (!method.AppContext.MethodsByAddress.TryGetValue(callTarget.UnsignedValue, out var candidates))
                continue;

            if (GetReceiver(instruction) is not { } receiver || AllocatedType(receiver, definitions) is not { } allocatedType)
                continue;

            var constructor = candidates.FirstOrDefault(c => !c.IsStatic && c.Name == ".ctor" && ReferenceEquals(c.DeclaringType, allocatedType))
                              ?? FindConstructorForSharedBody(allocatedType, candidates);
            if (constructor == null)
                continue;

            instruction.SetOperand(0, constructor);
            constructor.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, constructor, method);
            changed = true;
        }

        return changed;
    }

    private static MethodAnalysisContext? FindConstructorForSharedBody(TypeAnalysisContext allocatedType, List<MethodAnalysisContext> candidates)
    {
        var candidateParamCounts = new HashSet<int>(candidates
            .Where(c => c is { IsStatic: false, Name: ".ctor" })
            .Select(c => c.Parameters.Count));

        if (candidateParamCounts.Count == 0)
            return null;

        var definition = allocatedType is GenericInstanceTypeAnalysisContext genericInstance ? genericInstance.GenericType : allocatedType;
        var matches = definition.Methods
            .Where(m => m is { IsStatic: false, Name: ".ctor" } && candidateParamCounts.Contains(m.Parameters.Count))
            .ToList();

        if (matches is not [{ } match])
            return null;

        return allocatedType is GenericInstanceTypeAnalysisContext instance
            ? new ConcreteGenericMethodAnalysisContext(match, instance.GenericArguments, [])
            : match;
    }

    // Follow SSA copies from a local back to the Newobj that produced the value
    private static TypeAnalysisContext? AllocatedType(LocalVariable local, Dictionary<LocalVariable, Instruction> definitions)
    {
        var visited = new HashSet<LocalVariable>();

        while (visited.Add(local) && definitions.TryGetValue(local, out var definition))
        {
            switch (definition.OpCode)
            {
                case OpCode.Newobj:
                    return (definition.Operands[0] as LocalVariable)?.Type;
                case OpCode.Move when definition.Operands[1] is LocalVariable source:
                    local = source;
                    continue;
            }

            break;
        }

        return null;
    }

    /// <summary>
    /// Resolves calls whose address maps to more than one method (or Unity 2022+ full generic sharing
    /// <c>_gshared</c> calls with a hidden <c>il2cppRetVal</c> return buffer) by reading the runtime
    /// <c>MethodInfo*</c> the caller passes in, if there is one.
    /// </summary>
    public static bool ResolveCallsViaMethodInfo(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph!;
        var definitions = BuildLocalDefinitions(cfg);
        var homeBlock = new Dictionary<Instruction, Block>();
        foreach (var block in cfg.Blocks)
            foreach (var ins in block.Instructions)
                homeBlock[ins] = block;

        var changed = false;

        foreach (var instruction in cfg.Instructions.ToList())
        {
            if (!instruction.IsCall)
                continue;

            if (instruction.Operands[0] is not Immediate target)
                //Already resolved
                continue;

            var firstArg = instruction.OpCode == OpCode.CallVoid ? 1 : 2;
            var hasCandidates = method.AppContext.MethodsByAddress.TryGetValue(target.UnsignedValue, out var candidates);

            if (!hasCandidates)
            {
                // Never hijack known ARM64 runtime helpers (especially GetInterfaceInvokeDataFromVTableSlowPath
                // or il2cpp_codegen_get_field_address) with a stale MethodInfo* lingering in a caller-saved register.
                if (ClassifyArm64RuntimeHelper(method.AppContext, target.UnsignedValue) != Arm64RuntimeHelperKind.None)
                    continue;

                // Some shared generic bodies aren't in the address map at all.
                // Check every MethodInfo* operand in raw slot order (ignoring stale registers and self-recursion).
                if (!TryMatchMethodInfoOperand(instruction, firstArg, null, method, definitions, out var representedMethod, out var retSlot))
                    continue;

                ApplyResolvedMethodInfoCall(method, cfg, instruction, homeBlock, definitions, representedMethod, retSlot);
                changed = true;
                continue;
            }

            if (candidates!.Count == 0)
                continue;

            if (TryMatchMethodInfoOperand(instruction, firstArg, candidates, method, definitions, out var matchedMethod, out var gsharedRetSlot))
            {
                ApplyResolvedMethodInfoCall(method, cfg, instruction, homeBlock, definitions, matchedMethod, gsharedRetSlot);
                changed = true;
                continue;
            }

            // Fallback: if this was a single-candidate deferred generic whose MethodInfo* wasn't recovered
            // as a typed operand, check direct AddressOf at expectedInt slot so it still resolves cleanly.
            if (candidates.Count == 1)
            {
                var single = candidates[0];
                var expectedInt = CountExpectedIntArgSlots(single);
                LocalVariable? fallbackRet = null;
                if (!single.IsVoid && firstArg + expectedInt < instruction.Operands.Count)
                    fallbackRet = TryGetAddressedLocal(instruction.Operands[firstArg + expectedInt], definitions);

                ApplyResolvedMethodInfoCall(method, cfg, instruction, homeBlock, definitions, single, fallbackRet);
                changed = true;
            }
        }

        return changed;
    }

    private static bool TryMatchMethodInfoOperand(
        Instruction call,
        int firstArg,
        List<MethodAnalysisContext>? candidates,
        MethodAnalysisContext caller,
        Dictionary<LocalVariable, Instruction?> definitions,
        out MethodAnalysisContext representedMethod,
        out LocalVariable? gsharedReturnSlot)
    {
        representedMethod = null!;
        gsharedReturnSlot = null;

        var callingConv = caller.AppContext.InstructionSet.CallingConventionResolver;
        var hasRawLayout = callingConv?.HasRawArgumentLayout(call, caller.AppContext) == true;

        // Scan from lowest argument slot upwards so an actual argument wins over any stale MethodInfo*
        // left behind in a higher caller-saved register (e.g. X4/X5 from an earlier call).
        MethodAnalysisContext? fallbackMatch = null;
        for (var i = firstArg; i < call.Operands.Count; i++)
        {
            if (AsMethodInfo(call.Operands[i]) is not { RepresentedMethod: { } candidateMethod })
                continue;

            if (candidates == null)
            {
                if (ReferenceEquals(candidateMethod, caller))
                    continue;
            }
            else
            {
                var representedBase = BaseMethodOf(candidateMethod);
                if (!candidates.Any(c => ReferenceEquals(BaseMethodOf(c), representedBase)))
                    continue;
            }

            var expectedInt = CountExpectedIntArgSlots(candidateMethod);
            var slotOffset = i - firstArg;

            // Check Unity 2022+ Full Generic Sharing hidden return buffer:
            //   void Method_gshared(this?, params..., void* il2cppRetVal, const RuntimeMethod* method)
            // il2cppRetVal sits right before MethodInfo* at expectedInt (so MethodInfo* is at expectedInt + 1).
            if (!candidateMethod.IsVoid
                && i > firstArg
                && slotOffset == expectedInt + 1
                && TryGetAddressedLocal(call.Operands[i - 1], definitions) is { } retSlot)
            {
                representedMethod = candidateMethod;
                gsharedReturnSlot = retSlot;
                return true;
            }

            // Standard MethodInfo* slot (no hidden il2cppRetVal)
            if (slotOffset == expectedInt)
            {
                representedMethod = candidateMethod;
                gsharedReturnSlot = null;
                return true;
            }

            // Also handle non-raw-layout or MSVC shadowed-slot layouts where MethodInfo* is at the
            // total parameter count position (including float parameters and MSVC hidden buffer).
            if (!hasRawLayout || callingConv is X64CallingConventionResolver)
            {
                var hiddenBuf = callingConv?.ReturnsViaHiddenBuffer(candidateMethod) == true && callingConv is X64CallingConventionResolver ? 1 : 0;
                var totalExpected = hiddenBuf + (candidateMethod.IsStatic ? 0 : 1) + candidateMethod.Parameters.Count;
                if (slotOffset == totalExpected)
                {
                    representedMethod = candidateMethod;
                    gsharedReturnSlot = null;
                    return true;
                }

                if (!candidateMethod.IsVoid && i > firstArg && slotOffset == totalExpected + 1
                    && TryGetAddressedLocal(call.Operands[i - 1], definitions) is { } retSlotShadow)
                {
                    representedMethod = candidateMethod;
                    gsharedReturnSlot = retSlotShadow;
                    return true;
                }
            }

            if (candidates != null && fallbackMatch == null)
                fallbackMatch = candidateMethod;
        }

        if (fallbackMatch != null)
        {
            representedMethod = fallbackMatch;
            gsharedReturnSlot = null;
            return true;
        }

        return false;
    }

    private static int CountExpectedIntArgSlots(MethodAnalysisContext target)
    {
        var callingConv = target.AppContext.InstructionSet.CallingConventionResolver;
        var slots = target.IsStatic ? 0 : 1;

        var baseParams = target is ConcreteGenericMethodAnalysisContext concrete
            ? concrete.BaseMethodContext.Parameters
            : null;

        if (callingConv is Arm64CallingConventionResolver)
        {
            for (var i = 0; i < target.Parameters.Count; i++)
            {
                // In Full Generic Sharing, parameters whose open type is a generic parameter are passed by pointer in an X register.
                if (baseParams != null && i < baseParams.Count
                    && baseParams[i].ParameterType is GenericParameterTypeAnalysisContext)
                {
                    slots += 1;
                    continue;
                }

                var (isFloat, regCount) = Arm64CallingConventionResolver.ClassifyTypeRegisters(target.Parameters[i].ParameterType);
                if (!isFloat)
                    slots += System.Math.Max(1, regCount);
            }

            return slots;
        }

        // Default (x64 MSVC shadowed slots): every parameter consumes one slot
        if (callingConv?.ReturnsViaHiddenBuffer(target) == true)
            slots += 1;

        slots += target.Parameters.Count;
        return slots;
    }

    private static void ApplyResolvedMethodInfoCall(
        MethodAnalysisContext caller,
        ISILControlFlowGraph cfg,
        Instruction instruction,
        Dictionary<Instruction, Block> homeBlock,
        Dictionary<LocalVariable, Instruction?> definitions,
        MethodAnalysisContext resolved,
        LocalVariable? gsharedReturnSlot)
    {
        instruction.SetOperand(0, resolved);
        homeBlock.TryGetValue(instruction, out var callBlk);
        resolved.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, resolved, caller, callBlk);

        if (resolved.IsVoid)
        {
            if (instruction.OpCode == OpCode.Call)
            {
                instruction.OpCode = OpCode.CallVoid;
                instruction.RemoveOperandAt(1);
            }
            return;
        }

        if (gsharedReturnSlot == null
            && resolved.AppContext.InstructionSet.CallingConventionResolver is Arm64CallingConventionResolver armCc
            && armCc.ReturnsViaHiddenBuffer(resolved))
        {
            gsharedReturnSlot = instruction.Arm64HiddenReturnSlot
                                ?? (homeBlock.TryGetValue(instruction, out var sretBlock)
                                    ? FindPrecedingArm64SretSlot(sretBlock, instruction, definitions)
                                    : null);
        }

        if (gsharedReturnSlot == null)
            return;

        BindHiddenReturnSlot(caller, cfg, instruction, homeBlock, definitions, resolved, gsharedReturnSlot);
    }

    /// <summary>
    /// Scans ARM64 calls right after SSA local creation (before the first <see cref="DeadCodeEliminator"/> pass)
    /// and preserves any preceding <c>Move X8, AddressOf(stackSlot)</c> on <see cref="Instruction.Arm64HiddenReturnSlot"/>.
    /// </summary>
    public static void CaptureArm64HiddenReturnSlots(MethodAnalysisContext method)
    {
        if (method.AppContext.InstructionSet.CallingConventionResolver is not Arm64CallingConventionResolver)
            return;

        var cfg = method.ControlFlowGraph;
        if (cfg == null)
            return;

        var definitions = BuildLocalDefinitions(cfg);
        foreach (var block in cfg.Blocks)
        {
            for (var i = 0; i < block.Instructions.Count; i++)
            {
                var ins = block.Instructions[i];
                if (!ins.IsCall && ins.OpCode is not (OpCode.IndirectCall or OpCode.IndirectJump))
                    continue;

                if (FindPrecedingArm64SretSlot(block, ins, definitions) is { } slot)
                    ins.Arm64HiddenReturnSlot = slot;
            }
        }
    }

    private static LocalVariable? FindPrecedingArm64SretSlot(
        Block callBlock,
        Instruction callInstruction,
        Dictionary<LocalVariable, Instruction?> definitions)
    {
        var currentBlock = callBlock;
        var startIndex = callBlock.Instructions.IndexOf(callInstruction) - 1;
        var remaining = 16;

        while (currentBlock != null && remaining > 0)
        {
            for (var i = startIndex; i >= 0 && remaining > 0; i--, remaining--)
            {
                var ins = currentBlock.Instructions[i];
                if (ins.IsCall || ins.OpCode is OpCode.IndirectCall or OpCode.IndirectJump)
                    return null;

                if (ins.OpCode == OpCode.Move
                    && ins.Operands is [LocalVariable dst, var src]
                    && IsArm64X8Register(dst.Register.Name))
                {
                    return TryGetAddressedLocal(src, definitions);
                }
            }

            if (currentBlock.Predecessors.Count != 1)
                break;

            var pred = currentBlock.Predecessors[0];
            if (pred == currentBlock || pred == callBlock)
                break;

            currentBlock = pred;
            startIndex = currentBlock.Instructions.Count - 1;
        }

        return null;
    }

    private static bool IsArm64X8Register(string? name) =>
        name != null && (name == "X8" || name.StartsWith("X8_", System.StringComparison.Ordinal));

    private static void BindHiddenReturnSlot(
        MethodAnalysisContext caller,
        ISILControlFlowGraph cfg,
        Instruction instruction,
        Dictionary<Instruction, Block> homeBlock,
        Dictionary<LocalVariable, Instruction?> definitions,
        MethodAnalysisContext resolved,
        LocalVariable gsharedReturnSlot)
    {
        // Bind the _gshared / AAPCS64 X8 hidden return buffer (`&retSlot`) as the Call's destination local.
        // If the same stack slot SSA local was already defined by an earlier call with a different type,
        // allocate a fresh local and rewrite dominated subsequent uses of retSlot to the fresh local.
        LocalVariable targetRet = gsharedReturnSlot;
        var needsFreshLocal = (gsharedReturnSlot.Type != null && !IsSameType(gsharedReturnSlot.Type, resolved.ReturnType))
                              || (definitions.TryGetValue(gsharedReturnSlot, out var existingDef)
                                  && existingDef != null
                                  && existingDef.IsCall);

        if (needsFreshLocal && homeBlock.TryGetValue(instruction, out var callBlock))
        {
            targetRet = new LocalVariable($"{gsharedReturnSlot.Name}_r{instruction.Index}", gsharedReturnSlot.Register)
            {
                Type = resolved.ReturnType
            };
            caller.Locals.Add(targetRet);
            RewriteDominatedSlotUses(cfg, callBlock, instruction, gsharedReturnSlot, targetRet);
        }
        else
        {
            if (gsharedReturnSlot.Type == null)
                gsharedReturnSlot.Type = resolved.ReturnType;

            // Drop dead `Move retSlot, 0` zero-initializer immediately preceding the call in the same block
            if (homeBlock.TryGetValue(instruction, out var blk))
            {
                var idx = blk.Instructions.IndexOf(instruction);
                for (var prev = idx - 1; prev >= 0; prev--)
                {
                    var p = blk.Instructions[prev];
                    if (p.OpCode == OpCode.Move && p.Operands is [LocalVariable d, Immediate { Value: 0 }] && ReferenceEquals(d, gsharedReturnSlot))
                    {
                        p.OpCode = OpCode.Nop;
                        p.SetOperands();
                        break;
                    }
                    if (InstructionReferencesLocal(p, gsharedReturnSlot))
                        break;
                }
            }
        }

        if (instruction.OpCode == OpCode.CallVoid)
        {
            instruction.OpCode = OpCode.Call;
            var newOps = new List<IOperand>(instruction.Operands.Count + 1) { instruction.Operands[0], targetRet };
            newOps.AddRange(instruction.Operands.Skip(1));
            instruction.SetOperands(newOps);
        }
        else
        {
            instruction.SetOperand(1, targetRet);
        }

        definitions[targetRet] = instruction;

        // Unify dominated uses of sibling SSA versions of the same physical stack slot (e.g. `stack_-48_v4`
        // passed to Enumerator.MoveNext/Dispose after GetEnumerator wrote `stack_-48_v1`), stopping if the
        // stack slot is genuinely overwritten by another instruction.
        if (homeBlock.TryGetValue(instruction, out var unifyBlock)
            && BaseStackSlotName(targetRet.Register.Name) is { } baseSlotName)
        {
            UnifyDominatedStackSlotVersions(cfg, unifyBlock, instruction, baseSlotName, targetRet);
        }
    }

    private static string? BaseStackSlotName(string? regName)
    {
        if (string.IsNullOrEmpty(regName) || !regName!.StartsWith("stack_", System.StringComparison.Ordinal))
            return null;
        var vIdx = regName.IndexOf("_v", System.StringComparison.Ordinal);
        return vIdx >= 0 ? regName.Substring(0, vIdx) : regName;
    }

    private static void UnifyDominatedStackSlotVersions(
        ISILControlFlowGraph cfg,
        Block callBlock,
        Instruction callInstruction,
        string baseSlotName,
        LocalVariable targetRet)
    {
        bool IsSiblingSlot(LocalVariable lv) =>
            !ReferenceEquals(lv, targetRet) && BaseStackSlotName(lv.Register.Name) == baseSlotName;

        bool RedefinesSlot(Instruction ins) =>
            ins.OpCode is not (OpCode.Phi or OpCode.Nop)
            && ins.Destination is LocalVariable d
            && BaseStackSlotName(d.Register.Name) == baseSlotName;

        void ReplaceSiblings(Instruction ins)
        {
            if (ins.OpCode is OpCode.Phi or OpCode.Nop)
                return;
            var dest = ins.Destination;
            for (var i = 0; i < ins.Operands.Count; i++)
            {
                switch (ins.Operands[i])
                {
                    case LocalVariable lv when !ReferenceEquals(lv, dest) && IsSiblingSlot(lv):
                        ins.SetOperand(i, targetRet);
                        break;
                    case AddressOf { Target: LocalVariable alv } when IsSiblingSlot(alv):
                        ins.SetOperand(i, new AddressOf(targetRet));
                        break;
                }
            }
        }

        var domInfo = new DominatorInfo(cfg);
        var callIdx = callBlock.Instructions.IndexOf(callInstruction);

        for (var i = callIdx + 1; i < callBlock.Instructions.Count; i++)
        {
            var ins = callBlock.Instructions[i];
            if (RedefinesSlot(ins))
                return;
            ReplaceSiblings(ins);
        }

        var visited = new HashSet<Block> { callBlock };
        var queue = new Queue<Block>();
        foreach (var succ in callBlock.Successors)
            if (domInfo.Dominates(callBlock, succ) && visited.Add(succ))
                queue.Enqueue(succ);

        while (queue.Count > 0)
        {
            var blk = queue.Dequeue();
            var killed = false;
            foreach (var ins in blk.Instructions)
            {
                if (RedefinesSlot(ins))
                {
                    killed = true;
                    break;
                }
                ReplaceSiblings(ins);
            }

            if (killed)
                continue;

            foreach (var succ in blk.Successors)
                if (domInfo.Dominates(callBlock, succ) && visited.Add(succ))
                    queue.Enqueue(succ);
        }
    }

    private static void RewriteDominatedSlotUses(
        ISILControlFlowGraph cfg,
        Block callBlock,
        Instruction callInstruction,
        LocalVariable oldLocal,
        LocalVariable newLocal)
    {
        var domInfo = new DominatorInfo(cfg);
        var callIdx = callBlock.Instructions.IndexOf(callInstruction);

        // Rewrite remaining instructions in callBlock after the call until oldLocal is redefined
        var redefinedInCallBlock = false;
        for (var i = callIdx + 1; i < callBlock.Instructions.Count; i++)
        {
            var ins = callBlock.Instructions[i];
            if (ReferenceEquals(ins.Destination, oldLocal))
            {
                redefinedInCallBlock = true;
                break;
            }
            ReplaceLocalUses(ins, oldLocal, newLocal);
        }

        if (redefinedInCallBlock)
            return;

        // BFS into blocks strictly dominated by callBlock, stopping along any path where oldLocal is redefined
        var visited = new HashSet<Block> { callBlock };
        var queue = new Queue<Block>();
        foreach (var succ in callBlock.Successors)
            if (domInfo.Dominates(callBlock, succ) && visited.Add(succ))
                queue.Enqueue(succ);

        while (queue.Count > 0)
        {
            var blk = queue.Dequeue();
            var killed = false;
            foreach (var ins in blk.Instructions)
            {
                if (ReferenceEquals(ins.Destination, oldLocal))
                {
                    killed = true;
                    break;
                }
                ReplaceLocalUses(ins, oldLocal, newLocal);
            }

            if (killed)
                continue;

            foreach (var succ in blk.Successors)
                if (domInfo.Dominates(callBlock, succ) && visited.Add(succ))
                    queue.Enqueue(succ);
        }
    }

    private static void ReplaceLocalUses(Instruction instruction, LocalVariable oldLocal, LocalVariable newLocal)
    {
        var dest = instruction.Destination;
        for (var i = 0; i < instruction.Operands.Count; i++)
        {
            var op = instruction.Operands[i];
            if (ReferenceEquals(op, dest))
                continue;

            switch (op)
            {
                case LocalVariable local when ReferenceEquals(local, oldLocal):
                    instruction.SetOperand(i, newLocal);
                    break;
                case AddressOf { Target: LocalVariable addressed } when ReferenceEquals(addressed, oldLocal):
                    instruction.SetOperand(i, new AddressOf(newLocal));
                    break;
                case MemoryOperand memory:
                    var memChanged = false;
                    if (ReferenceEquals(memory.Base, oldLocal))
                    {
                        memory.Base = newLocal;
                        memChanged = true;
                    }
                    if (ReferenceEquals(memory.Index, oldLocal))
                    {
                        memory.Index = newLocal;
                        memChanged = true;
                    }
                    if (memChanged)
                        instruction.SetOperand(i, memory);
                    break;
                case FieldReference field when ReferenceEquals(field.Local, oldLocal):
                    field.Local = newLocal;
                    break;
            }
        }
    }

    private static bool InstructionReferencesLocal(Instruction instruction, LocalVariable local)
    {
        foreach (var op in instruction.Operands)
        {
            switch (op)
            {
                case LocalVariable l when ReferenceEquals(l, local):
                case AddressOf { Target: LocalVariable a } when ReferenceEquals(a, local):
                case FieldReference { Local: LocalVariable f } when ReferenceEquals(f, local):
                    return true;
                case MemoryOperand m when ReferenceEquals(m.Base, local) || ReferenceEquals(m.Index, local):
                    return true;
            }
        }
        return false;
    }

    // Fold a stack result copied in full into the incoming X8 buffer. At this stage the
    // native transfer widths and stack offsets are still available, before field typing.
    public static void RecoverCopiedArm64Returns(MethodAnalysisContext method)
    {
        if (method.AppContext.InstructionSet.CallingConventionResolver is not Arm64CallingConventionResolver abi
            || !abi.ReturnsViaHiddenBuffer(method) || method.ControlFlowGraph is not { } cfg)
            return;

        var hidden = method.Locals.FirstOrDefault(l => l.Register.Name == "X8" && l.Register.Version == -1);
        if (hidden == null)
            return;

        var size = TypeSizes.UnboxedSize(method.ReturnType, 8);
        var definitions = BuildLocalDefinitions(cfg);
        foreach (var block in cfg.Blocks)
        {
            if (block.Instructions.LastOrDefault() is not { OpCode: OpCode.Return })
                continue;
            var start = block.Instructions.FindLastIndex(i => i.IsCall);
            if (start < 0 || block.Instructions[start] is not { OpCode: OpCode.Call } call
                || call.Operands.Count < 2 || call.Operands[1] is not LocalVariable result
                || result.Type != method.ReturnType || call.Arm64HiddenReturnSlot != result
                || !DeadCodeEliminator.TryParseStackOffset(result.Register.Name, out var origin))
                continue;

            FoldCopiedReturn(block, start, hidden, result, size, origin, definitions);
        }
    }

    internal static void FoldCopiedReturn(Block block, int start, LocalVariable hidden, LocalVariable result,
        long size, long origin, Dictionary<LocalVariable, Instruction?> definitions)
    {
        var loads = new Dictionary<LocalVariable, (long Offset, byte Width)>();
        var stores = new List<Instruction>();
        var ranges = new SortedDictionary<long, byte>();
        for (var i = start + 1; i < block.Instructions.Count - 1; i++)
        {
            var ins = block.Instructions[i];
            if (ins.OpCode == OpCode.Nop)
                continue;
            if (ins.OpCode != OpCode.Move || ins.PairTransferBytes == 0)
            {
                return;
            }
            if (ins.Operands is [LocalVariable register, LocalVariable slot]
                && DeadCodeEliminator.TryParseStackOffset(slot.Register.Name, out var offset))
            {
                loads[register] = (offset - origin, ins.PairTransferBytes);
                continue;
            }
            if (ins.Operands is [MemoryOperand { Base: LocalVariable ptr, Index: null } address, LocalVariable value]
                && loads.TryGetValue(value, out var source) && source.Width == ins.PairTransferBytes
                && address.Addend == source.Offset && !ranges.ContainsKey(source.Offset))
            {
                var visited = new HashSet<LocalVariable>();
                while (ptr != hidden && visited.Add(ptr) && definitions.TryGetValue(ptr, out var def)
                    && def is { OpCode: OpCode.Move } && def.Operands[1] is LocalVariable alias)
                    ptr = alias;
                if (ptr == hidden)
                {
                    stores.Add(ins);
                    ranges.Add(source.Offset, source.Width);
                    continue;
                }
            }
            return;
        }
        long covered = 0;
        foreach (var range in ranges)
        {
            if (range.Key != covered)
                return;
            covered += range.Value;
        }
        if (covered != size || covered == 0)
            return;

        block.Instructions[^1].SetOperand(0, result);
        foreach (var ins in stores)
        {
            ins.OpCode = OpCode.Nop;
            ins.SetOperands();
        }
    }

    private static Dictionary<LocalVariable, Instruction?> BuildLocalDefinitions(ISILControlFlowGraph cfg)
    {
        var defs = new Dictionary<LocalVariable, Instruction?>();
        foreach (var ins in cfg.Instructions)
            if (ins.Destination is LocalVariable dst)
                defs[dst] = defs.ContainsKey(dst) ? null : ins;
        return defs;
    }

    private static LocalVariable? TryGetAddressedLocal(IOperand operand, Dictionary<LocalVariable, Instruction?> definitions)
    {
        if (operand is AddressOf { Target: LocalVariable direct })
            return direct;

        if (operand is not LocalVariable local)
            return null;

        var visited = new HashSet<LocalVariable>();
        while (visited.Add(local) && definitions.TryGetValue(local, out var def) && def != null)
        {
            if (def.OpCode == OpCode.Move && def.Operands.Count >= 2)
            {
                if (def.Operands[1] is AddressOf { Target: LocalVariable target })
                    return target;
                if (def.Operands[1] is LocalVariable next)
                {
                    local = next;
                    continue;
                }
            }
            break;
        }

        return null;
    }

    // Resolves virtual dispatch through <c>[klass + vtableOffset + slot * sizeof(VirtualInvokeData)]</c>
    // as long as the klass local's represented type is known. Supports both IndirectCall (BLR/CALL)
    // and IndirectJump (BR/JMP virtual tail calls).
    public static bool ResolveVirtualCalls(MethodAnalysisContext method)
    {
        var pointerSize = method.AppContext.Binary.PointerSizeBytes;
        var vtableOffset = (long)Il2CppClassUsefulOffsets.GetVtableOffset(method.AppContext.MetadataVersion, pointerSize == 4);
        var invokeDataSize = 2L * pointerSize;
        var changed = false;

        var loads = new Dictionary<LocalVariable, MemoryOperand>();
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode == OpCode.Move
                && instruction.Operands[0] is LocalVariable destination
                && instruction.Operands[1] is MemoryOperand { Index: null, Scale: 0 } load)
                loads[destination] = load;
        }

        foreach (var block in method.ControlFlowGraph.Blocks.ToList())
        {
            foreach (var instruction in block.Instructions.ToList())
            {
                if (instruction.OpCode is not (OpCode.IndirectCall or OpCode.IndirectJump))
                    continue;

                if (SlotLoad(instruction.Operands[0]) is not { } target
                    || target.Base is not LocalVariable { Type: RuntimeClassTypeAnalysisContext { RepresentedType: { } receiverType } } klassLocal)
                    continue;

                var offset = target.Addend - vtableOffset;
                if (offset < 0 || offset % invokeDataSize != 0)
                    continue;

                var slot = (int)(offset / invokeDataSize);
                if (ResolveVTableSlot(method.AppContext, receiverType, slot) is not { } resolved)
                    continue;

                var assembly = resolved.DeclaringType?.DeclaringAssembly ?? method.DeclaringType?.DeclaringAssembly;
                var isTailCall = instruction.OpCode == OpCode.IndirectJump;

                RewriteIndirectToCall(method, instruction, block, resolved, isTailCall);

                // the MethodInfo field is also the same method, name it, for cleanliness and so it can
                // serve as a hidden final parameter if needed
                for (var i = 1; i < instruction.Operands.Count && assembly != null; i++)
                {
                    if (SlotLoad(instruction.Operands[i]) is { } methodInfoLoad
                        && ReferenceEquals(methodInfoLoad.Base, klassLocal)
                        && methodInfoLoad.Addend == target.Addend + pointerSize)
                        instruction.SetOperand(i, new RuntimeMethodInfoAnalysisContext(resolved, assembly));
                }

                changed = true;
            }
        }

        return changed;

        MemoryOperand? SlotLoad(IOperand operand) => operand switch
        {
            MemoryOperand { Index: null, Scale: 0 } inlined => inlined,
            LocalVariable local when loads.TryGetValue(local, out var load) => load,
            _ => null
        };
    }

    /// <summary>
    /// Resolves a call (or tail call) made through a MethodInfo*. The runtime struct begins with the method's native
    /// entry point (MethodInfo::methodPointer at offset 0 - see the il2cpp runtime source), so calling
    /// through [methodInfo] is just a call to the method that MethodInfo names, which metadata-usage
    /// resolution has already attached to the local as its type. Runs inside the type/field fixpoint,
    /// so it re-fires as more locals become MethodInfo-typed.
    /// </summary>
    public static bool ResolveMethodInfoCalls(MethodAnalysisContext method)
    {
        var pointerSize = method.AppContext.Binary.PointerSizeBytes;
        var shiftBits = pointerSize == 4 ? 3L : 4L;
        var vtableOffset = (long)Il2CppClassUsefulOffsets.GetVtableOffset(method.AppContext.MetadataVersion, pointerSize == 4);

        var loads = new Dictionary<LocalVariable, MemoryOperand>();
        var defs = new Dictionary<LocalVariable, Instruction?>();
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.Destination is LocalVariable dst)
                defs[dst] = defs.ContainsKey(dst) ? null : instruction;
            if (instruction.ImplicitDefinition != null && KeyFunctionRecovery.ImplicitResultLocal(instruction, method) is { } impDst)
                defs[impDst] = defs.ContainsKey(impDst) ? null : instruction;

            if (instruction is { OpCode: OpCode.Move, Operands: [LocalVariable destination, MemoryOperand { Index: null, Scale: 0 } load] })
                loads[destination] = load;
        }

        var changed = false;
        var deadHelperCalls = new List<(Instruction CallIns, LocalVariable ResultLocal)>();

        foreach (var block in method.ControlFlowGraph.Blocks.ToList())
        {
            foreach (var instruction in block.Instructions.ToList())
            {
                if (instruction.OpCode is not (OpCode.IndirectCall or OpCode.IndirectJump))
                    continue;

                Instruction? helperCallToDrop = null;
                LocalVariable? helperResultLocal = null;

                var resolved = CalledThroughMethodInfo(instruction.Operands[0], 0);
                if (resolved == null)
                    resolved = TryResolveGenericVirtualDispatch(instruction.Operands[0], out helperCallToDrop, out helperResultLocal);

                if (resolved == null)
                    continue;

                var isTailCall = instruction.OpCode == OpCode.IndirectJump;
                RewriteIndirectToCall(method, instruction, block, resolved, isTailCall);
                if (helperCallToDrop != null && helperResultLocal != null)
                    deadHelperCalls.Add((helperCallToDrop, helperResultLocal));
                changed = true;
            }
        }

        // Drop dead `il2cpp_codegen_get_generic_virtual_method(vtableMethod, rgctxMethod)` helper calls
        // once all downstream IndirectCall/IndirectJump consumers have been rewritten.
        foreach (var (helperCall, helperRes) in deadHelperCalls)
        {
            if (helperCall.OpCode == OpCode.Nop)
                continue;
            var stillUsed = false;
            foreach (var ins in method.ControlFlowGraph.Instructions)
            {
                if (ReferenceEquals(ins, helperCall) || ins.OpCode == OpCode.Nop)
                    continue;
                if (InstructionReferencesLocal(ins, helperRes))
                {
                    stillUsed = true;
                    break;
                }
            }
            if (!stillUsed)
            {
                helperCall.OpCode = OpCode.Nop;
                helperCall.SetOperands();
                helperCall.ImplicitDefinition = null;
            }
        }

        return changed;

        MethodAnalysisContext? CalledThroughMethodInfo(IOperand operand, int depth)
        {
            if (depth > 4)
                return null;

            return operand switch
            {
                // Offset 0 = MethodInfo::methodPointer; offset +pointerSize = MethodInfo::virtualMethodPointer (Unity 2021.2+)
                MemoryOperand { Index: null, Scale: 0, Addend: var addend, Base: LocalVariable { Type: RuntimeMethodInfoAnalysisContext { RepresentedMethod: { } represented } } }
                    when addend == 0 || addend == pointerSize => represented,
                LocalVariable { Type: RuntimeMethodInfoAnalysisContext { RepresentedMethod: { } direct } } => direct,
                LocalVariable local when loads.TryGetValue(local, out var load) => CalledThroughMethodInfo(load, depth + 1),
                _ => null,
            };
        }

        // Recovers IL2CPP GenericVirtualMethodInvoker dispatch (e.g. ES3Reader::Read<T>(ES3Type)):
        //   mi     = RuntimeMethodInfoAnalysisContext(M)             // from RGCTX or metadata usage
        //   slot   = [mi + slotOff]                                  // MethodInfo::slot (0x48/0x50)
        //   vtSlot = [obj] + (slot << 4)                             // klass + (slot * sizeof(VirtualInvokeData))
        //   vtMi   = [vtSlot + vtableOffset + ptrSize]               // klass->vtable[slot].method (e.g. +0x140)
        //   resMi  = get_generic_virtual_method(vtMi, mi) or Move    // helper call or rewritten Move
        //   ptr    = [resMi + 0 or ptrSize]                          // methodPointer / virtualMethodPointer
        //   IndirectCall/IndirectJump ptr, obj, args...
        MethodAnalysisContext? TryResolveGenericVirtualDispatch(
            IOperand targetOperand,
            out Instruction? helperCall,
            out LocalVariable? helperResult)
        {
            helperCall = null;
            helperResult = null;

            MemoryOperand? ptrLoad = targetOperand switch
            {
                MemoryOperand { Index: null, Scale: 0 } m => m,
                LocalVariable lv when loads.TryGetValue(lv, out var m) => m,
                _ => null,
            };
            if (ptrLoad is not { Base: LocalVariable resMiLocal, Addend: var ptrOff }
                || (ptrOff != 0 && ptrOff != pointerSize))
                return null;

            // Chase simple copies from resMiLocal to either a helper Call(vtMi, rgctxMi) or a vtable MemoryOperand load.
            LocalVariable cur = resMiLocal;
            for (var step = 0; step < 4; step++)
            {
                if (!defs.TryGetValue(cur, out var def) || def == null)
                    break;

                if (def.OpCode == OpCode.Move && def.Operands is [_, LocalVariable copySrc])
                {
                    cur = copySrc;
                    continue;
                }

                // Case A: Unresolved 2-arg helper call `il2cpp_codegen_get_generic_virtual_method(vtMi, rgctxMi)`
                if (def.OpCode is OpCode.Call or OpCode.CallVoid && def.Operands.Count >= 3)
                {
                    var argStart = def.OpCode == OpCode.Call ? 2 : 1;
                    if (def.Operands.Count >= argStart + 2)
                    {
                        var arg0 = def.Operands[argStart];
                        var arg1 = def.Operands[argStart + 1];
                        if (ExtractRepresentedMethod(arg1) is { } repFromHelper
                            && (ExtractVTableSlotMethod(arg0) == repFromHelper || IsVTableSlotLoad(arg0)))
                        {
                            helperCall = def;
                            helperResult = cur;
                            return repFromHelper;
                        }
                    }
                    break;
                }

                // Case B: Direct vtable entry load (e.g. after RewriteUnguardedInits turned helper into Move)
                if (def.OpCode == OpCode.Move && def.Operands is [_, MemoryOperand { Index: null, Scale: 0 } vtMem])
                    return ExtractMethodFromVTableMemory(vtMem);

                break;
            }

            return null;
        }

        MethodAnalysisContext? ExtractRepresentedMethod(IOperand op)
        {
            IOperand cur = op;
            for (var i = 0; i < 4; i++)
            {
                if (cur is RuntimeMethodInfoAnalysisContext { RepresentedMethod: { } direct })
                    return direct;
                if (cur is LocalVariable { Type: RuntimeMethodInfoAnalysisContext { RepresentedMethod: { } typed } })
                    return typed;
                if (cur is LocalVariable lv && defs.TryGetValue(lv, out var def) && def is { OpCode: OpCode.Move, Operands: [_, var src] })
                {
                    cur = src;
                    continue;
                }
                break;
            }
            return null;
        }

        bool IsVTableSlotLoad(IOperand op)
        {
            if (op is LocalVariable lv && loads.TryGetValue(lv, out var mem))
                return IsValidVTableMethodOffset(mem.Addend);
            return false;
        }

        MethodAnalysisContext? ExtractVTableSlotMethod(IOperand op)
        {
            if (op is LocalVariable lv && loads.TryGetValue(lv, out var mem))
                return ExtractMethodFromVTableMemory(mem);
            return null;
        }

        bool IsValidVTableMethodOffset(long off) =>
            off == pointerSize
            || off == vtableOffset
            || off == vtableOffset + pointerSize
            || (off >= 0x120 && off <= 0x160 && off % pointerSize == 0);

        MethodAnalysisContext? ExtractMethodFromVTableMemory(MemoryOperand vtMem)
        {
            if (!IsValidVTableMethodOffset(vtMem.Addend) || vtMem.Base is not LocalVariable vtBase)
                return null;

            if (!defs.TryGetValue(vtBase, out var addDef) || addDef == null || addDef.OpCode != OpCode.Add || addDef.Operands.Count < 3)
                return null;

            // Match either operand of Add(klassExpr, slotShiftExpr)
            return ExtractMethodFromSlotShift(addDef.Operands[1])
                   ?? ExtractMethodFromSlotShift(addDef.Operands[2]);
        }

        MethodAnalysisContext? ExtractMethodFromSlotShift(IOperand op)
        {
            var cur = op;
            for (var i = 0; i < 3; i++)
            {
                if (cur is not LocalVariable lv || !defs.TryGetValue(lv, out var def) || def == null)
                    return null;

                if (def.OpCode == OpCode.Move && def.Operands.Count >= 2)
                {
                    cur = def.Operands[1];
                    continue;
                }

                // Form: (slot << 4) + vtableOffset on x64
                if (def.OpCode == OpCode.Add && def.Operands.Count >= 3)
                {
                    if (def.Operands[2] is Immediate imm && IsValidVTableMethodOffset(imm.Value))
                    {
                        cur = def.Operands[1];
                        continue;
                    }
                    if (def.Operands[1] is Immediate immL && IsValidVTableMethodOffset(immL.Value))
                    {
                        cur = def.Operands[2];
                        continue;
                    }
                }

                IOperand? slotOperand = null;
                if (def.OpCode == OpCode.ShiftLeft && def.Operands is [_, var shSrc, Immediate { Value: var bits }] && bits == shiftBits)
                    slotOperand = shSrc;
                else if (def.OpCode == OpCode.Multiply && def.Operands is [_, var mSrc, Immediate { Value: var mul }] && mul == (1L << (int)shiftBits))
                    slotOperand = mSrc;

                if (slotOperand == null)
                    return null;

                MemoryOperand? slotMem = slotOperand switch
                {
                    MemoryOperand { Index: null, Scale: 0 } directMem => directMem,
                    LocalVariable slotLv when loads.TryGetValue(slotLv, out var loadedMem) => loadedMem,
                    _ => null,
                };

                // MethodInfo::slot sits around 0x48..0x58 on 64-bit (0x24..0x38 on 32-bit)
                if (slotMem is { Base: LocalVariable miLocal, Addend: >= 0x20 and <= 0x68 })
                    return ExtractRepresentedMethod(miLocal);

                return null;
            }
            return null;
        }
    }

    private static void RewriteIndirectToCall(MethodAnalysisContext caller, Instruction instruction, Block block, MethodAnalysisContext resolved, bool isTailCall)
    {
        var callingConventions = resolved.AppContext.InstructionSet.CallingConventionResolver;

        if (!isTailCall)
        {
            instruction.OpCode = OpCode.Call; // same operand layout as IndirectCall, and we've resolved it now
            instruction.SetOperand(0, resolved);
            callingConventions?.RemapRawArguments(instruction, resolved, caller, block);
            return;
        }

        // An IndirectJump's operand[1] is a stale return register placeholder rather than a real SSA dest,
        // so rebuild the operand list and append a Return instruction to close the tail-call block.
        var operands = new List<IOperand> { resolved };
        LocalVariable? tailResult = null;
        if (!resolved.IsVoid)
        {
            var retReg = callingConventions?.ReturnRegister(resolved) ?? new Register(null, "X0");
            tailResult = new LocalVariable($"vTailCall_{block.ID}_{instruction.Index}", retReg)
            {
                Type = resolved.ReturnType
            };
            caller.Locals.Add(tailResult);
            operands.Add(tailResult);
        }

        operands.AddRange(instruction.Operands.Skip(2));
        instruction.SetOperands(operands);
        instruction.OpCode = resolved.IsVoid ? OpCode.CallVoid : OpCode.Call;
        callingConventions?.RemapRawArguments(instruction, resolved, caller, block);

        var returnOperands = !caller.IsVoid && tailResult != null
            ? new List<IOperand> { tailResult }
            : [];
        block.AddInstruction(new Instruction(-1, OpCode.Return, returnOperands));
        block.CalculateBlockType();
    }

    private static MethodAnalysisContext? ResolveVTableSlot(ApplicationAnalysisContext appContext, TypeAnalysisContext type, int slot)
    {
        var definition = (type as GenericInstanceTypeAnalysisContext)?.GenericType.Definition ?? type.Definition;

        if (definition == null || slot >= definition.VtableCount)
            return null;

        if (appContext.ResolveContextForMethod(definition.VTable[slot]) is { } implementation)
            return implementation;

        // an abstract method has no implementation, try to resolve it
        for (var declarer = type; declarer != null; declarer = declarer.BaseType)
        {
            if (declarer.Methods.FirstOrDefault(m => m.Definition?.slot == slot) is { } declaration)
                return declaration;
        }

        return null;
    }

    private static MethodAnalysisContext BaseMethodOf(MethodAnalysisContext method) =>
        method is ConcreteGenericMethodAnalysisContext { BaseMethodContext: { } baseMethod } ? baseMethod : method;

    private static RuntimeMethodInfoAnalysisContext? GetMethodInfoArgument(Instruction call)
    {
        var firstArg = call.OpCode == OpCode.CallVoid ? 1 : 2;

        for (var i = call.Operands.Count - 1; i >= firstArg; i--)
        {
            if (AsMethodInfo(call.Operands[i]) is { } methodInfo)
                return methodInfo;
        }

        return null;
    }

    private static RuntimeMethodInfoAnalysisContext? AsMethodInfo(IOperand operand) =>
        operand switch
        {
            RuntimeMethodInfoAnalysisContext methodInfo => methodInfo,
            LocalVariable { Type: RuntimeMethodInfoAnalysisContext methodInfoLocal } => methodInfoLocal,
            _ => null
        };

    private static void HandleKeyFunction(ApplicationAnalysisContext appContext, Instruction instruction, ulong target, BaseKeyFunctionAddresses kFA)
    {
        var method = "";
        if (target == kFA.il2cpp_codegen_initialize_method || target == kFA.il2cpp_codegen_initialize_runtime_metadata)
        {
            if (appContext.MetadataVersion < 27)
            {
                method = nameof(kFA.il2cpp_codegen_initialize_method);
            }
            else
            {
                method = nameof(kFA.il2cpp_codegen_initialize_runtime_metadata);
            }
        }
        else
        {
            var pairs = kFA.Pairs.ToList();
            var key = pairs.FirstOrDefault(pair => pair.Value == target).Key;
            if (key == null)
                return;
            method = key;
        }

        if (method != "")
        {
            instruction.SetOperand(0, new StringLiteral(method));
        }
    }

    // Because of il2cpp fields (like cctor_finished_or_no_cctor) [local @ reg+offset] sometimes can't be resolved, but this works for now
    private static void ResolveGetter(MethodAnalysisContext method)
    {
        if (!method.Name.StartsWith("get_"))
            return;

        // Default get: Return [this @ reg+offset]
        var instructions = method.ControlFlowGraph!.Instructions;
        if (instructions.Count == 1)
        {
            var instr = instructions[0];

            if (instr.OpCode != OpCode.Return
                || instr.Operands.Count < 1
                || instr.Operands[0] is not MemoryOperand memory
                || memory.Index != null || memory.Scale != 0
                || memory.Base is not LocalVariable local)
                return;

            var fieldName = $"<{method.Name[4..]}>k__BackingField";

            var field = method.DeclaringType!.Fields.Find(f => f.Name == fieldName);
            if (field == null)
                return;

            instr.SetOperand(0, new FieldReference(field, local, (int)memory.Addend));
        }
    }


    /// <summary>
    /// The object header an il2cpp field offset on a value type carries when the metadata measures it
    /// from the boxed form. See <see cref="RawNestedOffsets"/>: this binary's does not.
    /// </summary>
    private const long ValueTypeHeaderSize = 0x10;

    private const int MaxNestingDepth = 8;

    // This binary's metadata measures a value type's field offsets from the value itself, not from its
    // boxed form: UIAnchor.min is 0x0 and max 0x8, Vector2.x is 0x0 and y 0x4, Quantum.Shape3D._type is
    // 0x0. It is also what the exact match above relies on - [buffer+0] only finds min because min is
    // recorded at 0. Descending with the header added therefore looks 0x10 past the field the
    // instruction meant: [buffer+4] over a Vector2 hunts for offset 0x14, finds nothing, and the store
    // is dropped, which is every Rewired.UI.UIAnchor getter. Where the struct is wide enough for 0x10 to
    // hit something the answer is a wrong field instead - Shape3D+0x10 is LocalTransform.Position.Y, and
    // the shifted walk calls it LocalTransform.Rotation.
    //
    // The unshifted walk is tried first and the shifted one only if it finds nothing, so no offset that
    // resolves today stops resolving, and a binary whose metadata really is boxed-relative keeps
    // working. CPP2IL_NESTED_RAW=1 il porneste; deocamdata e OPRIT implicit.
    //
    // Masurat singur: 13.118 fata de 13.229, adica -111 metode STRICT, pentru +78 fara marker. Costul e
    // aproape in intregime o familie, CS0029, si mereu aceeasi forma: structura exterioara acolo unde
    // trebuia campul care o incepe, sau invers - AssetGuid contra AssetObjectIdentifier de 74 de ori,
    // Vector3 sau Vector2 contra float de 61. Offset-ul se rezolva acum corect; ce lipseste e coborarea
    // in campul care incepe structura pe calea de CITIRE, adica oglinda a ceea ce ScalarFieldStore face
    // deja pentru scriere. Pana atunci logica recuperata nu se plateste, fiindca nu compileaza.
    private static readonly bool RawNestedOffsets = System.Environment.GetEnvironmentVariable("CPP2IL_NESTED_RAW") == "1";

    /// <summary>
    /// Scoate antetul din cautarea pe baze byref, FARA sa atinga coborarea in campuri imbricate. Oprit
    /// implicit, deci nu schimba nimic pana nu se cere anume: CPP2IL_BYREF_RAW=1.
    /// </summary>
    /// <remarks>
    /// Exista ca sa se poata masura separat. CPP2IL_NESTED_RAW le schimba pe amandoua deodata, iar
    /// masuratoarea de -111 metode STRICT le-a amestecat, desi sunt doua lucruri diferite.
    ///
    /// Dovada ca deplasarea e gresita pe byref, numarata pe cele 150 de dll-uri: dintre marcajele cu baza
    /// `Tip&amp;`, 311 s-ar lega de un camp cu ofsetul BRUT si numai 8 cu ofsetul deplasat cu 0x10. Formele
    /// sunt si ele limpezi - `UnityEngine.Vector3&amp;+0x8` este `z`, iar Vector3 are 12 octeti, deci cu
    /// antetul adaugat s-ar cauta ofsetul 0x18, dincolo de structura. Tabela de campuri spune acelasi
    /// lucru mai general: pe 1.780 de structuri primul camp incepe la 0x0, in timp ce pe 2.875 de clase
    /// incepe la 0x10. Ofsetul unei clase poarta deja antetul; al unei structuri nu.
    /// </remarks>
    private static readonly bool ByRefRawOffsets = System.Environment.GetEnvironmentVariable("CPP2IL_BYREF_RAW") == "1";

    // Detects whether a value type's metadata field offsets are 0-based (starting at 0x0) rather than
    // boxed-relative (starting at sizeof(Il2CppObject)). When the struct itself has an instance field
    // at offset 0, its offsets are provably 0-based and adding ValueTypeHeaderSize (0x10) is wrong.
    private static bool StructOffsetsAreZeroBased(TypeAnalysisContext structType)
    {
        foreach (var field in structType.Fields)
        {
            if (field.IsStatic || (field.Attributes & FieldAttributes.Literal) != 0)
                continue;

            if (field.BackingData?.FieldOffset == 0)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves an offset that does not name a field directly but falls inside a value-type field,
    /// which is how a nested access such as <c>a.b.c</c> appears once compiled. Returns the outermost
    /// field and the remaining ones, or null if any step is ambiguous - a wrong guess here would
    /// silently produce a read of the wrong field, so only exact matches are accepted.
    /// </summary>
    private static (FieldAnalysisContext Outer, FieldAnalysisContext[] Path)? ResolveNestedField(TypeAnalysisContext owner, long addend, bool isStatic)
        => RawNestedOffsets
            ? Descend(owner, addend, isStatic, 0) ?? Descend(owner, addend, isStatic, ValueTypeHeaderSize)
            : Descend(owner, addend, isStatic, ValueTypeHeaderSize) ?? Descend(owner, addend, isStatic, 0);

    /// <summary>
    /// 按给定实例类型与字节偏移解析实例字段（支持泛型实例布局、继承链与嵌套值类型字段路径），
    /// 供 <see cref="PointerPhiRecovery"/> 等 SSA 分析 Pass 复用。
    /// </summary>
    internal static (FieldAnalysisContext Outer, FieldAnalysisContext[] Path)? ResolveInstanceFieldAtOffset(TypeAnalysisContext owner, long offset)
    {
        if (offset < 0 || owner is SzArrayTypeAnalysisContext or ArrayTypeAnalysisContext or PointerTypeAnalysisContext or ByRefTypeAnalysisContext
            or RuntimeClassTypeAnalysisContext or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext or StaticFieldStorageTypeAnalysisContext)
            return null;

        var genericOwner = owner as GenericInstanceTypeAnalysisContext;
        FieldAnalysisContext? field = null;
        FieldAnalysisContext[] innerPath = [];
        if (genericOwner != null)
        {
            if (GenericInstanceFieldLayout.FindFieldPathAtOffset(genericOwner.GenericType, offset, genericOwner.GenericArguments, allowNestedDescent: true) is { } genPath)
            {
                field = genPath.Outer;
                innerPath = genPath.Path;
            }
            else if (genericOwner.GenericArguments.Any(a => a.IsValueType))
            {
                return null;
            }
        }
        else if (owner.GenericParameters.Count > 0)
        {
            if (GenericInstanceFieldLayout.FindFieldPathAtOffset(owner, offset, null, allowNestedDescent: true) is { } openPath)
            {
                field = openPath.Outer;
                innerPath = openPath.Path;
            }
        }
        else
        {
            for (var candidateOwner = owner; candidateOwner != null && field == null; candidateOwner = candidateOwner.BaseType)
                field = candidateOwner.Fields.FirstOrDefault(f => !f.IsStatic
                    && (f.Attributes & FieldAttributes.Literal) == 0
                    && f.BackingData?.FieldOffset == offset);
        }

        if (field == null)
        {
            if (ResolveNestedField(owner, offset, isStatic: false) is not { } nested)
                return null;
            field = nested.Outer;
            innerPath = nested.Path;
        }

        if (genericOwner != null && field is not ConcreteGenericFieldAnalysisContext)
            field = new ConcreteGenericFieldAnalysisContext(field, genericOwner);

        return (field, innerPath);
    }

    /// <summary>
    /// 按给定类型与静态字段区字节偏移解析静态字段（含嵌套值类型静态字段路径，如 <c>Vector2.zeroVector.y</c>），
    /// 供 <see cref="PointerPhiRecovery"/> 等 SSA 分析 Pass 复用。
    /// </summary>
    internal static (FieldAnalysisContext Outer, FieldAnalysisContext[] Path)? ResolveStaticFieldAtOffset(TypeAnalysisContext owner, long offset)
    {
        if (offset < 0 || owner is SzArrayTypeAnalysisContext or ArrayTypeAnalysisContext or PointerTypeAnalysisContext or ByRefTypeAnalysisContext
            or RuntimeClassTypeAnalysisContext or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext or StaticFieldStorageTypeAnalysisContext)
            return null;

        var genericOwner = owner as GenericInstanceTypeAnalysisContext;
        var fieldOwner = genericOwner?.GenericType ?? owner;
        FieldAnalysisContext? field = null;
        for (var candidateOwner = fieldOwner; candidateOwner != null && field == null; candidateOwner = candidateOwner.BaseType)
        {
            field = candidateOwner.Fields.FirstOrDefault(f => f.IsStatic
                && (f.Attributes & FieldAttributes.Literal) == 0
                && f.BackingData?.FieldOffset == offset);
        }

        FieldAnalysisContext[] innerPath = [];
        if (field == null)
        {
            if (ResolveNestedField(fieldOwner, offset, isStatic: true) is not { } nested)
                return null;
            field = nested.Outer;
            innerPath = nested.Path;
        }

        if (genericOwner != null)
            field = new ConcreteGenericFieldAnalysisContext(field, genericOwner);

        return (field, innerPath);
    }

    /// <summary>
    /// 在非装箱值类型结构体（如数组元素 Color/Vector3/ContactPoint/RaycastHit2D）内按 0-based 偏移解析字段或嵌套字段路径。
    /// 自动兼容元数据偏移为 0-based 或包含 0x10 装箱头的两种布局。
    /// </summary>
    internal static (FieldAnalysisContext Outer, FieldAnalysisContext[] Path)? ResolveStructFieldAtUnboxedOffset(TypeAnalysisContext structType, long unboxedOffset)
    {
        if (!structType.IsValueType || structType.IsEnumType || unboxedOffset < 0)
            return null;

        if (structType is GenericInstanceTypeAnalysisContext git)
            return GenericInstanceFieldLayout.FindFieldPathAtOffset(git.GenericType, unboxedOffset, git.GenericArguments, allowNestedDescent: true);

        if (structType.GenericParameters.Count > 0)
            return GenericInstanceFieldLayout.FindFieldPathAtOffset(structType, unboxedOffset, null, allowNestedDescent: true);

        var searchAddend = StructOffsetsAreZeroBased(structType)
            ? unboxedOffset
            : unboxedOffset + ValueTypeHeaderSize;

        var exact = FindFieldAtExactOffset(structType, searchAddend);
        if (exact != null)
            return (exact, []);

        if (searchAddend != unboxedOffset)
        {
            var rawExact = FindFieldAtExactOffset(structType, unboxedOffset);
            if (rawExact != null)
                return (rawExact, []);
        }

        return ResolveNestedField(structType, searchAddend, isStatic: false)
            ?? (searchAddend != unboxedOffset ? ResolveNestedField(structType, unboxedOffset, isStatic: false) : null);
    }

    private static (FieldAnalysisContext Outer, FieldAnalysisContext[] Path)? Descend(TypeAnalysisContext owner, long addend, bool isStatic, long headerShift)
    {
        var container = FindContainingValueTypeField(owner, addend, isStatic);
        if (container == null)
            return null;

        var outer = container.Value.Field;
        var path = new List<FieldAnalysisContext>();
        var remaining = addend - container.Value.Offset + headerShift;
        var current = outer.FieldType;

        for (var depth = 0; depth < MaxNestingDepth; depth++)
        {
            var exact = FindFieldAtExactOffset(current, remaining);
            if (exact != null)
            {
                path.Add(exact);
                return (outer, path.ToArray());
            }

            var inner = FindContainingValueTypeField(current, remaining, isStatic: false);
            if (inner == null)
                return null;

            path.Add(inner.Value.Field);
            remaining = remaining - inner.Value.Offset + headerShift;
            current = inner.Value.Field.FieldType;
        }

        return null;
    }

    private static FieldAnalysisContext? FindFieldAtExactOffset(TypeAnalysisContext type, long offset)
    {
        for (var candidate = type; candidate != null; candidate = candidate.BaseType)
        {
            foreach (var field in candidate.Fields)
            {
                if (field.IsStatic || (field.Attributes & FieldAttributes.Literal) != 0)
                    continue;

                if (field.BackingData?.FieldOffset == offset)
                    return field;
            }
        }

        return null;
    }

    /// <summary>
    /// Finds the value-type field the offset falls within: the one with the greatest offset not past it.
    /// </summary>
    private static (FieldAnalysisContext Field, long Offset)? FindContainingValueTypeField(TypeAnalysisContext type, long offset, bool isStatic)
    {
        FieldAnalysisContext? best = null;
        long bestOffset = -1;

        for (var candidate = type; candidate != null; candidate = candidate.BaseType)
        {
            foreach (var field in candidate.Fields)
            {
                if (field.IsStatic != isStatic || (field.Attributes & FieldAttributes.Literal) != 0)
                    continue;

                if (field.FieldType is not { IsValueType: true } fieldType || fieldType.IsEnumType)
                    continue;

                var fieldOffset = field.BackingData?.FieldOffset ?? -1;
                if (fieldOffset < 0 || fieldOffset >= offset)
                    continue;

                if (fieldOffset > bestOffset)
                {
                    best = field;
                    bestOffset = fieldOffset;
                }
            }
        }

        return best == null ? null : (best, bestOffset);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(ApplicationAnalysisContext, ulong), ulong> Arm64TrampolineCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(ApplicationAnalysisContext, ulong), bool> DeadThisArm64Cache = new();

    private static ulong UnwrapArm64BranchTrampoline(ApplicationAnalysisContext appContext, ulong addr)
    {
        if (appContext.Binary.InstructionSetId != DefaultInstructionSets.ARM_V8 || addr == 0)
            return addr;

        return Arm64TrampolineCache.GetOrAdd((appContext, addr), static key =>
        {
            var (app, cur) = key;
            try
            {
                for (var hops = 0; hops < 2; hops++)
                {
                    var body = DisassembleArm64Raw(app.Binary, cur, 8);
                    if (body.Count == 0)
                        break;
                    var first = body[0];
                    if (first.Mnemonic == Disarm.Arm64Mnemonic.B
                        && first.MnemonicConditionCode is Disarm.Arm64ConditionCode.NONE or Disarm.Arm64ConditionCode.AL
                        && first.BranchTarget != 0 && first.BranchTarget != cur)
                    {
                        cur = first.BranchTarget;
                        continue;
                    }
                    break;
                }
            }
            catch
            {
                // Keep original address on read error
            }
            return cur;
        });
    }

    /// <summary>
    /// 检测非虚实例方法在 ARM64 机器码入口是否因 LLVM DeadArgumentElimination (DAE) 根本不读取 <c>this</c>（X0/W0）：
    /// 在到达任何分支/调用前，若指令序列明确先无条件覆写 X0/W0 或直接返回且从未读取 X0/W0，则 <c>this</c> 参数被证明为死参数，
    /// 调用点残留在 X0 中的前序返回值（如 <c>Transform</c>/<c>GameObject</c>）并非真实接收者。
    /// </summary>
    internal static bool IsDeadThisParameterArm64(ApplicationAnalysisContext appContext, MethodAnalysisContext callee)
    {
        if (callee.IsStatic || callee.IsVirtual || callee.IsAbstract || callee.Name is ".ctor" or ".cctor")
            return false;
        if (callee.DeclaringType == null || callee.DeclaringType.IsValueType || callee.DeclaringType.IsInterface || callee.DeclaringType.FullName == "System.Object")
            return false;
        if (appContext.Binary.InstructionSetId != DefaultInstructionSets.ARM_V8)
            return false;

        var addr = callee.UnderlyingPointer;
        if (addr == 0)
            return false;

        return DeadThisArm64Cache.GetOrAdd((appContext, addr), static key =>
        {
            var (app, ptr) = key;
            try
            {
                // Bounded forward BFS over early ARM64 entry blocks (up to 1KB window / 96 insns total):
                // LLVM DAE on private/internal instance methods commonly emits a null-check on arg1 (`CBZ X1, throw_nre`)
                // before unconditionally overwriting X0 (`MOV X0, X1`), where the slow branch calls a [[noreturn]]
                // 0-arg throw helper (e.g. `il2cpp_codegen_raise_null_reference_exception`) or returns without reading X0.
                const ulong maxSpan = 0x400;
                const int maxSteps = 96;
                var worklist = new Queue<ulong>();
                var visited = new HashSet<ulong>();
                worklist.Enqueue(ptr);
                var steps = 0;
                var provedAtLeastOnePath = false;

                while (worklist.Count > 0)
                {
                    var curAddr = worklist.Dequeue();
                    if (!visited.Add(curAddr))
                        continue;

                    var body = DisassembleArm64Raw(app.Binary, curAddr, 48);
                    if (body.Count == 0)
                        return false;

                    var terminated = false;
                    foreach (var ins in body)
                    {
                        if (++steps > maxSteps)
                            return false;

                        if (ins.Address != curAddr && !visited.Add(ins.Address))
                        {
                            terminated = true;
                            break;
                        }

                        var mnem = ins.Mnemonic;

                        // Check if instruction reads X0 or W0 in memory base/addend register or source operands
                        if (ins.MemBase is Disarm.InternalDisassembly.Arm64Register.X0 or Disarm.InternalDisassembly.Arm64Register.W0
                            || ins.MemAddendReg is Disarm.InternalDisassembly.Arm64Register.X0 or Disarm.InternalDisassembly.Arm64Register.W0)
                            return false;

                        // Stores / compare-and-branch / compares read Op0
                        bool op0IsReadOnly = mnem is Disarm.Arm64Mnemonic.STR or Disarm.Arm64Mnemonic.STRB or Disarm.Arm64Mnemonic.STRH
                            or Disarm.Arm64Mnemonic.STUR or Disarm.Arm64Mnemonic.STURB or Disarm.Arm64Mnemonic.STURH
                            or Disarm.Arm64Mnemonic.STP or Disarm.Arm64Mnemonic.STXR or Disarm.Arm64Mnemonic.STLR
                            or Disarm.Arm64Mnemonic.CBZ or Disarm.Arm64Mnemonic.CBNZ or Disarm.Arm64Mnemonic.TBZ or Disarm.Arm64Mnemonic.TBNZ
                            or Disarm.Arm64Mnemonic.CMP or Disarm.Arm64Mnemonic.CMN or Disarm.Arm64Mnemonic.TST
                            or Disarm.Arm64Mnemonic.BR or Disarm.Arm64Mnemonic.BLR;

                        bool op0IsX0 = ins.Op0Kind == Disarm.Arm64OperandKind.Register
                            && ins.Op0Reg is Disarm.InternalDisassembly.Arm64Register.X0 or Disarm.InternalDisassembly.Arm64Register.W0;
                        bool op1IsX0 = ins.Op1Kind == Disarm.Arm64OperandKind.Register
                            && ins.Op1Reg is Disarm.InternalDisassembly.Arm64Register.X0 or Disarm.InternalDisassembly.Arm64Register.W0;
                        bool op2IsX0 = ins.Op2Kind == Disarm.Arm64OperandKind.Register
                            && ins.Op2Reg is Disarm.InternalDisassembly.Arm64Register.X0 or Disarm.InternalDisassembly.Arm64Register.W0;
                        bool op3IsX0 = ins.Op3Kind == Disarm.Arm64OperandKind.Register
                            && ins.Op3Reg is Disarm.InternalDisassembly.Arm64Register.X0 or Disarm.InternalDisassembly.Arm64Register.W0;

                        if (op1IsX0 || op2IsX0 || op3IsX0)
                            return false;

                        if (op0IsX0)
                        {
                            if (op0IsReadOnly)
                                return false;

                            // Partial writes (MOVK/BFI/BFM) read existing X0 bits; unconditional full writes kill X0.
                            if (mnem is Disarm.Arm64Mnemonic.MOVK or Disarm.Arm64Mnemonic.BFI or Disarm.Arm64Mnemonic.BFM)
                                return false;

                            provedAtLeastOnePath = true;
                            terminated = true;
                            break;
                        }

                        if (mnem == Disarm.Arm64Mnemonic.RET)
                        {
                            provedAtLeastOnePath = true;
                            terminated = true;
                            break;
                        }

                        // Direct call to a [[noreturn]] 0-arg throw helper (e.g. null-ref / out-of-range check) does not read X0.
                        if (mnem == Disarm.Arm64Mnemonic.BL)
                        {
                            if (ins.BranchTarget != 0 && ThrowHelperRecovery.IsNoReturnThrowHelper(app, ins.BranchTarget))
                            {
                                provedAtLeastOnePath = true;
                                terminated = true;
                                break;
                            }
                            return false;
                        }

                        if (mnem is Disarm.Arm64Mnemonic.BR or Disarm.Arm64Mnemonic.BLR)
                            return false;

                        // Unconditional branch within local function window vs tail call
                        if (mnem == Disarm.Arm64Mnemonic.B
                            && ins.MnemonicConditionCode is Disarm.Arm64ConditionCode.NONE or Disarm.Arm64ConditionCode.AL)
                        {
                            var bTarget = ins.BranchTarget;
                            if (bTarget != 0 && ThrowHelperRecovery.IsNoReturnThrowHelper(app, bTarget))
                            {
                                provedAtLeastOnePath = true;
                                terminated = true;
                                break;
                            }
                            if (bTarget > ptr && bTarget - ptr < maxSpan)
                            {
                                worklist.Enqueue(bTarget);
                                terminated = true;
                                break;
                            }
                            return false;
                        }

                        // Conditional branch on non-X0 register (already verified above): explore both target & fallthrough.
                        // Note: Disarm's BranchTarget only works on B/BL and throws on CBZ/CBNZ/TBZ/TBNZ!
                        if (mnem is Disarm.Arm64Mnemonic.CBZ or Disarm.Arm64Mnemonic.CBNZ
                            or Disarm.Arm64Mnemonic.TBZ or Disarm.Arm64Mnemonic.TBNZ
                            or Disarm.Arm64Mnemonic.B)
                        {
                            ulong bTarget = mnem switch
                            {
                                Disarm.Arm64Mnemonic.CBZ or Disarm.Arm64Mnemonic.CBNZ => unchecked((ulong)((long)ins.Address + ins.Op1Imm)),
                                Disarm.Arm64Mnemonic.TBZ or Disarm.Arm64Mnemonic.TBNZ => unchecked((ulong)((long)ins.Address + ins.Op2Imm)),
                                _ => ins.BranchTarget,
                            };
                            if (bTarget <= ptr || bTarget - ptr >= maxSpan)
                                return false;

                            worklist.Enqueue(bTarget);
                            // Continue linear scan into fallthrough instruction
                        }
                    }

                    if (!terminated)
                        return false;
                }

                return provedAtLeastOnePath;
            }
            catch
            {
                return false;
            }
        });
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(ApplicationAnalysisContext, ulong), bool> ClangTerminateCache = new();

    private enum Arm64RuntimeHelperKind
    {
        None,
        Nop,
        PassThroughArg0,
        ClassIsAssignableFrom,
        GetInterfaceInvokeDataSlowPath,
        GetFieldAddress,
        InterlockedCompareExchangeObject,
        ObjectEqualsFast,
        InterfaceInvokerOutOfLine,
        UnboxChecked,
        UnboxGeneric,
        ArraySetElementRef,
        ArrayGetElement,
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(ApplicationAnalysisContext, ulong), Arm64RuntimeHelperKind> Arm64RuntimeHelperCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ApplicationAnalysisContext, MethodAnalysisContext?> TypeIsAssignableFromCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ApplicationAnalysisContext, MethodAnalysisContext?> InterlockedCompareExchangeCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ApplicationAnalysisContext, MethodAnalysisContext?> ObjectEqualsStaticCache = new();

    internal static bool IsArm64InterfaceSlowPath(ApplicationAnalysisContext appContext, ulong target)
        => ClassifyArm64RuntimeHelper(appContext, target) == Arm64RuntimeHelperKind.GetInterfaceInvokeDataSlowPath;

    internal static bool IsArm64InterfaceInvoker(ApplicationAnalysisContext appContext, ulong target)
        => ClassifyArm64RuntimeHelper(appContext, target) == Arm64RuntimeHelperKind.InterfaceInvokerOutOfLine;

    /// <summary>
    /// 在类型/字段解析完成后，还原依赖托管参数类型的 ARM64 运行时辅助函数调用：
    /// - <c>UnboxChecked(obj, klass)</c> -> 强类型解箱指针
    /// - <c>UnboxGeneric(obj, klass, outBuf)</c> -> 引用类型 <c>isinst</c> / 值类型解箱
    /// - <c>ArraySetElementRef(arr, idx, val)</c> -> <c>arr[idx] = val</c>
    /// - <c>ArrayGetElement(arr, idx)</c> -> <c>dest = arr[idx]</c>
    /// </summary>
    public static bool ResolveArm64PostTypingHelpers(MethodAnalysisContext method)
    {
        if (method.AppContext.Binary.InstructionSetId != DefaultInstructionSets.ARM_V8 || method.ControlFlowGraph == null)
            return false;

        var cfg = method.ControlFlowGraph;
        var definitions = BuildLocalDefinitions(cfg);
        var changed = false;

        foreach (var block in cfg.Blocks)
        {
            for (var insIdx = 0; insIdx < block.Instructions.Count; insIdx++)
            {
                var ins = block.Instructions[insIdx];
                if (!ins.IsCall || ins.Operands.Count < 2 || ins.Operands[0] is not Immediate target)
                    continue;

                var kind = ClassifyArm64RuntimeHelper(method.AppContext, target.UnsignedValue);
                if (kind is not (Arm64RuntimeHelperKind.UnboxChecked or Arm64RuntimeHelperKind.UnboxGeneric
                    or Arm64RuntimeHelperKind.ArraySetElementRef or Arm64RuntimeHelperKind.ArrayGetElement))
                    continue;

                var argBase = ins.OpCode == OpCode.CallVoid ? 1 : 2;
                LocalVariable? destLocal = ins.OpCode == OpCode.Call
                    ? ins.Operands[1] as LocalVariable
                    : KeyFunctionRecovery.ImplicitResultLocal(ins, method);

                switch (kind)
                {
                    case Arm64RuntimeHelperKind.UnboxChecked:
                    {
                        // UnboxChecked(Il2CppObject* obj, Il2CppClass* klass) -> void* (unboxed pointer)
                        if (destLocal == null || ins.Operands.Count < argBase + 2)
                            break;
                        var objOp = ins.Operands[argBase];
                        var klassOp = ins.Operands[argBase + 1];
                        var targetType = TryResolveClassOperand(klassOp, definitions);
                        if (targetType == null)
                            break;

                        destLocal.Type = targetType.IsValueType
                            ? new ByRefTypeAnalysisContext(targetType)
                            : targetType;
                        ins.OpCode = OpCode.Move;
                        ins.SetOperands(destLocal, objOp);
                        ins.ImplicitDefinition = null;
                        changed = true;
                        break;
                    }
                    case Arm64RuntimeHelperKind.UnboxGeneric:
                    {
                        // UnboxGeneric(Il2CppObject* obj, Il2CppClass* klass, void* outBuf) -> void*
                        if (ins.Operands.Count < argBase + 3)
                            break;
                        var objOp = ins.Operands[argBase];
                        var klassOp = ins.Operands[argBase + 1];
                        var outBufOp = ins.Operands[argBase + 2];
                        var targetType = TryResolveClassOperand(klassOp, definitions);
                        if (targetType == null)
                            break;

                        if (!targetType.IsValueType && TryGetAddressedLocal(outBufOp, definitions) is { } outLocal)
                        {
                            outLocal.Type = targetType;
                            ins.OpCode = OpCode.IsInstance;
                            ins.SetOperands(outLocal, targetType, objOp);
                            ins.ImplicitDefinition = null;
                            if (destLocal != null)
                            {
                                destLocal.Type = new ByRefTypeAnalysisContext(targetType);
                                block.Instructions.Insert(++insIdx, new Instruction(ins.Index, OpCode.Move, destLocal, new AddressOf(outLocal)));
                            }
                            changed = true;
                        }
                        else if (destLocal != null)
                        {
                            destLocal.Type = targetType.IsValueType
                                ? new ByRefTypeAnalysisContext(targetType)
                                : targetType;
                            ins.OpCode = OpCode.Move;
                            ins.SetOperands(destLocal, objOp);
                            ins.ImplicitDefinition = null;
                            changed = true;
                        }
                        break;
                    }
                    case Arm64RuntimeHelperKind.ArraySetElementRef:
                    {
                        // ArraySetElementRef(T[] arr, int idx, T val) -> arr[idx] = val
                        if (ins.Operands.Count < argBase + 3)
                            break;
                        LocalVariable? arrLocal = null;
                        if (ins.Operands[argBase] is LocalVariable directArr && directArr.Type is SzArrayTypeAnalysisContext)
                            arrLocal = directArr;
                        else if (ins.Operands[argBase] is FieldReference { ResultType: SzArrayTypeAnalysisContext arrFieldType } arrField)
                        {
                            arrLocal = new LocalVariable($"arrSet_{block.ID}_{insIdx}", new Register(null, $"ARRSET_{block.ID}_{insIdx}")) { Type = arrFieldType };
                            method.Locals.Add(arrLocal);
                            block.Instructions.Insert(insIdx++, new Instruction(ins.Index, OpCode.Move, arrLocal, arrField));
                        }
                        if (arrLocal == null)
                            break;

                        var idxOp = ins.Operands[argBase + 1];
                        var valOp = ins.Operands[argBase + 2];
                        ins.OpCode = OpCode.Move;
                        ins.SetOperands(new ArrayAccess(arrLocal, idxOp), valOp);
                        ins.ImplicitDefinition = null;
                        changed = true;
                        break;
                    }
                    case Arm64RuntimeHelperKind.ArrayGetElement:
                    {
                        // ArrayGetElement(T[] arr, int idx) -> dest = arr[idx]
                        if (destLocal == null || ins.Operands.Count < argBase + 2)
                            break;
                        LocalVariable? arrLocal = null;
                        SzArrayTypeAnalysisContext? arrType = null;
                        if (ins.Operands[argBase] is LocalVariable directArr && directArr.Type is SzArrayTypeAnalysisContext directArrType)
                        {
                            arrLocal = directArr;
                            arrType = directArrType;
                        }
                        else if (ins.Operands[argBase] is FieldReference { ResultType: SzArrayTypeAnalysisContext fieldArrType } arrField)
                        {
                            arrLocal = new LocalVariable($"arrGet_{block.ID}_{insIdx}", new Register(null, $"ARRGET_{block.ID}_{insIdx}")) { Type = fieldArrType };
                            method.Locals.Add(arrLocal);
                            block.Instructions.Insert(insIdx++, new Instruction(ins.Index, OpCode.Move, arrLocal, arrField));
                            arrType = fieldArrType;
                        }
                        if (arrLocal == null || arrType == null)
                            break;

                        var idxOp = ins.Operands[argBase + 1];
                        if (destLocal.Type == null)
                            destLocal.Type = arrType.ElementType;
                        ins.OpCode = OpCode.Move;
                        ins.SetOperands(destLocal, new ArrayAccess(arrLocal, idxOp));
                        ins.ImplicitDefinition = null;
                        changed = true;
                        break;
                    }
                }
            }
        }

        return changed;
    }

    private static TypeAnalysisContext? TryResolveClassOperand(IOperand op, Dictionary<LocalVariable, Instruction?> definitions, int depth = 0)
    {
        if (depth > 8)
            return null;

        return op switch
        {
            RuntimeClassTypeAnalysisContext { RepresentedType: { } t } => t,
            RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext or StaticFieldStorageTypeAnalysisContext => null,
            TypeAnalysisContext t => t,
            LocalVariable { Type: RuntimeClassTypeAnalysisContext { RepresentedType: { } lt } } => lt,
            LocalVariable lv when definitions.TryGetValue(lv, out var def) && def is { OpCode: OpCode.Move, Operands: [_, var src] }
                => TryResolveClassOperand(src, definitions, depth + 1),
            _ => null
        };
    }

    /// <summary>
    /// Resolves calls to <c>il2cpp_codegen_get_field_address(obj, fieldInfo)</c> where <c>fieldInfo</c>
    /// is loaded from <c>klass-&gt;fields</c> (<c>[RuntimeClass + 0x80]</c> + <c>idx * 0x20</c>), rewriting
    /// the call to <c>Move dest, AddressOf(FieldReference(obj, field))</c>. Runs inside the type/field
    /// fixpoint so the resulting typed pointer folds into subsequent dereferences.
    /// </summary>
    public static bool ResolveFieldAddressCalls(MethodAnalysisContext method)
    {
        if (method.AppContext.Binary.InstructionSetId != DefaultInstructionSets.ARM_V8)
            return false;

        var cfg = method.ControlFlowGraph!;
        var definitions = BuildLocalDefinitions(cfg);
        var changed = false;

        foreach (var instruction in cfg.Instructions)
        {
            if (instruction.OpCode != OpCode.Call
                || instruction.Operands.Count < 4
                || instruction.Operands[0] is not Immediate target
                || instruction.Operands[1] is not LocalVariable dest)
                continue;

            if (ClassifyArm64RuntimeHelper(method.AppContext, target.UnsignedValue) != Arm64RuntimeHelperKind.GetFieldAddress)
                continue;

            var objOperand = instruction.Operands[2];
            var fieldInfoOperand = instruction.Operands[3];

            if (!TryExtractFieldFromClassFields(fieldInfoOperand, definitions, out var declaringType, out var fieldIndex))
                continue;

            var field = ResolveFieldByMetadataIndex(declaringType, fieldIndex);
            if (field == null || field.IsStatic)
                continue;

            LocalVariable? objLocal = objOperand switch
            {
                LocalVariable lv => lv,
                AddressOf { Target: LocalVariable addrLv } => addrLv,
                _ => null
            };
            if (objLocal == null)
                continue;

            // Rewrite: dest = &obj.field
            var fieldOffset = field.BackingData?.FieldOffset ?? 0;
            var fieldRef = new FieldReference(field, objLocal, fieldOffset);
            instruction.OpCode = OpCode.Move;
            instruction.SetOperands(dest, new AddressOf(fieldRef));
            instruction.ImplicitDefinition = null;

            // Fold direct dereferences `[dest]` (addend 0) into `obj.field` so subsequent reads/writes
            // become typed managed field accesses instead of unmanaged memory loads.
            foreach (var user in cfg.Instructions)
            {
                for (var oi = 0; oi < user.Operands.Count; oi++)
                {
                    if (user.Operands[oi] is MemoryOperand { Index: null, Scale: 0, Addend: 0, Base: LocalVariable memBase }
                        && ReferenceEquals(memBase, dest))
                    {
                        user.SetOperand(oi, new FieldReference(field, objLocal, fieldOffset));
                    }
                }
            }

            changed = true;
        }

        return changed;
    }

    private static bool TryExtractFieldFromClassFields(
        IOperand operand,
        Dictionary<LocalVariable, Instruction?> definitions,
        out TypeAnalysisContext declaringType,
        out int fieldIndex)
    {
        declaringType = null!;
        fieldIndex = -1;

        long byteOffset = 0;
        var current = operand;

        for (var depth = 0; depth < 6; depth++)
        {
            if (current is MemoryOperand { Index: null, Scale: 0, Addend: 0x80, Base: LocalVariable classLocal })
            {
                if (TryGetRuntimeClassType(classLocal, definitions) is { } rep && byteOffset >= 0 && byteOffset % 0x20 == 0)
                {
                    declaringType = rep;
                    fieldIndex = (int)(byteOffset / 0x20);
                    return true;
                }
                return false;
            }

            if (current is not LocalVariable lv || !definitions.TryGetValue(lv, out var def) || def == null)
                return false;

            if (def is { OpCode: OpCode.Move, Operands: [_, var src] })
            {
                current = src;
                continue;
            }

            if (def is { OpCode: OpCode.Add, Operands: [_, var left, Immediate addImm] })
            {
                byteOffset += addImm.Value;
                current = left;
                continue;
            }

            if (def is { OpCode: OpCode.Add, Operands: [_, Immediate addImm2, var right] })
            {
                byteOffset += addImm2.Value;
                current = right;
                continue;
            }

            return false;
        }

        return false;
    }

    private static TypeAnalysisContext? TryGetRuntimeClassType(LocalVariable local, Dictionary<LocalVariable, Instruction?> definitions)
    {
        if (local.Type is RuntimeClassTypeAnalysisContext { RepresentedType: { } direct })
            return direct;

        var visited = new HashSet<LocalVariable>();
        var cur = local;
        while (visited.Add(cur) && definitions.TryGetValue(cur, out var def) && def != null)
        {
            if (def is { OpCode: OpCode.Move, Operands: [_, TypeAnalysisContext t] })
                return t is RuntimeClassTypeAnalysisContext rc ? rc.RepresentedType : t;
            if (def is { OpCode: OpCode.Move, Operands: [_, LocalVariable next] })
            {
                if (next.Type is RuntimeClassTypeAnalysisContext { RepresentedType: { } rep })
                    return rep;
                cur = next;
                continue;
            }
            break;
        }

        return null;
    }

    private static FieldAnalysisContext? ResolveFieldByMetadataIndex(TypeAnalysisContext declaringType, int index)
    {
        if (index < 0)
            return null;

        if (declaringType is GenericInstanceTypeAnalysisContext genericOwner)
        {
            var genericFields = genericOwner.GenericType.Fields;
            if (index < genericFields.Count)
                return new ConcreteGenericFieldAnalysisContext(genericFields[index], genericOwner);
            return null;
        }

        var fields = declaringType.Fields;
        if (index < fields.Count)
            return fields[index];

        return null;
    }

    private static List<Disarm.Arm64Instruction> DisassembleArm64Raw(Il2CppBinary binary, ulong addr, int maxInstructions)
    {
        if (!binary.TryMapVirtualAddressToRaw(addr, out var raw) || raw < 0)
            return [];

        var allBytes = binary.GetRawBinaryContent();
        if (raw >= allBytes.Length)
            return [];

        var byteLen = System.Math.Min(maxInstructions * 4, allBytes.Length - (int)raw);
        if (byteLen < 4)
            return [];

        byteLen -= byteLen % 4;
        var slice = allBytes.Slice((int)raw, byteLen);
        return Disarm.Disassembler.Disassemble(slice, addr, new Disarm.Disassembler.Options(true, true, false)).ToList();
    }

    private static bool TryResolveArm64RuntimeHelper(ApplicationAnalysisContext appContext, Instruction callInstruction, ulong target)
    {
        var kind = ClassifyArm64RuntimeHelper(appContext, target);
        if (kind == Arm64RuntimeHelperKind.None)
            return false;

        switch (kind)
        {
            case Arm64RuntimeHelperKind.Nop:
                callInstruction.OpCode = OpCode.Nop;
                callInstruction.SetOperands();
                callInstruction.ImplicitDefinition = null;
                return true;

            case Arm64RuntimeHelperKind.PassThroughArg0:
                if (callInstruction.OpCode == OpCode.Call && callInstruction.Operands.Count >= 3)
                {
                    var result = callInstruction.Operands[1];
                    var arg0 = callInstruction.Operands[2];
                    callInstruction.OpCode = OpCode.Move;
                    callInstruction.SetOperands(result, arg0);
                    callInstruction.ImplicitDefinition = null;
                    return true;
                }

                callInstruction.OpCode = OpCode.Nop;
                callInstruction.SetOperands();
                callInstruction.ImplicitDefinition = null;
                return true;

            case Arm64RuntimeHelperKind.ClassIsAssignableFrom:
                var isAssignableFrom = TypeIsAssignableFromCache.GetOrAdd(appContext, static app =>
                    app.SystemTypes.SystemTypeType.Methods.FirstOrDefault(m =>
                        !m.IsStatic && m.Name == "IsAssignableFrom" && m.Parameters.Count == 1
                        && m.Parameters[0].ParameterType.FullName == "System.Type"));
                if (isAssignableFrom == null)
                    return false;

                if (callInstruction.OpCode == OpCode.Call && callInstruction.Operands.Count >= 4)
                {
                    callInstruction.SetOperands(isAssignableFrom, callInstruction.Operands[1], callInstruction.Operands[2], callInstruction.Operands[3]);
                    return true;
                }
                if (callInstruction.OpCode == OpCode.CallVoid && callInstruction.Operands.Count >= 3)
                {
                    callInstruction.SetOperands(isAssignableFrom, callInstruction.Operands[1], callInstruction.Operands[2]);
                    return true;
                }
                return false;

            case Arm64RuntimeHelperKind.InterlockedCompareExchangeObject:
                var compareExchange = InterlockedCompareExchangeCache.GetOrAdd(appContext, static app =>
                {
                    foreach (var asm in app.Assemblies)
                    {
                        var interlockedType = asm.GetTypeByFullName("System.Threading.Interlocked");
                        if (interlockedType == null)
                            continue;

                        // Prefer generic CompareExchange<T>(ref T, T, T) so SpecializeSharedGenericCalls
                        // specializes it to the exact delegate/reference type (e.g. CompareExchange<Action>).
                        var genericCe = interlockedType.Methods.FirstOrDefault(m =>
                            m.IsStatic && m.Name == "CompareExchange" && m.GenericParameters.Count == 1 && m.Parameters.Count == 3);
                        if (genericCe != null)
                            return new ConcreteGenericMethodAnalysisContext(genericCe, [], [app.SystemTypes.SystemObjectType]);

                        var objCe = interlockedType.Methods.FirstOrDefault(m =>
                            m.IsStatic && m.Name == "CompareExchange" && m.GenericParameters.Count == 0 && m.Parameters.Count == 3
                            && m.Parameters[1].ParameterType.FullName == "System.Object");
                        if (objCe != null)
                            return objCe;
                    }
                    return null;
                });
                if (compareExchange == null)
                    return false;

                if (callInstruction.OpCode == OpCode.Call && callInstruction.Operands.Count >= 5)
                {
                    callInstruction.SetOperands(compareExchange, callInstruction.Operands[1], callInstruction.Operands[2], callInstruction.Operands[3], callInstruction.Operands[4]);
                    callInstruction.ImplicitDefinition = null;
                    return true;
                }
                if (callInstruction.OpCode == OpCode.CallVoid && callInstruction.Operands.Count >= 4)
                {
                    callInstruction.SetOperands(compareExchange, callInstruction.Operands[1], callInstruction.Operands[2], callInstruction.Operands[3]);
                    return true;
                }
                return false;

            case Arm64RuntimeHelperKind.ObjectEqualsFast:
                var objectEquals = ObjectEqualsStaticCache.GetOrAdd(appContext, static app =>
                    app.SystemTypes.SystemObjectType.Methods.FirstOrDefault(m =>
                        m.IsStatic && m.Name == "Equals" && m.Parameters.Count == 2
                        && m.Parameters[0].ParameterType.FullName == "System.Object"
                        && m.Parameters[1].ParameterType.FullName == "System.Object"));
                if (objectEquals == null)
                    return false;

                if (callInstruction.OpCode == OpCode.Call && callInstruction.Operands.Count >= 4)
                {
                    callInstruction.SetOperands(objectEquals, callInstruction.Operands[1], callInstruction.Operands[2], callInstruction.Operands[3]);
                    callInstruction.ImplicitDefinition = null;
                    return true;
                }
                if (callInstruction.OpCode == OpCode.CallVoid && callInstruction.Operands.Count >= 3)
                {
                    callInstruction.SetOperands(objectEquals, callInstruction.Operands[1], callInstruction.Operands[2]);
                    return true;
                }
                return false;

            default:
                return false;
        }
    }

    private static Arm64RuntimeHelperKind ClassifyArm64RuntimeHelper(ApplicationAnalysisContext appContext, ulong target)
    {
        return Arm64RuntimeHelperCache.GetOrAdd((appContext, target), static key =>
        {
            var (app, addr) = key;
            if (app.Binary.InstructionSetId != DefaultInstructionSets.ARM_V8)
                return Arm64RuntimeHelperKind.None;

            try
            {
                var body = DisassembleArm64Raw(app.Binary, addr, 48);
                if (body.Count == 0)
                    return Arm64RuntimeHelperKind.None;

                // Follow single unconditional B thunk so thin PLT/compiler wrappers inherit their target's classification.
                if (body[0].Mnemonic == Disarm.Arm64Mnemonic.B
                    && body[0].MnemonicConditionCode is Disarm.Arm64ConditionCode.NONE or Disarm.Arm64ConditionCode.AL
                    && body[0].BranchTarget != 0 && body[0].BranchTarget != addr)
                {
                    var unwrapped = DisassembleArm64Raw(app.Binary, body[0].BranchTarget, 48);
                    if (unwrapped.Count > 0)
                        body = unwrapped;
                }

                // Unwrap up to 2 layers of unconditional B thunks (`B target`) regardless of trailing bytes.
                for (var hops = 0; hops < 2
                    && body.Count > 0
                    && body[0].Mnemonic == Disarm.Arm64Mnemonic.B
                    && body[0].MnemonicConditionCode is Disarm.Arm64ConditionCode.NONE or Disarm.Arm64ConditionCode.AL; hops++)
                {
                    addr = body[0].BranchTarget;
                    body = DisassembleArm64Raw(app.Binary, addr, 40);
                    if (body.Count == 0)
                        return Arm64RuntimeHelperKind.None;
                }

                // 1) il2cpp_codegen_memory_barrier: `DMB; RET` (or `DSB; RET`)
                if (body.Count >= 2
                    && body[0].Mnemonic is Disarm.Arm64Mnemonic.DMB or Disarm.Arm64Mnemonic.DSB
                    && body[1].Mnemonic == Disarm.Arm64Mnemonic.RET)
                    return Arm64RuntimeHelperKind.Nop;

                // 2) il2cpp_codegen_null_check: `CBZ X0, addr+8; RET; ...`
                if (body.Count >= 2
                    && body[0].Mnemonic == Disarm.Arm64Mnemonic.CBZ
                    && body[0].Op0Reg == Disarm.InternalDisassembly.Arm64Register.X0
                    && unchecked((ulong)((long)body[0].Address + body[0].Op1Imm)) == body[0].Address + 8
                    && body[1].Mnemonic == Disarm.Arm64Mnemonic.RET)
                    return Arm64RuntimeHelperKind.Nop;

                // 3) il2cpp_codegen_runtime_class_init_inline:
                //    `LDR W*, [X0 + 0xC0..0x100]; CBZ W*, addr+12; RET; ...`
                if (body.Count >= 3
                    && body[0].Mnemonic == Disarm.Arm64Mnemonic.LDR
                    && body[0].MemBase == Disarm.InternalDisassembly.Arm64Register.X0
                    && body[0].MemOffset is >= 0xC0 and <= 0x100
                    && body[0].Op0Reg is >= Disarm.InternalDisassembly.Arm64Register.W0 and <= Disarm.InternalDisassembly.Arm64Register.W30
                    && body[1].Mnemonic == Disarm.Arm64Mnemonic.CBZ
                    && body[1].Op0Reg == body[0].Op0Reg
                    && unchecked((ulong)((long)body[1].Address + body[1].Op1Imm)) == body[0].Address + 12
                    && body[2].Mnemonic == Disarm.Arm64Mnemonic.RET)
                    return Arm64RuntimeHelperKind.Nop;

                // 4) InitFromCodegenSlow / InitializeRuntimeMetadataSlow X0-passthrough wrapper:
                //    Form A (6 insns): STP X30, X19, [SP,-0x10]!; MOV X19, X0; BL init; MOV X0, X19; LDP; RET
                //    Form B (8-10 insns): STP; MOV X19, X0; BL init; LDR W*, [X19+0xC0..0x100]; CBNZ/CBZ; MOV X0, X19; LDP; RET
                if (body.Count >= 6
                    && body[0].Mnemonic == Disarm.Arm64Mnemonic.STP
                    && body[1].Mnemonic == Disarm.Arm64Mnemonic.MOV
                    && body[1].Op0Reg == Disarm.InternalDisassembly.Arm64Register.X19
                    && body[1].Op1Reg == Disarm.InternalDisassembly.Arm64Register.X0
                    && body[2].Mnemonic == Disarm.Arm64Mnemonic.BL)
                {
                    if (body[3].Mnemonic == Disarm.Arm64Mnemonic.MOV
                        && body[3].Op0Reg == Disarm.InternalDisassembly.Arm64Register.X0
                        && body[3].Op1Reg == Disarm.InternalDisassembly.Arm64Register.X19
                        && body[4].Mnemonic == Disarm.Arm64Mnemonic.LDP
                        && body[5].Mnemonic == Disarm.Arm64Mnemonic.RET)
                        return Arm64RuntimeHelperKind.PassThroughArg0;

                    if (body.Count >= 8
                        && body[3].Mnemonic == Disarm.Arm64Mnemonic.LDR
                        && body[3].MemBase == Disarm.InternalDisassembly.Arm64Register.X19
                        && body[3].MemOffset is >= 0xC0 and <= 0x100
                        && body[4].Mnemonic is Disarm.Arm64Mnemonic.CBNZ or Disarm.Arm64Mnemonic.CBZ
                        && body[5].Mnemonic == Disarm.Arm64Mnemonic.MOV
                        && body[5].Op0Reg == Disarm.InternalDisassembly.Arm64Register.X0
                        && body[5].Op1Reg == Disarm.InternalDisassembly.Arm64Register.X19
                        && body[6].Mnemonic == Disarm.Arm64Mnemonic.LDP
                        && body[7].Mnemonic == Disarm.Arm64Mnemonic.RET)
                        return Arm64RuntimeHelperKind.PassThroughArg0;
                }

                // 4b) il2cpp_codegen_get_field_address(obj, fieldInfo):
                //     LDR X*, [X1+0x10]; LDRSW X*, [X1+0x18]; LDR W*, [X*+0x28]; ADD X*, X0, X*;
                //     SUB X*, X*, 0x10; CMP W*, 0; CSEL X0, ..., GE; RET
                if (body.Count >= 8
                    && body[0].Mnemonic == Disarm.Arm64Mnemonic.LDR
                    && body[0].MemBase == Disarm.InternalDisassembly.Arm64Register.X1
                    && body[0].MemOffset == 0x10
                    && body[1].Mnemonic == Disarm.Arm64Mnemonic.LDRSW
                    && body[1].MemBase == Disarm.InternalDisassembly.Arm64Register.X1
                    && body[1].MemOffset == 0x18
                    && body[2].Mnemonic == Disarm.Arm64Mnemonic.LDR
                    && body[2].MemOffset == 0x28
                    && body[3].Mnemonic == Disarm.Arm64Mnemonic.ADD
                    && body[4].Mnemonic == Disarm.Arm64Mnemonic.SUB
                    && body[4].Op2Kind == Disarm.Arm64OperandKind.Immediate
                    && body[4].Op2Imm == 0x10
                    && body[5].Mnemonic == Disarm.Arm64Mnemonic.CMP
                    && body[6].Mnemonic == Disarm.Arm64Mnemonic.CSEL
                    && body[6].Op0Reg == Disarm.InternalDisassembly.Arm64Register.X0
                    && body[7].Mnemonic == Disarm.Arm64Mnemonic.RET)
                    return Arm64RuntimeHelperKind.GetFieldAddress;

                // Find first RET within the decoded window to bound single-function structural checks.
                var firstRet = -1;
                for (var i = 0; i < body.Count; i++)
                {
                    if (body[i].Mnemonic == Disarm.Arm64Mnemonic.RET)
                    {
                        firstRet = i;
                        break;
                    }
                }

                // 5) il2cpp_codegen_get_generic_virtual_method_internal(MethodInfo* method, Il2CppClass* klass):
                //    Small (~14-24 insns) helper ending at RET reading [X0+0x48..0x5F] (flags), [X0+0x38..0x48]
                //    (genericMethod), [X1+0x38..0x48] (klass generic data), calling one internal lookup and returning
                //    the inflated MethodInfo*. Passing through X0 preserves the represented generic virtual method
                //    for ResolveMethodInfoCalls.
                if (firstRet is >= 11 and <= 23)
                {
                    var sawMethodFlagByte = false;
                    var sawMethodGenericPtr = false;
                    var sawKlassGenericPtr = false;
                    var blCount = 0;

                    for (var i = 0; i <= firstRet; i++)
                    {
                        var ins = body[i];
                        if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDRB && ins.MemBase == Disarm.InternalDisassembly.Arm64Register.X0 && ins.MemOffset is >= 0x48 and <= 0x5F)
                            sawMethodFlagByte = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemBase == Disarm.InternalDisassembly.Arm64Register.X0 && ins.MemOffset is >= 0x38 and <= 0x48)
                            sawMethodGenericPtr = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemBase == Disarm.InternalDisassembly.Arm64Register.X1 && ins.MemOffset is >= 0x38 and <= 0x48)
                            sawKlassGenericPtr = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.BL)
                            blCount++;
                    }

                    if (sawMethodFlagByte && sawMethodGenericPtr && sawKlassGenericPtr && blCount == 1)
                        return Arm64RuntimeHelperKind.PassThroughArg0;
                }

                // 5b) GetInterfaceInvokeDataFromVTableSlowPath(Il2CppObject* obj, Il2CppClass* itf, uint32_t slot):
                //     Loads klass=[X0], checks is_import_or_windows_runtime (Unity 2021: [klass+0x133] bit 4,
                //     Unity 2022: [klass+0x136] bit 4, Unity 6000: ADD Xr, klass, #0x135; LDRH Wr, [Xr]; TBZ Wr, #0xC),
                //     on COM hit loads [invokeData+0x8] (MethodInfo*) then [method+0x20] (klass) and calls class_init,
                //     returns at RET around insns 16..47 (or longer COM slow-path variants up to 47 insns).
                if (body.Count >= 16)
                {
                    var limit = firstRet is >= 16 and <= 47 ? firstRet : System.Math.Min(body.Count - 1, 38);
                    var sawObjKlassLoad = false;
                    var sawComFlagLoad = false;
                    var sawComBitTest = false;
                    var sawInvokeMethodLoad = false;
                    var sawMethodKlassLoad = false;
                    var sawObjComFieldLoad = false;
                    var blCount5b = 0;
                    var flagAddrRegs = new HashSet<Disarm.InternalDisassembly.Arm64Register>();

                    for (var i = 0; i <= limit; i++)
                    {
                        var ins = body[i];
                        if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemBase == Disarm.InternalDisassembly.Arm64Register.X0 && ins.MemOffset == 0)
                            sawObjKlassLoad = true;
                        else if (ins.Mnemonic is Disarm.Arm64Mnemonic.LDRB or Disarm.Arm64Mnemonic.LDRH && ins.MemOffset is >= 0x120 and <= 0x148)
                            sawComFlagLoad = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.ADD && ins.Op2Kind == Disarm.Arm64OperandKind.Immediate && ins.Op2Imm is >= 0x120 and <= 0x148)
                            flagAddrRegs.Add(ins.Op0Reg);
                        else if (ins.Mnemonic is Disarm.Arm64Mnemonic.LDRH or Disarm.Arm64Mnemonic.LDRB && ins.MemOffset == 0 && flagAddrRegs.Contains(ins.MemBase))
                            sawComFlagLoad = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.TBZ && ins.Op1Kind == Disarm.Arm64OperandKind.Immediate && ins.Op1Imm is 4 or 0xC)
                            sawComBitTest = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemOffset == 8)
                            sawInvokeMethodLoad = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemOffset == 0x20)
                            sawMethodKlassLoad = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemOffset == 0x10)
                            sawObjComFieldLoad = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.BL)
                            blCount5b++;
                    }

                    if (sawObjKlassLoad && sawComFlagLoad && sawComBitTest
                        && ((sawInvokeMethodLoad && sawMethodKlassLoad) || (sawObjComFieldLoad && blCount5b >= 2)))
                        return Arm64RuntimeHelperKind.GetInterfaceInvokeDataSlowPath;
                }

                // 5c) Interlocked.CompareExchange(ref object/delegate, value, comparand) + WriteBarrier helper:
                //     Form A (Unity 2021/2022 ARMv8.0 LL/SC): STP; LDAXR [X0]; CMP X*, X2; STLXR; ...; DMB; CMP; CSEL X19; BL WriteBarrier; MOV X0, X19; LDP; RET
                //     Form B (Unity 6000 ARMv8.1 LSE):        STR/STP; MOV X20, X0; MOV X19, X2; MOV X0, X2; MOV X2, X20; BL __aarch64_cas8; CMP X0, X19; DMB; CSEL X19; MOV X0, X20; BL WriteBarrier; MOV X0, X19; LDP; RET
                if (firstRet is >= 11 and <= 22)
                {
                    var sawLdaxr = false;
                    var sawStlxr = false;
                    var sawDmb = false;
                    var sawCsel = false;
                    var cselReg = Disarm.InternalDisassembly.Arm64Register.INVALID;
                    var blAfterCsel = false;
                    var retMovesCselToX0 = false;
                    var blCount = 0;
                    var sawLseShuffle = false;

                    for (var i = 0; i <= firstRet; i++)
                    {
                        var ins = body[i];
                        if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDAXR && ins.MemBase == Disarm.InternalDisassembly.Arm64Register.X0)
                            sawLdaxr = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.STLXR && ins.MemBase == Disarm.InternalDisassembly.Arm64Register.X0)
                            sawStlxr = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.DMB)
                            sawDmb = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.CSEL && sawDmb)
                        {
                            sawCsel = true;
                            cselReg = ins.Op0Reg;
                        }
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.BL)
                        {
                            blCount++;
                            if (sawCsel)
                                blAfterCsel = true;
                        }
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.MOV && sawCsel && ins.Op0Reg == Disarm.InternalDisassembly.Arm64Register.X0 && ins.Op1Reg == cselReg)
                            retMovesCselToX0 = true;
                        else if (i <= 6 && ins.Mnemonic == Disarm.Arm64Mnemonic.MOV && ins.Op0Reg == Disarm.InternalDisassembly.Arm64Register.X0 && ins.Op1Reg == Disarm.InternalDisassembly.Arm64Register.X2)
                            sawLseShuffle = true;
                    }

                    if (sawDmb && sawCsel && blAfterCsel && retMovesCselToX0
                        && ((sawLdaxr && sawStlxr && blCount == 1) || (sawLseShuffle && blCount == 2)))
                        return Arm64RuntimeHelperKind.InterlockedCompareExchangeObject;
                }

                // 5d) Object.Equals(object a, object b) fast-path helper:
                //     CMP X0, X1; B.EQ; MOV W8, WZR; CBZ X0; CBZ X1; LDR X8, [X0]; LDP X*, X*, [X8 + vtable]; BR X*
                if (body.Count >= 8
                    && body[0].Mnemonic == Disarm.Arm64Mnemonic.CMP
                    && body[0].Op0Reg == Disarm.InternalDisassembly.Arm64Register.X0
                    && body[0].Op1Reg == Disarm.InternalDisassembly.Arm64Register.X1)
                {
                    var sawCbzX0 = false;
                    var sawCbzX1 = false;
                    var sawKlassLoad = false;
                    var sawVtableLoad = false;
                    var sawBr = false;
                    var limit5d = firstRet is >= 8 and <= 16 ? firstRet : System.Math.Min(body.Count - 1, 14);

                    for (var i = 1; i <= limit5d; i++)
                    {
                        var ins = body[i];
                        if (ins.Mnemonic == Disarm.Arm64Mnemonic.CBZ && ins.Op0Reg == Disarm.InternalDisassembly.Arm64Register.X0)
                            sawCbzX0 = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.CBZ && ins.Op0Reg == Disarm.InternalDisassembly.Arm64Register.X1)
                            sawCbzX1 = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemBase == Disarm.InternalDisassembly.Arm64Register.X0 && ins.MemOffset == 0)
                            sawKlassLoad = true;
                        else if (ins.Mnemonic is Disarm.Arm64Mnemonic.LDP or Disarm.Arm64Mnemonic.LDR && ins.MemOffset is 0x128 or 0x130 or 0x138 or 0x140 or 0x148)
                            sawVtableLoad = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.BR)
                        {
                            sawBr = true;
                            break;
                        }
                    }

                    if (sawCbzX0 && sawCbzX1 && sawKlassLoad && sawVtableLoad && sawBr)
                        return Arm64RuntimeHelperKind.ObjectEqualsFast;
                }

                // 5e) UnboxChecked(Il2CppObject* obj, Il2CppClass* klass):
                //     CBZ X0, throwNull; LDR X8, [X0]; LDR X9, [X1+0x40]; LDR X8, [X8+0x40]; CMP X8, X9; B.NE throwCast; ...; B vm::Object::Unbox
                if (body.Count >= 9)
                {
                    var sawCbzX0 = false;
                    var sawKlassLoad = false;
                    var sawElemX1 = false;
                    var sawElemObj = false;
                    var sawCmp = false;
                    var sawTailB = false;

                    for (var i = 0; i < System.Math.Min(body.Count, 12); i++)
                    {
                        var ins = body[i];
                        if (ins.Mnemonic == Disarm.Arm64Mnemonic.CBZ && ins.Op0Reg == Disarm.InternalDisassembly.Arm64Register.X0)
                            sawCbzX0 = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemBase == Disarm.InternalDisassembly.Arm64Register.X0 && ins.MemOffset == 0)
                            sawKlassLoad = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemBase == Disarm.InternalDisassembly.Arm64Register.X1 && ins.MemOffset == 0x40)
                            sawElemX1 = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemBase != Disarm.InternalDisassembly.Arm64Register.X1 && ins.MemOffset == 0x40)
                            sawElemObj = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.CMP)
                            sawCmp = true;
                        else if (sawCmp && ins.Mnemonic == Disarm.Arm64Mnemonic.B && ins.MnemonicConditionCode is Disarm.Arm64ConditionCode.NONE or Disarm.Arm64ConditionCode.AL)
                        {
                            sawTailB = true;
                            break;
                        }
                    }

                    if (sawCbzX0 && sawKlassLoad && sawElemX1 && sawElemObj && sawCmp && sawTailB)
                        return Arm64RuntimeHelperKind.UnboxChecked;
                }

                // 5f) UnboxGeneric(Il2CppObject* obj, Il2CppClass* klass, void* outBuf):
                //     LDR W8, [X1+0x28]; TBNZ W8, #0x1F; ...; BL IsInst; ...; LDR X8, [X19+0x60]; LDR [X*+0x40]; STR X0, [outBuf]; MOV X0, outBuf; RET
                if (body.Count >= 20)
                {
                    var limit5f = firstRet is >= 20 and <= 47 ? firstRet : System.Math.Min(body.Count - 1, 44);
                    var sawValTypeBit = false;
                    var sawTbnz31 = false;
                    var sawGenericClassLoad = false;
                    var sawElemClassLoad = false;
                    var sawIsInstBl = false;
                    var isInstAddr = app.GetOrCreateKeyFunctionAddresses().il2cpp_vm_object_is_inst;

                    for (var i = 0; i <= limit5f; i++)
                    {
                        var ins = body[i];
                        if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemBase == Disarm.InternalDisassembly.Arm64Register.X1 && ins.MemOffset == 0x28)
                            sawValTypeBit = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.TBNZ && ins.Op1Kind == Disarm.Arm64OperandKind.Immediate && ins.Op1Imm == 0x1F)
                            sawTbnz31 = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemOffset == 0x60)
                            sawGenericClassLoad = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemOffset == 0x40)
                            sawElemClassLoad = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.BL && (isInstAddr == 0 || ins.BranchTarget == isInstAddr))
                            sawIsInstBl = true;
                    }

                    if (sawValTypeBit && sawTbnz31 && sawGenericClassLoad && (sawElemClassLoad || sawIsInstBl))
                        return Arm64RuntimeHelperKind.UnboxGeneric;
                }

                // 5g) Out-of-line bounds-checked ArraySetElementRef(arr, idx, val) and ArrayGetElement(arr, idx):
                //     LDR W8, [X0+0x18]; CMP W1, W8; B.CS throwOob; ADD X*, X0, X1, LSL #shift; STR/LDR* [X*+0x20]; B WriteBarrier / RET
                if (body.Count >= 7)
                {
                    var start = body[0].Mnemonic == Disarm.Arm64Mnemonic.STR && body[0].Op0Reg == Disarm.InternalDisassembly.Arm64Register.X30 ? 1 : 0;
                    if (start + 6 <= body.Count
                        && body[start].Mnemonic == Disarm.Arm64Mnemonic.LDR
                        && body[start].MemBase == Disarm.InternalDisassembly.Arm64Register.X0
                        && body[start].MemOffset == 0x18
                        && body[start + 1].Mnemonic == Disarm.Arm64Mnemonic.CMP
                        && body[start + 1].Op0Reg == Disarm.InternalDisassembly.Arm64Register.W1
                        && body[start + 2].Mnemonic == Disarm.Arm64Mnemonic.B
                        && body[start + 2].MnemonicConditionCode == Disarm.Arm64ConditionCode.CS
                        && body[start + 3].Mnemonic == Disarm.Arm64Mnemonic.ADD
                        && body[start + 3].Op1Reg == Disarm.InternalDisassembly.Arm64Register.X0)
                    {
                        var sawStr20 = false;
                        var sawLdr20 = false;
                        var sawTailOrRet = false;
                        for (var i = start + 4; i < System.Math.Min(body.Count, start + 9); i++)
                        {
                            var ins = body[i];
                            if (ins.Mnemonic == Disarm.Arm64Mnemonic.STR && ins.MemOffset == 0x20 && ins.Op0Reg == Disarm.InternalDisassembly.Arm64Register.X2)
                                sawStr20 = true;
                            else if (ins.Mnemonic is Disarm.Arm64Mnemonic.LDR or Disarm.Arm64Mnemonic.LDRH or Disarm.Arm64Mnemonic.LDRB or Disarm.Arm64Mnemonic.LDRSW or Disarm.Arm64Mnemonic.LDRSH or Disarm.Arm64Mnemonic.LDRSB
                                     && ins.MemOffset == 0x20 && ins.Op0Reg is Disarm.InternalDisassembly.Arm64Register.X0 or Disarm.InternalDisassembly.Arm64Register.W0)
                                sawLdr20 = true;
                            else if (ins.Mnemonic == Disarm.Arm64Mnemonic.RET
                                     || (ins.Mnemonic == Disarm.Arm64Mnemonic.B && ins.MnemonicConditionCode is Disarm.Arm64ConditionCode.NONE or Disarm.Arm64ConditionCode.AL))
                            {
                                sawTailOrRet = true;
                                break;
                            }
                        }

                        if (sawStr20 && sawTailOrRet)
                            return Arm64RuntimeHelperKind.ArraySetElementRef;
                        if (sawLdr20 && sawTailOrRet)
                            return Arm64RuntimeHelperKind.ArrayGetElement;
                    }
                }

                // 5h) Out-of-line InterfaceActionInvoker / InterfaceFuncInvoker(slot=X0, itf=X1, obj=X2, ...):
                //     LDR X8, [X2]; LDRH W9, [X8 + 0x12A..0x132]; LDR X10, [X8 + 0xB0]; ...; ADD X0, X8, 0x138; LDP ..., [X0]; BR X*
                if (body.Count >= 22)
                {
                    var sawObjKlassFromX2 = false;
                    var sawIfCount = false;
                    var sawIfOffsets = false;
                    var sawVtableAdd = false;
                    var sawBr = false;

                    for (var i = 0; i < System.Math.Min(body.Count, 30); i++)
                    {
                        var ins = body[i];
                        if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemBase == Disarm.InternalDisassembly.Arm64Register.X2 && ins.MemOffset == 0)
                            sawObjKlassFromX2 = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDRH && ins.MemOffset is 0x12A or 0x12E or 0x130 or 0x132)
                            sawIfCount = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.LDR && ins.MemOffset == 0xB0)
                            sawIfOffsets = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.ADD && ins.Op2Kind == Disarm.Arm64OperandKind.Immediate && ins.Op2Imm is 0x128 or 0x130 or 0x138 or 0x140 or 0x148)
                            sawVtableAdd = true;
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.BR)
                        {
                            sawBr = true;
                            break;
                        }
                    }

                    if (sawObjKlassFromX2 && sawIfCount && sawIfOffsets && sawVtableAdd && sawBr)
                        return Arm64RuntimeHelperKind.InterfaceInvokerOutOfLine;
                }

                // 6) il2cpp::vm::Class::IsAssignableFrom(Il2CppClass* klass, Il2CppClass* oklass):
                //    Checks klass == oklass, initializes both via the same BL target, and checks
                //    IL2CPP_TYPE_VAR (0x13) and IL2CPP_TYPE_MVAR (0x1E) on byval_arg.type.
                if (body.Count >= 20)
                {
                    var sawCmp13 = false;
                    var sawCmp1E = false;
                    var sawSelfCmp = false;
                    ulong prevBl = 0;
                    var sawTwinInitBl = false;

                    var scanLimit = firstRet is > 0 and < 28 ? firstRet : System.Math.Min(body.Count, 28);
                    for (var i = 0; i < scanLimit; i++)
                    {
                        var ins = body[i];
                        if (ins.Mnemonic == Disarm.Arm64Mnemonic.CMP && ins.Op1Kind == Disarm.Arm64OperandKind.Immediate)
                        {
                            if (ins.Op1Imm == 0x13) sawCmp13 = true;
                            else if (ins.Op1Imm == 0x1E) sawCmp1E = true;
                        }
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.CMP
                                 && ins.Op0Kind == Disarm.Arm64OperandKind.Register
                                 && ins.Op1Kind == Disarm.Arm64OperandKind.Register)
                        {
                            sawSelfCmp = true;
                        }
                        else if (ins.Mnemonic == Disarm.Arm64Mnemonic.BL)
                        {
                            if (prevBl != 0 && prevBl == ins.BranchTarget)
                                sawTwinInitBl = true;
                            prevBl = ins.BranchTarget;
                        }
                    }

                    if (sawSelfCmp && sawTwinInitBl && sawCmp13 && sawCmp1E)
                        return Arm64RuntimeHelperKind.ClassIsAssignableFrom;
                }

                // 7) Statically linked libunwind _Unwind_Resume:
                //    Large stack frame + ADRP/ADD referencing a C string containing "_Unwind_Resume" or "libunwind:".
                var adrpPages = new Dictionary<Disarm.InternalDisassembly.Arm64Register, ulong>();
                var sawLargeStackSub = false;
                var unwindLimit = firstRet is > 0 and < 40 ? firstRet : body.Count;
                for (var i = 0; i < unwindLimit; i++)
                {
                    var ins = body[i];
                    if (ins.Mnemonic == Disarm.Arm64Mnemonic.SUB
                        && ins.Op0Reg == Disarm.InternalDisassembly.Arm64Register.X31
                        && ins.Op1Reg == Disarm.InternalDisassembly.Arm64Register.X31
                        && ins.Op2Kind == Disarm.Arm64OperandKind.Immediate
                        && ins.Op2Imm >= 0x200)
                    {
                        sawLargeStackSub = true;
                    }
                    else if (ins.Mnemonic == Disarm.Arm64Mnemonic.ADRP)
                    {
                        adrpPages[ins.Op0Reg] = unchecked((ulong)((long)(ins.Address & ~0xFFFUL) + ins.Op1Imm));
                    }
                    else if (sawLargeStackSub
                             && ins.Mnemonic == Disarm.Arm64Mnemonic.ADD
                             && ins.Op2Kind == Disarm.Arm64OperandKind.Immediate
                             && adrpPages.TryGetValue(ins.Op1Reg, out var page))
                    {
                        var strAddr = unchecked((ulong)((long)page + ins.Op2Imm));
                        var text = ThrowHelperRecovery.ReadCStringAtVirtualAddress(app, strAddr, 64);
                        if (text != null && (text.Contains("_Unwind_Resume") || text.Contains("libunwind")))
                            return Arm64RuntimeHelperKind.Nop;
                    }
                }

                return Arm64RuntimeHelperKind.None;
            }
            catch
            {
                return Arm64RuntimeHelperKind.None;
            }
        });
    }

    private static bool IsClangTerminateHelper(ApplicationAnalysisContext appContext, ulong target)
    {
        return ClangTerminateCache.GetOrAdd((appContext, target), static key =>
        {
            var (app, addr) = key;
            if (app.Binary.InstructionSetId != DefaultInstructionSets.ARM_V8)
                return false;

            try
            {
                var body = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(app.Binary, addr, false, 6);
                if (body.Count is < 2 or > 6)
                    return false;

                var sawBeginCatch = false;
                var sawTerminate = false;
                foreach (var ins in body)
                {
                    if (ins.Mnemonic is not (Disarm.Arm64Mnemonic.BL or Disarm.Arm64Mnemonic.B))
                        continue;
                    var plt = app.Binary.GetPltSymbolName(ins.BranchTarget);
                    if (plt == "__cxa_begin_catch")
                        sawBeginCatch = true;
                    else if (plt == "_ZSt9terminatev")
                        sawTerminate = true;
                }

                return sawBeginCatch && sawTerminate;
            }
            catch
            {
                return false;
            }
        });
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(ApplicationAnalysisContext, string), MethodAnalysisContext?> PltMathMethodCache = new();

    private static bool TryResolvePltCall(MethodAnalysisContext method, Block block, Instruction callInstruction, string pltName)
    {
        var appContext = method.AppContext;

        // Stack-smash protector check: nop the fail call and neutralise [SYSREG+0x28] TLS canary reads
        // so ConstantFolder + ConstantBranchFolder eliminate the prologue/epilogue canary boilerplate.
        if (pltName == "__stack_chk_fail")
        {
            callInstruction.OpCode = OpCode.Nop;
            callInstruction.SetOperands();
            NeutralizeArm64StackCanaryReads(method.ControlFlowGraph!);
            return true;
        }

        // C++ runtime exception/unwind boilerplate
        if (pltName is "__cxa_end_catch" or "_Unwind_Resume" or "__cxa_begin_catch" or "_ZSt9terminatev" or "__cxa_allocate_exception" or "__cxa_throw")
        {
            callInstruction.OpCode = OpCode.Nop;
            callInstruction.SetOperands();
            return true;
        }

        if (pltName is "fmodf" or "fmod" && callInstruction.OpCode == OpCode.Call && callInstruction.Operands.Count >= 4)
        {
            var dest = callInstruction.Operands[1];
            var a = callInstruction.Operands[2];
            var b = callInstruction.Operands[3];
            callInstruction.OpCode = OpCode.Modulo;
            callInstruction.SetOperands(dest, a, b);
            callInstruction.NativeFloatBits = pltName == "fmodf" ? (byte)32 : (byte)64;
            return true;
        }

        // sincosf(x, &sinOut, &cosOut) / sincos(x, &sinOut, &cosOut) -> sinOut = Sin(x); cosOut = Cos(x);
        if (pltName is "sincosf" or "sincos" && callInstruction.Operands.Count >= 4)
        {
            var isFloat = pltName == "sincosf";
            var sinMethod = FindPltMathMethod(appContext, isFloat ? "sinf" : "sin");
            var cosMethod = FindPltMathMethod(appContext, isFloat ? "cosf" : "cos");
            if (sinMethod != null && cosMethod != null)
            {
                var argBase = callInstruction.OpCode == OpCode.CallVoid ? 1 : 2;
                if (callInstruction.Operands.Count >= argBase + 3)
                {
                    var defs = BuildLocalDefinitions(method.ControlFlowGraph!);
                    var xArg = callInstruction.Operands[argBase];
                    var sinPtr = callInstruction.Operands[argBase + 1];
                    var cosPtr = callInstruction.Operands[argBase + 2];
                    var sinLocal = TryGetAddressedLocal(sinPtr, defs);
                    var cosLocal = TryGetAddressedLocal(cosPtr, defs);
                    var fType = isFloat ? appContext.SystemTypes.SystemSingleType : appContext.SystemTypes.SystemDoubleType;
                    var fBits = isFloat ? (byte)32 : (byte)64;

                    var sinDest = sinLocal ?? new LocalVariable($"sincos_s_{callInstruction.Index}", new Register(null, $"SINCOS_S_{callInstruction.Index}")) { Type = fType };
                    var cosDest = cosLocal ?? new LocalVariable($"sincos_c_{callInstruction.Index}", new Register(null, $"SINCOS_C_{callInstruction.Index}")) { Type = fType };
                    if (sinLocal == null) method.Locals.Add(sinDest);
                    if (cosLocal == null) method.Locals.Add(cosDest);

                    var idx = block.Instructions.IndexOf(callInstruction);
                    callInstruction.OpCode = OpCode.Call;
                    callInstruction.SetOperands(sinMethod, sinDest, xArg);
                    callInstruction.ImplicitDefinition = null;
                    callInstruction.NativeFloatBits = fBits;

                    var insertAt = idx + 1;
                    if (sinLocal == null && sinPtr is LocalVariable sinPtrLv)
                        block.Instructions.Insert(insertAt++, new Instruction(callInstruction.Index, OpCode.Move, new MemoryOperand(sinPtrLv), sinDest) { NativeFloatBits = fBits });

                    block.Instructions.Insert(insertAt++, new Instruction(callInstruction.Index, OpCode.Call, cosMethod, cosDest, xArg) { NativeFloatBits = fBits });
                    if (cosLocal == null && cosPtr is LocalVariable cosPtrLv)
                        block.Instructions.Insert(insertAt, new Instruction(callInstruction.Index, OpCode.Move, new MemoryOperand(cosPtrLv), cosDest) { NativeFloatBits = fBits });

                    return true;
                }
            }
        }

        // modf returns a signed fraction and writes the truncated value through its pointer.
        if (pltName is "modf" or "modff" && callInstruction.OpCode == OpCode.Call && callInstruction.Operands.Count >= 4)
        {
            var isFloat = pltName == "modff";

            var defs = BuildLocalDefinitions(method.ControlFlowGraph!);
            var fracDest = callInstruction.Operands[1];
            var xArg = callInstruction.Operands[2];
            var intPtr = callInstruction.Operands[3];
            var intLocal = TryGetAddressedLocal(intPtr, defs);
            var fType = isFloat ? appContext.SystemTypes.SystemSingleType : appContext.SystemTypes.SystemDoubleType;
            var fBits = isFloat ? (byte)32 : (byte)64;

            var intDest = intLocal ?? new LocalVariable($"modf_i_{callInstruction.Index}", new Register(null, $"MODF_I_{callInstruction.Index}")) { Type = fType };
            if (intLocal == null) method.Locals.Add(intDest);

            var idx = block.Instructions.IndexOf(callInstruction);
            callInstruction.OpCode = OpCode.FloatTruncate;
            callInstruction.SetOperands(intDest, xArg);
            callInstruction.ImplicitDefinition = null;
            callInstruction.NativeFloatBits = fBits;

            var insertAt = idx + 1;
            if (intLocal == null && intPtr is LocalVariable intPtrLv)
                block.Instructions.Insert(insertAt++, new Instruction(callInstruction.Index, OpCode.Move, new MemoryOperand(intPtrLv), intDest) { NativeFloatBits = fBits });

            if (!ReferenceEquals(fracDest, intDest))
                block.Instructions.Insert(insertAt, new Instruction(callInstruction.Index, OpCode.FloatFraction, fracDest, xArg) { NativeFloatBits = fBits });
            return true;
        }

        // exp2f(x) -> Mathf.Pow(2f, x), exp2(x) -> Math.Pow(2.0, x)
        if (pltName is "exp2f" or "exp2" && callInstruction.OpCode == OpCode.Call && callInstruction.Operands.Count >= 3)
        {
            var powMethod = FindPltMathMethod(appContext, pltName == "exp2f" ? "powf" : "pow");
            if (powMethod != null)
            {
                var dest = callInstruction.Operands[1];
                var arg = callInstruction.Operands[2];
                IOperand baseTwo = pltName == "exp2f" ? new FloatLiteral(2.0f) : new DoubleLiteral(2.0);
                callInstruction.SetOperands(powMethod, dest, baseTwo, arg);
                return true;
            }
        }

        // log2f(x) -> Mathf.Log(x, 2f) / log2(x) -> Math.Log(x, 2.0)
        if (pltName is "log2f" or "log2" && callInstruction.OpCode == OpCode.Call && callInstruction.Operands.Count >= 3)
        {
            var isFloat = pltName == "log2f";
            var log2Base = FindPltMathMethod(appContext, isFloat ? "logf2" : "log2base");
            if (log2Base != null)
            {
                var dest = callInstruction.Operands[1];
                var arg = callInstruction.Operands[2];
                IOperand baseTwo = isFloat ? new FloatLiteral(2.0f) : new DoubleLiteral(2.0);
                callInstruction.SetOperands(log2Base, dest, arg, baseTwo);
                return true;
            }
        }

        // Compiler-emitted large struct zero-init / copy (`memset(&dst, 0, size)` / `memcpy(&dst, &src, size)`)
        if (pltName is "memset" or "memcpy" or "memmove")
        {
            var argBase = callInstruction.OpCode == OpCode.CallVoid ? 1 : 2;
            if (callInstruction.Operands.Count >= argBase + 2)
            {
                var defs = BuildLocalDefinitions(method.ControlFlowGraph!);
                var dstArg = callInstruction.Operands[argBase];
                var srcOrValArg = callInstruction.Operands[argBase + 1];
                var dstLocal = TryGetAddressedLocal(dstArg, defs);

                if (pltName == "memset")
                {
                    if (dstLocal != null)
                    {
                        callInstruction.OpCode = OpCode.Move;
                        callInstruction.SetOperands(dstLocal, new Immediate(0));
                        return true;
                    }
                    callInstruction.OpCode = OpCode.Nop;
                    callInstruction.SetOperands();
                    return true;
                }

                // memcpy / memmove
                var srcLocal = TryGetAddressedLocal(srcOrValArg, defs);
                if (dstLocal != null && srcLocal != null)
                {
                    callInstruction.OpCode = OpCode.Move;
                    callInstruction.SetOperands(dstLocal, srcLocal);
                    return true;
                }
                if (dstLocal != null && srcOrValArg is LocalVariable srcPtr)
                {
                    callInstruction.OpCode = OpCode.Move;
                    callInstruction.SetOperands(dstLocal, new MemoryOperand(srcPtr));
                    return true;
                }
                if (srcLocal != null && dstArg is LocalVariable dstPtr)
                {
                    callInstruction.OpCode = OpCode.Move;
                    callInstruction.SetOperands(new MemoryOperand(dstPtr), srcLocal);
                    return true;
                }

                callInstruction.OpCode = OpCode.Nop;
                callInstruction.SetOperands();
                return true;
            }
        }

        var mapped = FindPltMathMethod(appContext, pltName);
        if (mapped == null)
            return false;

        callInstruction.SetOperand(0, mapped);
        return true;
    }

    private static void NeutralizeArm64StackCanaryReads(ISILControlFlowGraph cfg)
    {
        // AArch64 Linux/Android ABI reserves [TPIDR_EL0 + 0x28] exclusively for the C/C++ stack smash
        // protector guard (__stack_chk_guard). Managed IL never accesses TLS+0x28 directly, so replacing
        // every [SYSREG+0x28] (or copy-of-SYSREG+0x28) operand with 0 lets ConstantFolder/ConstantBranchFolder
        // eliminate the compiler-generated stack-canary check cleanly.
        var sysregCopies = new HashSet<LocalVariable>();
        foreach (var def in cfg.Instructions)
        {
            if (def.OpCode == OpCode.Move
                && def.Destination is LocalVariable dst
                && def.Operands.Count >= 2
                && def.Operands[1] is LocalVariable { Register.Name: "SYSREG" })
            {
                sysregCopies.Add(dst);
            }
        }

        foreach (var instruction in cfg.Instructions)
        {
            var startIdx = instruction.OpCode == OpCode.Move ? 1 : 0;
            for (var i = startIdx; i < instruction.Operands.Count; i++)
            {
                if (instruction.Operands[i] is MemoryOperand { Index: null, Scale: 0, Addend: 0x28, Base: LocalVariable baseLoc }
                    && (baseLoc.Register.Name == "SYSREG" || sysregCopies.Contains(baseLoc)))
                {
                    instruction.SetOperand(i, new Immediate(0));
                }
            }
        }
    }

    private static MethodAnalysisContext? FindPltMathMethod(ApplicationAnalysisContext appContext, string pltName)
    {
        return PltMathMethodCache.GetOrAdd((appContext, pltName), static key =>
        {
            var (app, sym) = key;
            (string typeNs, string typeName, string methodName, bool isFloat, int paramCount) = sym switch
            {
                "sinf" => ("UnityEngine", "Mathf", "Sin", true, 1),
                "cosf" => ("UnityEngine", "Mathf", "Cos", true, 1),
                "tanf" => ("UnityEngine", "Mathf", "Tan", true, 1),
                "asinf" => ("UnityEngine", "Mathf", "Asin", true, 1),
                "acosf" => ("UnityEngine", "Mathf", "Acos", true, 1),
                "atanf" => ("UnityEngine", "Mathf", "Atan", true, 1),
                "atan2f" => ("UnityEngine", "Mathf", "Atan2", true, 2),
                "expf" => ("UnityEngine", "Mathf", "Exp", true, 1),
                "logf" => ("UnityEngine", "Mathf", "Log", true, 1),
                "log10f" => ("UnityEngine", "Mathf", "Log10", true, 1),
                "powf" => ("UnityEngine", "Mathf", "Pow", true, 2),
                "sqrtf" => ("UnityEngine", "Mathf", "Sqrt", true, 1),
                "ceilf" => ("UnityEngine", "Mathf", "Ceil", true, 1),
                "floorf" => ("UnityEngine", "Mathf", "Floor", true, 1),
                "roundf" => ("UnityEngine", "Mathf", "Round", true, 1),
                "truncf" => ("System", "MathF", "Truncate", true, 1),
                "fabsf" => ("UnityEngine", "Mathf", "Abs", true, 1),
                "fmaxf" => ("UnityEngine", "Mathf", "Max", true, 2),
                "fminf" => ("UnityEngine", "Mathf", "Min", true, 2),
                "logf2" => ("UnityEngine", "Mathf", "Log", true, 2),
                "sin" => ("System", "Math", "Sin", false, 1),
                "cos" => ("System", "Math", "Cos", false, 1),
                "tan" => ("System", "Math", "Tan", false, 1),
                "asin" => ("System", "Math", "Asin", false, 1),
                "acos" => ("System", "Math", "Acos", false, 1),
                "atan" => ("System", "Math", "Atan", false, 1),
                "atan2" => ("System", "Math", "Atan2", false, 2),
                "exp" => ("System", "Math", "Exp", false, 1),
                "log" => ("System", "Math", "Log", false, 1),
                "log2base" => ("System", "Math", "Log", false, 2),
                "log10" => ("System", "Math", "Log10", false, 1),
                "pow" => ("System", "Math", "Pow", false, 2),
                "sqrt" => ("System", "Math", "Sqrt", false, 1),
                "ceil" => ("System", "Math", "Ceiling", false, 1),
                "floor" => ("System", "Math", "Floor", false, 1),
                "round" => ("System", "Math", "Round", false, 1),
                "trunc" => ("System", "Math", "Truncate", false, 1),
                "fabs" => ("System", "Math", "Abs", false, 1),
                "fmax" => ("System", "Math", "Max", false, 2),
                "fmin" => ("System", "Math", "Min", false, 2),
                _ => ("", "", "", false, 0),
            };
            if (paramCount == 0)
                return null;

            var paramTypeName = isFloat ? "System.Single" : "System.Double";
            var fullTypeName = $"{typeNs}.{typeName}";

            foreach (var asm in app.Assemblies)
            {
                var type = asm.GetTypeByFullName(fullTypeName);
                if (type == null) continue;
                var m = type.Methods.FirstOrDefault(x =>
                    x.IsStatic && x.Name == methodName && x.Parameters.Count == paramCount
                    && x.Parameters.All(p => p.ParameterType.FullName == paramTypeName));
                if (m != null)
                    return m;
            }

            // Fallback from UnityEngine.Mathf to System.MathF if present
            if (isFloat)
            {
                foreach (var asm in app.Assemblies)
                {
                    var type = asm.GetTypeByFullName("System.MathF");
                    if (type == null) continue;
                    var m = type.Methods.FirstOrDefault(x =>
                        x.IsStatic && x.Name == methodName && x.Parameters.Count == paramCount
                        && x.Parameters.All(p => p.ParameterType.FullName == paramTypeName));
                    if (m != null)
                        return m;
                }
            }

            return null;
        });
    }

    private static readonly bool SpecializeSharedGenerics = System.Environment.GetEnvironmentVariable("CPP2IL_SPECIALIZE_SHARED_GENERIC") != "0";

    private static bool IsFullySharedGenericPlaceholder(TypeAnalysisContext? type)
        => type?.FullName is "Unity.IL2CPP.Metadata.__Il2CppFullySharedGenericType"
            or "Unity.IL2CPP.Metadata.__Il2CppFullySharedGenericStructType";

    private static bool IsSharedGenericArg(TypeAnalysisContext? type)
    {
        if (type == null)
            return false;

        if (type.FullName is "System.Object" or "System.__Canon"
            || IsFullySharedGenericPlaceholder(type))
            return true;

        return type switch
        {
            SzArrayTypeAnalysisContext arr => IsSharedGenericArg(arr.ElementType),
            ByRefTypeAnalysisContext byRef => IsSharedGenericArg(byRef.ElementType),
            GenericInstanceTypeAnalysisContext git => git.GenericArguments.Any(IsSharedGenericArg),
            _ => false,
        };
    }

    internal static bool IsSharedInterlockedCompareExchange(MethodAnalysisContext method)
        => method is ConcreteGenericMethodAnalysisContext
        {
            Name: "CompareExchange",
            DeclaringType.FullName: "System.Threading.Interlocked",
            MethodGenericParameters.Count: 1
        } c
        && (IsSharedGenericArg(c.MethodGenericParameters[0])
            || c.MethodGenericParameters[0].FullName == "System.IntPtr");

    internal static bool HasSharedGenericArgument(MethodAnalysisContext method)
    {
        if (method is not ConcreteGenericMethodAnalysisContext concrete)
            return false;

        if (IsSharedInterlockedCompareExchange(concrete))
            return true;

        return concrete.TypeGenericParameters.Any(IsSharedGenericArg)
            || concrete.MethodGenericParameters.Any(IsSharedGenericArg);
    }

    internal static bool TypeContainsSharedGenericArg(TypeAnalysisContext? type)
    {
        if (type == null)
            return false;
        if (IsSharedGenericArg(type))
            return true;
        if (type is ByRefTypeAnalysisContext byRef)
            return TypeContainsSharedGenericArg(byRef.ElementType);
        if (type is SzArrayTypeAnalysisContext arr)
            return TypeContainsSharedGenericArg(arr.ElementType);
        if (type is GenericInstanceTypeAnalysisContext git)
            return git.GenericArguments.Any(TypeContainsSharedGenericArg);
        return false;
    }

    /// <summary>
    /// 按给定偏移量在托管类型（引用类或非装箱值类型）内解析与期望类型精确匹配的字段路径，
    /// 用于将 <c>Add ptr, obj, fieldOffset</c> / <c>Or ptr, &amp;structLocal, offset</c> 折叠为 <c>AddressOf(FieldReference)</c>（CIL <c>ldflda</c>）。
    /// </summary>
    internal static bool TryFindStaticFieldAtOffset(TypeAnalysisContext ownerType, long offset)
    {
        if (offset < 0)
            return false;

        var target = ownerType is GenericInstanceTypeAnalysisContext gen ? gen.GenericType : ownerType;
        for (var cur = target; cur != null; cur = cur.BaseType)
        {
            foreach (var f in cur.Fields)
            {
                if (!f.IsStatic || (f.Attributes & FieldAttributes.Literal) != 0)
                    continue;
                var fOff = f.BackingData?.FieldOffset;
                if (fOff == offset)
                    return true;
                if (fOff.HasValue && fOff.Value < offset && f.FieldType is { IsValueType: true, IsEnumType: false } nestedVt
                    && TryFindUnboxedStructFieldPath(nestedVt, (int)(offset - fOff.Value), out _, out _))
                    return true;
            }
        }
        return false;
    }

    internal static (FieldAnalysisContext Outer, FieldAnalysisContext[] Path)? ResolveFieldPathMatchingType(
        TypeAnalysisContext ownerType,
        long offset,
        bool isUnboxedValueType,
        TypeAnalysisContext expectedFieldType)
    {
        if (offset < 0
            || ownerType is RuntimeClassTypeAnalysisContext or RgctxTableTypeAnalysisContext
                or MethodRgctxTableTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext
                or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext
                or SzArrayTypeAnalysisContext or PointerTypeAnalysisContext or ByRefTypeAnalysisContext)
            return null;

        (FieldAnalysisContext Outer, FieldAnalysisContext[] Path)? resolved;
        if (isUnboxedValueType || ownerType.IsValueType)
        {
            resolved = ResolveStructFieldAtUnboxedOffset(ownerType, offset);
        }
        else if (ownerType is GenericInstanceTypeAnalysisContext gitOwner)
        {
            resolved = GenericInstanceFieldLayout.FindFieldPathAtOffset(gitOwner.GenericType, offset, gitOwner.GenericArguments, allowNestedDescent: true);
        }
        else if (ownerType.GenericParameters.Count > 0)
        {
            resolved = GenericInstanceFieldLayout.FindFieldPathAtOffset(ownerType, offset, null, allowNestedDescent: true);
        }
        else
        {
            var exact = FindFieldAtExactOffset(ownerType, offset);
            resolved = exact != null
                ? (exact, [])
                : ResolveNestedField(ownerType, offset, isStatic: false);
        }

        if (resolved == null)
            return null;

        var outer = resolved.Value.Outer;
        var path = resolved.Value.Path;
        var currentType = path.Length > 0 ? path[^1].FieldType : outer.FieldType;

        if (FieldTypeMatchesExpected(currentType, expectedFieldType))
            return (outer, path);

        // 若偏移恰好落在某个值类型结构体字段起始处，尝试沿 0 偏移向下钻取首字段匹配期望类型（如 obj.rect.m_XMin.ToString()）
        var extended = path.ToList();
        for (var depth = 0; depth < 4 && currentType.IsValueType && !currentType.IsEnumType; depth++)
        {
            var inner = ResolveStructFieldAtUnboxedOffset(currentType, 0);
            if (inner == null)
                break;

            extended.Add(inner.Value.Outer);
            extended.AddRange(inner.Value.Path);
            currentType = extended[^1].FieldType;

            if (FieldTypeMatchesExpected(currentType, expectedFieldType))
                return (outer, extended.ToArray());
        }

        return null;
    }

    private static bool IsVectorOrFloatRegister(string? name)
    {
        if (string.IsNullOrEmpty(name) || name!.Length < 2)
            return false;

        if ((name[0] is 'V' or 'S' or 'D' or 'Q') && char.IsDigit(name[1]))
            return true;

        return name.StartsWith("xmm", System.StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("ymm", System.StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("zmm", System.StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 按给定静态字段区偏移在类型静态字段内解析与期望类型匹配的字段路径（用于静态事件/静态 ref 字段的 <c>ldsflda</c> 折叠）。
    /// </summary>
    internal static (FieldAnalysisContext Outer, FieldAnalysisContext[] Path)? ResolveStaticFieldPathMatchingType(
        TypeAnalysisContext ownerType,
        long offset,
        TypeAnalysisContext expectedFieldType)
    {
        var resolved = ResolveStaticFieldAtOffset(ownerType, offset);
        if (resolved == null)
            return null;

        var outer = resolved.Value.Outer;
        var path = resolved.Value.Path;
        var currentType = path.Length > 0 ? path[^1].FieldType : outer.FieldType;

        if (FieldTypeMatchesExpected(currentType, expectedFieldType))
            return (outer, path);

        var extended = path.ToList();
        for (var depth = 0; depth < 4 && currentType.IsValueType && !currentType.IsEnumType; depth++)
        {
            var inner = ResolveStructFieldAtUnboxedOffset(currentType, 0);
            if (inner == null)
                break;

            extended.Add(inner.Value.Outer);
            extended.AddRange(inner.Value.Path);
            currentType = extended[^1].FieldType;

            if (FieldTypeMatchesExpected(currentType, expectedFieldType))
                return (outer, extended.ToArray());
        }

        return null;
    }

    private static bool FieldTypeMatchesExpected(TypeAnalysisContext actual, TypeAnalysisContext expected)
    {
        if (ReferenceEquals(actual, expected) || actual.FullName == expected.FullName)
            return true;

        // Shared generic methods (e.g. Interlocked.CompareExchange<System.Object>(ref !!0, !!0, !!0))
        // share one compiled machine-code body across all reference-type T. Accepting any reference-type
        // field for ref System.Object / System.__Canon / generic parameter lets FoldFieldAddressArguments
        // fold `this + fieldOffset` into `ldflda`, which SpecializeSharedGenericCalls then specializes to T.
        if (expected is GenericParameterTypeAnalysisContext || IsFullySharedGenericPlaceholder(expected))
            return true;

        if (!actual.IsValueType && expected.FullName is "System.Object" or "System.__Canon")
            return true;

        if (actual is GenericInstanceTypeAnalysisContext aGit
            && expected is GenericInstanceTypeAnalysisContext eGit
            && aGit.GenericType.FullName == eGit.GenericType.FullName
            && aGit.GenericArguments.Count == eGit.GenericArguments.Count)
        {
            return true;
        }

        return false;
    }

    private static GenericInstanceTypeAnalysisContext? FindMatchingGenericInstanceInHierarchy(
        TypeAnalysisContext? type,
        TypeAnalysisContext? targetGenericDef)
    {
        if (type == null || targetGenericDef == null)
            return null;

        if (type is ByRefTypeAnalysisContext byRef)
            type = byRef.ElementType;

        var depth = 0;
        for (var cur = type; cur != null && depth < 16; cur = cur.BaseType, depth++)
        {
            if (cur is GenericInstanceTypeAnalysisContext git && ReferenceEquals(git.GenericType, targetGenericDef))
                return git;
        }

        return null;
    }

    private static TypeAnalysisContext? TryGetOperandType(IOperand op) => op switch
    {
        LocalVariable lv => lv.Type,
        FieldReference fr => fr.ResultType,
        ArrayAccess aa => (aa.Array.Type as SzArrayTypeAnalysisContext)?.ElementType,
        AddressOf { Target: LocalVariable alv } => alv.Type,
        AddressOf { Target: FieldReference afr } => afr.ResultType,
        AddressOf { Target: ArrayAccess aaa } => (aaa.Array.Type as SzArrayTypeAnalysisContext)?.ElementType,
        _ => null,
    };

    /// <summary>
    /// 在类型/字段解析 fixpoint 中，将退化为共享泛型代表（例如 <c>List&lt;object&gt;.get_Item</c>、
    /// <c>List&lt;object&gt;.Add</c>、<c>List&lt;object&gt;.Find(Predicate&lt;object&gt;)</c>）的已解析调用，
    /// 根据接收者 <c>this</c> 和实参的已知具体泛型类型反向特化回真实实例化方法（例如 <c>List&lt;PlayerDirection&gt;.get_Item</c>），
    /// 并同步升级被污染为 <c>System.Object</c> 的返回值局部类型。
    /// </summary>
    public static bool SpecializeSharedGenericCalls(MethodAnalysisContext method)
    {
        if (!SpecializeSharedGenerics || method.ControlFlowGraph == null)
            return false;

        var changed = false;

        foreach (var instruction in method.ControlFlowGraph.Instructions)
        {
            if (!instruction.IsCall || instruction.Operands.Count == 0)
                continue;

            if (instruction.Operands[0] is not ConcreteGenericMethodAnalysisContext concrete)
                continue;

            if (!HasSharedGenericArgument(concrete))
                continue;

            var baseMethod = concrete.BaseMethodContext;
            var declaringDef = baseMethod.DeclaringType;
            if (declaringDef == null)
                continue;

            var typeCount = concrete.TypeGenericParameters.Count;
            var methodCount = concrete.MethodGenericParameters.Count;
            if (typeCount != declaringDef.GenericParameters.Count)
                continue;
            if (methodCount != 0 && methodCount != baseMethod.GenericParameters.Count)
                continue;

            var newTypeArgs = concrete.TypeGenericParameters.ToArray();
            var newMethodArgs = concrete.MethodGenericParameters.ToArray();
            var specializedAny = false;

            var firstArg = instruction.OpCode == OpCode.CallVoid ? 1 : 2;

            // 1) 从实例接收者 `this` 的具体泛型类型特化 TypeGenericParameters
            if (!concrete.IsStatic && typeCount > 0 && firstArg < instruction.Operands.Count)
            {
                var recvType = TryGetOperandType(instruction.Operands[firstArg]);
                var actualOwner = FindMatchingGenericInstanceInHierarchy(recvType, declaringDef);
                if (actualOwner != null && actualOwner.GenericArguments.Count == typeCount)
                {
                    for (var i = 0; i < typeCount; i++)
                    {
                        var candidateArg = actualOwner.GenericArguments[i];
                        var allowGenericParam = IsFullySharedGenericPlaceholder(newTypeArgs[i]);
                        if (IsSharedGenericArg(newTypeArgs[i]) && !IsSharedGenericArg(candidateArg)
                            && (allowGenericParam || candidateArg is not GenericParameterTypeAnalysisContext))
                        {
                            newTypeArgs[i] = candidateArg;
                            specializedAny = true;
                        }
                    }
                }
            }

            var isSharedInterlocked = IsSharedInterlockedCompareExchange(concrete);
            bool IsReplaceableSlot(TypeAnalysisContext? slot) =>
                IsSharedGenericArg(slot) || (isSharedInterlocked && slot?.FullName == "System.IntPtr");

            // 2) 若仍有共享泛型槽位，从实参类型结构反推 Type/Method 泛型参数
            var hasRemainingShared = newTypeArgs.Any(IsReplaceableSlot) || newMethodArgs.Any(IsReplaceableSlot);
            if (hasRemainingShared)
            {
                var paramStart = firstArg + (concrete.IsStatic ? 0 : 1);
                var inferredType = new TypeAnalysisContext?[typeCount];
                var inferredMethod = new TypeAnalysisContext?[methodCount];
                var conflictType = new bool[typeCount];
                var conflictMethod = new bool[methodCount];
                var exactByRefType = new bool[typeCount];
                var exactByRefMethod = new bool[methodCount];

                var paramLimit = System.Math.Min(baseMethod.Parameters.Count, instruction.Operands.Count - paramStart);
                for (var p = 0; p < paramLimit; p++)
                {
                    var actualArgType = TryGetOperandType(instruction.Operands[paramStart + p]);
                    if (actualArgType == null || IsReplaceableSlot(actualArgType))
                        continue;

                    InferGenericArgsFromPair(
                        baseMethod.Parameters[p].ParameterType,
                        actualArgType,
                        newTypeArgs,
                        newMethodArgs,
                        inferredType,
                        conflictType,
                        exactByRefType,
                        inferredMethod,
                        conflictMethod,
                        exactByRefMethod);
                }

                for (var i = 0; i < typeCount; i++)
                {
                    if (!conflictType[i] && inferredType[i] is { } inf
                        && IsReplaceableSlot(newTypeArgs[i]) && !IsReplaceableSlot(inf))
                    {
                        newTypeArgs[i] = inf;
                        specializedAny = true;
                    }
                }

                for (var i = 0; i < methodCount; i++)
                {
                    if (!conflictMethod[i] && inferredMethod[i] is { } inf
                        && IsReplaceableSlot(newMethodArgs[i]) && !IsReplaceableSlot(inf))
                    {
                        newMethodArgs[i] = inf;
                        specializedAny = true;
                    }
                }
            }

            if (!specializedAny)
                continue;

            var specialized = new ConcreteGenericMethodAnalysisContext(baseMethod, newTypeArgs, newMethodArgs);
            instruction.SetOperand(0, specialized);
            changed = true;

            // 同步升级之前被共享泛型污染成 System.Object / __Il2CppFullySharedGenericType / IntPtr(CompareExchange ICF) / StaticFieldStorage 的返回值局部变量
            if (instruction.OpCode == OpCode.Call
                && instruction.Operands.Count > 1
                && instruction.Operands[1] is LocalVariable dest
                && (dest.Type == null || TypeContainsSharedGenericArg(dest.Type)
                    || (isSharedInterlocked && (dest.Type.FullName == "System.IntPtr" || dest.Type is StaticFieldStorageTypeAnalysisContext)))
                && !TypeContainsSharedGenericArg(specialized.ReturnType))
            {
                dest.Type = specialized.ReturnType;
            }

            if (isSharedInterlocked && !specialized.ReturnType.IsValueType)
            {
                var pStart = firstArg + (specialized.IsStatic ? 0 : 1);
                for (var p = 1; p < specialized.Parameters.Count && pStart + p < instruction.Operands.Count; p++)
                {
                    if (instruction.Operands[pStart + p] is LocalVariable argLv
                        && (argLv.Type?.FullName == "System.IntPtr" || argLv.Type is StaticFieldStorageTypeAnalysisContext))
                        argLv.Type = specialized.ReturnType;
                }
            }
        }

        return changed;
    }

    private static void InferGenericArgsFromPair(
        TypeAnalysisContext pattern,
        TypeAnalysisContext actual,
        TypeAnalysisContext[] currentTypeArgs,
        TypeAnalysisContext[] currentMethodArgs,
        TypeAnalysisContext?[] inferredType,
        bool[] conflictType,
        bool[] exactByRefType,
        TypeAnalysisContext?[] inferredMethod,
        bool[] conflictMethod,
        bool[] exactByRefMethod)
    {
        var isDirectByRef = false;
        if (pattern is ByRefTypeAnalysisContext pRef)
        {
            isDirectByRef = pRef.ElementType is GenericParameterTypeAnalysisContext;
            pattern = pRef.ElementType;
            if (actual is ByRefTypeAnalysisContext aRef)
                actual = aRef.ElementType;
        }

        if (pattern is GenericParameterTypeAnalysisContext gp)
        {
            var idx = gp.Index;
            var isTypeVar = gp.Type == LibCpp2IL.BinaryStructures.Il2CppTypeEnum.IL2CPP_TYPE_VAR;
            var currentSlots = isTypeVar ? currentTypeArgs : currentMethodArgs;
            var targets = isTypeVar ? inferredType : inferredMethod;
            var conflicts = isTypeVar ? conflictType : conflictMethod;
            var exactByRef = isTypeVar ? exactByRefType : exactByRefMethod;

            if (idx < 0 || idx >= targets.Length)
                return;

            var isFullySharedSlot = idx < currentSlots.Length && IsFullySharedGenericPlaceholder(currentSlots[idx]);
            if (IsSharedGenericArg(actual))
                return;
            if (actual is RuntimeClassTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext
                or RgctxTableTypeAnalysisContext or MethodRgctxTableTypeAnalysisContext
                or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext
                or PointerTypeAnalysisContext)
                return;
            if (!isFullySharedSlot && actual is GenericParameterTypeAnalysisContext)
                return;

            // System.Object / System.__Canon 共享代表仅覆盖引用类型；
            // Unity 2022+ __Il2CppFullySharedGenericType 共享代表同时覆盖值类型与引用类型。
            if (!isFullySharedSlot && actual.IsValueType)
                return;

            // CLR `ref T` (ByRef) is strictly invariant, so a direct `ref T` argument uniquely pins T
            // even when companion by-value arguments hold a base type (e.g. `System.Delegate` from
            // `Delegate.Combine` passed alongside `ref this.onEvent` to `Interlocked.CompareExchange<T>`).
            if (isDirectByRef)
            {
                if (!exactByRef[idx])
                {
                    targets[idx] = actual;
                    exactByRef[idx] = true;
                    conflicts[idx] = false;
                }
                else if (!IsSameType(targets[idx], actual))
                {
                    conflicts[idx] = true;
                }
            }
            else if (!exactByRef[idx])
            {
                if (targets[idx] == null)
                    targets[idx] = actual;
                else if (!IsSameType(targets[idx], actual))
                {
                    // When by-value arguments share an inheritance hierarchy (e.g. `System.Delegate` from
                    // `Delegate.Combine` alongside `Action<...>` comparand), keep the more derived concrete type.
                    if (IsSubclassOrSame(actual, targets[idx]!))
                        targets[idx] = actual;
                    else if (!IsSubclassOrSame(targets[idx]!, actual))
                        conflicts[idx] = true;
                }
            }
            return;
        }

        if (pattern is SzArrayTypeAnalysisContext pArr && actual is SzArrayTypeAnalysisContext aArr)
        {
            InferGenericArgsFromPair(pArr.ElementType, aArr.ElementType, currentTypeArgs, currentMethodArgs, inferredType, conflictType, exactByRefType, inferredMethod, conflictMethod, exactByRefMethod);
            return;
        }

        if (pattern is GenericInstanceTypeAnalysisContext pGit)
        {
            var matchedActual = FindMatchingGenericInstanceInHierarchy(actual, pGit.GenericType);
            if (matchedActual != null && matchedActual.GenericArguments.Count == pGit.GenericArguments.Count)
            {
                for (var i = 0; i < pGit.GenericArguments.Count; i++)
                    InferGenericArgsFromPair(pGit.GenericArguments[i], matchedActual.GenericArguments[i], currentTypeArgs, currentMethodArgs, inferredType, conflictType, exactByRefType, inferredMethod, conflictMethod, exactByRefMethod);
            }
        }
    }

    private static bool IsSubclassOrSame(TypeAnalysisContext derived, TypeAnalysisContext baseType)
    {
        var seen = new HashSet<string>(System.StringComparer.Ordinal);
        for (var cur = derived; cur != null && seen.Add(cur.FullName); cur = cur.BaseType)
        {
            if (IsSameType(cur, baseType))
                return true;
        }
        return false;
    }
}
