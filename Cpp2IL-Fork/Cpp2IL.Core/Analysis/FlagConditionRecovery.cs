using System.Collections.Generic;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Recovers high-level relational conditions from the explicit EFLAGS computations the lifter emits.
///
/// The x86 lifter models a <c>cmp</c>/<c>test</c> as a cluster of flag pseudo-registers
/// (ZF = (a-b)==0, SF = (a-b)&lt;0, OF = signed overflow, ...) and lowers each <c>jcc</c> into a
/// boolean expression over those flags. This pass recognises those canonical shapes for every
/// <see cref="OpCode.ConditionalJump"/> condition and rewrites the condition's defining instruction
/// into a single relational comparison (==, !=, &lt;, &lt;=, &gt;, &gt;=) on the original compare
/// operands. The now-orphaned flag arithmetic is removed by the dead-code pass that runs next.
///
/// Runs in SSA form, where each flag/temporary has a single, version-stable definition, so the
/// operands referenced at the branch are provably the ones captured at the compare.
///
/// Note: the lifter lowers the unsigned conditions (ja/jae/jb/jbe) with the same flag expressions as
/// their signed counterparts, so they are recovered as signed comparisons too - matching the
/// existing (signed) behaviour rather than introducing a new inaccuracy.
/// </summary>
public static class FlagConditionRecovery
{
    public static void Run(MethodAnalysisContext method) => Run(method.ControlFlowGraph!);

    public static void Run(ISILControlFlowGraph cfg)
    {
        var defOf = BuildDefMap(cfg);
        var rewrites = new List<(Instruction Target, OpCode Relop, IOperand Op0, IOperand Op1, byte FloatBits, byte UnsignedBits)>();
        var scheduled = new HashSet<Instruction>();

        foreach (var block in cfg.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode == OpCode.ConditionalJump
                    && instruction.Operands.Count > 1
                    && instruction.Operands[1] is LocalVariable condition
                    && TryClassify(condition, defOf, 0, out var relop, out var op0, out var op1)
                    && defOf.TryGetValue(condition, out var definition)
                    && scheduled.Add(definition))
                {
                    // Rewrite the condition's defining instruction in place into a single comparison.
                    // Its destination (the condition local the branch reads) is preserved.
                    rewrites.Add((definition, relop, op0!, op1!, FindNativeFloatBits(condition, defOf, 0), FindUnsignedBits(condition, defOf, 0)));
                }
                else if (instruction.OpCode == OpCode.Move
                    && instruction.Operands is [LocalVariable, LocalVariable condSrc]
                    && IsFoldableConditionSource(condSrc, defOf)
                    && TryClassify(condSrc, defOf, 0, out var moveRelop, out var moveOp0, out var moveOp1)
                    && scheduled.Add(instruction))
                {
                    // ARM64 CSET lowers to `Move dst, EmitCondition(cc)`. Rewrite the Move itself into
                    // the direct relational comparison so other users of the flag local remain intact
                    // and the now-dead flag arithmetic (including FCMP XOR/AND temps) is eliminated.
                    rewrites.Add((instruction, moveRelop, moveOp0!, moveOp1!, FindNativeFloatBits(condSrc, defOf, 0), FindUnsignedBits(condSrc, defOf, 0)));
                }
            }
        }

        // Apply all rewrites after classification so rewriting one flag definition never prevents
        // another consumer of the same compare (e.g. B.EQ followed by CSET NE) from matching.
        foreach (var (target, relop, op0, op1, floatBits, unsignedBits) in rewrites)
        {
            target.OpCode = relop;
            target.SetOperands(target.Operands[0], op0, op1);
            target.UnsignedComparisonBits = unsignedBits;
            if (unsignedBits != 0) target.NativeFloatBits = 0;
            else if (floatBits != 0)
                target.NativeFloatBits = floatBits;
        }
    }

    private static byte FindUnsignedBits(LocalVariable local, Dictionary<LocalVariable, Instruction> definitions, int depth)
    {
        if (depth > 6 || !definitions.TryGetValue(local, out var definition)) return 0;
        if (definition.UnsignedComparisonBits != 0) return definition.UnsignedComparisonBits;
        // Follow flag combinators only, stopping at each underlying comparison.
        if (definition.OpCode is not (OpCode.Not or OpCode.Or or OpCode.And)) return 0;
        for (int i = 1; i < definition.Operands.Count; i++)
        {
            if (definition.Operands[i] is not LocalVariable input) continue;
            byte width = FindUnsignedBits(input, definitions, depth + 1);
            if (width != 0) return width;
        }
        return 0;
    }
    private static byte FindNativeFloatBits(LocalVariable local, Dictionary<LocalVariable, Instruction> defOf, int depth)
    {
        if (depth > 6 || !defOf.TryGetValue(local, out var def))
            return 0;

        if (def.NativeFloatBits != 0)
            return def.NativeFloatBits;

        for (var i = 1; i < def.Operands.Count; i++)
        {
            if (def.Operands[i] is LocalVariable src)
            {
                var found = FindNativeFloatBits(src, defOf, depth + 1);
                if (found != 0)
                    return found;
            }
        }

        return 0;
    }

    private static bool IsFoldableConditionSource(LocalVariable local, Dictionary<LocalVariable, Instruction> defOf)
    {
        var def = Def(local, defOf);
        if (def == null)
            return false;

        // Avoid duplicating an already-simple direct comparison (like `CheckEqual(x, 0)` from TST);
        // only rewrite when the source is a flag expression or a negated comparison.
        if (def.OpCode is OpCode.Not or OpCode.And or OpCode.Or)
            return true;

        return IsZeroFlag(local, defOf, out _, out _)
            || IsSignFlag(local, defOf, out _, out _)
            || IsSignEqualsOverflow(local, defOf, out _, out _);
    }

    private static Dictionary<LocalVariable, Instruction> BuildDefMap(ISILControlFlowGraph cfg)
    {
        var defs = new Dictionary<LocalVariable, Instruction>();

        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                if (instruction.Destination is LocalVariable destination)
                    defs[destination] = instruction;

        return defs;
    }

    private static bool TryClassify(LocalVariable condition, Dictionary<LocalVariable, Instruction> defOf, int depth,
        out OpCode relop, out IOperand? op0, out IOperand? op1)
    {
        relop = default;
        op0 = op1 = null;

        if (depth > 4)
            return false;

        // ZF on its own  =>  a == b   (je / b.eq)
        if (IsZeroFlag(condition, defOf, out op0, out op1)) { relop = OpCode.CheckEqual; return true; }
        // SF on its own  =>  a < b    (js / b.mi; exact for the common test-against-self case)
        if (IsSignFlag(condition, defOf, out op0, out op1)) { relop = OpCode.CheckLess; return true; }
        // CF on its own (x86 jb) => a < b
        if (IsCarryFlag(condition, defOf, out op0, out op1)) { relop = OpCode.CheckLess; return true; }
        // ARM64 C on its own (b.cs / b.hs) => a >= b
        if (IsArmCarryFlag(condition, defOf, out op0, out op1)) { relop = OpCode.CheckGreaterOrEqual; return true; }

        var definition = Def(condition, defOf);
        if (definition == null)
            return false;

        switch (definition.OpCode)
        {
            case OpCode.Not:
                var inner = AsLocal(definition.Operands[1]);
                if (IsZeroFlag(inner, defOf, out op0, out op1)) { relop = OpCode.CheckNotEqual; return true; }          // !ZF        => !=  (jne)
                if (IsSignFlag(inner, defOf, out op0, out op1)) { relop = OpCode.CheckGreaterOrEqual; return true; }    // !SF        => >=  (jns)
                if (IsSignEqualsOverflow(inner, defOf, out op0, out op1)) { relop = OpCode.CheckLess; return true; }    // !(SF==OF)  => <   (jl/jb)
                if (IsCarryFlag(inner, defOf, out op0, out op1)) { relop = OpCode.CheckGreaterOrEqual; return true; }   // !CF (x86)  => >=  (jae)
                if (IsArmCarryFlag(inner, defOf, out op0, out op1)) { relop = OpCode.CheckLess; return true; }          // !C (ARM64) => <   (b.cc/b.lo)

                // Generic negation of any recoverable condition (covers ARM64 CSEL/FCSEL/CSINC/CCMP/FCCMP
                // which wrap EmitCondition(cc) in Not before ConditionalJump, as well as Not(Not(flag))).
                if (inner != null && TryClassify(inner, defOf, depth + 1, out var innerRelop, out op0, out op1))
                {
                    relop = NegateRelop(innerRelop);
                    return true;
                }

                // Direct negation of a simple comparison (e.g. TST/ANDS EmitResultFlags `CheckEqual(x, 0)`
                // followed by B.NE/CSET NE/CSEL, or FMIN/FMAX `Not(CheckLess(a, b))`).
                var innerDef = Def(inner, defOf);
                if (innerDef != null
                    && innerDef.OpCode is >= OpCode.CheckEqual and <= OpCode.CheckLessOrEqual
                    && innerDef.Operands.Count >= 3)
                {
                    relop = NegateRelop(innerDef.OpCode);
                    op0 = innerDef.Operands[1];
                    op1 = innerDef.Operands[2];
                    return true;
                }

                return false;

            case OpCode.CheckEqual:
                // SF == OF  =>  a >= b   (jge/jae)
                if (IsSignFlag(AsLocal(definition.Operands[1]), defOf, out op0, out op1)) { relop = OpCode.CheckGreaterOrEqual; return true; }
                return false;

            case OpCode.And:
                // (SF==OF) && !ZF  =>  a > b   (jg/ja)
                if (IsSignGreater(definition, defOf, out op0, out op1)) { relop = OpCode.CheckGreater; return true; }
                // C (ARM64) && !Z  =>  a > b   (b.hi)
                if (IsUnsignedGreater(definition, defOf, out op0, out op1)) { relop = OpCode.CheckGreater; return true; }
                return false;

            case OpCode.Or:
                // !(SF==OF) || ZF  =>  a <= b   (jle/jbe)
                if (IsSignLessOrEqual(definition, defOf, out op0, out op1)) { relop = OpCode.CheckLessOrEqual; return true; }
                // !C (ARM64) || Z  =>  a <= b   (b.ls)
                if (IsUnsignedLessOrEqual(definition, defOf, out op0, out op1)) { relop = OpCode.CheckLessOrEqual; return true; }
                return false;

            default:
                return false;
        }
    }

    private static OpCode NegateRelop(OpCode relop) => relop switch
    {
        OpCode.CheckEqual => OpCode.CheckNotEqual,
        OpCode.CheckNotEqual => OpCode.CheckEqual,
        OpCode.CheckLess => OpCode.CheckGreaterOrEqual,
        OpCode.CheckGreaterOrEqual => OpCode.CheckLess,
        OpCode.CheckGreater => OpCode.CheckLessOrEqual,
        OpCode.CheckLessOrEqual => OpCode.CheckGreater,
        _ => relop,
    };

    // x86 CF: local := CheckLess(a, b)
    private static bool IsCarryFlag(LocalVariable? local, Dictionary<LocalVariable, Instruction> defOf, out IOperand? op0, out IOperand? op1)
    {
        op0 = op1 = null;
        var def = Def(local, defOf);
        if (def is not { OpCode: OpCode.CheckLess } || def.Operands.Count < 3)
            return false;
        if (IsZeroConstant(def.Operands[2]) && IsSubtraction(AsLocal(def.Operands[1]), defOf, out _, out _))
            return false; // that's SF, not CF
        op0 = def.Operands[1];
        op1 = def.Operands[2];
        return true;
    }

    // ARM64 C (inverse of borrow): local := Not(CheckLess(a, b))
    private static bool IsArmCarryFlag(LocalVariable? local, Dictionary<LocalVariable, Instruction> defOf, out IOperand? op0, out IOperand? op1)
    {
        op0 = op1 = null;
        var def = Def(local, defOf);
        return def is { OpCode: OpCode.Not } && def.Operands.Count > 1 && IsCarryFlag(AsLocal(def.Operands[1]), defOf, out op0, out op1);
    }

    private static bool IsNotArmCarryFlag(LocalVariable? local, Dictionary<LocalVariable, Instruction> defOf, out IOperand? op0, out IOperand? op1)
    {
        op0 = op1 = null;
        var def = Def(local, defOf);
        return def is { OpCode: OpCode.Not } && def.Operands.Count > 1 && IsArmCarryFlag(AsLocal(def.Operands[1]), defOf, out op0, out op1);
    }

    // ARM64 HI: And(C, !Z)
    private static bool IsUnsignedGreater(Instruction and, Dictionary<LocalVariable, Instruction> defOf, out IOperand? op0, out IOperand? op1)
    {
        var left = AsLocal(and.Operands[1]);
        var right = AsLocal(and.Operands[2]);

        if (IsArmCarryFlag(left, defOf, out op0, out op1) && IsNotZeroFlag(right, defOf))
            return true;
        if (IsArmCarryFlag(right, defOf, out op0, out op1) && IsNotZeroFlag(left, defOf))
            return true;

        op0 = op1 = null;
        return false;
    }

    // ARM64 LS: Or(!C, Z)
    private static bool IsUnsignedLessOrEqual(Instruction or, Dictionary<LocalVariable, Instruction> defOf, out IOperand? op0, out IOperand? op1)
    {
        var left = AsLocal(or.Operands[1]);
        var right = AsLocal(or.Operands[2]);

        if (IsNotArmCarryFlag(left, defOf, out op0, out op1) && IsZeroFlag(right, defOf, out _, out _))
            return true;
        if (IsNotArmCarryFlag(right, defOf, out op0, out op1) && IsZeroFlag(left, defOf, out _, out _))
            return true;

        op0 = op1 = null;
        return false;
    }

    // ZF: local := CheckEqual(t, 0) where t := Subtract(a, b)
    private static bool IsZeroFlag(LocalVariable? local, Dictionary<LocalVariable, Instruction> defOf, out IOperand? op0, out IOperand? op1)
    {
        op0 = op1 = null;
        var def = Def(local, defOf);
        if (def is not { OpCode: OpCode.CheckEqual } || !IsZeroConstant(def.Operands[2]))
            return false;
        return IsSubtraction(AsLocal(def.Operands[1]), defOf, out op0, out op1);
    }

    // SF: local := CheckLess(t, 0) where t := Subtract(a, b)
    private static bool IsSignFlag(LocalVariable? local, Dictionary<LocalVariable, Instruction> defOf, out IOperand? op0, out IOperand? op1)
    {
        op0 = op1 = null;
        var def = Def(local, defOf);
        if (def is not { OpCode: OpCode.CheckLess } || !IsZeroConstant(def.Operands[2]))
            return false;
        return IsSubtraction(AsLocal(def.Operands[1]), defOf, out op0, out op1);
    }

    // local := Subtract(a, b)
    private static bool IsSubtraction(LocalVariable? local, Dictionary<LocalVariable, Instruction> defOf, out IOperand? op0, out IOperand? op1)
    {
        op0 = op1 = null;
        var def = Def(local, defOf);
        if (def is not { OpCode: OpCode.Subtract })
            return false;
        op0 = def.Operands[1];
        op1 = def.Operands[2];
        return true;
    }

    // local := CheckEqual(SF, OF) - the signed "not less" test. Operands are taken from the SF side.
    private static bool IsSignEqualsOverflow(LocalVariable? local, Dictionary<LocalVariable, Instruction> defOf, out IOperand? op0, out IOperand? op1)
    {
        op0 = op1 = null;
        var def = Def(local, defOf);
        if (def is not { OpCode: OpCode.CheckEqual })
            return false;
        return IsSignFlag(AsLocal(def.Operands[1]), defOf, out op0, out op1);
    }

    // local := Not(CheckEqual(SF, OF))
    private static bool IsNotSignEqualsOverflow(LocalVariable? local, Dictionary<LocalVariable, Instruction> defOf, out IOperand? op0, out IOperand? op1)
    {
        op0 = op1 = null;
        var def = Def(local, defOf);
        if (def is not { OpCode: OpCode.Not })
            return false;
        return IsSignEqualsOverflow(AsLocal(def.Operands[1]), defOf, out op0, out op1);
    }

    // local := Not(ZF)
    private static bool IsNotZeroFlag(LocalVariable? local, Dictionary<LocalVariable, Instruction> defOf)
    {
        var def = Def(local, defOf);
        return def is { OpCode: OpCode.Not } && IsZeroFlag(AsLocal(def.Operands[1]), defOf, out _, out _);
    }

    // And((SF==OF), !ZF), in either operand order
    private static bool IsSignGreater(Instruction and, Dictionary<LocalVariable, Instruction> defOf, out IOperand? op0, out IOperand? op1)
    {
        var left = AsLocal(and.Operands[1]);
        var right = AsLocal(and.Operands[2]);

        if (IsSignEqualsOverflow(left, defOf, out op0, out op1) && IsNotZeroFlag(right, defOf))
            return true;
        if (IsSignEqualsOverflow(right, defOf, out op0, out op1) && IsNotZeroFlag(left, defOf))
            return true;

        op0 = op1 = null;
        return false;
    }

    // Or(!(SF==OF), ZF), in either operand order
    private static bool IsSignLessOrEqual(Instruction or, Dictionary<LocalVariable, Instruction> defOf, out IOperand? op0, out IOperand? op1)
    {
        var left = AsLocal(or.Operands[1]);
        var right = AsLocal(or.Operands[2]);

        if (IsNotSignEqualsOverflow(left, defOf, out op0, out op1) && IsZeroFlag(right, defOf, out _, out _))
            return true;
        if (IsNotSignEqualsOverflow(right, defOf, out op0, out op1) && IsZeroFlag(left, defOf, out _, out _))
            return true;

        op0 = op1 = null;
        return false;
    }

    private static Instruction? Def(LocalVariable? local, Dictionary<LocalVariable, Instruction> defOf)
        => local != null && defOf.TryGetValue(local, out var def) ? def : null;

    private static LocalVariable? AsLocal(IOperand operand) => operand as LocalVariable;

    private static bool IsZeroConstant(IOperand operand) => operand is Immediate { Value: 0 };
}
