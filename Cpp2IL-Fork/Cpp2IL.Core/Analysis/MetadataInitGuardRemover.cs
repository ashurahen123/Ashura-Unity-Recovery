using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Removes the IL2CPP runtime-metadata initialization guards the compiler emits near the top of
/// (almost) every method, plus il2cpp_runtime_class_init blocks.
/// </summary>
public static class MetadataInitGuardRemover
{
    private const string InitializeRuntimeMetadata = "il2cpp_codegen_initialize_runtime_metadata";
    private const string InitializeMethod = "il2cpp_codegen_initialize_method";
    private const string ClassInitExport = "il2cpp_runtime_class_init_export";
    private const string ClassInitActual = "il2cpp_runtime_class_init_actual";
    private const string ClassInitCodegen = "il2cpp_codegen_runtime_class_init";

    // Byte holding Il2CppClass's bitfield, of which bit 0 is initialized_and_no_error. This used to be
    // 0x135 with a TODO saying it was almost certainly wrong, and it was: CPP2IL_METADIAG counts every read
    // off a class pointer in this build, and 0x132 is read 5,240 times while 0x135 is never read at all.
    // 0x132 is also what Il2CppClassUsefulOffsets independently lists as flags1, laid out from
    // interface_offsets_count at 0x12A. With the wrong offset the guard never matched, so it survived into
    // the output as `num = (int)((IntPtr)0 & 1); if (num == 0) throw null;` - 194 occurrences.
    //
    // Sursa runtime-ului, versiunea exacta a jocului (2021.3.25f1), inchide subiectul: 0x132 este primul
    // octet al celor 15 campuri de un bit din Il2CppClass, iar bitul 0 din el este chiar
    // `initialized_and_no_error`. Forma cautata mai jos - And cu masca 1 peste [klass + 0x132] - este exact
    // ce compileaza ClassInlines::InitFromCodegen (vm/ClassInlines.h:20):
    //     if (klass->initialized_and_no_error) return klass;
    //     return InitFromCodegenSlow(klass);
    // Deci nu mai e o potrivire empirica, e chiar conditia din sursa. Calculul intreg al asezarii este in
    // Il2CppClassUsefulOffsets.
    // Offset of MethodInfo::rgctx_data. Confirmat din `typedef struct MethodInfo` (il2cpp-class-internals.h):
    // methodPointer 0x00, virtualMethodPointer 0x08 (2021.2+), invoker_method 0x10, name 0x18, klass 0x20,
    // return_type 0x28, parameters 0x30, si abia apoi union { rgctx_data; methodMetadataHandle } la 0x38 (sau 0x30 pre-2021.2).
    // Testul de mai jos - rgctx_data comparat cu zero - este ClassInlines::InitRgcxFromCodegen (linia 27):
    //     if (method->rgctx_data) return method;
    //     return InitRgctxFromCodegenSlow(method);
    private static readonly AssetRipper.Primitives.UnityVersion UnityVersionWithVirtualMethodPointer = new(2021, 2);

    public static void Run(MethodAnalysisContext method, bool preserveAddressedStackSubSlots = false)
        => Run(method.ControlFlowGraph!, Il2CppClassUsefulOffsets.GetInitialisedFlagOffset(method.AppContext.MetadataVersion, method.AppContext.Binary.is32Bit), preserveAddressedStackSubSlots);
    
    // Rewrite any metadata init calls we didn't remove into movs. These are usually CallVoid (the
    // return - the initialized metadata pointer - is carried by ImplicitDefinition, not a result
    // operand), which the old Call-only form missed, leaving each as an "unknown call target" marker.
    public static void RewriteUnguardedInits(MethodAnalysisContext method)
    {
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.Operands is not [StringLiteral { Value: InitializeRuntimeMetadata or InitializeMethod }, ..])
                continue;

            IOperand? result, handle;
            if (instruction.OpCode == OpCode.Call && instruction.Operands.Count >= 3)
            {
                result = instruction.Operands[1];
                handle = instruction.Operands[2];
            }
            else if (instruction.OpCode == OpCode.CallVoid && instruction.Operands.Count >= 2
                     && KeyFunctionRecovery.ImplicitResultLocal(instruction, method) is { } implicitResult)
            {
                result = implicitResult;
                handle = instruction.Operands[1];
            }
            else
                continue;

            instruction.OpCode = OpCode.Move;
            instruction.SetOperands(result, handle);
            instruction.ImplicitDefinition = null;
        }
    }
    
    // Removes the lazy-init guards protecting a generic method's inlined RGCTX metadata lookups.
    public static void RunRgctx(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph!;
        var pointerSize = method.AppContext.Binary.is32Bit ? 4 : 8;
        var hasVirtualMethodPointer = method.AppContext.UnityVersion >= UnityVersionWithVirtualMethodPointer;
        var rgctxOffset = (6 + (hasVirtualMethodPointer ? 1 : 0)) * pointerSize;
        var memLoads = CollectMemoryLoads(cfg);

        var removedAny = false;

        foreach (var guard in cfg.Blocks.ToList())
            removedAny |= TryRemoveRgctxGuard(cfg, guard, rgctxOffset, memLoads);

        if (removedAny)
            DeadCodeEliminator.Run(cfg);
    }

    private static bool TryRemoveRgctxGuard(ISILControlFlowGraph cfg, Block guard, long rgctxOffset, Dictionary<LocalVariable, MemoryOperand> memLoads)
    {
        if (guard.BlockType != BlockType.TwoWay || guard.Successors.Count != 2
            || guard.Instructions.Count == 0 || guard.Instructions[^1].OpCode != OpCode.ConditionalJump)
            return false;

        var isRgctxGuard = guard.Instructions.Any(i =>
            i.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual
            && (IsRgctxLoad(i.Operands[1], rgctxOffset, memLoads) && IsZero(i.Operands[2])
                || IsRgctxLoad(i.Operands[2], rgctxOffset, memLoads) && IsZero(i.Operands[1])));

        if (!isRgctxGuard)
            return false;

        var first = guard.Successors[0];
        var second = guard.Successors[1];

        // treat region calls as init boilerplate, exactly as the class-init flag test does
        return TryExcise(cfg, guard, first, second, true)
            || TryExcise(cfg, guard, second, first, true);
    }

    private static bool IsRgctxLoad(IOperand operand, long rgctxOffset, Dictionary<LocalVariable, MemoryOperand> memLoads) =>
        ResolveMemoryLoad(operand, memLoads) is { Index: null, Scale: 0, Base: LocalVariable { Type: RuntimeMethodInfoAnalysisContext } } memory
        && memory.Addend == rgctxOffset;

    private static Dictionary<LocalVariable, MemoryOperand> CollectMemoryLoads(ISILControlFlowGraph cfg)
    {
        var loads = new Dictionary<LocalVariable, MemoryOperand>();
        foreach (var block in cfg.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode == OpCode.Move
                    && instruction.Operands is [LocalVariable dst, MemoryOperand { Index: null, Scale: 0, Base: LocalVariable } mem])
                    loads[dst] = mem;
            }
        }
        return loads;
    }

    private static MemoryOperand? ResolveMemoryLoad(IOperand operand, Dictionary<LocalVariable, MemoryOperand> memLoads) =>
        operand switch
        {
            MemoryOperand mem => mem,
            LocalVariable local when memLoads.TryGetValue(local, out var loaded) => loaded,
            _ => null
        };

    private static bool IsZero(IOperand operand) => operand is Immediate { Value: 0 };

    public static void Run(ISILControlFlowGraph cfg, long initialisedFlagOffset, bool preserveAddressedStackSubSlots = false)
    {
        var removedAny = false;
        var memLoads = CollectMemoryLoads(cfg);

        foreach (var guard in cfg.Blocks.ToList())
            removedAny |= TryRemoveGuard(cfg, guard, initialisedFlagOffset, memLoads);

        removedAny |= RemoveBareClassInitCalls(cfg);

        if (removedAny)
            DeadCodeEliminator.Run(cfg, preserveAddressedStackSubSlots);
    }

    // wasm keeps the initialized-flag check inside the class-init function, so callers make bare unguarded
    // calls with no region to excise (just drop the call)
    private static bool RemoveBareClassInitCalls(ISILControlFlowGraph cfg)
    {
        var removedAny = false;

        foreach (var block in cfg.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (!instruction.IsCall
                    || instruction.Operands[0] is not StringLiteral { Value: ClassInitExport or ClassInitActual or ClassInitCodegen })
                    continue;

                instruction.OpCode = OpCode.Nop;
                instruction.SetOperands();
                removedAny = true;
            }
        }

        return removedAny;
    }

    private static bool TryRemoveGuard(ISILControlFlowGraph cfg, Block guard, long initialisedFlagOffset, Dictionary<LocalVariable, MemoryOperand> memLoads)
    {
        if (guard.BlockType != BlockType.TwoWay || guard.Successors.Count != 2
            || guard.Instructions.Count == 0 || guard.Instructions[^1].OpCode != OpCode.ConditionalJump)
            return false;

        // see if we're checking Il2CppClass::initialized_and_no_error or Il2CppClass::cctor_finished_or_no_cctor
        // that means this is runtime_init / cctor boilerplate and we can drop the block.
        // Supports Unity 2021 (0xE0 / 0x132), Unity 2022 (0xE0 / 0x135), and Unity 6000 (0xE4 / 0x135 ADD+LDRH).
        var initialisedFlagTest = guard.Instructions.Any(i =>
            (i.OpCode == OpCode.And
             && i.Operands.Count >= 3
             && ResolveMemoryLoad(i.Operands[1], memLoads) is { Index: null, Scale: 0, Base: LocalVariable } flag
             && (flag.Addend == initialisedFlagOffset || flag.Addend is 0x132 or 0x134 or 0x135 or 0x136 or 0x138 or 0x122 or 0xBD or 0xB1)
             && IsOne(i.Operands[2]))
            || (i.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual
                && i.Operands.Count >= 3
                && ((ResolveMemoryLoad(i.Operands[1], memLoads) is { Index: null, Scale: 0, Base: LocalVariable { Type: RuntimeClassTypeAnalysisContext } } cctorFlag1
                     && cctorFlag1.Addend is 0xE0 or 0xE4 or 0xE8 or 0xDC or 0xD8 or 0x74 or 0x70 && IsZero(i.Operands[2]))
                    || (ResolveMemoryLoad(i.Operands[2], memLoads) is { Index: null, Scale: 0, Base: LocalVariable { Type: RuntimeClassTypeAnalysisContext } } cctorFlag2
                        && cctorFlag2.Addend is 0xE0 or 0xE4 or 0xE8 or 0xDC or 0xD8 or 0x74 or 0x70 && IsZero(i.Operands[1])))));

        // Either successor could be the init entry; the other is then the merge.
        var first = guard.Successors[0];
        var second = guard.Successors[1];

        return TryExcise(cfg, guard, first, second, initialisedFlagTest)
            || TryExcise(cfg, guard, second, first, initialisedFlagTest);
    }

    private static bool IsOne(IOperand operand) => operand is Immediate { Value: 1 };

    private static bool TryExcise(ISILControlFlowGraph cfg, Block guard, Block initEntry, Block merge, bool initialisedFlagTest)
    {
        if (merge == cfg.EntryBlock || merge == cfg.ExitBlock)
            return false;

        if (!TryCollectRegion(cfg, guard, initEntry, merge, initialisedFlagTest, out var region))
            return false;

        Excise(cfg, guard, initEntry, merge, region);
        return true;
    }

    private static bool TryCollectRegion(ISILControlFlowGraph cfg, Block guard, Block initEntry, Block merge,
        bool initialisedFlagTest, out HashSet<Block> region)
    {
        region = [];

        if (initEntry == merge || initEntry == guard)
            return false;

        var sawMetadataInit = false;
        var sawClassInit = false;
        var sawFlagStore = false;
        var reconverges = false;

        var queue = new Queue<Block>();
        queue.Enqueue(initEntry);

        while (queue.Count > 0)
        {
            var block = queue.Dequeue();

            if (block == merge)
            {
                reconverges = true;
                continue;
            }

            // The region must not run into the method boundary or loop back through the guard.
            if (block == cfg.EntryBlock || block == cfg.ExitBlock || block == guard)
                return false;

            if (!region.Add(block))
                continue;

            if (!ClassifyBlock(block, initialisedFlagTest, ref sawMetadataInit, ref sawClassInit, ref sawFlagStore))
                return false;

            foreach (var successor in block.Successors)
                queue.Enqueue(successor);
        }

        if (!reconverges || !(sawClassInit || (sawMetadataInit && sawFlagStore)))
            return false;

        var collected = region;
        foreach (var block in collected)
        {
            if (block.Predecessors.Any(predecessor => predecessor != guard && !collected.Contains(predecessor)))
                return false;
            if (block.Successors.Any(successor => successor != merge && !collected.Contains(successor)))
                return false;
        }

        return true;
    }

    // A region block is acceptable only if every instruction is intra-region control flow, an init
    // call, the flag store, or otherwise side-effect-free (writes a local, not memory). A managed call
    // or any other store would have an effect we cannot silently drop, so it disqualifies the region.
    private static bool ClassifyBlock(Block block, bool initialisedFlagTest, ref bool sawMetadataInit, ref bool sawClassInit, ref bool sawFlagStore)
    {
        foreach (var instruction in block.Instructions)
        {
            switch (instruction.OpCode)
            {
                case OpCode.Jump:
                    break;

                // Behind an initialized_and_no_error test the callee is the class initializer, even if we didn't resolve it.
                // If we didn't, that's fine, just skip.
                case OpCode.Call or OpCode.CallVoid when initialisedFlagTest:
                    sawClassInit = true;
                    break;

                case OpCode.Call or OpCode.CallVoid:
                    if (instruction.Operands is not [StringLiteral { Value: var name }, ..])
                        return false;

                    if (name is InitializeRuntimeMetadata or InitializeMethod)
                        sawMetadataInit = true;
                    else if (name is ClassInitExport or ClassInitActual or ClassInitCodegen)
                        sawClassInit = true;
                    else
                        return false;

                    break;

                case OpCode.Move when instruction.Operands is [MemoryOperand { IsConstant: true }, _]:
                    sawFlagStore = true;
                    break;

                default:
                    if (!IsSideEffectFree(instruction))
                        return false;
                    break;
            }
        }

        return true;
    }

    // True for instructions that only compute a value into a local (or do nothing). A store - any
    // instruction whose destination operand is a memory or field reference rather than a local - is
    // excluded, as is anything that transfers control or merges values (phi/return/indirect).
    private static bool IsSideEffectFree(Instruction instruction) =>
        instruction.OpCode switch
        {
            OpCode.Nop => true,
            OpCode.Move or OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide or OpCode.Modulo
                or OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.ShiftRightUnsigned or OpCode.And or OpCode.Or or OpCode.Xor
                or OpCode.Not or OpCode.Negate
                or (>= OpCode.CheckEqual and <= OpCode.CheckLessOrEqual)
                => instruction.Operands is [LocalVariable, ..],
            _ => false,
        };

    internal static void Excise(ISILControlFlowGraph cfg, Block guard, Block initEntry, Block merge, HashSet<Block> region)
    {
        // 1. Repair the merge's phis: drop the inputs from the region's back-edges.
        for (var i = merge.Predecessors.Count - 1; i >= 0; i--)
        {
            if (!region.Contains(merge.Predecessors[i]))
                continue;

            foreach (var phi in merge.Instructions)
                if (phi.OpCode == OpCode.Phi && 1 + i < phi.Operands.Count)
                    phi.RemoveOperandAt(1 + i);

            merge.Predecessors.RemoveAt(i);
        }

        // 2. Fold the guard so it goes straight to the merge.
        guard.Successors.Remove(initEntry);
        initEntry.Predecessors.Remove(guard);

        var terminator = guard.Instructions[^1];
        terminator.OpCode = OpCode.Jump;
        terminator.SetOperands(merge);
        guard.CalculateBlockType();

        // 3. Delete the region. 
        foreach (var block in region)
        {
            foreach (var successor in block.Successors)
                successor.Predecessors.Remove(block);
            foreach (var predecessor in block.Predecessors)
                predecessor.Successors.Remove(block);

            block.Successors.Clear();
            block.Predecessors.Clear();
            cfg.Blocks.Remove(block);
        }
    }
}
