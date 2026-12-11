using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// SSA 跨分支指针 Phi 只读解引用恢复（典型由 Clang 尾部合并产生）：
/// 当不同分支各自计算指向托管数组元素/子字段或对象实例字段的内部指针（如 <c>arr + 32</c> 与 <c>arr + 48</c>，
/// 或 <c>obj + offA</c> 与 <c>obj + offB</c>）并在汇合块通过 <c>Phi</c> 合并后仅做只读内存加载 <c>[ptr + extraOff]</c> 时，
/// 将对应的托管读取安全提升回各前驱块末尾，并在汇合块合并为强类型值 <c>Phi</c>。
/// 100% 通用基于 SSA 数据流与元数据布局，同时根治 <c>CS0019 (T[] + int / Class + int)</c> 与对应的 <c>Unmanaged memory load</c>。
/// </summary>
public static class PointerPhiRecovery
{
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("CPP2IL_POINTER_PHI") != "0";

    private readonly record struct DecomposedPointer(
        IOperand? BaseOperand,
        TypeAnalysisContext BaseType,
        long ByteOffset,
        Instruction? SourceDefInstr,
        Block? SourceDefBlock,
        bool IsStaticStorage = false);

    private enum LoadKind
    {
        ArrayElement,
        ArrayStructField,
        InstanceField,
        StaticField,
        StackStructField,
    }

    private readonly record struct ResolvedBranchLoad(
        LoadKind Kind,
        IOperand? BaseOperand,
        TypeAnalysisContext BaseType,
        long ArrayIndex,
        FieldAnalysisContext? OuterField,
        FieldAnalysisContext[]? InnerPath,
        int FieldOffset,
        TypeAnalysisContext ResultType);

    public static bool Run(MethodAnalysisContext method)
    {
        if (!Enabled || method.ControlFlowGraph == null)
            return false;

        var cfg = method.ControlFlowGraph;
        var ptrSize = method.AppContext.Binary.PointerSizeBytes;
        var staticFieldsOffset = (long)Il2CppClassUsefulOffsets.GetStaticFieldsOffset(method.AppContext.MetadataVersion, method.AppContext.Binary.is32Bit);

        // 建立 SSA 单定义映射与定义所在块映射，以及全部使用点索引
        var defs = new Dictionary<LocalVariable, (Instruction Instr, Block Block)?>();
        var uses = new Dictionary<LocalVariable, List<(Block Block, Instruction Instr, int OpIndex)>>();

        foreach (var block in cfg.Blocks)
        {
            foreach (var instr in block.Instructions)
            {
                if (instr.Destination is LocalVariable dest)
                    defs[dest] = defs.ContainsKey(dest) ? null : (instr, block);

                for (var i = 0; i < instr.Operands.Count; i++)
                    CollectLocalRefs(instr.Operands[i], block, instr, i, uses);
            }
        }

        var changed = false;
        var tempId = 0;

        foreach (var phiBlock in cfg.Blocks)
        {
            if (phiBlock.Predecessors.Count < 2)
                continue;

            // 快照当前块内原本的 Phi 列表，因为我们会向块首插入新的值 Phi
            var originalPhis = phiBlock.Instructions.Where(i => i.OpCode == OpCode.Phi).ToList();
            if (originalPhis.Count == 0)
                continue;

            // 计算 phiBlock 中第一条可能产生堆/数组写副作用的指令索引
            var firstSideEffectIdx = FindFirstHeapSideEffectIndex(phiBlock);
            var insertedBaseCache = new Dictionary<(Block Pred, string BaseKey), LocalVariable>();
            var insertedLoadsByPred = new Dictionary<(Block Pred, string BaseKey, long ArrIdx), LocalVariable>();

            foreach (var phi in originalPhis)
            {
                if (phi.Operands.Count != 1 + phiBlock.Predecessors.Count)
                    continue;
                if (phi.Operands[0] is not LocalVariable phiLocal)
                    continue;
                if (!uses.TryGetValue(phiLocal, out var phiUses) || phiUses.Count == 0)
                    continue;

                if (RecoverStringChoice(method, phiBlock, phi, phiLocal, phiUses, firstSideEffectIdx, defs, ptrSize))
                {
                    changed = true;
                    continue;
                }

                // 先尝试分解每个前驱分支对应的 (BaseOperand, ByteOffset)
                var branchCount = phiBlock.Predecessors.Count;
                var decomposed = new DecomposedPointer[branchCount];
                var allDecomposed = true;

                for (var k = 0; k < branchCount; k++)
                {
                    var predBlock = phiBlock.Predecessors[k];
                    var incoming = phi.Operands[1 + k];
                    if (!TryDecomposePointer(incoming, predBlock, defs, staticFieldsOffset, out decomposed[k]))
                    {
                        allDecomposed = false;
                        break;
                    }
                }

                if (!allDecomposed)
                    continue;

                // 快速通道 1：所有前驱均指向完全相同的 (BaseOperand, ByteOffset)（典型如 Clang 尾合并 20 个分支设置 `this.IsEuropean = true`），
                // 此时可直接原地将读写 MemoryOperand `[phiLocal + extraOff]` 改写为 `[ownerLocal + (byteOffset + extraOff)]`！
                if (!decomposed[0].IsStaticStorage
                    && decomposed[0].BaseOperand is LocalVariable commonOwner
                    && decomposed[0].BaseType is not SzArrayTypeAnalysisContext
                    && decomposed[0].BaseType.FullName != "System.Array"
                    && AllBranchesSamePointer(decomposed, commonOwner, decomposed[0].ByteOffset))
                {
                    var rewroteAny = false;
                    foreach (var (_, useInstr, opIndex) in phiUses)
                    {
                        if (ReferenceEquals(useInstr.Destination, phiLocal) && opIndex == 0)
                            continue;
                        if (useInstr.Operands[opIndex] is MemoryOperand { Index: null, Scale: 0, Base: LocalVariable memBase } mem
                            && ReferenceEquals(memBase, phiLocal))
                        {
                            var totalOff = decomposed[0].ByteOffset + mem.Addend;
                            if (totalOff >= 0 && TryResolveBranchLoad(decomposed[0], totalOff, ptrSize, out _))
                            {
                                mem.Base = commonOwner;
                                mem.Addend = totalOff;
                                useInstr.SetOperand(opIndex, mem);
                                rewroteAny = true;
                            }
                        }
                    }

                    if (rewroteAny)
                    {
                        changed = true;
                        continue;
                    }
                }

                // 快速通道 2：所有使用点仅是一条位于 phiBlock 头部（无前置副作用）的常量/支配值写入 `Move [phiLocal + extraOff], rhs`，
                // 且每个前驱分支均解析为具体托管字段 -> 将该字段写入安全提升至各前驱块末尾，并 NOP 原写入。
                if (TryRewriteWriteOnlyPointerPhi(phiBlock, phiLocal, phiUses, firstSideEffectIdx, decomposed, ptrSize, defs))
                {
                    changed = true;
                    continue;
                }

                // 标准通道：phiLocal 的全部使用点均位于 phiBlock 或由 phiBlock 严格支配且沿途无堆写/调用的后继块中
                // （覆盖 ARM64 多分量结构体 CSEL 展开出的连续菱形块链，如 Color/Vector3 的 r/g/b/a 4 连 CSEL），
                // 且均为只读 MemoryOperand { Base == phiLocal, Index == null, Scale == 0 }
                if (!AllUsesAreSafeReadOnlyMemory(phiBlock, phiLocal, phiUses, firstSideEffectIdx, out var usesByExtraOffset))
                    continue;

                // 按不同 extraOffset 分别验证所有前驱是否均可解析为兼容类型的托管读取（引用类型自动取公共基类 LCA）
                foreach (var kv in usesByExtraOffset)
                {
                    var extraOff = kv.Key;
                    var matchingUses = kv.Value;

                    var branchLoads = new ResolvedBranchLoad[branchCount];
                    TypeAnalysisContext? commonType = null;
                    var allResolved = true;

                    for (var k = 0; k < branchCount; k++)
                    {
                        var totalOff = decomposed[k].ByteOffset + extraOff;
                        if (!TryResolveBranchLoad(decomposed[k], totalOff, ptrSize, out var load))
                        {
                            allResolved = false;
                            break;
                        }

                        if (commonType == null)
                        {
                            commonType = load.ResultType;
                        }
                        else if (FindCommonCompatibleType(commonType, load.ResultType) is { } mergedType)
                        {
                            commonType = mergedType;
                        }
                        else
                        {
                            allResolved = false;
                            break;
                        }

                        branchLoads[k] = load;
                    }

                    if (!allResolved || commonType == null)
                        continue;

                    // 全部前驱均成功解析 -> 将托管读取提升至各前驱末尾，并在 phiBlock 插入强类型值 Phi
                    var phiValOperands = new List<IOperand>(1 + branchCount);
                    var phiValLocal = new LocalVariable($"phiVal_{phiBlock.ID}_{tempId++}", new Register(null, $"PHIVAL_{phiBlock.ID}_{tempId}"))
                    {
                        Type = commonType
                    };
                    method.Locals.Add(phiValLocal);
                    phiValOperands.Add(phiValLocal);

                    for (var k = 0; k < branchCount; k++)
                    {
                        var predBlock = phiBlock.Predecessors[k];
                        var load = branchLoads[k];
                        var branchVal = EmitBranchLoad(method, predBlock, load, insertedBaseCache, insertedLoadsByPred, ref tempId);
                        phiValOperands.Add(branchVal);
                    }

                    var newPhi = new Instruction(-1, OpCode.Phi, phiValOperands);
                    var insertPhiPos = 0;
                    while (insertPhiPos < phiBlock.Instructions.Count && phiBlock.Instructions[insertPhiPos].OpCode == OpCode.Phi)
                        insertPhiPos++;
                    phiBlock.Instructions.Insert(insertPhiPos, newPhi);

                    foreach (var (useInstr, opIdx) in matchingUses)
                        useInstr.SetOperand(opIdx, phiValLocal);

                    changed = true;
                }
            }
        }

        return changed;
    }

    // A shared native load may select either a string-literal slot or a string-array slot.
    // Literal resolution has already produced the managed string on the constant edges.
    private static bool RecoverStringChoice(MethodAnalysisContext method, Block join, Instruction phi,
        LocalVariable choice, List<(Block Block, Instruction Instr, int OpIndex)> uses, int firstSideEffect,
        Dictionary<LocalVariable, (Instruction Instr, Block Block)?> defs, int pointerSize)
    {
        if (!phi.Operands.Skip(1).Any(op => op is StringLiteral)
            || !AllUsesAreSafeReadOnlyMemory(join, choice, uses, firstSideEffect, out var offsets)
            || offsets.Count != 1 || !offsets.TryGetValue(0, out var reads)
            || reads.Any(r => r.Item1.OpCode != OpCode.Move || r.Item2 != 1 || r.Item1.Destination is not LocalVariable))
            return false;
        var slots = new List<(int Edge, Block Pred, LocalVariable Array, LocalVariable Index)>();
        for (int i = 1; i < phi.Operands.Count; i++)
        {
            if (phi.Operands[i] is StringLiteral) continue;
            var pred = join.Predecessors[i - 1];
            if (pred.Successors.Count != 1 || phi.Operands[i] is not LocalVariable pointer
                || !defs.TryGetValue(pointer, out var p) || p is not { } address || address.Block != pred
                || address.Instr is not { OpCode: OpCode.Add, Operands: [_, LocalVariable data, Immediate header] }
                || header.Value != 4L * pointerSize || !defs.TryGetValue(data, out var d) || d is not { } sum
                || sum.Instr is not { OpCode: OpCode.Add, Operands: [_, LocalVariable array, LocalVariable scaled] }
                || array.Type is not SzArrayTypeAnalysisContext { ElementType.FullName: "System.String" }
                || !defs.TryGetValue(scaled, out var s) || s is not { } scale
                || scale.Instr is not { OpCode: OpCode.ShiftLeft, Operands: [_, LocalVariable index, Immediate shift] }
                || shift.Value != (pointerSize == 8 ? 3 : 2))
                return false;
            slots.Add((i, pred, array, index));
        }
        if (slots.Count == 0) return false;
        var stringType = method.AppContext.SystemTypes.SystemStringType;
        foreach (var slot in slots)
        {
            var name = $"stringElement_{method.Locals.Count}";
            var element = new LocalVariable(name, new Register(null, name), stringType);
            method.Locals.Add(element);
            int pos = slot.Pred.Instructions.Count;
            if (pos != 0 && !slot.Pred.Instructions[pos - 1].IsFallThrough) pos--;
            slot.Pred.Instructions.Insert(pos, new Instruction(-1, OpCode.Move, element, new ArrayAccess(slot.Array, slot.Index)));
            phi.SetOperand(slot.Edge, element);
        }
        choice.Type = stringType;
        foreach (var (read, operand) in reads)
        {
            read.SetOperand(operand, choice);
            ((LocalVariable)read.Destination!).Type = stringType;
        }
        return true;
    }

    private static bool AllBranchesSamePointer(DecomposedPointer[] decomposed, LocalVariable owner, long byteOffset)
    {
        for (var i = 1; i < decomposed.Length; i++)
        {
            if (decomposed[i].IsStaticStorage
                || !ReferenceEquals(decomposed[i].BaseOperand, owner)
                || decomposed[i].ByteOffset != byteOffset)
                return false;
        }
        return true;
    }

    private static bool TryRewriteWriteOnlyPointerPhi(
        Block phiBlock,
        LocalVariable phiLocal,
        List<(Block Block, Instruction Instr, int OpIndex)> phiUses,
        int firstSideEffectIdx,
        DecomposedPointer[] decomposed,
        int ptrSize,
        Dictionary<LocalVariable, (Instruction Instr, Block Block)?> defs)
    {
        // Locate all non-def uses; require exactly one write `Move [phiLocal + extraOff], rhs` in phiBlock at/before firstSideEffectIdx
        Instruction? singleWrite = null;
        MemoryOperand writeMem = default;
        var instrIndex = new Dictionary<Instruction, int>(phiBlock.Instructions.Count);
        for (var i = 0; i < phiBlock.Instructions.Count; i++)
            instrIndex[phiBlock.Instructions[i]] = i;

        foreach (var (useBlock, useInstr, opIndex) in phiUses)
        {
            if (ReferenceEquals(useInstr.Destination, phiLocal) && opIndex == 0)
                continue;
            if (useBlock != phiBlock || singleWrite != null)
                return false;
            if (useInstr.OpCode != OpCode.Move || opIndex != 0 || useInstr.Operands.Count != 2)
                return false;
            if (!instrIndex.TryGetValue(useInstr, out var pos) || pos > firstSideEffectIdx)
                return false;
            if (useInstr.Operands[0] is not MemoryOperand { Index: null, Scale: 0, Base: LocalVariable mb } m
                || !ReferenceEquals(mb, phiLocal))
                return false;

            singleWrite = useInstr;
            writeMem = m;
        }

        if (singleWrite == null)
            return false;

        // Only hoist when RHS is a pure literal constant (always valid in every predecessor without def-order issues)
        var rhs = singleWrite.Operands[1];
        if (rhs is not (Immediate or FloatLiteral or DoubleLiteral or StringLiteral))
            return false;

        var branchCount = decomposed.Length;
        var resolvedTargets = new FieldReference[branchCount];
        for (var k = 0; k < branchCount; k++)
        {
            var dp = decomposed[k];
            if (dp.IsStaticStorage || dp.BaseOperand is not LocalVariable baseLv)
                return false;
            var totalOff = dp.ByteOffset + writeMem.Addend;
            if (!TryResolveBranchLoad(dp, totalOff, ptrSize, out var load)
                || load.Kind != LoadKind.InstanceField
                || load.OuterField == null)
                return false;

            resolvedTargets[k] = new FieldReference(load.OuterField, baseLv, load.FieldOffset, load.InnerPath);
        }

        for (var k = 0; k < branchCount; k++)
        {
            var pred = phiBlock.Predecessors[k];
            var insertPos = pred.Instructions.Count;
            if (insertPos > 0 && pred.Instructions[insertPos - 1].OpCode is OpCode.Jump or OpCode.ConditionalJump or OpCode.Return or OpCode.IndirectJump or OpCode.Throw)
                insertPos--;
            pred.Instructions.Insert(insertPos, new Instruction(-1, OpCode.Move, resolvedTargets[k], rhs));
        }

        singleWrite.OpCode = OpCode.Nop;
        singleWrite.SetOperands();
        return true;
    }

    private static int FindFirstHeapSideEffectIndex(Block block)
    {
        for (var i = 0; i < block.Instructions.Count; i++)
        {
            var ins = block.Instructions[i];
            if (ins.IsCall || ins.OpCode is OpCode.IndirectCall or OpCode.IndirectJump or OpCode.Throw)
                return i;
            if (ins.OpCode == OpCode.Move && ins.Operands.Count > 0 && ins.Operands[0] is not LocalVariable)
                return i;
        }
        return block.Instructions.Count;
    }

    private static bool AllUsesAreSafeReadOnlyMemory(
        Block phiBlock,
        LocalVariable phiLocal,
        List<(Block Block, Instruction Instr, int OpIndex)> phiUses,
        int firstSideEffectIdx,
        out Dictionary<long, List<(Instruction Instr, int OpIndex)>> usesByExtraOffset)
    {
        usesByExtraOffset = new Dictionary<long, List<(Instruction, int)>>();

        // 缓存各块是否由 phiBlock 严格支配且沿所有从 phiBlock 出发的路径均无堆写/调用副作用
        var safeDescendantCache = new Dictionary<Block, bool>();
        var blockSideEffectCache = new Dictionary<Block, int> { [phiBlock] = firstSideEffectIdx };
        var blockInstrIndexCache = new Dictionary<Block, Dictionary<Instruction, int>>();

        int GetFirstSideEffect(Block b)
        {
            if (!blockSideEffectCache.TryGetValue(b, out var idx))
                blockSideEffectCache[b] = idx = FindFirstHeapSideEffectIndex(b);
            return idx;
        }

        int GetInstrPos(Block b, Instruction ins)
        {
            if (!blockInstrIndexCache.TryGetValue(b, out var map))
            {
                map = new Dictionary<Instruction, int>(b.Instructions.Count);
                for (var i = 0; i < b.Instructions.Count; i++)
                    map[b.Instructions[i]] = i;
                blockInstrIndexCache[b] = map;
            }
            return map.TryGetValue(ins, out var pos) ? pos : -1;
        }

        bool IsSideEffectFreeDescendantOfPhi(Block targetBlock)
        {
            if (safeDescendantCache.TryGetValue(targetBlock, out var cached))
                return cached;

            // phiBlock 自身绝不能有任何堆写/调用副作用，否则在 phiBlock 之后读取内存可能观察到不同值
            if (firstSideEffectIdx < phiBlock.Instructions.Count)
            {
                safeDescendantCache[targetBlock] = false;
                return false;
            }

            // 沿前驱反向 BFS 到 phiBlock（限 24 个块）：验证所有到达 targetBlock 的路径都必经 phiBlock（即 phiBlock 支配 targetBlock），
            // 且所有中间块均无任何堆写/调用副作用。
            var queue = new Queue<Block>();
            var visited = new HashSet<Block> { targetBlock };
            foreach (var p in targetBlock.Predecessors)
                queue.Enqueue(p);

            if (queue.Count == 0)
            {
                safeDescendantCache[targetBlock] = false;
                return false;
            }

            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                if (ReferenceEquals(cur, phiBlock))
                    continue;
                if (!visited.Add(cur))
                    continue;
                if (visited.Count > 24 || cur.Predecessors.Count == 0)
                {
                    safeDescendantCache[targetBlock] = false;
                    return false;
                }
                if (GetFirstSideEffect(cur) < cur.Instructions.Count)
                {
                    safeDescendantCache[targetBlock] = false;
                    return false;
                }
                foreach (var p in cur.Predecessors)
                    queue.Enqueue(p);
            }

            safeDescendantCache[targetBlock] = true;
            return true;
        }

        foreach (var (useBlock, useInstr, opIndex) in phiUses)
        {
            // 忽略 Phi 自身的定义位置（已由 CollectLocalRefs 过滤，此处再做防御）
            if (ReferenceEquals(useInstr.Destination, phiLocal) && opIndex == 0)
                continue;

            if (!ReferenceEquals(useBlock, phiBlock) && !IsSideEffectFreeDescendantOfPhi(useBlock))
                return false;

            var pos = GetInstrPos(useBlock, useInstr);
            if (pos < 0)
                return false;

            // 允许在首条副作用指令本身求值（例如 `Call ..., [ptr]` / `Pack ..., [ptr]` 在调用前读取内存），但不得在其之后
            if (pos > GetFirstSideEffect(useBlock))
                return false;

            // 禁止写内存目标 `Move [ptr + off], val`
            if (useInstr.OpCode == OpCode.Move && opIndex == 0)
                return false;

            if (useInstr.Operands[opIndex] is not MemoryOperand { Index: null, Scale: 0, Base: LocalVariable baseLocal } mem
                || !ReferenceEquals(baseLocal, phiLocal))
                return false;

            if (!usesByExtraOffset.TryGetValue(mem.Addend, out var list))
            {
                list = [];
                usesByExtraOffset[mem.Addend] = list;
            }
            list.Add((useInstr, opIndex));
        }

        return usesByExtraOffset.Count > 0;
    }

    private static TypeAnalysisContext? FindCommonCompatibleType(TypeAnalysisContext a, TypeAnalysisContext b)
    {
        if (ReferenceEquals(a, b) || a.FullName == b.FullName)
            return a;

        if (a.IsValueType || b.IsValueType)
            return null;

        // Walk reference-type class hierarchies to find the deepest common base class
        // (e.g. UnityEngine.UI.Image + UnityEngine.UI.RawImage -> UnityEngine.UI.MaskableGraphic).
        var ancestorsA = new HashSet<string>(StringComparer.Ordinal);
        for (var cur = a; cur != null && ancestorsA.Count < 32; cur = cur.BaseType)
            ancestorsA.Add(cur.FullName);

        for (var cur = b; cur != null; cur = cur.BaseType)
        {
            if (ancestorsA.Contains(cur.FullName))
            {
                // Avoid collapsing unrelated types to bare System.Object unless one side is already System.Object.
                if (cur.FullName == "System.Object" && a.FullName != "System.Object" && b.FullName != "System.Object")
                    break;
                return cur;
            }
        }

        // Fallback: check shared interface if both types implement a common interface.
        var interfacesA = new HashSet<string>(a.InterfaceContexts.Select(i => i.FullName), StringComparer.Ordinal);
        foreach (var itf in b.InterfaceContexts)
        {
            if (interfacesA.Contains(itf.FullName))
                return itf;
        }

        return null;
    }

    private static bool TryDecomposePointer(
        IOperand incoming,
        Block predBlock,
        Dictionary<LocalVariable, (Instruction Instr, Block Block)?> defs,
        long staticFieldsOffset,
        out DecomposedPointer result)
    {
        result = default;
        long totalOffset = 0;
        var cur = incoming;
        Instruction? firstDefInstr = null;
        Block? firstDefBlock = null;

        for (var depth = 0; depth < 6; depth++)
        {
            if (cur is LocalVariable lv && defs.TryGetValue(lv, out var defEntry) && defEntry is { } def)
            {
                firstDefInstr ??= def.Instr;
                firstDefBlock ??= def.Block;

                if (def.Instr.OpCode == OpCode.Move && def.Instr.Operands.Count >= 2)
                {
                    cur = def.Instr.Operands[1];
                    continue;
                }

                if (def.Instr.OpCode == OpCode.Add && def.Instr.Operands.Count >= 3)
                {
                    if (def.Instr.Operands[2] is Immediate c2)
                    {
                        totalOffset += c2.Value;
                        cur = def.Instr.Operands[1];
                        continue;
                    }
                    if (def.Instr.Operands[1] is Immediate c1)
                    {
                        totalOffset += c1.Value;
                        cur = def.Instr.Operands[2];
                        continue;
                    }
                }

                if (def.Instr.OpCode == OpCode.Subtract && def.Instr.Operands.Count >= 3 && def.Instr.Operands[2] is Immediate cs)
                {
                    totalOffset -= cs.Value;
                    cur = def.Instr.Operands[1];
                    continue;
                }
            }

            break;
        }

        // Static field storage pointer: `[klass + staticFieldsOffset] + fieldOffset` or `StaticFieldStorage<T> + fieldOffset`
        if (cur is MemoryOperand { Index: null, Scale: 0, Base: LocalVariable { Type: RuntimeClassTypeAnalysisContext { RepresentedType: { } staticRepType } } } staticMem
            && staticMem.Addend == staticFieldsOffset)
        {
            result = new DecomposedPointer(null, staticRepType, totalOffset, firstDefInstr, firstDefBlock, IsStaticStorage: true);
            return true;
        }

        if (cur is LocalVariable { Type: StaticFieldStorageTypeAnalysisContext { OwnerType: { } staticOwnerType } })
        {
            result = new DecomposedPointer(null, staticOwnerType, totalOffset, firstDefInstr, firstDefBlock, IsStaticStorage: true);
            return true;
        }

        // 栈结构体取址 `&stackStruct + fieldOffset`（例如 `cond ? localColorA : localColorB`）
        if (cur is AddressOf { Target: LocalVariable { Type: { IsValueType: true, IsEnumType: false } stackVt } stackLv }
            && !IsPrimitiveType(stackVt))
        {
            result = new DecomposedPointer(stackLv, stackVt, totalOffset, firstDefInstr, firstDefBlock, IsStaticStorage: false);
            return true;
        }

        // 必须真正包含指针偏移（或明确指向数组/托管对象），避免误碰普通数值 Phi
        TypeAnalysisContext? baseType = cur switch
        {
            LocalVariable lv => lv.Type,
            FieldReference fr => fr.ResultType,
            _ => null
        };

        if (baseType == null)
            return false;

        // 仅支持托管数组或具字段的类/结构体，排除原生整型/浮点/指针
        if (baseType is not SzArrayTypeAnalysisContext
            && (IsPrimitiveType(baseType) || baseType.IsEnumType
                || baseType.FullName is "System.IntPtr" or "System.UIntPtr" or "System.Object" or "System.String"))
            return false;

        // 若基址是 FieldReference（如 `this.stateCol2`），要求其所在 Add 指令在 predBlock 内且到块尾无堆写副作用，
        // 确保在 predBlock 末尾重读该字段与原位置语义严格等价。
        if (cur is FieldReference)
        {
            if (firstDefBlock != predBlock || firstDefInstr == null)
                return false;

            var defIdx = predBlock.Instructions.IndexOf(firstDefInstr);
            if (defIdx < 0)
                return false;

            for (var i = defIdx + 1; i < predBlock.Instructions.Count; i++)
            {
                var ins = predBlock.Instructions[i];
                if (ins.IsCall || ins.OpCode is OpCode.IndirectCall or OpCode.IndirectJump or OpCode.Throw)
                    return false;
                if (ins.OpCode == OpCode.Move && ins.Operands.Count > 0 && ins.Operands[0] is not LocalVariable)
                    return false;
            }
        }

        result = new DecomposedPointer(cur, baseType, totalOffset, firstDefInstr, firstDefBlock);
        return true;
    }

    private static bool TryResolveBranchLoad(
        DecomposedPointer decomposed,
        long totalOffset,
        int pointerSize,
        out ResolvedBranchLoad resolved)
    {
        resolved = default;
        var baseOperand = decomposed.BaseOperand;
        var baseType = decomposed.BaseType;

        if (decomposed.IsStaticStorage)
        {
            if (MetadataResolver.ResolveStaticFieldAtOffset(baseType, totalOffset) is { } staticField)
            {
                var fieldType = staticField.Path.Length > 0 ? staticField.Path[^1].FieldType : staticField.Outer.FieldType;
                resolved = new ResolvedBranchLoad(
                    LoadKind.StaticField,
                    null,
                    baseType,
                    0,
                    staticField.Outer,
                    staticField.Path,
                    (int)totalOffset,
                    fieldType);
                return true;
            }
            return false;
        }

        if (baseOperand == null)
            return false;

        if (baseType is SzArrayTypeAnalysisContext arrayType)
        {
            var elementsOffset = 4L * pointerSize;
            if (totalOffset < elementsOffset)
                return false;

            var elemType = arrayType.ElementType;
            var elemSize = elemType.IsValueType
                ? TypeSizes.UnboxedSize(elemType, pointerSize)
                : pointerSize;
            if (elemSize <= 0)
                return false;

            var rel = totalOffset - elementsOffset;
            var elemIdx = rel / elemSize;
            var subOff = rel % elemSize;

            if (subOff == 0 && (!elemType.IsValueType || elemType.IsEnumType || IsPrimitiveType(elemType)))
            {
                resolved = new ResolvedBranchLoad(
                    LoadKind.ArrayElement,
                    baseOperand,
                    baseType,
                    elemIdx,
                    null,
                    null,
                    0,
                    elemType);
                return true;
            }

            if (elemType.IsValueType && !elemType.IsEnumType && !IsPrimitiveType(elemType)
                && MetadataResolver.ResolveStructFieldAtUnboxedOffset(elemType, subOff) is { } structField)
            {
                var fieldType = structField.Path.Length > 0 ? structField.Path[^1].FieldType : structField.Outer.FieldType;
                resolved = new ResolvedBranchLoad(
                    LoadKind.ArrayStructField,
                    baseOperand,
                    baseType,
                    elemIdx,
                    structField.Outer,
                    structField.Path,
                    (int)subOff,
                    fieldType);
                return true;
            }

            return false;
        }

        // 栈/非装箱结构体实例字段（偏移从 0 起算，如 `&localVec + 4` -> `localVec.y`）
        if (baseType.IsValueType && !baseType.IsEnumType && !IsPrimitiveType(baseType)
            && MetadataResolver.ResolveStructFieldAtUnboxedOffset(baseType, totalOffset) is { } stackStructField)
        {
            var fieldType = stackStructField.Path.Length > 0 ? stackStructField.Path[^1].FieldType : stackStructField.Outer.FieldType;
            resolved = new ResolvedBranchLoad(
                LoadKind.InstanceField,
                baseOperand,
                baseType,
                0,
                stackStructField.Outer,
                stackStructField.Path,
                (int)totalOffset,
                fieldType);
            return true;
        }

        // 类实例字段（含对象头偏移）
        if (MetadataResolver.ResolveInstanceFieldAtOffset(baseType, totalOffset) is { } instField)
        {
            var fieldType = instField.Path.Length > 0 ? instField.Path[^1].FieldType : instField.Outer.FieldType;
            resolved = new ResolvedBranchLoad(
                LoadKind.InstanceField,
                baseOperand,
                baseType,
                0,
                instField.Outer,
                instField.Path,
                (int)totalOffset,
                fieldType);
            return true;
        }

        return false;
    }

    private static bool IsPrimitiveType(TypeAnalysisContext t) => t.FullName is
        "System.Boolean" or "System.Byte" or "System.SByte" or "System.Char"
        or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32"
        or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double"
        or "System.IntPtr" or "System.UIntPtr";

    private static LocalVariable EmitBranchLoad(
        MethodAnalysisContext method,
        Block predBlock,
        ResolvedBranchLoad load,
        Dictionary<(Block, string), LocalVariable> baseCache,
        Dictionary<(Block, string, long), LocalVariable> elemCache,
        ref int tempId)
    {
        var insertPos = predBlock.Instructions.Count;
        if (insertPos > 0 && !predBlock.Instructions[insertPos - 1].IsFallThrough)
            insertPos--;

        var valLocal = new LocalVariable($"phiLoad_{predBlock.ID}_{tempId++}", new Register(null, $"PHILOAD_{predBlock.ID}_{tempId}"))
        {
            Type = load.ResultType
        };
        method.Locals.Add(valLocal);

        if (load.Kind == LoadKind.StaticField)
        {
            var staticHolder = new LocalVariable($"phiStatic_{predBlock.ID}_{tempId++}", new Register(null, $"PHISTATIC_{predBlock.ID}_{tempId}"))
            {
                Type = new StaticFieldStorageTypeAnalysisContext(load.BaseType, load.BaseType.DeclaringAssembly)
            };
            var staticRef = new FieldReference(load.OuterField!, staticHolder, load.FieldOffset, load.InnerPath);
            predBlock.Instructions.Insert(insertPos, new Instruction(-1, OpCode.Move, valLocal, staticRef));
            return valLocal;
        }

        var baseKey = load.BaseOperand!.ToString() ?? string.Empty;
        var baseLocal = EnsureBaseLocal(method, predBlock, load, baseKey, baseCache, ref insertPos, ref tempId);

        switch (load.Kind)
        {
            case LoadKind.ArrayElement:
            {
                predBlock.Instructions.Insert(insertPos, new Instruction(-1, OpCode.Move, valLocal, new ArrayAccess(baseLocal, new Immediate(load.ArrayIndex))));
                break;
            }
            case LoadKind.ArrayStructField:
            {
                var elemKey = (predBlock, baseKey, load.ArrayIndex);
                if (!elemCache.TryGetValue(elemKey, out var elemLocal))
                {
                    var elemType = ((SzArrayTypeAnalysisContext)load.BaseType).ElementType;
                    elemLocal = new LocalVariable($"phiElem_{predBlock.ID}_{tempId++}", new Register(null, $"PHIELEM_{predBlock.ID}_{tempId}"))
                    {
                        Type = elemType
                    };
                    method.Locals.Add(elemLocal);
                    predBlock.Instructions.Insert(insertPos++, new Instruction(-1, OpCode.Move, elemLocal, new ArrayAccess(baseLocal, new Immediate(load.ArrayIndex))));
                    elemCache[elemKey] = elemLocal;
                }

                var fieldRef = new FieldReference(load.OuterField!, elemLocal, load.FieldOffset, load.InnerPath);
                predBlock.Instructions.Insert(insertPos, new Instruction(-1, OpCode.Move, valLocal, fieldRef));
                break;
            }
            case LoadKind.InstanceField:
            {
                var fieldRef = new FieldReference(load.OuterField!, baseLocal, load.FieldOffset, load.InnerPath);
                predBlock.Instructions.Insert(insertPos, new Instruction(-1, OpCode.Move, valLocal, fieldRef));
                break;
            }
        }

        return valLocal;
    }

    private static LocalVariable EnsureBaseLocal(
        MethodAnalysisContext method,
        Block predBlock,
        ResolvedBranchLoad load,
        string baseKey,
        Dictionary<(Block, string), LocalVariable> baseCache,
        ref int insertPos,
        ref int tempId)
    {
        if (load.BaseOperand is LocalVariable directLv)
            return directLv;

        var key = (predBlock, baseKey);
        if (baseKey.Length > 0 && baseCache.TryGetValue(key, out var cached))
            return cached;

        var tmp = new LocalVariable($"phiBase_{predBlock.ID}_{tempId++}", new Register(null, $"PHIBASE_{predBlock.ID}_{tempId}"))
        {
            Type = load.BaseType
        };
        method.Locals.Add(tmp);
        predBlock.Instructions.Insert(insertPos++, new Instruction(-1, OpCode.Move, tmp, load.BaseOperand!));
        if (baseKey.Length > 0)
            baseCache[key] = tmp;
        return tmp;
    }

    private static void CollectLocalRefs(
        IOperand operand,
        Block block,
        Instruction instr,
        int opIndex,
        Dictionary<LocalVariable, List<(Block, Instruction, int)>> uses)
    {
        void Add(LocalVariable lv)
        {
            if (ReferenceEquals(instr.Destination, lv) && opIndex == 0 && instr.OpCode != OpCode.Call && instr.OpCode != OpCode.IndirectCall)
                return;
            if (ReferenceEquals(instr.Destination, lv) && opIndex == 1 && (instr.OpCode is OpCode.Call or OpCode.IndirectCall))
                return;

            if (!uses.TryGetValue(lv, out var list))
            {
                list = [];
                uses[lv] = list;
            }
            list.Add((block, instr, opIndex));
        }

        switch (operand)
        {
            case LocalVariable lv:
                Add(lv);
                break;
            case MemoryOperand mem:
                if (mem.Base is LocalVariable b) Add(b);
                if (mem.Index is LocalVariable idx) Add(idx);
                break;
            case FieldReference { Field.IsStatic: false, Local: { } fl }:
                Add(fl);
                break;
            case AddressOf { Target: LocalVariable al }:
                Add(al);
                break;
            case AddressOf { Target: FieldReference { Field.IsStatic: false, Local: { } afl } }:
                Add(afl);
                break;
            case AddressOf { Target: ArrayAccess aa }:
                Add(aa.Array);
                if (aa.Index is LocalVariable aai) Add(aai);
                break;
            case ArrayAccess aa2:
                Add(aa2.Array);
                if (aa2.Index is LocalVariable aai2) Add(aai2);
                break;
            case ArrayLength { Array: { } arrLen }:
                Add(arrLen);
                break;
        }
    }
}
