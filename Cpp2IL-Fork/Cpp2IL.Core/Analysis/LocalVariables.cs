using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

public static class LocalVariables
{
    public static int MaxTypePropagationLoopCount = 5000;

    // CPP2IL_INT_ARITH=1 lets add/sub/mul type their result from an integer operand, like the bitwise ops
    // already do. Opt-in, and measured worse: those opcodes are also how pointers are walked, and turning
    // this on adds 351 markers. Kept only so the experiment can be repeated.
    private static readonly bool IntegerArithmetic = Environment.GetEnvironmentVariable("CPP2IL_INT_ARITH") == "1";

    // Types the locals nothing else could type, whose only definition is a constant. On by default
    // (CPP2IL_CONST_INT=0 disables); worth +28 strict-compilable methods on the two Assembly-CSharp DLLs.
    private static readonly bool ConstantLocalsAreIntegers = Environment.GetEnvironmentVariable("CPP2IL_CONST_INT") != "0";

    // Resolves a copy whose two ends carry contradictory types. On by default; CPP2IL_UNIFY_COPIES=0 disables.
    // Measured neutral: STRICT 11,363 -> 11,361, ilverify 762 -> 759. The contradictory copies it targets
    // are real, but almost none of them reach a slot that fails verification, so it buys nothing while it
    // does overwrite a type the inference had settled on. Off; CPP2IL_UNIFY_COPIES=1 to retry.
    private static readonly bool UnifyCopies = Environment.GetEnvironmentVariable("CPP2IL_UNIFY_COPIES") == "1";

    // Folds [L+d] where L=B+k back into [B+k+d] so field resolution can see a base it is able to type. On
    // by default (CPP2IL_FOLD_ADDR=0 disables): the single largest measured win, 3,634 -> 4,339 strict
    // methods on its own, and it drops 1,165 markers.
    private static readonly string? FoldAddressSetting = Environment.GetEnvironmentVariable("CPP2IL_FOLD_ADDR");
    private static readonly bool FoldAddressArithmetic = FoldAddressSetting != "0";

    // CPP2IL_FOLD_ADDR=2 also deletes the add once nothing reads it. Not the default: it edits the control
    // flow graph and measured exactly neutral on strict compilation, so there is nothing to buy the risk.
    private static readonly bool RemoveFoldedAdds = FoldAddressSetting == "2";

    // Locals no inference may write to for the duration of one pass. See SetTypeIfUnknown.
    [ThreadStatic] private static HashSet<LocalVariable>? _blockedFromTyping;

    private const long StaticFieldsOffset64 = 0xB8;
    private const long StaticFieldsOffset32 = 0x5C;

    public static void CreateAll(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph!;
        var instructions = cfg.Instructions;

        // Get all registers
        var registers = new List<Register>();
        foreach (var instruction in instructions)
            registers.AddRange(GetRegisters(instruction));

        // Remove duplicates
        registers = registers.Distinct().ToList();

        // Map those to locals
        var locals = new Dictionary<Register, LocalVariable>();
        for (var i = 0; i < registers.Count; i++)
        {
            var register = registers[i];
            locals.Add(register, new LocalVariable($"v{i}", register));
        }

        // Replace registers with locals
        foreach (var instruction in instructions)
        {
            for (var i = 0; i < instruction.Operands.Count; i++)
            {
                var operand = instruction.Operands[i];

                if (operand is Register register)
                    instruction.SetOperand(i, locals[register]);

                if (operand is AddressOf { Target: Register addressed })
                    instruction.SetOperand(i, new AddressOf(locals[addressed]));

                if (operand is MemoryOperand memory)
                {
                    if (memory.Base != null)
                    {
                        var baseRegister = (Register)memory.Base;
                        memory.Base = locals[baseRegister];
                    }

                    if (memory.Index != null)
                    {
                        var index = (Register)memory.Index;
                        memory.Index = locals[index];
                    }

                    instruction.SetOperand(i, memory);
                }
            }
        }

        method.Locals = locals.Select(kv => kv.Value).ToList();

        // Return local names
        var retValIndex = 0;
        foreach (var instruction in instructions)
        {
            if (instruction.OpCode != OpCode.Return || instruction.Operands.Count != 1) continue;

            var returnLocal = (LocalVariable)instruction.Sources[0];

            returnLocal.Name = $"returnVal{retValIndex + 1}";
            returnLocal.IsReturn = true;
            retValIndex++;
        }

        // Add parameter names
        var paramLocals = new List<LocalVariable>();

        var operandOffset = method.IsStatic ? 0 : 1; // 'this'

        // 'this' param
        if (!method.IsStatic && method.Locals.Count > 0 && method.ParameterOperands.Count > 0)
        {
            var thisOperand = (Register)method.ParameterOperands[0];
            var thisLocal = method.Locals.FirstOrDefault(l => l.Register.Number == thisOperand.Number && l.Register.Version == -1);

            if (thisLocal != null)
            {
                thisLocal.Name = "this";
                thisLocal.IsThis = true;
                paramLocals.Add(thisLocal);
            }
            // Under pruned SSA, entry version -1 exists iff the method actually reads 'this' on some path.
            // If X0/RCX only appears at version >= 1, the method never reads 'this' and simply reuses the
            // register for return values or outgoing call arguments - nothing was lost.
        }

        // Check if method has MethodInfo*
        var hasMethodInfo = (method.ParameterOperands.Count - operandOffset) > method.Parameters.Count;
        var methodInfoIndex = method.ParameterOperands.Count - 1;

        // Add normal parameter names
        for (var i = 0; i < method.Parameters.Count; i++)
        {
            var operandIndex = i + operandOffset;
            if (hasMethodInfo && operandIndex == methodInfoIndex)
                break; // Skip MethodInfo*

            if (operandIndex >= method.ParameterOperands.Count)
                break;

            if (method.ParameterOperands[operandIndex] is not Register reg)
                continue;

            var local = method.Locals.FirstOrDefault(l => l.Register.Number == reg.Number && l.Register.Version == -1);
            if (local == null)
                continue;

            local.Name = method.Parameters[i].ParameterName;
            local.ParameterIndex = i;
            paramLocals.Add(local);
        }

        // Add MethodInfo*
        if (hasMethodInfo)
        {
            var methodInfoOperand = (Register)method.ParameterOperands[methodInfoIndex];
            var methodInfoLocal = method.Locals.FirstOrDefault(l => l.Register.Number == methodInfoOperand.Number && l.Register.Version == -1);

            if (methodInfoLocal != null)
            {
                methodInfoLocal.Name = "methodInfo";
                methodInfoLocal.IsMethodInfo = true;
                paramLocals.Add(methodInfoLocal);
            }
        }

        method.ParameterLocals = paramLocals;

        // the hidden return buffer takes the first argument register (or X8 on ARM64). we type it as the return
        // type so stores into it resolve to fields
        if (method.AppContext.Binary.PointerSizeBytes == 8
            && method.AppContext.InstructionSet.CallingConventionResolver?.HiddenReturnBufferRegister(method) is { } bufferRegister
            && method.Locals.FirstOrDefault(l => l.Register.Name == bufferRegister.Name && l.Register.Version == -1) is { } bufferLocal)
        {
            bufferLocal.Name = "returnBuffer";
            bufferLocal.Type = method.ReturnType;
        }
    }

    public static void RemoveUnused(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph!;
        cfg.BuildUseDefLists();

        var usedLocals = new HashSet<LocalVariable>();

        foreach (var block in cfg.Blocks)
        {
            foreach (var usedVar in block.Use.OfType<LocalVariable>())
                usedLocals.Add(usedVar);

            foreach (var definedVar in block.Def.OfType<LocalVariable>())
                usedLocals.Add(definedVar);
        }

        method.Locals.RemoveAll(x => !usedLocals.Contains(x));
    }

    private static List<Register> GetRegisters(Instruction instruction)
    {
        var registers = new List<Register>();

        foreach (var operand in instruction.Operands)
        {
            if (operand is AddressOf { Target: Register addressed })
            {
                if (!registers.Contains(addressed))
                    registers.Add(addressed);
            }

            if (operand is Register register)
            {
                if (!registers.Contains(register))
                    registers.Add(register);
            }

            if (operand is MemoryOperand memory)
            {
                if (memory.Base != null)
                {
                    var baseRegister = (Register)memory.Base;
                    if (!registers.Contains(baseRegister))
                        registers.Add(baseRegister);
                }

                if (memory.Index != null)
                {
                    var index = (Register)memory.Index;
                    if (!registers.Contains(index))
                        registers.Add(index);
                }
            }
        }

        return registers;
    }

    /// <summary>
    /// Resolves field accesses and propagates types together, to a fixpoint, while the method is
    /// still in SSA form (every local has a single, version-stable definition).
    ///
    /// The two are mutually enabling and so cannot be ordered as separate passes: a typed base lets
    /// <see cref="MetadataResolver.ResolveFieldOffsets"/> turn <c>[base + offset]</c> into a
    /// <see cref="FieldReference"/>, a resolved field load types its result with the field's type,
    /// and that result is in turn the base of the next access (directly, or after flowing through
    /// moves/phis). Both steps are monotonic - each only ever resolves an operand or fills a
    /// previously-unknown type - so the loop converges.
    /// </summary>
    public static void ResolveTypesAndFields(MethodAnalysisContext method)
    {
        // Seed types from fixed ground truth - the method's own signature, and type-metadata global
        // loads. Applied once up front and, being applied first, they win over anything inferred later.
        // Structural, type-free, and it changes which locals are dereferenced, so it has to precede both the
        // seeds and DereferencedLocals below.
        if (FoldAddressArithmetic)
            FoldConstantAddressArithmetic(method);

        PropagateFromReturn(method);
        PropagateFromParameters(method);
        SeedRuntimeClassTypes(method);
        SeedNewobjResults(method);
        SeedMethodInfoTypes(method);
        SeedComparisonResults(method);
        SeedLiterals(method);
        SeedThrownExceptions(method);

        // Everywhere there's a CallVoid after a Newobj, we can resolve the constructor call.
        MetadataResolver.ResolveConstructorCalls(method);

        // Everything else is mutually enabling and so runs to a fixpoint: a typed receiver lets an
        // ambiguous call resolve, a resolved call types its return value and arguments, a typed base
        // lets a field offset resolve, a field load types its result, and any of those can be the
        // receiver/base of the next step. Every pass is monotonic - it only resolves an operand or
        // fills a previously-unknown type - so the loop converges.
        // Locals that are dereferenced anywhere hold addresses, so numeric propagation must not
        // claim them (see DereferencedLocals). Computed once: the set only ever shrinks in meaning as
        // memory operands become field references, so using the initial, wider set stays conservative.
        var addressed = DereferencedLocals(method);
        var bitwiseOrShift = CollectBitwiseOrShiftLocals(method);

        var changed = true;
        var loopCount = 0;

        while (changed)
        {
            if (MaxTypePropagationLoopCount != -1 && ++loopCount > MaxTypePropagationLoopCount)
                throw new DecompilerException($"Type and field resolution not settling! (looped {MaxTypePropagationLoopCount} times)");

            changed = false;
            changed |= FoldConstantMemoryIndices(method);
            changed |= ResolveHfaUnpacks(method);
            changed |= MetadataResolver.ResolveCallsViaMethodInfo(method);
            changed |= MetadataResolver.ResolveFieldAddressCalls(method);
            changed |= MetadataResolver.ResolveAmbiguousCalls(method);
            changed |= MetadataResolver.ResolveVirtualCalls(method);
            changed |= MetadataResolver.ResolveMethodInfoCalls(method);
            changed |= PropagateStaticFieldStorage(method);
            changed |= MetadataResolver.SpecializeSharedGenericCalls(method);
            changed |= FoldFieldAddressArguments(method);
            changed |= PropagateFromCallParameters(method, allowSharedGeneric: false);
            changed |= ResolveHfaUnpacks(method);
            changed |= MetadataResolver.ResolveFieldOffsets(method);
            changed |= ArrayRecovery.RecoverAccesses(method);
            changed |= RgctxResolver.Run(method);
            changed |= TypeAddressedLocals(method);
            changed |= ResolveAddressedStackStructSubSlots(method);
            changed |= PropagateTypesOnce(method, addressed, bitwiseOrShift);
            changed |= PropagateFieldReceiverTypes(method);
        }

        // 主收敛完成后，若仍有局部变量未获具体类型，允许共享泛型调用签名兜底定型并再收敛一轮，确保零退化。
        if (PropagateFromCallParameters(method, allowSharedGeneric: true))
        {
            var fallbackChanged = true;
            while (fallbackChanged)
            {
                if (MaxTypePropagationLoopCount != -1 && ++loopCount > MaxTypePropagationLoopCount)
                    throw new DecompilerException($"Type and field resolution not settling! (looped {MaxTypePropagationLoopCount} times)");

                fallbackChanged = false;
                fallbackChanged |= FoldConstantMemoryIndices(method);
                fallbackChanged |= ResolveHfaUnpacks(method);
                fallbackChanged |= MetadataResolver.ResolveCallsViaMethodInfo(method);
                fallbackChanged |= MetadataResolver.ResolveFieldAddressCalls(method);
                fallbackChanged |= MetadataResolver.ResolveAmbiguousCalls(method);
                fallbackChanged |= MetadataResolver.ResolveVirtualCalls(method);
                fallbackChanged |= MetadataResolver.ResolveMethodInfoCalls(method);
                fallbackChanged |= PropagateStaticFieldStorage(method);
                fallbackChanged |= MetadataResolver.SpecializeSharedGenericCalls(method);
                fallbackChanged |= FoldFieldAddressArguments(method);
                fallbackChanged |= PropagateFromCallParameters(method, allowSharedGeneric: true);
                fallbackChanged |= ResolveHfaUnpacks(method);
                fallbackChanged |= MetadataResolver.ResolveFieldOffsets(method);
                fallbackChanged |= ArrayRecovery.RecoverAccesses(method);
                fallbackChanged |= RgctxResolver.Run(method);
                fallbackChanged |= TypeAddressedLocals(method);
                fallbackChanged |= ResolveAddressedStackStructSubSlots(method);
                fallbackChanged |= PropagateTypesOnce(method, addressed, bitwiseOrShift);
                fallbackChanged |= PropagateFieldReceiverTypes(method);
            }
        }

        // Last resort, and only for locals nothing else could type. Everything that knows better - a field
        // store, a call argument, a receiver, a phi from a typed value - has already run to a fixpoint and
        // lost, so what is left is a local whose only definition is a bare constant. That is a number.
        // Deliberately last so it can never beat a real type, restricted to locals that are never
        // dereferenced, and followed by pure type propagation only: re-running the metadata resolvers here
        // could let a wrong guess resolve a field offset or a call against System.Int32 and stick forever.
        if (ConstantLocalsAreIntegers)
        {
            // Nothing derived from a constant may end up on a dereferenced local, whichever rule carries it
            // there - the seed skips them, but a plain copy would not. Blocked for the whole fallback.
            _blockedFromTyping = addressed;
            try
            {
                if (SeedRemainingConstantLocals(method, addressed))
                {
                    var propagationLoops = 0;
                    while (PropagateTypesOnce(method, addressed, bitwiseOrShift))
                        if (MaxTypePropagationLoopCount != -1 && ++propagationLoops > MaxTypePropagationLoopCount)
                            throw new DecompilerException($"Constant type propagation not settling! (looped {MaxTypePropagationLoopCount} times)");
                }
            }
            finally
            {
                _blockedFromTyping = null;
            }
        }

        if (UnifyCopies)
            UnifyContradictoryCopies(method);

        ReportUntypedLocalDefinitions(method, addressed);

        // Runs for CPP2IL_MARKERDIAG too, not just CPP2IL_TYPEDIAG: the tag it leaves on each base local
        // is what lets the per-marker report attribute a marker that SURVIVES to the output back to the
        // root of its chain. Counting here alone overstates - roughly half of these loads are deleted
        // later by dead-code elimination and the guard removers, and nothing says the two halves share a
        // distribution.
        if (TypeDiag || MarkerDiag.Enabled)
            ReportUntypedBaseChainRoots(method);

        // 恢复 Clang IPO 死 this 消除场景：当实例方法调用本类或基类实例方法，
        // 而 X0 因被调用体不读 this 被省略重装导致残留了与目标类型完全不兼容的前置返回值时，将其修正回当前 this。
        RepairElidedSelfThisArguments(method);
    }

    private static void RepairElidedSelfThisArguments(MethodAnalysisContext method)
    {
        if (method.IsStatic || method.DeclaringType == null || method.ParameterLocals.Count == 0 || method.ControlFlowGraph == null)
            return;

        var selfThis = method.ParameterLocals[0];
        if (selfThis.Type == null)
            return;

        foreach (var instruction in method.ControlFlowGraph.Instructions)
        {
            if (!instruction.IsCall || instruction.Operands[0] is not MethodAnalysisContext calledMethod)
                continue;

            if (calledMethod.IsStatic || calledMethod.DeclaringType == null || calledMethod.DeclaringType.IsValueType)
                continue;

            if (!IsSameOrDerivedType(method.DeclaringType, calledMethod.DeclaringType))
                continue;

            var thisParamIndex = instruction.OpCode == OpCode.CallVoid ? 1 : 2;
            if (thisParamIndex >= instruction.Operands.Count)
                continue;

            var thisArg = instruction.Operands[thisParamIndex];
            var argType = thisArg switch
            {
                LocalVariable lv => lv.Type,
                FieldReference fr => fr.ResultType,
                _ => null
            };
            if (argType == null || CouldBeCompatibleReceiver(argType, calledMethod.DeclaringType))
                continue;

            // 二次安全校验：要么该错位实参与后方某个真实参数完全相同（典型 X0 复用，如 Outline.SmoothNormals(mesh, mesh)），
            // 要么目标是当前类型自身的私有实例方法（仅限同类实例访问，绝不可能是无关类型的对象）。
            var duplicatesLaterArg = false;
            for (var j = thisParamIndex + 1; j < instruction.Operands.Count; j++)
            {
                if (ReferenceEquals(instruction.Operands[j], thisArg) || instruction.Operands[j].Equals(thisArg))
                {
                    duplicatesLaterArg = true;
                    break;
                }
            }

            var isOwnPrivateMethod = calledMethod.DeclaringType.FullName == method.DeclaringType.FullName
                                     && (calledMethod.Attributes & System.Reflection.MethodAttributes.MemberAccessMask) == System.Reflection.MethodAttributes.Private;

            if (duplicatesLaterArg || isOwnPrivateMethod)
                instruction.SetOperand(thisParamIndex, selfThis);
        }
    }

    private static bool IsSameOrDerivedType(TypeAnalysisContext derived, TypeAnalysisContext target)
    {
        var targetName = target is GenericInstanceTypeAnalysisContext tg ? tg.GenericType.FullName : target.FullName;
        for (var cur = derived; cur != null; cur = cur.BaseType)
        {
            var curName = cur is GenericInstanceTypeAnalysisContext cg ? cg.GenericType.FullName : cur.FullName;
            if (curName == targetName)
                return true;
            if (ReferenceEquals(cur.BaseType, cur))
                break;
        }
        return false;
    }

    private static bool CouldBeCompatibleReceiver(TypeAnalysisContext argType, TypeAnalysisContext expectedDeclType)
    {
        if (argType is GenericParameterTypeAnalysisContext || expectedDeclType is GenericParameterTypeAnalysisContext)
            return true;
        if (argType.FullName is "System.Object" or "System.IntPtr" or "System.UIntPtr" || argType.IsInterface || expectedDeclType.IsInterface)
            return true;
        if (IsSameOrDerivedType(argType, expectedDeclType) || IsSameOrDerivedType(expectedDeclType, argType))
            return true;
        return false;
    }



    /// <summary>
    /// Settles the case a monotonic fixpoint cannot: a copy whose two ends were typed by different rules
    /// and disagree. <see cref="SetTypeIfUnknown"/> never overwrites, so whichever seed fired first wins and
    /// the contradiction simply stands - `ldloc V_5 (string[]); stloc V_7 (IntPtr)` and 332 verifier errors
    /// in one method alone.
    ///
    /// Only one direction is decided, because only one is ever clear: a reference type comes from metadata -
    /// a field's declared type, a parameter, a call's return - while a primitive or native int on the other
    /// end of a plain copy is what numeric propagation guessed. So the reference wins and the numeric guess
    /// is replaced. Where both ends are references, or both numeric, nothing here can tell which is right
    /// and both are left alone.
    ///
    /// Runs once after the fixpoint has settled, never inside it: overwriting a type is not monotonic, and
    /// doing it during the loop would stop the loop terminating.
    /// </summary>
    private static void UnifyContradictoryCopies(MethodAnalysisContext method)
    {
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode is not (OpCode.Move or OpCode.Phi))
                continue;

            if (instruction.Operands is not [LocalVariable { Type: { } destinationType } destination, ..])
                continue;

            for (var i = 1; i < instruction.Operands.Count; i++)
            {
                if (instruction.Operands[i] is not LocalVariable { Type: { } sourceType } source)
                    continue;

                if (IsNumericGuess(destinationType) && IsMetadataReference(sourceType))
                    destination.Type = sourceType;
                else if (IsNumericGuess(sourceType) && IsMetadataReference(destinationType))
                    source.Type = destinationType;
            }
        }
    }

    // A number or a raw pointer: what numeric propagation produces when nothing else claimed the local.
    // Matched by name rather than by signature, because the analysis layer has no AsmResolver type yet -
    // ToTypeSignature only works once the assembly has been populated.
    private static bool IsNumericGuess(TypeAnalysisContext type) => type.FullName switch
    {
        "System.SByte" or "System.Byte" or "System.Int16" or "System.UInt16" or "System.Int32"
            or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Char" or "System.Boolean"
            or "System.Single" or "System.Double" or "System.IntPtr" or "System.UIntPtr" => true,
        _ => false,
    };

    // A reference type named by real metadata. The synthetic il2cpp types are excluded: each of those IS a
    // pointer, so it is no more authoritative than the native int it would be replacing.
    private static bool IsMetadataReference(TypeAnalysisContext type) =>
        type is { IsValueType: false } and not (RuntimeClassTypeAnalysisContext or RgctxTableTypeAnalysisContext
            or MethodRgctxTableTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext
            or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext or ByRefTypeAnalysisContext);
    /// <summary>
    /// Folds a constant interior-pointer computation back into the load that uses it: <c>[L + d]</c> where
    /// <c>L = B + k</c> addresses exactly <c>[B + (k + d)]</c>. il2cpp computes the interior pointer in its
    /// own instruction whenever an offset is reused, and the load through it then has a base that no
    /// inference can ever type - the local holds an address, not an object - so the field lookup never runs
    /// and the load degrades into an "Unmanaged memory load" marker. Restoring the
    /// <c>[object + field offset]</c> shape is what lets <see cref="MetadataResolver.ResolveFieldOffsets"/>
    /// see it at all. Measured as the largest single cause: of the untyped locals that are dereferenced,
    /// 20,795 are defined by an Add - more than any other definition.
    ///
    /// Purely structural - it reads no types - so it runs before the fixpoint, which means the dereferenced
    /// set is computed from the already-folded form. Only a local with exactly one definition is folded:
    /// with two, which one reaches the load is a question this cannot answer. The add is left in place; it
    /// may have other users, and removing an instruction here would mean editing the control flow graph.
    /// </summary>
    private static void FoldConstantAddressArithmetic(MethodAnalysisContext method)
    {
        // 第 0 步：识别 ARM64 大偏移静态字段写入模式 `Add dst, [klass + staticFieldsOff], offset`（如超过 32KB 的静态字段表），
        // 先将 `[klass + staticFieldsOff]` 拆出为独立临时局部 `staticBase`，再交给下方 interior 折叠为 `[staticBase + offset]`。
        SplitStaticStorageOffsetAdds(method);

        // 先折叠单定义大常量索引（如 ARM64 MOVZ+MOVK 拼出的 414880），使其变为显式 Addend，便于字段解析。
        var constValues = CollectSingleDefIntConstants(method);

        var instructions = method.ControlFlowGraph!.Instructions;

        // 将 `[base + constIdx * scale + addend]` 直接折算为 `[base + (addend + constVal * max(scale, 1))]`
        if (constValues.Count > 0)
        {
            foreach (var instruction in instructions)
            {
                for (var i = 0; i < instruction.Operands.Count; i++)
                {
                    if (instruction.Operands[i] is MemoryOperand { Base: LocalVariable, Index: LocalVariable idxLocal } mem
                        && constValues.TryGetValue(idxLocal, out var idxVal))
                    {
                        var stride = mem.Scale > 0 ? mem.Scale : 1;
                        mem.Addend = unchecked(mem.Addend + idxVal * stride);
                        mem.Index = null;
                        mem.Scale = 0;
                        instruction.SetOperand(i, mem);
                    }
                }
            }
        }

        // Built from every definition, not just the adds: a local written a second time by anything at all
        // is ambiguous and must be dropped, so both kinds of write have to be seen here.
        Dictionary<LocalVariable, (LocalVariable Base, long Offset)>? interior = null;
        var defined = new HashSet<LocalVariable>();

        foreach (var instruction in instructions)
        {
            if (instruction.Destination is not LocalVariable destination)
                continue;

            if (!defined.Add(destination))
            {
                interior?.Remove(destination);
                continue;
            }

            if (instruction.OpCode is not (OpCode.Add or OpCode.Subtract))
                continue;

            LocalVariable? addressBase = null;
            long delta = 0;
            if (instruction.Operands is [_, LocalVariable b1, Immediate constant])
            {
                addressBase = b1;
                delta = instruction.OpCode == OpCode.Add ? constant.Value : -constant.Value;
            }
            else if (instruction.Operands is [_, LocalVariable b2, LocalVariable cLocal]
                     && constValues.TryGetValue(cLocal, out var cVal))
            {
                addressBase = b2;
                delta = instruction.OpCode == OpCode.Add ? cVal : -cVal;
            }
            else if (instruction.OpCode == OpCode.Add
                     && instruction.Operands is [_, LocalVariable cLocal2, LocalVariable b3]
                     && constValues.TryGetValue(cLocal2, out var cVal2)
                     && !constValues.ContainsKey(b3))
            {
                addressBase = b3;
                delta = cVal2;
            }

            if (addressBase == null)
                continue;

            interior ??= new Dictionary<LocalVariable, (LocalVariable, long)>();
            interior[destination] = (addressBase, delta);
        }

        if (interior == null)
            return;

        var folded = new HashSet<LocalVariable>();

        foreach (var instruction in instructions)
        {
            for (var i = 0; i < instruction.Operands.Count; i++)
            {
                if (instruction.Operands[i] is not MemoryOperand { Index: null, Scale: 0, Base: LocalVariable local } memory)
                    continue;

                if (!TryWalkToAddressRoot(interior, local, out var root, out var offset))
                    continue;

                memory.Base = root;
                memory.Addend += offset;
                instruction.SetOperand(i, memory);
                folded.Add(local);
            }
        }

        // Every interior local is a candidate, not just the one the load named: folding a chain leaves the
        // intermediate links unread too, and an add nothing reads is dead whether we folded it or not.
        if (RemoveFoldedAdds && folded.Count > 0)
            RemoveDeadAddressArithmetic(method, new HashSet<LocalVariable>(interior.Keys));
    }

    private static void SplitStaticStorageOffsetAdds(MethodAnalysisContext method)
    {
        var staticFieldsOffset = (long)Il2CppClassUsefulOffsets.GetStaticFieldsOffset(method.AppContext.MetadataVersion, method.AppContext.Binary.is32Bit);
        var cfg = method.ControlFlowGraph!;
        var splitCounter = 0;

        foreach (var block in cfg.Blocks)
        {
            for (var i = 0; i < block.Instructions.Count; i++)
            {
                var ins = block.Instructions[i];
                if (ins.OpCode != OpCode.Add || ins.Operands.Count != 3)
                    continue;

                if (ins.Operands[0] is not LocalVariable)
                    continue;

                // 匹配 `Add dst, [klass + staticFieldsOff], offset`（offset 可为 Immediate 或局部常量）
                if (ins.Operands[1] is MemoryOperand { Index: null, Scale: 0, Base: LocalVariable } mem
                    && mem.Addend == staticFieldsOffset)
                {
                    var staticBase = new LocalVariable($"staticBase_{block.ID}_{splitCounter++}", new Register(null, $"STATICBASE_{block.ID}_{splitCounter}"));
                    method.Locals.Add(staticBase);
                    var loadStatic = new Instruction(-1, OpCode.Move, staticBase, mem);
                    block.Instructions.Insert(i, loadStatic);
                    ins.SetOperand(1, staticBase);
                    i++;
                }
            }
        }
    }

    private static Dictionary<LocalVariable, long> CollectSingleDefIntConstants(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph!;
        var defs = new Dictionary<LocalVariable, Instruction?>();
        foreach (var ins in cfg.Instructions)
        {
            if (ins.Destination is LocalVariable dst)
                defs[dst] = defs.ContainsKey(dst) ? null : ins;
        }

        var constValues = new Dictionary<LocalVariable, long>();
        // 迭代最多 4 轮以支持 MOVZ -> MOVK (Or) -> Shift/Add 等常量组合链
        for (var round = 0; round < 4; round++)
        {
            var added = false;
            foreach (var kv in defs)
            {
                if (kv.Value == null || constValues.ContainsKey(kv.Key))
                    continue;

                var ins = kv.Value;
                long val;
                if (ins is { OpCode: OpCode.Move, Operands: [_, Immediate imm] })
                {
                    val = imm.Value;
                }
                else if (ins is { OpCode: OpCode.Move, Operands: [_, LocalVariable src] } && constValues.TryGetValue(src, out var mv))
                {
                    val = mv;
                }
                else if (ins is { OpCode: OpCode.Or, Operands: [_, var o1, var o2] }
                         && TryReadIntConst(o1, constValues, out var ov1) && TryReadIntConst(o2, constValues, out var ov2))
                {
                    val = ov1 | ov2;
                }
                else if (ins is { OpCode: OpCode.Add, Operands: [_, var a1, var a2] }
                         && TryReadIntConst(a1, constValues, out var av1) && TryReadIntConst(a2, constValues, out var av2))
                {
                    val = unchecked(av1 + av2);
                }
                else if (ins is { OpCode: OpCode.Subtract, Operands: [_, var s1, var s2] }
                         && TryReadIntConst(s1, constValues, out var sv1) && TryReadIntConst(s2, constValues, out var sv2))
                {
                    val = unchecked(sv1 - sv2);
                }
                else if (ins is { OpCode: OpCode.ShiftLeft, Operands: [_, var l1, Immediate { Value: >= 0 and < 64 } l2] }
                         && TryReadIntConst(l1, constValues, out var lv1))
                {
                    val = lv1 << (int)l2.Value;
                }
                else
                {
                    continue;
                }

                constValues[kv.Key] = val;
                added = true;
            }

            if (!added)
                break;
        }

        return constValues;
    }

    private static bool TryReadIntConst(IOperand op, Dictionary<LocalVariable, long> constValues, out long value)
    {
        if (op is Immediate imm)
        {
            value = imm.Value;
            return true;
        }
        if (op is LocalVariable lv && constValues.TryGetValue(lv, out value))
            return true;
        value = 0;
        return false;
    }

    private static bool FoldConstantMemoryIndices(MethodAnalysisContext method)
    {
        var constValues = CollectSingleDefIntConstants(method);
        var cfg = method.ControlFlowGraph!;

        // Build single-definition map so `[ptr + extraOff]` where `ptr = owner + constOff` (with owner typed
        // as a non-array class/struct/StaticFieldStorage) folds directly to `[owner + constOff + extraOff]`,
        // unlocking ResolveFieldOffsets for both reads AND writes across basic blocks (eliminates `obj + int`).
        var singleDefs = new Dictionary<LocalVariable, Instruction?>();
        foreach (var ins in cfg.Instructions)
        {
            if (ins.Destination is LocalVariable d)
                singleDefs[d] = singleDefs.ContainsKey(d) ? null : ins;
        }

        var changed = false;
        foreach (var instruction in cfg.Instructions)
        {
            for (var i = 0; i < instruction.Operands.Count; i++)
            {
                if (instruction.Operands[i] is MemoryOperand { Base: LocalVariable, Index: LocalVariable idxLocal } mem
                    && constValues.TryGetValue(idxLocal, out var idxVal))
                {
                    var stride = mem.Scale > 0 ? mem.Scale : 1;
                    mem.Addend = unchecked(mem.Addend + idxVal * stride);
                    mem.Index = null;
                    mem.Scale = 0;
                    instruction.SetOperand(i, mem);
                    changed = true;
                    continue;
                }

                if (instruction.Operands[i] is MemoryOperand { Base: LocalVariable ptrBase, Index: null, Scale: 0 } ptrMem
                    && TryUnwrapConstOffsetPointer(ptrBase, singleDefs, out var realOwner, out var addedOffset))
                {
                    var combinedOffset = ptrMem.Addend + addedOffset;
                    if (combinedOffset >= 0 && combinedOffset <= 0x10000
                        && CanBaseTypeResolveFieldAtOffset(realOwner.Type!, combinedOffset))
                    {
                        ptrMem.Base = realOwner;
                        ptrMem.Addend = combinedOffset;
                        instruction.SetOperand(i, ptrMem);
                        changed = true;
                    }
                }
            }
        }
        return changed;
    }

    private static bool TryUnwrapConstOffsetPointer(
        LocalVariable ptrLocal,
        Dictionary<LocalVariable, Instruction?> defs,
        out LocalVariable ownerLocal,
        out long constOffset)
    {
        ownerLocal = null!;
        constOffset = 0;
        var cur = ptrLocal;
        long total = 0;
        var sawAdd = false;

        for (var depth = 0; depth < 4; depth++)
        {
            if (!defs.TryGetValue(cur, out var def) || def == null)
                break;

            if (def.OpCode == OpCode.Move && def.Operands is [_, LocalVariable copySrc])
            {
                cur = copySrc;
                continue;
            }

            if (def.OpCode == OpCode.Add && def.Operands.Count >= 3)
            {
                if (def.Operands[1] is LocalVariable addL && def.Operands[2] is Immediate immR && immR.Value is >= 0 and <= 0x10000)
                {
                    total += immR.Value;
                    cur = addL;
                    sawAdd = true;
                    continue;
                }
                if (def.Operands[2] is LocalVariable addR && def.Operands[1] is Immediate immL && immL.Value is >= 0 and <= 0x10000)
                {
                    total += immL.Value;
                    cur = addR;
                    sawAdd = true;
                    continue;
                }
            }
            break;
        }

        if (!sawAdd || total <= 0 || cur.Type == null)
            return false;

        var t = cur.Type;
        if (t is SzArrayTypeAnalysisContext
            or RuntimeClassTypeAnalysisContext or RgctxTableTypeAnalysisContext
            or MethodRgctxTableTypeAnalysisContext or RuntimeMethodInfoAnalysisContext
            or RuntimeFieldInfoAnalysisContext or PointerTypeAnalysisContext)
            return false;

        if (t.FullName is "System.Array" or "System.Object" or "System.IntPtr" or "System.UIntPtr"
            or "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64"
            or "System.Boolean" or "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16"
            or "System.Single" or "System.Double" or "System.Char")
            return false;

        ownerLocal = cur;
        constOffset = total;
        return true;
    }

    private static bool CanBaseTypeResolveFieldAtOffset(TypeAnalysisContext ownerType, long offset)
    {
        var isStatic = ownerType is StaticFieldStorageTypeAnalysisContext;
        var targetType = ownerType switch
        {
            StaticFieldStorageTypeAnalysisContext s => s.OwnerType,
            ByRefTypeAnalysisContext b => b.ElementType,
            _ => ownerType,
        };
        if (targetType == null)
            return false;

        var isUnboxed = !isStatic && ownerType is ByRefTypeAnalysisContext { ElementType.IsValueType: true };
        if (isStatic)
        {
            return MetadataResolver.TryFindStaticFieldAtOffset(targetType, offset);
        }

        if (isUnboxed)
            return MetadataResolver.TryFindUnboxedStructFieldPath(targetType, (int)offset, out _, out _);

        for (var cur = targetType is GenericInstanceTypeAnalysisContext g ? g.GenericType : targetType; cur != null; cur = cur.BaseType)
        {
            foreach (var f in cur.Fields)
            {
                if (f.IsStatic || (f.Attributes & System.Reflection.FieldAttributes.Literal) != 0)
                    continue;
                var fOff = f.BackingData?.FieldOffset;
                if (fOff == offset)
                    return true;
                // Also allow offset landing inside a nested struct field
                if (fOff.HasValue && fOff.Value < offset && f.FieldType is { IsValueType: true, IsEnumType: false } nestedVt
                    && MetadataResolver.TryFindUnboxedStructFieldPath(nestedVt, (int)(offset - fOff.Value), out _, out _))
                    return true;
            }
        }

        if (targetType is GenericInstanceTypeAnalysisContext genInst)
            return GenericInstanceFieldLayout.FindFieldAtOffset(genInst.GenericType, offset, genInst.GenericArguments) != null;

        return false;
    }

    /// <summary>
    /// 将 ARM64 HFA 拆包指令（<c>Move dst, hfaLocal [HfaSourceFieldIndex = k]</c>）在其源局部获知 HFA 类型后，
    /// 原地替换为标准 <c>FieldReference</c>（如 <c>pos.x / pos.y / pos.z</c>），并重置 <c>HfaSourceFieldIndex = -1</c>。
    /// </summary>
    private static bool ResolveHfaUnpacks(MethodAnalysisContext method)
    {
        var changed = false;
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode != OpCode.Move || instruction.HfaSourceFieldIndex < 0)
                continue;

            if (instruction.Operands is not [LocalVariable dest, LocalVariable { Type: { } hfaType } src])
                continue;

            var paths = Arm64CallingConventionResolver.GetHfaFieldPaths(hfaType);
            var idx = instruction.HfaSourceFieldIndex;
            if (paths == null || idx >= paths.Length)
                continue;

            var path = paths[idx];
            var innerPath = path.Length > 1 ? path.Skip(1).ToArray() : null;
            var fieldRef = new FieldReference(path[0], src, path[^1].Offset, innerPath);
            instruction.SetOperand(1, fieldRef);
            instruction.HfaSourceFieldIndex = -1;
            changed = true;
        }
        return changed;
    }

    // Walks a chain of interior pointers (L2 = L1 + 8, L1 = B + 16) down to the object it is measured from.
    // Bounded rather than cycle-checked: a real chain is one or two links, and a loop in the graph must not
    // turn into a hang or an addend that grows without limit.
    private static bool TryWalkToAddressRoot(
        Dictionary<LocalVariable, (LocalVariable Base, long Offset)> interior,
        LocalVariable local, out LocalVariable root, out long offset)
    {
        root = local;
        offset = 0;

        for (var steps = 0; interior.TryGetValue(root, out var step); steps++)
        {
            if (steps >= 8)
                return false;

            offset += step.Offset;
            root = step.Base;
        }

        return !ReferenceEquals(root, local);
    }

    // An add that existed only to compute an address we just folded into the load is now dead, and left in
    // place it decompiles to `someObject + 24`, which is not valid C# - the single largest compile-error
    // shape in the output (2,900 methods: "Operator '+' cannot be applied to operands of type '<id>' and
    // 'int'"). Removed only once nothing reads the local any more, and removed from the owning block:
    // ControlFlowGraph.Instructions rebuilds a flat copy on every access, so deleting from it does nothing.
    private static void RemoveDeadAddressArithmetic(MethodAnalysisContext method, HashSet<LocalVariable> folded)
    {
        var stillRead = new HashSet<LocalVariable>();

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            // Operand 0 is the destination for everything that has one, except a call, whose operand 0 is
            // the target and whose return value is operand 1.
            var destinationIndex = instruction.OpCode is OpCode.Call or OpCode.IndirectCall ? 1 : 0;

            for (var i = 0; i < instruction.Operands.Count; i++)
            {
                // A local in destination position is written, not read. A memory operand there is a store
                // *through* an address, which does read the base that computes it.
                if (i == destinationIndex && instruction.Operands[i] is LocalVariable)
                    continue;

                MarkLocalsRead(instruction.Operands[i], stillRead);
            }
        }

        folded.ExceptWith(stillRead);

        if (folded.Count == 0)
            return;

        foreach (var block in method.ControlFlowGraph.Blocks)
            block.Instructions.RemoveAll(instruction =>
                instruction.OpCode is OpCode.Add or OpCode.Subtract
                && instruction.Operands.Count > 0
                && instruction.Operands[0] is LocalVariable destination
                && folded.Contains(destination));
    }

    // Records every local an operand reads, following the ones that nest: a memory operand reads its base
    // and its index, an address-of reads its target.
    private static void MarkLocalsRead(IOperand? operand, HashSet<LocalVariable> stillRead)
    {
        switch (operand)
        {
            case LocalVariable local:
                stillRead.Add(local);
                break;
            case MemoryOperand memory:
                MarkLocalsRead(memory.Base, stillRead);
                MarkLocalsRead(memory.Index, stillRead);
                break;
            case AddressOf address:
                MarkLocalsRead(address.Target, stillRead);
                break;
        }
    }
    /// <summary>
    /// Types every local that is still unknown and whose every definition is a constant load.
    /// A local written once as `v = 5` and never stored to a field, passed as an argument or used as a
    /// receiver has nothing left that could name its type, and a bare constant in that position is an
    /// integer. Multiple definitions are all checked: one non-constant write and the local is skipped,
    /// because that write is the one carrying the real type. Dereferenced locals are skipped too - those
    /// hold addresses (see DereferencedLocals) and a numeric type on them is permanent and wrong.
    /// </summary>
    private static bool SeedRemainingConstantLocals(MethodAnalysisContext method, HashSet<LocalVariable> addressed)
    {
        Dictionary<LocalVariable, Immediate?>? constantOnly = null;

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.Destination is not LocalVariable { Type: null } destination)
                continue;

            var constant = instruction.OpCode == OpCode.Move && instruction.Operands[1] is Immediate immediate
                ? immediate
                : (Immediate?)null;

            constantOnly ??= new Dictionary<LocalVariable, Immediate?>();

            // A second definition that is not a constant load disqualifies the local for good.
            if (constantOnly.TryGetValue(destination, out var seen))
                constantOnly[destination] = seen == null ? null : constant;
            else
                constantOnly[destination] = constant;
        }

        if (constantOnly == null)
            return false;

        var changed = false;

        foreach (var pair in constantOnly)
        {
            if (pair.Value is not { } value || addressed.Contains(pair.Key))
                continue;

            // A constant that does not fit in an int was loaded as a 64-bit value, so keep it one.
            var type = value.Value is >= int.MinValue and <= int.MaxValue
                ? method.AppContext.SystemTypes.SystemInt32Type
                : method.AppContext.SystemTypes.SystemInt64Type;

            changed |= SetTypeIfUnknown(pair.Key, type);
        }

        return changed;
    }

    // Diagnostic-only (env CPP2IL_TYPEDIAG=1). Locals still untyped once the fixpoint settles are the single
    // largest source of unrecoverable output - 63.555 of the 69.548 A4 markers - so tally what defines them.
    // A dominant entry names the propagation rule that is missing, rather than leaving it to be guessed at.
    // The second table is the one that maps onto A4: only a local that is *dereferenced* can be the base of
    // the memory load that emits the marker, so that subset - not the whole population - is what to fix to
    // remove markers. The whole population is what to fix to remove compile errors on `object`.
    // Zero cost when off.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> UntypedDefinedBy = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> UntypedBaseDefinedBy = new();
    private static int _typeDiagHooked;

    private static void ReportUntypedLocalDefinitions(MethodAnalysisContext method, HashSet<LocalVariable> addressed)
    {
        if (Environment.GetEnvironmentVariable("CPP2IL_TYPEDIAG") != "1")
            return;

        if (System.Threading.Interlocked.Exchange(ref _typeDiagHooked, 1) == 0)
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                Console.WriteLine("==== LOCALE FARA TIP, dupa instructiunea care le defineste ====");
                foreach (var kv in UntypedDefinedBy.OrderByDescending(k => k.Value).Take(20))
                    Console.WriteLine($"   {kv.Value,9}  {kv.Key}");

                Console.WriteLine("==== dintre ele, DOAR cele dereferentiate (baza A4) ====");
                foreach (var kv in UntypedBaseDefinedBy.OrderByDescending(k => k.Value).Take(20))
                    Console.WriteLine($"   {kv.Value,9}  {kv.Key}");

                Console.WriteLine($"==== RADACINA lantului fiecarei baze A4 ({_chainBases} baze) ====");
                foreach (var kv in ChainRoots.OrderByDescending(k => k.Value).Take(25))
                    Console.WriteLine($"   {kv.Value,9}  {kv.Key}");

                Console.WriteLine("==== cati pasi pana la radacina ====");
                foreach (var kv in ChainDepths.OrderBy(k => k.Key))
                    Console.WriteLine($"   {kv.Value,9}  la {kv.Key} pasi");
            };

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.Destination is not LocalVariable { Type: null } destination)
                continue;

            // Name the source as well as the opcode: a Move from a MemoryOperand and a Move from an
            // Immediate are different missing rules even though both are a Move.
            var source = instruction.Operands.Count > 1 && instruction.Operands[1] != null
                ? instruction.Operands[1].GetType().Name
                : "-";

            var key = $"{instruction.OpCode} <- {source}";
            UntypedDefinedBy.AddOrUpdate(key, 1, (_, v) => v + 1);

            if (addressed.Contains(destination))
                UntypedBaseDefinedBy.AddOrUpdate(key, 1, (_, v) => v + 1);
        }
    }

    // Third table of the same diagnostic. A chain of unresolved reads is not a chain of causes: the
    // fixpoint re-runs the field resolver until nothing new resolves, so had the FIRST load of
    // "x = [something]; y = [x + off]" resolved, every load after it would have followed. The table above
    // therefore names a link, not a cause. This one walks each untyped base back along its definitions to
    // the value the chain actually starts from and tallies what kind of thing that is. A dominant entry
    // names the rule that is missing; a flat spread says these bases are genuinely untypeable and the
    // effort belongs in another bucket.
    // Counted once per memory operand rather than once per local, so the totals are comparable with the
    // A4 marker count instead of with the number of locals.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> ChainRoots = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> ChainDepths = new();
    private static long _chainBases;

    internal static readonly bool TypeDiag = Environment.GetEnvironmentVariable("CPP2IL_TYPEDIAG") == "1";

    // Every local on a chain is tagged, not just the base the load named: the passes that run after this
    // one coalesce copy-related locals, and a coalesced group is exactly a chain, so whichever member of
    // the group ends up carrying the load still answers for the same root. A weak table keeps this out of
    // LocalVariable itself and lets the entries die with the method.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LocalVariable, string> ChainRootOf = new();

    internal static string? ChainRootFor(LocalVariable local) =>
        ChainRootOf.TryGetValue(local, out var root) ? root : null;

    private static void ReportUntypedBaseChainRoots(MethodAnalysisContext method)
    {
        // The fixpoint runs in SSA form, so a local has one definition. A second write means the walk
        // cannot tell which value reaches the load, and that ambiguity is itself a root worth naming.
        var definitions = new Dictionary<LocalVariable, Instruction>();
        var multiplyDefined = new HashSet<LocalVariable>();

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.Destination is not LocalVariable destination)
                continue;

            if (definitions.ContainsKey(destination))
                multiplyDefined.Add(destination);
            else
                definitions[destination] = instruction;
        }

        foreach (var instruction in method.ControlFlowGraph.Instructions)
        foreach (var operand in instruction.Operands)
        {
            // The exact shape MarkerDiag buckets as A4: a plain [base + offset] whose base is a local the
            // inference never typed. Indexed loads are a different bucket and are left out.
            if (operand is not MemoryOperand { Index: null, Scale: 0, Base: LocalVariable { Type: null } untypedBase })
                continue;

            System.Threading.Interlocked.Increment(ref _chainBases);

            var current = untypedBase;
            var depth = 0;
            string root;
            var walked = new List<LocalVariable> { untypedBase };

            while (true)
            {
                if (multiplyDefined.Contains(current))
                {
                    root = "(definit de mai multe ori)";
                    break;
                }

                if (!definitions.TryGetValue(current, out var definition))
                {
                    // Nothing in the body writes it, so the value arrives with the method itself.
                    root = current.IsThis ? "INTRARE this"
                        : current.IsMethodInfo ? "INTRARE MethodInfo*"
                        : method.ParameterLocals.Contains(current) ? "INTRARE parametru"
                        : $"INTRARE registru nedefinit ({current.Register.Name})";
                    break;
                }

                if (ChainStep(definition, out root) is not { } next)
                {
                    if (root == StackSlotRoot)
                        root += SlotUsage(method, definition);

                    break;
                }

                current = next;
                walked.Add(current);

                if (++depth >= 24)
                {
                    root = "(lant prea lung)";
                    break;
                }
            }

            ChainRoots.AddOrUpdate(root, 1, (_, v) => v + 1);
            ChainDepths.AddOrUpdate(depth, 1, (_, v) => v + 1);

            foreach (var link in walked)
                if (ChainRootFor(link) == null)
                    ChainRootOf.Add(link, root);
        }
    }

    // One link of the walk: either the local this definition reads its value from - keep going - or null
    // plus the name of what the chain ends in.
    private static LocalVariable? ChainStep(Instruction definition, out string root)
    {
        root = definition.OpCode.ToString();

        if (definition.OpCode == OpCode.Move && definition.Operands.Count > 1)
        {
            switch (definition.Operands[1])
            {
                // A copy carries the type in whichever direction has one, so follow it.
                case LocalVariable { Type: null } copy:
                    return copy;
                case LocalVariable copied:
                    root = $"copie dintr-un local TIPAT ({Describe(copied.Type)})";
                    return null;
                case MemoryOperand memory:
                    if (memory.Index != null || memory.Scale != 0)
                    {
                        root = "citire indexata (element de vector)";
                        return null;
                    }

                    // The link this table exists to see through: a load whose own base is untyped.
                    if (memory.Base is LocalVariable { Type: null } deeper)
                        return deeper;

                    if (memory.Base is LocalVariable typedBase)
                    {
                        root = $"citire dintr-o baza TIPATA, offset nerezolvat ({Describe(typedBase.Type)})";
                        return null;
                    }

                    root = memory.Base == null
                        ? "citire de la adresa absoluta"
                        : $"citire cu baza {memory.Base.GetType().Name}";
                    return null;
                case AddressOf address:
                    // Split by what the address points at: only a target that is already typed, and typed
                    // as a value type, can ever give the pointer a meaning the field resolver can use.
                    root = address.Target switch
                    {
                        LocalVariable { Type: { IsValueType: true } target } => $"AddressOf pe local TIPAT valoare ({target.FullName})",
                        LocalVariable { Type: { } target } => $"AddressOf pe local TIPAT referinta ({Describe(target)})",
                        LocalVariable slot when slot.Register.Name.StartsWith("stack_") => StackSlotRoot,
                        LocalVariable => "AddressOf pe local fara tip",
                        _ => $"AddressOf pe {address.Target.GetType().Name}",
                    };
                    return null;
                default:
                    root = $"Move <- {definition.Operands[1].GetType().Name}";
                    return null;
            }
        }

        if (definition.OpCode is OpCode.Call or OpCode.CallVoid)
        {
            root = definition.Operands[0] switch
            {
                MethodAnalysisContext called => $"apel rezolvat, retur {Describe(called.ReturnType)}",
                Immediate => "apel NEREZOLVAT (adresa bruta)",
                LocalVariable => "apel prin MethodInfo*",
                _ => $"apel <- {definition.Operands[0].GetType().Name}",
            };
            return null;
        }

        if (definition.OpCode is OpCode.Add or OpCode.Subtract && definition.Operands.Count > 2)
        {
            // A constant offset here means the fold could not run (more than one definition); a register
            // offset is a computed address the fold can never handle.
            root = definition.Operands[2] is Immediate
                ? $"{definition.OpCode} cu offset constant (nefoldat)"
                : $"{definition.OpCode} cu offset calculat";
            return null;
        }

        if (definition.OpCode == OpCode.Phi)
        {
            var typed = 0;
            for (var i = 1; i < definition.Operands.Count; i++)
                if (definition.Operands[i] is LocalVariable { Type: not null })
                    typed++;

            root = typed > 0 ? "Phi cu cel putin o intrare tipata" : "Phi fara nicio intrare tipata";
            return null;
        }

        return null;
    }

    private const string StackSlotRoot = "AddressOf pe SLOT DE STIVA fara tip";

    // The dominant root by a factor of two, so it gets its own sub-question: a stack slot is typed only by
    // TypeAddressedLocals, which needs to see the address AS a call argument. If il2cpp copied the address
    // into a register first, that rule cannot see it and the slot stays untyped - which would be a missing
    // rule, not a missing fact. This says which it is.
    private static string SlotUsage(MethodAnalysisContext method, Instruction definition)
    {
        if (definition.Operands[1] is not AddressOf { Target: LocalVariable slot })
            return " [?]";

        // Locals that hold the address of this slot, so an argument that is one of them is the address.
        var aliases = new HashSet<LocalVariable>();

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
            if (instruction.OpCode == OpCode.Move && instruction.Operands.Count > 1
                && instruction.Operands[0] is LocalVariable alias
                && instruction.Operands[1] is AddressOf { Target: LocalVariable aliased }
                && ReferenceEquals(aliased, slot))
                aliases.Add(alias);

        var direct = false;
        var viaCopy = false;
        var unresolved = false;

        foreach (var instruction in method.ControlFlowGraph.Instructions)
        {
            if (instruction.OpCode is not (OpCode.Call or OpCode.CallVoid or OpCode.IndirectCall))
                continue;

            var resolved = instruction.Operands.Count > 0 && instruction.Operands[0] is MethodAnalysisContext;

            for (var i = 1; i < instruction.Operands.Count; i++)
            {
                var isAddress = instruction.Operands[i] is AddressOf { Target: LocalVariable argued } && ReferenceEquals(argued, slot);
                var isAlias = instruction.Operands[i] is LocalVariable argument && aliases.Contains(argument);

                if (!isAddress && !isAlias)
                    continue;

                if (!resolved)
                    unresolved = true;
                else if (isAddress)
                    direct = true;
                else
                    viaCopy = true;
            }
        }

        return direct ? " -> argument DIRECT la un apel rezolvat"
            : viaCopy ? " -> argument PRIN COPIE la un apel rezolvat"
            : unresolved ? " -> argument doar la un apel nerezolvat"
            : " -> adresa nu ajunge la niciun apel";
    }

    // Short category rather than a full name: the table is about which KIND of value a chain starts from,
    // and full names would split every row into hundreds.
    private static string Describe(TypeAnalysisContext? type) => type switch
    {
        null => "fara tip",
        ByRefTypeAnalysisContext => "byref",
        SzArrayTypeAnalysisContext => "vector",
        RuntimeClassTypeAnalysisContext => "Il2CppClass*",
        StaticFieldStorageTypeAnalysisContext => "static storage",
        RuntimeMethodInfoAnalysisContext => "MethodInfo*",
        RuntimeFieldInfoAnalysisContext => "FieldInfo*",
        { IsValueType: true } => "tip valoare",
        _ => "tip referinta",
    };

    // A type-metadata global load (Move local, typeof(T)) puts the runtime class pointer for T into
    // the local - an Il2CppClass*, not an instance of T. That is known exactly from the instruction,
    // so it is seeded as ground truth (overriding any prior guess) before the inference fixpoint,
    // rather than letting a monotonic pass first mistype the local as T itself.
    private static void SeedRuntimeClassTypes(MethodAnalysisContext method)
    {
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode != OpCode.Move || instruction.Operands.Count < 2)
                continue;

            if (instruction.Operands[0] is LocalVariable destination
                && instruction.Operands[1] is TypeAnalysisContext type and not (RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext))
                destination.Type = new RuntimeClassTypeAnalysisContext(type, type.DeclaringAssembly);
        }
    }

    private static void SeedNewobjResults(MethodAnalysisContext method)
    {
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode != OpCode.Newobj || instruction.Operands.Count < 2)
                continue;

            if (instruction.Operands[0] is LocalVariable destination && InstantiatedType(instruction.Operands[1]) is { } type)
                destination.Type = type;
        }
    }

    private static TypeAnalysisContext? InstantiatedType(IOperand classOperand) =>
        classOperand switch
        {
            LocalVariable { Type: RuntimeClassTypeAnalysisContext { RepresentedType: var t } } => t,
            RuntimeClassTypeAnalysisContext { RepresentedType: var t } => t,
            TypeAnalysisContext type => type, //not sure this is actually valid but for completeness
            _ => null,
        };

    // A method/field-metadata global load (Move local, methodof(M) / fieldof(F)) puts a MethodInfo*
    // or FieldInfo* into the local. MetadataResolver already resolved the address to a context naming
    // the member; that same context is the local's type (a runtime handle, recoverable via its
    // RepresentedMethod/RepresentedField).
    private static void SeedMethodInfoTypes(MethodAnalysisContext method)
    {
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode != OpCode.Move || instruction.Operands.Count < 2)
                continue;

            if (instruction.Operands[0] is LocalVariable destination
                && instruction.Operands[1] is RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext)
                destination.Type = (TypeAnalysisContext)instruction.Operands[1];
        }
    }

    // A comparison (CheckEqual, CheckLess, ...) writes a 0/1 result into its destination, so that local
    // is a System.Boolean regardless of what the compared operands are.
    private static void SeedComparisonResults(MethodAnalysisContext method)
    {
        var booleanType = method.AppContext.SystemTypes.SystemBooleanType;

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode is < OpCode.CheckEqual or > OpCode.CheckLessOrEqual)
                continue;

            if (instruction.Destination is LocalVariable destination)
                destination.Type = booleanType;
        }
    }
    
    //Handles typing of locals for ref/out params. Returns whether anything new was typed
    public static bool TypeAddressedLocals(MethodAnalysisContext method)
    {
        var changed = false;

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (!instruction.IsCall || instruction.Operands[0] is not MethodAnalysisContext calledMethod)
                continue;

            var firstArg = instruction.OpCode == OpCode.CallVoid ? 1 : 2;

            // the receiver of a value type's instance method is a pointer to the value
            if (!calledMethod.IsStatic && firstArg < instruction.Operands.Count
                && instruction.Operands[firstArg] is AddressOf { Target: LocalVariable receiver }
                && calledMethod.DeclaringType is { IsValueType: true } declaringType)
                changed |= SetTypeIfUnknown(receiver, declaringType);

            var paramOffset = firstArg + (calledMethod.IsStatic ? 0 : 1);

            for (var i = paramOffset; i < instruction.Operands.Count; i++)
            {
                var parameterIndex = i - paramOffset;
                if (parameterIndex > calledMethod.Parameters.Count - 1) // Probably MethodInfo*
                    continue;

                if (instruction.Operands[i] is AddressOf { Target: LocalVariable referenced }
                    && calledMethod.Parameters[parameterIndex].ParameterType is ByRefTypeAnalysisContext { ElementType: { } referencedType })
                    changed |= SetTypeIfUnknown(referenced, referencedType);
            }
        }

        return changed;
    }

    /// <summary>
    /// Rewrites reads of sibling stack slots (<c>stack_{base + relOffset}</c>) that fall inside a
    /// stack-allocated struct (e.g. <c>List&lt;T&gt;.Enumerator</c>, <c>Dictionary&lt;K,V&gt;.Enumerator</c>,
    /// <c>RaycastHit</c>, <c>Bounds</c>) into <see cref="FieldReference"/> accesses on that struct local
    /// whenever a call defining or mutating <c>&amp;baseStruct</c> dominates the read and occurred after any
    /// direct write to the sibling slot. Prevents <see cref="SsaSimplifier"/> from constant-propagating a
    /// pre-call zero-init (e.g. <c>STR XZR, [SP+0x28]</c>) across <c>MoveNext(&amp;enumerator)</c> /
    /// <c>GetEnumerator()</c> and restores real <c>foreach</c> element types and virtual calls.
    /// </summary>
    private static bool ResolveAddressedStackStructSubSlots(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph!;
        var ptrSize = method.AppContext.Binary.PointerSizeBytes;


        // Collect stack-allocated struct locals that are produced or mutated by a call (Call dest or AddressOf arg).
        var structMutations = new Dictionary<LocalVariable, List<(Block Block, int Index)>>();

        foreach (var block in cfg.Blocks)
        {
            for (var idx = 0; idx < block.Instructions.Count; idx++)
            {
                var ins = block.Instructions[idx];
                if (!ins.IsCall && ins.OpCode is not (OpCode.IndirectCall or OpCode.IndirectJump))
                    continue;

                if (ins.Destination is LocalVariable callDest && IsQualifyingStackStruct(callDest, ptrSize))
                {
                    if (!structMutations.TryGetValue(callDest, out var list))
                        structMutations[callDest] = list = [];
                    list.Add((block, idx));
                }

                for (var oi = 0; oi < ins.Operands.Count; oi++)
                {
                    if (ins.Operands[oi] is AddressOf { Target: LocalVariable addressed } && IsQualifyingStackStruct(addressed, ptrSize))
                    {
                        if (!structMutations.TryGetValue(addressed, out var list))
                            structMutations[addressed] = list = [];
                        list.Add((block, idx));
                    }
                }
            }
        }

        if (structMutations.Count == 0)
            return false;

        var candidates = new List<(LocalVariable BaseLocal, long BaseOffset, long StructSize, List<(Block Block, int Index)> Mutations)>();
        var callsByBaseOffset = new Dictionary<long, List<(Block Block, int Index, LocalVariable BaseLocal)>>();
        foreach (var kv in structMutations)
        {
            var baseLocal = kv.Key;
            var mutations = kv.Value;
            if (!TryParseStackSlotOffset(baseLocal.Register.Name, out var baseOffset))
                continue;
            var size = TypeSizes.UnboxedSize(baseLocal.Type!, ptrSize);
            if (size <= 0)
                continue;
            candidates.Add((baseLocal, baseOffset, size, mutations));

            foreach (var (mb, mi) in mutations)
            {
                if (ReferenceEquals(mb.Instructions[mi].Destination, baseLocal))
                    continue;
                if (!callsByBaseOffset.TryGetValue(baseOffset, out var cList))
                    callsByBaseOffset[baseOffset] = cList = [];
                cList.Add((mb, mi, baseLocal));
            }
        }

        if (candidates.Count == 0)
            return false;

        // Map every local to its defining (Block, Index) in SSA so we can verify no fresh write to subLocal
        // happened after the dominating struct mutation.
        var defSite = new Dictionary<LocalVariable, (Block Block, int Index)>();
        foreach (var block in cfg.Blocks)
        {
            for (var idx = 0; idx < block.Instructions.Count; idx++)
            {
                if (block.Instructions[idx].Destination is LocalVariable d)
                    defSite[d] = (block, idx);
            }
        }

        var domInfo = new DominatorInfo(cfg);
        var changed = false;

        foreach (var block in cfg.Blocks)
        {
            for (var idx = 0; idx < block.Instructions.Count; idx++)
            {
                var ins = block.Instructions[idx];
                if (ins.OpCode is OpCode.Phi or OpCode.Nop)
                    continue;

                var dest = ins.Destination;
                for (var oi = 0; oi < ins.Operands.Count; oi++)
                {
                    var op = ins.Operands[oi];
                    var isAddr = false;
                    LocalVariable? subLocal = null;

                    if (op is LocalVariable lv && !ReferenceEquals(lv, dest))
                    {
                        subLocal = lv;
                    }
                    else if (op is AddressOf { Target: LocalVariable addrLv } && ins.IsCall)
                    {
                        subLocal = addrLv;
                        isAddr = true;
                    }

                    if (subLocal == null || !TryParseStackSlotOffset(subLocal.Register.Name, out var subOffset))
                        continue;

                    // Pick the narrowest/closest dominating stack struct containing subOffset.
                    (LocalVariable BaseLocal, int RelOffset, long StructSize)? best = null;
                    foreach (var cand in candidates)
                    {
                        if (ReferenceEquals(cand.BaseLocal, subLocal))
                            continue;

                        var rel = subOffset - cand.BaseOffset;
                        if (rel <= 0 || rel >= cand.StructSize)
                            continue;

                        if (best != null && cand.StructSize >= best.Value.StructSize)
                            continue;

                        // Must have at least one mutation of cand.BaseLocal strictly dominating (block, idx)
                        // AND occurring after any definition of subLocal.
                        var dominated = false;
                        var hasSubDef = defSite.TryGetValue(subLocal, out var subDef);
                        foreach (var (mutBlock, mutIdx) in cand.Mutations)
                        {
                            var mutDominatesUse = (mutBlock == block && mutIdx < idx)
                                                  || (mutBlock != block && domInfo.Dominates(mutBlock, block));
                            if (!mutDominatesUse)
                                continue;

                            if (hasSubDef)
                            {
                                var subDefBeforeMut = (subDef.Block == mutBlock && subDef.Index < mutIdx)
                                                      || (subDef.Block != mutBlock && domInfo.Dominates(subDef.Block, mutBlock));
                                if (!subDefBeforeMut)
                                    continue;
                            }

                            dominated = true;
                            break;
                        }

                        if (!dominated)
                            continue;

                        best = (cand.BaseLocal, (int)rel, cand.StructSize);
                    }

                    if (best == null)
                        continue;

                    if (!MetadataResolver.TryFindUnboxedStructFieldPath(best.Value.BaseLocal.Type!, best.Value.RelOffset, out var outerField, out var innerPath))
                        continue;

                    var fieldRef = new FieldReference(outerField, best.Value.BaseLocal, best.Value.RelOffset, innerPath);
                    ins.SetOperand(oi, isAddr ? new AddressOf(fieldRef) : fieldRef);
                    changed = true;
                }
            }
        }

        // Symmetric half: bind pre-call WRITES to sibling stack sub-slots (`Move stack_-4C, vy; Move stack_-48, vz;`)
        // that populate fields of an address-taken stack struct (`Call callee(&stack_-50)`) right before the call.
        // Also redirect a scalar offset-0 write (`Move stack_-50 (Vector3), vx (Single)`) to `stack_-50.x` when
        // at least one sibling sub-slot write is bound to that same stack struct.
        var writesByOffset = new Dictionary<long, List<(Block Block, int Index, LocalVariable Dst)>>();
        foreach (var b in cfg.Blocks)
        {
            for (var i = 0; i < b.Instructions.Count; i++)
            {
                var move = b.Instructions[i];
                if (move.OpCode == OpCode.Move && move.Operands.Count == 2
                    && move.Operands[0] is LocalVariable wDst
                    && TryParseStackSlotOffset(wDst.Register.Name, out var wOff))
                {
                    if (!writesByOffset.TryGetValue(wOff, out var wList))
                        writesByOffset[wOff] = wList = [];
                    wList.Add((b, i, wDst));
                }
            }
        }

        var boundAnySubWrite = new HashSet<LocalVariable>();
        foreach (var block in cfg.Blocks)
        {
            for (var idx = 0; idx < block.Instructions.Count; idx++)
            {
                var ins = block.Instructions[idx];
                if (ins.OpCode != OpCode.Move || ins.Operands.Count != 2)
                    continue;

                if (ins.Operands[0] is not LocalVariable subDst || !TryParseStackSlotOffset(subDst.Register.Name, out var subOffset))
                    continue;

                // Only rebind writes whose sub-slot has no direct SSA readers (i.e. it is only read through &baseLocal).
                var hasDirectReader = false;
                foreach (var b2 in cfg.Blocks)
                {
                    foreach (var i2 in b2.Instructions)
                    {
                        if (ReferenceEquals(i2, ins))
                            continue;
                        for (var k = 0; k < i2.Operands.Count; k++)
                        {
                            if (i2.Operands[k] is LocalVariable lv && ReferenceEquals(lv, subDst))
                            {
                                hasDirectReader = true;
                                break;
                            }
                        }
                        if (hasDirectReader)
                            break;
                    }
                    if (hasDirectReader)
                        break;
                }
                if (hasDirectReader && subDst.Type is not { IsValueType: false }
                    && !(ins.Operands[1] is Immediate { Value: 0 } && subDst.Type?.FullName == "System.Int32"))
                    continue;

                // Find the narrowest stack struct passed by AddressOf to a Call in the same block AFTER idx
                // (or in a block dominated by this block), with no intervening overwrite of subOffset or
                // intervening call on a different SSA version of the same physical baseOffset.
                (LocalVariable BaseLocal, int RelOffset, long StructSize)? bestWrite = null;
                foreach (var cand in candidates)
                {
                    if (ReferenceEquals(cand.BaseLocal, subDst))
                        continue;

                    var rel = subOffset - cand.BaseOffset;
                    if (rel < 0 || rel >= cand.StructSize)
                        continue;

                    if (bestWrite != null && cand.StructSize >= bestWrite.Value.StructSize)
                        continue;

                    var reachesCall = false;
                    foreach (var (mutBlock, mutIdx) in cand.Mutations)
                    {
                        // Only bind to an AddressOf call (not a Call returning into baseLocal).
                        var callIns = mutBlock.Instructions[mutIdx];
                        if (ReferenceEquals(callIns.Destination, cand.BaseLocal))
                            continue;

                        var writeBeforeCall = (mutBlock == block && idx < mutIdx)
                                              || (mutBlock != block && domInfo.Dominates(block, mutBlock));
                        if (!writeBeforeCall)
                            continue;

                        // Do NOT bind a dead pre-call zero-init (e.g. stack_-38 = 0 before List<T>.GetEnumerator())
                        // if a whole-struct Call return into cand.BaseLocal overwrites it between idx and mutIdx!
                        if (defSite.TryGetValue(cand.BaseLocal, out var wholeDef))
                        {
                            var wholeDefIns = wholeDef.Block.Instructions[wholeDef.Index];
                            if (wholeDefIns.IsCall)
                            {
                                var defAfterWrite = (wholeDef.Block == block && wholeDef.Index > idx)
                                                    || (wholeDef.Block != block && domInfo.Dominates(block, wholeDef.Block));
                                var defBeforeCall = (wholeDef.Block == mutBlock && wholeDef.Index < mutIdx)
                                                    || (wholeDef.Block != mutBlock && domInfo.Dominates(wholeDef.Block, mutBlock));
                                if (defAfterWrite && defBeforeCall)
                                    continue;
                            }
                        }

                        // Reject if a later write to the same physical sub-slot overwrites it before this call.
                        var overwrittenBeforeCall = false;
                        if (writesByOffset.TryGetValue(subOffset, out var siblingWrites))
                        {
                            foreach (var (wBlock, wIdx, wDst) in siblingWrites)
                            {
                                if (ReferenceEquals(wDst, subDst))
                                    continue;
                                var wAfterWrite = (wBlock == block && wIdx > idx)
                                                  || (wBlock != block && domInfo.Dominates(block, wBlock));
                                var wBeforeCall = (wBlock == mutBlock && wIdx < mutIdx)
                                                  || (wBlock != mutBlock && domInfo.Dominates(wBlock, mutBlock));
                                if (wAfterWrite && wBeforeCall)
                                {
                                    overwrittenBeforeCall = true;
                                    break;
                                }
                            }
                        }
                        if (overwrittenBeforeCall)
                            continue;

                        // Reject if an earlier call on a DIFFERENT SSA version of the same physical stack slot
                        // already consumed this stack region between idx and mutIdx (stack slot reuse across calls).
                        var consumedByEarlierCall = false;
                        if (callsByBaseOffset.TryGetValue(cand.BaseOffset, out var baseCalls))
                        {
                            foreach (var (cBlock, cIdx, cLocal) in baseCalls)
                            {
                                if (ReferenceEquals(cLocal, cand.BaseLocal))
                                    continue;
                                var cAfterWrite = (cBlock == block && cIdx > idx)
                                                  || (cBlock != block && domInfo.Dominates(block, cBlock));
                                var cBeforeCall = (cBlock == mutBlock && cIdx < mutIdx)
                                                  || (cBlock != mutBlock && domInfo.Dominates(cBlock, mutBlock));
                                if (cAfterWrite && cBeforeCall)
                                {
                                    consumedByEarlierCall = true;
                                    break;
                                }
                            }
                        }
                        if (consumedByEarlierCall)
                            continue;

                        reachesCall = true;
                        break;
                    }

                    if (!reachesCall)
                        continue;

                    bestWrite = (cand.BaseLocal, (int)rel, cand.StructSize);
                }

                if (bestWrite == null)
                    continue;

                if (!MetadataResolver.TryFindUnboxedStructFieldPath(bestWrite.Value.BaseLocal.Type!, bestWrite.Value.RelOffset, out var writeOuter, out var writeInner))
                    continue;

                // Never bind a sub-slot write if ANY field along the outer->inner path is non-public
                // on another type (e.g. Touch.m_RawPosition.y where m_RawPosition is private on Touch).
                if (!IsFieldPathAccessibleForWrite(writeOuter!, writeInner, method.DeclaringType))
                    continue;

                // Skip redundant sub-field copy when baseLocal already received a whole-struct assignment of the
                // exact same struct type (e.g. `upVector = Vector3.up;` followed by `stack_-58 = upVector.z`).
                if (defSite.TryGetValue(bestWrite.Value.BaseLocal, out var existingBaseDef))
                {
                    var baseMove = existingBaseDef.Block.Instructions[existingBaseDef.Index];
                    if (baseMove.OpCode == OpCode.Move && baseMove.Operands.Count == 2)
                    {
                        var baseSrcType = baseMove.Operands[1] switch
                        {
                            LocalVariable blv => blv.Type,
                            FieldReference bfr => bfr.ResultType,
                            _ => null,
                        };
                        if (baseSrcType != null && baseSrcType.FullName == bestWrite.Value.BaseLocal.Type!.FullName)
                            continue;
                    }
                }

                var field = new FieldReference(writeOuter!, bestWrite.Value.BaseLocal, bestWrite.Value.RelOffset, writeInner);
                if (field.Offset == 0 && (ins.Operands[1] is not LocalVariable { Type: { IsValueType: false } } source
                    || source.Type.FullName != field.ResultType.FullName))
                    continue;

                if (hasDirectReader)
                {
                    // A register reload can read the same reference that an address-taken struct exposes.
                    // Preserve that SSA value and also initialize the managed field for the by-ref call.
                    if (subDst.Type?.FullName != field.ResultType.FullName
                        || (idx + 1 < block.Instructions.Count && block.Instructions[idx + 1] is
                            { OpCode: OpCode.Move, Operands: [FieldReference prior, LocalVariable value] }
                            && prior.Local == field.Local && prior.Offset == field.Offset && value == subDst))
                        continue;
                    block.Instructions.Insert(idx + 1, new Instruction(-1, OpCode.Move, field, subDst));
                    // Insertion invalidates the instruction indices in the dominance and definition maps.
                    return true;
                }
                ins.SetOperand(0, field);
                boundAnySubWrite.Add(bestWrite.Value.BaseLocal);
                changed = true;
            }
        }

        // Also collect any candidate stack struct that ALREADY received bound sub-slot writes in an earlier
        // fixpoint iteration, so its offset-0 scalar write (`Move stack_-50 (Vector3), vx (Single)`) still gets
        // rewritten to `stack_-50.x = vx` once `vx` acquires its float type on a later iteration.
        var candidateBaseLocals = new HashSet<LocalVariable>(candidates.Select(c => c.BaseLocal));
        foreach (var block in cfg.Blocks)
        {
            foreach (var ins in block.Instructions)
            {
                if (ins.OpCode == OpCode.Move && ins.Operands.Count == 2
                    && ins.Operands[0] is FieldReference { Field.IsStatic: false, Local: { } frLocal, Offset: > 0 }
                    && candidateBaseLocals.Contains(frLocal))
                {
                    boundAnySubWrite.Add(frLocal);
                }
            }
        }

        // If a stack struct received bound sub-slot writes (.y / .z) AND its offset-0 definition wrote a single
        // scalar matching field 0 (e.g. `Move stack_-50 (Vector3), vx (Single)`), rewrite that offset-0 write to
        // `Move stack_-50.x, vx` so HfaAndPackedStructRecovery collapses `.x/.y/.z` into `new Vector3(vx, vy, vz)`.
        if (boundAnySubWrite.Count > 0)
        {
            foreach (var baseLocal in boundAnySubWrite)
            {
                if (!defSite.TryGetValue(baseLocal, out var baseDefSite))
                    continue;

                var baseDefIns = baseDefSite.Block.Instructions[baseDefSite.Index];
                if (baseDefIns.OpCode != OpCode.Move || baseDefIns.Operands.Count != 2)
                    continue;

                if (!MetadataResolver.TryFindUnboxedStructFieldPath(baseLocal.Type!, 0, out var firstField, out var firstPath))
                    continue;

                if (!IsFieldPathAccessibleForWrite(firstField!, firstPath, method.DeclaringType))
                    continue;

                var firstType = firstPath is { Length: > 0 } ? firstPath[^1].FieldType : firstField!.FieldType;
                var srcType = baseDefIns.Operands[1] switch
                {
                    LocalVariable slv => slv.Type,
                    FieldReference sfr => sfr.ResultType,
                    FloatLiteral => method.AppContext.SystemTypes.SystemSingleType,
                    DoubleLiteral => method.AppContext.SystemTypes.SystemDoubleType,
                    _ => null,
                };

                if (srcType == null && baseDefIns.NativeFloatBits == 32)
                    srcType = method.AppContext.SystemTypes.SystemSingleType;
                else if (srcType == null && baseDefIns.NativeFloatBits == 64)
                    srcType = method.AppContext.SystemTypes.SystemDoubleType;

                if (srcType != null && srcType.FullName == firstType.FullName && srcType.FullName != baseLocal.Type!.FullName)
                {
                    baseDefIns.SetOperand(0, new FieldReference(firstField, baseLocal, 0, firstPath));
                    changed = true;
                }
            }
        }

        // A one-pointer value type loaded into a register may be used as its sole reference field.
        // Require both a typed register copy and an actual dereference into the referenced object.
        foreach (var load in cfg.Blocks.SelectMany(b => b.Instructions))
        {
            if (load is not { OpCode: OpCode.Move, Operands: [LocalVariable reg, LocalVariable slot] }
                || !structMutations.ContainsKey(slot) || reg.Register.Name.StartsWith("stack_", StringComparison.Ordinal)
                || TypeSizes.UnboxedSize(slot.Type!, ptrSize) != ptrSize
                || !MetadataResolver.TryFindUnboxedStructFieldPath(slot.Type!, 0, out var first, out var path)
                || first == null || !IsFieldPathAccessibleForWrite(first, path, method.DeclaringType))
                continue;
            var leading = new FieldReference(first, slot, 0, path);
            var owner = leading.ResultType;
            if (owner.IsValueType || (reg.Type != null && reg.Type.FullName != slot.Type!.FullName && reg.Type.FullName != owner.FullName))
                continue;
            var instructions = cfg.Blocks.SelectMany(b => b.Instructions);
            if (!instructions.Any(ins => ins is { OpCode: OpCode.Move, Operands: [LocalVariable copy, LocalVariable source] }
                    && source == reg && copy.Type?.FullName == owner.FullName)
                || !instructions.SelectMany(ins => ins.Operands).OfType<MemoryOperand>().Any(mem =>
                    mem.Base == reg && mem.Index == null && mem.Addend >= ptrSize
                    && MetadataResolver.ResolveInstanceFieldAtOffset(owner, mem.Addend) != null))
                continue;
            reg.Type = owner;
            load.SetOperand(1, leading);
            changed = true;
        }

        return changed;
    }

    private static bool IsFieldPathAccessibleForWrite(
        FieldAnalysisContext outerField,
        FieldAnalysisContext[]? innerPath,
        TypeAnalysisContext? currentType)
    {
        static bool IsAccessible(FieldAnalysisContext f, TypeAnalysisContext? cur) =>
            (f.Attributes & System.Reflection.FieldAttributes.FieldAccessMask) == System.Reflection.FieldAttributes.Public
            || (cur != null && f.DeclaringType?.FullName == cur.FullName);

        if (!IsAccessible(outerField, currentType))
            return false;

        if (innerPath != null)
        {
            foreach (var inner in innerPath)
            {
                if (!IsAccessible(inner, currentType))
                    return false;
            }
        }

        return true;
    }

    private static bool IsQualifyingStackStruct(LocalVariable local, int ptrSize)
    {
        if (local.Type is not { IsValueType: true, IsEnumType: false } t)
            return false;

        if (t is RuntimeClassTypeAnalysisContext or RgctxTableTypeAnalysisContext
            or MethodRgctxTableTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext
            or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext
            or ByRefTypeAnalysisContext or PointerTypeAnalysisContext)
            return false;

        if (t.FullName is "System.Boolean" or "System.Byte" or "System.SByte" or "System.Char"
            or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32"
            or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double"
            or "System.IntPtr" or "System.UIntPtr" or "System.Void")
            return false;

        return TryParseStackSlotOffset(local.Register.Name, out _);
    }

    private static bool TryParseStackSlotOffset(string? registerName, out long offset)
    {
        offset = 0;
        if (string.IsNullOrEmpty(registerName) || !registerName!.StartsWith("stack_", StringComparison.Ordinal))
            return false;

        var rest = registerName.AsSpan(6);
        var vIdx = rest.IndexOf("_v".AsSpan(), StringComparison.Ordinal);
        if (vIdx >= 0)
            rest = rest.Slice(0, vIdx);

        if (rest.Length == 0)
            return false;

        var negative = false;
        if (rest[0] == '-')
        {
            negative = true;
            rest = rest.Slice(1);
        }

        if (rest.Length == 0)
            return false;

        long mag = 0;
        for (var i = 0; i < rest.Length; i++)
        {
            var c = rest[i];
            int digit;
            if (c >= '0' && c <= '9') digit = c - '0';
            else if (c >= 'a' && c <= 'f') digit = 10 + (c - 'a');
            else if (c >= 'A' && c <= 'F') digit = 10 + (c - 'A');
            else return false;
            mag = (mag << 4) | (uint)digit;
        }

        offset = negative ? -mag : mag;
        return true;
    }

    // Fills in a local's type only when it is currently unknown, keeping propagation monotonic (a
    // type, once set, is never changed) so the fixpoint terminates. Returns whether it set anything.
    private static bool SetTypeIfUnknown(LocalVariable local, TypeAnalysisContext? type)
    {
        if (type == null || local.Type != null)
            return false;

        // Set only during the constant fallback: nothing inferred from a bare constant may reach a local
        // that is dereferenced somewhere. Those hold addresses, so a number there is not a missing type but
        // a wrong one - strictly worse, because the field lookup then runs against System.Int32 and fails
        // for good instead of staying recoverable. Copies (Move, Phi) are how it would leak, and they
        // deliberately do not consult `addressed` themselves, so the block lives here where every rule meets.
        if (_blockedFromTyping != null && _blockedFromTyping.Contains(local))
            return false;

        local.Type = type;
        return true;
    }

    private static bool PropagateStaticFieldStorage(MethodAnalysisContext method)
    {
        var staticFieldsOffset = (long)Il2CppClassUsefulOffsets.GetStaticFieldsOffset(method.AppContext.MetadataVersion, method.AppContext.Binary.is32Bit);
        var changed = false;

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode != OpCode.Move || instruction.Operands.Count < 2)
                continue;

            if (instruction.Operands[0] is not LocalVariable destination || destination.Type is StaticFieldStorageTypeAnalysisContext)
                continue;

            if (instruction.Operands[1] is not MemoryOperand { Index: null, Scale: 0 } memory || memory.Addend != staticFieldsOffset)
                continue;

            if (memory.Base is not LocalVariable { Type: RuntimeClassTypeAnalysisContext { RepresentedType: var owner } })
                continue;

            destination.Type = new StaticFieldStorageTypeAnalysisContext(owner, owner.DeclaringAssembly);
            changed = true;
        }

        return changed;
    }

    // A single propagation sweep over every move and phi. Returns whether it filled in any type.
    private static bool PropagateTypesOnce(MethodAnalysisContext method, HashSet<LocalVariable> addressed, HashSet<LocalVariable> bitwiseOrShift)
    {
        var changed = false;
        var deferredShift64Locals = CollectDeferredShift64Locals(method);

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            switch (instruction.OpCode)
            {
                case OpCode.Move:
                    changed |= PropagateMove(instruction, method, addressed);
                    break;
                case OpCode.Phi:
                    changed |= PropagatePhi(instruction, addressed);
                    break;
                case OpCode.Pack:
                    changed |= PropagatePack(instruction, method, addressed);
                    break;
                case OpCode.Throw:
                    if (instruction.Operands is [LocalVariable { Type: null } thrownLocal]
                        && !addressed.Contains(thrownLocal))
                    {
                        changed |= SetTypeIfUnknown(thrownLocal, method.AppContext.SystemTypes.SystemExceptionType);
                    }
                    break;
                case OpCode.Add or OpCode.Subtract or OpCode.Multiply:
                    changed |= PropagateArithmetic(instruction, method, addressed, bitwiseOrShift);
                    // Off by default: add/sub/mul on a pointer is address arithmetic, and a wrong numeric
                    // type is permanent, so this is opt-in until measured. The `addressed` guard already
                    // excludes every local that is dereferenced, which is most of the address arithmetic.
                    if (IntegerArithmetic)
                        changed |= PropagateIntegerResult(instruction, method, addressed, deferredShift64Locals);
                    break;
                case OpCode.ArmUnsignedDivide:
                    if (instruction.Destination is LocalVariable quotient && !addressed.Contains(quotient))
                        changed |= SetTypeIfUnknown(quotient, instruction.NativeOperandBits == 64
                            ? method.AppContext.SystemTypes.SystemUInt64Type : method.AppContext.SystemTypes.SystemUInt32Type);
                    break;
                case OpCode.Divide or OpCode.Modulo:
                    changed |= PropagateArithmetic(instruction, method, addressed, bitwiseOrShift) || PropagateIntegerResult(instruction, method, addressed, deferredShift64Locals);
                    break;
                case OpCode.And or OpCode.Or or OpCode.Xor or OpCode.Not:
                    changed |= PropagateBooleanResult(instruction, method, addressed)
                        || PropagateIntegerResult(instruction, method, addressed, deferredShift64Locals);
                    break;
                case OpCode.ArmFloatToSigned:
                    if (instruction.Destination is LocalVariable converted)
                        changed |= SetTypeIfUnknown(converted, instruction.NativeOperandBits == 64
                            ? method.AppContext.SystemTypes.SystemInt64Type : method.AppContext.SystemTypes.SystemInt32Type);
                    break;
                case OpCode.FloatTruncate or OpCode.FloatFraction or OpCode.FloatFloor or OpCode.FloatCeiling or OpCode.FloatSquareRoot:
                    changed |= PropagateArithmetic(instruction, method, addressed, bitwiseOrShift);
                    break;
                case OpCode.Negate:
                    changed |= PropagateArithmetic(instruction, method, addressed, bitwiseOrShift)
                        || PropagateIntegerResult(instruction, method, addressed, deferredShift64Locals);
                    break;
                case OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.ShiftRightUnsigned:
                    changed |= PropagateIntegerResult(instruction, method, addressed, deferredShift64Locals);
                    break;
                case >= OpCode.CheckEqual and <= OpCode.CheckLessOrEqual:
                    changed |= PropagateFloatComparisonOperands(instruction, method, addressed);
                    break;
            }
        }

        return changed;
    }

    private static void SeedThrownExceptions(MethodAnalysisContext method)
    {
        var exType = method.AppContext.SystemTypes.SystemExceptionType;
        if (exType == null || method.ControlFlowGraph == null)
            return;

        foreach (var instruction in method.ControlFlowGraph.Instructions)
        {
            if (instruction.OpCode == OpCode.Throw
                && instruction.Operands is [LocalVariable { Type: null } thrownLocal])
            {
                thrownLocal.Type = exType;
            }
        }
    }

    /// <summary>
    /// 收集直接由内存加载（尚未完成字段解析的 MemoryOperand）或非整型结构体字段加载而来的局部，
    /// 避免 64 位移位（如 ARM64 读取 8 字节 Vector2/RefreshRate 后的 <c>LSR #32</c>）在字段解析收敛前
    /// 过早将该局部污染为 <c>System.Int64</c>。
    /// </summary>
    private static HashSet<LocalVariable> CollectDeferredShift64Locals(MethodAnalysisContext method)
    {
        var set = new HashSet<LocalVariable>();
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode != OpCode.Move || instruction.Operands.Count < 2 || instruction.Operands[0] is not LocalVariable dst)
                continue;

            if (instruction.Operands[1] is MemoryOperand)
                set.Add(dst);
            else if (instruction.Operands[1] is FieldReference { ResultType: { IsValueType: true, IsEnumType: false } frType }
                     && frType.FullName is not ("System.Int64" or "System.UInt64" or "System.Int32" or "System.UInt32"
                         or "System.Int16" or "System.UInt16" or "System.Byte" or "System.SByte"
                         or "System.Char" or "System.Boolean" or "System.IntPtr" or "System.UIntPtr"))
                set.Add(dst);
        }
        return set;
    }

    /// <summary>
    /// 收集参与移位（ShiftLeft/ShiftRight/ShiftRightUnsigned）的局部：
    /// 任何进入移位运算的寄存器均只能承载整型（或打包结构体），绝不能被浮点算术反向推断污染为 float/double
    /// （典型场景：ARM64 编译器整型除法优化 SMULL + LSR #32 后续接 SCVTF 转 float）。
    /// </summary>
    private static HashSet<LocalVariable> CollectBitwiseOrShiftLocals(MethodAnalysisContext method)
    {
        var set = new HashSet<LocalVariable>();
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode is not (OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.ShiftRightUnsigned))
                continue;

            foreach (var op in instruction.Operands)
                if (op is LocalVariable lv)
                    set.Add(lv);
        }
        return set;
    }

    /// <summary>
    /// Locals that are dereferenced somewhere in the method - used as the base of a memory operand.
    /// Such a local holds an address, so giving it a numeric type is always wrong, and because
    /// propagation is monotonic that wrong type would then be permanent: every field read through it
    /// would look for an offset in (say) System.Int32's layout and never resolve. Arithmetic on a
    /// pointer is address arithmetic, so those passes skip these locals and leave them untyped for a
    /// pass that can type them properly.
    /// </summary>
    private static HashSet<LocalVariable> DereferencedLocals(MethodAnalysisContext method)
    {
        var addressed = new HashSet<LocalVariable>();

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        foreach (var operand in instruction.Operands)
            if (operand is MemoryOperand { Base: LocalVariable baseLocal })
                addressed.Add(baseLocal);

        return addressed;
    }

    // A local assigned a literal is that literal.s type: a float/double (a lifted rodata constant load),
    // or a string literal, which is unambiguously System.String and needs no inference at all.
    private static void SeedLiterals(MethodAnalysisContext method)
    {
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode != OpCode.Move || instruction.Operands[0] is not LocalVariable destination)
                continue;

            destination.Type = instruction.Operands[1] switch
            {
                FloatLiteral => method.AppContext.SystemTypes.SystemSingleType,
                DoubleLiteral => method.AppContext.SystemTypes.SystemDoubleType,
                StringLiteral => method.AppContext.SystemTypes.SystemStringType,
                _ => destination.Type,
            };
        }
    }

    // 浮点算术（Add/Sub/Mul/Div/Mod/Negate）双向类型推断：结合硬件 NativeFloatBits 线索与浮点操作数/目标互推。
    private static bool PropagateArithmetic(
        Instruction instruction,
        MethodAnalysisContext method,
        HashSet<LocalVariable> addressed,
        HashSet<LocalVariable> bitwiseOrShift)
    {
        if (instruction.Operands.Count < 2 || instruction.Operands[0] is not LocalVariable destination)
            return false;

        if (instruction.OpCode == OpCode.Multiply && instruction.SignedWideningMultiply is { } signedProduct)
            return SetTypeIfUnknown(destination, signedProduct ? method.AppContext.SystemTypes.SystemInt64Type : method.AppContext.SystemTypes.SystemUInt64Type);

        // 若没有硬件浮点标记（NativeFloatBits == 0）且目标或任一操作数参与移位指令（如 SMULL + LSR #32 整型除法），
        // 严禁按浮点算术污染，避免产生非法的 `float >> 32`（CS0019）。
        if (instruction.NativeFloatBits == 0)
        {
            if (bitwiseOrShift.Contains(destination))
                return false;
            for (var i = 1; i < instruction.Operands.Count; i++)
            {
                if (instruction.Operands[i] is LocalVariable lv && bitwiseOrShift.Contains(lv))
                    return false;
            }
        }

        var floatType = NativeFloatType(instruction.NativeFloatBits, method)
            ?? FloatOperandType(destination, method);

        for (var i = 1; floatType == null && i < instruction.Operands.Count; i++)
            floatType = FloatOperandType(instruction.Operands[i], method);

        if (floatType == null)
            return false;

        var changed = false;
        if (destination.Type == null && !addressed.Contains(destination) && !bitwiseOrShift.Contains(destination))
            changed |= SetTypeIfUnknown(destination, floatType);

        // 反向将浮点类型传播给同算术指令中仍未定型、非指针基址且未参与移位运算的局部操作数
        for (var i = 1; i < instruction.Operands.Count; i++)
        {
            if (instruction.Operands[i] is LocalVariable { Type: null } srcLocal
                && !addressed.Contains(srcLocal)
                && !bitwiseOrShift.Contains(srcLocal))
            {
                changed |= SetTypeIfUnknown(srcLocal, floatType);
            }
        }

        return changed;
    }

    private static bool PropagateFloatComparisonOperands(Instruction instruction, MethodAnalysisContext method, HashSet<LocalVariable> addressed)
    {
        if (instruction.Operands.Count < 3)
            return false;

        var floatType = NativeFloatType(instruction.NativeFloatBits, method);
        if (floatType == null)
            return false;

        var changed = false;
        for (var i = 1; i <= 2; i++)
        {
            if (instruction.Operands[i] is LocalVariable { Type: null } opLocal && !addressed.Contains(opLocal))
                changed |= SetTypeIfUnknown(opLocal, floatType);
        }

        return changed;
    }

    private static bool PropagatePack(Instruction instruction, MethodAnalysisContext method, HashSet<LocalVariable> addressed)
    {
        if (instruction.Operands.Count < 3 || instruction.Operands[0] is not LocalVariable dest)
            return false;

        var changed = false;
        var paths = dest.Type != null ? Arm64CallingConventionResolver.GetHfaFieldPaths(dest.Type) : null;
        var fallbackFloat = NativeFloatType(instruction.NativeFloatBits, method);

        for (var i = 1; i < instruction.Operands.Count; i++)
        {
            if (instruction.Operands[i] is not LocalVariable { Type: null } elemLocal || addressed.Contains(elemLocal))
                continue;

            var expected = paths != null && (i - 1) < paths.Length
                ? paths[i - 1][^1].FieldType
                : fallbackFloat;

            if (expected != null)
                changed |= SetTypeIfUnknown(elemLocal, expected);
        }

        return changed;
    }

    private static TypeAnalysisContext? NativeFloatType(byte bits, MethodAnalysisContext method) => bits switch
    {
        32 => method.AppContext.SystemTypes.SystemSingleType,
        64 => method.AppContext.SystemTypes.SystemDoubleType,
        _ => null,
    };

    // An integer operand makes the result an integer. Excludes bool operands so flag logic stays boolean.
    private static bool PropagateIntegerResult(
        Instruction instruction,
        MethodAnalysisContext method,
        HashSet<LocalVariable> addressed,
        HashSet<LocalVariable> deferredShift64Locals)
    {
        // 64 位移位（移位量 >= 32，如 ARM64 SMULL + LSR #32 整型除法）明确表明被移位操作数为 64 位整型（排除已知结构体与尚未完成字段解析的内存加载，防止 Vector2/RefreshRate 被污染为 long）
        var shiftChanged = false;
        if (instruction.OpCode is OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.ShiftRightUnsigned
            && instruction.Operands is [LocalVariable shiftDest, LocalVariable { Type: null } shiftSrc, Immediate { Value: >= 32 and < 64 }]
            && !addressed.Contains(shiftSrc)
            && !deferredShift64Locals.Contains(shiftSrc))
        {
            shiftChanged |= SetTypeIfUnknown(shiftSrc, method.AppContext.SystemTypes.SystemInt64Type);
        }

        if (instruction.Operands[0] is not LocalVariable { Type: null } destination)
            return shiftChanged;

        if (addressed.Contains(destination))
            return shiftChanged;

        // The shift count is not a data operand. A shift of an unsigned word
        // still occupies its unsigned storage slot when later passed by reference.
        if (instruction.OpCode is OpCode.ShiftLeft or OpCode.ShiftRightUnsigned
            && instruction.Operands[1] is LocalVariable { Type: { } shiftedType }
            && ((shiftedType.FullName == "System.UInt32" && instruction.NativeOperandBits is 0 or 32)
                || (shiftedType.FullName == "System.UInt64" && instruction.NativeOperandBits is 0 or 64)))
            return shiftChanged | SetTypeIfUnknown(destination, shiftedType);
        var sawImmediate = false;
        TypeAnalysisContext? inferredInteger = null;

        for (var i = 1; i < instruction.Operands.Count; i++)
        {
            var operand = instruction.Operands[i];

            if (IntegerResultType(operand, method) is { } integerType)
            {
                if (inferredInteger == null || integerType.FullName == "System.Int64")
                    inferredInteger = integerType;
                continue;
            }

            // An operand with a known type that is not an integer means this is not integer maths at all -
            // it is address arithmetic, float maths, packed-struct bit extraction, or a flag test.
            // Check ALL operands before committing an integer result type.
            if (operand is LocalVariable { Type: not null } || operand is FieldReference)
                return shiftChanged;

            sawImmediate |= operand is Immediate;
        }

        if (inferredInteger != null)
            return shiftChanged | SetTypeIfUnknown(destination, inferredInteger);

        // No operand carried a type, but one was a literal constant. Maths against a constant is integer
        // maths unless another operand said otherwise, and none did - the loop above would have returned.
        // This is what types the long tail of `x = y & 0xff` / `x = y >> 2` whose input never got a type.
        return shiftChanged | (sawImmediate && SetTypeIfUnknown(destination, method.AppContext.SystemTypes.SystemInt32Type));
    }

    private static TypeAnalysisContext? IntegerResultType(IOperand operand, MethodAnalysisContext method)
    {
        var type = operand switch
        {
            LocalVariable { Type: { } localType } => localType,
            FieldReference field => field.ResultType,
            _ => null,
        };

        return type?.FullName switch
        {
            "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16"
                or "System.Int32" or "System.UInt32" or "System.Char" => method.AppContext.SystemTypes.SystemInt32Type,
            "System.Int64" or "System.UInt64" => method.AppContext.SystemTypes.SystemInt64Type,
            _ => null,
        };
    }

    private static TypeAnalysisContext? FloatOperandType(IOperand operand, MethodAnalysisContext method) =>
        operand switch
        {
            FloatLiteral => method.AppContext.SystemTypes.SystemSingleType,
            DoubleLiteral => method.AppContext.SystemTypes.SystemDoubleType,
            LocalVariable { Type: { FullName: "System.Single" } single } => single,
            LocalVariable { Type: { FullName: "System.Double" } @double } => @double,
            FieldReference { ResultType: { FullName: "System.Single" } singleField } => singleField,
            FieldReference { ResultType: { FullName: "System.Double" } doubleField } => doubleField,
            _ => null,
        };

    // Boolean negation / logic on booleans produces System.Boolean, keeping flag combinations
    // from collapsing to untyped `object` (which boxes ints and emits `~bool` / `(!x ? 1 : 0) == null`).
    private static bool PropagateBooleanResult(Instruction instruction, MethodAnalysisContext method, HashSet<LocalVariable> addressed)
    {
        if (instruction.Operands.Count < 2 || instruction.Operands[0] is not LocalVariable { Type: null } destination)
            return false;

        if (addressed.Contains(destination))
            return false;

        if (instruction.OpCode == OpCode.Not)
        {
            if (IsBooleanOperand(instruction.Operands[1]))
                return SetTypeIfUnknown(destination, method.AppContext.SystemTypes.SystemBooleanType);

            return false;
        }

        if (instruction.Operands.Count < 3)
            return false;

        var leftBool = IsBooleanOperand(instruction.Operands[1]);
        var rightBool = IsBooleanOperand(instruction.Operands[2]);
        if ((leftBool && rightBool)
            || (leftBool && instruction.Operands[2] is Immediate { Value: 0 or 1 })
            || (rightBool && instruction.Operands[1] is Immediate { Value: 0 or 1 }))
            return SetTypeIfUnknown(destination, method.AppContext.SystemTypes.SystemBooleanType);

        return false;
    }

    private static bool IsBooleanOperand(IOperand operand) => operand switch
    {
        LocalVariable { Type.FullName: "System.Boolean" } => true,
        FieldReference { ResultType.FullName: "System.Boolean" } => true,
        _ => false,
    };

    private static bool CanPropagateToLocal(LocalVariable target, TypeAnalysisContext? type, HashSet<LocalVariable> addressed)
    {
        if (type == null || target.Type != null)
            return false;

        // A local dereferenced as a base pointer must never be claimed by a primitive/boolean type
        // leaked across a copy or phi; once set, monotonic propagation would permanently block
        // field and array resolution through it.
        if (addressed.Contains(target) && IsNumericGuess(type))
            return false;

        return true;
    }

    private static bool PropagateMove(Instruction move, MethodAnalysisContext method, HashSet<LocalVariable> addressed)
    {
        // HFA 拆包 Move 在尚未替换为 FieldReference 前绝不能互相复制整体结构体与标量类型
        if (move.HfaSourceFieldIndex >= 0)
            return false;

        var pointerSize = method.AppContext.Binary.PointerSizeBytes;
        var destination = move.Operands[0];
        var source = move.Operands[1];

        // Move local, local: copy a known type in whichever direction is missing it,
        // without letting a primitive/boolean type pollute a dereferenced pointer local.
        if (destination is LocalVariable destLocal && source is LocalVariable sourceLocal)
        {
            var changed = false;
            if (NativeFloatType(move.NativeFloatBits, method) is { } moveFloat
                && CanPropagateToLocal(destLocal, moveFloat, addressed))
            {
                changed |= SetTypeIfUnknown(destLocal, moveFloat);
                if (sourceLocal.Type != null && sourceLocal.Type.FullName != moveFloat.FullName)
                    return changed;
            }
            // Shared exception local across catch/throw merge (e.g. NullReferenceException vs IndexOutOfRangeException):
            // widen destination to their common Exception base class so `ex = otherEx` compiles cleanly.
            if (destLocal.Type != null && sourceLocal.Type != null
                && !IsDerivedOrSameType(sourceLocal.Type, destLocal.Type)
                && IsExceptionType(destLocal.Type) && IsExceptionType(sourceLocal.Type)
                && FindCommonReferenceBaseType([destLocal.Type, sourceLocal.Type]) is { } commonEx
                && commonEx.FullName != destLocal.Type.FullName)
            {
                destLocal.Type = commonEx;
                changed = true;
            }
            if (CanPropagateToLocal(destLocal, sourceLocal.Type, addressed))
                changed |= SetTypeIfUnknown(destLocal, sourceLocal.Type);
            if (CanPropagateToLocal(sourceLocal, destLocal.Type, addressed))
                changed |= SetTypeIfUnknown(sourceLocal, destLocal.Type);
            return changed;
        }

        // Move local, field: 使用 ResultType（而非最外层 Field.FieldType），避免嵌套字段（如 Plane.m_Normal.y）错误把 float 标量污染为外层结构体。
        if (destination is LocalVariable loadDest && source is FieldReference loadField)
        {
            // A call accepting a base class may type the register before its field
            // load is resolved. The defining load retains the declared subclass.
            if (loadDest.Type is { } inferred && loadField.ResultType is { } concrete &&
                !ReferenceEquals(inferred, concrete) && IsMetadataReference(concrete) &&
                !method.ParameterLocals.Contains(loadDest) &&
                ((inferred.FullName == "System.Object" && concrete.FullName != "System.Object") ||
                 HasExactBase(concrete, inferred)))
            {
                loadDest.Type = concrete;
                return true;
            }
            return SetTypeIfUnknown(loadDest, loadField.ResultType);
        }

        // Move field, local: 使用 ResultType 反向定型被写入的值局部。
        if (destination is FieldReference storeField && source is LocalVariable storeSource)
            return SetTypeIfUnknown(storeSource, storeField.ResultType);

        // 硬件明确为标量浮点转换/移动（如 SCVTF/UCVTF/FCVT/FABS/FSQRT/FMOV/SIMD lane），仅对非未解析 MemoryOperand 正向定型。
        if (destination is LocalVariable { Type: null } floatDest
            && NativeFloatType(move.NativeFloatBits, method) is { } nativeFloat
            && !addressed.Contains(floatDest)
            && source is not (MemoryOperand or ArrayAccess or ArrayLength))
        {
            return SetTypeIfUnknown(floatDest, nativeFloat);
        }

        // An element of T[] is a T, whether we loaded it (reference arrays) or only computed its address
        if (destination is LocalVariable { Type: null } elementDest
            && source is MemoryOperand { Base: LocalVariable { Type: SzArrayTypeAnalysisContext { ElementType: { } elementType } } } elementAccess
            && (elementAccess.Index != null || elementAccess.Addend >= 4L * pointerSize))
            return SetTypeIfUnknown(elementDest, elementType);

        // Recovered ArrayAccess / ArrayLength propagates element/int32 types during fixpoint resolution
        if (destination is LocalVariable { Type: null } arrElemDest
            && source is ArrayAccess { Array.Type: SzArrayTypeAnalysisContext { ElementType: { } arrElemType } })
            return SetTypeIfUnknown(arrElemDest, arrElemType);

        if (destination is ArrayAccess { Array.Type: SzArrayTypeAnalysisContext { ElementType: { } arrStoreType } }
            && source is LocalVariable { Type: null } arrStoreSrc)
            return SetTypeIfUnknown(arrStoreSrc, arrStoreType);

        if (destination is LocalVariable { Type: null } arrLenDest
            && source is ArrayLength { Array.Type: { } arrForLen })
            return SetTypeIfUnknown(arrLenDest, arrForLen.AppContext.SystemTypes.SystemInt32Type);

        // Move local, [byref]: dereferencing a managed pointer to a reference type yields that referent
        // (a struct byref accesses fields directly with no deref, so this only fires for class referents).
        if (destination is LocalVariable { Type: null } derefDest
            && source is MemoryOperand { Index: null, Scale: 0, Addend: 0, Base: LocalVariable { Type: ByRefTypeAnalysisContext { ElementType: { IsValueType: false } referent } } })
            return SetTypeIfUnknown(derefDest, referent);

        // Move local, [obj]: offset 0 of a reference-typed value is its klass pointer.
        if (destination is LocalVariable { Type: null } klassDest
            && source is MemoryOperand { Index: null, Scale: 0, Addend: 0, Base: LocalVariable { Type: { } baseType } }
            && baseType is not (RuntimeClassTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext or ByRefTypeAnalysisContext)
            && !baseType.IsValueType)
            return SetTypeIfUnknown(klassDest, new RuntimeClassTypeAnalysisContext(baseType, baseType.DeclaringAssembly));

        return false;
    }

    // A phi is a copy from each predecessor's value, so types flow both ways across it - mirroring
    // the bidirectional Move copies it decays into once SSA is destroyed.
    private static bool PropagatePhi(Instruction phi, HashSet<LocalVariable> addressed)
    {
        if (phi.Operands[0] is not LocalVariable destination)
            return false;

        var changed = false;

        // Forward: an untyped phi result prefers non-primitive/non-numeric input types.
        // When multiple distinct reference types merge at a Phi (e.g. NullReferenceException & IndexOutOfRangeException,
        // or Image & RawImage), pick their Lowest Common Ancestor (LCA) instead of arbitrarily choosing the first branch.
        if (destination.Type == null)
        {
            TypeAnalysisContext? fallbackNumeric = null;
            List<TypeAnalysisContext>? nonNumericTypes = null;

            for (var i = 1; i < phi.Operands.Count; i++)
            {
                if (phi.Operands[i] is not LocalVariable { Type: { } inputType })
                    continue;

                if (!IsNumericGuess(inputType))
                {
                    nonNumericTypes ??= [];
                    if (!nonNumericTypes.Any(t => ReferenceEquals(t, inputType) || t.FullName == inputType.FullName))
                        nonNumericTypes.Add(inputType);
                }
                else
                {
                    fallbackNumeric ??= inputType;
                }
            }

            TypeAnalysisContext? chosen = null;
            if (nonNumericTypes is { Count: 1 })
            {
                chosen = nonNumericTypes[0];
            }
            else if (nonNumericTypes is { Count: > 1 })
            {
                chosen = FindCommonReferenceBaseType(nonNumericTypes) ?? nonNumericTypes[0];
            }

            chosen ??= fallbackNumeric;
            if (chosen != null && CanPropagateToLocal(destination, chosen, addressed))
                changed = SetTypeIfUnknown(destination, chosen);
        }

        // Widening for shared exception Phi slots: if destination was typed as one Exception subclass
        // (e.g. NullReferenceException) on an earlier pass before another branch resolved to IndexOutOfRangeException,
        // widen destination to their common Exception ancestor (System.SystemException / System.Exception).
        if (destination.Type != null && IsExceptionType(destination.Type))
        {
            var exTypes = new List<TypeAnalysisContext> { destination.Type };
            var hasIncompatibleEx = false;
            for (var i = 1; i < phi.Operands.Count; i++)
            {
                if (phi.Operands[i] is LocalVariable { Type: { } inType } && IsExceptionType(inType))
                {
                    if (!IsDerivedOrSameType(inType, destination.Type))
                        hasIncompatibleEx = true;
                    exTypes.Add(inType);
                }
            }
            if (hasIncompatibleEx && FindCommonReferenceBaseType(exTypes) is { } commonEx
                && commonEx.FullName != destination.Type.FullName)
            {
                destination.Type = commonEx;
                changed = true;
            }
        }

        // Backward: a typed phi result types each of its still-untyped inputs.
        if (destination.Type != null)
        {
            for (var i = 1; i < phi.Operands.Count; i++)
            {
                if (phi.Operands[i] is LocalVariable input && CanPropagateToLocal(input, destination.Type, addressed))
                    changed |= SetTypeIfUnknown(input, destination.Type);
            }
        }

        return changed;
    }

    private static bool IsExceptionType(TypeAnalysisContext? type)
    {
        if (type == null || type.IsValueType)
            return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var cur = type; cur != null && seen.Add(cur.FullName); cur = cur.BaseType)
        {
            if (cur.FullName == "System.Exception")
                return true;
        }
        return false;
    }

    private static TypeAnalysisContext? FindCommonReferenceBaseType(List<TypeAnalysisContext> types)
    {
        if (types.Count < 2)
            return types.Count == 1 ? types[0] : null;

        // Only compute class-hierarchy LCA for regular managed reference types (not structs, pointers, or internal runtime handles).
        foreach (var t in types)
        {
            if (t.IsValueType
                || t is RuntimeClassTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext
                    or RgctxTableTypeAnalysisContext or MethodRgctxTableTypeAnalysisContext
                    or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext
                    or PointerTypeAnalysisContext or ByRefTypeAnalysisContext)
                return null;
        }

        var firstChain = new List<TypeAnalysisContext>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var cur = types[0]; cur != null && seen.Add(cur.FullName); cur = cur.BaseType)
            firstChain.Add(cur);

        for (var i = 1; i < types.Count; i++)
        {
            var otherAncestors = new HashSet<string>(StringComparer.Ordinal);
            for (var cur = types[i]; cur != null && otherAncestors.Add(cur.FullName); cur = cur.BaseType)
            { }

            firstChain.RemoveAll(c => !otherAncestors.Contains(c.FullName));
            if (firstChain.Count == 0)
                return null;
        }

        var lca = firstChain[0];
        // Avoid collapsing unrelated classes to bare System.Object (which breaks downstream member resolution),
        // unless every branch is an Exception subclass (where System.Exception is exact) or shares a concrete base class.
        if (lca.FullName == "System.Object")
            return null;

        return lca;
    }

    /// <summary>
    /// 将传给值类型实例方法 <c>this</c> 或 <c>ref</c>/<c>out</c> 形参的字段地址计算
    /// （<c>Add ptr, obj, fieldOffset</c> 或 Clang 对 16B 对齐栈结构体优化出的 <c>Or ptr, &amp;structLocal, smallOffset</c>）
    /// 折叠为 <c>AddressOf(FieldReference)</c>（生成合法 CIL <c>ldflda</c>），根治 <c>obj + int</c> 与 <c>int.Start()</c>/<c>int.Task</c>。
    /// </summary>
    private static bool FoldFieldAddressArguments(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph;
        if (cfg == null)
            return false;

        var definitions = new Dictionary<LocalVariable, Instruction?>();
        foreach (var instr in cfg.Instructions)
        {
            if (instr.Destination is LocalVariable dest)
                definitions[dest] = definitions.ContainsKey(dest) ? null : instr;
        }

        var changed = false;
        var tempId = 0;

        foreach (var block in cfg.Blocks)
        {
            for (var insIdx = 0; insIdx < block.Instructions.Count; insIdx++)
            {
                var instruction = block.Instructions[insIdx];
                if (!instruction.IsCall || instruction.Operands.Count == 0)
                    continue;

                if (instruction.Operands[0] is not MethodAnalysisContext calledMethod)
                    continue;

                var thisParamIndex = instruction.OpCode == OpCode.CallVoid ? 1 : 2;

                // 1) 值类型实例方法的 `this` 参数
                if (!calledMethod.IsStatic
                    && thisParamIndex < instruction.Operands.Count
                    && calledMethod.DeclaringType is { IsValueType: true } valueType
                    && instruction.Operands[thisParamIndex] is LocalVariable or MemoryOperand
                    && TryFoldOperandToFieldAddress(instruction.Operands[thisParamIndex], valueType, definitions, instruction, method, block, ref insIdx, ref tempId) is { } thisFieldAddr)
                {
                    instruction.SetOperand(thisParamIndex, thisFieldAddr);
                    changed = true;
                }

                // 2) ref / out / in (ByRef) 参数
                var paramOffset = calledMethod.IsStatic ? 1 : 2;
                if (instruction.OpCode == OpCode.Call)
                    paramOffset += 1;

                for (var i = paramOffset; i < instruction.Operands.Count; i++)
                {
                    var parameterIndex = i - paramOffset;
                    if (parameterIndex < 0 || parameterIndex >= calledMethod.Parameters.Count)
                        break;

                    if (calledMethod.Parameters[parameterIndex].ParameterType is not ByRefTypeAnalysisContext { ElementType: { } referencedType })
                        continue;

                    // Interlocked.CompareExchange<IntPtr> ICF alias for reference-type events:
                    // allow folding any reference/delegate static or instance field into `ref field`.
                    var foldExpectedType = parameterIndex == 0 && MetadataResolver.IsSharedInterlockedCompareExchange(calledMethod)
                        ? method.AppContext.SystemTypes.SystemObjectType
                        : referencedType;

                    if (instruction.Operands[i] is LocalVariable or MemoryOperand
                        && TryFoldOperandToFieldAddress(instruction.Operands[i], foldExpectedType, definitions, instruction, method, block, ref insIdx, ref tempId) is { } argFieldAddr)
                    {
                        instruction.SetOperand(i, argFieldAddr);
                        changed = true;
                    }
                }
            }
        }

        return changed;
    }

    private static AddressOf? TryFoldOperandToFieldAddress(
        IOperand ptrOperand,
        TypeAnalysisContext expectedType,
        Dictionary<LocalVariable, Instruction?> definitions,
        Instruction callInstruction,
        MethodAnalysisContext method,
        Block callBlock,
        ref int callInsIdx,
        ref int tempId)
    {
        IOperand current = ptrOperand;
        long totalOffset = 0;
        var sawOffsetOp = false;

        for (var depth = 0; depth < 6; depth++)
        {
            if (current is not LocalVariable curLocal
                || !definitions.TryGetValue(curLocal, out var def)
                || def == null)
                break;

            if (def.OpCode == OpCode.Move && def.Operands.Count >= 2)
            {
                // 若当前局部已持有引用类型对象（由某字段加载而来，如 `tmp = GameManager.instance` / `tmp = this.dailyRewards`），
                // 保留 curLocal 作为字段地址的宿主对象，不再继续展开到外层引用字段。
                if (def.Operands[1] is FieldReference { ResultType.IsValueType: false } && curLocal.Type is { IsValueType: false })
                    break;

                current = def.Operands[1];
                continue;
            }

            if (def.OpCode == OpCode.Add && def.Operands.Count >= 3)
            {
                if (def.Operands[2] is Immediate imm2 && imm2.Value >= 0 && imm2.Value <= 0x10000)
                {
                    totalOffset += imm2.Value;
                    current = def.Operands[1];
                    sawOffsetOp = true;
                    continue;
                }
                if (def.Operands[1] is Immediate imm1 && imm1.Value >= 0 && imm1.Value <= 0x10000)
                {
                    totalOffset += imm1.Value;
                    current = def.Operands[2];
                    sawOffsetOp = true;
                    continue;
                }
            }

            // Clang 对 16 字节对齐的栈结构体槽位（如 async 状态机 `&stateMachine + 8`）常生成 `ORR Xd, Xn, #8`
            // 注意在 SSA 阶段（SsaSimplifier 之前），操作数可能是经由 Move 指向 AddressOf 的局部临时变量，需沿 Move 解包。
            if (def.OpCode == OpCode.Or && def.Operands.Count >= 3)
            {
                IOperand? addrSide = null;
                long orOff = -1;
                if (def.Operands[2] is Immediate orImm2 && orImm2.Value is > 0 and <= 512
                    && UnwrapMoveToAddressOf(def.Operands[1], definitions) is { } unwrapped1)
                {
                    addrSide = unwrapped1;
                    orOff = orImm2.Value;
                }
                else if (def.Operands[1] is Immediate orImm1 && orImm1.Value is > 0 and <= 512
                    && UnwrapMoveToAddressOf(def.Operands[2], definitions) is { } unwrapped2)
                {
                    addrSide = unwrapped2;
                    orOff = orImm1.Value;
                }

                if (addrSide != null)
                {
                    totalOffset += orOff;
                    current = addrSide;
                    sawOffsetOp = true;
                    continue;
                }
            }

            break;
        }

        if (totalOffset < 0)
            return null;

        // Static field storage pointer (`[klass + staticFieldsOff]` or `staticBase + fieldOffset`):
        // offset 0 (first static field, e.g. a static C# event backing field) has no `Add` instruction (`!sawOffsetOp`).
        if (current is LocalVariable { Type: StaticFieldStorageTypeAnalysisContext { OwnerType: { } staticOwner } } staticLv)
        {
            var staticResolved = MetadataResolver.ResolveStaticFieldPathMatchingType(staticOwner, totalOffset, expectedType);
            if (staticResolved == null)
                return null;

            var staticFieldRef = new FieldReference(staticResolved.Value.Outer, staticLv, (int)totalOffset, staticResolved.Value.Path);
            return new AddressOf(staticFieldRef);
        }

        // Inline static_fields dereference `[klass + staticFieldsOff]` (e.g. after SsaSimplifier folds the load
        // into `Interlocked.CompareExchange([EventManager_TypeInfo + 0xB8], val, cmp)`).
        var staticFieldsOff = (long)Il2CppClassUsefulOffsets.GetStaticFieldsOffset(method.AppContext.MetadataVersion, method.AppContext.Binary.is32Bit);
        if (current is MemoryOperand { Index: null, Scale: 0, Base: LocalVariable { Type: RuntimeClassTypeAnalysisContext { RepresentedType: { } classOwner } } classLv } staticMem
            && staticMem.Addend == staticFieldsOff)
        {
            var staticResolved = MetadataResolver.ResolveStaticFieldPathMatchingType(classOwner, totalOffset, expectedType);
            if (staticResolved == null)
                return null;

            var staticFieldRef = new FieldReference(staticResolved.Value.Outer, classLv, (int)totalOffset, staticResolved.Value.Path);
            return new AddressOf(staticFieldRef);
        }

        if (!sawOffsetOp)
            return null;

        LocalVariable? ownerLocal = null;
        TypeAnalysisContext? ownerType = null;
        bool isUnboxedValueType = false;
        FieldReference? outerFieldPrefix = null;

        switch (current)
        {
            case AddressOf { Target: LocalVariable { Type: { IsValueType: true, IsEnumType: false } vt } addrLv }
                when vt.FullName is not ("System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64"
                    or "System.Int16" or "System.UInt16" or "System.Byte" or "System.SByte"
                    or "System.Boolean" or "System.Char" or "System.Single" or "System.Double"
                    or "System.IntPtr" or "System.UIntPtr"):
                ownerLocal = addrLv;
                ownerType = vt;
                isUnboxedValueType = true;
                break;

            // Async state machine / stack-struct SSA version split:
            // `Move stack_-60_v1, 0; Or ptr, &stack_-60_v1, 8; Move stack_-60_v2, -1; Call builder.Start(ptr, &stack_-60_v2)`
            // When &stack_-60_v1 was taken on the pre-init version (still untyped/Int32) while a sibling SSA version
            // of the exact same physical stack slot (`stack_-60_v2`) holds the actual struct type, resolve against it.
            case AddressOf { Target: LocalVariable rawAddrLv }
                when TryParseStackSlotOffset(rawAddrLv.Register.Name, out var rawSlotOff):
                {
                    LocalVariable? matchedSibling = null;
                    // Prefer a sibling stack local passed directly as AddressOf to the exact same call instruction
                    foreach (var op in callInstruction.Operands)
                    {
                        if (op is AddressOf { Target: LocalVariable { Type: { IsValueType: true, IsEnumType: false } sibVt } sibLv }
                            && TryParseStackSlotOffset(sibLv.Register.Name, out var sibOff)
                            && sibOff == rawSlotOff
                            && MetadataResolver.ResolveFieldPathMatchingType(sibVt, totalOffset, isUnboxedValueType: true, expectedType) != null)
                        {
                            matchedSibling = sibLv;
                            break;
                        }
                    }

                    // Fallback: unique struct-typed sibling SSA version at the same physical stack slot (e.g. `builder.get_Task()` right after `Start`)
                    if (matchedSibling == null)
                    {
                        foreach (var cand in method.Locals)
                        {
                            if (cand.Type is not { IsValueType: true, IsEnumType: false } candVt
                                || !TryParseStackSlotOffset(cand.Register.Name, out var candOff)
                                || candOff != rawSlotOff)
                                continue;
                            if (MetadataResolver.ResolveFieldPathMatchingType(candVt, totalOffset, isUnboxedValueType: true, expectedType) == null)
                                continue;

                            if (matchedSibling != null && matchedSibling.Type!.FullName != candVt.FullName)
                            {
                                matchedSibling = null;
                                break;
                            }
                            matchedSibling = cand;
                        }
                    }

                    if (matchedSibling?.Type == null)
                        return null;

                    ownerLocal = matchedSibling;
                    ownerType = matchedSibling.Type;
                    isUnboxedValueType = true;
                    break;
                }

            case LocalVariable { Type: ByRefTypeAnalysisContext { ElementType: { } byRefElem } } byRefLv:
                ownerLocal = byRefLv;
                ownerType = byRefElem;
                isUnboxedValueType = byRefElem.IsValueType;
                break;

            case LocalVariable { Type: { } lvType } lv when !lvType.IsEnumType:
                ownerLocal = lv;
                ownerType = lvType;
                isUnboxedValueType = lvType.IsValueType;
                break;

            case FieldReference { ResultType: { IsValueType: true, IsEnumType: false } frType } fr:
                ownerLocal = fr.Local;
                ownerType = frType;
                isUnboxedValueType = true;
                outerFieldPrefix = fr;
                break;

            case FieldReference { ResultType: { IsValueType: false } refFrType } refFr:
                {
                    var resolvedRef = MetadataResolver.ResolveFieldPathMatchingType(refFrType, totalOffset, isUnboxedValueType: false, expectedType);
                    if (resolvedRef == null)
                        return null;

                    var materializedOwner = new LocalVariable($"fldOwner_{callBlock.ID}_{tempId++}", new Register(null, $"FLDOWNER_{callBlock.ID}_{tempId}"))
                    {
                        Type = refFrType
                    };
                    method.Locals.Add(materializedOwner);
                    var loadOwner = new Instruction(-1, OpCode.Move, materializedOwner, refFr);
                    callBlock.Instructions.Insert(callInsIdx, loadOwner);
                    callInsIdx++;
                    definitions[materializedOwner] = loadOwner;

                    return new AddressOf(new FieldReference(resolvedRef.Value.Outer, materializedOwner, (int)totalOffset, resolvedRef.Value.Path));
                }

            default:
                return null;
        }

        if (ownerLocal == null || ownerType == null)
            return null;

        var resolved = MetadataResolver.ResolveFieldPathMatchingType(ownerType, totalOffset, isUnboxedValueType, expectedType);
        if (resolved == null)
            return null;

        if (outerFieldPrefix != null)
        {
            var combinedPath = new List<FieldAnalysisContext>(outerFieldPrefix.InnerPath.Length + 1 + resolved.Value.Path.Length);
            combinedPath.AddRange(outerFieldPrefix.InnerPath);
            combinedPath.Add(resolved.Value.Outer);
            combinedPath.AddRange(resolved.Value.Path);
            var combinedRef = new FieldReference(outerFieldPrefix.Field, outerFieldPrefix.Local, outerFieldPrefix.Offset + (int)totalOffset, combinedPath.ToArray());
            return new AddressOf(combinedRef);
        }

        var fieldRef = new FieldReference(resolved.Value.Outer, ownerLocal, (int)totalOffset, resolved.Value.Path);
        return new AddressOf(fieldRef);
    }

    private static AddressOf? UnwrapMoveToAddressOf(IOperand operand, Dictionary<LocalVariable, Instruction?> definitions)
    {
        var cur = operand;
        for (var i = 0; i < 4; i++)
        {
            if (cur is AddressOf { Target: LocalVariable } addr)
                return addr;
            if (cur is LocalVariable lv && definitions.TryGetValue(lv, out var def) && def is { OpCode: OpCode.Move, Operands.Count: >= 2 })
            {
                cur = def.Operands[1];
                continue;
            }
            break;
        }
        return null;
    }

    /// <summary>
    /// 若某局部变量（非显式 IntPtr 形参）已存在非静态 <see cref="FieldReference"/> 成员访问（如 <c>intPtr.newVect.y</c> /
    /// <c>intPtr.tcp.z</c> / <c>intPtr._rtt.Variance</c>），但该局部本身仍为 <c>null</c> 或 <c>System.IntPtr</c>，
    /// 将所有访问的共同最具体声明类型回写到该局部，根治 100+ 处 <c>IntPtr</c> 无成员 CS1061 报错。
    /// </summary>
    private static bool PropagateFieldReceiverTypes(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph;
        if (cfg == null)
            return false;

        var candidates = new Dictionary<LocalVariable, TypeAnalysisContext>();
        var conflicted = new HashSet<LocalVariable>();

        void RecordReceiver(FieldReference fr)
        {
            if (fr.Field.IsStatic || fr.Field.DeclaringType is not { IsValueType: false } decl)
                return;
            if (decl is RuntimeClassTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext
                or RgctxTableTypeAnalysisContext or MethodRgctxTableTypeAnalysisContext
                or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext)
                return;

            var lv = fr.Local;
            if (lv.Type != null && lv.Type.FullName != "System.IntPtr")
                return;
            if (lv.Type?.FullName == "System.IntPtr" && method.ParameterLocals.Contains(lv))
                return;
            if (conflicted.Contains(lv))
                return;

            if (!candidates.TryGetValue(lv, out var prev))
            {
                candidates[lv] = decl;
                return;
            }

            if (prev.FullName == decl.FullName)
                return;

            if (IsDerivedOrSameType(decl, prev))
                candidates[lv] = decl;
            else if (!IsDerivedOrSameType(prev, decl))
                conflicted.Add(lv);
        }

        foreach (var ins in cfg.Instructions)
        {
            foreach (var op in ins.Operands)
            {
                if (op is FieldReference fr)
                    RecordReceiver(fr);
                else if (op is AddressOf { Target: FieldReference afr })
                    RecordReceiver(afr);
            }
        }

        var changed = false;
        foreach (var kv in candidates)
        {
            if (conflicted.Contains(kv.Key))
                continue;
            kv.Key.Type = kv.Value;
            changed = true;
        }
        return changed;
    }

    private static FieldAnalysisContext? TryFindCapturedThisField(TypeAnalysisContext callerDecl, TypeAnalysisContext calleeDecl)
    {
        // Only for compiler-generated nested coroutine/lambda state machines (`<...>d__` / `<>c__DisplayClass`)
        if (!callerDecl.Name.Contains('<') && !callerDecl.Name.Contains("DisplayClass", StringComparison.Ordinal))
            return null;

        foreach (var f in callerDecl.Fields)
        {
            if (f.IsStatic)
                continue;
            if ((f.Name.Contains("4__this", StringComparison.Ordinal) || f.Name == "<>4__this" || f.Name.EndsWith("__this", StringComparison.Ordinal))
                && !f.FieldType.IsValueType
                && IsDerivedOrSameType(f.FieldType, calleeDecl))
            {
                return f;
            }
        }
        return null;
    }

    private static bool IsDerivedOrSameType(TypeAnalysisContext derived, TypeAnalysisContext baseType)
    {
        var targetName = baseType is GenericInstanceTypeAnalysisContext bGit ? bGit.GenericType.FullName : baseType.FullName;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var cur = derived; cur != null && seen.Add(cur.FullName); cur = cur.BaseType)
        {
            var curName = cur is GenericInstanceTypeAnalysisContext cGit ? cGit.GenericType.FullName : cur.FullName;
            if (curName == targetName)
                return true;
        }
        return false;
    }

    private static bool HasExactBase(TypeAnalysisContext derived, TypeAnalysisContext target)
    {
        var visited = new HashSet<TypeAnalysisContext>();
        for (var current = derived.BaseType; current != null && visited.Add(current); current = current.BaseType)
        {
            if (ReferenceEquals(current, target)) return true;
        }
        return false;
    }

    private static bool PropagateFromCallParameters(MethodAnalysisContext method, bool allowSharedGeneric = true)
    {
        var changed = false;

        // A lea and the call it's passed to are still separate here. The address only gets folded into the
        // call later, so an argument's address-of has to be found through the local carrying it.
        var addressesOf = new Dictionary<LocalVariable, LocalVariable>();
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode == OpCode.Move
                && instruction.Operands[0] is LocalVariable pointer
                && instruction.Operands[1] is AddressOf { Target: LocalVariable pointee })
                addressesOf[pointer] = pointee;
        }

        LocalVariable? Addressed(IOperand operand) => operand switch
        {
            AddressOf { Target: LocalVariable direct } => direct,
            LocalVariable local when addressesOf.TryGetValue(local, out var indirect) => indirect,
            _ => null
        };

        var callerThisLocal = !method.IsStatic
            ? method.ParameterLocals.FirstOrDefault(p => p.IsThis)
            : null;

        foreach (var instruction in method.ControlFlowGraph.Instructions)
        {
            if (!instruction.IsCall)
                continue;

            if (instruction.Operands[0] is not MethodAnalysisContext calledMethod)
                continue;

            var isSharedGenericCall = !allowSharedGeneric && MetadataResolver.HasSharedGenericArgument(calledMethod);
            var isSharedInterlocked = !allowSharedGeneric && MetadataResolver.IsSharedInterlockedCompareExchange(calledMethod);

            // 仅延迟会抢先污染泛型实例（如 List<System.Object>）或 ICF Interlocked.CompareExchange<IntPtr> 的类型，绝不延迟 System.Object[] 等数组定型
            bool ShouldDeferSharedGenericType(TypeAnalysisContext? type) =>
                (isSharedGenericCall && type is GenericInstanceTypeAnalysisContext git && MetadataResolver.TypeContainsSharedGenericArg(git))
                || (isSharedInterlocked && type?.FullName is "System.IntPtr" or "System.Object" or "System.__Canon");

            // Return value: a constructor yields its declaring type, otherwise the declared return type.
            if (instruction.Destination is LocalVariable returnValue)
            {
                var producedType = calledMethod.Name is ".ctor" or ".cctor" ? calledMethod.DeclaringType : calledMethod.ReturnType;

                if (producedType != method.AppContext.SystemTypes.SystemVoidType
                    && !ShouldDeferSharedGenericType(producedType))
                    changed |= SetTypeIfUnknown(returnValue, producedType);
            }


            // Call operands
            // 0. Target
            // 1. ReturnValue
            // 2. thisParam
            // ... parameters

            // CallVoid operands
            // 0. Target
            // 1. thisParam
            // ... parameters
            var thisParamIndex = instruction.OpCode == OpCode.CallVoid ? 1 : 2;

            // LLVM DeadArgumentElimination (DAE) on hidden private/internal instance methods that never read `this` (X0):
            // callers omit reloading X0 before `BL`, leaving stale previous return values (Transform/GameObject/List) in X0.
            // When the callee's ARM64 entry proves X0 is overwritten before any read:
            //  1) If caller's own `this` derives from callee.DeclaringType -> restore `this`.
            //  2) If caller is a compiler-generated coroutine/lambda state machine (`<...>d__` / `<>c__DisplayClass`)
            //     carrying a `<>4__this` field deriving from callee.DeclaringType -> restore `this.<>4__this`.
            if (!calledMethod.IsStatic
                && calledMethod.Name is not ".ctor" and not ".cctor"
                && callerThisLocal != null
                && method.DeclaringType != null
                && calledMethod.DeclaringType is { IsValueType: false } calleeDecl
                && calleeDecl.FullName != "System.Object"
                && thisParamIndex < instruction.Operands.Count
                && !ReferenceEquals(instruction.Operands[thisParamIndex], callerThisLocal)
                && MetadataResolver.IsDeadThisParameterArm64(method.AppContext, calledMethod))
            {
                var existingReceiverType = instruction.Operands[thisParamIndex] switch
                {
                    LocalVariable rxLv => rxLv.Type,
                    FieldReference rxFr => rxFr.ResultType,
                    _ => null,
                };
                var receiverNeedsRepair = existingReceiverType == null
                    || existingReceiverType.FullName is "System.IntPtr" or "System.UIntPtr"
                    || !IsDerivedOrSameType(existingReceiverType, calleeDecl);

                if (receiverNeedsRepair)
                {
                    if (IsDerivedOrSameType(method.DeclaringType, calleeDecl))
                    {
                        instruction.SetOperand(thisParamIndex, callerThisLocal);
                        changed = true;
                    }
                    else if (TryFindCapturedThisField(method.DeclaringType, calleeDecl) is { } capturedThisField
                        && (instruction.Operands[thisParamIndex] is not FieldReference { Field: var existingF } || !ReferenceEquals(existingF, capturedThisField)))
                    {
                        var capturedRef = new FieldReference(capturedThisField, callerThisLocal, capturedThisField.BackingData?.FieldOffset ?? 0);
                        instruction.SetOperand(thisParamIndex, capturedRef);
                        changed = true;
                    }
                }
            }

            // 'this' param
            if (!calledMethod.IsStatic
                && thisParamIndex < instruction.Operands.Count
                && instruction.Operands[thisParamIndex] is LocalVariable thisParam
                && !ShouldDeferSharedGenericType(calledMethod.DeclaringType))
            {
                changed |= SetTypeIfUnknown(thisParam, calledMethod.DeclaringType);
            }

            // Value type instance method, first arg is address of value, but we need to type the value
            if (!calledMethod.IsStatic
                && thisParamIndex < instruction.Operands.Count
                && Addressed(instruction.Operands[thisParamIndex]) is { } addressedReceiver
                && calledMethod.DeclaringType is { IsValueType: true } valueType
                && !ShouldDeferSharedGenericType(valueType))
            {
                changed |= SetTypeIfUnknown(addressedReceiver, valueType);
            }

            // Remaining arguments map positionally onto the callee's declared parameters.
            var paramOffset = calledMethod.IsStatic ? 1 : 2;
            if (instruction.OpCode == OpCode.Call) // Skip the return value operand
                paramOffset += 1;

            for (var i = paramOffset; i < instruction.Operands.Count; i++)
            {
                var parameterIndex = i - paramOffset;
                if (parameterIndex > calledMethod.Parameters.Count - 1) // Probably MethodInfo*
                    continue;

                var parameterType = calledMethod.Parameters[parameterIndex].ParameterType;
                if (ShouldDeferSharedGenericType(parameterType is ByRefTypeAnalysisContext b ? b.ElementType : parameterType))
                    continue;

                // A by-ref parameter says how the argument is passed, not what the argument holds. Where we
                // found the address-of, the local it names is the variable being passed, so it holds the
                // referent - that is the type worth learning.
                //
                // Where we did not, the operand is only the register il2cpp computed the pointer in, and
                // claiming T& for it is the one thing that must not happen: C# has no way to write a byref
                // local that is not bound to an existing variable, so every definition of it decompiles to
                // `ref T x = <value>;` - CS8172, and CS1510 on the same line, 546 and 416 methods. The
                // by-ref-ness belongs at the call site instead, where LoadOperand now puts it back.
                if (parameterType is ByRefTypeAnalysisContext { ElementType: { } referencedType })
                {
                    if (Addressed(instruction.Operands[i]) is { } referenced)
                        changed |= SetTypeIfUnknown(referenced, referencedType);
                    else if (!IlGenerator.ByRefAtCallSite && instruction.Operands[i] is LocalVariable pointerRegister)
                        changed |= SetTypeIfUnknown(pointerRegister, parameterType);

                    continue;
                }

                // The mirror case: a value type larger than a register is passed indirectly by the ABI even
                // when the parameter is declared by value, so an address-of here names a variable holding
                // exactly the parameter's own type.
                if (IlGenerator.ByRefAtCallSite && instruction.Operands[i] is AddressOf { Target: LocalVariable indirectlyPassed })
                {
                    if (parameterType.IsValueType)
                        changed |= SetTypeIfUnknown(indirectlyPassed, parameterType);

                    continue;
                }

                if (instruction.Operands[i] is LocalVariable local)
                    changed |= SetTypeIfUnknown(local, parameterType);
            }
        }

        return changed;
    }

    private static void PropagateFromParameters(MethodAnalysisContext method)
    {
        // 'this'
        if (!method.IsStatic)
        {
            var thisLocal = method.ParameterLocals.FirstOrDefault(p => p.IsThis);
            if (thisLocal != null)
                thisLocal.Type = method.DeclaringType is { GenericParameters.Count: > 0 } generic
                    ? new GenericInstanceTypeAnalysisContext(generic, generic.GenericParameters)
                    : method.DeclaringType;
        }

        if (method.ParameterLocals.FirstOrDefault(p => p.IsMethodInfo) is { } methodInfoLocal && method.DeclaringType is { } owner)
            methodInfoLocal.Type = new RuntimeMethodInfoAnalysisContext(method, owner.DeclaringAssembly);

        if (method.Parameters.Count == 0)
            return;

        // Normal params
        var fallbackIndex = 0;
        foreach (var local in method.ParameterLocals)
        {
            if (local.IsThis || local.IsMethodInfo)
                continue;

            var paramIndex = local.ParameterIndex >= 0 ? local.ParameterIndex : fallbackIndex;
            fallbackIndex++;

            if (paramIndex >= method.Parameters.Count)
                continue;

            local.Type = method.Parameters[paramIndex].ParameterType;
        }
    }

    private static void PropagateFromReturn(MethodAnalysisContext method)
    {
        var returns = method.ControlFlowGraph!.Instructions.Where(i => i.OpCode == OpCode.Return);

        foreach (var instruction in returns)
        {
            if (instruction.Operands.Count == 1 && instruction.Operands[0] is LocalVariable local)
                local.Type = method.ReturnType;
        }
    }
}
