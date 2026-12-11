using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

// Remove null and bounds checks which are explicit in il2cpp but implicit in IL
public static class InjectedCheckRemover
{
    public static void Run(MethodAnalysisContext method, bool preserveAddressedStackSubSlots = false)
    {
        var returnsException = IsExceptionType(method.ReturnType);
        RunInternal(method.ControlFlowGraph!, returnsException, preserveAddressedStackSubSlots);
    }

    public static void Run(ISILControlFlowGraph cfg, bool preserveAddressedStackSubSlots = false) => RunInternal(cfg, returnsException: false, preserveAddressedStackSubSlots);

    private static void RunInternal(ISILControlFlowGraph cfg, bool returnsException, bool preserveAddressedStackSubSlots)
    {
        var defOf = BuildDefMap(cfg);
        var removedAny = false;

        foreach (var block in cfg.Blocks)
        {
            if (block.BlockType != BlockType.TwoWay || block.Instructions.Count == 0)
                continue;

            var terminator = block.Instructions[^1];

            if (terminator.OpCode != OpCode.ConditionalJump)
                continue;

            if (terminator.Operands[0] is not Block target || GetInjectedThrowType(target, returnsException, 0) is not { } thrownType)
                continue;

            if (terminator.Operands[1] is not LocalVariable condition
                || !defOf.TryGetValue(condition, out var definition)
                || !IsInjectedCheck(definition, thrownType, defOf))
                continue;

            terminator.OpCode = OpCode.Nop;
            terminator.SetOperands();

            block.Successors.Remove(target);
            target.Predecessors.Remove(block);
            block.CalculateBlockType();
            removedAny = true;
        }

        if (!removedAny)
            return;

        // delete any throw blocks
        cfg.RemoveUnreachableBlocks();
        DeadCodeEliminator.Run(cfg, preserveAddressedStackSubSlots);
    }

    private static bool IsExceptionType(TypeAnalysisContext? type)
    {
        for (var cur = type; cur != null; cur = cur.BaseType)
        {
            if (cur.FullName == "System.Exception")
                return true;
            if (ReferenceEquals(cur.BaseType, cur))
                break;
        }
        return false;
    }

    private static bool IsInjectedCheck(Instruction definition, string thrownType, Dictionary<LocalVariable, Instruction> defOf) =>
        thrownType switch
        {
            "System.NullReferenceException" => definition is { OpCode: OpCode.CheckEqual } && definition.Operands[2] is Immediate { Value: 0 },
            "System.IndexOutOfRangeException" => definition.OpCode is >= OpCode.CheckEqual and <= OpCode.CheckLessOrEqual,
            "System.ArrayTypeMismatchException" => definition is { OpCode: OpCode.CheckEqual, Operands: [_, LocalVariable tested, Immediate { Value: 0 }] }
                && defOf.TryGetValue(tested, out var testedDef)
                && testedDef.OpCode == OpCode.IsInstance,
            _ => false
        };

    // The full name of the exception if this block does nothing but throw an injected check's exception, else null.
    private static string? GetInjectedThrowType(Block block, bool returnsException, int depth, LocalVariable? incomingException = null)
    {
        if (depth > 2)
            return null;

        string? thrown = null;
        LocalVariable? constructedException = incomingException;

        foreach (var instruction in block.Instructions)
        {
            switch (instruction.OpCode)
            {
                case OpCode.Nop or OpCode.Interrupt:
                case OpCode.Return when thrown != null:
                    continue;

                // 共享异常尾块中的 Phi（如合并来自不同分支的 NullReferenceException 与 IndexOutOfRangeException 到同一 Throw）
                case OpCode.Phi when constructedException != null
                    && instruction.Operands.Count >= 2
                    && instruction.Operands[0] is LocalVariable phiEx
                    && instruction.Operands.Skip(1).Any(op => ReferenceEquals(op, constructedException)):
                    constructedException = phiEx;
                    continue;

                case OpCode.Throw when thrown == null
                    && instruction.Operands is [TypeAnalysisContext { FullName: "System.NullReferenceException" or "System.IndexOutOfRangeException" or "System.ArrayTypeMismatchException" } exception]:
                    thrown = exception.FullName;
                    continue;

                // ARM64 常见形态：ThrowHelperRecovery 将返回寄存器复用的异常辅助调用转为 Newobj NullReferenceException/IndexOutOfRangeException/ArrayTypeMismatchException
                // 后紧跟 Return ex（或穿透到另一异常块）；只要当前方法不返回异常类型，即为 IL2CPP 注入检查。
                case OpCode.Newobj when !returnsException && thrown == null
                    && instruction.Operands is [LocalVariable exLocal, TypeAnalysisContext { FullName: "System.NullReferenceException" or "System.IndexOutOfRangeException" or "System.ArrayTypeMismatchException" } newEx]:
                    thrown = newEx.FullName;
                    constructedException = exLocal;
                    continue;

                case OpCode.Throw when constructedException != null
                    && instruction.Operands is [LocalVariable thrownLocal]
                    && ReferenceEquals(thrownLocal, constructedException):
                    if (thrown == null && incomingException != null)
                        thrown = "System.Exception";
                    continue;

                case OpCode.Jump when instruction.Operands is [Block nextBlock]:
                    if (thrown != null)
                        return GetInjectedThrowType(nextBlock, returnsException, depth + 1, constructedException) != null ? thrown : null;
                    return GetInjectedThrowType(nextBlock, returnsException, depth + 1, constructedException);

                default:
                    return null;
            }
        }

        // 若块仅做了 Newobj 异常但既未 Return 也未 Throw，检查其唯一后继块是否也是纯异常抛出块（ARM64 共享异常尾块）
        if (constructedException != null && block.Successors.Count == 1)
        {
            var succ = block.Successors[0];
            if (succ.Instructions.Count > 0 && GetInjectedThrowType(succ, returnsException, depth + 1, constructedException) != null)
                return thrown;
        }

        return thrown;
    }

    private static Dictionary<LocalVariable, Instruction> BuildDefMap(ISILControlFlowGraph cfg)
    {
        var defs = new Dictionary<LocalVariable, Instruction>();

        foreach (var instruction in cfg.Instructions)
            if (instruction.Destination is LocalVariable local)
                defs[local] = instruction;

        return defs;
    }
}
