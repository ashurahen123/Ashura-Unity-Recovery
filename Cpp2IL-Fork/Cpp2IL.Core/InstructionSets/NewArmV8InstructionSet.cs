using System;
using System.Collections.Generic;
using System.Linq;
using Disarm;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.Il2CppApiFunctions;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;
using Disarm.InternalDisassembly;
using LibCpp2IL;

namespace Cpp2IL.Core.InstructionSets;

public partial class NewArmV8InstructionSet : Cpp2IlInstructionSet
{
    [ThreadStatic]
    private static Dictionary<string, ulong>? adrpOffsets;

    private static readonly Arm64CallingConventionResolver CallingConventions = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Il2CppBinary, Ashura.NativeRecovery.Arm64ExceptionMap> ExceptionMaps = new();

    private static readonly bool ShiftWidth = Environment.GetEnvironmentVariable("CPP2IL_SHIFT_WIDTH") != "0";
    private static readonly bool UnsignedShiftRight = Environment.GetEnvironmentVariable("CPP2IL_UNSIGNED_SHR") != "0";
    private static readonly bool Arm64HfaUnpack = Environment.GetEnvironmentVariable("CPP2IL_ARM64_HFA") != "0";
    private static readonly bool Arm64SimdLanes = Environment.GetEnvironmentVariable("CPP2IL_ARM64_SIMD") != "0";

    public override BaseCallingConventionResolver CallingConventionResolver => CallingConventions;

    private static int NativeBits(Arm64Instruction instruction)
        => ShiftWidth
            ? instruction.Op0Reg switch
            {
                >= Arm64Register.W0 and <= Arm64Register.W31 => 32,
                >= Arm64Register.X0 and <= Arm64Register.X31 => 64,
                _ => 0
            }
            : 0;

    /// <summary>
    /// 根据寄存器宽度判断标量浮点精度：S0..S31 为 32-bit float，D0..D31 为 64-bit double，否则 0。
    /// </summary>
    private static byte RegisterFloatBits(Arm64Register reg) => reg switch
    {
        >= Arm64Register.S0 and <= Arm64Register.S31 => 32,
        >= Arm64Register.D0 and <= Arm64Register.D31 => 64,
        _ => 0
    };

    private static int ArrangementFloatLanes(Arm64ArrangementSpecifier arr) => arr switch
    {
        Arm64ArrangementSpecifier.TwoS => 2,
        Arm64ArrangementSpecifier.FourS => 4,
        _ => 0
    };

    private static Register LaneReg(Arm64Register reg, int lane)
    {
        var baseName = NormalizeRegister(reg);
        return lane == 0 ? new Register(null, baseName) : new Register(null, $"{baseName}.S{lane}");
    }

    private static Register LaneRegByName(string baseName, int lane)
        => lane == 0 ? new Register(null, baseName) : new Register(null, $"{baseName}.S{lane}");

    /// <summary>
    /// 预扫描方法体内参与过 NEON 2S/4S 或 .S[1..3] 浮点向量操作的向量寄存器，
    /// 仅对这些寄存器拆分对应的 D(64-bit)/Q(128-bit) 内存加载与存储，不影响普通 double 或 16B 整结构体拷贝。
    /// </summary>
    private static (HashSet<string> Simd2S, HashSet<string> Simd4S) PreScanSimdFloatRegisters(List<Arm64Instruction> insns, Il2CppBinary? binary = null)
    {
        var simd2S = new HashSet<string>(StringComparer.Ordinal);
        var simd4S = new HashSet<string>(StringComparer.Ordinal);
        if (!Arm64SimdLanes)
            return (simd2S, simd4S);

        void Mark(Arm64Register reg, Arm64ArrangementSpecifier arr, Arm64OperandKind kind, Arm64VectorElement elem)
        {
            if (kind == Arm64OperandKind.Register)
            {
                if (arr == Arm64ArrangementSpecifier.TwoS)
                    simd2S.Add(NormalizeRegister(reg));
                else if (arr == Arm64ArrangementSpecifier.FourS)
                    simd4S.Add(NormalizeRegister(reg));
            }
            else if (kind == Arm64OperandKind.VectorRegisterElement && elem.Width == Arm64VectorElementWidth.S)
            {
                if (elem.Index == 1)
                    simd2S.Add(NormalizeRegister(reg));
                else if (elem.Index is 2 or 3)
                    simd4S.Add(NormalizeRegister(reg));
            }
        }

        foreach (var insn in insns)
        {
            Mark(insn.Op0Reg, insn.Op0Arrangement, insn.Op0Kind, insn.Op0VectorElement);
            Mark(insn.Op1Reg, insn.Op1Arrangement, insn.Op1Kind, insn.Op1VectorElement);
            Mark(insn.Op2Reg, insn.Op2Arrangement, insn.Op2Kind, insn.Op2VectorElement);
            Mark(insn.Op3Reg, insn.Op3Arrangement, insn.Op3Kind, insn.Op3VectorElement);

            // EXT Vd.8B/16B, Vn, Vm, #(4/8/12) operates on 32-bit float lanes when rotating Vector2/Vector3/Vector4/Quaternion
            if (insn.Mnemonic == Arm64Mnemonic.EXT && insn.Op3Kind == Arm64OperandKind.Immediate && (insn.Op3Imm & 3) == 0)
            {
                var targetSet = insn.Op0Arrangement == Arm64ArrangementSpecifier.SixteenB ? simd4S : simd2S;
                targetSet.Add(NormalizeRegister(insn.Op0Reg));
                targetSet.Add(NormalizeRegister(insn.Op1Reg));
                targetSet.Add(NormalizeRegister(insn.Op2Reg));
            }
            else if (insn.Mnemonic == Arm64Mnemonic.UNIMPLEMENTED && binary != null && TryReadArm64Word(binary, insn.Address, out var rawWord))
            {
                PreScanRawUnimplementedSimd(rawWord, simd2S, simd4S);
            }
        }

        // Propagate 2S/4S lane membership across byte-typed NEON select/move ops (BSL/BIT/BIF/MOV .8B/.16B)
        var changed = true;
        for (var iter = 0; iter < 4 && changed; iter++)
        {
            changed = false;
            foreach (var insn in insns)
            {
                if (insn.Mnemonic is not (Arm64Mnemonic.BSL or Arm64Mnemonic.BIT or Arm64Mnemonic.BIF or Arm64Mnemonic.MOV))
                    continue;
                if (insn.Op0Kind != Arm64OperandKind.Register || insn.Op1Kind != Arm64OperandKind.Register)
                    continue;

                var is16B = insn.Op0Arrangement == Arm64ArrangementSpecifier.SixteenB;
                var is8B = insn.Op0Arrangement == Arm64ArrangementSpecifier.EightB;
                if (!is16B && !is8B)
                    continue;

                var set = is16B ? simd4S : simd2S;
                var r0 = NormalizeRegister(insn.Op0Reg);
                var r1 = NormalizeRegister(insn.Op1Reg);
                var r2 = insn.Op2Kind == Arm64OperandKind.Register ? NormalizeRegister(insn.Op2Reg) : null;

                if (set.Contains(r0) || set.Contains(r1) || (r2 != null && set.Contains(r2)))
                {
                    changed |= set.Add(r0);
                    changed |= set.Add(r1);
                    if (r2 != null)
                        changed |= set.Add(r2);
                }
            }
        }

        // 若某寄存器被用于 4S，则必然同时包含低 2 个 lane
        simd2S.UnionWith(simd4S);
        return (simd2S, simd4S);
    }

    internal static double ExpandFloatImmediate(byte immediate)
    {
        int exponent = ((immediate >> 4) & 3) + ((immediate & 64) != 0 ? -3 : 1);
        return ((immediate & 128) == 0 ? 1 : -1) * (1 + (immediate & 15) / 16.0) * Math.Pow(2, exponent);
    }

    private static bool TryReadArm64Word(Il2CppBinary binary, ulong va, out uint word)
    {
        word = 0;
        if (!binary.TryMapVirtualAddressToRaw(va, out var raw) || raw < 0)
            return false;
        var bytes = binary.GetRawBinaryContent();
        if (raw + 4 > bytes.Length)
            return false;
        var off = (int)raw;
        word = (uint)(bytes[off] | (bytes[off + 1] << 8) | (bytes[off + 2] << 16) | (bytes[off + 3] << 24));
        return true;
    }

    private static void PreScanRawUnimplementedSimd(uint word, HashSet<string> simd2S, HashSet<string> simd4S)
    {
        var q = (word >> 30) & 1;
        var rd = "V" + (word & 31);
        var rn = "V" + ((word >> 5) & 31);
        var set = q == 1 ? simd4S : simd2S;

        // REV64 2S/4S, FNEG 2S/4S, FABS 2S/4S, FCM* #0.0 2S/4S, SCVTF/UCVTF/FCVTZS/FCVTZU 2S/4S
        if ((word & 0xBFFF_FC00) == 0x0EA0_0800 // REV64 2S/4S
            || (word & 0xBFFF_FC00) == 0x2EA0_F800 // FNEG 2S/4S
            || (word & 0xBFFF_FC00) == 0x0EA0_F800 // FABS 2S/4S
            || (word & 0x9FFF_CC00) == 0x0EA0_C800 // FCM* #0.0 2S/4S
            || (word & 0x9FFF_FC00) == 0x0E21_D800 // SCVTF/UCVTF 2S/4S
            || (word & 0x9FFF_FC00) == 0x0EA1_B800) // FCVTZS/FCVTZU 2S/4S
        {
            set.Add(rd);
            set.Add(rn);
            return;
        }

        // LD1R {Vt.2S/4S}, [Xn]
        if ((word & 0xBFFF_FC00) == 0x0D40_C800)
        {
            set.Add(rd);
            return;
        }

        // LD1 {Vt.S}[lane], [Xn]
        if ((word & 0xBFFF_EC00) == 0x0D40_8000)
        {
            var sBit = (word >> 12) & 1;
            var lane = (int)((q << 1) | sBit);
            if (lane == 1)
                simd2S.Add(rd);
            else if (lane is 2 or 3)
                simd4S.Add(rd);
        }
    }

    private static Immediate Imm(long value) => new(value);
    private static Immediate Imm(ulong value) => new(unchecked((long)value));

    private static string NormalizeRegister(Arm64Register reg) => reg switch
    {
        >= Arm64Register.W0 and <= Arm64Register.W31 => "X" + (reg - Arm64Register.W0),
        >= Arm64Register.X0 and <= Arm64Register.X31 => "X" + (reg - Arm64Register.X0),
        >= Arm64Register.V0 and <= Arm64Register.V31 => "V" + (reg - Arm64Register.V0),
        >= Arm64Register.D0 and <= Arm64Register.D31 => "V" + (reg - Arm64Register.D0),
        >= Arm64Register.S0 and <= Arm64Register.S31 => "V" + (reg - Arm64Register.S0),
        >= Arm64Register.H0 and <= Arm64Register.H31 => "V" + (reg - Arm64Register.H0),
        >= Arm64Register.B0 and <= Arm64Register.B31 => "V" + (reg - Arm64Register.B0),
        _ => reg.ToString()
    };

    private static Register Reg(Arm64Register reg) => new(null, NormalizeRegister(reg));

    // integer register 31 is SP or ZR depending on context, callers must decide which
    private static bool IsReg31(Arm64Register reg) => reg is Arm64Register.X31 or Arm64Register.W31;

    public override BinarySlice GetRawBytesForMethod(MethodAnalysisContext context, bool isAttributeGenerator)
    {
        var binary = context.AppContext.Binary;

        if (context is not ConcreteGenericMethodAnalysisContext)
        {
            //Managed method or attr gen => grab raw byte range between a and b
            var startOfNextFunction = MiscUtils.GetAddressOfNextFunctionStart(context.UnderlyingPointer, binary);
            var count = (int)(startOfNextFunction - context.UnderlyingPointer);

            if (startOfNextFunction > 0)
            {
                var startRaw = (int)binary.MapVirtualAddressToRaw(context.UnderlyingPointer);
                if (startRaw > 0 && startRaw + count <= binary.RawLength)
                    return new BinarySlice(binary, startRaw, count);
            }
        }

        var result = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(binary, context.UnderlyingPointer);
        var lastInsn = result.LastValid();

        var start = (int)binary.MapVirtualAddressToRaw(context.UnderlyingPointer);
        // Map the last instruction (always within segment) and add 4 (ARM64 instruction size).
        // This avoids mapping endVa which may land exactly at a segment boundary gap.
        var end = (int)binary.MapVirtualAddressToRaw(lastInsn.Address) + 4;

        //Sanity check
        if (start < 0 || end < 0 || start >= binary.RawLength || end >= binary.RawLength)
            throw new Exception($"Failed to map virtual address 0x{context.UnderlyingPointer:X} to raw address for method {context!.DeclaringType?.FullName}/{context.Name} - start: 0x{start:X}, end: 0x{end:X} are out of bounds for length {binary.RawLength}.");

        return new BinarySlice(binary, start, end - start);
    }

    public override List<IOperand> GetParameterOperandsFromMethod(MethodAnalysisContext context)
    {
        if (!Arm64HfaUnpack)
            return CallingConventions.ResolveForManaged(context).ToList();

        var detailed = CallingConventions.ResolveForManagedDetailed(context);
        var result = new List<IOperand>(detailed.Length);
        foreach (var slot in detailed)
        {
            if (slot.HfaType != null && slot.HfaFloatRegStart >= 0 && slot.HfaRegCount is >= 2 and <= 4)
                result.Add(new Register(null, $"HFA_PARAM_{slot.ParameterIndex}"));
            else
                result.Add(slot.Operand);
        }
        return result;
    }

    public override (IReadOnlyList<ulong> DataReferences, IReadOnlyList<ulong> CallTargets) InspectPotentialThrowHelper(ApplicationAnalysisContext context, ulong address)
    {
        var (data, calls, _) = InspectThrowHelperDetailed(context, address);
        return (data, calls);
    }

    public override (IReadOnlyList<ulong> DataReferences, IReadOnlyList<ulong> CallTargets, IReadOnlyList<ulong> UnconditionalEntryCalls) InspectThrowHelperDetailed(ApplicationAnalysisContext context, ulong address)
    {
        //Deliberately not calling NewArm64Utils here, it's too slow
        const int maxInstructions = 48;

        var binary = context.Binary;
        if (!binary.TryMapVirtualAddressToRaw(address, out var rawStartLong) || rawStartLong <= 0)
            return ([], [], []);

        var rawStart = (int)rawStartLong;
        var content = binary.GetRawBinaryContent();
        var window = System.Math.Min(maxInstructions * 4, content.Length - rawStart);
        if (window < 4)
            return ([], [], []);

        List<Arm64Instruction> body;
        try
        {
            body = Disassembler.Disassemble(content.Slice(rawStart, window), address, new Disassembler.Options(true, true, false)).ToList();
        }
        catch
        {
            return ([], [], []);
        }

        var dataReferences = new List<ulong>();
        var callTargets = new List<ulong>();
        var unconditionalEntryCalls = new List<ulong>();
        var pages = new Dictionary<Arm64Register, ulong>();
        var windowEnd = address + (ulong)window;
        var maxForwardTarget = address;
        var prevWasBl = false;
        var seenBranchOrRet = false;

        for (var idx = 0; idx < body.Count; idx++)
        {
            var insn = body[idx];

            // 永不返回的异常抛出处（如 `STR X30, [SP-0x10]!; BL raise_nre`）没有 RET，
            // 紧随其后即为下一个函数的栈帧序言；遇到此边界立刻停止，杜绝跨函数误读后续异常名或指令。
            if (idx > 0 && prevWasBl && insn.Address > maxForwardTarget && IsPrologueStackAlloc(insn))
                break;

            switch (insn.Mnemonic)
            {
                case Arm64Mnemonic.ADRP:
                    pages[insn.Op0Reg] = (ulong)((long)(insn.Address & ~0xFFFUL) + insn.Op1Imm);
                    break;
                case Arm64Mnemonic.ADD when insn.Op2Kind == Arm64OperandKind.Immediate && pages.TryGetValue(insn.Op1Reg, out var page):
                {
                    var targetVa = page + (ulong)insn.Op2Imm;
                    dataReferences.Add(targetVa);
                    pages[insn.Op0Reg] = targetVa;
                    break;
                }
                case Arm64Mnemonic.LDR when insn.Op1Kind == Arm64OperandKind.Memory && insn.MemIndexMode == Arm64MemoryIndexMode.Offset && pages.TryGetValue(insn.MemBase, out var ldrPage):
                {
                    var loadVa = (ulong)((long)ldrPage + insn.MemOffset);
                    if (binary.TryResolveGotEntry(loadVa, out var gotTarget))
                    {
                        dataReferences.Add(gotTarget);
                        pages[insn.Op0Reg] = gotTarget;
                    }
                    else
                    {
                        dataReferences.Add(loadVa);
                    }
                    break;
                }
                case Arm64Mnemonic.ADR:
                    dataReferences.Add((ulong)((long)insn.Address + insn.Op1Imm));
                    break;
                case Arm64Mnemonic.BL:
                    callTargets.Add(insn.BranchTarget);
                    if (!seenBranchOrRet)
                        unconditionalEntryCalls.Add(insn.BranchTarget);
                    break;
                case Arm64Mnemonic.B when insn.MnemonicConditionCode is Arm64ConditionCode.NONE or Arm64ConditionCode.AL:
                    if (insn.BranchTarget < address || insn.BranchTarget >= windowEnd)
                    {
                        callTargets.Add(insn.BranchTarget);
                        if (!seenBranchOrRet)
                            unconditionalEntryCalls.Add(insn.BranchTarget);
                    }
                    break;
                case Arm64Mnemonic.B:
                    seenBranchOrRet = true;
                    RecordCondTarget(insn.BranchTarget);
                    break;
                case Arm64Mnemonic.BC:
                    seenBranchOrRet = true;
                    RecordCondTarget(insn.Op0PcRelImm);
                    break;
                case Arm64Mnemonic.CBZ:
                case Arm64Mnemonic.CBNZ:
                    seenBranchOrRet = true;
                    RecordCondTarget((ulong)((long)insn.Address + insn.Op1Imm));
                    break;
                case Arm64Mnemonic.TBZ:
                case Arm64Mnemonic.TBNZ:
                    seenBranchOrRet = true;
                    RecordCondTarget((ulong)((long)insn.Address + insn.Op2Imm));
                    break;
            }

            if (insn.Mnemonic is not (Arm64Mnemonic.ADRP or Arm64Mnemonic.ADD or Arm64Mnemonic.LDR) && insn.Op0Kind == Arm64OperandKind.Register)
                pages.Remove(insn.Op0Reg);

            prevWasBl = insn.Mnemonic == Arm64Mnemonic.BL;

            if (insn.Mnemonic is Arm64Mnemonic.RET or Arm64Mnemonic.RETAA or Arm64Mnemonic.RETAB or Arm64Mnemonic.BR or Arm64Mnemonic.INVALID)
            {
                seenBranchOrRet = true;
                break;
            }

            if (insn.Mnemonic == Arm64Mnemonic.B && insn.MnemonicConditionCode is Arm64ConditionCode.NONE or Arm64ConditionCode.AL)
                break;
        }

        return (dataReferences, callTargets, unconditionalEntryCalls);

        void RecordCondTarget(ulong target)
        {
            if (target >= address && target < windowEnd && target > maxForwardTarget)
                maxForwardTarget = target;
        }
    }

    private static bool IsPrologueStackAlloc(Arm64Instruction insn)
    {
        if (insn.Mnemonic is Arm64Mnemonic.STR or Arm64Mnemonic.STP
            && insn.MemIndexMode == Arm64MemoryIndexMode.PreIndex
            && IsReg31(insn.MemBase)
            && insn.MemOffset < 0)
            return true;

        if (insn.Mnemonic == Arm64Mnemonic.SUB
            && IsReg31(insn.Op0Reg)
            && IsReg31(insn.Op1Reg)
            && insn.Op2Kind == Arm64OperandKind.Immediate
            && insn.Op2Imm > 0)
            return true;

        return false;
    }

    public override ulong GetThunkTarget(ApplicationAnalysisContext context, ulong thunkAddress)
    {
        var binary = context.Binary;

        if (!binary.TryMapVirtualAddressToRaw(thunkAddress, out var rawAddress) || rawAddress <= 0)
            return 0;

        var raw = binary.GetRawBinaryContent();
        var length = (int)Math.Min(16, raw.Length - rawAddress);
        if (length < 4)
            return 0;

        try
        {
            var body = Disassembler.Disassemble(raw.Slice((int)rawAddress, length), thunkAddress, new Disassembler.Options(true, true, false)).ToList();
            foreach (var instruction in body)
            {
                if (instruction.Mnemonic == Arm64Mnemonic.B && instruction.MnemonicConditionCode is Arm64ConditionCode.NONE or Arm64ConditionCode.AL)
                    return instruction.BranchTarget;

                // Any other branch, call, return, or invalid instruction disqualifies a simple thunk
                if (instruction.Mnemonic is Arm64Mnemonic.BL or Arm64Mnemonic.BR or Arm64Mnemonic.BLR
                    or Arm64Mnemonic.RET or Arm64Mnemonic.RETAA or Arm64Mnemonic.RETAB
                    or Arm64Mnemonic.CBZ or Arm64Mnemonic.CBNZ or Arm64Mnemonic.TBZ or Arm64Mnemonic.TBNZ
                    or Arm64Mnemonic.B or Arm64Mnemonic.BC or Arm64Mnemonic.INVALID)
                    return 0;
            }
        }
        catch
        {
            return 0;
        }

        return 0;
    }

    public override ulong GetInternalCallTarget(MethodAnalysisContext method)
    {
        var start = GetPointerForMethod(method);
        var length = method.RawBytes.Length;

        if (start == 0 || length < 4)
            return 0;

        List<Arm64Instruction> body;
        try
        {
            body = Disassembler.Disassemble(method.RawBytes.AsSpan(), start, new Disassembler.Options(true, true, false)).ToList();
        }
        catch
        {
            return 0;
        }

        var target = 0ul;

        foreach (var instruction in body)
        {
            if (instruction.Mnemonic != Arm64Mnemonic.B || instruction.MnemonicConditionCode is not (Arm64ConditionCode.NONE or Arm64ConditionCode.AL))
                continue;

            var branch = instruction.BranchTarget;

            if (branch >= start && branch < start + (ulong)length)
                continue; // ordinary control flow within the stub

            if (target != 0 && target != branch)
                return 0;

            target = branch;
        }

        return target;
    }

    public override List<Instruction> GetIsilFromMethod(MethodAnalysisContext context)
    {
        var binary = context.AppContext.Binary;
        var insns = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(binary, context.UnderlyingPointer);
        try
        {
            if (binary is LibCpp2IL.Elf.ElfFile elf)
            {
                var unwind = ExceptionMaps.GetValue(elf, b => new Ashura.NativeRecovery.Arm64ExceptionMap(((LibCpp2IL.Elf.ElfFile)b).RawMemory));
                context.NativeExceptionSites = unwind.Read(context.UnderlyingPointer);
            }
        }
        catch (Exception ex) when (ex is NotSupportedException or System.IO.InvalidDataException or OverflowException)
        {
            context.AddWarning("Cannot decode native exception table: " + ex.Message);
        }

        if (adrpOffsets == null) // initializers for ThreadStatic fields only run on the first thread
            adrpOffsets = new();
        else
            adrpOffsets.Clear();

        var branchTargets = new HashSet<ulong>();
        foreach (var instruction in insns)
        {
            switch (instruction.Mnemonic)
            {
                case Arm64Mnemonic.B:
                    branchTargets.Add(instruction.BranchTarget);
                    break;
                case Arm64Mnemonic.BC:
                    branchTargets.Add(instruction.Op0PcRelImm);
                    break;
                case Arm64Mnemonic.CBZ:
                case Arm64Mnemonic.CBNZ:
                    branchTargets.Add((ulong)((long)instruction.Address + instruction.Op1Imm));
                    break;
                case Arm64Mnemonic.TBZ:
                case Arm64Mnemonic.TBNZ:
                    branchTargets.Add((ulong)((long)instruction.Address + instruction.Op2Imm));
                    break;
            }
        }

        var switchTables = PreScanSwitchTables(insns, context, out var switchLoadAddresses);
        foreach (var sw in switchTables.Values)
        {
            foreach (var target in sw.Targets)
                branchTargets.Add(target);
            if (sw.DefaultTarget != 0)
                branchTargets.Add(sw.DefaultTarget);
        }

        var instructions = new List<Instruction>();
        var addresses = new List<ulong>();
        var (simd2SRegs, simd4SRegs) = PreScanSimdFloatRegisters(insns, context.AppContext.Binary);
        var sub8ByteStackOffsets = PreScanSub8ByteStackStores(insns);
        var hfaCounter = new int[1];

        // 对方法自身以 AAPCS64 HFA 寄存器（V_start..V_{start+n-1}）传入的参数，在入口虚拟序言中拆包为各标量分量。
        // 地址填 0UL 以确保任何跳回方法首地址的循环绝不会重复执行入口拆包。
        if (Arm64HfaUnpack && insns.Count > 0)
        {
            var entrySlots = CallingConventions.ResolveForManagedDetailed(context);
            foreach (var slot in entrySlots)
            {
                if (slot.HfaType == null || slot.HfaFloatRegStart < 0 || slot.HfaRegCount is < 2 or > 4)
                    continue;

                var paramReg = new Register(null, $"HFA_PARAM_{slot.ParameterIndex}");
                for (var k = 0; k < slot.HfaRegCount; k++)
                {
                    addresses.Add(0UL);
                    var unpack = new Instruction(instructions.Count, OpCode.Move,
                        new Register(null, "V" + (slot.HfaFloatRegStart + k)), paramReg)
                    {
                        HfaSourceFieldIndex = (sbyte)k,
                        NativeFloatBits = slot.HfaElemBits
                    };
                    instructions.Add(unpack);
                }
            }
        }

        var managedCatch = FindManagedCatch(context, insns);
        var vectorCompareMaskRegs = new HashSet<string>(StringComparer.Ordinal);
        Arm64Register duplicate64 = Arm64Register.INVALID;
        foreach (var instruction in insns)
        {
            if (branchTargets.Contains(instruction.Address))
            {
                adrpOffsets.Clear();
                vectorCompareMaskRegs.Clear();
                duplicate64 = Arm64Register.INVALID;
            }
            if (managedCatch is { } region && instruction.Address == region.Start)
            {
                addresses.Add(instruction.Address);
                instructions.Add(new Instruction(instructions.Count, OpCode.ConditionalJump,
                    new Immediate((long)region.Handler), new Register(null, "NATIVE_EXCEPTION")) { NativeCatchDispatch = true });
            }
            int firstNative = instructions.Count;
            bool storeDuplicate = instruction.Mnemonic == Arm64Mnemonic.STR && instruction.Op0Reg == duplicate64
                && duplicate64 != Arm64Register.INVALID;
            ConvertInstructionStatement(instruction, instructions, addresses, context, switchTables, switchLoadAddresses, simd2SRegs, simd4SRegs, sub8ByteStackOffsets, hfaCounter, vectorCompareMaskRegs, storeDuplicate);
            if (managedCatch is { } guarded && guarded.Protects(instruction.Address))
                for (int j = firstNative; j < instructions.Count; j++) instructions[j].NativeCatchProtected = true;
            if (instruction.Mnemonic == Arm64Mnemonic.DUP && instruction.Op0Arrangement == Arm64ArrangementSpecifier.TwoD
                && instruction.Op1Kind == Arm64OperandKind.Register && instruction.Op1Reg is >= Arm64Register.X0 and <= Arm64Register.X30)
                duplicate64 = instruction.Op0Reg;
            else if (!(instruction.Mnemonic == Arm64Mnemonic.MOV && instruction.Op0Reg is >= Arm64Register.X0 and <= Arm64Register.X30))
                duplicate64 = Arm64Register.INVALID;
        }

        // Add return if the function doesn't end with a terminator already
        if (instructions.Count > 0 && instructions[^1].OpCode is not (OpCode.Return or OpCode.Throw or OpCode.Interrupt))
        {
            var index = instructions[^1].Index + 1;

            if (context.IsVoid)
            {
                instructions.Add(new Instruction(index, OpCode.Return));
            }
            else if (Arm64HfaUnpack
                     && Arm64CallingConventionResolver.GetHfaElementInfo(context.ReturnType, out var retElemName) is >= 2 and <= 4 and var retCount
                     && Arm64CallingConventionResolver.GetHfaFieldPaths(context.ReturnType) != null)
            {
                var outReg = new Register(null, $"HFA_OUT_{hfaCounter[0]++}");
                var packOps = new List<IOperand>(1 + retCount) { outReg };
                for (var k = 0; k < retCount; k++)
                    packOps.Add(new Register(null, "V" + k));
                var pack = new Instruction(index, OpCode.Pack, packOps)
                {
                    NativeFloatBits = retElemName == "System.Double" ? (byte)64 : (byte)32
                };
                instructions.Add(pack);
                instructions.Add(new Instruction(index + 1, OpCode.Return, outReg));
            }
            else
            {
                instructions.Add(new Instruction(index, OpCode.Return, CallingConventions.ReturnRegister(context)));
            }
        }

        // fix branches
        for (var i = 0; i < instructions.Count; i++)
        {
            var instruction = instructions[i];

            if (instruction.OpCode != OpCode.Jump && instruction.OpCode != OpCode.ConditionalJump)
                continue;

            // Direct Instruction targets emitted by multi-lane internal selects are already resolved.
            if (instruction.Operands[0] is Instruction)
                continue;

            var targetAddress = ((Immediate)instruction.Operands[0]).UnsignedValue;
            var targetIndex = addresses.FindIndex(addr => addr == targetAddress);

            if (targetIndex == -1)
            {
                instruction.OpCode = OpCode.Invalid;
                instruction.SetOperands(new StringLiteral($"Jump target not found in method: 0x{targetAddress:X4}"));
                continue;
            }

            var targetInstruction = instructions[targetIndex];

            instruction.SetOperand(0, targetInstruction);
        }

        adrpOffsets.Clear();
        return instructions;
    }

    private readonly record struct Arm64SwitchTable(string IndexReg, ulong[] Targets, ulong DefaultTarget);

    private static Dictionary<ulong, Arm64SwitchTable> PreScanSwitchTables(
        List<Arm64Instruction> insns,
        MethodAnalysisContext context,
        out HashSet<ulong> switchLoadAddresses)
    {
        var result = new Dictionary<ulong, Arm64SwitchTable>();
        switchLoadAddresses = [];
        if (insns.Count < 4 || context.UnderlyingPointer == 0 || context.RawBytes.Length == 0)
            return result;

        var methodStart = context.UnderlyingPointer;
        var methodEnd = methodStart + (ulong)context.RawBytes.Length;
        var binary = context.AppContext.Binary;

        for (var brIdx = 3; brIdx < insns.Count; brIdx++)
        {
            var brInsn = insns[brIdx];
            if (brInsn.Mnemonic is not (Arm64Mnemonic.BR or Arm64Mnemonic.BRAA or Arm64Mnemonic.BRAAZ or Arm64Mnemonic.BRAB or Arm64Mnemonic.BRABZ)
                || brInsn.Op0Kind != Arm64OperandKind.Register
                || IsReg31(brInsn.Op0Reg))
                continue;

            var targetReg = NormalizeRegister(brInsn.Op0Reg);

            // 1. Find ADD targetReg, baseReg, offsetReg, LSL/EXTEND #shift
            var addIdx = -1;
            for (var k = brIdx - 1; k >= Math.Max(0, brIdx - 12); k--)
            {
                var cand = insns[k];
                if (cand.Op0Kind == Arm64OperandKind.Register && NormalizeRegister(cand.Op0Reg) == targetReg)
                {
                    if (cand.Mnemonic == Arm64Mnemonic.ADD
                        && cand.Op1Kind == Arm64OperandKind.Register
                        && cand.Op2Kind == Arm64OperandKind.Register)
                        addIdx = k;
                    break;
                }
            }
            if (addIdx < 0)
                continue;

            var addInsn = insns[addIdx];
            var baseReg = NormalizeRegister(addInsn.Op1Reg);
            var offsetReg = NormalizeRegister(addInsn.Op2Reg);
            var shift = addInsn.Op3Kind == Arm64OperandKind.Immediate ? (int)addInsn.Op3Imm : 0;

            // 2. Find table load LDRB/LDRSB/LDRH/LDRSH/LDRSW/LDR offsetReg, [tableReg, indexReg]
            var loadIdx = -1;
            for (var m = addIdx - 1; m >= Math.Max(0, brIdx - 20); m--)
            {
                var cand = insns[m];
                if (cand.Op0Kind == Arm64OperandKind.Register && NormalizeRegister(cand.Op0Reg) == offsetReg)
                {
                    if (cand.Mnemonic is Arm64Mnemonic.LDRB or Arm64Mnemonic.LDRSB or Arm64Mnemonic.LDRH or Arm64Mnemonic.LDRSH or Arm64Mnemonic.LDRSW or Arm64Mnemonic.LDR
                        && cand.MemBase != Arm64Register.INVALID
                        && cand.MemAddendReg != Arm64Register.INVALID)
                        loadIdx = m;
                    break;
                }
            }
            if (loadIdx < 0)
                continue;

            var loadInsn = insns[loadIdx];
            var tableReg = NormalizeRegister(loadInsn.MemBase);
            var indexReg = NormalizeRegister(loadInsn.MemAddendReg);

            var entrySize = loadInsn.Mnemonic switch
            {
                Arm64Mnemonic.LDRB or Arm64Mnemonic.LDRSB => 1,
                Arm64Mnemonic.LDRH or Arm64Mnemonic.LDRSH => 2,
                Arm64Mnemonic.LDRSW => 4,
                Arm64Mnemonic.LDR => loadInsn.Op0Reg is >= Arm64Register.W0 and <= Arm64Register.W30 ? 4 : 8,
                _ => 0
            };
            if (entrySize is not (1 or 2 or 4))
                continue;

            var isSigned = loadInsn.Mnemonic is Arm64Mnemonic.LDRSB or Arm64Mnemonic.LDRSH or Arm64Mnemonic.LDRSW
                || addInsn.FinalOpExtendType is Arm64ExtendType.SXTB or Arm64ExtendType.SXTH or Arm64ExtendType.SXTW;

            // 3. Resolve baseCodeAddr (at addIdx) and tableVirtAddr (at loadIdx)
            if (!TryResolveStaticRegisterAddress(insns, addIdx, baseReg, out var baseCodeAddr))
                continue;
            if (!TryResolveStaticRegisterAddress(insns, loadIdx, tableReg, out var tableVirtAddr))
                continue;
            tableVirtAddr = unchecked((ulong)((long)tableVirtAddr + loadInsn.MemOffset));

            // 4. Find bounds check (CMP/SUBS #imm + B.cond) before loadIdx
            var maxIndex = -1;
            var defaultTarget = 0UL;
            for (var c = loadIdx - 1; c >= Math.Max(0, brIdx - 32); c--)
            {
                var cand = insns[c];
                long cmpImm = -1;
                if (cand.Mnemonic == Arm64Mnemonic.CMP && cand.Op1Kind == Arm64OperandKind.Immediate)
                    cmpImm = cand.Op1Imm;
                else if (cand.Mnemonic == Arm64Mnemonic.SUBS && IsReg31(cand.Op0Reg) && cand.Op2Kind == Arm64OperandKind.Immediate)
                    cmpImm = cand.Op2Imm;

                if (cmpImm is < 1 or > 512)
                    continue;

                // Look ahead a few instructions for the conditional branch on flags
                for (var b = c + 1; b <= Math.Min(brIdx - 1, c + 6); b++)
                {
                    var bInsn = insns[b];
                    if (bInsn.Mnemonic is not (Arm64Mnemonic.B or Arm64Mnemonic.BC))
                        continue;
                    var cc = bInsn.MnemonicConditionCode;
                    if (cc is Arm64ConditionCode.NONE or Arm64ConditionCode.AL or Arm64ConditionCode.NV)
                        continue;

                    var bTarget = bInsn.Mnemonic == Arm64Mnemonic.B ? bInsn.BranchTarget : bInsn.Op0PcRelImm;
                    if (cc is Arm64ConditionCode.HI or Arm64ConditionCode.GT)
                    {
                        maxIndex = (int)cmpImm;
                        defaultTarget = bTarget;
                        break;
                    }
                    if (cc is Arm64ConditionCode.CS or Arm64ConditionCode.GE)
                    {
                        maxIndex = (int)cmpImm - 1;
                        defaultTarget = bTarget;
                        break;
                    }
                    if (cc is Arm64ConditionCode.LS or Arm64ConditionCode.LE)
                    {
                        maxIndex = (int)cmpImm;
                        break;
                    }
                    if (cc is Arm64ConditionCode.CC or Arm64ConditionCode.LT)
                    {
                        maxIndex = (int)cmpImm - 1;
                        break;
                    }
                }
                if (maxIndex >= 0)
                    break;
            }

            if (maxIndex is < 1 or > 512)
                continue;

            // 5. Read and validate all jump table entries from the binary
            if (!binary.TryMapVirtualAddressToRaw(tableVirtAddr, out var rawTableStart) || rawTableStart < 0)
                continue;
            var rawBytes = binary.GetRawBinaryContent();
            var totalTableBytes = (maxIndex + 1) * entrySize;
            if (rawTableStart + totalTableBytes > rawBytes.Length)
                continue;

            var targets = new ulong[maxIndex + 1];
            var allValid = true;
            for (var i = 0; i <= maxIndex; i++)
            {
                var pos = (int)rawTableStart + (i * entrySize);
                long entryVal = entrySize switch
                {
                    1 => isSigned ? (sbyte)rawBytes[pos] : rawBytes[pos],
                    2 => isSigned
                        ? (short)(rawBytes[pos] | (rawBytes[pos + 1] << 8))
                        : (ushort)(rawBytes[pos] | (rawBytes[pos + 1] << 8)),
                    4 => isSigned
                        ? (int)(rawBytes[pos] | (rawBytes[pos + 1] << 8) | (rawBytes[pos + 2] << 16) | (rawBytes[pos + 3] << 24))
                        : (uint)(rawBytes[pos] | (rawBytes[pos + 1] << 8) | (rawBytes[pos + 2] << 16) | (rawBytes[pos + 3] << 24)),
                    _ => 0
                };

                var targetAddr = unchecked((ulong)((long)baseCodeAddr + (entryVal << shift)));
                if (targetAddr < methodStart || targetAddr >= methodEnd || (targetAddr & 3UL) != 0)
                {
                    allValid = false;
                    break;
                }
                targets[i] = targetAddr;
            }

            if (!allValid)
                continue;

            result[brInsn.Address] = new Arm64SwitchTable(indexReg, targets, defaultTarget >= methodStart && defaultTarget < methodEnd ? defaultTarget : 0UL);
            switchLoadAddresses.Add(loadInsn.Address);
        }

        return result;
    }

    private static bool TryResolveStaticRegisterAddress(List<Arm64Instruction> insns, int beforeIdx, string regName, out ulong address)
    {
        long accumulatedAddend = 0;
        var currentReg = regName;
        for (var i = beforeIdx - 1; i >= Math.Max(0, beforeIdx - 40); i--)
        {
            var insn = insns[i];
            if (insn.Op0Kind != Arm64OperandKind.Register || IsReg31(insn.Op0Reg) || NormalizeRegister(insn.Op0Reg) != currentReg)
                continue;

            if (insn.Mnemonic == Arm64Mnemonic.ADR)
            {
                var baseVal = insn.Op1Kind == Arm64OperandKind.ImmediatePcRelative
                    ? (long)insn.Address + insn.Op1Imm
                    : insn.Op1Imm;
                address = unchecked((ulong)(baseVal + accumulatedAddend));
                return true;
            }

            if (insn.Mnemonic == Arm64Mnemonic.ADRP)
            {
                var pageVal = (long)(insn.Address & ~0xFFFUL) + insn.Op1Imm;
                address = unchecked((ulong)(pageVal + accumulatedAddend));
                return true;
            }

            if (insn.Mnemonic == Arm64Mnemonic.ADD
                && insn.Op1Kind == Arm64OperandKind.Register && !IsReg31(insn.Op1Reg)
                && insn.Op2Kind == Arm64OperandKind.Immediate)
            {
                var shift = insn.Op3Kind == Arm64OperandKind.Immediate && insn.FinalOpShiftType == Arm64ShiftType.LSL
                    ? (int)insn.Op3Imm
                    : 0;
                accumulatedAddend += insn.Op2Imm << shift;
                currentReg = NormalizeRegister(insn.Op1Reg);
                continue;
            }

            if (insn.Mnemonic == Arm64Mnemonic.MOV
                && insn.Op1Kind == Arm64OperandKind.Register && !IsReg31(insn.Op1Reg))
            {
                currentReg = NormalizeRegister(insn.Op1Reg);
                continue;
            }

            // Another instruction overwrote currentReg with a non-constant
            break;
        }

        address = 0;
        return false;
    }

    private static HashSet<int> PreScanSub8ByteStackStores(List<Arm64Instruction> insns)
    {
        var offsets = new HashSet<int>();
        foreach (var insn in insns)
        {
            if (insn.MemIndexMode != Arm64MemoryIndexMode.Offset || !IsReg31(insn.MemBase))
                continue;

            if (insn.Mnemonic is Arm64Mnemonic.STR or Arm64Mnemonic.STUR)
            {
                if ((insn.MemOffset & 7) == 4 && insn.MemOffset >= 0 && insn.MemOffset <= 0x200)
                    offsets.Add((int)insn.MemOffset);
            }
            else if (insn.Mnemonic is Arm64Mnemonic.STP or Arm64Mnemonic.STNP
                     && insn.Op0Reg is >= Arm64Register.S0 and <= Arm64Register.S31 or >= Arm64Register.W0 and <= Arm64Register.W31)
            {
                var second = insn.MemOffset + 4;
                if ((second & 7) == 4 && second >= 0 && second <= 0x200)
                    offsets.Add((int)second);
            }
        }
        return offsets;
    }

    private void ConvertInstructionStatement(
        Arm64Instruction instruction,
        List<Instruction> instructions,
        List<ulong> addresses,
        MethodAnalysisContext context,
        Dictionary<ulong, Arm64SwitchTable> switchTables,
        HashSet<ulong> switchLoadAddresses,
        HashSet<string> simd2SRegs,
        HashSet<string> simd4SRegs,
        HashSet<int> sub8ByteStackOffsets,
        int[] hfaCounter,
        HashSet<string> vectorCompareMaskRegs, bool storeDuplicate)
    {
        var address = instruction.Address;

        if (switchLoadAddresses.Contains(address))
        {
            addresses.Add(address);
            instructions.Add(new Instruction(instructions.Count, OpCode.Nop));
            return;
        }

        Instruction Add(ulong address, OpCode opCode, params List<IOperand> operands)
        {
            addresses.Add(address);
            var newInstruction = new Instruction(instructions.Count, opCode, operands);
            instructions.Add(newInstruction);
            return newInstruction;
        }

        void TrackPossibleFloatReturn(Instruction call)
        {
            var copies = new Instruction[4];
            for (var component = 0; component < copies.Length; component++)
            {
                var register = new Register(null, "V" + component);
                copies[component] = Add(address, OpCode.Move, register, register);
            }
            call.Arm64FloatReturnCopies = copies;
        }

        void AddCallAt(ulong target)
        {
            // An il2cpp API helper (box, array allocation, unbox, the cast helper, ...) frequently
            // resolves through MethodsByAddress to a managed method that happens to live at that
            // address, and the call is then lifted with THAT method's argument layout - which drops
            // the arguments the helper actually takes, leaving the later key-function rewrites
            // nothing to work with. Key functions are rewritten from their raw register arguments,
            // so lift them as unmanaged calls and keep every argument register.
            var pltSym = context.AppContext.Binary.GetPltSymbolName(target);
            var isKnownPlt = pltSym != null && (TryGetPltMathArity(pltSym, out _) || pltSym is "memcpy" or "memset" or "memmove" or "sincosf" or "sincos" or "modf" or "modff" or "__stack_chk_fail" or "__cxa_end_catch" or "_Unwind_Resume" or "__cxa_begin_catch" or "_ZSt9terminatev");

            if (!context.AppContext.GetOrCreateKeyFunctionAddresses().IsKeyFunctionAddress(target)
                && !isKnownPlt
                && context.AppContext.MethodsByAddress.TryGetValue(target, out var possibleMethods) && possibleMethods.Count > 0)
            {
                if (possibleMethods.Count == 1
                    && !(possibleMethods[0] is ConcreteGenericMethodAnalysisContext singleGeneric
                         && !singleGeneric.IsVoid
                         && context.AppContext.MetadataVersion >= 29))
                {
                    var ctx = possibleMethods[0];
                    if (Arm64HfaUnpack)
                    {
                        // 1) 为按 AAPCS64 HFA 寄存器或栈溢出传递的实参生成 SSA 安全的 Pack 指令
                        var detailedSlots = CallingConventions.ResolveForManagedDetailed(ctx);
                        var argOperands = new List<IOperand>(detailedSlots.Length);
                        foreach (var slot in detailedSlots)
                        {
                            if (slot.HfaType != null && slot.HfaFloatRegStart >= 0 && slot.HfaRegCount is >= 2 and <= 4)
                            {
                                var argReg = new Register(null, $"HFA_ARG_{hfaCounter[0]++}");
                                var packOps = new List<IOperand>(1 + slot.HfaRegCount) { argReg };
                                for (var k = 0; k < slot.HfaRegCount; k++)
                                    packOps.Add(new Register(null, "V" + (slot.HfaFloatRegStart + k)));
                                Add(address, OpCode.Pack, packOps).NativeFloatBits = slot.HfaElemBits;
                                argOperands.Add(argReg);
                            }
                            else if (slot.HfaType != null && slot.HfaFloatRegStart < 0 && slot.Operand is StackOffset baseStack && slot.HfaRegCount is >= 2 and <= 4)
                            {
                                var argReg = new Register(null, $"HFA_ARG_{hfaCounter[0]++}");
                                var packOps = new List<IOperand>(1 + slot.HfaRegCount) { argReg };
                                if (slot.HfaElemBits == 64)
                                {
                                    for (var k = 0; k < slot.HfaRegCount; k++)
                                        packOps.Add(new StackOffset(baseStack.Offset + k * 8));
                                }
                                else
                                {
                                    // 判断调用方是按 4B 单浮点写入 [SP+off+4]/[SP+off+12]，还是 Clang 常见的 64-bit 打包写 [SP+off]/[SP+off+8]
                                    var useFourByteSlots = sub8ByteStackOffsets.Contains(baseStack.Offset + 4)
                                                           || (slot.HfaRegCount == 4 && sub8ByteStackOffsets.Contains(baseStack.Offset + 12));
                                    if (useFourByteSlots)
                                    {
                                        for (var k = 0; k < slot.HfaRegCount; k++)
                                            packOps.Add(new StackOffset(baseStack.Offset + k * 4));
                                    }
                                    else
                                    {
                                        var slot64Count = (slot.HfaRegCount + 1) / 2;
                                        for (var s = 0; s < slot64Count; s++)
                                            packOps.Add(new StackOffset(baseStack.Offset + s * 8));
                                    }
                                }
                                Add(address, OpCode.Pack, packOps).NativeFloatBits = slot.HfaElemBits;
                                argOperands.Add(argReg);
                            }
                            else
                            {
                                argOperands.Add(slot.Operand);
                            }
                        }

                        // 2) 若返回值为多分量 HFA（Vector2/Vector3/Color/Quaternion/Plane 等），
                        //    先将返回值存入唯一虚拟寄存器，再展开到 V0..V{n-1}，彻底杜绝 V1..V3 跨调用串台。
                        var hfaRetCount = !ctx.IsVoid
                            ? Arm64CallingConventionResolver.GetHfaElementInfo(ctx.ReturnType, out var retElemName)
                            : 0;
                        var unpackRet = hfaRetCount is >= 2 and <= 4
                            && Arm64CallingConventionResolver.GetHfaFieldPaths(ctx.ReturnType) != null;

                        if (unpackRet)
                        {
                            var retElemBits = Arm64CallingConventionResolver.GetHfaElementInfo(ctx.ReturnType, out var rn) > 0 && rn == "System.Double"
                                ? (byte)64
                                : (byte)32;
                            var hfaRetReg = new Register(null, $"HFA_RET_{hfaCounter[0]++}");
                            var call = Add(address, OpCode.Call, Imm(target), hfaRetReg);
                            call.AddOperands(argOperands);

                            for (var k = 0; k < hfaRetCount; k++)
                            {
                                var unpack = Add(address, OpCode.Move, new Register(null, "V" + k), hfaRetReg);
                                unpack.HfaSourceFieldIndex = (sbyte)k;
                                unpack.NativeFloatBits = retElemBits;
                            }
                        }
                        else
                        {
                            var call = ctx.IsVoid
                                ? Add(address, OpCode.CallVoid, Imm(target))
                                : Add(address, OpCode.Call, Imm(target), CallingConventions.ReturnRegister(ctx));
                            call.AddOperands(argOperands);
                            if (ctx.IsVoid)
                                call.ImplicitDefinition = CallingConventions.ReturnRegister(ctx);
                        }
                    }
                    else
                    {
                        var call = ctx.IsVoid
                            ? Add(address, OpCode.CallVoid, Imm(target))
                            : Add(address, OpCode.Call, Imm(target), CallingConventions.ReturnRegister(ctx));

                        call.AddOperands(CallingConventions.ResolveForManaged(ctx));
                        if (ctx.IsVoid)
                            call.ImplicitDefinition = CallingConventions.ReturnRegister(ctx);
                    }
                }
                else
                {
                    // Multiple methods folded onto one address (or Unity 2022+ full generic sharing _gshared
                    // which shifts MethodInfo* after an il2cppRetVal pointer). Preserve all raw argument
                    // registers so ResolveCallsViaMethodInfo / ResolveAmbiguousCalls can remap accurately.
                    var allVoid = possibleMethods.All(m => m.IsVoid);
                    var allFloatRet = !allVoid && possibleMethods.All(m => !m.IsVoid && CallingConventions.ReturnRegister(m).Name == "V0");
                    var retReg = new Register(null, allFloatRet ? "V0" : "X0");

                    var call = allVoid
                        ? Add(address, OpCode.CallVoid, Imm(target))
                        : Add(address, OpCode.Call, Imm(target), retReg);

                    call.AddOperands(CallingConventions.ResolveForUnmanaged(context.AppContext, target));
                    if (allVoid)
                        call.ImplicitDefinition = retReg;
                }
            }
            else if (pltSym != null && TryGetPltMathArity(pltSym, out var pltArity))
            {
                var call = Add(address, OpCode.Call, Imm(target), new Register(null, "V0"));
                call.AddOperands(pltArity == 2
                    ? [new Register(null, "V0"), new Register(null, "V1")]
                    : [new Register(null, "V0")]);
            }
            else if (pltSym is "sincosf" or "sincos")
            {
                // void sincosf(float x, float* sinp, float* cosp) / sincos(double x, double* sinp, double* cosp)
                var call = Add(address, OpCode.CallVoid, Imm(target));
                call.AddOperands([new Register(null, "V0"), new Register(null, "X0"), new Register(null, "X1")]);
            }
            else if (pltSym is "modf" or "modff")
            {
                // double modf(double x, double* iptr) / float modff(float x, float* iptr)
                var call = Add(address, OpCode.Call, Imm(target), new Register(null, "V0"));
                call.AddOperands([new Register(null, "V0"), new Register(null, "X0")]);
            }
            else
            {
                // Not a managed method, so we don't know its signature, preserve all argument registers
                var call = Add(address, OpCode.Call, Imm(target), new Register(null, "X0"));
                call.AddOperands(CallingConventions.ResolveForUnmanaged(context.AppContext, target));
                if (MetadataResolver.IsArm64InterfaceInvoker(context.AppContext, target))
                    TrackPossibleFloatReturn(call);
            }
        }

        bool TryEmitNoReturnCall(ulong target)
        {
            if (!ThrowHelperRecovery.IsNoReturnThrowHelper(context.AppContext, target))
                return false;

            if (ThrowHelperRecovery.GetThrownException(context.AppContext, target) is { } thrownEx)
            {
                Add(address, OpCode.Throw, thrownEx);
                return true;
            }

            if (ThrowHelperRecovery.IsNoReturnPltSymbol(context.AppContext.Binary.GetPltSymbolName(target)))
            {
                AddCallAt(target);
                Add(address, OpCode.Throw, context.AppContext.SystemTypes.SystemExceptionType);
                return true;
            }

            // 通用异常抛出器（如 il2cpp_codegen_raise_exception(ex) / vm::Exception::Raise(ex)）以 X0 传递异常对象
            Add(address, OpCode.Throw, new Register(null, "X0"));
            return true;
        }

        void AddReturn()
        {
            if (context.IsVoid)
            {
                Add(address, OpCode.Return);
            }
            else if (Arm64HfaUnpack
                     && Arm64CallingConventionResolver.GetHfaElementInfo(context.ReturnType, out var retElemName) is >= 2 and <= 4 and var retCount
                     && Arm64CallingConventionResolver.GetHfaFieldPaths(context.ReturnType) != null)
            {
                var outReg = new Register(null, $"HFA_OUT_{hfaCounter[0]++}");
                var packOps = new List<IOperand>(1 + retCount) { outReg };
                for (var k = 0; k < retCount; k++)
                    packOps.Add(new Register(null, "V" + k));
                Add(address, OpCode.Pack, packOps).NativeFloatBits = retElemName == "System.Double" ? (byte)64 : (byte)32;
                Add(address, OpCode.Return, outReg);
            }
            else
            {
                Add(address, OpCode.Return, CallingConventions.ReturnRegister(context));
            }
        }

        // for pre/post indexed accesses, apply the base register update on the correct side of the access
        void EmitWriteback(bool beforeAccess)
        {
            var isPre = instruction.MemIndexMode == Arm64MemoryIndexMode.PreIndex;
            var isPost = instruction.MemIndexMode == Arm64MemoryIndexMode.PostIndex;

            if (!(beforeAccess ? isPre : isPost))
                return;

            if (IsReg31(instruction.MemBase))
                Add(address, OpCode.ShiftStack, Imm(instruction.MemOffset));
            else
                Add(address, OpCode.Add, Reg(instruction.MemBase), Reg(instruction.MemBase), Imm(instruction.MemOffset));
        }

        // the memory operand for the current instruction's access, offset by extraOffset (for the second reg of a pair)
        IOperand MemOperand(long extraOffset = 0)
        {
            var baseReg = instruction.MemBase;
            // writeback modes apply the offset to the base register itself, the access is at [base]
            var offset = (instruction.MemIndexMode == Arm64MemoryIndexMode.Offset ? instruction.MemOffset : 0) + extraOffset;

            if (baseReg == Arm64Register.INVALID)
                return new MemoryOperand(addend: offset);

            if (IsReg31(baseReg))
                return new StackOffset((int)offset);

            if (instruction.MemAddendReg != Arm64Register.INVALID)
                return new MemoryOperand(Reg(baseReg), Reg(instruction.MemAddendReg), offset, 1 << instruction.MemExtendOrShiftAmount);

            // a load through a register holding an ADRP page address is really an absolute load
            if (adrpOffsets!.TryGetValue(NormalizeRegister(baseReg), out var page))
                return new MemoryOperand(addend: (long)page + offset);

            return new MemoryOperand(Reg(baseReg), addend: offset);
        }

        var flagN = new Register(null, "N");
        var flagZ = new Register(null, "Z");
        var flagC = new Register(null, "C");
        var flagV = new Register(null, "V");

        // models op0 - op1, which CMP and friends are defined in terms of
        void EmitCompareFlags(IOperand op0, IOperand op1, byte floatBits = 0)
        {
            var temp1 = new Register(null, "TEMP1");
            var temp2 = new Register(null, "TEMP2");
            var temp3 = new Register(null, "TEMP3");
            var temp4 = new Register(null, "TEMP4");

            var borrow = Add(address, OpCode.CheckLess, flagC, op0, op1);
            borrow.NativeFloatBits = floatBits;
            if (instruction.Mnemonic is Arm64Mnemonic.CMP or Arm64Mnemonic.CCMP or Arm64Mnemonic.SUBS)
                borrow.UnsignedComparisonBits = (byte)NativeBits(instruction);
            Add(address, OpCode.Not, flagC, flagC);
            Add(address, OpCode.Subtract, temp1, op0, op1).NativeFloatBits = floatBits;
            Add(address, OpCode.CheckLess, flagN, temp1, Imm(0));
            Add(address, OpCode.CheckEqual, flagZ, temp1, Imm(0));
            Add(address, OpCode.Xor, temp2, op0, op1);
            Add(address, OpCode.Xor, temp3, op0, temp1);
            Add(address, OpCode.And, temp4, temp2, temp3);
            Add(address, OpCode.CheckLess, flagV, temp4, Imm(0));
        }

        void EmitResultFlags(IOperand result)
        {
            Add(address, OpCode.CheckLess, flagN, result, Imm(0));
            Add(address, OpCode.CheckEqual, flagZ, result, Imm(0));
            Add(address, OpCode.Move, flagC, Imm(0));
            Add(address, OpCode.Move, flagV, Imm(0));
        }

        // emits any instructions needed to evaluate the condition, returning an operand that is nonzero when it holds
        IOperand EmitCondition(Arm64ConditionCode condition)
        {
            var temp = new Register(null, "TEMPCOND");
            var temp2 = new Register(null, "TEMPCOND2");

            switch (condition)
            {
                case Arm64ConditionCode.EQ:
                    return flagZ;
                case Arm64ConditionCode.NE:
                    Add(address, OpCode.Not, temp, flagZ);
                    return temp;
                case Arm64ConditionCode.GE:
                    Add(address, OpCode.CheckEqual, temp, flagN, flagV);
                    return temp;
                case Arm64ConditionCode.LT:
                    Add(address, OpCode.CheckEqual, temp, flagN, flagV);
                    Add(address, OpCode.Not, temp, temp);
                    return temp;
                case Arm64ConditionCode.GT:
                    Add(address, OpCode.CheckEqual, temp, flagN, flagV);
                    Add(address, OpCode.Not, temp2, flagZ);
                    Add(address, OpCode.And, temp, temp, temp2);
                    return temp;
                case Arm64ConditionCode.LE:
                    Add(address, OpCode.CheckEqual, temp, flagN, flagV);
                    Add(address, OpCode.Not, temp, temp);
                    Add(address, OpCode.Or, temp, temp, flagZ);
                    return temp;
                case Arm64ConditionCode.CS: // unsigned >=
                    return flagC;
                case Arm64ConditionCode.CC: // unsigned <
                    Add(address, OpCode.Not, temp, flagC);
                    return temp;
                case Arm64ConditionCode.HI: // unsigned >
                    Add(address, OpCode.Not, temp, flagZ);
                    Add(address, OpCode.And, temp, flagC, temp);
                    return temp;
                case Arm64ConditionCode.LS: // unsigned <=
                    Add(address, OpCode.Not, temp, flagC);
                    Add(address, OpCode.Or, temp, temp, flagZ);
                    return temp;
                case Arm64ConditionCode.MI:
                    return flagN;
                case Arm64ConditionCode.PL:
                    Add(address, OpCode.Not, temp, flagN);
                    return temp;
                case Arm64ConditionCode.VS:
                    return flagV;
                case Arm64ConditionCode.VC:
                    Add(address, OpCode.Not, temp, flagV);
                    return temp;
                default: // AL/NV are both unconditional
                    return Imm(1);
            }
        }

        // dest = cond ? <emitTrueValue into dest> : <emitFalseValue into dest>
        void EmitConditionalAssign(Arm64ConditionCode condition, Action emitTrueValue, Action<ulong> emitFalseValue)
        {
            var inverse = new Register(null, "TEMPCSEL");
            Add(address, OpCode.Not, inverse, EmitCondition(condition));
            Add(address, OpCode.ConditionalJump, Imm(address + 1), inverse);
            emitTrueValue();
            Add(address, OpCode.Jump, Imm(address + 2));
            emitFalseValue(address + 1);
            Add(address + 2, OpCode.Nop);
        }

        bool preserveTrackedDest = false;

        void ClearCallerSavedTracked()
        {
            for (var r = 0; r <= 18; r++)
                adrpOffsets!.Remove("X" + r);
        }

        // Applies ARM64 shifted/extended register or shifted immediate (e.g. LSL #4, SXTW #4, LSL #12, ASR #31)
        // on the last operand of ADD/SUB/CMP/AND/ORR/EOR/BIC/ORN/EON/TST/MVN/NEG.
        // Note: Disarm stores the shift type in FinalOpShiftType for AddSubtractShiftedRegister,
        // but in Op3ShiftType / Op2ShiftType for LogicalShiftedRegister (AND/ORR/EOR/BIC/ORN/EON/TST/MVN).
        IOperand ApplyFinalShiftOrExtend(IOperand operand, int shiftImmOpIndex)
        {
            var shiftKind = shiftImmOpIndex switch
            {
                2 => instruction.Op2Kind,
                3 => instruction.Op3Kind,
                _ => Arm64OperandKind.None
            };
            if (shiftKind != Arm64OperandKind.Immediate)
                return operand;

            var shiftAmount = shiftImmOpIndex switch
            {
                2 => instruction.Op2Imm,
                3 => instruction.Op3Imm,
                _ => 0L
            };
            if (shiftAmount == 0)
                return operand;

            var shiftType = instruction.FinalOpShiftType;
            if (shiftType == Arm64ShiftType.NONE)
            {
                shiftType = shiftImmOpIndex switch
                {
                    2 => instruction.Op2ShiftType,
                    3 => instruction.Op3ShiftType,
                    _ => Arm64ShiftType.NONE
                };
            }

            if (operand is Immediate imm)
            {
                if (shiftType == Arm64ShiftType.LSL)
                    return Imm(imm.Value << (int)shiftAmount);
                return operand;
            }

            if (instruction.FinalOpExtendType != Arm64ExtendType.NONE || shiftType == Arm64ShiftType.LSL)
            {
                var shifted = new Register(null, "TEMPSHIFT");
                Add(address, OpCode.ShiftLeft, shifted, operand, Imm(shiftAmount));
                return shifted;
            }

            if (shiftType == Arm64ShiftType.LSR)
            {
                var shifted = new Register(null, "TEMPSHIFT");
                Add(address, UnsignedShiftRight ? OpCode.ShiftRightUnsigned : OpCode.ShiftRight, shifted, operand, Imm(shiftAmount));
                return shifted;
            }

            if (shiftType == Arm64ShiftType.ASR)
            {
                var shifted = new Register(null, "TEMPSHIFT");
                Add(address, OpCode.ShiftRight, shifted, operand, Imm(shiftAmount));
                return shifted;
            }

            if (shiftType == Arm64ShiftType.ROR)
            {
                var srcReg = shiftImmOpIndex == 3 ? instruction.Op2Reg : instruction.Op1Reg;
                var width = srcReg is >= Arm64Register.W0 and <= Arm64Register.W31 ? 32 : 64;
                if (shiftAmount > 0 && shiftAmount < width)
                {
                    var rightPart = new Register(null, "TEMPSHIFT_R");
                    var leftPart = new Register(null, "TEMPSHIFT_L");
                    var rotated = new Register(null, "TEMPSHIFT");
                    Add(address, UnsignedShiftRight ? OpCode.ShiftRightUnsigned : OpCode.ShiftRight, rightPart, operand, Imm(shiftAmount));
                    Add(address, OpCode.ShiftLeft, leftPart, operand, Imm(width - shiftAmount));
                    Add(address, OpCode.Or, rotated, rightPart, leftPart);
                    return rotated;
                }
            }

            return operand;
        }

        switch (instruction.Mnemonic)
        {
            case Arm64Mnemonic.FCVTZS when instruction.Op0Reg is >= Arm64Register.W0 and <= Arm64Register.W30 or >= Arm64Register.X0 and <= Arm64Register.X30
                && RegisterFloatBits(instruction.Op1Reg) != 0 && instruction.Op2Kind == Arm64OperandKind.None:
                var converted = Add(address, OpCode.ArmFloatToSigned, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1));
                converted.NativeOperandBits = instruction.Op0Reg <= Arm64Register.W30 && instruction.Op0Reg >= Arm64Register.W0 ? 32 : 64;
                converted.NativeFloatBits = RegisterFloatBits(instruction.Op1Reg);
                break;
            case Arm64Mnemonic.FSQRT when RegisterFloatBits(instruction.Op0Reg) is 32 or 64:
                Add(address, OpCode.FloatSquareRoot, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1))
                    .NativeFloatBits = RegisterFloatBits(instruction.Op0Reg);
                break;
            case Arm64Mnemonic.FRINTP or Arm64Mnemonic.FRINTM when RegisterFloatBits(instruction.Op0Reg) != 0:
                Add(address, instruction.Mnemonic == Arm64Mnemonic.FRINTP ? OpCode.FloatCeiling : OpCode.FloatFloor,
                    ConvertOperand(instruction, 0), ConvertOperand(instruction, 1)).NativeFloatBits = RegisterFloatBits(instruction.Op0Reg);
                break;
            case Arm64Mnemonic.MOV:
            case Arm64Mnemonic.MOVZ:
            case Arm64Mnemonic.FMOV:
            case Arm64Mnemonic.SMOV:
            case Arm64Mnemonic.UMOV:
            case Arm64Mnemonic.INS:
            case Arm64Mnemonic.DUP:
            case Arm64Mnemonic.SXTB:
            case Arm64Mnemonic.SXTH:
            case Arm64Mnemonic.SXTW:
            case Arm64Mnemonic.UXTB:
            case Arm64Mnemonic.UXTH:
            // conversions are moves for analysis purposes, same as the x86 handling of cvt*
            case Arm64Mnemonic.FCVT:
            case Arm64Mnemonic.FCVTZS:
            case Arm64Mnemonic.FCVTZU:
            case Arm64Mnemonic.FCVTMS:
            case Arm64Mnemonic.FCVTMU:
            case Arm64Mnemonic.FCVTNS:
            case Arm64Mnemonic.FCVTNU:
            case Arm64Mnemonic.FCVTPS:
            case Arm64Mnemonic.FCVTPU:
            case Arm64Mnemonic.FCVTAS:
            case Arm64Mnemonic.FCVTAU:
            case Arm64Mnemonic.FJCVTZS:
            case Arm64Mnemonic.SCVTF:
            case Arm64Mnemonic.UCVTF:
            case Arm64Mnemonic.ABS:
            case Arm64Mnemonic.FABS:
            case Arm64Mnemonic.FSQRT:
            case Arm64Mnemonic.FRINTA:
            case Arm64Mnemonic.FRINTI:
            case Arm64Mnemonic.FRINTM:
            case Arm64Mnemonic.FRINTN:
            case Arm64Mnemonic.FRINTP:
            case Arm64Mnemonic.FRINTX:
            case Arm64Mnemonic.FRINTZ:
            case Arm64Mnemonic.FRINT32X:
            case Arm64Mnemonic.FRINT32Z:
            case Arm64Mnemonic.FRINT64X:
            case Arm64Mnemonic.FRINT64Z:
                if (instruction.Op0Kind == Arm64OperandKind.Register && IsReg31(instruction.Op0Reg))
                {
                    Add(address, OpCode.Nop); // write to xzr/sp, discard
                    break;
                }

                // Note: Disarm decodes `MOV Xd, SP` as `ADD Xd, X31, #0`, never as `MOV`.
                // `MOV Rd, X31/W31` is ALWAYS a zero-register read (XZR/WZR -> Immediate(0)).
                if (instruction.Mnemonic == Arm64Mnemonic.MOV
                    && instruction.Op0Kind == Arm64OperandKind.Register
                    && instruction.Op1Kind == Arm64OperandKind.Register
                    && !IsReg31(instruction.Op1Reg)
                    && adrpOffsets!.TryGetValue(NormalizeRegister(instruction.Op1Reg), out var movedAddr))
                {
                    adrpOffsets[NormalizeRegister(instruction.Op0Reg)] = movedAddr;
                    preserveTrackedDest = true;
                }

                // NEON 2S/4S 向量移动/广播/浮点立即数/单目运算（如 DUP Vd.2S, Vn.S[0] / FMOV Vd.2S, #1.0 / FABS Vd.2S, Vn.2S / MOV Vd.8B, Vn.8B）
                if (Arm64SimdLanes && instruction.Op0Kind == Arm64OperandKind.Register)
                {
                    var vecLanes = ArrangementFloatLanes(instruction.Op0Arrangement);
                    // MOV Vd.8B/16B, Vn.8B/16B 若目标或源在 simd2S/simd4S 中，也按浮点 lane 拆分以保持各分量连通
                    if (vecLanes == 0 && instruction.Mnemonic == Arm64Mnemonic.MOV)
                    {
                        if (instruction.Op0Arrangement == Arm64ArrangementSpecifier.EightB
                            && (simd2SRegs.Contains(NormalizeRegister(instruction.Op0Reg))
                                || (instruction.Op1Kind == Arm64OperandKind.Register && simd2SRegs.Contains(NormalizeRegister(instruction.Op1Reg)))))
                            vecLanes = 2;
                        else if (instruction.Op0Arrangement == Arm64ArrangementSpecifier.SixteenB
                            && (simd4SRegs.Contains(NormalizeRegister(instruction.Op0Reg))
                                || (instruction.Op1Kind == Arm64OperandKind.Register && simd4SRegs.Contains(NormalizeRegister(instruction.Op1Reg)))))
                            vecLanes = 4;
                    }

                    if (vecLanes > 0)
                    {
                        for (var lane = 0; lane < vecLanes; lane++)
                        {
                            IOperand laneSrc;
                            if (instruction.Mnemonic == Arm64Mnemonic.DUP)
                                laneSrc = ConvertOperand(instruction, 1);
                            else if (instruction.Op1Kind == Arm64OperandKind.Register && ArrangementFloatLanes(instruction.Op1Arrangement) > 0
                                     || (instruction.Mnemonic == Arm64Mnemonic.MOV && instruction.Op1Kind == Arm64OperandKind.Register
                                         && instruction.Op1Arrangement is Arm64ArrangementSpecifier.EightB or Arm64ArrangementSpecifier.SixteenB))
                                laneSrc = LaneReg(instruction.Op1Reg, lane);
                            else
                                laneSrc = ConvertOperand(instruction, 1);

                            Add(address, OpCode.Move, LaneReg(instruction.Op0Reg, lane), laneSrc).NativeFloatBits = 32;
                        }
                        break;
                    }
                }

                var moveSource = ConvertOperand(instruction, 1);
                if (instruction.Mnemonic == Arm64Mnemonic.FMOV && instruction.Op1Kind == Arm64OperandKind.FloatingPointImmediate
                    && TryReadArm64Word(context.AppContext.Binary, address, out var fpWord)
                    && (fpWord & 0xff201fe0u) == 0x1e201000u && RegisterFloatBits(instruction.Op0Reg) is 32 or 64)
                {
                    double number = ExpandFloatImmediate((byte)(fpWord >> 13));
                    moveSource = RegisterFloatBits(instruction.Op0Reg) == 32 ? new FloatLiteral((float)number) : new DoubleLiteral(number);
                }
                var moveInsn = Add(address, OpCode.Move, ConvertOperand(instruction, 0), moveSource);
                if (instruction.Mnemonic is Arm64Mnemonic.FMOV or Arm64Mnemonic.SCVTF or Arm64Mnemonic.UCVTF
                    or Arm64Mnemonic.FCVT or Arm64Mnemonic.FABS or Arm64Mnemonic.FSQRT
                    or Arm64Mnemonic.FRINTA or Arm64Mnemonic.FRINTI or Arm64Mnemonic.FRINTM or Arm64Mnemonic.FRINTN
                    or Arm64Mnemonic.FRINTP or Arm64Mnemonic.FRINTX or Arm64Mnemonic.FRINTZ
                    or Arm64Mnemonic.FRINT32X or Arm64Mnemonic.FRINT32Z or Arm64Mnemonic.FRINT64X or Arm64Mnemonic.FRINT64Z)
                {
                    moveInsn.NativeFloatBits = RegisterFloatBits(instruction.Op0Reg);
                }
                else if (instruction.Mnemonic is Arm64Mnemonic.INS or Arm64Mnemonic.MOV
                         && ((instruction.Op0Kind == Arm64OperandKind.VectorRegisterElement && instruction.Op0VectorElement.Width == Arm64VectorElementWidth.S)
                             || (instruction.Op1Kind == Arm64OperandKind.VectorRegisterElement && instruction.Op1VectorElement.Width == Arm64VectorElementWidth.S)))
                {
                    moveInsn.NativeFloatBits = 32;
                }
                break;
            case Arm64Mnemonic.MOVI:
            case Arm64Mnemonic.MVNI when instruction.Op1Kind == Arm64OperandKind.Immediate:
                {
                    var value = instruction.Mnemonic == Arm64Mnemonic.MVNI ? ~instruction.Op1Imm : instruction.Op1Imm;
                    Add(address, OpCode.Move, ConvertOperand(instruction, 0), Imm(value));
                    break;
                }
            case Arm64Mnemonic.MOVK:
                // inserts a 16-bit chunk, which after the movz that always precedes it is just an or
                Add(address, OpCode.Or, ConvertOperand(instruction, 0), ConvertOperand(instruction, 0), Imm(instruction.Op1Imm));
                break;
            case Arm64Mnemonic.MOVN:
                {
                    var temp = new Register(null, "TEMP");
                    Add(address, OpCode.Move, temp, ConvertOperand(instruction, 1));
                    Add(address, OpCode.Not, temp, temp);
                    Add(address, OpCode.Move, ConvertOperand(instruction, 0), temp);
                    break;
                }
            case Arm64Mnemonic.MVN:
                Add(address, OpCode.Not, ConvertOperand(instruction, 0), ApplyFinalShiftOrExtend(ConvertOperand(instruction, 1), 2));
                break;
            case Arm64Mnemonic.ADR:
                {
                    var adrOp = ConvertOperand(instruction, 1);
                    Add(address, OpCode.Move, ConvertOperand(instruction, 0), adrOp);
                    if (adrOp is Immediate adrImm && instruction.Op0Kind == Arm64OperandKind.Register && !IsReg31(instruction.Op0Reg))
                    {
                        adrpOffsets![NormalizeRegister(instruction.Op0Reg)] = adrImm.UnsignedValue;
                        preserveTrackedDest = true;
                    }
                    break;
                }
            case Arm64Mnemonic.ADRP:
                {
                    var target = (long)(address & ~0xFFFUL) + instruction.Op1Imm;
                    Add(address, OpCode.Move, ConvertOperand(instruction, 0), Imm(target));
                    adrpOffsets![NormalizeRegister(instruction.Op0Reg)] = (ulong)target;
                    preserveTrackedDest = true;
                    break;
                }
            case Arm64Mnemonic.LDR:
            case Arm64Mnemonic.LDRAA:
            case Arm64Mnemonic.LDRAB:
            case Arm64Mnemonic.LDRB:
            case Arm64Mnemonic.LDRH:
            case Arm64Mnemonic.LDRSB:
            case Arm64Mnemonic.LDRSH:
            case Arm64Mnemonic.LDRSW:
            case Arm64Mnemonic.LDUR:
            case Arm64Mnemonic.LDURB:
            case Arm64Mnemonic.LDURH:
            case Arm64Mnemonic.LDURSB:
            case Arm64Mnemonic.LDURSH:
            case Arm64Mnemonic.LDURSW:
            case Arm64Mnemonic.LDAR:
            case Arm64Mnemonic.LDARB:
            case Arm64Mnemonic.LDARH:
            case Arm64Mnemonic.LDAPR:
            case Arm64Mnemonic.LDAPRB:
            case Arm64Mnemonic.LDAPRH:
            case Arm64Mnemonic.LDAPUR:
            case Arm64Mnemonic.LDAPURB:
            case Arm64Mnemonic.LDAPURH:
            case Arm64Mnemonic.LDAPURSB:
            case Arm64Mnemonic.LDAPURSH:
            case Arm64Mnemonic.LDAPURSW:
            case Arm64Mnemonic.LDLAR:
            case Arm64Mnemonic.LDLARB:
            case Arm64Mnemonic.LDLARH:
            case Arm64Mnemonic.LDTR:
            case Arm64Mnemonic.LDTRB:
            case Arm64Mnemonic.LDTRH:
            case Arm64Mnemonic.LDTRSB:
            case Arm64Mnemonic.LDTRSH:
            case Arm64Mnemonic.LDTRSW:
                {
                    EmitWriteback(beforeAccess: true);

                    // ldr with a pc-relative literal is an absolute load
                    var source = instruction.Op1Kind == Arm64OperandKind.ImmediatePcRelative
                        ? new MemoryOperand(addend: (long)address + instruction.Op1Imm)
                        : MemOperand();

                    if (instruction.Op0Kind == Arm64OperandKind.Register && IsReg31(instruction.Op0Reg))
                    {
                        Add(address, OpCode.Nop); // load to xzr = prefetch, discard
                    }
                    else if (instruction.Mnemonic == Arm64Mnemonic.LDR
                             && instruction.Op0Kind == Arm64OperandKind.Register
                             && instruction.Op0Reg is >= Arm64Register.X0 and <= Arm64Register.X30
                             && source is MemoryOperand { IsConstant: true } gotMem
                             && context.AppContext.Binary.TryResolveGotEntry(unchecked((ulong)gotMem.Addend), out var gotTarget))
                    {
                        // PIC ELF Global Offset Table (.got) load: yields the constant address of the referenced global.
                        Add(address, OpCode.Move, ConvertOperand(instruction, 0), Imm(gotTarget));
                        adrpOffsets![NormalizeRegister(instruction.Op0Reg)] = gotTarget;
                        preserveTrackedDest = true;
                    }
                    else
                    {
                        var loadRegName = instruction.Op0Kind == Arm64OperandKind.Register ? NormalizeRegister(instruction.Op0Reg) : null;
                        var simdLoadLanes = 0;
                        if (Arm64SimdLanes && loadRegName != null)
                        {
                            if (instruction.Op0Reg is >= Arm64Register.D0 and <= Arm64Register.D31 && simd2SRegs.Contains(loadRegName))
                                simdLoadLanes = 2;
                            else if (instruction.Op0Reg is >= Arm64Register.V0 and <= Arm64Register.V31 && simd4SRegs.Contains(loadRegName))
                                simdLoadLanes = 4;
                        }

                        if (simdLoadLanes > 0)
                        {
                            for (var lane = 0; lane < simdLoadLanes; lane++)
                            {
                                var laneSrc = instruction.Op1Kind == Arm64OperandKind.ImmediatePcRelative
                                    ? new MemoryOperand(addend: (long)address + instruction.Op1Imm + lane * 4L)
                                    : MemOperand(lane * 4L);
                                Add(address, OpCode.Move, LaneReg(instruction.Op0Reg, lane), laneSrc).NativeFloatBits = 32;
                            }
                        }
                        else
                        {
                            var load = Add(address, OpCode.Move, ConvertOperand(instruction, 0), source);
                            if (instruction.Mnemonic is Arm64Mnemonic.LDRSW or Arm64Mnemonic.LDURSW)
                                load.MemoryBytes = 4;
                            if (instruction.Mnemonic is Arm64Mnemonic.LDRB or Arm64Mnemonic.LDURB)
                                load.MemoryBytes = 1;
                            if (instruction.Mnemonic is Arm64Mnemonic.LDR or Arm64Mnemonic.LDUR)
                                load.MemoryBytes = instruction.Op0Reg switch
                                {
                                    >= Arm64Register.W0 and <= Arm64Register.W31 or >= Arm64Register.S0 and <= Arm64Register.S31 => 4,
                                    >= Arm64Register.X0 and <= Arm64Register.X30 or >= Arm64Register.D0 and <= Arm64Register.D31 => 8,
                                    _ => 0
                                };
                            if (instruction.Op0Reg is >= Arm64Register.D0 and <= Arm64Register.D31)
                                load.NativeOperandBits = 64;
                        }
                    }

                    EmitWriteback(beforeAccess: false);
                    break;
                }
            case Arm64Mnemonic.STR:
            case Arm64Mnemonic.STRB:
            case Arm64Mnemonic.STRH:
            case Arm64Mnemonic.STUR:
            case Arm64Mnemonic.STURB:
            case Arm64Mnemonic.STURH:
            case Arm64Mnemonic.STLR:
            case Arm64Mnemonic.STLRB:
            case Arm64Mnemonic.STLRH:
            case Arm64Mnemonic.STLUR:
            case Arm64Mnemonic.STLURB:
            case Arm64Mnemonic.STLURH:
            case Arm64Mnemonic.STLLR:
            case Arm64Mnemonic.STLLRB:
            case Arm64Mnemonic.STLLRH:
            case Arm64Mnemonic.STTR:
            case Arm64Mnemonic.STTRB:
            case Arm64Mnemonic.STTRH:
                {
                    EmitWriteback(beforeAccess: true);
                    if (storeDuplicate)
                    {
                        var value = ConvertOperand(instruction, 0);
                        Add(address, OpCode.Move, MemOperand(), value).NativeOperandBits = 64;
                        Add(address, OpCode.Move, MemOperand(8), value).NativeOperandBits = 64;
                        EmitWriteback(beforeAccess: false);
                        break;
                    }
                    var storeRegName = instruction.Op0Kind == Arm64OperandKind.Register ? NormalizeRegister(instruction.Op0Reg) : null;
                    var simdStoreLanes = 0;
                    if (Arm64SimdLanes && storeRegName != null)
                    {
                        if (instruction.Op0Reg is >= Arm64Register.D0 and <= Arm64Register.D31 && simd2SRegs.Contains(storeRegName))
                            simdStoreLanes = 2;
                        else if (instruction.Op0Reg is >= Arm64Register.V0 and <= Arm64Register.V31 && simd4SRegs.Contains(storeRegName))
                            simdStoreLanes = 4;
                    }

                    if (simdStoreLanes > 0)
                    {
                        for (var lane = 0; lane < simdStoreLanes; lane++)
                            Add(address, OpCode.Move, MemOperand(lane * 4L), LaneReg(instruction.Op0Reg, lane)).NativeFloatBits = 32;
                    }
                    else
                    {
                        var store = Add(address, OpCode.Move, MemOperand(), ConvertOperand(instruction, 0));
                        if (instruction.Mnemonic is Arm64Mnemonic.STRB or Arm64Mnemonic.STURB)
                            store.MemoryBytes = 1;
                        if (instruction.Mnemonic is Arm64Mnemonic.STR or Arm64Mnemonic.STUR)
                            store.MemoryBytes = instruction.Op0Reg switch
                            {
                                >= Arm64Register.W0 and <= Arm64Register.W31 or >= Arm64Register.S0 and <= Arm64Register.S31 => 4,
                                >= Arm64Register.X0 and <= Arm64Register.X30 or >= Arm64Register.D0 and <= Arm64Register.D31 => 8,
                                _ => 0
                            };
                        if (instruction.Op0Reg is >= Arm64Register.D0 and <= Arm64Register.D31)
                            store.NativeOperandBits = 64;
                    }
                    EmitWriteback(beforeAccess: false);
                    break;
                }
            case Arm64Mnemonic.LDP:
            case Arm64Mnemonic.LDNP:
            case Arm64Mnemonic.LDPSW:
            case Arm64Mnemonic.STP:
            case Arm64Mnemonic.STNP:
                {
                    var pairSize = instruction.Op0Reg switch
                    {
                        >= Arm64Register.V0 and <= Arm64Register.V31 => 16,
                        >= Arm64Register.D0 and <= Arm64Register.D31 => 8,
                        >= Arm64Register.S0 and <= Arm64Register.S31 => 4,
                        >= Arm64Register.W0 and <= Arm64Register.W31 => 4,
                        _ => 8
                    };

                    EmitWriteback(beforeAccess: true);

                    void EmitPairSlot(Arm64Register reg, int opIdx, long baseOff, bool isStore)
                    {
                        var simdLanes = 0;
                        if (Arm64SimdLanes)
                        {
                            var rName = NormalizeRegister(reg);
                            if (reg is >= Arm64Register.D0 and <= Arm64Register.D31 && simd2SRegs.Contains(rName))
                                simdLanes = 2;
                            else if (reg is >= Arm64Register.V0 and <= Arm64Register.V31 && simd4SRegs.Contains(rName))
                                simdLanes = 4;
                        }

                        if (simdLanes > 0)
                        {
                            for (var lane = 0; lane < simdLanes; lane++)
                            {
                                var ins = isStore
                                    ? Add(address, OpCode.Move, MemOperand(baseOff + lane * 4L), LaneReg(reg, lane))
                                    : Add(address, OpCode.Move, LaneReg(reg, lane), MemOperand(baseOff + lane * 4L));
                                ins.NativeFloatBits = 32;
                            }
                        }
                        else
                        {
                            var move = isStore
                                ? Add(address, OpCode.Move, MemOperand(baseOff), ConvertOperand(instruction, opIdx))
                                : Add(address, OpCode.Move, ConvertOperand(instruction, opIdx), MemOperand(baseOff));
                            move.PairTransferBytes = (byte)pairSize;
                        }
                    }

                    var isStorePair = instruction.Mnemonic is Arm64Mnemonic.STP or Arm64Mnemonic.STNP;
                    EmitPairSlot(instruction.Op0Reg, 0, 0, isStorePair);
                    EmitPairSlot(instruction.Op1Reg, 1, pairSize, isStorePair);

                    EmitWriteback(beforeAccess: false);
                    break;
                }
            case Arm64Mnemonic.ADD:
            case Arm64Mnemonic.SUB:
            case Arm64Mnemonic.ADDS:
            case Arm64Mnemonic.SUBS:
                {
                    var isSubtract = instruction.Mnemonic is Arm64Mnemonic.SUB or Arm64Mnemonic.SUBS;
                    var setsFlags = instruction.Mnemonic is Arm64Mnemonic.ADDS or Arm64Mnemonic.SUBS;

                    // stack pointer adjustment
                    if (IsReg31(instruction.Op0Reg) && IsReg31(instruction.Op1Reg) && instruction.Op2Kind == Arm64OperandKind.Immediate && !setsFlags)
                    {
                        Add(address, OpCode.ShiftStack, Imm(isSubtract ? -instruction.Op2Imm : instruction.Op2Imm));
                        break;
                    }

                    // ARM64 非置标志 ADD/SUB 中目的寄存器 31 恒为 SP（例如尾声帧指针恢复 `ADD SP, X29, #0` 或动态 alloca 写回 SP）
                    if (IsReg31(instruction.Op0Reg) && !IsReg31(instruction.Op1Reg) && instruction.Op2Kind == Arm64OperandKind.Immediate && !setsFlags)
                    {
                        var spReg = new Register(null, "SP");
                        var srcReg = ConvertOperand(instruction, 1);
                        if (instruction.Op2Imm == 0)
                            Add(address, OpCode.Move, spReg, srcReg);
                        else
                            Add(address, isSubtract ? OpCode.Subtract : OpCode.Add, spReg, srcReg, Imm(instruction.Op2Imm));
                        break;
                    }

                    // in the immediate forms register 31 is sp, so this takes the address of a stack slot
                    if (IsReg31(instruction.Op1Reg) && instruction.Op2Kind == Arm64OperandKind.Immediate && !IsReg31(instruction.Op0Reg))
                    {
                        var slot = new StackOffset((int)(isSubtract ? -instruction.Op2Imm : instruction.Op2Imm));
                        Add(address, OpCode.Move, ConvertOperand(instruction, 0), new AddressOf(slot));
                        break;
                    }

                    var src1 = ConvertOperand(instruction, 1);
                    var src2 = ApplyFinalShiftOrExtend(ConvertOperand(instruction, 2), 3);
                    // a discarded result means this is only about the flags
                    var dest = IsReg31(instruction.Op0Reg) ? new Register(null, "TEMP") : ConvertOperand(instruction, 0);

                    // Fold ADRP/GOT + ADD immediate into a single constant address so subsequent loads resolve directly
                    if (!isSubtract && !setsFlags
                        && instruction.Op0Kind == Arm64OperandKind.Register && !IsReg31(instruction.Op0Reg)
                        && instruction.Op1Kind == Arm64OperandKind.Register && !IsReg31(instruction.Op1Reg)
                        && src2 is Immediate addImm
                        && adrpOffsets!.TryGetValue(NormalizeRegister(instruction.Op1Reg), out var trackedBase))
                    {
                        var foldedAddr = unchecked((ulong)((long)trackedBase + addImm.Value));
                        Add(address, OpCode.Move, dest, Imm(foldedAddr));
                        adrpOffsets[NormalizeRegister(instruction.Op0Reg)] = foldedAddr;
                        preserveTrackedDest = true;
                        break;
                    }

                    // SUBS compares the original operands even when Rd aliases Rn or Rm.
                    if (setsFlags && isSubtract)
                        EmitCompareFlags(src1, src2);
                    Add(address, isSubtract ? OpCode.Subtract : OpCode.Add, dest, src1, src2);
                    if (setsFlags && !isSubtract)
                        EmitResultFlags(dest);

                    break;
                }
            case Arm64Mnemonic.CMP:
                EmitCompareFlags(ConvertOperand(instruction, 0), ApplyFinalShiftOrExtend(ConvertOperand(instruction, 1), 2));
                break;
            case Arm64Mnemonic.FCMP:
            case Arm64Mnemonic.FCMPE:
                EmitCompareFlags(ConvertOperand(instruction, 0), ApplyFinalShiftOrExtend(ConvertOperand(instruction, 1), 2), RegisterFloatBits(instruction.Op0Reg));
                break;
            case Arm64Mnemonic.CMN:
                // cmp against the negated operand
                if (instruction.Op1Kind == Arm64OperandKind.Immediate)
                {
                    var shifted = ApplyFinalShiftOrExtend(ConvertOperand(instruction, 1), 2);
                    EmitCompareFlags(ConvertOperand(instruction, 0), shifted is Immediate cmnImm ? Imm(-cmnImm.Value) : Imm(-instruction.Op1Imm));
                }
                else
                {
                    var negated = new Register(null, "TEMP");
                    Add(address, OpCode.Negate, negated, ApplyFinalShiftOrExtend(ConvertOperand(instruction, 1), 2));
                    EmitCompareFlags(ConvertOperand(instruction, 0), negated);
                }

                break;
            case Arm64Mnemonic.TST:
                {
                    var temp = new Register(null, "TEMP");
                    Add(address, OpCode.And, temp, ConvertOperand(instruction, 0), ApplyFinalShiftOrExtend(ConvertOperand(instruction, 1), 2));
                    EmitResultFlags(temp);
                    break;
                }
            case Arm64Mnemonic.AND:
            case Arm64Mnemonic.ANDS:
            case Arm64Mnemonic.ORR:
            case Arm64Mnemonic.EOR:
                {
                    var opCode = instruction.Mnemonic switch
                    {
                        Arm64Mnemonic.ORR => OpCode.Or,
                        Arm64Mnemonic.EOR => OpCode.Xor,
                        _ => OpCode.And
                    };

                    var dest = IsReg31(instruction.Op0Reg) ? new Register(null, "TEMP") : ConvertOperand(instruction, 0);
                    Add(address, opCode, dest, ConvertOperand(instruction, 1), ApplyFinalShiftOrExtend(ConvertOperand(instruction, 2), 3));

                    if (instruction.Mnemonic == Arm64Mnemonic.ANDS)
                        EmitResultFlags(dest);

                    break;
                }
            case Arm64Mnemonic.BIC:
            case Arm64Mnemonic.BICS:
            case Arm64Mnemonic.ORN:
            case Arm64Mnemonic.EON:
                {
                    var temp = new Register(null, "TEMP");
                    Add(address, OpCode.Not, temp, ApplyFinalShiftOrExtend(ConvertOperand(instruction, 2), 3));
                    var opCode = instruction.Mnemonic switch
                    {
                        Arm64Mnemonic.ORN => OpCode.Or,
                        Arm64Mnemonic.EON => OpCode.Xor,
                        _ => OpCode.And
                    };
                    var dest = IsReg31(instruction.Op0Reg) ? new Register(null, "TEMP") : ConvertOperand(instruction, 0);
                    Add(address, opCode, dest, ConvertOperand(instruction, 1), temp);

                    if (instruction.Mnemonic == Arm64Mnemonic.BICS)
                        EmitResultFlags(dest);

                    break;
                }
            case Arm64Mnemonic.CCMP:
            case Arm64Mnemonic.CCMN:
            case Arm64Mnemonic.FCCMP:
            case Arm64Mnemonic.FCCMPE:
                {
                    // if cond holds the flags come from the comparison, else straight from the nzcv immediate
                    var inverse = new Register(null, "TEMPCSEL");
                    Add(address, OpCode.Not, inverse, EmitCondition(instruction.FinalOpConditionCode));
                    Add(address, OpCode.ConditionalJump, Imm(address + 1), inverse);

                    var op1 = ConvertOperand(instruction, 1);
                    if (instruction.Mnemonic == Arm64Mnemonic.CCMN)
                    {
                        var negated = new Register(null, "TEMP");
                        Add(address, OpCode.Negate, negated, op1);
                        op1 = negated;
                    }

                    EmitCompareFlags(ConvertOperand(instruction, 0), op1);
                    Add(address, OpCode.Jump, Imm(address + 2));

                    var nzcv = instruction.Op2Imm;
                    Add(address + 1, OpCode.Move, flagN, Imm((nzcv >> 3) & 1));
                    Add(address + 1, OpCode.Move, flagZ, Imm((nzcv >> 2) & 1));
                    Add(address + 1, OpCode.Move, flagC, Imm((nzcv >> 1) & 1));
                    Add(address + 1, OpCode.Move, flagV, Imm(nzcv & 1));

                    Add(address + 2, OpCode.Nop);
                    break;
                }
            case Arm64Mnemonic.NEG:
                Add(address, OpCode.Negate, ConvertOperand(instruction, 0), ApplyFinalShiftOrExtend(ConvertOperand(instruction, 1), 2));
                break;
            case Arm64Mnemonic.FNEG:
                {
                    var negLanes = Arm64SimdLanes ? ArrangementFloatLanes(instruction.Op0Arrangement) : 0;
                    if (negLanes > 0)
                    {
                        for (var lane = 0; lane < negLanes; lane++)
                            Add(address, OpCode.Negate, LaneReg(instruction.Op0Reg, lane), LaneReg(instruction.Op1Reg, lane)).NativeFloatBits = 32;
                    }
                    else
                    {
                        Add(address, OpCode.Negate, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1)).NativeFloatBits = RegisterFloatBits(instruction.Op0Reg);
                    }
                    break;
                }
            case Arm64Mnemonic.LSL:
            case Arm64Mnemonic.LSLV:
            case Arm64Mnemonic.SHL:
                Add(address, OpCode.ShiftLeft, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1), ConvertOperand(instruction, 2))
                    .NativeOperandBits = NativeBits(instruction);
                break;
            case Arm64Mnemonic.LSR:
            case Arm64Mnemonic.LSRV:
            case Arm64Mnemonic.USHR:
                Add(address, UnsignedShiftRight ? OpCode.ShiftRightUnsigned : OpCode.ShiftRight, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1), ConvertOperand(instruction, 2))
                    .NativeOperandBits = NativeBits(instruction);
                break;
            case Arm64Mnemonic.ASR:
            case Arm64Mnemonic.ASRV:
            case Arm64Mnemonic.SSHR:
                Add(address, OpCode.ShiftRight, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1), ConvertOperand(instruction, 2))
                    .NativeOperandBits = NativeBits(instruction);
                break;
            case Arm64Mnemonic.ROR:
            case Arm64Mnemonic.RORV:
                {
                    var dest = ConvertOperand(instruction, 0);
                    var src = ConvertOperand(instruction, 1);
                    var shift = ConvertOperand(instruction, 2);
                    var regSize = instruction.Op0Reg is >= Arm64Register.X0 and <= Arm64Register.X31 ? 64 : 32;
                    var bits = NativeBits(instruction);
                    var temp1 = new Register(null, "TEMP");
                    var temp2 = new Register(null, "TEMP2");
                    Add(address, UnsignedShiftRight ? OpCode.ShiftRightUnsigned : OpCode.ShiftRight, temp1, src, shift).NativeOperandBits = bits;
                    if (shift is Immediate immShift)
                    {
                        Add(address, OpCode.ShiftLeft, temp2, src, Imm((regSize - immShift.Value) & (regSize - 1))).NativeOperandBits = bits;
                    }
                    else
                    {
                        var invShift = new Register(null, "TEMP3");
                        Add(address, OpCode.Subtract, invShift, Imm(regSize), shift);
                        Add(address, OpCode.ShiftLeft, temp2, src, invShift).NativeOperandBits = bits;
                    }
                    Add(address, OpCode.Or, dest, temp1, temp2);
                    break;
                }
            case Arm64Mnemonic.UBFX:
            case Arm64Mnemonic.SBFX:
                {
                    // dest = (src >> lsb) & ((1 << width) - 1)
                    var dest = ConvertOperand(instruction, 0);
                    var isUnsigned = instruction.Mnemonic == Arm64Mnemonic.UBFX;
                    var shiftOp = isUnsigned && UnsignedShiftRight ? OpCode.ShiftRightUnsigned : OpCode.ShiftRight;
                    Add(address, shiftOp, dest, ConvertOperand(instruction, 1), Imm(instruction.Op2Imm))
                        .NativeOperandBits = NativeBits(instruction);
                    var width = (int)instruction.Op3Imm;
                    var mask = width >= 64 ? -1L : (1L << width) - 1;
                    Add(address, OpCode.And, dest, dest, Imm(mask));
                    break;
                }
            case Arm64Mnemonic.UBFIZ:
            case Arm64Mnemonic.SBFIZ:
                {
                    // dest = (src & ((1 << width) - 1)) << shift
                    var dest = ConvertOperand(instruction, 0);
                    var temp = new Register(null, "TEMP");
                    var width = (int)instruction.Op3Imm;
                    var mask = width >= 64 ? -1L : (1L << width) - 1;
                    Add(address, OpCode.And, temp, ConvertOperand(instruction, 1), Imm(mask));
                    Add(address, OpCode.ShiftLeft, dest, temp, Imm(instruction.Op2Imm))
                        .NativeOperandBits = NativeBits(instruction);
                    break;
                }
            case Arm64Mnemonic.BFC:
                {
                    // dest = dest & ~(((1 << width) - 1) << lsb)
                    var dest = ConvertOperand(instruction, 0);
                    var lsb = (int)instruction.Op1Imm;
                    var width = (int)instruction.Op2Imm;
                    var mask = width >= 64 ? 0L : ~(((1L << width) - 1) << lsb);
                    Add(address, OpCode.And, dest, dest, Imm(mask));
                    break;
                }
            case Arm64Mnemonic.BFI:
                {
                    // dest = (dest & ~(((1 << width) - 1) << lsb)) | ((src & ((1 << width) - 1)) << lsb)
                    var dest = ConvertOperand(instruction, 0);
                    var src = ConvertOperand(instruction, 1);
                    var lsb = (int)instruction.Op2Imm;
                    var width = (int)instruction.Op3Imm;
                    var lowMask = width >= 64 ? -1L : (1L << width) - 1;
                    var clearMask = width >= 64 ? 0L : ~(lowMask << lsb);
                    var temp = new Register(null, "TEMP");
                    Add(address, OpCode.And, temp, src, Imm(lowMask));
                    if (lsb != 0)
                        Add(address, OpCode.ShiftLeft, temp, temp, Imm(lsb)).NativeOperandBits = NativeBits(instruction);
                    Add(address, OpCode.And, dest, dest, Imm(clearMask));
                    Add(address, OpCode.Or, dest, dest, temp);
                    break;
                }
            case Arm64Mnemonic.BFXIL:
                {
                    // dest = (dest & ~((1 << width) - 1)) | ((src >> lsb) & ((1 << width) - 1))
                    var dest = ConvertOperand(instruction, 0);
                    var src = ConvertOperand(instruction, 1);
                    var lsb = (int)instruction.Op2Imm;
                    var width = (int)instruction.Op3Imm;
                    var lowMask = width >= 64 ? -1L : (1L << width) - 1;
                    var temp = new Register(null, "TEMP");
                    if (lsb != 0)
                    {
                        Add(address, UnsignedShiftRight ? OpCode.ShiftRightUnsigned : OpCode.ShiftRight, temp, src, Imm(lsb))
                            .NativeOperandBits = NativeBits(instruction);
                        Add(address, OpCode.And, temp, temp, Imm(lowMask));
                    }
                    else
                    {
                        Add(address, OpCode.And, temp, src, Imm(lowMask));
                    }
                    Add(address, OpCode.And, dest, dest, Imm(~lowMask));
                    Add(address, OpCode.Or, dest, dest, temp);
                    break;
                }
            case Arm64Mnemonic.UBFM:
            case Arm64Mnemonic.SBFM:
            case Arm64Mnemonic.BFM:
                {
                    // General bitfield move fallback when not decoded as alias
                    var dest = ConvertOperand(instruction, 0);
                    var src = ConvertOperand(instruction, 1);
                    var immr = (int)instruction.Op2Imm;
                    var imms = (int)instruction.Op3Imm;
                    var regSize = instruction.Op0Reg is >= Arm64Register.X0 and <= Arm64Register.X31 ? 64 : 32;
                    var bits = NativeBits(instruction);
                    if (imms >= immr)
                    {
                        var width = imms - immr + 1;
                        var mask = width >= 64 ? -1L : (1L << width) - 1;
                        var shiftOp = instruction.Mnemonic == Arm64Mnemonic.SBFM
                            ? OpCode.ShiftRight
                            : (UnsignedShiftRight ? OpCode.ShiftRightUnsigned : OpCode.ShiftRight);
                        Add(address, shiftOp, dest, src, Imm(immr)).NativeOperandBits = bits;
                        Add(address, OpCode.And, dest, dest, Imm(mask));
                    }
                    else
                    {
                        var shift = (regSize - immr) & (regSize - 1);
                        var width = imms + 1;
                        var mask = width >= 64 ? -1L : (1L << width) - 1;
                        var temp = new Register(null, "TEMP");
                        Add(address, OpCode.And, temp, src, Imm(mask));
                        Add(address, OpCode.ShiftLeft, dest, temp, Imm(shift)).NativeOperandBits = bits;
                    }
                    break;
                }
            case Arm64Mnemonic.SMULL:
            case Arm64Mnemonic.UMULL:
                Add(address, OpCode.Multiply, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1), ConvertOperand(instruction, 2))
                    .SignedWideningMultiply = instruction.Mnemonic == Arm64Mnemonic.SMULL;
                break;
            case Arm64Mnemonic.MUL:
            case Arm64Mnemonic.SMULH:
            case Arm64Mnemonic.UMULH:
                Add(address, OpCode.Multiply, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1), ConvertOperand(instruction, 2));
                break;
            case Arm64Mnemonic.FMUL:
            case Arm64Mnemonic.FMULX:
                {
                    var mulLanes = Arm64SimdLanes ? ArrangementFloatLanes(instruction.Op0Arrangement) : 0;
                    if (mulLanes > 0)
                    {
                        for (var lane = 0; lane < mulLanes; lane++)
                        {
                            var rhs = instruction.Op2Kind == Arm64OperandKind.VectorRegisterElement
                                ? ConvertOperand(instruction, 2)
                                : LaneReg(instruction.Op2Reg, lane);
                            Add(address, OpCode.Multiply, LaneReg(instruction.Op0Reg, lane), LaneReg(instruction.Op1Reg, lane), rhs).NativeFloatBits = 32;
                        }
                    }
                    else
                    {
                        Add(address, OpCode.Multiply, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1), ConvertOperand(instruction, 2))
                            .NativeFloatBits = RegisterFloatBits(instruction.Op0Reg);
                    }
                    break;
                }
            case Arm64Mnemonic.MNEG:
            case Arm64Mnemonic.SMNEGL:
            case Arm64Mnemonic.UMNEGL:
            case Arm64Mnemonic.FNMUL:
                {
                    var dest = ConvertOperand(instruction, 0);
                    var fBits = instruction.Mnemonic == Arm64Mnemonic.FNMUL ? RegisterFloatBits(instruction.Op0Reg) : (byte)0;
                    Add(address, OpCode.Multiply, dest, ConvertOperand(instruction, 1), ConvertOperand(instruction, 2)).NativeFloatBits = fBits;
                    Add(address, OpCode.Negate, dest, dest).NativeFloatBits = fBits;
                    break;
                }
            case Arm64Mnemonic.MADD:
            case Arm64Mnemonic.MSUB:
            case Arm64Mnemonic.SMADDL:
            case Arm64Mnemonic.UMADDL:
            case Arm64Mnemonic.SMSUBL:
            case Arm64Mnemonic.UMSUBL:
            case Arm64Mnemonic.FMADD:
            case Arm64Mnemonic.FMSUB:
            case Arm64Mnemonic.FNMADD:
            case Arm64Mnemonic.FNMSUB:
                {
                    // rd = +/- ra +/- rn * rm
                    var isAdd = instruction.Mnemonic is Arm64Mnemonic.MADD or Arm64Mnemonic.SMADDL or Arm64Mnemonic.UMADDL or Arm64Mnemonic.FMADD or Arm64Mnemonic.FNMADD;
                    var isNegated = instruction.Mnemonic is Arm64Mnemonic.FNMADD or Arm64Mnemonic.FNMSUB;
                    var isFloatMac = instruction.Mnemonic is Arm64Mnemonic.FMADD or Arm64Mnemonic.FMSUB or Arm64Mnemonic.FNMADD or Arm64Mnemonic.FNMSUB;
                    var fBits = isFloatMac ? RegisterFloatBits(instruction.Op0Reg) : (byte)0;
                    var dest = ConvertOperand(instruction, 0);
                    var temp = new Register(null, "TEMP");
                    Add(address, OpCode.Multiply, temp, ConvertOperand(instruction, 1), ConvertOperand(instruction, 2)).NativeFloatBits = fBits;
                    Add(address, isAdd ? OpCode.Add : OpCode.Subtract, dest, ConvertOperand(instruction, 3), temp).NativeFloatBits = fBits;
                    if (isNegated)
                        Add(address, OpCode.Negate, dest, dest).NativeFloatBits = fBits;
                    break;
                }
            case Arm64Mnemonic.EXTR:
                {
                    // dest = (rn:rm) >> lsb
                    var dest = ConvertOperand(instruction, 0);
                    var lsb = instruction.Op3Imm;

                    if (lsb == 0)
                    {
                        Add(address, OpCode.Move, dest, ConvertOperand(instruction, 2));
                        break;
                    }

                    var regSize = instruction.Op0Reg is >= Arm64Register.X0 and <= Arm64Register.X31 ? 64 : 32;
                    var bits = NativeBits(instruction);
                    var temp = new Register(null, "TEMP");
                    var temp2 = new Register(null, "TEMP2");
                    Add(address, UnsignedShiftRight ? OpCode.ShiftRightUnsigned : OpCode.ShiftRight, temp, ConvertOperand(instruction, 2), Imm(lsb)).NativeOperandBits = bits;
                    Add(address, OpCode.ShiftLeft, temp2, ConvertOperand(instruction, 1), Imm(regSize - lsb)).NativeOperandBits = bits;
                    Add(address, OpCode.Or, dest, temp, temp2);
                    break;
                }
            case Arm64Mnemonic.UDIV:
                Add(address, OpCode.ArmUnsignedDivide, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1), ConvertOperand(instruction, 2))
                    .NativeOperandBits = instruction.Op0Reg is >= Arm64Register.X0 and <= Arm64Register.X31 ? 64 : 32;
                break;
            case Arm64Mnemonic.SDIV:
                Add(address, OpCode.Divide, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1), ConvertOperand(instruction, 2));
                break;
            case Arm64Mnemonic.FDIV:
                {
                    var divLanes = Arm64SimdLanes ? ArrangementFloatLanes(instruction.Op0Arrangement) : 0;
                    if (divLanes > 0)
                    {
                        for (var lane = 0; lane < divLanes; lane++)
                            Add(address, OpCode.Divide, LaneReg(instruction.Op0Reg, lane), LaneReg(instruction.Op1Reg, lane), LaneReg(instruction.Op2Reg, lane)).NativeFloatBits = 32;
                    }
                    else
                    {
                        Add(address, OpCode.Divide, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1), ConvertOperand(instruction, 2))
                            .NativeFloatBits = RegisterFloatBits(instruction.Op0Reg);
                    }
                    break;
                }
            case Arm64Mnemonic.FADD:
                {
                    var addLanes = Arm64SimdLanes ? ArrangementFloatLanes(instruction.Op0Arrangement) : 0;
                    if (addLanes > 0)
                    {
                        for (var lane = 0; lane < addLanes; lane++)
                            Add(address, OpCode.Add, LaneReg(instruction.Op0Reg, lane), LaneReg(instruction.Op1Reg, lane), LaneReg(instruction.Op2Reg, lane)).NativeFloatBits = 32;
                    }
                    else
                    {
                        Add(address, OpCode.Add, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1), ConvertOperand(instruction, 2))
                            .NativeFloatBits = RegisterFloatBits(instruction.Op0Reg);
                    }
                    break;
                }
            case Arm64Mnemonic.FADDP:
                if (instruction.Op2Kind != Arm64OperandKind.None)
                    Add(address, OpCode.Add, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1), ConvertOperand(instruction, 2))
                        .NativeFloatBits = RegisterFloatBits(instruction.Op0Reg);
                else if (Arm64SimdLanes && instruction.Op1Kind == Arm64OperandKind.Register && instruction.Op1Arrangement == Arm64ArrangementSpecifier.TwoS)
                    Add(address, OpCode.Add, ConvertOperand(instruction, 0), LaneReg(instruction.Op1Reg, 0), LaneReg(instruction.Op1Reg, 1))
                        .NativeFloatBits = 32;
                else
                    Add(address, OpCode.Move, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1))
                        .NativeFloatBits = RegisterFloatBits(instruction.Op0Reg);
                break;
            case Arm64Mnemonic.FSUB:
                {
                    var subLanes = Arm64SimdLanes ? ArrangementFloatLanes(instruction.Op0Arrangement) : 0;
                    if (subLanes > 0)
                    {
                        for (var lane = 0; lane < subLanes; lane++)
                            Add(address, OpCode.Subtract, LaneReg(instruction.Op0Reg, lane), LaneReg(instruction.Op1Reg, lane), LaneReg(instruction.Op2Reg, lane)).NativeFloatBits = 32;
                    }
                    else
                    {
                        Add(address, OpCode.Subtract, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1), ConvertOperand(instruction, 2))
                            .NativeFloatBits = RegisterFloatBits(instruction.Op0Reg);
                    }
                    break;
                }
            case Arm64Mnemonic.FMIN:
            case Arm64Mnemonic.FMINNM:
            case Arm64Mnemonic.FMAX:
            case Arm64Mnemonic.FMAXNM:
                {
                    var fBits = RegisterFloatBits(instruction.Op0Reg);
                    var dest = ConvertOperand(instruction, 0);
                    var a = ConvertOperand(instruction, 1);
                    var b = ConvertOperand(instruction, 2);
                    var isMin = instruction.Mnemonic is Arm64Mnemonic.FMIN or Arm64Mnemonic.FMINNM;
                    var cond = new Register(null, "TEMP");
                    Add(address, isMin ? OpCode.CheckLess : OpCode.CheckGreater, cond, a, b).NativeFloatBits = fBits;
                    Add(address, OpCode.Not, cond, cond);
                    Add(address, OpCode.ConditionalJump, Imm(address + 1), cond);
                    Add(address, OpCode.Move, dest, a).NativeFloatBits = fBits;
                    Add(address, OpCode.Jump, Imm(address + 2));
                    Add(address + 1, OpCode.Move, dest, b).NativeFloatBits = fBits;
                    Add(address + 2, OpCode.Nop);
                    break;
                }
            case Arm64Mnemonic.FABD:
                {
                    var fBits = RegisterFloatBits(instruction.Op0Reg);
                    var dest = ConvertOperand(instruction, 0);
                    var diff = new Register(null, "TEMP");
                    var cond = new Register(null, "TEMP2");
                    Add(address, OpCode.Subtract, diff, ConvertOperand(instruction, 1), ConvertOperand(instruction, 2)).NativeFloatBits = fBits;
                    Add(address, OpCode.CheckLess, cond, diff, Imm(0)).NativeFloatBits = fBits;
                    Add(address, OpCode.Not, cond, cond);
                    Add(address, OpCode.ConditionalJump, Imm(address + 1), cond);
                    Add(address, OpCode.Negate, dest, diff).NativeFloatBits = fBits;
                    Add(address, OpCode.Jump, Imm(address + 2));
                    Add(address + 1, OpCode.Move, dest, diff).NativeFloatBits = fBits;
                    Add(address + 2, OpCode.Nop);
                    break;
                }
            case Arm64Mnemonic.BL:
                if (!TryEmitNoReturnCall(instruction.BranchTarget))
                    AddCallAt(instruction.BranchTarget);
                ClearCallerSavedTracked();
                break;
            case Arm64Mnemonic.BLR:
            case Arm64Mnemonic.BLRAA:
            case Arm64Mnemonic.BLRAAZ:
            case Arm64Mnemonic.BLRAB:
            case Arm64Mnemonic.BLRABZ:
                {
                    var call = Add(address, OpCode.IndirectCall, ConvertOperand(instruction, 0), new Register(null, "X0") /* return value */);
                    call.AddOperands(CallingConventions.ResolveForUnmanaged(context.AppContext, address));
                    // Keep a separate SSA definition at the call boundary until Invoke's return type is known.
                    TrackPossibleFloatReturn(call);
                    ClearCallerSavedTracked();
                    break;
                }
            case Arm64Mnemonic.BR:
            case Arm64Mnemonic.BRAA:
            case Arm64Mnemonic.BRAAZ:
            case Arm64Mnemonic.BRAB:
            case Arm64Mnemonic.BRABZ:
                {
                    if (switchTables.TryGetValue(address, out var sw))
                    {
                        var indexOp = new Register(null, sw.IndexReg);
                        for (var i = 0; i < sw.Targets.Length; i++)
                        {
                            var cond = new Register(null, "TEMPCOND");
                            Add(address, OpCode.CheckEqual, cond, indexOp, Imm(i));
                            Add(address, OpCode.ConditionalJump, Imm(sw.Targets[i]), cond);
                        }
                        if (sw.DefaultTarget != 0)
                            Add(address, OpCode.Jump, Imm(sw.DefaultTarget));
                        break;
                    }

                    // tail call or jump table, either way it leaves the method
                    var jump = Add(address, OpCode.IndirectJump, ConvertOperand(instruction, 0), new Register(null, "X0") /* return value */);
                    jump.AddOperands(CallingConventions.ResolveForUnmanaged(context.AppContext, address, isTailCall: true));
                    break;
                }
            case Arm64Mnemonic.B:
            case Arm64Mnemonic.BC:
                {
                    var target = instruction.Mnemonic == Arm64Mnemonic.B ? instruction.BranchTarget : instruction.Op0PcRelImm;

                    if (instruction.MnemonicConditionCode != Arm64ConditionCode.NONE
                        && instruction.MnemonicConditionCode != Arm64ConditionCode.AL
                        && instruction.MnemonicConditionCode != Arm64ConditionCode.NV)
                    {
                        Add(address, OpCode.ConditionalJump, Imm(target), EmitCondition(instruction.MnemonicConditionCode));
                        break;
                    }

                    if (target < context.UnderlyingPointer || target >= context.UnderlyingPointer + (ulong)context.RawBytes.Length)
                    {
                        // unconditional branch out of the method is either a no-return throw/abort or a tail call
                        if (!TryEmitNoReturnCall(target))
                        {
                            AddCallAt(target);
                            AddReturn();
                        }
                    }
                    else
                    {
                        Add(address, OpCode.Jump, Imm(target));
                    }

                    break;
                }
            case Arm64Mnemonic.RET:
            case Arm64Mnemonic.RETAA:
            case Arm64Mnemonic.RETAB:
                AddReturn();
                break;
            case Arm64Mnemonic.CBZ:
            case Arm64Mnemonic.CBNZ:
                {
                    var target = (ulong)((long)address + instruction.Op1Imm);
                    var temp = new Register(null, "TEMP");

                    var cmpOp = instruction.Mnemonic == Arm64Mnemonic.CBNZ
                        ? OpCode.CheckNotEqual
                        : OpCode.CheckEqual;
                    Add(address, cmpOp, temp, ConvertOperand(instruction, 0), Imm(0));

                    Add(address, OpCode.ConditionalJump, Imm(target), temp);
                    break;
                }
            case Arm64Mnemonic.TBZ:
            case Arm64Mnemonic.TBNZ:
                {
                    var target = (ulong)((long)address + instruction.Op2Imm);
                    var temp = new Register(null, "TEMP");

                    Add(address, OpCode.And, temp, ConvertOperand(instruction, 0), Imm(1L << (int)instruction.Op1Imm));
                    var cmpOp = instruction.Mnemonic == Arm64Mnemonic.TBNZ
                        ? OpCode.CheckNotEqual
                        : OpCode.CheckEqual;
                    Add(address, cmpOp, temp, temp, Imm(0));

                    Add(address, OpCode.ConditionalJump, Imm(target), temp);
                    break;
                }
            case Arm64Mnemonic.CSEL:
                EmitConditionalAssign(instruction.FinalOpConditionCode,
                    () => Add(address, OpCode.Move, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1)),
                    falseAddress => Add(falseAddress, OpCode.Move, ConvertOperand(instruction, 0), ConvertOperand(instruction, 2)));
                break;
            case Arm64Mnemonic.FCSEL:
                {
                    var fBits = RegisterFloatBits(instruction.Op0Reg);
                    EmitConditionalAssign(instruction.FinalOpConditionCode,
                        () => Add(address, OpCode.Move, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1)).NativeFloatBits = fBits,
                        falseAddress => Add(falseAddress, OpCode.Move, ConvertOperand(instruction, 0), ConvertOperand(instruction, 2)).NativeFloatBits = fBits);
                    break;
                }
            case Arm64Mnemonic.CSINC:
                EmitConditionalAssign(instruction.FinalOpConditionCode,
                    () => Add(address, OpCode.Move, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1)),
                    falseAddress => Add(falseAddress, OpCode.Add, ConvertOperand(instruction, 0), ConvertOperand(instruction, 2), Imm(1)));
                break;
            case Arm64Mnemonic.CSINV:
                EmitConditionalAssign(instruction.FinalOpConditionCode,
                    () => Add(address, OpCode.Move, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1)),
                    falseAddress => Add(falseAddress, OpCode.Not, ConvertOperand(instruction, 0), ConvertOperand(instruction, 2)));
                break;
            case Arm64Mnemonic.CSNEG:
                EmitConditionalAssign(instruction.FinalOpConditionCode,
                    () => Add(address, OpCode.Move, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1)),
                    falseAddress => Add(falseAddress, OpCode.Negate, ConvertOperand(instruction, 0), ConvertOperand(instruction, 2)));
                break;
            case Arm64Mnemonic.CSET:
                Add(address, OpCode.Move, ConvertOperand(instruction, 0), EmitCondition(instruction.FinalOpConditionCode));
                break;
            case Arm64Mnemonic.CSETM:
                EmitConditionalAssign(instruction.FinalOpConditionCode,
                    () => Add(address, OpCode.Move, ConvertOperand(instruction, 0), Imm(-1L)),
                    falseAddress => Add(falseAddress, OpCode.Move, ConvertOperand(instruction, 0), Imm(0)));
                break;
            case Arm64Mnemonic.CINC:
                EmitConditionalAssign(instruction.FinalOpConditionCode,
                    () => Add(address, OpCode.Add, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1), Imm(1)),
                    falseAddress => Add(falseAddress, OpCode.Move, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1)));
                break;
            case Arm64Mnemonic.CINV:
                EmitConditionalAssign(instruction.FinalOpConditionCode,
                    () => Add(address, OpCode.Not, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1)),
                    falseAddress => Add(falseAddress, OpCode.Move, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1)));
                break;
            case Arm64Mnemonic.CNEG:
                EmitConditionalAssign(instruction.FinalOpConditionCode,
                    () => Add(address, OpCode.Negate, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1)),
                    falseAddress => Add(falseAddress, OpCode.Move, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1)));
                break;
            case Arm64Mnemonic.NOP:
            // pointer auth, memory barriers, prefetch and branch target hints are meaningless for analysis but might be jump targets
            case Arm64Mnemonic.BTI:
            case Arm64Mnemonic.BTI_C:
            case Arm64Mnemonic.BTI_J:
            case Arm64Mnemonic.BTI_JC:
            case Arm64Mnemonic.PACIA:
            case Arm64Mnemonic.PACIB:
            case Arm64Mnemonic.PACDA:
            case Arm64Mnemonic.PACDB:
            case Arm64Mnemonic.PACIA1716:
            case Arm64Mnemonic.PACIB1716:
            case Arm64Mnemonic.PACIASP:
            case Arm64Mnemonic.PACIBSP:
            case Arm64Mnemonic.PACIAZ:
            case Arm64Mnemonic.PACIBZ:
            case Arm64Mnemonic.PACIZA:
            case Arm64Mnemonic.PACIZB:
            case Arm64Mnemonic.PACDZA:
            case Arm64Mnemonic.PACDZB:
            case Arm64Mnemonic.AUTIA:
            case Arm64Mnemonic.AUTIB:
            case Arm64Mnemonic.AUTDA:
            case Arm64Mnemonic.AUTDB:
            case Arm64Mnemonic.AUTIA1716:
            case Arm64Mnemonic.AUTIB1716:
            case Arm64Mnemonic.AUTIASP:
            case Arm64Mnemonic.AUTIBSP:
            case Arm64Mnemonic.AUTIAZ:
            case Arm64Mnemonic.AUTIBZ:
            case Arm64Mnemonic.AUTIZA:
            case Arm64Mnemonic.AUTIZB:
            case Arm64Mnemonic.AUTDZA:
            case Arm64Mnemonic.AUTDZB:
            case Arm64Mnemonic.XPACD:
            case Arm64Mnemonic.XPACI:
            case Arm64Mnemonic.XPACLRI:
            case Arm64Mnemonic.DMB:
            case Arm64Mnemonic.DSB:
            case Arm64Mnemonic.ISB:
            case Arm64Mnemonic.PRFM:
            case Arm64Mnemonic.PRFUM:
            case Arm64Mnemonic.CLREX:
            case Arm64Mnemonic.YIELD:
            case Arm64Mnemonic.HINT:
                Add(address, OpCode.Nop);
                break;
            case Arm64Mnemonic.BRK:
            case Arm64Mnemonic.UDF:
                Add(address, OpCode.Interrupt);
                break;
            case Arm64Mnemonic.MRS:
                // system register read (thread pointer etc), value is opaque to analysis
                Add(address, OpCode.Move, ConvertOperand(instruction, 0), new Register(null, "SYSREG"));
                break;

            // --- NEON Vector Permutations: EXT / ZIP1 / ZIP2 / UZP1 / UZP2 / TRN1 / TRN2 ---
            case Arm64Mnemonic.EXT:
                {
                    var is16B = instruction.Op0Arrangement == Arm64ArrangementSpecifier.SixteenB;
                    var lanes = is16B ? 4 : 2;
                    var byteShift = instruction.Op3Kind == Arm64OperandKind.Immediate ? (int)instruction.Op3Imm : -1;
                    if (Arm64SimdLanes && byteShift >= 0 && (byteShift & 3) == 0 && byteShift < lanes * 4)
                    {
                        var shiftLanes = byteShift / 4;
                        var srcOps = new IOperand[lanes];
                        for (var l = 0; l < lanes; l++)
                        {
                            var idx = l + shiftLanes;
                            srcOps[l] = idx < lanes
                                ? LaneReg(instruction.Op1Reg, idx)
                                : LaneReg(instruction.Op2Reg, idx - lanes);
                        }

                        var alias = instruction.Op0Reg == instruction.Op1Reg || instruction.Op0Reg == instruction.Op2Reg;
                        if (alias)
                        {
                            var tmps = new Register[lanes];
                            for (var l = 0; l < lanes; l++)
                            {
                                tmps[l] = new Register(null, $"SIMD_EXT_{l}");
                                Add(address, OpCode.Move, tmps[l], srcOps[l]).NativeFloatBits = 32;
                            }
                            for (var l = 0; l < lanes; l++)
                                Add(address, OpCode.Move, LaneReg(instruction.Op0Reg, l), tmps[l]).NativeFloatBits = 32;
                        }
                        else
                        {
                            for (var l = 0; l < lanes; l++)
                                Add(address, OpCode.Move, LaneReg(instruction.Op0Reg, l), srcOps[l]).NativeFloatBits = 32;
                        }
                    }
                    else
                    {
                        Add(address, OpCode.Move, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1));
                    }
                    break;
                }

            case Arm64Mnemonic.ZIP1:
            case Arm64Mnemonic.ZIP2:
            case Arm64Mnemonic.UZP1:
            case Arm64Mnemonic.UZP2:
            case Arm64Mnemonic.TRN1:
            case Arm64Mnemonic.TRN2:
                {
                    var arr = instruction.Op0Arrangement;
                    var lanes = ArrangementFloatLanes(arr);
                    if (Arm64SimdLanes && (lanes is 2 or 4 || arr == Arm64ArrangementSpecifier.TwoD))
                    {
                        IOperand[] srcOps;
                        if (arr == Arm64ArrangementSpecifier.TwoD)
                        {
                            // 2D zip/uzp/trn permutes pairs of 64-bit halves (lanes 0..1 and 2..3)
                            var hi = instruction.Mnemonic is Arm64Mnemonic.ZIP2 or Arm64Mnemonic.UZP2 or Arm64Mnemonic.TRN2;
                            var baseLane = hi ? 2 : 0;
                            srcOps =
                            [
                                LaneReg(instruction.Op1Reg, baseLane),
                                LaneReg(instruction.Op1Reg, baseLane + 1),
                                LaneReg(instruction.Op2Reg, baseLane),
                                LaneReg(instruction.Op2Reg, baseLane + 1),
                            ];
                            lanes = 4;
                        }
                        else if (lanes == 2)
                        {
                            var idx = instruction.Mnemonic is Arm64Mnemonic.ZIP2 or Arm64Mnemonic.UZP2 or Arm64Mnemonic.TRN2 ? 1 : 0;
                            srcOps = [LaneReg(instruction.Op1Reg, idx), LaneReg(instruction.Op2Reg, idx)];
                        }
                        else
                        {
                            srcOps = instruction.Mnemonic switch
                            {
                                Arm64Mnemonic.ZIP1 => [LaneReg(instruction.Op1Reg, 0), LaneReg(instruction.Op2Reg, 0), LaneReg(instruction.Op1Reg, 1), LaneReg(instruction.Op2Reg, 1)],
                                Arm64Mnemonic.ZIP2 => [LaneReg(instruction.Op1Reg, 2), LaneReg(instruction.Op2Reg, 2), LaneReg(instruction.Op1Reg, 3), LaneReg(instruction.Op2Reg, 3)],
                                Arm64Mnemonic.UZP1 => [LaneReg(instruction.Op1Reg, 0), LaneReg(instruction.Op1Reg, 2), LaneReg(instruction.Op2Reg, 0), LaneReg(instruction.Op2Reg, 2)],
                                Arm64Mnemonic.UZP2 => [LaneReg(instruction.Op1Reg, 1), LaneReg(instruction.Op1Reg, 3), LaneReg(instruction.Op2Reg, 1), LaneReg(instruction.Op2Reg, 3)],
                                Arm64Mnemonic.TRN1 => [LaneReg(instruction.Op1Reg, 0), LaneReg(instruction.Op2Reg, 0), LaneReg(instruction.Op1Reg, 2), LaneReg(instruction.Op2Reg, 2)],
                                _ /* TRN2 */       => [LaneReg(instruction.Op1Reg, 1), LaneReg(instruction.Op2Reg, 1), LaneReg(instruction.Op1Reg, 3), LaneReg(instruction.Op2Reg, 3)],
                            };
                        }

                        var alias = instruction.Op0Reg == instruction.Op1Reg || instruction.Op0Reg == instruction.Op2Reg;
                        if (alias)
                        {
                            var tmps = new Register[lanes];
                            for (var l = 0; l < lanes; l++)
                            {
                                tmps[l] = new Register(null, $"SIMD_PERM_{l}");
                                Add(address, OpCode.Move, tmps[l], srcOps[l]).NativeFloatBits = 32;
                            }
                            for (var l = 0; l < lanes; l++)
                                Add(address, OpCode.Move, LaneReg(instruction.Op0Reg, l), tmps[l]).NativeFloatBits = 32;
                        }
                        else
                        {
                            for (var l = 0; l < lanes; l++)
                                Add(address, OpCode.Move, LaneReg(instruction.Op0Reg, l), srcOps[l]).NativeFloatBits = 32;
                        }
                    }
                    else
                    {
                        Add(address, OpCode.Move, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1));
                    }
                    break;
                }

            // --- NEON Vector Float & Integer Comparisons ---
            case Arm64Mnemonic.FCMGT:
            case Arm64Mnemonic.FCMGE:
            case Arm64Mnemonic.FCMEQ:
            case Arm64Mnemonic.FCMLT:
            case Arm64Mnemonic.FCMLE:
            case Arm64Mnemonic.CMHS:
            case Arm64Mnemonic.CMHI:
            case Arm64Mnemonic.CMGT:
            case Arm64Mnemonic.CMGE:
            case Arm64Mnemonic.CMEQ:
            case Arm64Mnemonic.CMLT:
            case Arm64Mnemonic.CMLE:
            case Arm64Mnemonic.CMTST:
                {
                    var cmpOp = instruction.Mnemonic switch
                    {
                        Arm64Mnemonic.FCMGT or Arm64Mnemonic.CMGT or Arm64Mnemonic.CMHI => OpCode.CheckGreater,
                        Arm64Mnemonic.FCMGE or Arm64Mnemonic.CMGE or Arm64Mnemonic.CMHS => OpCode.CheckGreaterOrEqual,
                        Arm64Mnemonic.FCMEQ or Arm64Mnemonic.CMEQ => OpCode.CheckEqual,
                        Arm64Mnemonic.FCMLT or Arm64Mnemonic.CMLT => OpCode.CheckLess,
                        Arm64Mnemonic.FCMLE or Arm64Mnemonic.CMLE => OpCode.CheckLessOrEqual,
                        _ /* CMTST */ => OpCode.CheckNotEqual,
                    };
                    var isFloatCmp = instruction.Mnemonic is Arm64Mnemonic.FCMGT or Arm64Mnemonic.FCMGE or Arm64Mnemonic.FCMEQ or Arm64Mnemonic.FCMLT or Arm64Mnemonic.FCMLE;
                    var cmpLanes = Arm64SimdLanes ? ArrangementFloatLanes(instruction.Op0Arrangement) : 0;
                    if (cmpLanes > 0)
                    {
                        var alias = instruction.Op0Reg == instruction.Op1Reg || (instruction.Op2Kind == Arm64OperandKind.Register && instruction.Op0Reg == instruction.Op2Reg);
                        var tmps = alias ? new Register[cmpLanes] : null;
                        for (var l = 0; l < cmpLanes; l++)
                        {
                            IOperand rhs = instruction.Op2Kind == Arm64OperandKind.Register
                                ? LaneReg(instruction.Op2Reg, l)
                                : (isFloatCmp ? (IOperand)new FloatLiteral(0f) : Imm(0));
                            var dst = alias ? (tmps![l] = new Register(null, $"SIMD_CMP_{l}")) : LaneReg(instruction.Op0Reg, l);
                            if (instruction.Mnemonic == Arm64Mnemonic.CMTST)
                            {
                                var andTmp = new Register(null, $"SIMD_TST_{l}");
                                Add(address, OpCode.And, andTmp, LaneReg(instruction.Op1Reg, l), rhs);
                                Add(address, OpCode.CheckNotEqual, dst, andTmp, Imm(0));
                            }
                            else
                            {
                                var c = Add(address, cmpOp, dst, LaneReg(instruction.Op1Reg, l), rhs);
                                if (isFloatCmp)
                                    c.NativeFloatBits = 32;
                            }
                        }
                        if (alias)
                        {
                            for (var l = 0; l < cmpLanes; l++)
                                Add(address, OpCode.Move, LaneReg(instruction.Op0Reg, l), tmps![l]);
                        }
                    }
                    else
                    {
                        IOperand rhs = instruction.Op2Kind != Arm64OperandKind.None
                            ? ConvertOperand(instruction, 2)
                            : (isFloatCmp ? (RegisterFloatBits(instruction.Op0Reg) == 64 ? (IOperand)new DoubleLiteral(0d) : new FloatLiteral(0f)) : Imm(0));
                        var c = Add(address, cmpOp, ConvertOperand(instruction, 0), ConvertOperand(instruction, 1), rhs);
                        if (isFloatCmp)
                            c.NativeFloatBits = RegisterFloatBits(instruction.Op0Reg);
                    }
                    if (instruction.Op0Kind == Arm64OperandKind.Register)
                        vectorCompareMaskRegs.Add(NormalizeRegister(instruction.Op0Reg));
                    break;
                }

            // --- NEON Bitwise Select: BSL / BIT / BIF ---
            case Arm64Mnemonic.BSL:
            case Arm64Mnemonic.BIT:
            case Arm64Mnemonic.BIF:
                {
                    var is16B = instruction.Op0Arrangement == Arm64ArrangementSpecifier.SixteenB;
                    var is8B = instruction.Op0Arrangement == Arm64ArrangementSpecifier.EightB;
                    var r0Name = NormalizeRegister(instruction.Op0Reg);
                    var r1Name = NormalizeRegister(instruction.Op1Reg);
                    var r2Name = NormalizeRegister(instruction.Op2Reg);
                    var selLanes = 1;
                    if (Arm64SimdLanes)
                    {
                        if (is16B && (simd4SRegs.Contains(r0Name) || simd4SRegs.Contains(r1Name) || simd4SRegs.Contains(r2Name)))
                            selLanes = 4;
                        else if (is8B && (simd2SRegs.Contains(r0Name) || simd2SRegs.Contains(r1Name) || simd2SRegs.Contains(r2Name)))
                            selLanes = 2;
                    }

                    // BSL Vd, Vn, Vm -> mask=Vd, true=Vn, false=Vm
                    // BIT Vd, Vn, Vm -> mask=Vm, true=Vn, false=Vd
                    // BIF Vd, Vn, Vm -> mask=Vm, true=Vd, false=Vn
                    var maskReg = instruction.Mnemonic == Arm64Mnemonic.BSL ? instruction.Op0Reg : instruction.Op2Reg;
                    var trueReg = instruction.Mnemonic == Arm64Mnemonic.BIF ? instruction.Op0Reg : instruction.Op1Reg;
                    var falseReg = instruction.Mnemonic == Arm64Mnemonic.BSL
                        ? instruction.Op2Reg
                        : instruction.Mnemonic == Arm64Mnemonic.BIT ? instruction.Op0Reg : instruction.Op1Reg;

                    var isCompareMask = vectorCompareMaskRegs.Contains(NormalizeRegister(maskReg));
                    var floatBits = selLanes > 1 ? (byte)32 : RegisterFloatBits(instruction.Op0Reg);

                    // Snapshot mask/true/false lanes to prevent overwriting when Vd aliases mask/true/false
                    for (var l = 0; l < selLanes; l++)
                    {
                        var dst = selLanes > 1 ? LaneReg(instruction.Op0Reg, l) : Reg(instruction.Op0Reg);
                        var maskOp = selLanes > 1 ? LaneReg(maskReg, l) : Reg(maskReg);
                        var trueOp = selLanes > 1 ? LaneReg(trueReg, l) : Reg(trueReg);
                        var falseOp = selLanes > 1 ? LaneReg(falseReg, l) : Reg(falseReg);

                        if (isCompareMask)
                        {
                            // Clean per-lane conditional select using direct Instruction jump targets (no address collisions)
                            var condReg = new Register(null, $"SIMD_SEL_{l}");
                            var falseStart = new Instruction(0, OpCode.Move, dst, falseOp) { NativeFloatBits = floatBits };
                            var joinNop = new Instruction(0, OpCode.Nop);

                            Add(address, OpCode.CheckEqual, condReg, maskOp, Imm(0));
                            Add(address, OpCode.ConditionalJump, falseStart, condReg);
                            Add(address, OpCode.Move, dst, trueOp).NativeFloatBits = floatBits;
                            Add(address, OpCode.Jump, joinNop);

                            falseStart.Index = instructions.Count;
                            addresses.Add(address);
                            instructions.Add(falseStart);

                            joinNop.Index = instructions.Count;
                            addresses.Add(address);
                            instructions.Add(joinNop);
                        }
                        else
                        {
                            var t1 = new Register(null, $"SIMD_BM1_{l}");
                            var t2 = new Register(null, $"SIMD_BM2_{l}");
                            var inv = new Register(null, $"SIMD_BMI_{l}");
                            Add(address, OpCode.And, t1, trueOp, maskOp);
                            Add(address, OpCode.Not, inv, maskOp);
                            Add(address, OpCode.And, t2, falseOp, inv);
                            Add(address, OpCode.Or, dst, t1, t2);
                        }
                    }

                    vectorCompareMaskRegs.Remove(r0Name);
                    break;
                }

            // --- NEON Integer Vector Min/Max: SMAX / SMIN / UMAX / UMIN ---
            case Arm64Mnemonic.SMAX:
            case Arm64Mnemonic.SMIN:
            case Arm64Mnemonic.UMAX:
            case Arm64Mnemonic.UMIN:
                {
                    var isMin = instruction.Mnemonic is Arm64Mnemonic.SMIN or Arm64Mnemonic.UMIN;
                    var mmLanes = Arm64SimdLanes ? ArrangementFloatLanes(instruction.Op0Arrangement) : 0;
                    var count = mmLanes > 0 ? mmLanes : 1;
                    for (var l = 0; l < count; l++)
                    {
                        var dst = mmLanes > 0 ? LaneReg(instruction.Op0Reg, l) : ConvertOperand(instruction, 0);
                        var a = mmLanes > 0 ? LaneReg(instruction.Op1Reg, l) : ConvertOperand(instruction, 1);
                        var b = mmLanes > 0 ? LaneReg(instruction.Op2Reg, l) : ConvertOperand(instruction, 2);
                        var cond = new Register(null, $"SIMD_MM_{l}");
                        var takeB = new Instruction(0, OpCode.Move, dst, b);
                        var doneNop = new Instruction(0, OpCode.Nop);

                        Add(address, isMin ? OpCode.CheckLess : OpCode.CheckGreater, cond, a, b);
                        Add(address, OpCode.Not, cond, cond);
                        Add(address, OpCode.ConditionalJump, takeB, cond);
                        Add(address, OpCode.Move, dst, a);
                        Add(address, OpCode.Jump, doneNop);

                        takeB.Index = instructions.Count;
                        addresses.Add(address);
                        instructions.Add(takeB);

                        doneNop.Index = instructions.Count;
                        addresses.Add(address);
                        instructions.Add(doneNop);
                    }
                    break;
                }

            // --- Raw 32-bit decoder for AdvSIMD instructions not yet decoded by Disarm ---
            case Arm64Mnemonic.UNIMPLEMENTED:
                if (!TryLiftRawUnimplementedArm64(address, context.AppContext.Binary, Add, vectorCompareMaskRegs))
                    Add(address, OpCode.NotImplemented, new StringLiteral($"Instruction {instruction.Mnemonic} not yet implemented."));
                break;

            default:
                Add(address, OpCode.NotImplemented, new StringLiteral($"Instruction {instruction.Mnemonic} not yet implemented."));
                break;
        }

        // Clear vectorCompareMaskRegs on any non-compare write to a vector register
        if (instruction.Op0Kind == Arm64OperandKind.Register
            && instruction.Mnemonic is not (Arm64Mnemonic.FCMGT or Arm64Mnemonic.FCMGE or Arm64Mnemonic.FCMEQ or Arm64Mnemonic.FCMLT or Arm64Mnemonic.FCMLE
                or Arm64Mnemonic.CMHS or Arm64Mnemonic.CMHI or Arm64Mnemonic.CMGT or Arm64Mnemonic.CMGE or Arm64Mnemonic.CMEQ or Arm64Mnemonic.CMLT or Arm64Mnemonic.CMLE or Arm64Mnemonic.CMTST
                or Arm64Mnemonic.UNIMPLEMENTED))
        {
            var writtenName = NormalizeRegister(instruction.Op0Reg);
            if (writtenName.StartsWith("V", StringComparison.Ordinal))
                vectorCompareMaskRegs.Remove(writtenName);
        }

        // any register write invalidates a tracked constant address unless this instruction itself produced one
        if (!preserveTrackedDest && instruction.Op0Kind == Arm64OperandKind.Register)
            adrpOffsets!.Remove(NormalizeRegister(instruction.Op0Reg));
        if (instruction.MemIndexMode != Arm64MemoryIndexMode.Offset && instruction.MemBase != Arm64Register.INVALID)
            adrpOffsets!.Remove(NormalizeRegister(instruction.MemBase));
    }

    private bool TryLiftRawUnimplementedArm64(
        ulong address,
        Il2CppBinary binary,
        Func<ulong, OpCode, List<IOperand>, Instruction> addOp,
        HashSet<string> vectorCompareMaskRegs)
    {
        if (!TryReadArm64Word(binary, address, out var word))
            return false;

        Instruction Emit(OpCode op, params IOperand[] ops) => addOp(address, op, [.. ops]);

        var q = (word >> 30) & 1;
        var rdIdx = (int)(word & 31);
        var rnIdx = (int)((word >> 5) & 31);
        var rdName = "V" + rdIdx;
        var rnName = "V" + rnIdx;

        // 1) REV64 Vd.{8B,16B,4H,8H,2S,4S}, Vn
        if ((word & 0xBF3F_FC00) == 0x0E20_0800)
        {
            var size = (word >> 22) & 3;
            if (Arm64SimdLanes && size == 2)
            {
                var lanes = q == 1 ? 4 : 2;
                var map = lanes == 4 ? new[] { 1, 0, 3, 2 } : new[] { 1, 0 };
                if (rdIdx == rnIdx)
                {
                    var tmps = new Register[lanes];
                    for (var l = 0; l < lanes; l++)
                    {
                        tmps[l] = new Register(null, $"SIMD_REV_{l}");
                        Emit(OpCode.Move, tmps[l], LaneRegByName(rnName, map[l])).NativeFloatBits = 32;
                    }
                    for (var l = 0; l < lanes; l++)
                        Emit(OpCode.Move, LaneRegByName(rdName, l), tmps[l]).NativeFloatBits = 32;
                }
                else
                {
                    for (var l = 0; l < lanes; l++)
                        Emit(OpCode.Move, LaneRegByName(rdName, l), LaneRegByName(rnName, map[l])).NativeFloatBits = 32;
                }
            }
            else
            {
                Emit(OpCode.Move, new Register(null, rdName), new Register(null, rnName));
            }
            vectorCompareMaskRegs.Remove(rdName);
            return true;
        }

        // 2) FNEG Vd.{2S,4S,2D}, Vn
        if ((word & 0xBFBF_FC00) == 0x2EA0_F800)
        {
            var sz = (word >> 22) & 1;
            if (Arm64SimdLanes && sz == 0)
            {
                var lanes = q == 1 ? 4 : 2;
                for (var l = 0; l < lanes; l++)
                    Emit(OpCode.Negate, LaneRegByName(rdName, l), LaneRegByName(rnName, l)).NativeFloatBits = 32;
            }
            else
            {
                Emit(OpCode.Negate, new Register(null, rdName), new Register(null, rnName)).NativeFloatBits = sz == 1 ? (byte)64 : (byte)32;
            }
            vectorCompareMaskRegs.Remove(rdName);
            return true;
        }

        // 3) FABS Vd.{2S,4S,2D}, Vn
        if ((word & 0xBFBF_FC00) == 0x0EA0_F800)
        {
            var sz = (word >> 22) & 1;
            if (Arm64SimdLanes && sz == 0)
            {
                var lanes = q == 1 ? 4 : 2;
                for (var l = 0; l < lanes; l++)
                    Emit(OpCode.Move, LaneRegByName(rdName, l), LaneRegByName(rnName, l)).NativeFloatBits = 32;
            }
            else
            {
                Emit(OpCode.Move, new Register(null, rdName), new Register(null, rnName)).NativeFloatBits = sz == 1 ? (byte)64 : (byte)32;
            }
            vectorCompareMaskRegs.Remove(rdName);
            return true;
        }

        // 4) FCMGE / FCMEQ / FCMGT / FCMLE / FCMLT (vector vs #0.0)
        if ((word & 0x9FBF_CC00) == 0x0EA0_C800)
        {
            var u = (word >> 29) & 1;
            var opcode = (word >> 12) & 0x1F;
            OpCode? cmpOp = (u, opcode) switch
            {
                (0, 0x0C) => OpCode.CheckGreaterOrEqual,
                (0, 0x0D) => OpCode.CheckEqual,
                (0, 0x0E) => OpCode.CheckGreater,
                (1, 0x0C) => OpCode.CheckLessOrEqual,
                (1, 0x0D) => OpCode.CheckLess,
                _ => null
            };
            if (cmpOp != null)
            {
                var sz = (word >> 22) & 1;
                if (Arm64SimdLanes && sz == 0)
                {
                    var lanes = q == 1 ? 4 : 2;
                    for (var l = 0; l < lanes; l++)
                        Emit(cmpOp.Value, LaneRegByName(rdName, l), LaneRegByName(rnName, l), new FloatLiteral(0f)).NativeFloatBits = 32;
                }
                else
                {
                    IOperand zero = sz == 1 ? new DoubleLiteral(0d) : new FloatLiteral(0f);
                    Emit(cmpOp.Value, new Register(null, rdName), new Register(null, rnName), zero).NativeFloatBits = sz == 1 ? (byte)64 : (byte)32;
                }
                vectorCompareMaskRegs.Add(rdName);
                return true;
            }
        }

        // 5) LD1R {Vt.{2S,4S,8B,16B,4H,8H,2D}}, [Xn] (load single element and replicate across lanes)
        if ((word & 0xBFFF_EC00) == 0x0D40_C000)
        {
            var size = (word >> 10) & 3;
            IOperand mem = rnIdx == 31 ? new StackOffset(0) : new MemoryOperand(new Register(null, "X" + rnIdx));
            if (Arm64SimdLanes && size == 2)
            {
                var lanes = q == 1 ? 4 : 2;
                var tmp = new Register(null, "SIMD_LD1R");
                Emit(OpCode.Move, tmp, mem).NativeFloatBits = 32;
                for (var l = 0; l < lanes; l++)
                    Emit(OpCode.Move, LaneRegByName(rdName, l), tmp).NativeFloatBits = 32;
            }
            else
            {
                Emit(OpCode.Move, new Register(null, rdName), mem);
            }
            vectorCompareMaskRegs.Remove(rdName);
            return true;
        }

        // 6) LD1 {Vt.S}[lane], [Xn] (single 32-bit lane load into vector element)
        if ((word & 0xBFFF_EC00) == 0x0D40_8000)
        {
            var sBit = (word >> 12) & 1;
            var lane = (int)((q << 1) | sBit);
            IOperand mem = rnIdx == 31 ? new StackOffset(0) : new MemoryOperand(new Register(null, "X" + rnIdx));
            Emit(OpCode.Move, Arm64SimdLanes ? LaneRegByName(rdName, lane) : new Register(null, rdName), mem).NativeFloatBits = 32;
            vectorCompareMaskRegs.Remove(rdName);
            return true;
        }

        // 7) XTN / XTN2 (narrow integer vector)
        if ((word & 0xBF3F_FC00) == 0x0E21_2800)
        {
            Emit(OpCode.Move, new Register(null, rdName), new Register(null, rnName));
            vectorCompareMaskRegs.Remove(rdName);
            return true;
        }

        // 8) SSHLL / USHLL / SXTL / UXTL (widen integer vector shift left long)
        if ((word & 0x9F80_FC00) == 0x0F00_A400)
        {
            Emit(OpCode.Move, new Register(null, rdName), new Register(null, rnName));
            vectorCompareMaskRegs.Remove(rdName);
            return true;
        }

        // 9) Vector SCVTF / UCVTF (int->float) and FCVTZS / FCVTZU (float->int)
        if ((word & 0x9FBF_FC00) == 0x0E21_D800 || (word & 0x9FBF_FC00) == 0x0EA1_B800)
        {
            var toFloat = (word & 0x0080_0000) == 0;
            var sz = (word >> 22) & 1;
            if (Arm64SimdLanes && sz == 0)
            {
                var lanes = q == 1 ? 4 : 2;
                for (var l = 0; l < lanes; l++)
                {
                    var mv = Emit(OpCode.Move, LaneRegByName(rdName, l), LaneRegByName(rnName, l));
                    if (toFloat)
                        mv.NativeFloatBits = 32;
                }
            }
            else
            {
                var mv = Emit(OpCode.Move, new Register(null, rdName), new Register(null, rnName));
                if (toFloat)
                    mv.NativeFloatBits = sz == 1 ? (byte)64 : (byte)32;
            }
            vectorCompareMaskRegs.Remove(rdName);
            return true;
        }

        // 10) Vector SHL / SSHR / USHR (shift by immediate)
        if ((word & 0xBF80_FC00) == 0x0F00_5400 || (word & 0x9F80_FC00) == 0x0F00_0400)
        {
            var isShl = (word & 0x0000_F000) == 0x0000_5000;
            var immh = (int)((word >> 19) & 0xF);
            var immb = (int)((word >> 16) & 0x7);
            var shiftAmt = immh switch
            {
                1 => isShl ? immb : 16 - ((immh << 3) | immb),
                2 or 3 => isShl ? ((immh << 3) | immb) - 16 : 32 - ((immh << 3) | immb),
                >= 4 and <= 7 => isShl ? ((immh << 3) | immb) - 32 : 64 - ((immh << 3) | immb),
                _ => isShl ? ((immh << 3) | immb) - 64 : 128 - ((immh << 3) | immb),
            };
            Emit(isShl ? OpCode.ShiftLeft : OpCode.ShiftRight, new Register(null, rdName), new Register(null, rnName), Imm(Math.Max(0, shiftAmt)));
            vectorCompareMaskRegs.Remove(rdName);
            return true;
        }

        // 11) CNT (population count per byte)
        if ((word & 0xBFFF_FC00) == 0x0E20_5800)
        {
            Emit(OpCode.Move, new Register(null, rdName), new Register(null, rnName));
            vectorCompareMaskRegs.Remove(rdName);
            return true;
        }

        // 12) Across-lanes / pairwise reductions: ADDV / SADDLV / UADDLV / SMAXV / UMAXV / SMINV / UMINV / SMAXP / SMINP / UMAXP / UMINP
        if ((word & 0xBF3F_FC00) == 0x0E31_B800
            || (word & 0x9F3F_FC00) == 0x0E30_3800
            || (word & 0x9F3E_FC00) == 0x0E30_A800
            || (word & 0x9F3F_FC00) == 0x0E20_A800)
        {
            Emit(OpCode.Move, new Register(null, rdName), new Register(null, rnName));
            vectorCompareMaskRegs.Remove(rdName);
            return true;
        }

        return false;
    }

    private IOperand ConvertOperand(Arm64Instruction instruction, int operand)
    {
        var kind = operand switch
        {
            0 => instruction.Op0Kind,
            1 => instruction.Op1Kind,
            2 => instruction.Op2Kind,
            3 => instruction.Op3Kind,
            _ => throw new ArgumentOutOfRangeException(nameof(operand), $"Operand must be between 0 and 3, inclusive. Got {operand}")
        };

        if (kind is Arm64OperandKind.Immediate or Arm64OperandKind.ImmediatePcRelative)
        {
            var imm = operand switch
            {
                0 => instruction.Op0Imm,
                1 => instruction.Op1Imm,
                2 => instruction.Op2Imm,
                3 => instruction.Op3Imm,
                _ => throw new ArgumentOutOfRangeException(nameof(operand), $"Operand must be between 0 and 3, inclusive. Got {operand}")
            };

            if (kind == Arm64OperandKind.ImmediatePcRelative)
                imm += (long)instruction.Address;

            return new Immediate(imm);
        }

        if (kind == Arm64OperandKind.FloatingPointImmediate)
        {
            var imm = operand switch
            {
                0 => instruction.Op0FpImm,
                1 => instruction.Op1FpImm,
                2 => instruction.Op2FpImm,
                3 => instruction.Op3FpImm,
                _ => throw new ArgumentOutOfRangeException(nameof(operand), $"Operand must be between 0 and 3, inclusive. Got {operand}")
            };

            // 单精度指令（S0..S31 或 2S/4S 向量）的浮点立即数必须为 FloatLiteral，防止污染为 System.Double
            if (RegisterFloatBits(instruction.Op0Reg) == 32
                || ArrangementFloatLanes(instruction.Op0Arrangement) > 0)
                return new FloatLiteral((float)imm);

            return new DoubleLiteral(imm);
        }

        if (kind == Arm64OperandKind.Register)
        {
            var reg = operand switch
            {
                0 => instruction.Op0Reg,
                1 => instruction.Op1Reg,
                2 => instruction.Op2Reg,
                3 => instruction.Op3Reg,
                _ => throw new ArgumentOutOfRangeException(nameof(operand), $"Operand must be between 0 and 3, inclusive. Got {operand}")
            };

            // reads of integer register 31 are the zero register (sp-based reads are special-cased by callers)
            if (IsReg31(reg))
                return new Immediate(0);

            return Reg(reg);
        }

        if (kind == Arm64OperandKind.Memory)
        {
            var reg = instruction.MemBase;
            var offset = instruction.MemOffset;

            if (reg == Arm64Register.INVALID)
                //Offset only
                return new MemoryOperand(addend: offset);

            if (IsReg31(reg))
                return new StackOffset((int)offset);

            return new MemoryOperand(Reg(reg), addend: offset);
        }

        if (kind == Arm64OperandKind.VectorRegisterElement)
        {
            var reg = operand switch
            {
                0 => instruction.Op0Reg,
                1 => instruction.Op1Reg,
                2 => instruction.Op2Reg,
                3 => instruction.Op3Reg,
                _ => throw new ArgumentOutOfRangeException(nameof(operand), $"Operand must be between 0 and 3, inclusive. Got {operand}")
            };

            var vectorElement = operand switch
            {
                0 => instruction.Op0VectorElement,
                1 => instruction.Op1VectorElement,
                2 => instruction.Op2VectorElement,
                3 => instruction.Op3VectorElement,
                _ => throw new ArgumentOutOfRangeException(nameof(operand), $"Operand must be between 0 and 3, inclusive. Got {operand}")
            };

            var width = vectorElement.Width switch
            {
                Arm64VectorElementWidth.B => "B",
                Arm64VectorElementWidth.H => "H",
                Arm64VectorElementWidth.S => "S",
                Arm64VectorElementWidth.D => "D",
                _ => throw new ArgumentOutOfRangeException(nameof(vectorElement.Width), $"Unknown vector element width {vectorElement.Width}")
            };

            // 32-bit 浮点 lane 0（如 V1.S[0]）与标量寄存器 S1（归一化为 V1）共享同一物理低 32 位，必须归一为同一寄存器名。
            if (Arm64SimdLanes && vectorElement.Width == Arm64VectorElementWidth.S && vectorElement.Index == 0)
                return Reg(reg);

            var name = $"{NormalizeRegister(reg)}.{width}{vectorElement.Index}";
            return new Register(null, name);
        }

        return new StringLiteral($"<UNIMPLEMENTED OPERAND TYPE {kind}>");
    }

    private static bool TryGetPltMathArity(string symbolName, out int arity)
    {
        arity = symbolName switch
        {
            "sinf" or "cosf" or "tanf" or "asinf" or "acosf" or "atanf" or "expf" or "exp2f" or "logf" or "log2f" or "log10f" or "sqrtf" or "ceilf" or "floorf" or "roundf" or "truncf" or "fabsf"
                or "sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "exp" or "exp2" or "log" or "log2" or "log10" or "sqrt" or "ceil" or "floor" or "round" or "trunc" or "fabs" => 1,
            "atan2f" or "powf" or "fmodf" or "fmaxf" or "fminf" or "copysignf" or "hypotf"
                or "atan2" or "pow" or "fmod" or "fmax" or "fmin" or "copysign" or "hypot" => 2,
            _ => 0,
        };
        return arity > 0;
    }

    public override BaseKeyFunctionAddresses CreateKeyFunctionAddressesInstance() => new NewArm64KeyFunctionAddresses();

    public override string PrintAssembly(MethodAnalysisContext context) => context.RawBytes.Length <= 0 ? "" : string.Join("\n", Disassembler.Disassemble(context.RawBytes.AsSpan(), context.UnderlyingPointer, new Disassembler.Options(true, true, false)).ToList());
}
