using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Disarm;
using Disarm.InternalDisassembly;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Il2CppApiFunctions;

public class NewArm64KeyFunctionAddresses : BaseKeyFunctionAddresses
{
    private static readonly (string Namespace, string Type, string Method)[] WriteBarrierAnchors =
    [
        ("System.Threading.Tasks", "Task`1", "GetAwaiter"),
        ("System.Threading.Tasks", "Task", "GetAwaiter"),
        ("System.Threading", "ExecutionContext", "get_LogicalCallContext"),
        ("System.Threading", "CancellationTokenSource", "get_Token"),
        ("System", "BadImageFormatException", "get_Message"),
    ];

    private HashSet<ulong>? _callTargets;

    private ReadOnlySpan<byte> GetTextSectionBytes(out ulong baseVa)
    {
        var binary = _appContext.Binary;
        baseVa = binary.GetVirtualAddressOfPrimaryExecutableSection();
        return binary.GetEntirePrimaryExecutableSection();
    }

    public override void Find(Cpp2IL.Core.Model.Contexts.ApplicationAnalysisContext applicationAnalysisContext)
    {
        base.Find(applicationAnalysisContext);

        _callTargets = null;
    }

    private static long SignExtend26(uint raw26) => ((int)(raw26 << 6)) >> 6;

    private static long SignExtend19(uint raw19) => ((int)(raw19 << 13)) >> 13;

    private static bool TryDecodeUnconditionalB(uint word, ulong pc, out ulong target)
    {
        if ((word & 0xFC00_0000u) == 0x1400_0000u)
        {
            target = (ulong)((long)pc + (SignExtend26(word & 0x03FF_FFFFu) << 2));
            return true;
        }
        target = 0;
        return false;
    }

    private static bool TryDecodeBL(uint word, ulong pc, out ulong target)
    {
        if ((word & 0xFC00_0000u) == 0x9400_0000u)
        {
            target = (ulong)((long)pc + (SignExtend26(word & 0x03FF_FFFFu) << 2));
            return true;
        }
        target = 0;
        return false;
    }

    private static bool TryDecodeConditionalB(uint word, ulong pc, out ulong target)
    {
        // B.cond: 01010100 imm19 0 cond (mask 0xFF00_0010 == 0x5400_0000)
        if ((word & 0xFF00_0010u) == 0x5400_0000u)
        {
            target = (ulong)((long)pc + (SignExtend19((word >> 5) & 0x7FFFFu) << 2));
            return true;
        }
        target = 0;
        return false;
    }

    private HashSet<ulong> GetCallTargets()
    {
        if (_callTargets != null)
            return _callTargets;

        var targets = new HashSet<ulong>();
        var bytes = GetTextSectionBytes(out var baseVa);
        var count = bytes.Length / 4;
        for (var i = 0; i < count; i++)
        {
            var word = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(i * 4, 4));
            if (TryDecodeBL(word, baseVa + (ulong)i * 4UL, out var target))
                targets.Add(target);
        }

        _callTargets = targets;
        return targets;
    }

    private bool IsFunctionStart(ReadOnlySpan<byte> bytes, ulong baseVa, int index)
    {
        var pc = baseVa + (ulong)index * 4UL;
        if (GetCallTargets().Contains(pc))
            return true;

        if (index == 0)
            return true;

        // Decode only the single preceding 4-byte instruction to test non-fallthrough
        var prevSlice = bytes.Slice((index - 1) * 4, 4);
        var prevWord = BinaryPrimitives.ReadUInt32LittleEndian(prevSlice);
        if (TryDecodeUnconditionalB(prevWord, pc - 4UL, out _))
            return true;

        var enumerator = Disassembler.Disassemble(prevSlice, pc - 4UL, new(true, true, false));
        var previous = enumerator.MoveNext() ? enumerator.Current : default;
        return previous.Mnemonic is Arm64Mnemonic.RET or Arm64Mnemonic.RETAA or Arm64Mnemonic.RETAB or Arm64Mnemonic.BR or Arm64Mnemonic.BRK or Arm64Mnemonic.INVALID
               || (previous.Mnemonic == Arm64Mnemonic.B && previous.MnemonicConditionCode is Arm64ConditionCode.NONE or Arm64ConditionCode.AL);
    }

    protected override IEnumerable<ulong> FindAllThunkFunctions(ulong addr, uint maxBytesBack = 0, params ulong[] addressesToIgnore)
    {
        // Zero-allocation raw ARM64 .text scan (avoids materializing millions of Arm64Instruction structs in RAM)
        var results = new List<ulong>();
        var bytes = GetTextSectionBytes(out var baseVa);
        var count = bytes.Length / 4;
        var maxInstructionsBack = (int)(maxBytesBack / 4);

        for (var index = 0; index < count; index++)
        {
            var pc = baseVa + (ulong)index * 4UL;
            var word = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(index * 4, 4));

            // a thunk ends by tail-calling the real function (`B addr`)
            if (!TryDecodeUnconditionalB(word, pc, out var target) || target != addr)
                continue;

            if (addressesToIgnore.Contains(pc))
                continue;

            // walk back over any setup instructions to the start of the function containing the branch,
            // bailing if it's too far away to be a thunk
            for (var back = 0; back <= maxInstructionsBack && index - back >= 0; back++)
            {
                if (!IsFunctionStart(bytes, baseVa, index - back))
                    continue;

                var start = baseVa + (ulong)(index - back) * 4UL;
                if (!addressesToIgnore.Contains(start))
                    results.Add(start);

                break;
            }
        }

        return results;
    }

    protected override ulong FindFirstCallTargetInMethod(ulong methodVa)
    {
        var instructions = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, methodVa, false);
        var call = instructions.FirstOrDefault(i => i.Mnemonic == Arm64Mnemonic.BL);
        return call.Mnemonic == Arm64Mnemonic.BL ? call.BranchTarget : 0;
    }

    private static readonly (string Namespace, string Type, string Method, int ParamCount)[] ObjectIsInstAnchors =
    [
        ("System", "Type", "IsInstanceOfType", 1),
        ("System", "RuntimeType", "IsInstanceOfType", 1),
        ("System", "Delegate", "Equals", 1),
        ("System", "Type", "Equals", 1),
        ("System", "Attribute", "Equals", 1),
        ("System.Reflection", "MemberInfo", "Equals", 1),
        ("System", "Exception", "Equals", 1),
    ];

    protected override ulong GetObjectIsInstFromSystemType()
    {
        Logger.Verbose("\tTrying to find il2cpp::vm::Object::IsInst via corlib anchors (ARM64)...");

        var classInitActual = il2cpp_runtime_class_init_export != 0
            ? FindFunctionThisIsAThunkOf(il2cpp_runtime_class_init_export)
            : 0;

        ulong UnwrapThunk(ulong addr)
        {
            if (addr == 0)
                return 0;
            try
            {
                var body = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, addr, false, 4);
                if (body.Count == 1
                    && body[0].Mnemonic == Arm64Mnemonic.B
                    && body[0].MnemonicConditionCode is Arm64ConditionCode.NONE or Arm64ConditionCode.AL)
                    return body[0].BranchTarget;
            }
            catch
            {
                // ignore undecodable targets
            }
            return addr;
        }

        bool LooksLikeObjectIsInst(ulong addr)
        {
            if (addr == 0)
                return false;
            try
            {
                var body = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, addr, false, 28);
                if (body.Count < 8)
                    return false;

                var hasNullCheck = false;
                var hasKlassLoad = false;
                var hasAssignableCall = false;
                var hasComFlagCheck = false;
                var flagAddrRegs = new HashSet<Arm64Register>();

                for (var i = 0; i < body.Count; i++)
                {
                    var ins = body[i];
                    if (i < 10 && ins.Mnemonic is Arm64Mnemonic.CBZ or Arm64Mnemonic.CBNZ && ins.Op0Reg == Arm64Register.X0)
                        hasNullCheck = true;
                    else if (ins.Mnemonic == Arm64Mnemonic.LDR && ins.MemOffset == 0 && ins.MemBase != Arm64Register.X31 && ins.Op0Reg is >= Arm64Register.X0 and <= Arm64Register.X30)
                        hasKlassLoad = true;
                    else if (ins.Mnemonic == Arm64Mnemonic.BL)
                        hasAssignableCall = true;
                    else if (ins.Mnemonic is Arm64Mnemonic.LDRB or Arm64Mnemonic.LDRH && ins.MemOffset is >= 0x120 and <= 0x148)
                        hasComFlagCheck = true;
                    else if (ins.Mnemonic == Arm64Mnemonic.ADD && ins.Op2Kind == Arm64OperandKind.Immediate && ins.Op2Imm is >= 0x120 and <= 0x148)
                        flagAddrRegs.Add(ins.Op0Reg);
                    else if (ins.Mnemonic is Arm64Mnemonic.LDRH or Arm64Mnemonic.LDRB && ins.MemOffset == 0 && flagAddrRegs.Contains(ins.MemBase))
                        hasComFlagCheck = true;
                }

                return hasNullCheck && hasKlassLoad && hasAssignableCall && hasComFlagCheck;
            }
            catch
            {
                return false;
            }
        }

        bool IsKnownNonIsInst(ulong candidate, ulong unwrapped) =>
            candidate == il2cpp_codegen_initialize_runtime_metadata
            || candidate == il2cpp_codegen_initialize_method
            || candidate == il2cpp_runtime_class_init_export
            || (classInitActual != 0 && (candidate == classInitActual || unwrapped == classInitActual));

        foreach (var (ns, typeName, methodName, paramCount) in ObjectIsInstAnchors)
        {
            var type = ReflectionCache.GetType(typeName, ns);
            if (type?.Methods == null)
                continue;

            foreach (var method in type.Methods.Where(m => m.Name == methodName && (m.Parameters?.Length ?? 0) == paramCount && m.MethodPointer != 0))
            {
                List<Arm64Instruction> instructions;
                try
                {
                    instructions = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, method.MethodPointer, false, 64);
                }
                catch
                {
                    continue;
                }

                var methodStart = method.MethodPointer;
                var methodEnd = instructions.Count > 0 ? instructions[^1].Address + 4 : methodStart;

                for (var i = 0; i < instructions.Count; i++)
                {
                    var ins = instructions[i];
                    ulong candidate = 0;
                    if (ins.Mnemonic == Arm64Mnemonic.BL)
                        candidate = ins.BranchTarget;
                    else if (ins.Mnemonic == Arm64Mnemonic.B
                             && ins.MnemonicConditionCode is Arm64ConditionCode.NONE or Arm64ConditionCode.AL
                             && (ins.BranchTarget < methodStart || ins.BranchTarget >= methodEnd))
                        candidate = ins.BranchTarget;

                    if (candidate == 0)
                        continue;

                    var unwrapped = UnwrapThunk(candidate);
                    if (IsKnownNonIsInst(candidate, unwrapped))
                        continue;

                    if (LooksLikeObjectIsInst(unwrapped))
                    {
                        Logger.VerboseNewline($"Success via {ns}.{typeName}::{methodName}. IsInst found at 0x{unwrapped:X}");
                        return unwrapped;
                    }

                    // For icall wrappers (e.g. Type::IsInstanceOfType -> vm::Type::IsInstanceOfType), check 1 level deeper
                    if (typeName is "Type" or "RuntimeType" && methodName == "IsInstanceOfType")
                    {
                        try
                        {
                            var subBody = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, unwrapped, false, 32);
                            foreach (var subIns in subBody)
                            {
                                var subCand = subIns.Mnemonic == Arm64Mnemonic.BL
                                    ? subIns.BranchTarget
                                    : (subIns.Mnemonic == Arm64Mnemonic.B && subIns.MnemonicConditionCode is Arm64ConditionCode.NONE or Arm64ConditionCode.AL ? subIns.BranchTarget : 0);
                                if (subCand == 0)
                                    continue;
                                var subUnwrapped = UnwrapThunk(subCand);
                                if (LooksLikeObjectIsInst(subUnwrapped))
                                {
                                    Logger.VerboseNewline($"Success via {ns}.{typeName}::{methodName} (icall). IsInst found at 0x{subUnwrapped:X}");
                                    return subUnwrapped;
                                }
                            }
                        }
                        catch
                        {
                            // ignore
                        }
                    }
                }
            }
        }

        Logger.VerboseNewline("Could not verify il2cpp::vm::Object::IsInst signature. Aborting.");
        return 0;
    }

    protected override ulong GetWriteBarrier()
    {
        Logger.Verbose("\tLooking for Il2CppCodeGenWriteBarrier via corlib reference-field stores (ARM64)...");

        var votes = new Dictionary<ulong, int>();

        foreach (var (@namespace, typeName, methodName) in WriteBarrierAnchors)
        {
            var method = ReflectionCache.GetType(typeName, @namespace)?.Methods?.FirstOrDefault(m => m.Name == methodName);

            if (method == null || method.MethodPointer == 0)
                continue;

            var body = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, method.MethodPointer, true);

            foreach (var target in FindWriteBarrierCalls(body).Distinct())
                votes[target] = (votes.TryGetValue(target, out var count) ? count : 0) + 1;
        }

        var best = 0ul;
        var bestVotes = 0;

        foreach (var vote in votes)
        {
            if (vote.Value <= bestVotes)
                continue;

            best = vote.Key;
            bestVotes = vote.Value;
        }

        if (best == 0)
        {
            Logger.VerboseNewline("Not found. Write barriers disabled?");
            return 0;
        }

        Logger.VerboseNewline($"Found at 0x{best:X} (found in {bestVotes} of {WriteBarrierAnchors.Length} checked methods)");

        return best;
    }

    private static IEnumerable<ulong> FindWriteBarrierCalls(List<Arm64Instruction> body)
    {
        const int window = 6;

        for (var i = 0; i < body.Count; i++)
        {
            var call = body[i];

            if (call.Mnemonic is not (Arm64Mnemonic.BL or Arm64Mnemonic.B))
                continue;

            if (call.Mnemonic == Arm64Mnemonic.B && call.MnemonicConditionCode is not (Arm64ConditionCode.NONE or Arm64ConditionCode.AL))
                continue;

            if (IsPrecededByGuardedStore(body, i, window))
                yield return call.BranchTarget;
        }
    }

    private static bool IsPrecededByGuardedStore(List<Arm64Instruction> body, int callIndex, int window)
    {
        var start = callIndex - window < 0 ? 0 : callIndex - window;

        for (var i = start; i < callIndex; i++)
        {
            var addrInsn = body[i];

            // Il2CppCodeGenWriteBarrier((void**)&obj->field, value) passes the field address in X0:
            //   ADD X0, Xbase, #offset   or   MOV X0, Xbase (offset 0)
            if (addrInsn.Mnemonic is not (Arm64Mnemonic.ADD or Arm64Mnemonic.MOV) || addrInsn.Op0Reg != Arm64Register.X0)
                continue;

            var addrBase = addrInsn.Op1Reg;
            var addrOffset = addrInsn.Mnemonic == Arm64Mnemonic.ADD && addrInsn.Op2Kind == Arm64OperandKind.Immediate
                ? addrInsn.Op2Imm
                : 0;

            for (var j = start; j < callIndex; j++)
            {
                var store = body[j];

                if (store.Mnemonic is not (Arm64Mnemonic.STR or Arm64Mnemonic.STUR or Arm64Mnemonic.STLR)
                    || store.Op0Reg is < Arm64Register.X0 or > Arm64Register.X31)
                    continue;

                if (store.MemBase == addrBase && store.MemOffset == addrOffset)
                    return true;
            }
        }

        return false;
    }

    protected override void AttemptInstructionAnalysisToFillGaps()
    {
        if (il2cpp_object_new == 0 && il2cpp_codegen_object_new == 0)
        {
            Logger.Verbose("\tAttempting to use Array.GetEnumerator to find il2cpp_codegen_object_new (ARM64)...");
            if (ReflectionCache.GetType("Array", "System")?.Methods?.FirstOrDefault(m => m.Name == "GetEnumerator") is { MethodPointer: > 0 } methodDef)
            {
                var body = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, methodDef.MethodPointer, true);
                var calls = body.Where(i => i.Mnemonic == Arm64Mnemonic.BL).Select(i => i.BranchTarget).ToList();
                // Typically: 1st call is metadata init (if not already initialized), next call is il2cpp_codegen_object_new
                var candidate = calls.FirstOrDefault(c => c != il2cpp_codegen_initialize_runtime_metadata && c != il2cpp_codegen_initialize_method);
                if (candidate != 0)
                {
                    il2cpp_codegen_object_new = candidate;
                    Logger.VerboseNewline($"Found il2cpp_codegen_object_new at 0x{il2cpp_codegen_object_new:X}");
                }
            }
        }

        if (il2cpp_codegen_initialize_runtime_metadata != 0 && il2cpp_codegen_initialize_runtime_metadata_inline == 0)
        {
            // On ARM64 Unity 2021+/2022+, il2cpp_codegen_initialize_runtime_metadata is:
            //   STR X30, [SP, #-16]!; BL vm::MetadataCache::InitializeRuntimeMetadata; DMB; LDR X30, ...; RET
            // and il2cpp_codegen_initialize_runtime_metadata_inline is a sibling thunk `B InitializeRuntimeMetadata`.
            var innerTarget = FindFirstCallTargetInMethod(il2cpp_codegen_initialize_runtime_metadata);
            if (innerTarget != 0)
            {
                var inlineThunk = FindAllThunkFunctions(innerTarget, 0, il2cpp_codegen_initialize_runtime_metadata).FirstOrDefault();
                if (inlineThunk != 0)
                {
                    il2cpp_codegen_initialize_runtime_metadata_inline = inlineThunk;
                    Logger.VerboseNewline($"\tFound il2cpp_codegen_initialize_runtime_metadata_inline at 0x{inlineThunk:X} (thunk of 0x{innerTarget:X})");
                }
            }
        }
    }

    protected override ulong FindFunctionThisIsAThunkOf(ulong thunkPtr, bool prioritiseCall = false)
    {
        var instructions = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, thunkPtr, false);

        var target = prioritiseCall ? Arm64Mnemonic.BL : Arm64Mnemonic.B;
        var matchingCall = instructions.FirstOrDefault(i => i.Mnemonic == target);

        if (matchingCall.Mnemonic == Arm64Mnemonic.INVALID)
        {
            target = target == Arm64Mnemonic.BL ? Arm64Mnemonic.B : Arm64Mnemonic.BL;
            matchingCall = instructions.FirstOrDefault(i => i.Mnemonic == target);
        }

        return matchingCall.Mnemonic != Arm64Mnemonic.INVALID ? matchingCall.BranchTarget : 0;
    }

    protected override int GetCallerCount(ulong toWhere)
    {
        var bytes = GetTextSectionBytes(out var baseVa);
        var count = bytes.Length / 4;
        var callers = 0;
        for (var i = 0; i < count; i++)
        {
            var pc = baseVa + (ulong)i * 4UL;
            var word = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(i * 4, 4));
            if ((TryDecodeBL(word, pc, out var t) && t == toWhere)
                || (TryDecodeUnconditionalB(word, pc, out t) && t == toWhere)
                || (TryDecodeConditionalB(word, pc, out t) && t == toWhere))
            {
                callers++;
            }
        }
        return callers;
    }

    protected override void FindIl2CppDefaults()
    {
        try
        {
            var corlibExport = _appContext.Binary.GetVirtualAddressOfExportedFunctionByName("il2cpp_get_corlib");
            if (corlibExport == 0)
                return;

            var body = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, corlibExport, false);
            if (body.Count > 0 && body[0].Mnemonic == Arm64Mnemonic.B
                && body[0].MnemonicConditionCode is Arm64ConditionCode.NONE or Arm64ConditionCode.AL)
            {
                body = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, body[0].BranchTarget, false);
            }

            // Pattern 1 (direct, Unity 6000): ADRP Xr, page; ADD Xr, Xr, off; LDR X0, [Xr]; RET
            // Pattern 2 (GOT, Unity 2021/2022): ADRP Xr, page; LDR Xr, [Xr + off]; LDR X0, [Xr]; RET
            // Pattern 3 (folded): ADRP Xr, page; LDR X0, [Xr + off]; RET
            var pages = new Dictionary<Arm64Register, ulong>();
            var resolvedPtrs = new Dictionary<Arm64Register, ulong>();
            ulong defaultsAddr = 0;

            for (var i = 0; i < body.Count && i < 12; i++)
            {
                var ins = body[i];
                if (ins.Mnemonic == Arm64Mnemonic.ADRP && ins.Op0Kind == Arm64OperandKind.Register && ins.Op1Kind == Arm64OperandKind.Immediate)
                {
                    pages[ins.Op0Reg] = (ulong)((long)(ins.Address & ~0xFFFUL) + ins.Op1Imm);
                }
                else if (ins.Mnemonic == Arm64Mnemonic.ADD && ins.Op0Kind == Arm64OperandKind.Register
                         && ins.Op1Kind == Arm64OperandKind.Register && ins.Op2Kind == Arm64OperandKind.Immediate
                         && pages.TryGetValue(ins.Op1Reg, out var addPage))
                {
                    resolvedPtrs[ins.Op0Reg] = addPage + (ulong)ins.Op2Imm;
                }
                else if (ins.Mnemonic == Arm64Mnemonic.LDR && ins.Op0Kind == Arm64OperandKind.Register
                         && ins.Op1Kind == Arm64OperandKind.Memory)
                {
                    if (resolvedPtrs.TryGetValue(ins.MemBase, out var ptrBase) && ins.MemOffset == 0 && ins.Op0Reg == Arm64Register.X0)
                    {
                        defaultsAddr = ptrBase;
                        break;
                    }

                    if (pages.TryGetValue(ins.MemBase, out var ldrPage))
                    {
                        var eff = (ulong)((long)ldrPage + ins.MemOffset);
                        if (_appContext.Binary.TryResolveGotEntry(eff, out var gotTarget))
                        {
                            resolvedPtrs[ins.Op0Reg] = gotTarget;
                        }
                        else if (ins.Op0Reg == Arm64Register.X0)
                        {
                            defaultsAddr = eff;
                            break;
                        }
                    }
                }
                else if (ins.Mnemonic == Arm64Mnemonic.RET)
                {
                    break;
                }
            }

            if (defaultsAddr == 0)
                return;

            Il2CppDefaultsAddress = defaultsAddr;

            // Auto-calibrate `string_class` offset from exported `il2cpp_string_new_utf16` -> `BL String::NewLen`
            var utf16Export = _appContext.Binary.GetVirtualAddressOfExportedFunctionByName("il2cpp_string_new_utf16");
            if (utf16Export == 0)
                return;

            var utf16Body = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, utf16Export, false);
            if (utf16Body.Count > 0 && utf16Body[0].Mnemonic == Arm64Mnemonic.B
                && utf16Body[0].MnemonicConditionCode is Arm64ConditionCode.NONE or Arm64ConditionCode.AL)
            {
                utf16Body = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, utf16Body[0].BranchTarget, false);
            }

            var newLenTarget = utf16Body.FirstOrDefault(i => i.Mnemonic == Arm64Mnemonic.BL).BranchTarget;
            if (newLenTarget == 0)
                return;

            var newLenBody = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, newLenTarget, false);
            var nPages = new Dictionary<Arm64Register, ulong>();
            var nPtrs = new Dictionary<Arm64Register, ulong>();
            var ptrSize = _appContext.Binary.PointerSizeBytes;

            for (var i = 0; i < newLenBody.Count && i < 32; i++)
            {
                var ins = newLenBody[i];
                if (ins.Mnemonic == Arm64Mnemonic.ADRP && ins.Op0Kind == Arm64OperandKind.Register && ins.Op1Kind == Arm64OperandKind.Immediate)
                {
                    nPages[ins.Op0Reg] = (ulong)((long)(ins.Address & ~0xFFFUL) + ins.Op1Imm);
                }
                else if (ins.Mnemonic == Arm64Mnemonic.ADD && ins.Op0Kind == Arm64OperandKind.Register
                         && ins.Op1Kind == Arm64OperandKind.Register && ins.Op2Kind == Arm64OperandKind.Immediate
                         && nPages.TryGetValue(ins.Op1Reg, out var addPage))
                {
                    nPtrs[ins.Op0Reg] = addPage + (ulong)ins.Op2Imm;
                }
                else if (ins.Mnemonic == Arm64Mnemonic.LDR && ins.Op0Kind == Arm64OperandKind.Register
                         && ins.Op1Kind == Arm64OperandKind.Memory)
                {
                    if (nPtrs.TryGetValue(ins.MemBase, out var pBase) && pBase == defaultsAddr
                        && (ins.MemOffset == 17 * ptrSize || ins.MemOffset == 18 * ptrSize))
                    {
                        Il2CppDefaultsStringClassOffset = (int)ins.MemOffset;
                        break;
                    }

                    if (nPages.TryGetValue(ins.MemBase, out var ldrPage))
                    {
                        var eff = (ulong)((long)ldrPage + ins.MemOffset);
                        if (_appContext.Binary.TryResolveGotEntry(eff, out var gotTarget))
                        {
                            nPtrs[ins.Op0Reg] = gotTarget;
                        }
                        else if (eff > defaultsAddr)
                        {
                            var diff = eff - defaultsAddr;
                            if (diff == (ulong)(17 * ptrSize) || diff == (ulong)(18 * ptrSize))
                            {
                                Il2CppDefaultsStringClassOffset = (int)diff;
                                break;
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Non-fatal: leave Il2CppDefaultsAddress unset if binary lacks exports or non-standard layout.
        }
    }
}
