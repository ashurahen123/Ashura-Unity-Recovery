using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// ARM64 HFA 打包折叠与 8 字节打包结构体（如 RefreshRate / Vector2 / Vector2Int）位操作语义恢复：
/// 1) 将源分量全部来自同一结构体同顺序字段的 <c>Pack dst, s.x, s.y, s.z</c> 原地折叠为 <c>Move dst, s</c>，避免冗余临时构造；
/// 2) 将 8 字节双 32-bit 字段结构体的 <c>s >>> 32</c> / <c>s >> 32</c> 恢复为第二字段读取 <c>s.f1</c>（如 <c>refreshRateRatio.denominator</c>、<c>v.y</c>）；
/// 3) 将 8 字节双字段结构体的 <c>s &amp; 0xFFFFFFFF</c> 或直接参与标量算术的操作数恢复为首字段 <c>s.f0</c>（如 <c>refreshRateRatio.numerator</c>）；
/// 4) 在硬件明确标示为标量浮点算术（<c>NativeFloatBits &gt; 0</c>）而操作数仍为未拆包 HFA 结构体时，解包其首标量分量（<c>.x</c> / <c>.r</c>）。
/// </summary>
public static class HfaAndPackedStructRecovery
{
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("CPP2IL_PACKED_STRUCT") != "0";

    // ARM64 can copy adjacent int fields with one D-register load and store. Snapshot
    // the upper field alongside the lower one so overlapping source and destination work.
    public static void RecoverAdjacentIntCopies(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph!;
        if (!cfg.Instructions.Any(ins => ins is { OpCode: OpCode.Move, NativeOperandBits: 64, Operands: [FieldReference, LocalVariable] }))
            return;
        var definitions = BuildSingleDefinitions(cfg);
        foreach (var block in cfg.Blocks)
        {
            foreach (var store in block.Instructions.ToArray())
            {
                if (store is not { OpCode: OpCode.Move, NativeOperandBits: 64, Operands: [FieldReference dst, LocalVariable value] }
                    || !definitions.TryGetValue(value, out var load)
                    || load is not { OpCode: OpCode.Move, NativeOperandBits: 64, Operands: [_, FieldReference src] }
                    || src.ResultType.FullName != dst.ResultType.FullName
                    || NextInt(src) is not { } highSrc || NextInt(dst) is not { } highDst
                    || highSrc.ResultType.FullName != highDst.ResultType.FullName)
                    continue;
                int loadIndex = block.Instructions.IndexOf(load);
                if (loadIndex < 0 || loadIndex >= block.Instructions.IndexOf(store))
                    continue;
                string name = $"upper_{method.Locals.Count}";
                var saved = new LocalVariable(name, new Register(null, name), highSrc.ResultType);
                method.Locals.Add(saved);
                block.Instructions.Insert(loadIndex + 1, new Instruction(-1, OpCode.Move, saved, highSrc));
                block.Instructions.Insert(block.Instructions.IndexOf(store) + 1, new Instruction(-1, OpCode.Move, highDst, saved));
            }
        }

        static FieldReference? NextInt(FieldReference low)
        {
            if (low.Local.Type is not { IsValueType: false } owner || low.InnerPath.Length != 0
                || low.ResultType.FullName is not ("System.Int32" or "System.UInt32") || low.Field.BackingData?.FieldOffset != low.Offset
                || MetadataResolver.ResolveInstanceFieldAtOffset(owner, low.Offset + 4) is not { } upper
                || upper.Path.Length != 0 || upper.Outer.FieldType.FullName is not ("System.Int32" or "System.UInt32"))
                return null;
            return new FieldReference(upper.Outer, low.Local, low.Offset + 4);
        }
    }

    public static void Run(MethodAnalysisContext method)
    {
        if (!Enabled || method.ControlFlowGraph == null)
            return;

        var cfg = method.ControlFlowGraph;
        var defs = BuildSingleDefinitions(cfg);

        // 第 1 步：展开 AAPCS64 栈溢出 64-bit 打包 HFA（如 Color 以 2 个 64-bit 槽传参），
        // 解包 Pack 分量中的偏移 0 结构体（如 NavMeshHit -> m_Position.x / Ray -> m_Origin.x / Bounds -> m_Center.x / JointAngleLimits2D -> m_LowerAngle），
        // 再折叠同源冗余 Pack（直接把 Pack(navMeshHit.m_Position.x/y/z) 折叠为 navMeshHit.position）
        foreach (var instruction in cfg.Instructions)
        {
            if (instruction.OpCode == OpCode.Pack)
            {
                TryUnpackPacked64BitHfaPack(instruction, defs);
                if (instruction.OpCode == OpCode.Pack)
                    UnwrapPackLeadingStructOperands(instruction);
                if (instruction.OpCode == OpCode.Pack)
                    TryFoldPack(instruction, defs);
            }
        }

        // 第 2 步：恢复 8 字节双 32-bit 标量结构体的移位/掩码、单 32-bit 字段结构体的低 32 位掩码、
        // 偏移 0 结构体到首字段的精确解包（Call 实参 / Move / Return，如 KeyValuePair.Key / RaycastResult.gameObject / NavMeshHit.position / Scene.handle），
        // 以及标量浮点算术上的未拆包 HFA
        foreach (var instruction in cfg.Instructions)
        {
            if (instruction.OpCode == OpCode.Move
                && instruction.Operands is [var wholeDst, FieldReference { Offset: 0 } zeroFieldRef]
                && zeroFieldRef.Local.Type is { IsValueType: true, IsEnumType: false } wholeSrcType
                && TryGetSourceType(wholeDst) is { } wholeDstType
                && wholeDstType.FullName == wholeSrcType.FullName
                && zeroFieldRef.ResultType.FullName != wholeDstType.FullName)
            {
                instruction.SetOperand(1, zeroFieldRef.Local);
                continue;
            }

            if (instruction.OpCode == OpCode.Move
                && instruction.Operands is [var moveDst, var moveSrc]
                && TryGetSourceType(moveDst) is { } moveDstType)
            {
                if (TryRewrapSingleFieldStructForExpectedType(moveSrc, moveDstType, defs) is { } rewrappedMove)
                {
                    instruction.SetOperand(1, rewrappedMove);
                    continue;
                }
                if (TryUnwrapLeadingFieldForExpectedType(moveSrc, moveDstType, method.DeclaringType) is { } unwrappedMove)
                {
                    instruction.SetOperand(1, unwrappedMove);
                    continue;
                }
            }

            if (instruction.OpCode == OpCode.Return
                && !method.IsVoid
                && instruction.Operands.Count >= 1)
            {
                if (TryRewrapSingleFieldStructForExpectedType(instruction.Operands[0], method.ReturnType, defs) is { } rewrappedRet)
                {
                    instruction.SetOperand(0, rewrappedRet);
                    continue;
                }
                if (TryUnwrapLeadingFieldForExpectedType(instruction.Operands[0], method.ReturnType, method.DeclaringType) is { } unwrappedRet)
                {
                    instruction.SetOperand(0, unwrappedRet);
                    continue;
                }
            }

            if (instruction.IsCall && instruction.Operands.Count >= 2 && instruction.Operands[0] is MethodAnalysisContext callee)
            {
                var thisIdx = instruction.OpCode == OpCode.Call ? 2 : 1;
                if (!callee.IsStatic
                    && callee.DeclaringType is { IsValueType: true, IsEnumType: false } declVt
                    && thisIdx < instruction.Operands.Count)
                {
                    var rawThis = instruction.Operands[thisIdx];
                    var innerTarget = rawThis is AddressOf addr ? addr.Target : rawThis;
                    if (TryUnwrapLeadingFieldForExpectedType(innerTarget, declVt, method.DeclaringType) is { } unwrappedThis)
                        instruction.SetOperand(thisIdx, new AddressOf(unwrappedThis));
                }

                var firstArg = thisIdx + (callee.IsStatic ? 0 : 1);
                for (var p = 0; p < callee.Parameters.Count; p++)
                {
                    var opIdx = firstArg + p;
                    if (opIdx >= instruction.Operands.Count)
                        break;

                    var paramType = callee.Parameters[p].ParameterType;
                    if (paramType is ByRefTypeAnalysisContext byRefParam)
                    {
                        var byRefTarget = instruction.Operands[opIdx] is AddressOf addr ? addr.Target : instruction.Operands[opIdx];
                        if (byRefParam.ElementType is { IsValueType: true, IsEnumType: false } expectedVt
                            && TryUnwrapLeadingFieldForExpectedType(byRefTarget, expectedVt, method.DeclaringType) is { } unwrappedRefArg)
                            instruction.SetOperand(opIdx, new AddressOf(unwrappedRefArg));
                        continue;
                    }

                    if (TryRewrapSingleFieldStructForExpectedType(instruction.Operands[opIdx], paramType, defs) is { } rewrappedArg)
                        instruction.SetOperand(opIdx, rewrappedArg);
                    else if (TryUnwrapLeadingFieldForExpectedType(instruction.Operands[opIdx], paramType, method.DeclaringType) is { } unwrappedArg)
                        instruction.SetOperand(opIdx, unwrappedArg);
                }
            }

            if (instruction.OpCode == OpCode.And
                && instruction.Operands is [LocalVariable nullableAndDest, var nullableAndSrc, Immediate { UnsignedValue: 1UL or 0xFFUL or 0xFFFFFFFFUL }]
                && TryGetSourceType(nullableAndSrc) is { } nullableAndType
                && nullableAndType.FullName.StartsWith("System.Nullable`1", StringComparison.Ordinal)
                && TryGetNullableHasValueField(nullableAndType, out var nullableHasValField)
                && BuildSubFieldReference(nullableAndSrc, nullableHasValField, 0) is { } nullableHasValRef)
            {
                instruction.OpCode = OpCode.Move;
                instruction.SetOperands(nullableAndDest, nullableHasValRef);
                if (nullableAndDest.Type == null)
                    nullableAndDest.Type = method.AppContext.SystemTypes.SystemBooleanType;
                continue;
            }

            if (instruction.OpCode is OpCode.ShiftRightUnsigned or OpCode.ShiftRight
                && instruction.Operands is [LocalVariable shiftDest, var shiftSrc, Immediate { Value: 32 }]
                && TryGetSourceType(shiftSrc) is { } shiftSrcType
                && TryGetTwoScalar32Fields(shiftSrcType, out _, out var secondField)
                && BuildSubFieldReference(shiftSrc, secondField, 4) is { } secondRef)
            {
                instruction.OpCode = OpCode.Move;
                instruction.SetOperands(shiftDest, secondRef);
                if (shiftDest.Type == null)
                    shiftDest.Type = secondField.FieldType;
                continue;
            }

            if (instruction.OpCode == OpCode.And
                && instruction.Operands is [LocalVariable andDest, var andSrc, Immediate { UnsignedValue: 0xFFFFFFFFUL }]
                && TryGetSourceType(andSrc) is { } andSrcType
                && TryGetLeadingScalar32Field(andSrcType, out var firstMaskField)
                && BuildSubFieldReference(andSrc, firstMaskField, 0) is { } firstMaskRef)
            {
                instruction.OpCode = OpCode.Move;
                instruction.SetOperands(andDest, firstMaskRef);
                if (andDest.Type == null)
                    andDest.Type = firstMaskField.FieldType;
                continue;
            }

            if (instruction.OpCode is OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide or OpCode.Modulo
                or OpCode.Negate or >= OpCode.CheckEqual and <= OpCode.CheckLessOrEqual)
            {
                UnwrapScalarArithmeticOperands(instruction, method);
            }
        }
    }

    private static readonly HashSet<(string Type, string Field)> KnownMappedPrivateLeadingFields =
    [
        ("UnityEngine.AI.NavMeshHit", "m_Position"),
        ("UnityEngine.Ray", "m_Origin"),
        ("UnityEngine.Bounds", "m_Center"),
        ("UnityEngine.RaycastHit", "m_Point"),
        ("UnityEngine.RaycastHit2D", "m_Centroid"),
        ("UnityEngine.ContactPoint", "m_Point"),
        ("UnityEngine.Rect", "m_XMin"),
        ("UnityEngine.Plane", "m_Normal"),
        ("UnityEngine.JointAngleLimits2D", "m_LowerAngle"),
        ("UnityEngine.Keyframe", "m_Time"),
        ("UnityEngine.Touch", "m_FingerId"),
        ("UnityEngine.SceneManagement.Scene", "m_Handle"),
        ("UnityEngine.LayerMask", "m_Mask"),
        ("Unity.Profiling.ProfilerMarker", "m_Ptr"),
        ("System.TimeSpan", "_ticks"),
        ("UnityEngine.EventSystems.RaycastResult", "m_GameObject"),
        ("System.Collections.Generic.KeyValuePair`2", "key"),
        ("System.RuntimeTypeHandle", "value"),
        ("System.Nullable`1", "hasValue"),
        ("System.Nullable`1", "has_value"),
        ("System.ArraySegment`1", "_array"),
    ];

    /// <summary>
    /// 在 Pack 的标量分量槽（如 Vector3 的 x/y/z）上，若传入的是非标量结构体（例如 NavMeshHit / Ray / Bounds / JointAngleLimits2D），
    /// 且其偏移 0 的首字段路径精确匹配期望标量类型（System.Single / System.Double），原地解包到该首字段，
    /// 随后紧接的 TryFoldPack 会将整组分量直接折叠回 <c>navMeshHit.position</c> / <c>ray.origin</c> / <c>jointAngleLimits2D</c>。
    /// </summary>
    private static void UnwrapPackLeadingStructOperands(Instruction pack)
    {
        if (pack.Operands.Count < 3 || pack.Operands[0] is not LocalVariable { Type: { } destType })
            return;

        var expectedPaths = Arm64CallingConventionResolver.GetHfaFieldPaths(destType);
        if (expectedPaths == null || expectedPaths.Length != pack.Operands.Count - 1)
            return;

        for (var i = 0; i < expectedPaths.Length; i++)
        {
            var expectedElemType = expectedPaths[i][^1].FieldType;
            var op = pack.Operands[i + 1];
            if (TryGetSourceType(op) is not { IsValueType: true, IsEnumType: false } srcType)
                continue;
            if (srcType.FullName == expectedElemType.FullName)
                continue;

            var resolved = MetadataResolver.ResolveFieldPathMatchingType(srcType, 0, isUnboxedValueType: true, expectedElemType);
            if (resolved == null)
                continue;

            var fullPath = new FieldAnalysisContext[1 + resolved.Value.Path.Length];
            fullPath[0] = resolved.Value.Outer;
            if (resolved.Value.Path.Length > 0)
                Array.Copy(resolved.Value.Path, 0, fullPath, 1, resolved.Value.Path.Length);

            if (BuildFieldPathReference(op, fullPath, 0) is { } unwrapped)
                pack.SetOperand(i + 1, unwrapped);
        }
    }

    /// <summary>
    /// 对称恢复单字段结构体包装（例如 ARM64 在传参前读出 <c>scene.m_Handle</c> 传给期望 <c>UnityEngine.SceneManagement.Scene</c>
    /// 的 <c>GetPhysicsScene(Scene)</c> / <c>MoveGameObjectToScene(GameObject, Scene)</c>）：
    /// 当实参是某单字段值类型结构体唯一的实例字段读取，而目标形参/返回恰期望该结构体自身时，还原回结构体局部。
    /// </summary>
    private static LocalVariable? TryRewrapSingleFieldStructForExpectedType(
        IOperand op,
        TypeAnalysisContext expectedType,
        Dictionary<LocalVariable, Instruction?> defs)
    {
        if (!expectedType.IsValueType || expectedType.IsEnumType)
            return null;

        FieldReference? fr = op as FieldReference;
        if (fr == null
            && op is LocalVariable lv
            && defs.TryGetValue(lv, out var def)
            && def is { OpCode: OpCode.Move, Operands: [_, FieldReference moveFr] })
        {
            fr = moveFr;
        }

        if (fr == null || fr.Field.IsStatic || fr.InnerPath.Length > 0)
            return null;

        if (fr.Local.Type is not { IsValueType: true, IsEnumType: false } ownerVt
            || ownerVt.FullName != expectedType.FullName)
            return null;

        var ownerDef = ownerVt is GenericInstanceTypeAnalysisContext git ? git.GenericType : ownerVt;
        FieldAnalysisContext? soleInstanceField = null;
        foreach (var f in ownerDef.Fields)
        {
            if (f.IsStatic || (f.Attributes & FieldAttributes.Literal) != 0)
                continue;
            if (soleInstanceField != null)
                return null;
            soleInstanceField = f;
        }

        if (soleInstanceField == null || soleInstanceField.Name != fr.Field.Name)
            return null;

        return fr.Local;
    }

    private static FieldReference? TryUnwrapLeadingFieldForExpectedType(
        IOperand op,
        TypeAnalysisContext expectedType,
        TypeAnalysisContext? callerDeclaringType)
    {
        if (op is not (LocalVariable or FieldReference))
            return null;

        if (expectedType.FullName is "System.Object" or "System.ValueType" or "System.Enum" or "System.Void"
            || expectedType.IsInterface)
            return null;

        if (TryGetSourceType(op) is not { IsValueType: true, IsEnumType: false } srcType)
            return null;

        if (srcType.FullName == expectedType.FullName)
            return null;

        var resolved = MetadataResolver.ResolveFieldPathMatchingType(srcType, 0, isUnboxedValueType: true, expectedType);
        if (resolved == null)
            return null;

        var fullPath = new FieldAnalysisContext[1 + resolved.Value.Path.Length];
        fullPath[0] = resolved.Value.Outer;
        if (resolved.Value.Path.Length > 0)
            Array.Copy(resolved.Value.Path, 0, fullPath, 1, resolved.Value.Path.Length);

        if (!IsFieldPathAccessibleOrMapped(fullPath, callerDeclaringType))
            return null;

        return BuildFieldPathReference(op, fullPath, 0);
    }

    private static bool IsFieldPathAccessibleOrMapped(FieldAnalysisContext[] path, TypeAnalysisContext? callerDeclaringType)
    {
        foreach (var field in path)
        {
            if (field.Attributes.HasFlag(FieldAttributes.Public))
                continue;

            var decl = field.DeclaringType;
            if (decl != null && callerDeclaringType != null)
            {
                if (decl.FullName == callerDeclaringType.FullName)
                    continue;

                var declAsm = (decl is GenericInstanceTypeAnalysisContext dgi ? dgi.GenericType : decl).DeclaringAssembly;
                var callerAsm = (callerDeclaringType is GenericInstanceTypeAnalysisContext cgi ? cgi.GenericType : callerDeclaringType).DeclaringAssembly;
                if (ReferenceEquals(declAsm, callerAsm))
                {
                    var access = field.Attributes & FieldAttributes.FieldAccessMask;
                    if (access is FieldAttributes.Assembly or FieldAttributes.FamORAssem)
                        continue;

                    // 同程序集结构体私有首字段若已有同名/同类型公开属性封装（如 Newtonsoft.Json StringReference._chars -> Chars），
                    // NetSpyAdapter 的 BackingFieldToPropertyTransform 会自动将其改写为公开属性调用。
                    var declDef = decl is GenericInstanceTypeAnalysisContext dg ? dg.GenericType : decl;
                    if (declDef.Properties.Any(p => p.Getter is { IsStatic: false } g
                            && (g.Attributes & MethodAttributes.MemberAccessMask) is MethodAttributes.Public or MethodAttributes.Assembly or MethodAttributes.FamORAssem
                            && p.PropertyType.FullName == field.FieldType.FullName))
                        continue;
                }
            }

            var declName = decl is GenericInstanceTypeAnalysisContext git ? git.GenericType.FullName : decl?.FullName;
            if (declName != null && KnownMappedPrivateLeadingFields.Contains((declName, field.Name)))
                continue;

            return false;
        }
        return true;
    }

    /// <summary>
    /// 解包 AAPCS64 栈溢出 32-bit HFA 参数的 64-bit 打包槽（例如 Clang 用 <c>STP X28, X27, [SP]</c> 或
    /// <c>STR X8, [SP]; STR X9, [SP+8]</c> 传递 <c>UnityEngine.Color</c> / <c>Vector3</c> / <c>Vector2</c>）：
    /// 将 1 个 64-bit 槽展开为 2 个 float（或 2 个 64-bit 槽展开为 3/4 个 float），直接还原标准多分量 <c>Pack</c>。
    /// </summary>
    private static void TryUnpackPacked64BitHfaPack(Instruction pack, Dictionary<LocalVariable, Instruction?> defs)
    {
        if (pack.Operands.Count < 2 || pack.Operands[0] is not LocalVariable { Type: { } destType } dest)
            return;

        var expectedPaths = Arm64CallingConventionResolver.GetHfaFieldPaths(destType);
        if (expectedPaths == null || expectedPaths.Length is < 2 or > 4)
            return;

        if (expectedPaths[0][^1].FieldType.FullName != "System.Single")
            return;

        var slotCount = pack.Operands.Count - 1;
        var expectedSlotCount = (expectedPaths.Length + 1) / 2;
        if (slotCount >= expectedPaths.Length || slotCount != expectedSlotCount)
            return;

        // 特例：2-float HFA 若源操作数本身已是同类型结构体，直接折叠为 Move
        if (slotCount == 1 && expectedPaths.Length == 2
            && TryGetSourceType(pack.Operands[1]) is { } directSrcType
            && directSrcType.FullName == destType.FullName)
        {
            pack.OpCode = OpCode.Move;
            pack.SetOperands(dest, pack.Operands[1]);
            return;
        }

        var unpacked = new List<IOperand>(1 + expectedPaths.Length) { dest };
        for (var s = 0; s < slotCount; s++)
        {
            var needSecond = unpacked.Count - 1 + 1 < expectedPaths.Length;
            if (!TryExtractPacked64FloatPair(pack.Operands[1 + s], defs, needSecond, out var f0, out var f1))
                return;

            unpacked.Add(f0);
            if (needSecond)
                unpacked.Add(f1!);
        }

        if (unpacked.Count == 1 + expectedPaths.Length)
            pack.SetOperands(unpacked);
    }

    private static bool TryExtractPacked64FloatPair(
        IOperand op,
        Dictionary<LocalVariable, Instruction?> defs,
        bool needSecond,
        out IOperand first,
        out IOperand? second)
    {
        first = null!;
        second = null;

        // 沿单定义 Move 链追溯原始来源
        var cur = op;
        for (var depth = 0; depth < 6; depth++)
        {
            if (cur is Immediate imm)
            {
                var u = imm.UnsignedValue;
                first = new FloatLiteral(Int32BitsToSingle(unchecked((int)(u & 0xFFFFFFFFUL))));
                if (needSecond)
                    second = new FloatLiteral(Int32BitsToSingle(unchecked((int)(u >> 32))));
                return true;
            }

            if (!needSecond && cur is FloatLiteral)
            {
                first = cur;
                return true;
            }

            if (!needSecond && TryGetSourceType(cur)?.FullName == "System.Single")
            {
                first = cur;
                return true;
            }

            if (TryGetSourceType(cur) is { IsValueType: true, IsEnumType: false } structType
                && Arm64CallingConventionResolver.GetHfaFieldPaths(structType) is { Length: 2 } pairPaths
                && pairPaths[0][^1].FieldType.FullName == "System.Single"
                && BuildFieldPathReference(cur, pairPaths[0], 0) is { } p0)
            {
                first = p0;
                if (needSecond)
                {
                    second = BuildFieldPathReference(cur, pairPaths[1], 4);
                    if (second == null)
                        return false;
                }
                return true;
            }

            if (cur is LocalVariable lv && defs.TryGetValue(lv, out var def) && def != null)
            {
                if (def.OpCode == OpCode.Move && def.Operands.Count >= 2)
                {
                    cur = def.Operands[1];
                    continue;
                }

                // 识别位拼接形式：`Or(ShiftLeft(hi, 32), lo)` 或 `Or(lo, ShiftLeft(hi, 32))`
                if (def.OpCode == OpCode.Or && def.Operands.Count >= 3
                    && TryMatchPackedLoHiOr(def.Operands[1], def.Operands[2], defs, out var loOp, out var hiOp))
                {
                    first = ConvertPacked32ToFloatOperand(loOp, defs);
                    if (needSecond)
                        second = ConvertPacked32ToFloatOperand(hiOp, defs);
                    return true;
                }
            }

            break;
        }

        return false;
    }

    private static bool TryMatchPackedLoHiOr(
        IOperand a,
        IOperand b,
        Dictionary<LocalVariable, Instruction?> defs,
        out IOperand lo,
        out IOperand hi)
    {
        if (TryExtractShiftLeft32(a, defs, out hi))
        {
            lo = StripMask32(b, defs);
            return true;
        }
        if (TryExtractShiftLeft32(b, defs, out hi))
        {
            lo = StripMask32(a, defs);
            return true;
        }
        lo = null!;
        hi = null!;
        return false;
    }

    private static bool TryExtractShiftLeft32(IOperand op, Dictionary<LocalVariable, Instruction?> defs, out IOperand shifted)
    {
        if (op is LocalVariable lv && defs.TryGetValue(lv, out var def)
            && def is { OpCode: OpCode.ShiftLeft, Operands: [_, var src, Immediate { Value: 32 }] })
        {
            shifted = src;
            return true;
        }
        shifted = null!;
        return false;
    }

    private static IOperand StripMask32(IOperand op, Dictionary<LocalVariable, Instruction?> defs)
    {
        if (op is LocalVariable lv && defs.TryGetValue(lv, out var def)
            && def is { OpCode: OpCode.And, Operands: [_, var src, Immediate { UnsignedValue: 0xFFFFFFFFUL }] })
            return src;
        return op;
    }

    private static IOperand ConvertPacked32ToFloatOperand(IOperand op, Dictionary<LocalVariable, Instruction?> defs)
    {
        var cur = op;
        for (var d = 0; d < 4; d++)
        {
            if (cur is Immediate imm)
                return new FloatLiteral(Int32BitsToSingle(unchecked((int)(imm.UnsignedValue & 0xFFFFFFFFUL))));
            if (cur is LocalVariable lv && defs.TryGetValue(lv, out var def) && def is { OpCode: OpCode.Move, Operands: [_, var s] })
            {
                cur = s;
                continue;
            }
            break;
        }
        return op;
    }

    private static float Int32BitsToSingle(int bits)
    {
#if NETSTANDARD2_0
        return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
#else
        return BitConverter.Int32BitsToSingle(bits);
#endif
    }

    private static void TryFoldPack(Instruction pack, Dictionary<LocalVariable, Instruction?> defs)
    {
        if (pack.Operands.Count < 3 || pack.Operands[0] is not LocalVariable { Type: { } destType } dest)
            return;

        var expectedPaths = Arm64CallingConventionResolver.GetHfaFieldPaths(destType);
        if (expectedPaths == null || expectedPaths.Length != pack.Operands.Count - 1)
            return;

        // 检查所有分量是否恰好来自同一个同类型结构体（LocalVariable）的按序字段，或同一个结构体 FieldReference
        LocalVariable? commonLocal = null;
        FieldAnalysisContext? commonOuterField = null;
        FieldAnalysisContext[]? commonPrefix = null;

        for (var i = 0; i < expectedPaths.Length; i++)
        {
            // 特例：第 0 分量偏移为 0，在字段解析阶段可能尚未拆出 `.x`（直接保留为外层结构体自身，如 `this.m_EndOffset` 或局部结构体 `v`）
            if (i == 0 && TryMatchWholeStructAsFirstComponent(pack.Operands[1], defs, destType, out var wholeLocal, out var wholeOuter, out var wholePrefix))
            {
                commonLocal = wholeLocal;
                commonOuterField = wholeOuter;
                commonPrefix = wholePrefix;
                continue;
            }

            if (!TryExtractFieldSource(pack.Operands[i + 1], defs, out var srcFieldRef))
                return;

            var targetPath = expectedPaths[i];
            if (MatchesDirectStructLocal(srcFieldRef, destType, targetPath))
            {
                if (commonOuterField != null)
                    return;
                if (commonLocal == null)
                    commonLocal = srcFieldRef.Local;
                else if (!ReferenceEquals(commonLocal, srcFieldRef.Local))
                    return;
            }
            else if (MatchesNestedStructField(srcFieldRef, destType, targetPath, out var outer, out var prefix))
            {
                if (commonLocal != null && !ReferenceEquals(commonLocal, srcFieldRef.Local))
                    return;
                if (commonOuterField == null)
                {
                    commonLocal = srcFieldRef.Local;
                    commonOuterField = outer;
                    commonPrefix = prefix;
                }
                else if (!ReferenceEquals(commonLocal, srcFieldRef.Local)
                         || !FieldEquals(commonOuterField, outer)
                         || !PathEquals(commonPrefix!, prefix))
                {
                    return;
                }
            }
            else
            {
                return;
            }
        }

        if (commonLocal == null)
            return;

        if (commonOuterField == null)
        {
            // 全部分量来自同一局部结构体 `commonLocal` 的按序字段 -> 直接折叠为 `Move dst, commonLocal`
            pack.OpCode = OpCode.Move;
            pack.SetOperands(dest, commonLocal);
        }
        else
        {
            // 全部分量来自同一结构体字段 `commonLocal.outer[.prefix]` -> 直接折叠为 `Move dst, commonLocal.outer[.prefix]`
            var wholeFieldRef = new FieldReference(commonOuterField, commonLocal, commonOuterField.Offset, commonPrefix);
            pack.OpCode = OpCode.Move;
            pack.SetOperands(dest, wholeFieldRef);
        }
    }

    private static bool TryMatchWholeStructAsFirstComponent(
        IOperand op,
        Dictionary<LocalVariable, Instruction?> defs,
        TypeAnalysisContext destType,
        out LocalVariable local,
        out FieldAnalysisContext? outerField,
        out FieldAnalysisContext[]? prefix)
    {
        local = null!;
        outerField = null;
        prefix = null;

        for (var depth = 0; depth < 6; depth++)
        {
            if (op is FieldReference fr)
            {
                if (fr.ResultType.FullName == destType.FullName)
                {
                    local = fr.Local;
                    outerField = fr.Field;
                    prefix = fr.InnerPath;
                    return true;
                }
                return false;
            }

            if (op is LocalVariable lv)
            {
                if (defs.TryGetValue(lv, out var def) && def is { OpCode: OpCode.Move, Operands: [_, var src] })
                {
                    op = src;
                    continue;
                }

                if (lv.Type?.FullName == destType.FullName)
                {
                    local = lv;
                    return true;
                }
            }

            break;
        }

        return false;
    }

    private static bool TryExtractFieldSource(IOperand op, Dictionary<LocalVariable, Instruction?> defs, out FieldReference fieldRef)
    {
        for (var depth = 0; depth < 6; depth++)
        {
            if (op is FieldReference fr)
            {
                fieldRef = fr;
                return true;
            }

            if (op is LocalVariable lv && defs.TryGetValue(lv, out var def) && def is { OpCode: OpCode.Move, Operands: [_, var src] })
            {
                op = src;
                continue;
            }

            break;
        }

        fieldRef = null!;
        return false;
    }

    private static bool MatchesDirectStructLocal(FieldReference fr, TypeAnalysisContext destType, FieldAnalysisContext[] expectedPath)
    {
        if (fr.Field.IsStatic || fr.Local.Type?.FullName != destType.FullName)
            return false;

        if (expectedPath.Length != 1 + fr.InnerPath.Length)
            return false;

        if (!FieldEquals(fr.Field, expectedPath[0]))
            return false;

        for (var i = 0; i < fr.InnerPath.Length; i++)
        {
            if (!FieldEquals(fr.InnerPath[i], expectedPath[i + 1]))
                return false;
        }

        return true;
    }

    private static bool MatchesNestedStructField(
        FieldReference fr,
        TypeAnalysisContext destType,
        FieldAnalysisContext[] expectedPath,
        out FieldAnalysisContext outerField,
        out FieldAnalysisContext[] prefix)
    {
        outerField = null!;
        prefix = [];

        if (fr.InnerPath.Length < expectedPath.Length)
            return false;

        var prefixLen = fr.InnerPath.Length - expectedPath.Length;
        // 验证尾部路径与 expectedPath 完全一致
        for (var i = 0; i < expectedPath.Length; i++)
        {
            if (!FieldEquals(fr.InnerPath[prefixLen + i], expectedPath[i]))
                return false;
        }

        // 验证前缀所在字段类型与 destType 一致
        var containerType = prefixLen == 0 ? fr.Field.FieldType : fr.InnerPath[prefixLen - 1].FieldType;
        if (containerType.FullName != destType.FullName)
            return false;

        outerField = fr.Field;
        prefix = prefixLen == 0 ? [] : fr.InnerPath.Take(prefixLen).ToArray();
        return true;
    }

    private static void UnwrapScalarArithmeticOperands(Instruction instruction, MethodAnalysisContext method)
    {
        var startIdx = 1;
        var isComparison = instruction.OpCode is >= OpCode.CheckEqual and <= OpCode.CheckLessOrEqual;
        var destType = instruction.Operands.Count > 0 ? TryGetSourceType(instruction.Operands[0]) : null;
        var destIsScalarFloat = destType?.FullName is "System.Single" or "System.Double";
        var isFloatScalar = instruction.NativeFloatBits is 32 or 64 || destIsScalarFloat;

        for (var i = startIdx; i < instruction.Operands.Count; i++)
        {
            var op = instruction.Operands[i];
            var opType = TryGetSourceType(op);
            if (opType == null || !opType.IsValueType || opType.IsEnumType)
                continue;

            var otherIndex = instruction.Operands.Count >= 3 ? (i == 1 ? 2 : 1) : -1;
            var otherOp = otherIndex >= 0 ? instruction.Operands[otherIndex] : null;
            var otherType = otherOp != null ? TryGetSourceType(otherOp) : null;
            var otherIsScalarFloat = otherOp is FloatLiteral or DoubleLiteral
                || otherType?.FullName is "System.Single" or "System.Double";

            // 场景 A：硬件明确为标量浮点运算（NativeFloatBits > 0）、或目标已定型为 float/double、
            // 或与标量浮点参与了不支持结构体-标量重载的运算（如 Vector3 +/- float、Quaternion * float、Bounds +/- float、关系比较）时，
            // 若操作数仍是未拆包的 HFA 或首字段为浮点的嵌套结构体（如 Bounds.m_Center.x / Ray.m_Origin.x），取其首标量分量。
            var mustUnwrapHfa = isFloatScalar
                || (otherIsScalarFloat && (
                    instruction.OpCode is OpCode.Add or OpCode.Subtract or OpCode.Modulo
                    || isComparison
                    || (instruction.OpCode is OpCode.Multiply or OpCode.Divide && opType.FullName is "UnityEngine.Quaternion" or "UnityEngine.Plane" or "UnityEngine.Rect" or "UnityEngine.Bounds")));

            if (mustUnwrapHfa)
            {
                var hfaPaths = Arm64CallingConventionResolver.GetHfaFieldPaths(opType);
                if (hfaPaths is { Length: >= 2 } && BuildFieldPathReference(op, hfaPaths[0], 0) is { } leadHfa)
                {
                    instruction.SetOperand(i, leadHfa);
                    continue;
                }

                // 兼容超过 4 float 的嵌套值类型（如 Bounds -> m_Center.x、Ray -> m_Origin.x）
                var expectedFloatType = instruction.NativeFloatBits == 64 || destType?.FullName == "System.Double" || otherType?.FullName == "System.Double"
                    ? method.AppContext.SystemTypes.SystemDoubleType
                    : method.AppContext.SystemTypes.SystemSingleType;
                if (TryUnwrapLeadingFieldForExpectedType(op, expectedFloatType, method.DeclaringType) is { } leadNestedFloat)
                {
                    instruction.SetOperand(i, leadNestedFloat);
                    continue;
                }
            }

            // 场景 B：8 字节双 32-bit 标量结构体（如 RefreshRate { uint numerator; uint denominator; } / Vector2Int / Vector2）
            // 直接参与标量算术或与标量比较（且不触发重载运算符的合法结构体-结构体比较/加减，例如 == / != 两个相同结构体保留）
            if (TryGetTwoScalar32Fields(opType, out var f0, out _))
            {
                var otherIsSameStruct = otherType != null && otherType.FullName == opType.FullName;

                // 两个同类 Vector2 做 ==/!=/+/- 在 C# 可能是合法运算符重载，不要误拆；但 RefreshRate 或跨标量（float/int/double/uint）算术一定是解包首字段！
                var isArithmeticIncompatibleWithTwoFieldStruct =
                    instruction.OpCode is OpCode.Divide or OpCode.Modulo or OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.ShiftRightUnsigned
                    || (!otherIsSameStruct && (otherIndex < 0 || IsScalarOrUnknown(instruction.Operands[otherIndex], otherType)))
                    || (isComparison && instruction.OpCode is not (OpCode.CheckEqual or OpCode.CheckNotEqual));

                if (isArithmeticIncompatibleWithTwoFieldStruct && BuildSubFieldReference(op, f0, 0) is { } leadRef)
                {
                    instruction.SetOperand(i, leadRef);
                    continue;
                }
            }

            // 场景 C：单标量/句柄字段包装结构体（如 ProfilerMarker { IntPtr m_Ptr; }、Scene { int m_Handle; }、LayerMask { int m_Mask; }、TimeSpan { long _ticks; }）
            // 与常量/原生标量比较或运算（例如内联 ProfilerMarker.Begin() 的 `marker != 0` -> `marker.Handle != IntPtr.Zero`）
            var otherIsSameType = otherType != null && otherType.FullName == opType.FullName;
            if (!otherIsSameType
                && (otherIndex < 0 || IsScalarOrUnknown(instruction.Operands[otherIndex], otherType) || otherType?.FullName is "System.IntPtr" or "System.UIntPtr")
                && TryGetSolePrimitiveOrIntPtrField(opType, method.DeclaringType, out var soleField)
                && BuildSubFieldReference(op, soleField, 0) is { } soleRef)
            {
                instruction.SetOperand(i, soleRef);
                continue;
            }

            // 场景 D1：System.Nullable<T> 与 0/1 比较（如 `pendingSnapshot != 0` -> `pendingSnapshot.HasValue`）
            if (opType.FullName.StartsWith("System.Nullable`1", StringComparison.Ordinal)
                && instruction.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual
                && otherOp is Immediate { UnsignedValue: 0 or 1 }
                && TryGetNullableHasValueField(opType, out var nullableCmpField)
                && BuildSubFieldReference(op, nullableCmpField, 0) is { } nullableCmpRef)
            {
                instruction.SetOperand(i, nullableCmpRef);
                continue;
            }

            // 场景 D2：无自定义 ==/!= 运算符重载的结构体与整型立即数比较，且偏移 0 首字段为可访问的 bool/enum/int32（如 JsonPosition.Type != 0、VectorOptions.axisConstraint == 0）
            if (instruction.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual
                && otherOp is Immediate
                && !HasOperatorMethod(opType, instruction.OpCode == OpCode.CheckEqual ? "op_Equality" : "op_Inequality")
                && TryGetLeadingScalarOrEnumFieldAtOffset0(opType, method.DeclaringType, out var leadCmpField)
                && BuildSubFieldReference(op, leadCmpField, 0) is { } leadCmpRef)
            {
                instruction.SetOperand(i, leadCmpRef);
                continue;
            }

            // 场景 E：16 字节双 64-bit 标量结构体（如 ClipperLib.IntPoint { long X; long Y; }）在 ARM64 以 X0/X1 传参时，
            // 参与结构体未重载的标量算术/有序比较（- / + / < / <= / > / >=），解包至首 64-bit 字段（X）。
            if (TryGetTwoScalar64Fields(opType, out var f64_0, out _)
                && !HasOperatorForOpCode(opType, instruction.OpCode)
                && (instruction.OpCode is OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide or OpCode.Modulo
                    or OpCode.CheckGreater or OpCode.CheckGreaterOrEqual or OpCode.CheckLess or OpCode.CheckLessOrEqual)
                && IsFieldPathAccessibleOrMapped([f64_0], method.DeclaringType)
                && BuildSubFieldReference(op, f64_0, 0) is { } lead64Ref)
            {
                instruction.SetOperand(i, lead64Ref);
            }
        }
    }

    private static bool TryGetNullableHasValueField(TypeAnalysisContext nullableType, out FieldAnalysisContext field)
    {
        field = null!;
        var ownerDef = nullableType is GenericInstanceTypeAnalysisContext git ? git.GenericType : nullableType;
        var found = ownerDef.Fields.FirstOrDefault(f => !f.IsStatic && f.Name is "hasValue" or "has_value");
        if (found == null)
            return false;
        field = nullableType is GenericInstanceTypeAnalysisContext instance
            ? new ConcreteGenericFieldAnalysisContext(found, instance)
            : found;
        return true;
    }

    private static bool TryGetLeadingScalarOrEnumFieldAtOffset0(
        TypeAnalysisContext type,
        TypeAnalysisContext? callerDeclaringType,
        out FieldAnalysisContext firstField)
    {
        firstField = null!;
        if (!type.IsValueType || type.IsEnumType)
            return false;
        if ((type.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout)
            return false;

        var ownerDef = type is GenericInstanceTypeAnalysisContext git ? git.GenericType : type;
        FieldAnalysisContext? earliest = null;
        foreach (var f in ownerDef.Fields)
        {
            if (f.IsStatic || (f.Attributes & FieldAttributes.Literal) != 0)
                continue;
            if (earliest == null || f.Offset < earliest.Offset)
                earliest = f;
        }
        if (earliest == null)
            return false;

        var resolved = type is GenericInstanceTypeAnalysisContext instance
            ? new ConcreteGenericFieldAnalysisContext(earliest, instance)
            : earliest;

        var ft = resolved.FieldType;
        if (!ft.IsEnumType && ft.FullName is not ("System.Boolean" or "System.Byte" or "System.SByte"
                or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32"))
            return false;

        if (!IsFieldPathAccessibleOrMapped([resolved], callerDeclaringType))
            return false;

        firstField = resolved;
        return true;
    }

    private static bool TryGetTwoScalar64Fields(TypeAnalysisContext type, out FieldAnalysisContext f0, out FieldAnalysisContext f1)
    {
        f0 = null!;
        f1 = null!;
        if (!type.IsValueType || type.IsEnumType)
            return false;
        if ((type.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout)
            return false;

        FieldAnalysisContext? a = null;
        FieldAnalysisContext? b = null;
        foreach (var field in type.Fields)
        {
            if (field.IsStatic || (field.Attributes & FieldAttributes.Literal) != 0)
                continue;
            if (a == null) a = field;
            else if (b == null) b = field;
            else return false;
        }
        if (a == null || b == null)
            return false;
        if (a.FieldType.FullName is not ("System.Int64" or "System.UInt64" or "System.Double")
            || b.FieldType.FullName is not ("System.Int64" or "System.UInt64" or "System.Double"))
            return false;
        if (a.Offset > b.Offset)
            (a, b) = (b, a);
        if (b.Offset - a.Offset != 8)
            return false;
        f0 = a;
        f1 = b;
        return true;
    }

    private static bool HasOperatorMethod(TypeAnalysisContext type, string opName)
    {
        var def = type is GenericInstanceTypeAnalysisContext git ? git.GenericType : type;
        return def.Methods.Any(m => m.IsStatic && m.Name == opName);
    }

    private static bool HasOperatorForOpCode(TypeAnalysisContext type, OpCode opCode)
    {
        var name = opCode switch
        {
            OpCode.Add => "op_Addition",
            OpCode.Subtract => "op_Subtraction",
            OpCode.Multiply => "op_Multiply",
            OpCode.Divide => "op_Division",
            OpCode.Modulo => "op_Modulus",
            OpCode.CheckEqual => "op_Equality",
            OpCode.CheckNotEqual => "op_Inequality",
            OpCode.CheckGreater => "op_GreaterThan",
            OpCode.CheckGreaterOrEqual => "op_GreaterThanOrEqual",
            OpCode.CheckLess => "op_LessThan",
            OpCode.CheckLessOrEqual => "op_LessThanOrEqual",
            _ => null,
        };
        return name != null && HasOperatorMethod(type, name);
    }

    private static bool TryGetSolePrimitiveOrIntPtrField(
        TypeAnalysisContext type,
        TypeAnalysisContext? callerDeclaringType,
        out FieldAnalysisContext soleField)
    {
        soleField = null!;
        if (!type.IsValueType || type.IsEnumType)
            return false;

        var ownerDef = type is GenericInstanceTypeAnalysisContext git ? git.GenericType : type;
        FieldAnalysisContext? candidate = null;
        foreach (var field in ownerDef.Fields)
        {
            if (field.IsStatic || (field.Attributes & FieldAttributes.Literal) != 0)
                continue;
            if (candidate != null)
                return false;
            candidate = field;
        }

        if (candidate == null)
            return false;

        var fn = candidate.FieldType.FullName;
        if (fn is not ("System.IntPtr" or "System.UIntPtr" or "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double"))
            return false;

        if (!IsFieldPathAccessibleOrMapped([candidate], callerDeclaringType))
            return false;

        soleField = candidate;
        return true;
    }

    internal static bool TryGetLeadingScalar32Field(TypeAnalysisContext type, out FieldAnalysisContext firstField)
    {
        if (TryGetTwoScalar32Fields(type, out firstField, out _))
            return true;

        firstField = null!;
        if (!type.IsValueType || type.IsEnumType)
            return false;
        if ((type.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout)
            return false;

        FieldAnalysisContext? single = null;
        foreach (var field in type.Fields)
        {
            if (field.IsStatic || (field.Attributes & FieldAttributes.Literal) != 0)
                continue;
            if (single != null)
                return false;
            single = field;
        }

        if (single == null || !IsScalar32Field(single))
            return false;

        firstField = single;
        return true;
    }

    private static bool IsScalarOrUnknown(IOperand operand, TypeAnalysisContext? type)
    {
        if (operand is Immediate or FloatLiteral or DoubleLiteral)
            return true;
        if (type == null)
            return true;
        if (type.IsEnumType)
            return true;
        return type.FullName is "System.Boolean" or "System.Byte" or "System.SByte"
            or "System.Int16" or "System.UInt16" or "System.Char"
            or "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64"
            or "System.Single" or "System.Double";
    }

    internal static bool TryGetTwoScalar32Fields(TypeAnalysisContext type, out FieldAnalysisContext f0, out FieldAnalysisContext f1)
    {
        f0 = null!;
        f1 = null!;

        if (!type.IsValueType || type.IsEnumType)
            return false;
        if ((type.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout)
            return false;

        FieldAnalysisContext? a = null;
        FieldAnalysisContext? b = null;
        foreach (var field in type.Fields)
        {
            if (field.IsStatic || (field.Attributes & FieldAttributes.Literal) != 0)
                continue;

            if (a == null)
                a = field;
            else if (b == null)
                b = field;
            else
                return false; // 超过 2 个字段
        }

        if (a == null || b == null)
            return false;

        if (!IsScalar32Field(a) || !IsScalar32Field(b))
            return false;

        if (a.Offset > b.Offset)
            (a, b) = (b, a);

        if (b.Offset - a.Offset != 4)
            return false;

        f0 = a;
        f1 = b;
        return true;
    }

    private static bool IsScalar32Field(FieldAnalysisContext field)
    {
        if (field.FieldType.FullName is "System.Int32" or "System.UInt32" or "System.Single")
            return true;

        if (field.FieldType.IsEnumType)
        {
            foreach (var enumField in field.FieldType.Fields)
            {
                if (!enumField.IsStatic && (enumField.Attributes & FieldAttributes.Literal) == 0)
                    return enumField.FieldType.FullName is "System.Int32" or "System.UInt32";
            }
            return true; // 默认 C# 枚举底层类型为 Int32
        }

        return false;
    }

    private static TypeAnalysisContext? TryGetSourceType(IOperand op) => op switch
    {
        LocalVariable lv => lv.Type,
        FieldReference fr => fr.ResultType,
        _ => null,
    };

    private static FieldReference? BuildSubFieldReference(IOperand op, FieldAnalysisContext subField, int deltaOffset) => op switch
    {
        LocalVariable lv => new FieldReference(subField, lv, subField.Offset),
        FieldReference fr => new FieldReference(fr.Field, fr.Local, fr.Offset + deltaOffset, [.. fr.InnerPath, subField]),
        _ => null,
    };

    private static FieldReference? BuildFieldPathReference(IOperand op, FieldAnalysisContext[] path, int deltaOffset)
    {
        if (path.Length == 0)
            return null;

        return op switch
        {
            LocalVariable lv => new FieldReference(path[0], lv, path[^1].Offset, path.Length > 1 ? path.Skip(1).ToArray() : null),
            FieldReference fr => new FieldReference(fr.Field, fr.Local, fr.Offset + deltaOffset, fr.InnerPath.Concat(path).ToArray()),
            _ => null,
        };
    }

    private static bool FieldEquals(FieldAnalysisContext a, FieldAnalysisContext b) =>
        ReferenceEquals(a, b) || (a.Name == b.Name && a.Offset == b.Offset && a.DeclaringType.FullName == b.DeclaringType.FullName);

    private static bool PathEquals(FieldAnalysisContext[] a, FieldAnalysisContext[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (var i = 0; i < a.Length; i++)
            if (!FieldEquals(a[i], b[i]))
                return false;
        return true;
    }

    /// <summary>
    /// 在 <see cref="ArrayRecovery"/> 之后将同一基本块内对值类型结构体全部分量的连续逐字段拷贝
    /// （如 <c>arr[0].m_LowerAngle = limits.m_LowerAngle; arr[0].m_UpperAngle = limits.m_UpperAngle;</c>、
    /// <c>dst.x = src.x; dst.y = src.y;</c> 或 <c>obj.f.x = src.x; obj.f.y = src.y;</c>）
    /// 折叠回完整的整结构体赋值（<c>arr[0] = limits;</c> / <c>dst = src;</c> / <c>obj.f = src;</c>），
    /// 既还原原始 C# 源码语义，又彻底消除因只写属性（无 getter）导致的私有结构体字段 CS0122 错误。
    /// </summary>
    public static void CollapseWholeStructFieldCopies(MethodAnalysisContext method)
    {
        if (!Enabled || method.ControlFlowGraph == null)
            return;

        var cfg = method.ControlFlowGraph;
        var defs = BuildSingleDefinitions(cfg);

        foreach (var block in cfg.Blocks)
        {
            var insns = block.Instructions;
            for (var i = 0; i < insns.Count; i++)
            {
                if (!TryParseStructFieldCopy(insns[i], defs, out var first))
                    continue;

                var expectedFields = GetCopyableStructFields(first.StructType);
                if (expectedFields == null || expectedFields.Count is < 2 or > 4)
                    continue;

                var matchedIndices = new List<int> { i };
                var matchedFields = new List<FieldAnalysisContext> { first.Field };
                var helperTempLocals = new List<LocalVariable>();
                if (first.HelperPtrLocal != null)
                    helperTempLocals.Add(first.HelperPtrLocal);

                // 在紧随其后的连续小窗口内收集同目标存储、同源结构体的其余字段写入
                var maxLookahead = Math.Min(insns.Count, i + expectedFields.Count * 4 + 2);
                for (var j = i + 1; j < maxLookahead && matchedFields.Count < expectedFields.Count; j++)
                {
                    var cur = insns[j];
                    if (cur.OpCode == OpCode.Nop)
                        continue;

                    if (TryParseStructFieldCopy(cur, defs, out var next))
                    {
                        if (next.StructType.FullName == first.StructType.FullName
                            && ReferenceEquals(next.SourceLocal, first.SourceLocal)
                            && SameTargetLocation(first, next)
                            && !matchedFields.Any(f => FieldEquals(f, next.Field)))
                        {
                            matchedIndices.Add(j);
                            matchedFields.Add(next.Field);
                            if (next.HelperPtrLocal != null)
                                helperTempLocals.Add(next.HelperPtrLocal);
                            continue;
                        }
                        break;
                    }

                    // 容忍仅用于准备下一条数组元素指针的无副作用局部 Move（如 arrRef = this.jwh; arrElemPtr = &arrRef[0];）
                    if (cur.OpCode == OpCode.Move
                        && cur.Operands is [LocalVariable tmpDest, var tmpSrc]
                        && !ReferenceEquals(tmpDest, first.SourceLocal)
                        && (tmpSrc is AddressOf { Target: ArrayAccess } or FieldReference or LocalVariable))
                    {
                        continue;
                    }

                    break;
                }

                if (matchedFields.Count != expectedFields.Count)
                    continue;

                // 验证收集到的字段恰好覆盖结构体的全部实例字段
                var coversAll = expectedFields.All(ef => matchedFields.Any(mf => FieldEquals(ef, mf)));
                if (!coversAll)
                    continue;

                // 将第一条字段写入原地改写为整结构体赋值，并清除其余逐字段写入
                var primary = insns[matchedIndices[0]];
                primary.OpCode = OpCode.Move;
                primary.SetOperands(first.WholeTargetOperand, first.SourceLocal);

                for (var k = 1; k < matchedIndices.Count; k++)
                {
                    var redundant = insns[matchedIndices[k]];
                    redundant.OpCode = OpCode.Nop;
                    redundant.SetOperands();
                }

                // 若 `arrElemPtr = &arr[idx]` 临时指针在块内已不再使用，一并 NOP（避免生成无用的取地址语句）
                foreach (var helperPtr in helperTempLocals)
                {
                    if (defs.TryGetValue(helperPtr, out var helperDef) && helperDef != null
                        && !IsLocalReferencedInCfg(cfg, helperPtr, ignoreDef: helperDef))
                    {
                        helperDef.OpCode = OpCode.Nop;
                        helperDef.SetOperands();
                    }
                }

                i = matchedIndices[^1];
            }
        }
    }

    private readonly record struct StructFieldCopyInfo(
        TypeAnalysisContext StructType,
        FieldAnalysisContext Field,
        LocalVariable SourceLocal,
        IOperand WholeTargetOperand,
        int TargetKind,
        LocalVariable? TargetLocal,
        FieldAnalysisContext? TargetOuterField,
        IOperand? ArraySourceKey,
        IOperand? ArrayIndexKey,
        LocalVariable? HelperPtrLocal);

    private static bool TryParseStructFieldCopy(
        Instruction ins,
        Dictionary<LocalVariable, Instruction?> defs,
        out StructFieldCopyInfo info)
    {
        info = default;
        if (ins.OpCode != OpCode.Move || ins.Operands is not [FieldReference dstFr, FieldReference srcFr])
            return false;
        if (srcFr.Field.IsStatic || dstFr.Field.IsStatic)
            return false;

        // 源必须是直接结构体局部的一级字段 `srcLocal.f`
        if (srcFr.InnerPath.Length != 0 || srcFr.Local.Type is not { IsValueType: true, IsEnumType: false } structType)
            return false;

        // 形态 1：dstFr 为直接结构体局部 `dstLocal.f`
        if (dstFr.InnerPath.Length == 0 && dstFr.Local.Type?.FullName == structType.FullName && FieldEquals(dstFr.Field, srcFr.Field))
        {
            info = new StructFieldCopyInfo(structType, srcFr.Field, srcFr.Local, dstFr.Local, 1, dstFr.Local, null, null, null, null);
            return true;
        }

        // 形态 2：dstFr 为数组元素地址指针 `arrElemPtr.f`（其中 arrElemPtr = &arr[idx]）
        if (dstFr.InnerPath.Length == 0
            && dstFr.Local.Type is ByRefTypeAnalysisContext { ElementType: { } elemType }
            && elemType.FullName == structType.FullName
            && FieldEquals(dstFr.Field, srcFr.Field)
            && defs.TryGetValue(dstFr.Local, out var ptrDef)
            && ptrDef is { OpCode: OpCode.Move, Operands: [_, AddressOf { Target: ArrayAccess arrAccess }] })
        {
            IOperand canonicalArr = arrAccess.Array;
            if (defs.TryGetValue(arrAccess.Array, out var arrDef) && arrDef is { OpCode: OpCode.Move, Operands: [_, var arrSrc] })
                canonicalArr = arrSrc;

            info = new StructFieldCopyInfo(
                structType,
                srcFr.Field,
                srcFr.Local,
                new ArrayAccess(arrAccess.Array, arrAccess.Index),
                2,
                null,
                null,
                canonicalArr,
                arrAccess.Index,
                dstFr.Local);
            return true;
        }

        // 形态 3：dstFr 为对象的嵌套结构体字段 `obj.structField.f`
        if (dstFr.InnerPath.Length == 1
            && dstFr.Field.FieldType.FullName == structType.FullName
            && FieldEquals(dstFr.InnerPath[0], srcFr.Field))
        {
            var wholeField = new FieldReference(dstFr.Field, dstFr.Local, dstFr.Field.Offset);
            info = new StructFieldCopyInfo(structType, srcFr.Field, srcFr.Local, wholeField, 3, dstFr.Local, dstFr.Field, null, null, null);
            return true;
        }

        return false;
    }

    private static bool SameTargetLocation(StructFieldCopyInfo a, StructFieldCopyInfo b)
    {
        if (a.TargetKind != b.TargetKind)
            return false;

        return a.TargetKind switch
        {
            1 => ReferenceEquals(a.TargetLocal, b.TargetLocal),
            2 => OperandsSameStorage(a.ArraySourceKey!, b.ArraySourceKey!) && OperandsSameStorage(a.ArrayIndexKey!, b.ArrayIndexKey!),
            3 => ReferenceEquals(a.TargetLocal, b.TargetLocal) && FieldEquals(a.TargetOuterField!, b.TargetOuterField!),
            _ => false
        };
    }

    private static bool OperandsSameStorage(IOperand a, IOperand b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is Immediate ia && b is Immediate ib)
            return ia.Value == ib.Value;
        if (a is FieldReference fa && b is FieldReference fb)
            return ReferenceEquals(fa.Local, fb.Local) && FieldEquals(fa.Field, fb.Field) && PathEquals(fa.InnerPath, fb.InnerPath);
        return false;
    }

    private static List<FieldAnalysisContext>? GetCopyableStructFields(TypeAnalysisContext structType)
    {
        if (!structType.IsValueType || structType.IsEnumType)
            return null;
        if ((structType.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout)
            return null;

        var fields = new List<FieldAnalysisContext>();
        foreach (var f in structType.Fields)
        {
            if (f.IsStatic || (f.Attributes & FieldAttributes.Literal) != 0)
                continue;
            fields.Add(f);
        }
        return fields;
    }

    private static bool IsLocalReferencedInCfg(Graphs.ISILControlFlowGraph cfg, LocalVariable local, Instruction ignoreDef)
    {
        foreach (var ins in cfg.Instructions)
        {
            if (ReferenceEquals(ins, ignoreDef))
                continue;
            foreach (var op in ins.Operands)
            {
                if (ReferenceEquals(op, local))
                    return true;
                if (op is FieldReference fr && ReferenceEquals(fr.Local, local))
                    return true;
                if (op is MemoryOperand mem && (ReferenceEquals(mem.Base, local) || ReferenceEquals(mem.Index, local)))
                    return true;
                if (op is AddressOf { Target: LocalVariable al } && ReferenceEquals(al, local))
                    return true;
                if (op is AddressOf { Target: FieldReference afr } && ReferenceEquals(afr.Local, local))
                    return true;
            }
        }
        return false;
    }

    private static Dictionary<LocalVariable, Instruction?> BuildSingleDefinitions(Graphs.ISILControlFlowGraph cfg)
    {
        var defs = new Dictionary<LocalVariable, Instruction?>();
        foreach (var instruction in cfg.Instructions)
        {
            if (instruction.Destination is LocalVariable dest)
                defs[dest] = defs.ContainsKey(dest) ? null : instruction;
        }
        return defs;
    }
}
