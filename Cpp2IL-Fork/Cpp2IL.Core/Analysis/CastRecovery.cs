using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Removes the inlined cast checks il2cpp emits for <c>castclass</c> and <c>unbox</c>.
///
/// A C# <c>(Foo)x</c> does not survive as a call: il2cpp inlines <c>Class::HasParent</c> (and, for a
/// boxed value type, the element-class compare from <c>Object::Unbox</c>) straight into the caller, so
/// what is left in the binary is pointer arithmetic over <c>Il2CppClass</c> ending in a throw. None of
/// that arithmetic can be expressed in C#, and none of its operands resolve to a managed field, so the
/// region prints as a chain of fabricated <c>(IntPtr)0 &gt;= (IntPtr)0</c> comparisons followed by
/// <c>throw new InvalidCastException()</c>. IL puts the check inside the cast opcode, so the whole
/// region is redundant once it is recognised, and dropping it is the same excision
/// <see cref="InjectedCheckRemover"/> performs for the injected null and bounds checks.
///
/// Both recognised shapes begin with a comparison of the same offset read off two <em>different</em>
/// Il2CppClass pointers, and both are anchored on a conditional jump into a block that does nothing
/// but throw a helper-raised InvalidCastException:
///
/// <code>
/// // castclass, Class::HasParent, two blocks:
/// klass = [obj + 0]                                  // Il2CppObject::klass
/// if ([klass + D] &lt; [target + D]) throw            // typeHierarchyDepth
/// hierarchy = [klass + H]                            // typeHierarchy
/// if (hierarchy[[target + D] - 1] != target) throw   // typeHierarchy[depth - 1]
///
/// // unbox, Object::Unbox, one block:
/// klass = [obj + 0]
/// if ([klass + E] != [target + E]) throw             // element_class
/// </code>
///
/// The offsets D, H and E are never named. They fall out of the shape itself - D and E are whatever
/// offset is read off both class pointers and compared, H is whatever offset feeds the scaled
/// hierarchy index - which keeps this working across the Il2CppClass layout changes that
/// <see cref="Il2CppClassUsefulOffsets"/> and <see cref="MetadataInitGuardRemover"/> disagree about.
///
/// Only the throwing forms are handled. An <c>x as Foo</c> compiles the same comparisons into a
/// conditional null rather than a throw, and a cast to an interface goes through the far larger
/// inlined <c>Class::IsAssignableFrom</c>, whose only throw is an ordinary
/// <c>if (result == null) throw</c> on a value that region has already computed. Neither carries
/// anything that separates it from real code, so both are deliberately left alone - CPP2IL_CASTDIAG
/// counts what that leaves behind.
/// </summary>
public static class CastRecovery
{
    // Off by default: when this fires it deletes blocks, so a false positive would delete real code.
    // On by default (CPP2IL_CASTCLASS=0 disables) once measured: markers 1,495 -> 1,490, clean types
    // 42.9% -> 43.1%, STRICT 11,162 -> 11,178, method count unchanged. It recovers real code rather than
    // merely quieting an error, which is why it earns the default despite removing blocks when it fires.
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("CPP2IL_CASTCLASS") != "0";

    // 将 ARM64 / x64 内联的非抛出 `is` / `as`（typeHierarchyDepth + typeHierarchy[depth - 1]）还原为 CIL `isinst`。
    // 可通过 CPP2IL_ISINST_RECOVERY=0 关闭以做 A/B 回归。
    public static readonly bool IsInstanceRecoveryEnabled = Environment.GetEnvironmentVariable("CPP2IL_ISINST_RECOVERY") != "0";

    // CPP2IL_CASTDIAG=1 classifies every guard that jumps into an InvalidCastException throw block,
    // matched or not, so the miss rate is measurable without changing the output. CPP2IL_CASTDUMP=kind
    // then prints the first few guards of one kind in full.
    private static readonly bool Diag = Environment.GetEnvironmentVariable("CPP2IL_CASTDIAG") == "1";

    private static readonly ConcurrentDictionary<string, long> Counts = new();
    private static int _hooked;
    private static int _dumped;

    private const string InvalidCast = "System.InvalidCastException";

    public static void Run(MethodAnalysisContext method)
    {
        if (!Enabled && !Diag)
            return;

        if (Diag)
            HookDiagOutput();

        var cfg = method.ControlFlowGraph!;
        var pointerSize = method.AppContext.Binary.is32Bit ? 4 : 8;
        var definitions = BuildDefMap(cfg);

        // Collect before rewriting: matching walks successors, and excising rewrites them. The second
        // block of a HasParent pair is itself a guard into the same thrower, so remember which blocks
        // an earlier match already accounted for and do not re-read them as candidates of their own.
        var guards = new List<(Block guard, Block thrower)>();
        var claimed = new HashSet<Block>();

        foreach (var block in cfg.Blocks)
        {
            if (claimed.Contains(block) || ThrowTargetOf(block) is not { } thrower)
                continue;

            if (ClassFieldCompare(block, definitions) is not { } compare)
            {
                Report(method, block, thrower, UnmatchedKind(block, definitions));
                continue;
            }

            // typeHierarchyDepth is compared for ordering and needs its second block to be a cast;
            // element_class is compared for inequality and is the whole check on its own.
            if (!compare.Ordered)
            {
                Count("matched.unbox");
                guards.Add((block, thrower));
            }
            else if (HierarchyCheckAfter(block, thrower, compare, definitions, pointerSize) is { } hierarchyCheck)
            {
                Count("matched.castclass");
                guards.Add((block, thrower));
                guards.Add((hierarchyCheck, thrower));
                claimed.Add(hierarchyCheck);
            }
            else
            {
                Report(method, block, thrower, "unmatched.hierarchy");
            }
        }

        if (!Enabled)
            return;

        var changed = false;

        if (guards.Count > 0)
        {
            foreach (var (guard, thrower) in guards)
                DropGuard(guard, thrower);

            foreach (var thrower in guards.Select(pair => pair.thrower).Distinct())
                Count(thrower.Predecessors.Count == 0 ? "removed.throwBlock" : "kept.throwBlock");

            changed = true;
        }

        if (IsInstanceRecoveryEnabled)
        {
            // 在 castclass 消除后，继续识别非抛出形态的 `is` / `as`（两块共享同一失败目标 failBlock）并还原为 CIL `isinst`
            if (RecoverIsInstanceChecks(method, cfg, definitions, claimed, pointerSize))
                changed = true;
        }

        if (!changed)
            return;

        // The thrower is now unreachable - unless an unrecognised guard still reaches it - and the
        // class-pointer arithmetic that fed the tests has no remaining consumer.
        cfg.RemoveUnreachableBlocks();
        DeadCodeEliminator.Run(cfg);
    }

    // Neutralises the jump into target, keeping SSA Phi operand indices aligned with target.Predecessors.
    private static void DropGuard(Block guard, Block target)
    {
        if (guard.Instructions.Count == 0 || guard.Instructions[^1].OpCode != OpCode.ConditionalJump)
            return;

        guard.Instructions[^1].OpCode = OpCode.Nop;
        guard.Instructions[^1].SetOperands();

        guard.Successors.Remove(target);
        var predIndex = target.Predecessors.IndexOf(guard);
        if (predIndex >= 0)
        {
            foreach (var phi in target.Instructions)
            {
                if (phi.OpCode == OpCode.Phi && 1 + predIndex < phi.Operands.Count)
                    phi.RemoveOperandAt(1 + predIndex);
            }
            target.Predecessors.RemoveAt(predIndex);
        }
        guard.CalculateBlockType();
    }

    /// <summary>
    /// 识别 IL2CPP 内联的非抛出 `is` / `as` 类型检查（两块串联跳向同一失败块 `failBlock`）：
    /// <code>
    /// depthBlock: if ([objKlass + D] &lt; [target + D]) goto failBlock;
    /// hierBlock:  if ([([objKlass + H] + ([target + D] &lt;&lt; log2(ptr))) - ptr] != target) goto failBlock;
    /// </code>
    /// 当能唯一追溯到 <c>objKlass = [obj + 0]</c> 且目标类型为可 <c>isinst</c> 的托管类型时，
    /// 将 `depthBlock` 条件改写为 <c>IsInstance tmp, TargetType, obj; CheckEqual cond, tmp, 0</c>，并移除 `hierBlock -> failBlock` 冗余守卫。
    /// </summary>
    private static bool RecoverIsInstanceChecks(
        MethodAnalysisContext method,
        ISILControlFlowGraph cfg,
        Dictionary<LocalVariable, Instruction> definitions,
        HashSet<Block> claimed,
        int pointerSize)
    {
        var matches = new List<(Block DepthBlock, Block HierBlock, Block HierFailBlock, Instruction DepthCompare, bool DepthJumpsToHier, LocalVariable ObjLocal, TypeAnalysisContext TargetType)>();

        foreach (var depthBlock in cfg.Blocks)
        {
            if (claimed.Contains(depthBlock) || depthBlock.BlockType != BlockType.TwoWay || depthBlock.Instructions.Count == 0)
                continue;

            var term = depthBlock.Instructions[^1];
            if (term.OpCode != OpCode.ConditionalJump || term.Operands is not [Block depthTaken, LocalVariable])
                continue;

            // 排除已被 ThrowTargetOf 处理过的 castclass 抛出块
            if (ThrowTargetOf(depthBlock) != null)
                continue;

            if (ClassFieldCompare(depthBlock, definitions, allowInvertedOrdered: true) is not { Ordered: true } compare)
                continue;

            var targetType = ClassOf(compare.Target);
            if (targetType == null || targetType.IsValueType
                || targetType is RuntimeClassTypeAnalysisContext or RgctxTableTypeAnalysisContext
                    or MethodRgctxTableTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext
                    or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext
                    or ByRefTypeAnalysisContext or PointerTypeAnalysisContext)
                continue;

            var depthCompare = ConditionDefinition(depthBlock, definitions);
            if (depthCompare == null || depthCompare.Operands.Count == 0 || depthCompare.Operands[0] is not LocalVariable)
                continue;

            var depthFall = depthBlock.Successors.FirstOrDefault(s => s != depthTaken);
            if (depthFall == null)
                continue;

            // Determine polarity:
            //   Form A (CheckLess: objDepth < targetDepth): taken -> failBlock, fall -> hierBlock
            //   Form B (CheckGreaterOrEqual: objDepth >= targetDepth): taken -> hierBlock, fall -> failBlock
            // Also handles swapped operand order (targetDepth > objDepth / targetDepth <= objDepth).
            var depthJumpsToHier = depthCompare.OpCode switch
            {
                OpCode.CheckGreaterOrEqual => IsSameClassFieldSide(depthCompare.Operands[1], compare.Klass, definitions),
                OpCode.CheckLessOrEqual => IsSameClassFieldSide(depthCompare.Operands[1], compare.Target, definitions),
                OpCode.CheckLess => !IsSameClassFieldSide(depthCompare.Operands[1], compare.Klass, definitions),
                OpCode.CheckGreater => !IsSameClassFieldSide(depthCompare.Operands[1], compare.Target, definitions),
                _ => false,
            };

            var hierBlock = depthJumpsToHier ? depthTaken : depthFall;
            var depthFailBlock = depthJumpsToHier ? depthFall : depthTaken;

            if (hierBlock == depthBlock || claimed.Contains(hierBlock))
                continue;

            if (hierBlock.BlockType != BlockType.TwoWay || hierBlock.Predecessors.Count != 1 || hierBlock.Instructions.Count == 0)
                continue;

            var hierTerm = hierBlock.Instructions[^1];
            if (hierTerm.OpCode != OpCode.ConditionalJump || hierTerm.Operands is not [Block hierTaken, _])
                continue;

            var hierCompare = ConditionDefinition(hierBlock, definitions);
            if (hierCompare is not { OpCode: OpCode.CheckNotEqual or OpCode.CheckEqual })
                continue;

            if (!MatchesHierarchyComparison(hierCompare, compare, definitions, pointerSize))
                continue;

            var hierFall = hierBlock.Successors.FirstOrDefault(s => s != hierTaken);
            if (hierFall == null)
                continue;

            // For CheckNotEqual, taken is fail; for CheckEqual, fall is fail.
            var hierFailBlock = hierCompare.OpCode == OpCode.CheckNotEqual ? hierTaken : hierFall;
            var hierPassBlock = hierCompare.OpCode == OpCode.CheckNotEqual ? hierFall : hierTaken;

            if (hierFailBlock != depthFailBlock && !AreEquivalentIsInstFailBlocks(depthFailBlock, hierFailBlock))
                continue;

            var objLocal = TraceObjectOfClassPointer(compare.Klass, definitions);
            if (objLocal == null)
                continue;

            // Only drop guard on hierBlock when hierFailBlock is the taken edge (CheckNotEqual) or invert if CheckEqual
            if (hierCompare.OpCode != OpCode.CheckNotEqual)
                continue;

            matches.Add((depthBlock, hierBlock, hierFailBlock, depthCompare, depthJumpsToHier, objLocal, targetType));
            claimed.Add(depthBlock);
            claimed.Add(hierBlock);
        }

        if (matches.Count == 0)
            return false;

        var tempSeq = 0;
        foreach (var (depthBlock, hierBlock, hierFailBlock, depthCompare, depthJumpsToHier, objLocal, targetType) in matches)
        {
            var cmpIdx = depthBlock.Instructions.IndexOf(depthCompare);
            if (cmpIdx < 0)
                continue;

            var condLocal = (LocalVariable)depthCompare.Operands[0];
            var isInstTmp = new LocalVariable($"isInst_{depthBlock.ID}_{tempSeq++}", new Register(null, $"ISINST_{depthBlock.ID}_{tempSeq}"))
            {
                Type = targetType,
            };
            method.Locals.Add(isInstTmp);

            var isInstInstr = new Instruction(depthCompare.Index, OpCode.IsInstance, isInstTmp, targetType, objLocal);
            depthBlock.Instructions.Insert(cmpIdx, isInstInstr);

            depthCompare.OpCode = depthJumpsToHier ? OpCode.CheckNotEqual : OpCode.CheckEqual;
            depthCompare.SetOperands(condLocal, isInstTmp, new Immediate(0));

            DropGuard(hierBlock, hierFailBlock);
        }

        return true;
    }

    private static bool IsSameClassFieldSide(IOperand side, LocalVariable expectedClass, Dictionary<LocalVariable, Instruction> definitions) =>
        FieldRead(side, definitions) is { } read && SameClassPointer(read.Base, expectedClass, definitions);

    /// <summary>
    /// Recognises ARM64 CSEL-split duplicate failure blocks: both blocks have no side effects,
    /// lead to the exact same successor merge block, and either both are trivial forwarding/empty blocks
    /// or both assign the exact same constant (e.g. <c>Immediate:0</c> = <c>null</c>) into the same
    /// destination (or Phi slot) of the shared merge block.
    /// </summary>
    private static bool AreEquivalentIsInstFailBlocks(Block a, Block b)
    {
        if (a == b)
            return true;

        var targetA = SingleEffectiveSuccessor(a);
        var targetB = SingleEffectiveSuccessor(b);
        if (targetA == null || targetA != targetB)
            return false;

        var valA = ExtractSingleConstantAssign(a, targetA);
        var valB = ExtractSingleConstantAssign(b, targetB);
        if (valA.Ok && valB.Ok)
            return valA.HasValue == valB.HasValue && (!valA.HasValue || valA.Value == valB.Value);

        return false;
    }

    private static Block? SingleEffectiveSuccessor(Block block)
    {
        if (block.Successors.Count != 1)
            return null;
        var succ = block.Successors[0];
        // Follow a single empty/jump-only forwarding trampoline
        if (succ.Successors.Count == 1 && succ.Instructions.All(i => i.OpCode is OpCode.Nop or OpCode.Jump))
            return succ.Successors[0];
        return succ;
    }

    private static (bool Ok, bool HasValue, long Value) ExtractSingleConstantAssign(Block block, Block merge)
    {
        LocalVariable? assignedLocal = null;
        long? assignedConst = null;

        foreach (var ins in block.Instructions)
        {
            if (ins.OpCode is OpCode.Nop or OpCode.Jump)
                continue;
            if (ins.OpCode == OpCode.Move && ins.Operands is [LocalVariable dst, Immediate imm])
            {
                if (assignedConst != null)
                    return (false, false, 0);
                assignedLocal = dst;
                assignedConst = imm.Value;
                continue;
            }
            return (false, false, 0);
        }

        if (assignedConst != null)
            return (true, true, assignedConst.Value);

        // Check if merge has a single Phi reading an Immediate directly for this predecessor edge
        var predIdx = merge.Predecessors.IndexOf(block);
        if (predIdx >= 0)
        {
            foreach (var ins in merge.Instructions)
            {
                if (ins.OpCode == OpCode.Phi && 1 + predIdx < ins.Operands.Count && ins.Operands[1 + predIdx] is Immediate imm)
                    return (true, true, imm.Value);
            }
        }

        return (true, false, 0);
    }

    private static LocalVariable? TraceObjectOfClassPointer(LocalVariable klassLocal, Dictionary<LocalVariable, Instruction> definitions)
    {
        var visited = new HashSet<LocalVariable>();
        return TraceInner(klassLocal);

        LocalVariable? TraceInner(LocalVariable current)
        {
            if (!visited.Add(current) || !definitions.TryGetValue(current, out var def))
                return null;

            if (def.OpCode == OpCode.Move && def.Operands.Count >= 2)
            {
                if (def.Operands[1] is MemoryOperand { Base: LocalVariable obj, Index: null, Scale: 0, Addend: 0 })
                {
                    if (obj.Type is RuntimeClassTypeAnalysisContext or RgctxTableTypeAnalysisContext
                        or MethodRgctxTableTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext
                        or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext)
                        return null;
                    return obj;
                }

                if (def.Operands[1] is LocalVariable prev)
                    return TraceInner(prev);
            }
            else if (def.OpCode == OpCode.Phi && def.Operands.Count >= 2)
            {
                LocalVariable? common = null;
                for (var i = 1; i < def.Operands.Count; i++)
                {
                    if (def.Operands[i] is not LocalVariable src)
                        return null;
                    var resolved = TraceInner(src);
                    if (resolved == null)
                        return null;
                    if (common == null)
                        common = resolved;
                    else if (!ReferenceEquals(common, resolved))
                        return null;
                }
                return common;
            }

            return null;
        }
    }

    /// <summary>
    /// The block this one conditionally jumps to, if that block does nothing but throw an
    /// InvalidCastException, else null.
    ///
    /// The exception must arrive as a type operand rather than as a local: that is the form
    /// <see cref="ThrowHelperRecovery"/> produces for the shared il2cpp throw helper. A cast check the
    /// user wrote by hand constructs the exception first, so its Throw carries the newobj'd local, and
    /// requiring the helper form is what keeps a hand-written
    /// <c>if (...) throw new InvalidCastException()</c> out of this pass.
    /// </summary>
    private static Block? ThrowTargetOf(Block block)
    {
        if (block.BlockType != BlockType.TwoWay || block.Instructions.Count == 0)
            return null;

        var terminator = block.Instructions[^1];

        if (terminator.OpCode != OpCode.ConditionalJump || terminator.Operands[0] is not Block target)
            return null;

        var throws = false;

        foreach (var instruction in target.Instructions)
        {
            switch (instruction.OpCode)
            {
                case OpCode.Nop or OpCode.Interrupt:
                case OpCode.Return or OpCode.Jump when throws:
                    continue;

                case OpCode.Throw when !throws
                    && instruction.Operands is [TypeAnalysisContext { FullName: InvalidCast }]:
                    throws = true;
                    continue;

                default:
                    return null;
            }
        }

        return throws ? target : null;
    }

    /// <summary>The two class pointers a guard compares a shared field of, and how it compares them.</summary>
    private readonly record struct ClassCompare(LocalVariable Klass, LocalVariable Target, long Addend, bool Ordered);

    /// <summary>
    /// Reads a guard as "the same offset, read off two different Il2CppClass pointers, compared".
    ///
    /// That is the signature both cast checks share, and it pins the field down without needing to know
    /// which field it is: ordinary code has no reason to read one offset off two class pointers and
    /// compare the results, still less to throw InvalidCastException when the comparison fails.
    /// </summary>
    private static ClassCompare? ClassFieldCompare(Block guard, Dictionary<LocalVariable, Instruction> definitions, bool allowInvertedOrdered = false)
    {
        if (ConditionDefinition(guard, definitions) is not { } comparison)
            return null;

        // klass->depth < target->depth means klass sits too high to be below target in the hierarchy;
        // accept the mirrored spelling of the same test. For non-throwing `is`/`as`, ARM64 also emits
        // the inverted polarity `klass->depth >= target->depth` jumping directly to the hierarchy check.
        // Inequality is the unbox element-class check.
        var (left, right, ordered) = comparison.OpCode switch
        {
            OpCode.CheckLess => (comparison.Operands[1], comparison.Operands[2], true),
            OpCode.CheckGreater => (comparison.Operands[2], comparison.Operands[1], true),
            OpCode.CheckGreaterOrEqual when allowInvertedOrdered => (comparison.Operands[1], comparison.Operands[2], true),
            OpCode.CheckLessOrEqual when allowInvertedOrdered => (comparison.Operands[2], comparison.Operands[1], true),
            OpCode.CheckNotEqual => (comparison.Operands[1], comparison.Operands[2], false),
            _ => (null, null, false),
        };

        if (FieldRead(left, definitions) is not { } klassField || FieldRead(right, definitions) is not { } targetField
            || klassField.Addend <= 0 || klassField.Addend != targetField.Addend)
            return null;

        // The right-hand side is the cast target, so it has to be a class pointer we can name. The left
        // is only ever the class of the object being cast, which the rest of the shape pins down
        // anyway, so an untyped local there is not a reason to give up.
        if (klassField.Base is not LocalVariable klass
            || targetField.Base is not LocalVariable { Type: RuntimeClassTypeAnalysisContext } target
            || ReferenceEquals(klass, target))
            return null;

        return new ClassCompare(klass, target, klassField.Addend, ordered);
    }

    /// <summary>
    /// The block holding the second half of an inlined <c>Class::HasParent</c>, if it follows the depth
    /// check and throws to the same block, else null.
    /// </summary>
    private static Block? HierarchyCheckAfter(Block depthCheck, Block thrower, ClassCompare compare,
        Dictionary<LocalVariable, Instruction> definitions, int pointerSize)
    {
        var hierarchyCheck = depthCheck.Successors.FirstOrDefault(successor => successor != thrower);

        if (hierarchyCheck == null || hierarchyCheck == depthCheck
            || ThrowTargetOf(hierarchyCheck) != thrower
            || ConditionDefinition(hierarchyCheck, definitions) is not { OpCode: OpCode.CheckNotEqual } comparison)
            return null;

        return MatchesHierarchyComparison(comparison, compare, definitions, pointerSize) ? hierarchyCheck : null;
    }

    /// <summary>
    /// 验证比较指令是否为 <c>typeHierarchy[target.typeHierarchyDepth - 1] != target</c>，
    /// 同时兼容 x86-64 SIB 形态 <c>[hierarchy - ptr + depth * ptr] != target</c> 与
    /// ARM64 三指令形态 <c>ShiftLeft(depth, log2(ptr)) + Add(hierarchy, shifted) + [addr - ptr] != target</c>。
    /// </summary>
    private static bool MatchesHierarchyComparison(
        Instruction comparison,
        ClassCompare compare,
        Dictionary<LocalVariable, Instruction> definitions,
        int pointerSize)
    {
        // 1) x86-64 SIB 形态: [hierarchy - pointerSize + depth * pointerSize] != target
        var (element, expected) = Sides(comparison, side =>
            side is MemoryOperand { Scale: > 0 }
            || (side is LocalVariable lv && Definition(lv, definitions) is { OpCode: OpCode.Move, Operands: [_, MemoryOperand { Scale: > 0 }] }));
        var indexedMem = element switch
        {
            MemoryOperand m => (MemoryOperand?)m,
            LocalVariable lv when Definition(lv, definitions) is { OpCode: OpCode.Move, Operands: [_, MemoryOperand m] } => m,
            _ => null,
        };
        if (indexedMem is { } indexed
            && indexed.Scale == pointerSize
            && SignedAddend(indexed.Addend) == -pointerSize
            && indexed.Index is LocalVariable index
            && indexed.Base is LocalVariable hierarchy)
        {
            if (FieldRead(index, definitions) is { } indexSource
                && indexSource.Addend == compare.Addend
                && SameClassPointer(indexSource.Base, compare.Target, definitions)
                && FieldRead(hierarchy, definitions) is { } hierarchySource
                && hierarchySource.Addend > 0 && hierarchySource.Addend != compare.Addend
                && SameClassPointer(hierarchySource.Base, compare.Klass, definitions)
                && DescribesSameClass(expected, compare.Target))
            {
                return true;
            }
        }

        // 2) ARM64 三指令形态:
        //    shifted = ShiftLeft([target + D], log2(pointerSize))  或 Multiply([target + D], pointerSize)
        //    addr    = Add([klass + H], shifted)
        //    slot    = [addr - pointerSize]
        //    slot != target
        // 注意：本 Pass 运行在 SSA 阶段（Simplifier 之前），CheckNotEqual 操作数通常是保存加载结果的 LocalVariable，必须经 FieldRead 解包！
        var (armElement, armExpected) = Sides(comparison, side =>
            FieldRead(side, definitions) is { Index: null, Scale: 0 } mem && SignedAddend(mem.Addend) == -pointerSize);
        if (FieldRead(armElement, definitions) is { Base: LocalVariable addrLocal, Index: null, Scale: 0 } armMem
            && SignedAddend(armMem.Addend) == -pointerSize
            && DescribesSameClass(armExpected, compare.Target)
            && Definition(addrLocal, definitions) is { OpCode: OpCode.Add, Operands.Count: >= 3 } addDef)
        {
            var expectedShift = pointerSize == 8 ? 3L : 2L;
            if (TryMatchArm64HierarchyAdd(addDef.Operands[1], addDef.Operands[2], expectedShift, pointerSize, compare, definitions)
                || TryMatchArm64HierarchyAdd(addDef.Operands[2], addDef.Operands[1], expectedShift, pointerSize, compare, definitions))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryMatchArm64HierarchyAdd(
        IOperand hierarchyOp,
        IOperand shiftedOp,
        long expectedShift,
        int pointerSize,
        ClassCompare compare,
        Dictionary<LocalVariable, Instruction> definitions)
    {
        if (FieldRead(hierarchyOp, definitions) is not { } hierarchySource
            || hierarchySource.Addend <= 0 || hierarchySource.Addend == compare.Addend
            || !SameClassPointer(hierarchySource.Base, compare.Klass, definitions))
            return false;

        if (shiftedOp is not LocalVariable shiftedLocal
            || Definition(shiftedLocal, definitions) is not { Operands.Count: >= 3 } scaleDef)
            return false;

        IOperand? depthOperand = null;
        if (scaleDef.OpCode == OpCode.ShiftLeft && scaleDef.Operands[2] is Immediate shiftImm && shiftImm.Value == expectedShift)
            depthOperand = scaleDef.Operands[1];
        else if (scaleDef.OpCode == OpCode.Multiply)
        {
            if (scaleDef.Operands[2] is Immediate mulImm2 && mulImm2.Value == pointerSize)
                depthOperand = scaleDef.Operands[1];
            else if (scaleDef.Operands[1] is Immediate mulImm1 && mulImm1.Value == pointerSize)
                depthOperand = scaleDef.Operands[2];
        }

        if (depthOperand == null)
            return false;

        return FieldRead(depthOperand, definitions) is { } indexSource
            && indexSource.Addend == compare.Addend
            && SameClassPointer(indexSource.Base, compare.Target, definitions);
    }

    private static bool SameClassPointer(IOperand? a, IOperand? b, Dictionary<LocalVariable, Instruction> definitions)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is LocalVariable la && b is LocalVariable lb)
        {
            var objA = TraceObjectOfClassPointer(la, definitions);
            var objB = TraceObjectOfClassPointer(lb, definitions);
            if (objA != null && ReferenceEquals(objA, objB))
                return true;
            if (ClassOf(la) is { } ca && ClassOf(lb) is { } cb && ReferenceEquals(ca, cb))
                return true;
        }
        return false;
    }

    // Orders a comparison's two operands so the one the caller is looking for comes first.
    private static (IOperand?, IOperand?) Sides(Instruction comparison, Func<IOperand?, bool> isFirst)
    {
        var left = comparison.Operands[1];
        var right = comparison.Operands[2];

        return isFirst(left) ? (left, right) : (right, left);
    }

    // The managed type an Il2CppClass* operand names, whether it arrives as the resolved type, as a
    // runtime class pointer, or as a local carrying either.
    private static TypeAnalysisContext? ClassOf(IOperand? operand) => operand switch
    {
        RuntimeClassTypeAnalysisContext { RepresentedType: { } represented } => represented,
        LocalVariable { Type: RuntimeClassTypeAnalysisContext { RepresentedType: { } represented } } => represented,
        RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext or StaticFieldStorageTypeAnalysisContext => null,
        TypeAnalysisContext type => type,
        _ => null,
    };

    private static bool DescribesSameClass(IOperand? operand, LocalVariable target) =>
        ClassOf(operand) is { } named && ReferenceEquals(named, ClassOf(target));

    // A negative displacement arrives zero-extended from its 32-bit encoding, so -8 reads back as
    // 0xFFFFFFF8. Nothing in an Il2CppClass lives four gigabytes in, so any such value is the negative
    // it was written as.
    private static long SignedAddend(long addend) =>
        addend is > int.MaxValue and <= uint.MaxValue ? addend - 0x1_0000_0000L : addend;

    /// <summary>
    /// The unindexed <c>[base + offset]</c> load an operand denotes, either directly or through the
    /// single Move that copied it into a local.
    ///
    /// The indirection matters because this pass runs while these values still live in SSA locals: copy
    /// propagation folds a load into its consumer only when there is exactly one, and the depth read on
    /// the target has two - the comparison and the hierarchy index - so it stays behind a local.
    /// </summary>
    private static MemoryOperand? FieldRead(IOperand? operand, Dictionary<LocalVariable, Instruction> definitions, int depth = 0)
    {
        if (depth > 4)
            return null;

        if (operand is LocalVariable local && Definition(local, definitions) is { } def)
        {
            if (def.OpCode == OpCode.Move && def.Operands.Count >= 2)
                return FieldRead(def.Operands[1], definitions, depth + 1);

            if (def.OpCode == OpCode.Phi && def.Operands.Count >= 2)
            {
                MemoryOperand? common = null;
                for (var i = 1; i < def.Operands.Count; i++)
                {
                    var branchMem = FieldRead(def.Operands[i], definitions, depth + 1);
                    if (branchMem == null)
                        return null;
                    if (common == null)
                        common = branchMem;
                    else if (!SameClassPointer(common.Value.Base, branchMem.Value.Base, definitions) || common.Value.Addend != branchMem.Value.Addend)
                        return null;
                }
                return common;
            }

            return null;
        }

        return operand is MemoryOperand { Index: null, Scale: 0 } memory ? memory : null;
    }

    // The comparison feeding a block's conditional jump, if the condition is a local defined in that
    // same block - a condition computed elsewhere is not part of this cast region.
    private static Instruction? ConditionDefinition(Block block, Dictionary<LocalVariable, Instruction> definitions)
    {
        if (block.Instructions[^1].Operands is not [_, LocalVariable condition])
            return null;

        return Definition(condition, definitions) is { } definition && block.Instructions.Contains(definition)
            ? definition
            : null;
    }

    private static Instruction? Definition(LocalVariable local, Dictionary<LocalVariable, Instruction> definitions) =>
        definitions.TryGetValue(local, out var definition) ? definition : null;

    // Single-assignment, so one definition per local. This pass runs in SSA form for exactly that
    // reason: every operand the match walks back through has one stable definition.
    private static Dictionary<LocalVariable, Instruction> BuildDefMap(ISILControlFlowGraph cfg)
    {
        var definitions = new Dictionary<LocalVariable, Instruction>();

        foreach (var instruction in cfg.Instructions)
            if (instruction.Destination is LocalVariable local)
                definitions[local] = instruction;

        return definitions;
    }

    private static void Report(MethodAnalysisContext method, Block block, Block thrower, string kind)
    {
        if (!Diag)
            return;

        Count(kind);
        DumpUnmatched(method, block, thrower, kind);
    }

    // Why a guard we could not claim was rejected, so the families left behind are countable rather
    // than guessed at. Diagnostic only.
    private static string UnmatchedKind(Block block, Dictionary<LocalVariable, Instruction> definitions)
    {
        if (ConditionDefinition(block, definitions) is not { } comparison)
            return "unmatched.conditionNotLocal";

        return comparison.OpCode switch
        {
            OpCode.CheckEqual when comparison.Operands.Any(operand => operand is Immediate { Value: 0 }) => "unmatched.isinstNull",
            OpCode.CheckEqual => "unmatched.equality",
            OpCode.CheckNotEqual when comparison.Operands.Any(operand => operand is MemoryOperand { Scale: > 0 }) => "unmatched.indexed",
            OpCode.CheckNotEqual => "unmatched.inequality",
            OpCode.CheckLess or OpCode.CheckGreater or OpCode.CheckLessOrEqual or OpCode.CheckGreaterOrEqual => "unmatched.ordering",
            _ => "unmatched." + comparison.OpCode,
        };
    }

    private static void Count(string bucket)
    {
        if (Diag)
            Counts.AddOrUpdate(bucket, 1, (_, value) => value + 1);
    }

    // Prints the first few guards of a chosen kind (CPP2IL_CASTDUMP) in full, so a family that did not
    // match can be read rather than guessed at. Diagnostic only.
    private static void DumpUnmatched(MethodAnalysisContext method, Block block, Block thrower, string kind)
    {
        var wanted = Environment.GetEnvironmentVariable("CPP2IL_CASTDUMP");

        if (wanted == null || !kind.Contains(wanted) || Interlocked.Increment(ref _dumped) > 4)
            return;

        var text = new StringBuilder($"[CASTDUMP] {kind} in {method.DeclaringType?.FullName}::{method.Name}\n");

        foreach (var neighbour in new[] { block }.Concat(block.Successors).Distinct())
        {
            text.AppendLine($"[CASTDUMP]   block {neighbour.ID} [{neighbour.BlockType}]{(neighbour == thrower ? " <thrower>" : "")}");

            foreach (var instruction in neighbour.Instructions.Where(i => i.OpCode != OpCode.Nop))
                text.AppendLine($"[CASTDUMP]     {instruction.OpCode,-16} {string.Join("  |  ", instruction.Operands.Select(Describe))}");
        }

        Console.WriteLine(text.ToString());
    }

    private static string Describe(IOperand? operand) => operand switch
    {
        LocalVariable local => $"{local.Name}({local.Type?.FullName ?? "?"})",
        MemoryOperand memory => $"MEM{memory}{{base:{(memory.Base as LocalVariable)?.Type?.FullName ?? "?"}}}",
        Block target => $"Block:{target.ID}",
        _ => $"{operand?.GetType().Name}:{operand}",
    };

    private static void HookDiagOutput()
    {
        if (Interlocked.Exchange(ref _hooked, 1) != 0)
            return;

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            Console.WriteLine("[CASTDIAG] guards jumping into an InvalidCastException throw block:");
            foreach (var pair in Counts.OrderByDescending(entry => entry.Value))
                Console.WriteLine($"[CASTDIAG]   {pair.Key,-30} {pair.Value}");
        };
    }
}
