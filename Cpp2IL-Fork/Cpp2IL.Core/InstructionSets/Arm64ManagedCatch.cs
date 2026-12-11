using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Model.Contexts;
using Disarm;
using Disarm.InternalDisassembly;
using LibCpp2IL;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.InstructionSets;

public partial class NewArmV8InstructionSet
{
    private sealed record ManagedCatch(ulong Start, ulong Handler, Ashura.NativeRecovery.Arm64ExceptionMap.Site[] Sites)
    {
        internal bool Protects(ulong pc) => Sites.Any(site => pc >= site.Start && pc < site.End);
    }

    private static ManagedCatch? FindManagedCatch(MethodAnalysisContext context, List<Arm64Instruction> body)
    {
        if (context.NativeExceptionSites.Length == 0) return null;
        int ResolveLanding(ulong address)
        {
            int i = body.FindIndex(n => n.Address == address);
            for (int hop = 0; i >= 0 && hop < 3 && IsUnconditionalBranch(body[i]); hop++)
                i = body.FindIndex(n => n.Address == body[i].BranchTarget);
            return i;
        }
        ManagedCatch? candidate = null;
        foreach (var group in context.NativeExceptionSites.Where(s => s.Action != 0).GroupBy(s => ResolveLanding(s.Landing)))
        {
            int i = group.Key;
            if (i < 0 || i + 11 >= body.Count) continue;
            var sites = group.OrderBy(s => s.Start).ToArray();
            if (sites.Any(s => s.Action != sites[0].Action)) continue;
            var binary = context.AppContext.Binary;
            bool Moves(int n, Arm64Register dest, Arm64Register src) =>
                body[n].Mnemonic == Arm64Mnemonic.MOV && body[n].Op0Reg == dest && body[n].Op1Reg == src;
            bool Loads(int n, Arm64Register dest, Arm64Register src) =>
                body[n].Mnemonic == Arm64Mnemonic.LDR && body[n].Op0Reg == dest && body[n].MemBase == src &&
                body[n].MemOffset == 0 && body[n].MemAddendReg == Arm64Register.INVALID;
            bool Calls(int n, string symbol) =>
                body[n].Mnemonic == Arm64Mnemonic.BL && binary.GetPltSymbolName(body[n].BranchTarget) == symbol;

            if (body[i].Mnemonic != Arm64Mnemonic.CMP || body[i].Op0Reg != Arm64Register.W1 || body[i].Op1Imm != 1) continue;
            int at = i + 1;
            var saved = body[at].Op0Reg;
            bool savesBeforeBegin = Moves(at, saved, Arm64Register.X0);
            if (savesBeforeBegin) at++;
            if (body[at].Mnemonic != Arm64Mnemonic.B || body[at++].MnemonicConditionCode != Arm64ConditionCode.NE) continue;
            if (savesBeforeBegin && !Moves(at++, Arm64Register.X0, saved)) continue;
            if (!Calls(at++, "__cxa_begin_catch")) continue;
            var wrapper = body[at].Op0Reg;
            if (wrapper is < Arm64Register.X19 or > Arm64Register.X28 || !Moves(at++, wrapper, Arm64Register.X0)) continue;
            ulong got;
            if (body[at].Mnemonic == Arm64Mnemonic.ADRP)
            {
                if (at + 2 >= body.Count || !TryGetGot(body[at], body[at + 1], Arm64Register.X0, out got)) continue;
                at += 2;
            }
            else
            {
                var register = body[at].Op1Reg;
                if (register is < Arm64Register.X19 or > Arm64Register.X28 || register == wrapper ||
                    !Moves(at++, Arm64Register.X0, register) ||
                    !FindSavedGot(body, sites[0].Start, at - 1, register, out got)) continue;
            }
            if (at + 6 >= body.Count || body[at++].Mnemonic != Arm64Mnemonic.BL ||
                !Loads(at, body[at].Op0Reg, wrapper) || !Loads(at + 1, Arm64Register.X1, body[at].Op0Reg)) continue;
            at += 2;
            var exported = binary.GetVirtualAddressOfExportedFunctionByName("il2cpp_class_is_assignable_from");
            if (body[at].Mnemonic != Arm64Mnemonic.BL || exported == 0 ||
                ChaseArm64Branch(binary, exported) != ChaseArm64Branch(binary, body[at++].BranchTarget)) continue;
            var test = body[at++];
            if (test.Mnemonic != Arm64Mnemonic.TBZ || test.Op0Reg != Arm64Register.W0 || test.Op1Imm != 0 ||
                !Calls(at++, "__cxa_end_catch")) continue;
            ulong rejection = (ulong)((long)test.Address + test.Op2Imm);
            if (rejection <= body[at - 1].Address || !body.Any(x => x.Address >= rejection && x.Address < rejection + 64 &&
                x.Mnemonic == Arm64Mnemonic.BL && binary.GetPltSymbolName(x.BranchTarget) == "__cxa_throw")) continue;
            ulong start = sites[0].Start, limit = sites[sites.Length - 1].End;
            if (!HasSingleTryEntry(body, start, limit) || !HasStableCatchInputs(context, body, at, start, limit, wrapper)) continue;
            if (!binary.TryResolveGotEntry(got, out var typeSlot)) continue;
            var global = context.AppContext.LibCpp2IlContext.GetTypeGlobalByAddress(typeSlot);
            if (global == null) continue;
            var caught = context.AppContext.ResolveIl2CppType(global);
            if (caught.FullName != "System.Object" && !IlGenerator.IsException(caught)) continue;
            if (candidate != null) return null;
            context.NativeCatchType = caught;
            candidate = new ManagedCatch(sites[0].Start, body[at].Address, sites);
        }
        return candidate;
    }

    private static bool IsUnconditionalBranch(Arm64Instruction n) =>
        n.Mnemonic == Arm64Mnemonic.B && n.MnemonicConditionCode is Arm64ConditionCode.NONE or Arm64ConditionCode.AL;

    private static bool TryGetGot(Arm64Instruction page, Arm64Instruction load, Arm64Register register, out ulong got)
    {
        got = 0;
        if (page.Mnemonic != Arm64Mnemonic.ADRP || page.Op0Reg != register ||
            load.Mnemonic != Arm64Mnemonic.LDR || load.Op0Reg != register || load.MemBase != register ||
            load.MemAddendReg != Arm64Register.INVALID || load.MemIndexMode != Arm64MemoryIndexMode.Offset) return false;
        got = (ulong)((long)(page.Address & ~0xfffUL) + page.Op1Imm + load.MemOffset);
        return true;
    }

    private static bool FindSavedGot(List<Arm64Instruction> body, ulong start, int use, Arm64Register register, out ulong got)
    {
        got = 0;
        int load = -1, page = -1;
        for (int i = 0; i < use; i++)
        {
            var n = body[i];
            if (IsExitRestore(body, i)) continue;
            if (n.Mnemonic == Arm64Mnemonic.LDP && NormalizeRegister(n.Op1Reg) == NormalizeRegister(register)) return false;
            if (n.MemIndexMode != Arm64MemoryIndexMode.Offset && NormalizeRegister(n.MemBase) == NormalizeRegister(register)) return false;
            if (n.Op0Kind != Arm64OperandKind.Register || NormalizeRegister(n.Op0Reg) != NormalizeRegister(register)) continue;
            if (n.Address >= start) return false;
            page = load;
            load = i;
        }
        if (page < 0 || !TryGetGot(body[page], body[load], register, out got)) return false;
        // Both definitions must dominate the first protected PC.
        for (int i = 0; i < load; i++)
        {
            if (!TryGetLocalTarget(body[i], out ulong target)) continue;
            if ((i < page && target > body[page].Address || i < load && target > body[load].Address) && target <= start) return false;
        }
        return true;
    }

    // SSA models one exceptional predecessor. An independent entry may have
    // different saved values. Ignore jumps into the common return epilogue
    // only if that path cannot throw or change any observable field.
    private static bool HasSingleTryEntry(List<Arm64Instruction> body, ulong start, ulong end)
    {
        foreach (var n in body)
        {
            if (n.Address >= start && n.Address < end) continue;
            if (n.Mnemonic == Arm64Mnemonic.BR && !IsTailExit(body, body.FindIndex(op => op.Address == n.Address))) return false;
            if (!TryGetLocalTarget(n, out var target) || target <= start || target >= end) continue;
            int p = body.FindIndex(op => op.Address == target);
            var seen = new HashSet<int>();
            while (p >= 0 && p < body.Count && seen.Add(p))
            {
                var op = body[p];
                if (op.Mnemonic == Arm64Mnemonic.RET || IsExitRestore(body, p)) break;
                if (IsUnconditionalBranch(op)) p = body.FindIndex(x => x.Address == op.BranchTarget);
                else if (op.Mnemonic == Arm64Mnemonic.MOV) p++;
                else return false;
            }
            if (p < 0 || p >= body.Count || body[p].Mnemonic != Arm64Mnemonic.RET && !IsExitRestore(body, p)) return false;
        }
        return true;
    }
    private static bool TryGetLocalTarget(Arm64Instruction n, out ulong target)
    {
        switch (n.Mnemonic)
        {
            case Arm64Mnemonic.B: target = n.BranchTarget; return true;
            case Arm64Mnemonic.CBZ: case Arm64Mnemonic.CBNZ: target = (ulong)((long)n.Address + n.Op1Imm); return true;
            case Arm64Mnemonic.TBZ: case Arm64Mnemonic.TBNZ: target = (ulong)((long)n.Address + n.Op2Imm); return true;
            default: target = 0; return false;
        }
    }

    private static ulong ChaseArm64Branch(Il2CppBinary binary, ulong address)
    {
        for (int i = 0; i < 4 && TryReadArm64Word(binary, address, out var word) && (word >> 26) == 5; i++)
            address = (ulong)((long)address + ((int)(word << 6) >> 4));
        return address;
    }


    // A landing pad is analyzed from the state at the beginning of the protected
    // scope. Only accept handlers whose incoming values actually survive every
    // throwing call in that scope. Stack spills and vector live-ins are not modeled.
    private static bool HasStableCatchInputs(MethodAnalysisContext context, List<Arm64Instruction> body,
        int handler, ulong start, ulong end, Arm64Register wrapper)
    {
        // Propagate the callee-saved registers whose pre-try values may be stale.
        // A new definition kills the stale value on that path. Merge with union
        // so a use must be safe on every incoming edge (including loop backedges).
        static uint Bit(Arm64Register r) => r switch
        {
            >= Arm64Register.X19 and <= Arm64Register.X29 => 1u << (r - Arm64Register.X19),
            >= Arm64Register.W19 and <= Arm64Register.W29 => 1u << (r - Arm64Register.W19),
            _ => 0
        };
        static bool Store(Arm64Instruction n) => n.Mnemonic is Arm64Mnemonic.STR or Arm64Mnemonic.STRB or Arm64Mnemonic.STRH or Arm64Mnemonic.STP;
        static bool MayWriteFirst(Arm64Instruction n) => n.Op0Kind == Arm64OperandKind.Register && !Store(n) &&
            n.Mnemonic is not (Arm64Mnemonic.B or Arm64Mnemonic.BL or Arm64Mnemonic.BLR or Arm64Mnemonic.BR or Arm64Mnemonic.CMP or
                Arm64Mnemonic.CBZ or Arm64Mnemonic.CBNZ or Arm64Mnemonic.TBZ or Arm64Mnemonic.TBNZ or Arm64Mnemonic.TST or Arm64Mnemonic.RET);
        uint changed = Bit(wrapper) | Bit(Arm64Register.X29);
        for (int i = 0; i < body.Count; i++)
        {
            var n = body[i];
            if (n.Address < start || n.Address >= end || IsExitRestore(body, i)) continue;
            if (n.MemIndexMode != Arm64MemoryIndexMode.Offset) changed |= Bit(n.MemBase);
            if (MayWriteFirst(n)) changed |= Bit(n.Op0Reg);
            if (n.Mnemonic == Arm64Mnemonic.LDP) changed |= Bit(n.Op1Reg);
        }

        // A stack temporary can be read only after it has been rewritten on the
        // current handler path. Track byte coverage for the first 64 frame bytes.
        var entries = new Dictionary<int, (uint Stale, ulong Unwritten)>();
        var pending = new Stack<(int Index, uint Stale, ulong Unwritten)>();
        pending.Push((handler, changed, ulong.MaxValue));
        while (pending.Count > 0)
        {
            var (index, stale, unwritten) = pending.Pop();
            for (int i = index; i < body.Count; i++)
            {
                if (i < 0) return false;
                if (entries.TryGetValue(i, out var old))
                {
                    stale |= old.Stale;
                    unwritten |= old.Unwritten;
                    if (old == (stale, unwritten)) break;
                }
                entries[i] = (stale, unwritten);
                var n = body[i];
                if (IsExitRestore(body, i)) break;
                // Only kill a stale value for instructions known to define the whole register.
                // For example MOVK and BFI read part of the old destination.
                bool writes = n.Mnemonic is Arm64Mnemonic.MOV or Arm64Mnemonic.MOVZ or Arm64Mnemonic.MOVN or
                    Arm64Mnemonic.ADRP or Arm64Mnemonic.ADD or Arm64Mnemonic.SUB or Arm64Mnemonic.LDR or
                    Arm64Mnemonic.LDRB or Arm64Mnemonic.LDRH or Arm64Mnemonic.LDRSW or Arm64Mnemonic.LDP or
                    Arm64Mnemonic.AND or Arm64Mnemonic.ORR or Arm64Mnemonic.EOR or Arm64Mnemonic.CSEL or Arm64Mnemonic.CSET;
                bool pairLoad = n.Mnemonic == Arm64Mnemonic.LDP;
                uint reads = Bit(n.MemBase) | Bit(n.MemAddendReg);
                if (!writes && n.Op0Kind == Arm64OperandKind.Register) reads |= Bit(n.Op0Reg);
                if (!pairLoad && n.Op1Kind == Arm64OperandKind.Register) reads |= Bit(n.Op1Reg);
                if (n.Op2Kind == Arm64OperandKind.Register) reads |= Bit(n.Op2Reg);
                if (n.Op3Kind == Arm64OperandKind.Register) reads |= Bit(n.Op3Reg);
                if ((reads & stale) != 0) return false;
                // Scalar-only proof. Vector register values, indirect transfers
                // and unmodeled stack accesses require full exceptional SSA.
                if (NormalizeRegister(n.Op0Reg).StartsWith("V", System.StringComparison.Ordinal) ||
                    NormalizeRegister(n.Op1Reg).StartsWith("V", System.StringComparison.Ordinal) ||
                    NormalizeRegister(n.Op2Reg).StartsWith("V", System.StringComparison.Ordinal)) return false;
                if (IsReg31(n.MemBase))
                {
                    if (n.MemIndexMode != Arm64MemoryIndexMode.Offset || n.MemAddendReg != Arm64Register.INVALID) return false;
                    int width = n.Op0Reg is >= Arm64Register.W0 and <= Arm64Register.W31 ? 4 : 8;
                    if (n.Mnemonic is not (Arm64Mnemonic.LDR or Arm64Mnemonic.STR) || n.MemOffset < 0 || n.MemOffset > 64 - width) return false;
                    ulong mask = ((1UL << width) - 1) << (int)n.MemOffset;
                    if (Store(n)) unwritten &= ~mask;
                    else if ((unwritten & mask) != 0) return false;
                }
                else if (n.Mnemonic == Arm64Mnemonic.ADD && IsReg31(n.Op1Reg))
                {
                    // Passing a frame pointer as a managed byref requires a
                    // proven initialized slot; the native operand has no width.
                    if (n.Op2Imm < 0 || n.Op2Imm >= 64 || ((unwritten >> (int)n.Op2Imm) & 1) != 0) return false;
                }
                if (writes) stale &= ~Bit(n.Op0Reg);
                if (pairLoad) stale &= ~Bit(n.Op1Reg);
                if (n.Mnemonic == Arm64Mnemonic.RET) break;
                if (n.Mnemonic == Arm64Mnemonic.BR) return false;
                if (n.Mnemonic == Arm64Mnemonic.BL && ThrowHelperRecovery.IsNoReturnThrowHelper(context.AppContext, n.BranchTarget)) break;
                if (!TryGetLocalTarget(n, out ulong target)) continue;
                pending.Push((body.FindIndex(op => op.Address == target), stale, unwritten));
                if (IsUnconditionalBranch(n)) break;
            }
        }
        return true;
    }
    private static bool IsExitRestore(List<Arm64Instruction> body, int i)
    {
        int first = i;
        bool Saved(Arm64Register r) => r is >= Arm64Register.X19 and <= Arm64Register.X30;
        while (i < body.Count)
        {
            var n = body[i];
            if (!IsReg31(n.MemBase) || n.MemAddendReg != Arm64Register.INVALID || !Saved(n.Op0Reg) ||
                !(n.Mnemonic == Arm64Mnemonic.LDR || n.Mnemonic == Arm64Mnemonic.LDP && Saved(n.Op1Reg))) break;
            i++;
        }
        return i != first && i < body.Count && (body[i].Mnemonic == Arm64Mnemonic.RET || IsTailExit(body, i));
    }
    // A delegate tail call has already restored the caller's stack. It cannot
    // re-enter the protected range of the frame that just went away.
    private static bool IsTailExit(List<Arm64Instruction> body, int index)
    {
        if (index <= 0 || body[index].Mnemonic != Arm64Mnemonic.BR ||
            body[index].Op0Reg is < Arm64Register.X0 or > Arm64Register.X18) return false;
        var restore = body[index - 1];
        return restore.Mnemonic == Arm64Mnemonic.LDR && restore.Op0Reg == Arm64Register.X30 &&
            IsReg31(restore.MemBase) && restore.MemIndexMode == Arm64MemoryIndexMode.PostIndex && restore.MemOffset > 0;
    }}
