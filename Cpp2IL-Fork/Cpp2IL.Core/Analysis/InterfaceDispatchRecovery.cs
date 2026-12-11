using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

// Recovers interface calls from GetInterfaceInvokeData which is usually inlined. that method scans klass->interfaceOffsets
// for the declaring interface, indexes the vtable with (entryOffset + slot), or falls back to a slow path
// helper when the scan fails.
public static class InterfaceDispatchRecovery
{
    public static void Run(MethodAnalysisContext method, bool preserveAddressedStackSubSlots = false)
    {
        // offsets below are the 64-bit Il2CppClass layout
        if (method.AppContext.Binary.PointerSizeBytes != 8)
            return;

        var cfg = method.ControlFlowGraph!;

        var definitions = new Dictionary<LocalVariable, Instruction>();
        var homeBlock = new Dictionary<Instruction, Block>();

        foreach (var block in cfg.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                homeBlock[instruction] = block;
                if (instruction.Destination is LocalVariable destination)
                    definitions[destination] = instruction;
            }
        }

        var changed = false;
        var matched = new List<Match>();
        var directSlowCalls = new List<(Instruction SlowCall, LocalVariable SlowResult, Instruction? InvokeDataPhi)>();

        var tailMergedChanged = false;

        foreach (var block in cfg.Blocks.ToList())
        {
            foreach (var instruction in block.Instructions.ToList())
            {
                // Out-of-line IL2CPP interface invoker helpers (`InterfaceActionInvokerN::Invoke(slot, itf, obj, ...)`):
                // Resolve directly from the (slot, interfaceType) arguments and shift operands down to the real call.
                if (instruction.OpCode is OpCode.Call or OpCode.CallVoid
                    && instruction.Operands.Count >= 4
                    && instruction.Operands[0] is Immediate invokerTarget
                    && MetadataResolver.IsArm64InterfaceInvoker(method.AppContext, invokerTarget.UnsignedValue)
                    && TryRewriteOutOfLineInterfaceInvoker(method, block, instruction, definitions))
                {
                    changed = true;
                    continue;
                }

                // ldvirtftn for creating a delegate bound to an interface method:
                //   new Action(instance.InterfaceMethod) compiles to:
                //     invokeData = GetInterfaceInvokeData(instance, typeof(IInterface), slot)
                //     Delegate..ctor(del, instance, [invokeData + 8])
                if (instruction.OpCode is OpCode.Call or OpCode.CallVoid
                    && instruction.Operands.Count >= 4
                    && instruction.Operands[0] is MethodAnalysisContext { Name: ".ctor", DeclaringType.IsDelegate: true }
                    && TryMatchDelegateCtorInvokeData(method, instruction, block, definitions, homeBlock, out var delMatch, out var delDirect))
                {
                    if (delMatch is { } dm)
                        matched.Add(dm);
                    else if (delDirect is { } dd)
                        directSlowCalls.Add((dd.SlowCall, dd.SlowResult, dd.InvokeDataPhi));
                    changed = true;
                    continue;
                }

                if (instruction.OpCode is not (OpCode.IndirectCall or OpCode.IndirectJump))
                    continue;

                if (MatchDispatch(method, instruction, definitions, homeBlock) is { } match)
                {
                    RewriteDispatch(method, instruction, block, match.Resolved, match.InvokeDataPhi, definitions);
                    matched.Add(match);
                    changed = true;
                    continue;
                }

                // Out-of-line slow-path interface dispatch without an inlined vtable scan or Phi,
                // or a Phi dispatch whose fast-path vtable scan didn't match the exact expected chain:
                //   invokeData = Call <GetInterfaceInvokeDataFromVTableSlowPath>(obj, typeof(IInterface), slot)
                //   IndirectCall/IndirectJump [invokeData] (obj, ..., [invokeData + 8])
                if (MatchDirectSlowPathDispatch(method, instruction, definitions) is { } directMatch)
                {
                    RewriteDispatch(method, instruction, block, directMatch.Resolved, directMatch.InvokeDataDef, definitions);
                    directSlowCalls.Add((directMatch.SlowCall, directMatch.SlowResult, directMatch.InvokeDataPhi));
                    changed = true;
                    continue;
                }

                // Clang tail-merged interface tail-call where two branches select different slots on the same interface
                // (e.g. `if (cond) itf.Open(); else itf.Close();`) and share one slow-path call & one IndirectJump.
                if (instruction.OpCode == OpCode.IndirectJump
                    && TryRewriteTailMergedInterfaceTailCall(method, cfg, block, instruction, definitions, homeBlock))
                {
                    tailMergedChanged = true;
                    changed = true;
                }
            }
        }

        if (tailMergedChanged)
        {
            cfg.RemoveUnreachableBlocks();
            DeadCodeEliminator.Run(method, preserveAddressedStackSubSlots);
        }

        if (changed)
        {
            // Rewrite all dispatches BEFORE excising lookups so later IndirectCalls no longer keep
            // stale caller-saved registers (X1..X7) live across earlier merge blocks.
            // Remove dead direct slow-path helper calls once their InvokeData pointer has no remaining live uses.
            DeadCodeEliminator.Run(method, preserveAddressedStackSubSlots);

            foreach (var (slowCall, slowResult, invokeDataPhi) in directSlowCalls)
            {
                if (slowCall.OpCode != OpCode.Nop && !HasAnyLiveUseBeyond(cfg, slowResult, slowCall, invokeDataPhi))
                {
                    slowCall.OpCode = OpCode.Nop;
                    slowCall.SetOperands();
                    slowCall.ImplicitDefinition = null;
                }
            }

            if (directSlowCalls.Count > 0)
                DeadCodeEliminator.Run(method, preserveAddressedStackSubSlots);

            // Then excise inlined lookup regions in reverse order to a fixpoint: removing a later lookup's
            // slowCall frees its stale register uses and unlocks excising earlier lookups in the same method.
            var remaining = matched.AsEnumerable().Reverse().ToList();
            bool excisedAny;
            do
            {
                excisedAny = false;
                for (var i = remaining.Count - 1; i >= 0; i--)
                {
                    if (TryExciseLookup(cfg, remaining[i], definitions, homeBlock))
                    {
                        remaining.RemoveAt(i);
                        excisedAny = true;
                    }
                }
                if (excisedAny)
                    DeadCodeEliminator.Run(method, preserveAddressedStackSubSlots);
            } while (excisedAny && remaining.Count > 0);

            // Even if an inlined scan loop couldn't be excised as a closed SESE region (e.g., due to
            // landing-pad register joins), the slow-path helper call itself is a pure read-only metadata
            // lookup: once its result no longer feeds any live instruction outside the dead invokeDataPhi,
            // drop the slowCall so it doesn't emit a bogus "Method not found" marker.
            var droppedAnySlow = false;
            foreach (var m in remaining)
            {
                if (m.SlowCall.OpCode == OpCode.Nop)
                    continue;
                if (m.SlowCall.Operands.Count < 2 || m.SlowCall.Operands[1] is not LocalVariable slowRes)
                    continue;

                var phiDead = m.InvokeDataPhi.OpCode == OpCode.Nop
                    || (m.InvokeDataPhi.Operands[0] is LocalVariable phiDest && !HasAnyLiveUse(cfg, phiDest, m.InvokeDataPhi));

                if (!HasAnyLiveUseBeyond(cfg, slowRes, m.SlowCall, phiDead ? m.InvokeDataPhi : null))
                {
                    m.SlowCall.OpCode = OpCode.Nop;
                    m.SlowCall.SetOperands();
                    m.SlowCall.ImplicitDefinition = null;
                    droppedAnySlow = true;
                }
            }

            if (droppedAnySlow)
                DeadCodeEliminator.Run(method, preserveAddressedStackSubSlots);
        }
    }

    private const int InvokeDataShift = 4; // sizeof(VirtualInvokeData) == 16

    private record struct Match(
        MethodAnalysisContext Resolved,
        Instruction InvokeDataPhi,
        Block Merge,
        Instruction SlowCall,
        LocalVariable KlassLocal);

    private record struct DirectSlowPathMatch(
        MethodAnalysisContext Resolved,
        Instruction SlowCall,
        LocalVariable SlowResult,
        Instruction InvokeDataDef,
        Instruction? InvokeDataPhi);

    private static TypeAnalysisContext? TryExtractInterfaceType(IOperand operand, Dictionary<LocalVariable, Instruction> definitions, int depth = 0)
    {
        if (depth > 6)
            return null;

        TypeAnalysisContext? Unwrap(TypeAnalysisContext? t)
        {
            if (t is RuntimeClassTypeAnalysisContext rc)
                t = rc.RepresentedType;
            if (t == null || t is RuntimeMethodInfoAnalysisContext)
                return null;
            if (t is GenericInstanceTypeAnalysisContext { GenericType.IsInterface: true } || t.IsInterface)
                return t;
            return null;
        }

        if (operand is TypeAnalysisContext directType)
            return Unwrap(directType);

        if (operand is MemoryOperand { Index: null, Scale: 0, Addend: 0, Base: LocalVariable memBase })
            return TryExtractInterfaceType(memBase, definitions, depth + 1);

        if (operand is LocalVariable lv)
        {
            if (Unwrap(lv.Type) is { } fromLocalType)
                return fromLocalType;

            var def = ChaseCopies(definitions, lv);
            if (def is { OpCode: OpCode.Move, Operands: [_, var src] })
                return TryExtractInterfaceType(src, definitions, depth + 1);

            if (def is { OpCode: OpCode.Phi, Operands.Count: >= 2 })
            {
                TypeAnalysisContext? consensus = null;
                for (var i = 1; i < def.Operands.Count; i++)
                {
                    if (TryExtractInterfaceType(def.Operands[i], definitions, depth + 1) is not { } branchType)
                        continue;
                    if (consensus == null)
                        consensus = branchType;
                    else if (!string.Equals(consensus.FullName, branchType.FullName, System.StringComparison.Ordinal))
                        return null;
                }
                return consensus;
            }
        }

        return null;
    }

    private static DirectSlowPathMatch? MatchDirectSlowPathDispatch(MethodAnalysisContext method, Instruction dispatch, Dictionary<LocalVariable, Instruction> definitions)
    {
        var targetLoad = dispatch.Operands[0] switch
        {
            MemoryOperand folded => folded,
            LocalVariable target when ChaseCopies(definitions, target) is { OpCode: OpCode.Move, Operands: [_, MemoryOperand loaded] } => loaded,
            _ => default(MemoryOperand?)
        };

        if (targetLoad is not { Index: null, Scale: 0, Addend: 0, Base: LocalVariable invokeData })
            return null;

        var invokeDef = ChaseCopies(definitions, invokeData);
        Instruction? slowCall = null;
        Instruction? invokeDataPhi = null;

        if (invokeDef is { OpCode: OpCode.Call })
        {
            slowCall = invokeDef;
        }
        else if (invokeDef is { OpCode: OpCode.Phi, Operands.Count: >= 3 })
        {
            invokeDataPhi = invokeDef;
            for (var i = 1; i < invokeDef.Operands.Count; i++)
            {
                if (invokeDef.Operands[i] is LocalVariable branchLocal
                    && ChaseCopies(definitions, branchLocal) is { OpCode: OpCode.Call, Operands: [Immediate imm, ..] } candCall
                    && (MetadataResolver.IsArm64InterfaceSlowPath(method.AppContext, imm.UnsignedValue)
                        || !method.AppContext.MethodsByAddress.ContainsKey(imm.UnsignedValue)))
                {
                    slowCall = candCall;
                    break;
                }
            }
        }

        if (slowCall is not { OpCode: OpCode.Call, Operands: [Immediate, LocalVariable slowResult, _, var interfaceOperand, var slotOperand, ..] })
            return null;

        var declaringInterface = TryExtractInterfaceType(interfaceOperand, definitions);
        if (declaringInterface == null)
            return null;

        var slotImmediate = slotOperand switch
        {
            Immediate directSlot => directSlot,
            LocalVariable slotArg when ChaseCopies(definitions, slotArg) is { OpCode: OpCode.Move, Operands: [_, Immediate loadedSlot] } => loadedSlot,
            _ => default(Immediate?)
        };

        if (slotImmediate is not { Value: >= 0 and <= ushort.MaxValue } validSlot)
            return null;

        var slot = (int)validSlot.Value;
        if (ResolveInterfaceSlot(declaringInterface, slot) is not { } resolved)
            return null;

        return new DirectSlowPathMatch(resolved, slowCall, slowResult, invokeDataPhi ?? slowCall, invokeDataPhi);
    }

    private static bool TryMatchDelegateCtorInvokeData(
        MethodAnalysisContext method,
        Instruction ctorCall,
        Block block,
        Dictionary<LocalVariable, Instruction> definitions,
        Dictionary<Instruction, Block> homeBlock,
        out Match? fullMatch,
        out DirectSlowPathMatch? directMatch)
    {
        fullMatch = null;
        directMatch = null;

        var argBase = ctorCall.OpCode == OpCode.CallVoid ? 1 : 2;
        var ptrSize = method.AppContext.Binary.PointerSizeBytes;

        for (var oi = argBase + 1; oi < ctorCall.Operands.Count; oi++)
        {
            var mem = ctorCall.Operands[oi] switch
            {
                MemoryOperand folded => folded,
                LocalVariable lv when ChaseCopies(definitions, lv) is { OpCode: OpCode.Move, Operands: [_, MemoryOperand loaded] } => loaded,
                _ => default(MemoryOperand?)
            };

            if (mem is not { Index: null, Scale: 0, Base: LocalVariable invokeData } mVal || (mVal.Addend != 0 && mVal.Addend != ptrSize))
                continue;

            MethodAnalysisContext? resolved = null;
            Instruction? invokeDataDef = null;

            if (MatchInvokeDataLocal(method, invokeData, definitions, homeBlock) is { } m)
            {
                fullMatch = m;
                resolved = m.Resolved;
                invokeDataDef = m.InvokeDataPhi;
            }
            else if (MatchDirectSlowPathInvokeData(method, invokeData, definitions) is { } dm)
            {
                directMatch = dm;
                resolved = dm.Resolved;
                invokeDataDef = dm.InvokeDataDef;
            }

            if (resolved == null || invokeDataDef == null)
                continue;

            var assembly = resolved.DeclaringType?.DeclaringAssembly ?? method.DeclaringType?.DeclaringAssembly;
            if (assembly == null)
                return false;

            var methodInfoOperand = new RuntimeMethodInfoAnalysisContext(resolved, assembly);
            ctorCall.SetOperand(oi, methodInfoOperand);

            // Also sever sibling [invokeData + 0/8] loads in the merge block so TryExciseLookup can remove the scan loop cleanly.
            foreach (var mergeIns in block.Instructions)
            {
                if (mergeIns is not { OpCode: OpCode.Move, Operands: [LocalVariable, MemoryOperand { Index: null, Scale: 0, Base: LocalVariable mBase } mLoad] })
                    continue;
                if (!ReferenceEquals(ChaseCopies(definitions, mBase), invokeDataDef))
                    continue;

                if (mLoad.Addend == ptrSize)
                    mergeIns.SetOperand(1, methodInfoOperand);
                else if (mLoad.Addend == 0)
                    mergeIns.SetOperand(1, new Immediate(0));
            }

            return true;
        }

        return false;
    }

    private static Match? MatchInvokeDataLocal(MethodAnalysisContext method, LocalVariable invokeData, Dictionary<LocalVariable, Instruction> definitions, Dictionary<Instruction, Block> homeBlock)
    {
        if (Definition(definitions, invokeData) is not { OpCode: OpCode.Phi, Operands: [_, LocalVariable first, LocalVariable second] } phi)
            return null;

        var firstDefinition = Definition(definitions, first);
        var secondDefinition = Definition(definitions, second);

        var slowCall = firstDefinition is { OpCode: OpCode.Call }
            ? firstDefinition
            : secondDefinition is { OpCode: OpCode.Call } ? secondDefinition : null;
        var vtableEntry = ReferenceEquals(slowCall, firstDefinition) ? secondDefinition : firstDefinition;

        if (slowCall is not { Operands: [Immediate, _, _, var interfaceOperand, var slotOperand, ..] })
            return null;

        var declaringInterface = TryExtractInterfaceType(interfaceOperand, definitions);
        if (declaringInterface == null)
            return null;

        var slotImmediate = slotOperand switch
        {
            Immediate directSlot => directSlot,
            LocalVariable slotArg when ChaseCopies(definitions, slotArg) is { OpCode: OpCode.Move, Operands: [_, Immediate loadedSlot] } => loadedSlot,
            _ => default(Immediate?)
        };

        if (slotImmediate is not { Value: >= 0 and <= ushort.MaxValue } validSlot)
            return null;

        var slot = (int)validSlot.Value;
        var vtableOffset = (long)Il2CppClassUsefulOffsets.GetVtableOffset(method.AppContext.MetadataVersion, false);

        if (MatchVTableEntryChain(definitions, vtableEntry, slot, vtableOffset) is not { } klassLocal)
            return null;

        if (ResolveInterfaceSlot(declaringInterface, slot) is not { } resolved)
            return null;

        if (!homeBlock.TryGetValue(phi, out var merge))
            return null;

        return new Match(resolved, phi, merge, slowCall, klassLocal);
    }

    private static DirectSlowPathMatch? MatchDirectSlowPathInvokeData(MethodAnalysisContext method, LocalVariable invokeData, Dictionary<LocalVariable, Instruction> definitions)
    {
        var invokeDef = ChaseCopies(definitions, invokeData);
        Instruction? slowCall = null;
        Instruction? invokeDataPhi = null;

        if (invokeDef is { OpCode: OpCode.Call })
        {
            slowCall = invokeDef;
        }
        else if (invokeDef is { OpCode: OpCode.Phi, Operands.Count: >= 3 })
        {
            invokeDataPhi = invokeDef;
            for (var i = 1; i < invokeDef.Operands.Count; i++)
            {
                if (invokeDef.Operands[i] is LocalVariable branchLocal
                    && ChaseCopies(definitions, branchLocal) is { OpCode: OpCode.Call, Operands: [Immediate imm, ..] } candCall
                    && (MetadataResolver.IsArm64InterfaceSlowPath(method.AppContext, imm.UnsignedValue)
                        || !method.AppContext.MethodsByAddress.ContainsKey(imm.UnsignedValue)))
                {
                    slowCall = candCall;
                    break;
                }
            }
        }

        if (slowCall is not { OpCode: OpCode.Call, Operands: [Immediate, LocalVariable slowResult, _, var interfaceOperand, var slotOperand, ..] })
            return null;

        var declaringInterface = TryExtractInterfaceType(interfaceOperand, definitions);
        if (declaringInterface == null)
            return null;

        var slotImmediate = slotOperand switch
        {
            Immediate directSlot => directSlot,
            LocalVariable slotArg when ChaseCopies(definitions, slotArg) is { OpCode: OpCode.Move, Operands: [_, Immediate loadedSlot] } => loadedSlot,
            _ => default(Immediate?)
        };

        if (slotImmediate is not { Value: >= 0 and <= ushort.MaxValue } validSlot)
            return null;

        var slot = (int)validSlot.Value;
        if (ResolveInterfaceSlot(declaringInterface, slot) is not { } resolved)
            return null;

        return new DirectSlowPathMatch(resolved, slowCall, slowResult, invokeDataPhi ?? slowCall, invokeDataPhi);
    }

    private static bool TryRewriteTailMergedInterfaceTailCall(
        MethodAnalysisContext method,
        ISILControlFlowGraph cfg,
        Block dispatchBlock,
        Instruction dispatch,
        Dictionary<LocalVariable, Instruction> definitions,
        Dictionary<Instruction, Block> homeBlock)
    {
        // Only handle clean tail-call blocks containing just loads from invokeData + IndirectJump.
        foreach (var ins in dispatchBlock.Instructions)
        {
            if (ReferenceEquals(ins, dispatch) || ins.OpCode is OpCode.Phi or OpCode.Nop)
                continue;
            if (ins.OpCode == OpCode.Move && ins.Operands is [LocalVariable, MemoryOperand])
                continue;
            return false;
        }

        var targetLoad = dispatch.Operands[0] switch
        {
            MemoryOperand folded => folded,
            LocalVariable target when ChaseCopies(definitions, target) is { OpCode: OpCode.Move, Operands: [_, MemoryOperand loaded] } => loaded,
            _ => default(MemoryOperand?)
        };

        if (targetLoad is not { Index: null, Scale: 0, Addend: 0, Base: LocalVariable invokeData })
            return false;

        if (Definition(definitions, invokeData) is not { OpCode: OpCode.Phi, Operands: [_, LocalVariable first, LocalVariable second] })
            return false;

        var firstDef = Definition(definitions, first);
        var secondDef = Definition(definitions, second);
        var slowCall = firstDef is { OpCode: OpCode.Call } ? firstDef : secondDef is { OpCode: OpCode.Call } ? secondDef : null;
        var fastDef = ReferenceEquals(slowCall, firstDef) ? secondDef : firstDef;

        if (slowCall is not { Operands: [Immediate slowAddr, _, _, var interfaceOperand, LocalVariable slotLocal, ..] }
            || !MetadataResolver.IsArm64InterfaceSlowPath(method.AppContext, slowAddr.UnsignedValue))
            return false;

        var declaringInterface = TryExtractInterfaceType(interfaceOperand, definitions);
        if (declaringInterface == null)
            return false;

        if (ChaseCopies(definitions, slotLocal) is not { OpCode: OpCode.Phi, Operands.Count: >= 3 } slotPhi
            || !homeBlock.TryGetValue(slotPhi, out var slowBlock)
            || slowBlock.Predecessors.Count != slotPhi.Operands.Count - 1)
            return false;

        // Every incoming edge of slotPhi must provide a constant slot resolving to a valid interface method.
        var slowPredResolved = new List<(Block Pred, int Slot, MethodAnalysisContext Resolved)>();
        for (var i = 0; i < slowBlock.Predecessors.Count; i++)
        {
            var slotVal = slotPhi.Operands[1 + i] switch
            {
                Immediate imm => imm,
                LocalVariable lv when ChaseCopies(definitions, lv) is { OpCode: OpCode.Move, Operands: [_, Immediate imm] } => imm,
                _ => default(Immediate?)
            };
            if (slotVal is not { Value: >= 0 and <= ushort.MaxValue } valid)
                return false;
            if (ResolveInterfaceSlot(declaringInterface, (int)valid.Value) is not { } resolved)
                return false;
            slowPredResolved.Add((slowBlock.Predecessors[i], (int)valid.Value, resolved));
        }

        // Fast path must also merge entries via a Phi whose inputs are `entry + slot_j` (or `entry` for slot 0).
        if (fastDef == null || !homeBlock.TryGetValue(fastDef, out var fastMergeBlock))
            return false;

        Instruction? entryPhi = null;
        foreach (var ins in fastMergeBlock.Instructions)
        {
            if (ins.OpCode == OpCode.Phi && ins.Operands.Count - 1 == fastMergeBlock.Predecessors.Count)
            {
                // Look for the entry+slot Phi feeding the ShiftLeft(..., 4)
                if (ins.Operands[0] is LocalVariable phiDest
                    && fastMergeBlock.Instructions.Any(u => u.OpCode == OpCode.ShiftLeft && u.Operands.Count >= 3
                        && ReferenceEquals(u.Operands[1], phiDest) && u.Operands[2] is Immediate { Value: InvokeDataShift }))
                {
                    entryPhi = ins;
                    break;
                }
            }
        }
        if (entryPhi == null)
            return false;

        var fastPredResolved = new List<(Block Pred, int Slot, MethodAnalysisContext Resolved)>();
        for (var i = 0; i < fastMergeBlock.Predecessors.Count; i++)
        {
            var entryOp = entryPhi.Operands[1 + i];
            int? slot = null;
            if (entryOp is LocalVariable elv)
            {
                var edef = ChaseCopies(definitions, elv);
                if (edef is { OpCode: OpCode.Add, Operands: [_, _, Immediate sImm] })
                    slot = (int)sImm.Value;
                else if (edef is { OpCode: OpCode.Add, Operands: [_, Immediate sImm2, _] })
                    slot = (int)sImm2.Value;
                else if (edef is { OpCode: OpCode.Move, Operands: [_, MemoryOperand] })
                    slot = 0;
            }
            if (slot == null || slot < 0 || slot > ushort.MaxValue)
                return false;
            if (ResolveInterfaceSlot(declaringInterface, slot.Value) is not { } resolved)
                return false;
            fastPredResolved.Add((fastMergeBlock.Predecessors[i], slot.Value, resolved));
        }

        // Rewrite each slow-path predecessor and fast-path predecessor to directly emit the resolved tail call + Return.
        void EmitResolvedTailCallInPred(Block pred, Block oldSucc, MethodAnalysisContext resolved)
        {
            pred.Successors.Remove(oldSucc);
            oldSucc.Predecessors.Remove(pred);

            if (pred.Instructions.Count > 0 && pred.Instructions[^1].OpCode == OpCode.Jump)
                pred.Instructions.RemoveAt(pred.Instructions.Count - 1);

            var callingConventions = resolved.AppContext.InstructionSet.CallingConventionResolver;
            var callOps = new List<IOperand> { resolved };
            LocalVariable? retLocal = null;
            if (!resolved.IsVoid)
            {
                retLocal = new LocalVariable($"ifTailRet_{pred.ID}", callingConventions?.ReturnRegister(resolved) ?? new Register(null, "X0"))
                {
                    Type = resolved.ReturnType
                };
                method.Locals.Add(retLocal);
                callOps.Add(retLocal);
            }
            callOps.AddRange(dispatch.Operands.Skip(2));

            var callIns = new Instruction(dispatch.Index, resolved.IsVoid ? OpCode.CallVoid : OpCode.Call, callOps);
            pred.AddInstruction(callIns);
            callingConventions?.RemapRawArguments(callIns, resolved, method, pred);

            var retOps = !method.IsVoid && retLocal != null ? new List<IOperand> { retLocal } : [];
            pred.AddInstruction(new Instruction(-1, OpCode.Return, retOps));

            if (!pred.Successors.Contains(cfg.ExitBlock))
                pred.Successors.Add(cfg.ExitBlock);
            if (!cfg.ExitBlock.Predecessors.Contains(pred))
                cfg.ExitBlock.Predecessors.Add(pred);
            pred.CalculateBlockType();
        }

        // Collect candidate lookup-head blocks (the count==0 guards preceding slow preds) BEFORE rewriting edges.
        var headToResolved = new List<(Block Head, MethodAnalysisContext Resolved)>();
        foreach (var (slowPred, _, resolved) in slowPredResolved)
        {
            foreach (var p in slowPred.Predecessors)
            {
                if (p.Successors.Count == 2 && p.Instructions.Any(ins =>
                    ins.OpCode == OpCode.Move && ins.Operands is [LocalVariable, MemoryOperand { Addend: 0x12A or 0x12E or 0x130 or 0x132 }]))
                {
                    if (!headToResolved.Any(h => h.Head == p))
                        headToResolved.Add((p, resolved));
                }
            }
        }

        foreach (var (pred, _, resolved) in slowPredResolved)
            EmitResolvedTailCallInPred(pred, slowBlock, resolved);

        foreach (var (pred, _, resolved) in fastPredResolved)
            EmitResolvedTailCallInPred(pred, fastMergeBlock, resolved);

        // Collapse each now-side-effect-free interface scan head directly to its resolved tail call + Return,
        // completely eliminating the dead [X10-8] scan loop.
        foreach (var (head, resolved) in headToResolved)
        {
            if (head.Successors.Count != 2)
                continue;

            // Verify every block reachable from head before ExitBlock contains no other side effects or other calls.
            var visited = new HashSet<Block>();
            var queue = new Queue<Block>(head.Successors);
            var safeToCollapse = true;
            while (queue.Count > 0 && safeToCollapse)
            {
                var cur = queue.Dequeue();
                if (cur == cfg.ExitBlock || !visited.Add(cur))
                    continue;
                if (cur == head || visited.Count > 16)
                {
                    safeToCollapse = false;
                    break;
                }
                foreach (var ins in cur.Instructions)
                {
                    if (ins.OpCode is OpCode.Call or OpCode.CallVoid)
                    {
                        if (ins.Operands.Count == 0 || !ReferenceEquals(ins.Operands[0], resolved))
                        {
                            safeToCollapse = false;
                            break;
                        }
                    }
                    else if (ins.OpCode is OpCode.IndirectCall or OpCode.IndirectJump or OpCode.Throw)
                    {
                        safeToCollapse = false;
                        break;
                    }
                    else if (ins.OpCode == OpCode.Move && ins.Operands.Count > 0 && ins.Operands[0] is not LocalVariable)
                    {
                        safeToCollapse = false;
                        break;
                    }
                }
                foreach (var s in cur.Successors)
                    queue.Enqueue(s);
            }

            if (!safeToCollapse)
                continue;

            foreach (var s in head.Successors.ToList())
            {
                s.Predecessors.Remove(head);
                head.Successors.Remove(s);
            }
            if (head.Instructions.Count > 0 && head.Instructions[^1].OpCode == OpCode.ConditionalJump)
                head.Instructions.RemoveAt(head.Instructions.Count - 1);

            EmitResolvedTailCallInPred(head, head, resolved);
        }

        return true;
    }

    private static bool HasAnyLiveUseBeyond(ISILControlFlowGraph cfg, LocalVariable local, Instruction definingInstruction, Instruction? ignoredInstruction)
    {
        foreach (var instruction in cfg.Instructions)
        {
            if (ReferenceEquals(instruction, definingInstruction)
                || ReferenceEquals(instruction, ignoredInstruction)
                || instruction.OpCode == OpCode.Nop)
                continue;

            var dest = instruction.Destination;
            foreach (var op in instruction.Operands)
            {
                if (ReferenceEquals(op, dest))
                    continue;

                var uses = op switch
                {
                    LocalVariable lv => ReferenceEquals(lv, local),
                    MemoryOperand mem => ReferenceEquals(mem.Base, local) || ReferenceEquals(mem.Index, local),
                    AddressOf { Target: LocalVariable addr } => ReferenceEquals(addr, local),
                    FieldReference fld => ReferenceEquals(fld.Local, local),
                    ArrayAccess arr => ReferenceEquals(arr.Array, local) || ReferenceEquals(arr.Index, local),
                    ArrayLength len => ReferenceEquals(len.Array, local),
                    _ => false
                };

                if (uses)
                    return true;
            }
        }

        return false;
    }

    private static bool HasAnyLiveUse(ISILControlFlowGraph cfg, LocalVariable local, Instruction definingInstruction)
    {
        foreach (var instruction in cfg.Instructions)
        {
            if (ReferenceEquals(instruction, definingInstruction) || instruction.OpCode == OpCode.Nop)
                continue;

            var dest = instruction.Destination;
            foreach (var op in instruction.Operands)
            {
                if (ReferenceEquals(op, dest))
                    continue;

                var uses = op switch
                {
                    LocalVariable lv => ReferenceEquals(lv, local),
                    MemoryOperand mem => ReferenceEquals(mem.Base, local) || ReferenceEquals(mem.Index, local),
                    AddressOf { Target: LocalVariable addr } => ReferenceEquals(addr, local),
                    FieldReference fld => ReferenceEquals(fld.Local, local),
                    ArrayAccess arr => ReferenceEquals(arr.Array, local) || ReferenceEquals(arr.Index, local),
                    ArrayLength len => ReferenceEquals(len.Array, local),
                    _ => false
                };

                if (uses)
                    return true;
            }
        }

        return false;
    }

    private static Match? MatchDispatch(MethodAnalysisContext method, Instruction dispatch, Dictionary<LocalVariable, Instruction> definitions, Dictionary<Instruction, Block> homeBlock)
    {
        // the call target loads VirtualInvokeData::methodPtr, separately or folded in
        var targetLoad = dispatch.Operands[0] switch
        {
            MemoryOperand folded => folded,
            LocalVariable target when ChaseCopies(definitions, target) is { OpCode: OpCode.Move, Operands: [_, MemoryOperand loaded] } => loaded,
            _ => default(MemoryOperand?)
        };

        if (targetLoad is not { Index: null, Scale: 0, Addend: 0, Base: LocalVariable invokeData })
            return null;

        if (Definition(definitions, invokeData) is not { OpCode: OpCode.Phi, Operands: [_, LocalVariable first, LocalVariable second] } phi)
            return null;

        var firstDefinition = Definition(definitions, first);
        var secondDefinition = Definition(definitions, second);

        var slowCall = firstDefinition is { OpCode: OpCode.Call }
            ? firstDefinition
            : secondDefinition is { OpCode: OpCode.Call } ? secondDefinition : null;
        var vtableEntry = ReferenceEquals(slowCall, firstDefinition) ? secondDefinition : firstDefinition;

        // slow path is GetInterfaceInvokeDataFromVTableSlowPath(obj, interface, slot), never resolved
        if (slowCall is not { Operands: [Immediate, _, _, var interfaceOperand, var slotOperand, ..] })
            return null;

        var declaringInterface = TryExtractInterfaceType(interfaceOperand, definitions);
        if (declaringInterface == null)
            return null;

        var slotImmediate = slotOperand switch
        {
            Immediate directSlot => directSlot,
            LocalVariable slotArg when ChaseCopies(definitions, slotArg) is { OpCode: OpCode.Move, Operands: [_, Immediate loadedSlot] } => loadedSlot,
            _ => default(Immediate?)
        };

        if (slotImmediate is not { Value: >= 0 and <= ushort.MaxValue } validSlot)
            return null;

        var slot = (int)validSlot.Value;
        var vtableOffset = (long)Il2CppClassUsefulOffsets.GetVtableOffset(method.AppContext.MetadataVersion, false);

        // fast path computes klass + vtableOffset + ((entryOffset + slot) << 4) (the +slot folds away for slot 0)
        if (MatchVTableEntryChain(definitions, vtableEntry, slot, vtableOffset) is not { } klassLocal)
            return null;

        if (ResolveInterfaceSlot(declaringInterface, slot) is not { } resolved)
            return null;

        if (!homeBlock.TryGetValue(phi, out var merge))
            return null;

        return new Match(resolved, phi, merge, slowCall, klassLocal);
    }

    private static bool IsValidVTableOffset(long offset, long expected)
        => offset == expected || offset is 0x138 or 0x130 or 0x128 or 0x140 or 0x148;

    /// <summary>
    /// 还原 IL2CPP 生成的离线接口调用包装器（`InterfaceActionInvokerN::Invoke(slot, declaringInterface, obj, ...)` /
    /// `InterfaceFuncInvokerN::Invoke(slot, declaringInterface, obj, ...)`）：
    /// 前两个整数参数依次为 `slot` 与 `Il2CppClass* interfaceType`，第 3 个起才是接收者 `obj` 与真实实参。
    /// </summary>
    private static bool TryRewriteOutOfLineInterfaceInvoker(
        MethodAnalysisContext method,
        Block callBlock,
        Instruction call,
        Dictionary<LocalVariable, Instruction> definitions)
    {
        var argBase = call.OpCode == OpCode.CallVoid ? 1 : 2;
        if (call.Operands.Count < argBase + 3)
            return false;

        var slotOp = call.Operands[argBase];
        var itfOp = call.Operands[argBase + 1];

        var slotImm = slotOp switch
        {
            Immediate direct => direct,
            LocalVariable slotLv when ChaseCopies(definitions, slotLv) is { OpCode: OpCode.Move, Operands: [_, Immediate loaded] } => loaded,
            _ => default(Immediate?)
        };
        if (slotImm is not { Value: >= 0 and <= ushort.MaxValue } validSlot)
            return false;

        var declaringInterface = TryExtractInterfaceType(itfOp, definitions);
        if (declaringInterface == null)
            return false;

        if (ResolveInterfaceSlot(declaringInterface, (int)validSlot.Value) is not { } resolved)
            return false;

        var callingConventions = resolved.AppContext.InstructionSet.CallingConventionResolver;
        var hasRawLayout = callingConventions?.HasRawArgumentLayout(call, method.AppContext) == true;

        if (hasRawLayout && callingConventions is Arm64CallingConventionResolver)
        {
            // ARM64 raw layout: [target, (dest?), X0..X7, V0..V7, stack...]
            // X0=slot, X1=interfaceClass, X2=this(obj), X3..X7=remaining integer args, V0..V7=float args.
            var intStart = argBase;
            var floatStart = argBase + 8;
            var newOps = new List<IOperand>();
            newOps.Add(resolved);
            if (!resolved.IsVoid)
            {
                if (call.OpCode == OpCode.Call)
                    newOps.Add(call.Operands[1]);
                else if (KeyFunctionRecovery.ImplicitResultLocal(call, method) is { } imp)
                    newOps.Add(imp);
                else
                    return false;
            }

            // Receiver 'this' is in X2 (intStart + 2)
            newOps.Add(call.Operands[intStart + 2]);

            var intIdx = 3; // X3..X7
            var fltIdx = 0; // V0..V7
            foreach (var param in resolved.Parameters)
            {
                var (isFloat, regCount) = Arm64CallingConventionResolver.ClassifyTypeRegisters(param.ParameterType);
                var count = System.Math.Max(1, regCount);
                if (isFloat)
                {
                    if (fltIdx + count <= 8 && floatStart + fltIdx + count <= call.Operands.Count)
                    {
                        if (count is >= 2 and <= 4
                            && Arm64CallingConventionResolver.GetHfaElementInfo(param.ParameterType, out var elemNm) == count
                            && Arm64CallingConventionResolver.GetHfaFieldPaths(param.ParameterType) != null)
                        {
                            var insertAt = callBlock.Instructions.IndexOf(call);
                            if (insertAt >= 0)
                            {
                                var hfaLocal = new LocalVariable(
                                    $"itfHfa_{callBlock.ID}_{insertAt}_{newOps.Count}",
                                    new Register(null, $"ITFHFA_{callBlock.ID}_{insertAt}_{newOps.Count}"))
                                {
                                    Type = param.ParameterType
                                };
                                method.Locals.Add(hfaLocal);

                                var packOps = new List<IOperand>(1 + count) { hfaLocal };
                                for (var k = 0; k < count; k++)
                                    packOps.Add(call.Operands[floatStart + fltIdx + k]);

                                var packIns = new Instruction(call.Index, OpCode.Pack, packOps)
                                {
                                    NativeFloatBits = elemNm == "System.Double" ? (byte)64 : (byte)32
                                };
                                callBlock.Instructions.Insert(insertAt, packIns);
                                newOps.Add(hfaLocal);
                                fltIdx += count;
                                continue;
                            }
                        }

                        newOps.Add(call.Operands[floatStart + fltIdx]);
                        fltIdx += count;
                    }
                    else
                    {
                        break;
                    }
                }
                else
                {
                    if (intIdx + count <= 8 && intStart + intIdx < call.Operands.Count)
                    {
                        newOps.Add(call.Operands[intStart + intIdx]);
                        intIdx += count;
                    }
                    else
                    {
                        break;
                    }
                }
            }

            call.OpCode = resolved.IsVoid ? OpCode.CallVoid : OpCode.Call;
            call.SetOperands(newOps);
            Arm64CallingConventionResolver.BindFloatReturn(call, resolved);
            call.ImplicitDefinition = null;
            return true;
        }

        return false;
    }

    private static bool IsKlassLoad(Dictionary<LocalVariable, Instruction> definitions, LocalVariable candidate)
        => ChaseCopies(definitions, candidate) is { OpCode: OpCode.Move, Operands: [_, MemoryOperand { Index: null, Scale: 0, Addend: 0, Base: LocalVariable }] };

    private static LocalVariable? MatchVTableEntryChain(Dictionary<LocalVariable, Instruction> definitions, Instruction? vtableEntry, int slot, long vtableOffset)
    {
        if (vtableEntry == null)
            return null;

        LocalVariable? klassCandidate = null;
        LocalVariable? shifted = null;

        // Form 1 (ARM64 Clang): ((klass + ((entryOffset + slot) << 4)) + vtableOffset)
        if (vtableEntry is { OpCode: OpCode.Add, Operands: [_, LocalVariable innerLocal, Immediate { Value: var outerVtableOffset }] }
            && IsValidVTableOffset(outerVtableOffset, vtableOffset))
        {
            if (ChaseCopies(definitions, innerLocal) is not { OpCode: OpCode.Add, Operands: [_, LocalVariable left, LocalVariable right] })
                return null;

            (klassCandidate, shifted) = IsKlassLoad(definitions, right) ? (right, left) : (left, right);
        }
        else if (vtableEntry is { OpCode: OpCode.Add, Operands: [_, LocalVariable addLeft, LocalVariable addRight] })
        {
            // Form 2 (x86_64 MSVC): (klass + (((entryOffset + slot) << 4) + vtableOffset))
            if (IsKlassLoad(definitions, addRight) || IsKlassLoad(definitions, addLeft))
            {
                var (k, sum) = IsKlassLoad(definitions, addRight) ? (addRight, addLeft) : (addLeft, addRight);
                if (ChaseCopies(definitions, sum) is { OpCode: OpCode.Add, Operands: [_, LocalVariable sh, Immediate { Value: var addVtableOffset }] }
                    && IsValidVTableOffset(addVtableOffset, vtableOffset))
                {
                    klassCandidate = k;
                    shifted = sh;
                }
            }

            // Form 3: ((klass + vtableOffset) + ((entryOffset + slot) << 4))
            if (klassCandidate == null)
            {
                if (ChaseCopies(definitions, addLeft) is { OpCode: OpCode.Add, Operands: [_, LocalVariable kl, Immediate { Value: var offL }] }
                    && IsValidVTableOffset(offL, vtableOffset) && IsKlassLoad(definitions, kl))
                {
                    klassCandidate = kl;
                    shifted = addRight;
                }
                else if (ChaseCopies(definitions, addRight) is { OpCode: OpCode.Add, Operands: [_, LocalVariable kr, Immediate { Value: var offR }] }
                    && IsValidVTableOffset(offR, vtableOffset) && IsKlassLoad(definitions, kr))
                {
                    klassCandidate = kr;
                    shifted = addLeft;
                }
            }
        }

        if (klassCandidate == null || shifted == null || !IsKlassLoad(definitions, klassCandidate))
            return null;

        if (ChaseCopies(definitions, shifted) is not { OpCode: OpCode.ShiftLeft, Operands: [_, LocalVariable index, Immediate { Value: InvokeDataShift }] })
            return null;

        var entryOffset = ChaseCopies(definitions, index);

        if (entryOffset is { OpCode: OpCode.Add, Operands: [_, LocalVariable beforeSlot, Immediate slotAddend] })
        {
            if (slotAddend.Value != slot)
                return null;

            entryOffset = ChaseCopies(definitions, beforeSlot);
        }
        else if (entryOffset is { OpCode: OpCode.Add, Operands: [_, Immediate slotAddend2, LocalVariable beforeSlot2] })
        {
            if (slotAddend2.Value != slot)
                return null;

            entryOffset = ChaseCopies(definitions, beforeSlot2);
        }
        else if (slot != 0)
            return null;

        if (entryOffset is not { OpCode: OpCode.Move, Operands: [_, MemoryOperand { Base: not null }] })
            return null;

        return klassCandidate;
    }

    private static Instruction? Definition(Dictionary<LocalVariable, Instruction> definitions, LocalVariable local)
        => definitions.TryGetValue(local, out var definition) ? definition : null;

    private static Instruction? ChaseCopies(Dictionary<LocalVariable, Instruction> definitions, LocalVariable local)
    {
        var visited = new HashSet<LocalVariable>();

        while (visited.Add(local))
        {
            if (Definition(definitions, local) is not { } definition)
                return null;

            if (definition is { OpCode: OpCode.Move, Operands: [_, LocalVariable source] })
            {
                local = source;
                continue;
            }

            return definition;
        }

        return null;
    }

    private static MethodAnalysisContext? ResolveInterfaceSlot(TypeAnalysisContext declaringInterface, int slot)
    {
        if (declaringInterface is GenericInstanceTypeAnalysisContext genericInstance)
        {
            var baseMethod = genericInstance.GenericType.Methods.FirstOrDefault(m => m.Definition?.slot == slot);
            return baseMethod == null ? null : new ConcreteGenericMethodAnalysisContext(baseMethod, genericInstance.GenericArguments, []);
        }

        return declaringInterface.Methods.FirstOrDefault(m => m.Definition?.slot == slot);
    }

    private static void RewriteDispatch(MethodAnalysisContext method, Instruction dispatch, Block block, MethodAnalysisContext resolved, Instruction invokeDataDef, Dictionary<LocalVariable, Instruction> definitions)
    {
        var callingConventions = resolved.AppContext.InstructionSet.CallingConventionResolver;
        var isTailCall = dispatch.OpCode == OpCode.IndirectJump;

        // an IndirectJump's return register operand is a stale use rather than a return slot, so rebuild from scratch
        if (isTailCall)
        {
            var operands = new List<IOperand> { resolved };

            if (!resolved.IsVoid)
                operands.Add(new LocalVariable("interfaceTailCallResult", callingConventions?.ReturnRegister(resolved) ?? new Register(null, "rax")));

            operands.AddRange(dispatch.Operands.Skip(2));
            dispatch.SetOperands(operands);
        }
        else
        {
            if (resolved.IsVoid)
                dispatch.RemoveOperandAt(1);

            dispatch.SetOperand(0, resolved);
        }

        dispatch.OpCode = resolved.IsVoid ? OpCode.CallVoid : OpCode.Call;
        callingConventions?.RemapRawArguments(dispatch, resolved, method);
        Arm64CallingConventionResolver.BindFloatReturn(dispatch, resolved);

        // name [invokeData+8] as the hidden MethodInfo param, like ResolveVirtualCalls. A tail call's target
        // register doubles as an argument slot, so a stale [invokeData] load can turn up as an argument too,
        // and gets a placeholder so the VirtualInvokeData pointer still dies.
        var assembly = resolved.DeclaringType?.DeclaringAssembly ?? method.DeclaringType?.DeclaringAssembly;
        for (var i = 1; i < dispatch.Operands.Count; i++)
        {
            if (dispatch.Operands[i] is not LocalVariable argument
                || ChaseCopies(definitions, argument) is not { OpCode: OpCode.Move, Operands: [_, MemoryOperand { Index: null, Scale: 0, Base: LocalVariable loadBase } load] }
                || !ReferenceEquals(ChaseCopies(definitions, loadBase), invokeDataDef))
                continue;

            if (load.Addend == 8 && assembly != null)
                dispatch.SetOperand(i, new RuntimeMethodInfoAnalysisContext(resolved, assembly));
            else if (load.Addend == 0)
                dispatch.SetOperand(i, new Immediate(0));
        }

        // Also sever any Move loading VirtualInvokeData::method (`[invokeData + 8]`) or `methodPtr`
        // (`[invokeData + 0]`) in the merge block: those loads only existed to feed the hidden
        // MethodInfo* / function-pointer arguments, and keeping them attached to `invokeDataDef` blocks
        // TryExciseLookup when a landing pad later reads the same caller-saved register (e.g. X1).
        foreach (var mergeIns in block.Instructions)
        {
            if (mergeIns is not { OpCode: OpCode.Move, Operands: [LocalVariable, MemoryOperand { Index: null, Scale: 0, Base: LocalVariable mBase } mem] })
                continue;
            if (!ReferenceEquals(ChaseCopies(definitions, mBase), invokeDataDef))
                continue;

            if (mem.Addend == 8 && assembly != null)
                mergeIns.SetOperand(1, new RuntimeMethodInfoAnalysisContext(resolved, assembly));
            else if (mem.Addend == 0)
                mergeIns.SetOperand(1, new Immediate(0));
        }

        if (isTailCall)
        {
            var returnOperands = !method.IsVoid && !resolved.IsVoid
                ? new List<IOperand> { dispatch.Operands[1] }
                : [];

            block.AddInstruction(new Instruction(-1, OpCode.Return, returnOperands));
            block.CalculateBlockType();
        }
    }

    // Bailing here is fine, it just leaves the (already resolved) call with dead lookup around it
    private static bool TryExciseLookup(ISILControlFlowGraph cfg, Match match, Dictionary<LocalVariable, Instruction> definitions, Dictionary<Instruction, Block> homeBlock)
    {
        var merge = match.Merge;
        if (!cfg.Blocks.Contains(merge))
            return false;

        if (!homeBlock.TryGetValue(match.SlowCall, out var slowBlock) || !cfg.Blocks.Contains(slowBlock))
            return false;

        // Candidate heads: prefer the direct count==0 branch predecessor of slowBlock (handles LICM-hoisted
        // or reused klass loads in loops), then fall back to klassDefinition's home block.
        var headCandidates = new List<Block>();
        foreach (var pred in slowBlock.Predecessors)
        {
            if (pred != merge && pred != slowBlock && cfg.Blocks.Contains(pred) && pred.Successors.Count >= 2 && !headCandidates.Contains(pred))
                headCandidates.Add(pred);
        }

        if (Definition(definitions, match.KlassLocal) is { } klassDefinition
            && homeBlock.TryGetValue(klassDefinition, out var klassHead)
            && klassHead != merge
            && cfg.Blocks.Contains(klassHead)
            && !headCandidates.Contains(klassHead))
        {
            headCandidates.Add(klassHead);
        }

        Block? head = null;
        HashSet<Block>? region = null;
        foreach (var candidate in headCandidates)
        {
            if (TryCollectRegion(cfg, candidate, merge, out var candidateRegion) && candidateRegion.Contains(slowBlock))
            {
                head = candidate;
                region = candidateRegion;
                break;
            }
        }

        if (head == null || region == null)
            return false;

        if (!RegionIsSideEffectFree(region, match.SlowCall) || AnyValueEscapes(cfg, region, merge))
            return false;

        if (!MergePhisAreDead(cfg, merge, match.InvokeDataPhi, region, definitions, out var removable, out var phiReplacements))
            return false;

        foreach (var (phiDest, replacement) in phiReplacements)
            ReplaceLocalEverywhere(cfg, phiDest, replacement);

        foreach (var instruction in removable)
        {
            instruction.OpCode = OpCode.Nop;
            instruction.SetOperands();
        }

        foreach (var successor in head.Successors)
            successor.Predecessors.Remove(head);
        head.Successors.Clear();
        head.Successors.Add(merge);

        var terminator = head.Instructions[^1];
        if (terminator.OpCode is OpCode.Jump or OpCode.ConditionalJump)
        {
            terminator.OpCode = OpCode.Jump;
            terminator.SetOperands(merge);
        }
        else
            head.AddInstruction(new Instruction(-1, OpCode.Jump, merge));

        head.CalculateBlockType();

        merge.Predecessors.RemoveAll(region.Contains);
        merge.Predecessors.Add(head);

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

        return true;
    }

    // The region has to be closed, so nothing else may enter or leave it
    private static bool TryCollectRegion(ISILControlFlowGraph cfg, Block head, Block merge, out HashSet<Block> region)
    {
        region = [];

        var queue = new Queue<Block>(merge.Predecessors);

        while (queue.Count > 0)
        {
            var block = queue.Dequeue();

            if (block == head)
                continue;

            if (block == merge || block == cfg.EntryBlock || block == cfg.ExitBlock || region.Count > 64)
                return false;

            if (!region.Add(block))
                continue;

            foreach (var predecessor in block.Predecessors)
                queue.Enqueue(predecessor);
        }

        if (region.Count == 0)
            return false;

        var collected = region;
        foreach (var block in collected)
        {
            if (block.Predecessors.Any(p => p != head && !collected.Contains(p)))
                return false;
            if (block.Successors.Any(s => s != merge && !collected.Contains(s)))
                return false;
        }

        // we rewrite the head's terminator, so it can't branch anywhere else
        return head.Successors.All(s => s == merge || collected.Contains(s));
    }

    private static bool RegionIsSideEffectFree(HashSet<Block> region, Instruction slowCall)
    {
        foreach (var block in region)
        {
            foreach (var instruction in block.Instructions)
            {
                if (ReferenceEquals(instruction, slowCall))
                    continue;

                var harmless = instruction.OpCode switch
                {
                    OpCode.Nop or OpCode.Jump or OpCode.ConditionalJump or OpCode.Phi => true,
                    OpCode.Move or OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide or OpCode.Modulo
                        or OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.ShiftRightUnsigned or OpCode.And or OpCode.Or or OpCode.Xor
                        or OpCode.Not or OpCode.Negate
                        or (>= OpCode.CheckEqual and <= OpCode.CheckLessOrEqual)
                        => instruction.Destination is LocalVariable,
                    _ => false,
                };

                if (!harmless)
                    return false;
            }
        }

        return true;
    }

    // Merge phis are exempt, their deadness gets checked separately
    private static bool AnyValueEscapes(ISILControlFlowGraph cfg, HashSet<Block> region, Block merge)
    {
        var regionDefs = new HashSet<LocalVariable>();
        foreach (var block in region)
            foreach (var instruction in block.Instructions)
                if (instruction.Destination is LocalVariable destination)
                    regionDefs.Add(destination);

        foreach (var block in cfg.Blocks)
        {
            if (region.Contains(block))
                continue;

            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode == OpCode.Phi && block == merge)
                    continue;

                if (Uses(instruction, regionDefs))
                    return true;
            }
        }

        return false;
    }

    // Merge phis may only feed dead loads off the VirtualInvokeData pointer, or be pass-through
    // register phis whose non-region input came from before the lookup (e.g. X1/X2 clobbered only on slow path).
    private static bool MergePhisAreDead(
        ISILControlFlowGraph cfg,
        Block merge,
        Instruction invokeDataPhi,
        HashSet<Block> region,
        Dictionary<LocalVariable, Instruction> definitions,
        out List<Instruction> removable,
        out List<(LocalVariable PhiDest, LocalVariable Replacement)> phiReplacements)
    {
        removable = [];
        phiReplacements = [];

        var regionDefs = new HashSet<LocalVariable>();
        foreach (var block in region)
            foreach (var instruction in block.Instructions)
                if (instruction.Destination is LocalVariable def)
                    regionDefs.Add(def);

        var useSites = new Dictionary<LocalVariable, List<Instruction>>();
        foreach (var block in cfg.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                foreach (var used in UsedLocals(instruction))
                {
                    if (!useSites.TryGetValue(used, out var sites))
                        useSites[used] = sites = [];
                    sites.Add(instruction);
                }
            }
        }

        foreach (var phi in merge.Instructions)
        {
            if (phi.OpCode != OpCode.Phi)
                continue;

            if (phi.Operands[0] is not LocalVariable phiDest)
                return false;

            var phiUses = useSites.TryGetValue(phiDest, out var sites) ? sites : [];

            if (phiUses.Count == 0)
            {
                removable.Add(phi);
                continue;
            }

            if (ReferenceEquals(phi, invokeDataPhi))
            {
                foreach (var use in phiUses)
                {
                    if (use is not { OpCode: OpCode.Move, Operands: [LocalVariable loaded, MemoryOperand] }
                        || (useSites.TryGetValue(loaded, out var loadUses) && loadUses.Count > 0))
                        return false;

                    removable.Add(use);
                }

                removable.Add(phi);
                continue;
            }

            // If a non-invokeData phi has a unique input defined outside the excised region (the value
            // flowing through from head untouched on the fast path), bypass the phi to that value.
            LocalVariable? outsideInput = null;
            var allOutsideSame = true;
            for (var i = 1; i < phi.Operands.Count; i++)
            {
                if (phi.Operands[i] is not LocalVariable input || regionDefs.Contains(input))
                    continue;
                if (outsideInput == null)
                    outsideInput = input;
                else if (!ReferenceEquals(outsideInput, input))
                    allOutsideSame = false;
            }

            if (outsideInput != null && allOutsideSame)
            {
                phiReplacements.Add((phiDest, outsideInput));
                removable.Add(phi);
                continue;
            }

            return false;
        }

        return true;
    }

    private static void ReplaceLocalEverywhere(ISILControlFlowGraph cfg, LocalVariable oldLocal, LocalVariable newLocal)
    {
        foreach (var block in cfg.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                var dest = instruction.Destination;
                for (var i = 0; i < instruction.Operands.Count; i++)
                {
                    var op = instruction.Operands[i];
                    if (ReferenceEquals(op, dest))
                        continue;

                    switch (op)
                    {
                        case LocalVariable l when ReferenceEquals(l, oldLocal):
                            instruction.SetOperand(i, newLocal);
                            break;
                        case AddressOf { Target: LocalVariable a } when ReferenceEquals(a, oldLocal):
                            instruction.SetOperand(i, new AddressOf(newLocal));
                            break;
                        case MemoryOperand m:
                            var changed = false;
                            if (ReferenceEquals(m.Base, oldLocal)) { m.Base = newLocal; changed = true; }
                            if (ReferenceEquals(m.Index, oldLocal)) { m.Index = newLocal; changed = true; }
                            if (changed) instruction.SetOperand(i, m);
                            break;
                    }
                }
            }
        }
    }

    private static bool Uses(Instruction instruction, HashSet<LocalVariable> candidates)
        => UsedLocals(instruction).Any(candidates.Contains);

    private static IEnumerable<LocalVariable> UsedLocals(Instruction instruction)
    {
        for (var i = 0; i < instruction.Operands.Count; i++)
        {
            if (ReferenceEquals(instruction.Operands[i], instruction.Destination))
                continue;

            switch (instruction.Operands[i])
            {
                case LocalVariable local:
                    yield return local;
                    break;
                case AddressOf { Target: LocalVariable addressed }:
                    yield return addressed;
                    break;
                case MemoryOperand memory:
                    if (memory.Base is LocalVariable baseLocal)
                        yield return baseLocal;
                    if (memory.Index is LocalVariable indexLocal)
                        yield return indexLocal;
                    break;
            }
        }
    }
}
