using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

// Recovers IndirectCall / IndirectJump (call/tail-jmp reg) for delegate invoke back to actual calls on Invoke.
public static class DelegateInvokeRecovery
{
    public static void Run(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph!;
        var definitions = new Dictionary<LocalVariable, Instruction>();
        foreach (var block in cfg.Blocks)
            foreach (var ins in block.Instructions)
                if (ins.Destination is LocalVariable dest)
                    definitions[dest] = ins;

        // Il2CppObject is two pointers (klass, monitor), then method_ptr (offset 2*ptr), then invoke_impl (offset 3*ptr).
        var ptrSize = method.AppContext.Binary.is32Bit ? 4 : 8;
        var methodPtrOffset = ptrSize * 2;
        var invokeImplOffset = ptrSize * 3;

        foreach (var block in cfg.Blocks)
        {
            for (var i = 0; i < block.Instructions.Count; i++)
            {
                var instruction = block.Instructions[i];
                if (instruction.OpCode is not (OpCode.IndirectCall or OpCode.IndirectJump))
                    continue;

                if (!TryExtractDelegateLocal(instruction, definitions, methodPtrOffset, invokeImplOffset, out var delegateLocal, out var delegateType))
                    continue;

                if (FindInvokeMethod(delegateType) is not { } invoke)
                    continue;

                if (RewriteAsInvoke(method, block, i, instruction, delegateLocal, invoke))
                {
                    if (block.Instructions.Count > i + 1 && block.Instructions[i + 1].OpCode == OpCode.Return)
                        i++;
                }
            }
        }
    }

    private static bool IsDelegateType(TypeAnalysisContext? type) =>
        type != null && (type.IsDelegate || (type is GenericInstanceTypeAnalysisContext gi && gi.GenericType.IsDelegate));

    private static MethodAnalysisContext? FindInvokeMethod(TypeAnalysisContext delegateType)
    {
        if (delegateType is GenericInstanceTypeAnalysisContext gi)
        {
            var openInvoke = gi.GenericType.Methods.FirstOrDefault(m => m.Name == "Invoke");
            if (openInvoke == null)
                return null;
            return new ConcreteGenericMethodAnalysisContext(openInvoke, gi.GenericArguments, []);
        }

        return delegateType.Methods.FirstOrDefault(m => m.Name == "Invoke");
    }

    private static bool TryExtractDelegateLocal(
        Instruction call,
        Dictionary<LocalVariable, Instruction> definitions,
        int methodPtrOffset,
        int invokeImplOffset,
        out LocalVariable delegateLocal,
        out TypeAnalysisContext delegateType)
    {
        delegateLocal = null!;
        delegateType = null!;

        if (call.Operands.Count == 0)
            return false;

        var targetOp = call.Operands[0];

        // 解包最多 4 层 `Move target, src`
        for (var depth = 0; depth < 4 && targetOp is LocalVariable targetLv; depth++)
        {
            if (definitions.TryGetValue(targetLv, out var def) && def is { OpCode: OpCode.Move, Operands: [_, var src] })
                targetOp = src;
            else
                break;
        }

        // 1) 未解析的内存加载 `[delegateLocal + 0x10 / 0x18]`
        if (targetOp is MemoryOperand memory
            && (memory.Addend == invokeImplOffset || memory.Addend == methodPtrOffset)
            && memory.Index == null && memory.Scale == 0
            && memory.Base is LocalVariable memDel && IsDelegateType(memDel.Type))
        {
            delegateLocal = memDel;
            delegateType = memDel.Type!;
            return true;
        }

        // 2) 经 ResolveFieldOffsets 解析后的委托内部字段 `delegateLocal.invoke_impl` / `delegateLocal.method_ptr`
        if (targetOp is FieldReference fr
            && fr.Field.Name is "invoke_impl" or "method_ptr" or "method_code"
            && fr.InnerPath.Length == 0
            && IsDelegateType(fr.Local.Type))
        {
            delegateLocal = fr.Local;
            delegateType = fr.Local.Type!;
            return true;
        }

        return false;
    }

    private static bool RewriteAsInvoke(
        MethodAnalysisContext caller,
        Block block,
        int instructionIndex,
        Instruction call,
        LocalVariable delegateLocal,
        MethodAnalysisContext invoke)
    {
        if (invoke.AppContext.InstructionSet.CallingConventionResolver is not { } callingConventions
            || !callingConventions.HasRawArgumentLayout(call, invoke.AppContext))
            return false;

        var isTailCall = call.OpCode == OpCode.IndirectJump;

        // Remap while OpCode is still IndirectCall/IndirectJump so PresentStackSlots recognizes raw layout
        // even after copy-propagation folded FieldReference/Immediate into register slots.
        callingConventions.RemapRawArguments(call, invoke, caller, block);

        // Operand layout after RemapRawArguments (ArgBase == 2): [target, retVal, receiver(method_code), params..., MethodInfo]
        call.SetOperand(0, invoke);
        if (call.Operands.Count > 2)
            call.SetOperand(2, delegateLocal);

        var currentIndex = block.Instructions.IndexOf(call);
        if (currentIndex < 0)
            currentIndex = instructionIndex;

        if (invoke.IsVoid)
        {
            call.RemoveOperandAt(1);
            call.OpCode = OpCode.CallVoid;
            if (isTailCall)
            {
                block.Instructions.Insert(currentIndex + 1, new Instruction(call.Index, OpCode.Return));
                block.CalculateBlockType();
            }
        }
        else
        {
            call.OpCode = OpCode.Call;
            if (call.Operands[1] is LocalVariable retLocal)
            {
                retLocal.Type ??= invoke.ReturnType;
                if (invoke.ReturnType.FullName is "System.Single" or "System.Double" &&
                    call.Arm64FloatReturnCopy is { OpCode: OpCode.Move } copy)
                {
                    copy.SetOperand(1, retLocal);
                    if (copy.Destination is LocalVariable fp) fp.Type = invoke.ReturnType;
                }
            }

            if (isTailCall)
            {
                var retInstr = caller.IsVoid
                    ? new Instruction(call.Index, OpCode.Return)
                    : new Instruction(call.Index, OpCode.Return, call.Operands[1]);
                block.Instructions.Insert(currentIndex + 1, retInstr);
                block.CalculateBlockType();
            }
        }

        return true;
    }

    /// <summary>
    /// 拆分 Clang 尾部合并的共享委托构造函数调用（如 <c>LeanTween.followDamp</c> 中 10 个 switch 分支各自执行
    /// <c>Newobj del; Move fnPtr, methodof(lambda_i); Jump @merge</c>，汇合块仅执行 <c>CallVoid Delegate..ctor(del, target, [fnPtr])</c>）：
    /// 将该 <c>Delegate..ctor</c> 安全克隆回各前驱分支紧邻 <c>Newobj</c> 处并直接传入对应的 <c>methodof(lambda_i)</c>，
    /// 使 <see cref="IlGenerator"/> 能融合出合法的 <c>ldftn + newobj Delegate::.ctor</c>，彻底消除 120+ 处
    /// <c>new Delegate(null, (IntPtr)0)</c>（CS0149）并完整还原每个分支的真实委托方法。
    /// </summary>
    public static bool SplitSharedDelegateConstructors(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph;
        if (cfg == null)
            return false;

        var changed = false;

        foreach (var mergeBlock in cfg.Blocks)
        {
            if (mergeBlock.Predecessors.Count < 2 || mergeBlock.Instructions.Count == 0)
                continue;

            for (var insIdx = 0; insIdx < mergeBlock.Instructions.Count; insIdx++)
            {
                var ctorCall = mergeBlock.Instructions[insIdx];
                if (ctorCall.OpCode != OpCode.CallVoid
                    || ctorCall.Operands.Count < 4
                    || ctorCall.Operands[0] is not MethodAnalysisContext { Name: ".ctor" } ctor
                    || !IsDelegateType(ctor.DeclaringType)
                    || ctorCall.Operands[1] is not LocalVariable delLocal)
                    continue;

                var targetOp = ctorCall.Operands[2];
                LocalVariable? fnPtrLocal = ctorCall.Operands[3] switch
                {
                    LocalVariable lv => lv,
                    MemoryOperand { Index: null, Scale: 0, Addend: 0, Base: LocalVariable memLv } => memLv,
                    _ => null,
                };
                if (fnPtrLocal == null)
                    continue;

                var mergePrefixSafe = true;
                for (var p = 0; p < insIdx; p++)
                {
                    if (InstructionMentionsLocal(mergeBlock.Instructions[p], delLocal)
                        || InstructionMentionsLocal(mergeBlock.Instructions[p], fnPtrLocal)
                        || (targetOp is LocalVariable tLv && ReferenceEquals(mergeBlock.Instructions[p].Destination, tLv)))
                    {
                        mergePrefixSafe = false;
                        break;
                    }
                }
                if (!mergePrefixSafe)
                    continue;

                var plans = new List<(Block PredBlock, int MoveIdx, Block NewobjBlock, int NewobjIdx, RuntimeMethodInfoAnalysisContext MethodInfo)>(mergeBlock.Predecessors.Count);
                var allMatched = true;

                foreach (var pred in mergeBlock.Predecessors)
                {
                    var moveIdx = -1;
                    RuntimeMethodInfoAnalysisContext? rmi = null;
                    for (var k = pred.Instructions.Count - 1; k >= 0; k--)
                    {
                        var ins = pred.Instructions[k];
                        if (ReferenceEquals(ins.Destination, fnPtrLocal))
                        {
                            if (ins.OpCode == OpCode.Move && ins.Operands.Count >= 2 && ins.Operands[1] is RuntimeMethodInfoAnalysisContext foundRmi)
                            {
                                moveIdx = k;
                                rmi = foundRmi;
                            }
                            break;
                        }
                    }

                    if (moveIdx < 0 || rmi == null)
                    {
                        allMatched = false;
                        break;
                    }

                    Block? newobjBlock = null;
                    var newobjIdx = -1;
                    for (var k = pred.Instructions.Count - 1; k >= 0; k--)
                    {
                        var ins = pred.Instructions[k];
                        if (ins.OpCode == OpCode.Newobj && ins.Operands.Count >= 2 && ReferenceEquals(ins.Operands[0], delLocal))
                        {
                            newobjBlock = pred;
                            newobjIdx = k;
                            break;
                        }
                        if (InstructionMentionsLocal(ins, delLocal))
                            break;
                    }

                    if (newobjBlock == null
                        && pred.Predecessors.Count == 1
                        && pred.Predecessors[0].Successors.Count == 1)
                    {
                        var parentPred = pred.Predecessors[0];
                        for (var k = parentPred.Instructions.Count - 1; k >= 0; k--)
                        {
                            var ins = parentPred.Instructions[k];
                            if (ins.OpCode == OpCode.Newobj && ins.Operands.Count >= 2 && ReferenceEquals(ins.Operands[0], delLocal))
                            {
                                newobjBlock = parentPred;
                                newobjIdx = k;
                                break;
                            }
                            if (InstructionMentionsLocal(ins, delLocal))
                                break;
                        }
                    }

                    if (newobjBlock == null || newobjIdx < 0)
                    {
                        allMatched = false;
                        break;
                    }

                    if (targetOp is LocalVariable targetLocal)
                    {
                        var targetModified = false;
                        if (ReferenceEquals(newobjBlock, pred))
                        {
                            for (var k = newobjIdx + 1; k < pred.Instructions.Count; k++)
                                if (ReferenceEquals(pred.Instructions[k].Destination, targetLocal))
                                    targetModified = true;
                        }
                        else
                        {
                            for (var k = newobjIdx + 1; k < newobjBlock.Instructions.Count; k++)
                                if (ReferenceEquals(newobjBlock.Instructions[k].Destination, targetLocal))
                                    targetModified = true;
                            for (var k = 0; k < pred.Instructions.Count; k++)
                                if (ReferenceEquals(pred.Instructions[k].Destination, targetLocal))
                                    targetModified = true;
                        }
                        if (targetModified)
                        {
                            allMatched = false;
                            break;
                        }
                    }

                    plans.Add((pred, moveIdx, newobjBlock, newobjIdx, rmi));
                }

                if (!allMatched || plans.Count != mergeBlock.Predecessors.Count)
                    continue;

                foreach (var (predBlock, moveIdx, newobjBlock, newobjIdx, rmi) in plans)
                {
                    var clonedArgs = new List<IOperand>(ctorCall.Operands.Count);
                    for (var oi = 0; oi < ctorCall.Operands.Count; oi++)
                        clonedArgs.Add(oi == 3 ? rmi : ctorCall.Operands[oi]);

                    var pushedCtor = new Instruction(ctorCall.Index, OpCode.CallVoid, clonedArgs);

                    predBlock.Instructions[moveIdx].OpCode = OpCode.Nop;
                    predBlock.Instructions[moveIdx].SetOperands();
                    predBlock.Instructions[moveIdx].ImplicitDefinition = null;

                    newobjBlock.Instructions.Insert(newobjIdx + 1, pushedCtor);
                }

                mergeBlock.Instructions[insIdx].OpCode = OpCode.Nop;
                mergeBlock.Instructions[insIdx].SetOperands();
                mergeBlock.Instructions[insIdx].ImplicitDefinition = null;
                changed = true;
            }
        }

        return changed;
    }

    private static bool InstructionMentionsLocal(Instruction ins, LocalVariable target)
    {
        foreach (var op in ins.Operands)
        {
            if (ReferenceEquals(op, target))
                return true;
            if (op is MemoryOperand mem && (ReferenceEquals(mem.Base, target) || ReferenceEquals(mem.Index, target)))
                return true;
            if (op is FieldReference fr && ReferenceEquals(fr.Local, target))
                return true;
            if (op is AddressOf { Target: LocalVariable lv } && ReferenceEquals(lv, target))
                return true;
            if (op is AddressOf { Target: FieldReference afr } && ReferenceEquals(afr.Local, target))
                return true;
        }
        return false;
    }
}
