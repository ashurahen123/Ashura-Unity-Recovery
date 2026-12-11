using System;
using System.Linq;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Recovers literals which are being put into float fields/used as float constants,
/// converting them from their uint bit patterns into actual float/double literals.
/// </summary>
public static class FloatLiteralRecovery
{
    public static void Run(MethodAnalysisContext method)
    {
        foreach (var instruction in method.ControlFlowGraph!.Blocks.SelectMany(block => block.Instructions))
        {
            // ResultType, not Field.FieldType: where the offset landed inside a value-type field the
            // type that decides whether the constant is a bit pattern is the innermost field's, and the
            // outer one is the struct holding it, which never matches Single or Double.
            if (instruction.OpCode == OpCode.Move && instruction.Operands is [FieldReference field, _])
                TryConvert(instruction, 1, field.ResultType);
            else if (instruction.OpCode == OpCode.Move && instruction.Operands is [ArrayAccess { Array.Type: SzArrayTypeAnalysisContext { ElementType: { } arrElemType } }, _])
                TryConvert(instruction, 1, arrElemType);
            else if (instruction.OpCode == OpCode.Move && instruction.Operands is [LocalVariable { Type: { } localType }, _])
                TryConvert(instruction, 1, localType);
            else if (instruction.OpCode == OpCode.Move && instruction.NativeFloatBits is 32 or 64 && instruction.Operands.Count >= 2)
                TryConvert(instruction, 1, NativeFloatType(instruction.NativeFloatBits, method)!);
            else if (instruction.OpCode == OpCode.Pack && instruction.Operands.Count >= 3)
                ConvertPackElements(instruction, method);
            else if (instruction.OpCode == OpCode.Return && instruction.Operands.Count >= 1 && !method.IsVoid)
                TryConvert(instruction, 0, method.ReturnType);
            else if (instruction.IsCall && instruction.Operands is [MethodAnalysisContext target, ..])
                ConvertArguments(instruction, target);
            else if (instruction.OpCode is OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide or OpCode.Modulo
                     or OpCode.CheckEqual or OpCode.CheckNotEqual or OpCode.CheckGreater or OpCode.CheckGreaterOrEqual
                     or OpCode.CheckLess or OpCode.CheckLessOrEqual
                     && instruction.Operands.Count >= 3)
            {
                var isComparison = instruction.OpCode is >= OpCode.CheckEqual and <= OpCode.CheckLessOrEqual;
                var floatType = NativeFloatType(instruction.NativeFloatBits, method)
                    ?? OperandFloatType(instruction.Operands[1], method)
                    ?? OperandFloatType(instruction.Operands[2], method)
                    ?? (!isComparison ? OperandFloatType(instruction.Operands[0], method) : null);

                if (floatType != null)
                {
                    TryConvert(instruction, 1, floatType);
                    TryConvert(instruction, 2, floatType);
                }
            }
        }
    }

    private static void ConvertPackElements(Instruction pack, MethodAnalysisContext method)
    {
        var destType = (pack.Operands[0] as LocalVariable)?.Type;
        var paths = destType != null ? Arm64CallingConventionResolver.GetHfaFieldPaths(destType) : null;
        var fallback = NativeFloatType(pack.NativeFloatBits, method);

        for (var i = 1; i < pack.Operands.Count; i++)
        {
            var elemType = paths != null && (i - 1) < paths.Length
                ? paths[i - 1][^1].FieldType
                : fallback;
            if (elemType != null)
                TryConvert(pack, i, elemType);
        }
    }

    private static TypeAnalysisContext? NativeFloatType(byte bits, MethodAnalysisContext method) => bits switch
    {
        32 => method.AppContext.SystemTypes.SystemSingleType,
        64 => method.AppContext.SystemTypes.SystemDoubleType,
        _ => null,
    };

    private static TypeAnalysisContext? OperandFloatType(IOperand operand, MethodAnalysisContext method) => operand switch
    {
        FloatLiteral => method.AppContext.SystemTypes.SystemSingleType,
        DoubleLiteral => method.AppContext.SystemTypes.SystemDoubleType,
        LocalVariable { Type: { FullName: "System.Single" or "System.Double" } t } => t,
        FieldReference { ResultType: { FullName: "System.Single" or "System.Double" } t } => t,
        _ => null,
    };

    private static void ConvertArguments(Instruction call, MethodAnalysisContext target)
    {
        var firstArgument = (call.OpCode == OpCode.Call ? 2 : 1) + (target.IsStatic ? 0 : 1);

        for (var i = 0; i < target.Parameters.Count; i++)
        {
            var index = firstArgument + i;

            if (index >= call.Operands.Count)
                break;

            TryConvert(call, index, target.Parameters[i].ParameterType);
        }
    }

    private static void TryConvert(Instruction instruction, int operandIndex, TypeAnalysisContext type)
    {
        if (!TryGetIntegerBits(instruction.Operands[operandIndex], out var bits))
            return;

        // TODO FIXME: We have to compare by name, not reference, because a field on a generic type resolves
        // TODO FIXME: to its own Single/Double context instance rather than the canonical one in SystemTypes.
        switch (type.FullName)
        {
            case "System.Single" when !IsSubnormalSingle((uint)bits) && !IsNaNSingle((uint)bits):
                instruction.SetOperand(operandIndex, new FloatLiteral(BitConverter.ToSingle(BitConverter.GetBytes((uint)bits), 0)));
                break;
            case "System.Double" when !IsSubnormalDouble(bits) && !IsNaNDouble(bits):
                instruction.SetOperand(operandIndex, new DoubleLiteral(BitConverter.ToDouble(BitConverter.GetBytes(bits), 0)));
                break;
        }
    }

    private static bool TryGetIntegerBits(IOperand operand, out ulong bits)
    {
        if (operand is Immediate immediate)
        {
            bits = immediate.UnsignedValue;
            return true;
        }

        bits = 0;
        return false;
    }

    // A subnormal has a zero exponent and a non-zero mantissa (zero itself is exempt). Real source
    // constants are never subnormal, so such a decode is a mislabelled integer rather than a float.
    private static bool IsSubnormalSingle(uint bits) => (bits & 0x7F800000u) == 0 && (bits & 0x007FFFFFu) != 0;

    private static bool IsSubnormalDouble(ulong bits) => (bits & 0x7FF0000000000000UL) == 0 && (bits & 0x000FFFFFFFFFFFFFUL) != 0;

    private static bool IsNaNSingle(uint bits) => (bits & 0x7F800000u) == 0x7F800000u && (bits & 0x007FFFFFu) != 0;

    private static bool IsNaNDouble(ulong bits) => (bits & 0x7FF0000000000000UL) == 0x7FF0000000000000UL && (bits & 0x000FFFFFFFFFFFFFUL) != 0;
}
