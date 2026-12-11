using System.Collections.Generic;
using System.Linq;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.PE.DotNet.Cil;

namespace Cpp2IL.Core.Analysis;

internal static class ManagedCatchRegions
{
    // The lifter initially protects each throwing operation at its proven native
    // site. Combine consecutive sites when a single C# try has the same behavior.
    // The gap may contain local copies, NOPs and branches to the next instruction.
    internal static void Combine(CilMethodBody body)
    {
        var handlers = body.ExceptionHandlers;
        if (handlers.Count < 2) return;
        var code = body.Instructions;
        code.CalculateOffsets();
        var index = code.Select((op, i) => (op.Offset, i)).ToDictionary(pair => pair.Offset, pair => pair.i);
        for (int i = 1; i < handlers.Count; i++)
        {
            var left = handlers[i - 1];
            var right = handlers[i];
            if (left.HandlerType != CilExceptionHandlerType.Exception || right.HandlerType != CilExceptionHandlerType.Exception ||
                left.ExceptionType?.FullName != right.ExceptionType?.FullName ||
                left.TryStart == null || left.TryEnd == null || left.HandlerStart == null || left.HandlerEnd == null ||
                right.TryStart == null || right.TryEnd == null || right.HandlerStart == null || right.HandlerEnd == null) continue;
            int first = index[left.TryStart.Offset], pop = index[left.HandlerStart.Offset], gap = index[left.HandlerEnd.Offset];
            int next = index[right.TryStart.Offset], nextPop = index[right.HandlerStart.Offset];
            if (pop <= first || gap != pop + 2 || next < gap || nextPop <= next ||
                code[pop].OpCode != CilOpCodes.Pop || code[nextPop].OpCode != CilOpCodes.Pop ||
                code[pop - 1].OpCode != CilOpCodes.Leave || code[pop - 1].Operand is not ICilLabel resume || resume.Offset != left.HandlerEnd.Offset ||
                code[pop + 1].OpCode != CilOpCodes.Leave || code[nextPop + 1].OpCode != CilOpCodes.Leave ||
                code[pop + 1].Operand is not ICilLabel target || code[nextPop + 1].Operand is not ICilLabel other || target.Offset != other.Offset) continue;

            bool safe = true;
            for (int j = gap; j < next && safe; j++)
            {
                safe = code[j].OpCode.Code switch
                {
                    CilCode.Nop or CilCode.Ldloc or CilCode.Ldloc_S or CilCode.Ldloc_0 or CilCode.Ldloc_1 or CilCode.Ldloc_2 or CilCode.Ldloc_3
                    or CilCode.Stloc or CilCode.Stloc_S or CilCode.Stloc_0 or CilCode.Stloc_1 or CilCode.Stloc_2 or CilCode.Stloc_3 => true,
                    CilCode.Br or CilCode.Br_S => code[j].Operand is ICilLabel branch && branch.Offset == code[j + 1].Offset,
                    _ => false
                };
            }
            // Entering the middle of a try from the outside would make invalid IL.
            for (int j = 0; j < code.Count && safe; j++)
            {
                if (j >= first && j < nextPop) continue;
                bool Enters(ICilLabel label) => label.Offset >= code[first].Offset && label.Offset < code[nextPop].Offset;
                if (code[j].Operand is ICilLabel label) safe = !Enters(label);
                else if (code[j].Operand is IEnumerable<ICilLabel> labels) safe = !labels.Any(Enters);
            }
            if (!safe) continue;
            for (int j = pop - 1; j < gap; j++)
            {
                code[j].OpCode = CilOpCodes.Nop;
                code[j].Operand = null;
            }
            right.TryStart = left.TryStart;
            handlers.RemoveAt(i - 1);
            i--;
        }
    }
}
