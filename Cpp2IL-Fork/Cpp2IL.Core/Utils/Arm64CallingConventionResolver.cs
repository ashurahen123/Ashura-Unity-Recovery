using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Utils;

// integer args in X0-X7, fp args in V0-V7 (independent counters), rest on the stack.
// Oversized struct returns (>16B non-HFA) go via a pointer in X8, which is not an argument register.
public class Arm64CallingConventionResolver : BaseCallingConventionResolver
{
    internal static void BindFloatReturn(Instruction call, MethodAnalysisContext target)
    {
        if (call.Arm64FloatReturnCopies is not { } copies || call.Destination is not LocalVariable result)
            return;
        var type = target.ReturnType;
        var scalar = IsFloatingPoint(type);
        var paths = scalar ? null : GetHfaFieldPaths(type);
        if (!scalar && paths == null)
            return;
        result.Type = type;
        for (var i = 0; i < (paths?.Length ?? 1); i++)
        {
            var copy = copies[i];
            if (copy.OpCode != OpCode.Move || copy.Destination is not LocalVariable component)
                continue;
            if (paths == null)
            {
                copy.SetOperand(1, result);
                component.Type = type;
                continue;
            }
            var path = paths[i];
            copy.SetOperand(1, new FieldReference(path[0], result, path[^1].Offset, path.Length > 1 ? path.Skip(1).ToArray() : null));
            component.Type = path[^1].FieldType;
        }
    }

    private const int PtrSize = 8;

    private static readonly string[] IntegerRegisters = ["X0", "X1", "X2", "X3", "X4", "X5", "X6", "X7"];
    private static readonly string[] FloatRegisters = ["V0", "V1", "V2", "V3", "V4", "V5", "V6", "V7"];

    public override Register ReturnRegister(MethodAnalysisContext ctx)
        => new(null, UsesFloatReturnRegister(ctx.ReturnType) ? "V0" : "X0");

    public override Register? HiddenReturnBufferRegister(MethodAnalysisContext ctx)
        => ReturnsViaHiddenBuffer(ctx) ? new Register(null, "X8") : null;

    public override bool ReturnsViaHiddenBuffer(MethodAnalysisContext ctx)
    {
        if (ctx.IsVoid)
            return false;

        var returnType = ctx.ReturnType;
        if (!returnType.IsValueType || IsFloatingPoint(returnType) || IsHomogeneousFloatAggregate(returnType))
            return false;

        var size = TypeSizes.UnboxedSize(returnType, PtrSize);
        if (size == 0)
            return false; // unknown size (e.g. generic), assume a register return

        return size > 16;
    }

    private static bool UsesFloatReturnRegister(TypeAnalysisContext type)
        => IsFloatingPoint(type) || IsHomogeneousFloatAggregate(type);

    /// <summary>
    /// Under AAPCS64, a Homogeneous Floating-point Aggregate (HFA) of 1 to 4 float or double fields
    /// (e.g. UnityEngine.Vector2, Vector3, Vector4, Quaternion, Color, Rect, Matrix4x4 row) is passed
    /// and returned in V0..V7 rather than X0..X7 or via X8 hidden buffer.
    /// </summary>
    public static bool IsHomogeneousFloatAggregate(TypeAnalysisContext type)
        => CountHfaElements(type, out _) is >= 1 and <= 4;

    public static int GetHfaElementCount(TypeAnalysisContext type)
        => CountHfaElements(type, out _);

    public static int GetHfaElementInfo(TypeAnalysisContext type, out string? elementFullName)
        => CountHfaElements(type, out elementFullName);

    /// <summary>
    /// 按内存偏移升序展平 HFA 值类型结构体的全部标量字段路径（长度 2..4，全为 Single 或全为 Double）。
    /// 排除显式重叠布局（union）或缺失偏移信息的类型；失败返回 null。
    /// </summary>
    public static FieldAnalysisContext[][]? GetHfaFieldPaths(TypeAnalysisContext type)
    {
        var count = CountHfaElements(type, out var elemName);
        if (count is < 2 or > 4 || elemName == null)
            return null;

        var paths = new List<(int Offset, FieldAnalysisContext[] Path)>();
        if (!CollectHfaFieldPaths(type, elemName, 0, [], paths, 0))
            return null;

        if (paths.Count != count)
            return null;

        paths.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        var elemSize = elemName == "System.Double" ? 8 : 4;

        for (var i = 1; i < paths.Count; i++)
        {
            // 要求各分量偏移严格递增且无重叠（防 ExplicitLayout union 误匹配）
            if (paths[i].Offset - paths[i - 1].Offset != elemSize)
                return null;
        }

        return paths.Select(p => p.Path).ToArray();
    }

    private static bool CollectHfaFieldPaths(
        TypeAnalysisContext type,
        string expectedElemFullName,
        int baseOffset,
        List<FieldAnalysisContext> prefix,
        List<(int Offset, FieldAnalysisContext[] Path)> results,
        int depth)
    {
        if (depth > 4 || !type.IsValueType || type.IsEnumType)
            return false;

        if ((type.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout)
            return false;

        var instanceFields = new List<FieldAnalysisContext>();
        foreach (var field in type.Fields)
        {
            if (field.IsStatic || (field.Attributes & FieldAttributes.Literal) != 0)
                continue;
            instanceFields.Add(field);
        }

        if (instanceFields.Count == 0)
            return false;

        // 归一化基址偏移（部分 IL2CPP 元数据把 struct 字段偏移记为包含 0x10 装箱头，减掉最小偏移得到相对偏移）
        var minOffset = int.MaxValue;
        foreach (var f in instanceFields)
        {
            if (f.Offset < 0)
                return false;
            if (f.Offset < minOffset)
                minOffset = f.Offset;
        }

        foreach (var field in instanceFields)
        {
            var relOffset = field.Offset - minOffset;
            var absOffset = baseOffset + relOffset;
            var nextPrefix = new List<FieldAnalysisContext>(prefix.Count + 1);
            nextPrefix.AddRange(prefix);
            nextPrefix.Add(field);

            if (field.FieldType.FullName == expectedElemFullName)
            {
                results.Add((absOffset, nextPrefix.ToArray()));
            }
            else if (field.FieldType.IsValueType && !field.FieldType.IsEnumType)
            {
                if (!CollectHfaFieldPaths(field.FieldType, expectedElemFullName, absOffset, nextPrefix, results, depth + 1))
                    return false;
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    public readonly record struct ManagedArgSlot(
        IOperand Operand,
        int ParameterIndex,
        TypeAnalysisContext? HfaType,
        int HfaFloatRegStart,
        int HfaRegCount,
        byte HfaElemBits);

    /// <summary>
    /// 按 AAPCS64 解析托管方法参数槽位，同时标注寄存器传递的 HFA 结构体所占浮点寄存器范围（V_start .. V_{start+count-1}）。
    /// </summary>
    public ManagedArgSlot[] ResolveForManagedDetailed(MethodAnalysisContext ctx)
    {
        var slots = new List<ManagedArgSlot>();

        var integer = 0;
        var floating = 0;
        var stack = 0;

        void AddSlot(ParameterAnalysisContext? par, int paramIdx)
        {
            var (isFloat, regCount) = par != null ? ClassifyTypeRegisters(par.ParameterType) : (false, 1);
            var count = System.Math.Max(1, regCount);

            TypeAnalysisContext? hfaType = null;
            byte hfaElemBits = 0;
            if (par != null && isFloat && count is >= 2 and <= 4
                && GetHfaElementInfo(par.ParameterType, out var elemName) == count
                && GetHfaFieldPaths(par.ParameterType) != null)
            {
                hfaType = par.ParameterType;
                hfaElemBits = elemName == "System.Double" ? (byte)64 : (byte)32;
            }

            if (isFloat)
            {
                if (floating + count <= FloatRegisters.Length)
                {
                    var start = floating;
                    slots.Add(new ManagedArgSlot(
                        new Register(null, FloatRegisters[start]),
                        paramIdx,
                        hfaType,
                        hfaType != null ? start : -1,
                        hfaType != null ? count : 0,
                        hfaElemBits));
                    floating += count;
                    return;
                }
                floating = FloatRegisters.Length;
            }
            else
            {
                if (integer + count <= IntegerRegisters.Length)
                {
                    slots.Add(new ManagedArgSlot(
                        new Register(null, IntegerRegisters[integer]),
                        paramIdx,
                        null, -1, 0, 0));
                    integer += count;
                    return;
                }
                integer = IntegerRegisters.Length;
            }

            var stackBytes = hfaType != null && hfaElemBits == 32
                ? ((count * 4 + 7) / 8) * 8
                : count * PtrSize;
            slots.Add(new ManagedArgSlot(
                new StackOffset(stack),
                paramIdx,
                hfaType,
                -1,
                hfaType != null ? count : 0,
                hfaElemBits));
            stack += stackBytes;
        }

        if (!ctx.IsStatic)
            AddSlot(null, -1);

        for (var i = 0; i < ctx.Parameters.Count; i++)
            AddSlot(ctx.Parameters[i], i);

        AddSlot(null, -2); // MethodInfo*

        return slots.ToArray();
    }

    protected override (bool IsFloat, int RegCount) ClassifyParameterRegisters(ParameterAnalysisContext parameter, ApplicationAnalysisContext app)
        => ClassifyTypeRegisters(parameter.ParameterType);

    public static (bool IsFloat, int RegCount) ClassifyTypeRegisters(TypeAnalysisContext type)
    {
        if (IsFloatingPoint(type))
            return (true, 1);

        var hfaCount = CountHfaElements(type, out _);
        if (hfaCount is >= 1 and <= 4)
            return (true, hfaCount);

        if (type.IsValueType && !type.IsEnumType)
        {
            var size = TypeSizes.UnboxedSize(type, PtrSize);
            if (size is > 8 and <= 16)
                return (false, 2);
            // Under AAPCS64, composite types > 16 bytes (non-HFA) are copied by caller to memory and passed as a single pointer in an X register
        }

        return (false, 1);
    }

    private static int CountHfaElements(TypeAnalysisContext type, out string? elementFullName, int depth = 0)
    {
        elementFullName = null;
        if (depth > 4 || !type.IsValueType || type.IsEnumType)
            return 0;

        if (type.FullName is "System.Single" or "System.Double")
        {
            elementFullName = type.FullName;
            return 1;
        }

        var count = 0;
        foreach (var field in type.Fields)
        {
            if (field.IsStatic || (field.Attributes & System.Reflection.FieldAttributes.Literal) != 0)
                continue;

            var subCount = CountHfaElements(field.FieldType, out var subElem, depth + 1);
            if (subCount <= 0 || subElem == null)
                return 0;

            if (elementFullName == null)
                elementFullName = subElem;
            else if (elementFullName != subElem)
                return 0; // mixed float and double is not an HFA

            count += subCount;
            if (count > 4)
                return 0;
        }

        return count;
    }

    protected override (string[] Integer, string[] Float) RawRegisters(ApplicationAnalysisContext app)
        => (IntegerRegisters, FloatRegisters);

    protected override StackOffset[] RawStackSlots(ApplicationAnalysisContext app)
    {
        var count = RequestedStackArgumentSlots;
        if (count <= 0)
            return [];

        var slots = new StackOffset[count];
        for (var i = 0; i < count; i++)
            slots[i] = new StackOffset(i * PtrSize);

        return slots;
    }

    protected override bool HiddenBufferConsumesArgumentSlot => false;

    public override IOperand[] ResolveForManaged(MethodAnalysisContext ctx)
    {
        var args = new List<IOperand>();

        var integer = 0;
        var floating = 0;
        var stack = 0;

        void AddParameter(ParameterAnalysisContext? par)
        {
            var (isFloat, regCount) = par != null ? ClassifyTypeRegisters(par.ParameterType) : (false, 1);
            var count = System.Math.Max(1, regCount);

            if (isFloat)
            {
                if (floating + count <= FloatRegisters.Length)
                {
                    args.Add(new Register(null, FloatRegisters[floating]));
                    floating += count;
                    return;
                }
                floating = FloatRegisters.Length;
            }
            else
            {
                if (integer + count <= IntegerRegisters.Length)
                {
                    args.Add(new Register(null, IntegerRegisters[integer]));
                    integer += count;
                    return;
                }
                integer = IntegerRegisters.Length;
            }

            args.Add(new StackOffset(stack));
            if (par != null && isFloat && count is >= 2 and <= 4
                && GetHfaElementInfo(par.ParameterType, out var stackElemName) == count
                && stackElemName == "System.Single")
            {
                stack += ((count * 4 + 7) / 8) * 8;
            }
            else
            {
                stack += count * PtrSize;
            }
        }

        if (!ctx.IsStatic)
            AddParameter(null);

        foreach (var par in ctx.Parameters)
            AddParameter(par);

        AddParameter(null); // The MethodInfo argument

        return args.ToArray();
    }
}
