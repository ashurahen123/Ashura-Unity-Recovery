using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

// Turns the raw Il2CppArray layout (header, then length, then inline elements) back into array ops
public static class ArrayRecovery
{
    private static readonly HashSet<string> ArrayNewFunctions =
    [
        "SzArrayNew",
        "il2cpp_vm_array_new_specific",
        "il2cpp_array_new_specific",
    ];

    // Il2CppArray is {Il2CppObject obj; void* bounds; il2cpp_array_size_t max_length;} then the elements, on all versions(?)
    private static long LengthOffset(int pointerSize) => 3L * pointerSize;
    private static long ElementsOffset(int pointerSize) => 4L * pointerSize;

    // Any array reference carries the length field: a concrete T[], or the abstract System.Array base
    // that a local ends up typed as when the element type could not be pinned down.
    private static bool IsArrayLike(TypeAnalysisContext? type) =>
        type is SzArrayTypeAnalysisContext || type?.FullName is "System.Array";

    public static void Run(MethodAnalysisContext method)
    {
        RecoverAccesses(method);
        RecoverStructElementAddresses(method);
        GroupInitialisers(method.ControlFlowGraph!);
    }

    public static bool RecoverAccesses(MethodAnalysisContext method)
    {
        var pointerSize = method.AppContext.Binary.PointerSizeBytes;
        var cfg = method.ControlFlowGraph!;
        var definitions = SingleDefinitions(cfg);
        var loopInductions = CollectLoopInductions(method, cfg, definitions);
        var usedInductionVars = new HashSet<LocalVariable>();
        var changed = false;
        var adjustedIndexLocals = new Dictionary<(Block Block, LocalVariable BaseIdx, long Delta), LocalVariable>();
        var tempId = 0;

        LocalVariable MaterializeOperandToLocal(Block block, ref int insIndex, IOperand op, TypeAnalysisContext type, string prefix)
        {
            if (op is LocalVariable lv)
                return lv;

            var tmp = new LocalVariable($"{prefix}_{block.ID}_{tempId++}", new Register(null, $"{prefix.ToUpperInvariant()}_{block.ID}_{tempId}"))
            {
                Type = type
            };
            method.Locals.Add(tmp);
            var moveInstr = new Instruction(-1, OpCode.Move, tmp, op);
            block.Instructions.Insert(insIndex, moveInstr);
            insIndex++;
            definitions[tmp] = moveInstr;
            return tmp;
        }

        LocalVariable GetOrInsertAdjustedIndex(Block block, ref int insIndex, LocalVariable idxVar, long delta)
        {
            // Fast path: if idxVar was defined as `Add(raw, -delta)` (e.g. `biased = raw + 4` with delta = -4),
            // we can recover `raw` directly without emitting any extra instruction.
            if (definitions.TryGetValue(idxVar, out var idxDef) && idxDef != null)
            {
                if (idxDef.OpCode == OpCode.Add)
                {
                    if (idxDef.Operands is [_, LocalVariable rawA, Immediate cA] && cA.Value == -delta)
                        return rawA;
                    if (idxDef.Operands is [_, Immediate cB, LocalVariable rawB] && cB.Value == -delta)
                        return rawB;
                }
                else if (idxDef.OpCode == OpCode.Subtract
                         && idxDef.Operands is [_, LocalVariable rawS, Immediate cS] && cS.Value == delta)
                {
                    return rawS;
                }
            }

            var key = (block, idxVar, delta);
            if (adjustedIndexLocals.TryGetValue(key, out var existing))
                return existing;

            var adjusted = new LocalVariable($"arrIdx_{block.ID}_{insIndex}", new Register(null, $"ARRIDX_{block.ID}_{insIndex}"))
            {
                Type = method.AppContext.SystemTypes.SystemInt32Type
            };
            method.Locals.Add(adjusted);

            var opCode = delta < 0 ? OpCode.Subtract : OpCode.Add;
            var imm = new Immediate(Math.Abs(delta));
            var adjInstr = new Instruction(-1, opCode, adjusted, idxVar, imm);
            block.Instructions.Insert(insIndex, adjInstr);
            insIndex++;

            definitions[adjusted] = adjInstr;
            adjustedIndexLocals[key] = adjusted;
            return adjusted;
        }

        foreach (var block in cfg.Blocks)
        {
            // 同一基本块内无副作用区间缓存 `(arrSourceKey, idxKey) -> elemTmp` 与 `arrSourceKey -> arrLocal`，
            // 使连续读取同一结构体数组元素多字段（如 this.stateCol[0].r/g/b/a 或 this.jwh[0].m_LowerAngle/m_UpperAngle）
            // 共享同一个 `arrLocal` 与 `elemTmp = arrLocal[idx]`，随后可被 HfaAndPackedStructRecovery 整体折叠回 `arr[idx]`。
            var readArrRefCache = new Dictionary<string, LocalVariable>(StringComparer.Ordinal);
            var readElemCache = new Dictionary<(LocalVariable Arr, string IdxKey), LocalVariable>();

            LocalVariable ReuseOrMaterializeReadArray(ref int idxRef, IOperand arrOp, TypeAnalysisContext arrType)
            {
                if (arrOp is LocalVariable directArr)
                    return directArr;

                var key = arrOp.ToString() ?? string.Empty;
                if (key.Length > 0 && readArrRefCache.TryGetValue(key, out var cachedArr))
                    return cachedArr;

                var created = MaterializeOperandToLocal(block, ref idxRef, arrOp, arrType, "arrRef");
                if (key.Length > 0)
                    readArrRefCache[key] = created;
                return created;
            }

            static string IndexCacheKey(IOperand idxOp) => idxOp switch
            {
                Immediate imm => "I:" + imm.Value,
                LocalVariable lv => "L:" + lv.Name,
                _ => "O:" + idxOp
            };

            for (var insIdx = 0; insIdx < block.Instructions.Count; insIdx++)
            {
                var instruction = block.Instructions[insIdx];

                if (RecoverAllocation(instruction))
                    changed = true;

                // 遇到调用或内存/字段/数组写操作时清空读缓存，避免跨副作用复用结构体元素副本
                var hasSideEffect = instruction.IsCall || instruction.OpCode is OpCode.IndirectCall or OpCode.IndirectJump or OpCode.Throw
                    || (instruction.OpCode == OpCode.Move && instruction.Operands.Count > 0 && instruction.Operands[0] is not LocalVariable);

                for (var i = 0; i < instruction.Operands.Count; i++)
                {
                    if (instruction.Operands[i] is not MemoryOperand memory
                        || memory.Base is not LocalVariable array)
                        continue;

                    // Array length lives at [array + 3*ptr] and reads the same for every element type, so
                    // recover it for any array-typed base - including the abstract System.Array base class,
                    // which type propagation often leaves on a local whose exact element type it could not
                    // determine. (Element access below still needs the concrete SzArray element type.)
                    if (memory.Index == null && memory.Scale == 0 && memory.Addend == LengthOffset(pointerSize)
                        && IsArrayLike(array.Type))
                    {
                        instruction.SetOperand(i, new ArrayLength(array));
                        changed = true;
                        continue;
                    }

                    if (array.Type is SzArrayTypeAnalysisContext arrayType)
                    {
                        if (ElementIndex(memory, arrayType, pointerSize) is { } index)
                        {
                            instruction.SetOperand(i, new ArrayAccess(array, index));
                            changed = true;
                            continue;
                        }

                        // Strength-reduced / biased loop index on ARM64 Clang (-Os):
                        // e.g. `idx = 4; val = [arr + idx * 8 + 0]` where `0x20 / 8 == 4`,
                        // or unrolled `val = [arr + idx * 8 + 0x28]` (`delta = +1`).
                        if (TryMatchBiasedElementIndex(memory, arrayType, pointerSize, out var biasedIdx, out var idxDelta))
                        {
                            var realIdx = GetOrInsertAdjustedIndex(block, ref insIdx, biasedIdx, idxDelta);
                            instruction.SetOperand(i, new ArrayAccess(array, realIdx));
                            changed = true;
                            continue;
                        }
                    }

                    // For a byte-sized element the index scale is 1, so base and index are interchangeable
                    // in the address, and the disassembler often parks the array in the index slot with the
                    // real index as the base: [realIndex + elementsOffset + array*1]. Recover that shape too.
                    if (memory.Index is LocalVariable { Type: SzArrayTypeAnalysisContext byteArrayType } byteArray
                        && memory.Scale <= 1 && memory.Addend == ElementsOffset(pointerSize)
                        && ElementSize(byteArrayType.ElementType, pointerSize) == 1)
                    {
                        instruction.SetOperand(i, new ArrayAccess(byteArray, array));
                        changed = true;
                        continue;
                    }

                    // ARM64 splits array indexing across two instructions because there is no [base + idx*scale + disp]:
                    //   ptr = arr + (idx << shift); [ptr + 0x20]
                    //   ptr = arr + 0x20;           [ptr + idx * scale]
                    //   ptr = (arr + 0x20) + (idx << shift); [ptr]
                    //   ptr = arr + (biasedIdx << shift); [ptr + 0]   (strength-reduced biased induction variable)
                    // Also supports cross-block loop induction offsets/pointers (e.g. off = 32; off += 8; [arr + off]).
                    if (MatchSplitArrayAccess(memory, pointerSize, definitions, loopInductions, usedInductionVars,
                            out var splitArrayOp, out var splitArrayType, out var splitIdx, out var splitDelta))
                    {
                        var splitArray = MaterializeOperandToLocal(block, ref insIdx, splitArrayOp, splitArrayType, "arrRef");
                        IOperand finalIdx = splitIdx is Immediate
                            ? splitIdx
                            : MaterializeOperandToLocal(block, ref insIdx, splitIdx, method.AppContext.SystemTypes.SystemInt32Type, "arrIdx");
                        if (splitDelta != 0 && finalIdx is LocalVariable idxLv)
                            finalIdx = GetOrInsertAdjustedIndex(block, ref insIdx, idxLv, splitDelta);
                        instruction.SetOperand(i, new ArrayAccess(splitArray, finalIdx));
                        changed = true;
                        continue;
                    }

                    // 值类型结构体数组指针算术恢复（Color[] / Vector3[] / Vector2[] / RaycastHit2D[] / ContactPoint[] 等）：
                    // 支持 ARM64 split-add（含非 2 的幂次步长如 Vector3=12=4+8、ContactPoint=36=4+32）、FieldReference 数组基址、
                    // 跨块循环归纳指针/偏移（含负偏移如 [ptr - 4] / [ptr]）以及元素内子字段读写（arr[i] / arr[i].field / arr[i].field = val）。
                    if (TryMatchStructArrayAccess(memory, pointerSize, definitions, loopInductions, usedInductionVars,
                            out var structArrOp, out var structArrType, out var structIdxOp, out var structIdxDelta, out var fieldOffset))
                    {
                        var elemType = structArrType.ElementType;
                        var isStoreDest = instruction.OpCode == OpCode.Move && i == 0;
                        var expectsWholeElement = fieldOffset == 0 && ExpectsWholeStructElement(instruction, i, elemType);

                        if (expectsWholeElement)
                        {
                            var arrLocal = MaterializeOperandToLocal(block, ref insIdx, structArrOp, structArrType, "arrRef");
                            IOperand idxOperand = structIdxOp is Immediate
                                ? structIdxOp
                                : MaterializeOperandToLocal(block, ref insIdx, structIdxOp, method.AppContext.SystemTypes.SystemInt32Type, "arrIdx");
                            if (structIdxDelta != 0 && idxOperand is LocalVariable idxLv)
                                idxOperand = GetOrInsertAdjustedIndex(block, ref insIdx, idxLv, structIdxDelta);

                            instruction.SetOperand(i, new ArrayAccess(arrLocal, idxOperand));
                            changed = true;
                            continue;
                        }

                        if (MetadataResolver.ResolveStructFieldAtUnboxedOffset(elemType, fieldOffset) is { } resolvedField)
                        {
                            var arrLocal = isStoreDest
                                ? MaterializeOperandToLocal(block, ref insIdx, structArrOp, structArrType, "arrRef")
                                : ReuseOrMaterializeReadArray(ref insIdx, structArrOp, structArrType);
                            IOperand idxOperand = structIdxOp is Immediate
                                ? structIdxOp
                                : MaterializeOperandToLocal(block, ref insIdx, structIdxOp, method.AppContext.SystemTypes.SystemInt32Type, "arrIdx");
                            if (structIdxDelta != 0 && idxOperand is LocalVariable idxLv)
                                idxOperand = GetOrInsertAdjustedIndex(block, ref insIdx, idxLv, structIdxDelta);

                            if (isStoreDest)
                            {
                                // 写入结构体数组元素的子字段：单次使用 `elemPtr = &arr[idx]` -> `elemPtr.field = val`
                                var elemPtr = new LocalVariable($"arrElemPtr_{block.ID}_{tempId++}", new Register(null, $"ARRELEMPTR_{block.ID}_{tempId}"))
                                {
                                    Type = new ByRefTypeAnalysisContext(elemType)
                                };
                                method.Locals.Add(elemPtr);
                                var addrInstr = new Instruction(-1, OpCode.Move, elemPtr, new AddressOf(new ArrayAccess(arrLocal, idxOperand)));
                                block.Instructions.Insert(insIdx, addrInstr);
                                insIdx++;
                                definitions[elemPtr] = addrInstr;

                                instruction.SetOperand(i, new FieldReference(resolvedField.Outer, elemPtr, (int)fieldOffset, resolvedField.Path));
                                readElemCache.Clear();
                                readArrRefCache.Clear();
                                changed = true;
                                continue;
                            }
                            else
                            {
                                var cacheKey = (arrLocal, IndexCacheKey(idxOperand));
                                if (!readElemCache.TryGetValue(cacheKey, out var elemTmp))
                                {
                                    elemTmp = new LocalVariable($"arrElem_{block.ID}_{tempId++}", new Register(null, $"ARRELEM_{block.ID}_{tempId}"))
                                    {
                                        Type = elemType
                                    };
                                    method.Locals.Add(elemTmp);
                                    var loadElemInstr = new Instruction(-1, OpCode.Move, elemTmp, new ArrayAccess(arrLocal, idxOperand));
                                    block.Instructions.Insert(insIdx, loadElemInstr);
                                    insIdx++;
                                    definitions[elemTmp] = loadElemInstr;
                                    readElemCache[cacheKey] = elemTmp;
                                }

                                instruction.SetOperand(i, new FieldReference(resolvedField.Outer, elemTmp, (int)fieldOffset, resolvedField.Path));
                                changed = true;
                                continue;
                            }
                        }
                    }
                }

                if (instruction.OpCode is OpCode.Call or OpCode.CallVoid
                    && instruction.Operands.Count >= 2
                    && instruction.Operands[0] is MethodAnalysisContext callee)
                {
                    var thisIdx = instruction.OpCode == OpCode.Call ? 2 : 1;
                    var firstParamIdx = instruction.OpCode == OpCode.Call
                        ? (callee.IsStatic ? 2 : 3)
                        : (callee.IsStatic ? 1 : 2);

                    // 1) 值类型实例方法的 this 接收者：contacts + 32 -> &contacts[0]（ldelema ContactPoint），
                    //    也涵盖嵌套结构体字段地址（如 instructions[i].m_Blend.BlendTime -> ldelema + ldflda）与原始值类型/枚举数组元素调用。
                    if (!callee.IsStatic
                        && callee.DeclaringType is { IsValueType: true } declValType
                        && thisIdx < instruction.Operands.Count
                        && instruction.Operands[thisIdx] is LocalVariable thisPtr)
                    {
                        var addrMem = new MemoryOperand(thisPtr, null, 0, 0);
                        if (!declValType.IsEnumType
                            && TryMatchStructArrayAccess(addrMem, pointerSize, definitions, loopInductions, usedInductionVars,
                                out var thisArrOp, out var thisArrType, out var thisIdxOp, out var thisIdxDelta, out var thisFieldOff))
                        {
                            if (thisFieldOff == 0 && thisArrType.ElementType.FullName == declValType.FullName)
                            {
                                var arrLocal = MaterializeOperandToLocal(block, ref insIdx, thisArrOp, thisArrType, "arrRef");
                                IOperand idxOperand = thisIdxOp is Immediate
                                    ? thisIdxOp
                                    : MaterializeOperandToLocal(block, ref insIdx, thisIdxOp, method.AppContext.SystemTypes.SystemInt32Type, "arrIdx");
                                if (thisIdxDelta != 0 && idxOperand is LocalVariable idxLv)
                                    idxOperand = GetOrInsertAdjustedIndex(block, ref insIdx, idxLv, thisIdxDelta);

                                instruction.SetOperand(thisIdx, new AddressOf(new ArrayAccess(arrLocal, idxOperand)));
                                changed = true;
                            }
                            else if (MetadataResolver.ResolveFieldPathMatchingType(thisArrType.ElementType, thisFieldOff, isUnboxedValueType: true, declValType) is { } nestedThisField)
                            {
                                var arrLocal = MaterializeOperandToLocal(block, ref insIdx, thisArrOp, thisArrType, "arrRef");
                                IOperand idxOperand = thisIdxOp is Immediate
                                    ? thisIdxOp
                                    : MaterializeOperandToLocal(block, ref insIdx, thisIdxOp, method.AppContext.SystemTypes.SystemInt32Type, "arrIdx");
                                if (thisIdxDelta != 0 && idxOperand is LocalVariable idxLv)
                                    idxOperand = GetOrInsertAdjustedIndex(block, ref insIdx, idxLv, thisIdxDelta);

                                var elemPtr = new LocalVariable($"arrElemPtr_{block.ID}_{tempId++}", new Register(null, $"ARRELEMPTR_{block.ID}_{tempId}"))
                                {
                                    Type = new ByRefTypeAnalysisContext(thisArrType.ElementType)
                                };
                                method.Locals.Add(elemPtr);
                                var addrInstr = new Instruction(-1, OpCode.Move, elemPtr, new AddressOf(new ArrayAccess(arrLocal, idxOperand)));
                                block.Instructions.Insert(insIdx, addrInstr);
                                insIdx++;
                                definitions[elemPtr] = addrInstr;

                                instruction.SetOperand(thisIdx, new AddressOf(new FieldReference(nestedThisField.Outer, elemPtr, (int)thisFieldOff, nestedThisField.Path)));
                                changed = true;
                            }
                        }
                        else if (MatchSplitArrayAccess(addrMem, pointerSize, definitions, loopInductions, usedInductionVars,
                                     out var primArrOp, out var primArrType, out var primIdxOp, out var primIdxDelta)
                                 && primArrType.ElementType.FullName == declValType.FullName)
                        {
                            var arrLocal = MaterializeOperandToLocal(block, ref insIdx, primArrOp, primArrType, "arrRef");
                            IOperand idxOperand = primIdxOp is Immediate
                                ? primIdxOp
                                : MaterializeOperandToLocal(block, ref insIdx, primIdxOp, method.AppContext.SystemTypes.SystemInt32Type, "arrIdx");
                            if (primIdxDelta != 0 && idxOperand is LocalVariable idxLv)
                                idxOperand = GetOrInsertAdjustedIndex(block, ref insIdx, idxLv, primIdxDelta);

                            instruction.SetOperand(thisIdx, new AddressOf(new ArrayAccess(arrLocal, idxOperand)));
                            changed = true;
                        }
                    }

                    // 2) 值类型（结构体、原始值类型与枚举）数组元素地址或嵌套字段地址作为调用实参（ref T / in T / out T 或按值 T）
                    for (var p = 0; p < callee.Parameters.Count; p++)
                    {
                        var opIdx = firstParamIdx + p;
                        if (opIdx >= instruction.Operands.Count)
                            break;

                        if (instruction.Operands[opIdx] is not LocalVariable argPtr)
                            continue;

                        var paramType = callee.Parameters[p].ParameterType;
                        var isByRef = paramType is ByRefTypeAnalysisContext;
                        var expectedElem = paramType is ByRefTypeAnalysisContext br ? br.ElementType : paramType;
                        if (expectedElem == null || !expectedElem.IsValueType)
                            continue;

                        var argAddrMem = new MemoryOperand(argPtr, null, 0, 0);
                        if (!expectedElem.IsEnumType
                            && TryMatchStructArrayAccess(argAddrMem, pointerSize, definitions, loopInductions, usedInductionVars,
                                out var argArrOp, out var argArrType, out var argIdxOp, out var argIdxDelta, out var argFieldOff))
                        {
                            if (argFieldOff == 0 && argArrType.ElementType.FullName == expectedElem.FullName)
                            {
                                var arrLocal = MaterializeOperandToLocal(block, ref insIdx, argArrOp, argArrType, "arrRef");
                                IOperand idxOperand = argIdxOp is Immediate
                                    ? argIdxOp
                                    : MaterializeOperandToLocal(block, ref insIdx, argIdxOp, method.AppContext.SystemTypes.SystemInt32Type, "arrIdx");
                                if (argIdxDelta != 0 && idxOperand is LocalVariable idxLv)
                                    idxOperand = GetOrInsertAdjustedIndex(block, ref insIdx, idxLv, argIdxDelta);

                                var access = new ArrayAccess(arrLocal, idxOperand);
                                instruction.SetOperand(opIdx, isByRef ? (IOperand)new AddressOf(access) : access);
                                changed = true;
                            }
                            else if (MetadataResolver.ResolveFieldPathMatchingType(argArrType.ElementType, argFieldOff, isUnboxedValueType: true, expectedElem) is { } nestedArgField)
                            {
                                var arrLocal = MaterializeOperandToLocal(block, ref insIdx, argArrOp, argArrType, "arrRef");
                                IOperand idxOperand = argIdxOp is Immediate
                                    ? argIdxOp
                                    : MaterializeOperandToLocal(block, ref insIdx, argIdxOp, method.AppContext.SystemTypes.SystemInt32Type, "arrIdx");
                                if (argIdxDelta != 0 && idxOperand is LocalVariable idxLv)
                                    idxOperand = GetOrInsertAdjustedIndex(block, ref insIdx, idxLv, argIdxDelta);

                                var elemPtr = new LocalVariable($"arrElemPtr_{block.ID}_{tempId++}", new Register(null, $"ARRELEMPTR_{block.ID}_{tempId}"))
                                {
                                    Type = new ByRefTypeAnalysisContext(argArrType.ElementType)
                                };
                                method.Locals.Add(elemPtr);
                                var addrInstr = new Instruction(-1, OpCode.Move, elemPtr, new AddressOf(new ArrayAccess(arrLocal, idxOperand)));
                                block.Instructions.Insert(insIdx, addrInstr);
                                insIdx++;
                                definitions[elemPtr] = addrInstr;

                                var nestedRef = new FieldReference(nestedArgField.Outer, elemPtr, (int)argFieldOff, nestedArgField.Path);
                                instruction.SetOperand(opIdx, isByRef ? (IOperand)new AddressOf(nestedRef) : nestedRef);
                                changed = true;
                            }
                        }
                        else if (isByRef
                                 && MatchSplitArrayAccess(argAddrMem, pointerSize, definitions, loopInductions, usedInductionVars,
                                     out var primArgArrOp, out var primArgArrType, out var primArgIdxOp, out var primArgIdxDelta)
                                 && primArgArrType.ElementType.FullName == expectedElem.FullName)
                        {
                            var arrLocal = MaterializeOperandToLocal(block, ref insIdx, primArgArrOp, primArgArrType, "arrRef");
                            IOperand idxOperand = primArgIdxOp is Immediate
                                ? primArgIdxOp
                                : MaterializeOperandToLocal(block, ref insIdx, primArgIdxOp, method.AppContext.SystemTypes.SystemInt32Type, "arrIdx");
                            if (primArgIdxDelta != 0 && idxOperand is LocalVariable idxLv)
                                idxOperand = GetOrInsertAdjustedIndex(block, ref insIdx, idxLv, primArgIdxDelta);

                            instruction.SetOperand(opIdx, new AddressOf(new ArrayAccess(arrLocal, idxOperand)));
                            changed = true;
                        }
                    }
                }

                if (hasSideEffect)
                {
                    readElemCache.Clear();
                    readArrRefCache.Clear();
                }
            }
        }

        // 若某些循环归纳指针/偏移变量已完全被 arr[idx] 取代，清理其自循环定义（init / step），
        // 避免残留 `ptr = arr + 36; ptr += 8;` 造成死变量和 CS0019 `T[] + int` 编译错误。
        if (usedInductionVars.Count > 0)
            CleanupDeadLoopInductions(cfg, loopInductions, usedInductionVars);

        return changed;
    }

    private static bool TryMatchBiasedElementIndex(MemoryOperand memory, SzArrayTypeAnalysisContext arrayType, int pointerSize,
        out LocalVariable indexLocal, out long indexDelta)
    {
        indexLocal = null!;
        indexDelta = 0;

        if (memory.Index is not LocalVariable idx)
            return false;

        var elementSize = ElementSize(arrayType.ElementType, pointerSize);
        if (elementSize <= 0 || memory.Scale != elementSize)
            return false;

        var offset = memory.Addend - ElementsOffset(pointerSize);
        if (offset == 0 || offset % elementSize != 0)
            return false;

        var delta = offset / elementSize;
        // Negative delta: strength-reduced loop starting at ElementsOffset / elemSize (addend in [0, ElementsOffset)).
        // Positive delta: unrolled access such as arr[i + 1] (bounded to reasonable small offsets).
        if (memory.Addend < 0 || delta > 64)
            return false;

        indexLocal = idx;
        indexDelta = delta;
        return true;
    }

    private sealed record LoopInductionInfo(
        IOperand? BaseArray,
        LocalVariable IndexLocal,
        long Stride,
        long ConstOffset,
        Instruction InitInstruction,
        Instruction StepInstruction,
        Instruction? PhiInstruction);

    private readonly record struct InductionInitExpr(
        IOperand? BaseArray,
        IOperand? InitVar,
        long InitScale,
        long InitConst);

    private sealed record SsaCounterInfo(
        LocalVariable Idx,
        IOperand? InitVar,
        long InitConst);

    private sealed record SsaInductionCandidate(
        LocalVariable PhiLocal,
        Instruction PhiInstr,
        Block Header,
        int InitSlot,
        int StepSlot,
        Instruction InitInstr,
        Instruction StepInstr,
        Block StepBlock,
        InductionInitExpr Init,
        long Stride);

    private static long EffectiveElementSize(TypeAnalysisContext elementType, int pointerSize)
    {
        var prim = ElementSize(elementType, pointerSize);
        if (prim > 0)
            return prim;
        return elementType.IsValueType && !elementType.IsEnumType
            ? MetadataElementSize(elementType, pointerSize)
            : 0;
    }

    /// <summary>
    /// 识别循环内经 LLVM/Clang 强度削弱（Strength Reduction）产生的偏移/指针归纳变量，同时兼容 SSA（Phi 节点）
    /// 与退出 SSA（双定义 init + step）两种 IR 形态：
    ///   - 形态 1（偏移归纳）：<c>off = start * stride + c; ... off += stride;</c> 与同循环计数器 <c>i = start; ... i += 1;</c> 同步（支持常量或任意运行期起始值 <c>start</c>）；
    ///   - 形态 2（指针归纳）：<c>ptr = arr + start * stride + initOff; ... ptr += stride;</c> 与同循环计数器 <c>i</c> 同步；
    ///   - 形态 3（纯指针/倒计数循环合成索引）：当 Clang 将 <c>for (i = 0; i &lt; len; i++)</c> 强度削弱为仅剩递减计数 <c>rem--</c> 与指针步进 <c>ptr += elemSize</c> 时，
    ///     自动在 SSA 中合成等价的 <c>int</c> 索引计数器（多数组同循环共享同一索引），确保 100% 严谨恒等式 <c>ptr == arr + idx * elemSize + constOff</c>。
    /// </summary>
    private static Dictionary<LocalVariable, LoopInductionInfo> CollectLoopInductions(
        MethodAnalysisContext method,
        ISILControlFlowGraph cfg,
        Dictionary<LocalVariable, Instruction?> singleDefs)
    {
        var pointerSize = method.AppContext.Binary.PointerSizeBytes;
        var result = new Dictionary<LocalVariable, LoopInductionInfo>();
        var defsByLocal = new Dictionary<LocalVariable, List<(Block Block, Instruction Instr)>>();
        var blockOf = new Dictionary<Instruction, Block>();

        foreach (var block in cfg.Blocks)
        {
            foreach (var ins in block.Instructions)
            {
                blockOf[ins] = block;
                if (ins.Destination is LocalVariable dest)
                {
                    if (!defsByLocal.TryGetValue(dest, out var list))
                        defsByLocal[dest] = list = [];
                    list.Add((block, ins));
                }
            }
        }

        // ---- 1) SSA 形态：同头块 Phi 同步归纳变量 ----
        var ssaCounters = new Dictionary<(Block Header, Block StepBlock), List<SsaCounterInfo>>();
        var ssaCandidates = new List<SsaInductionCandidate>();

        foreach (var block in cfg.Blocks)
        {
            foreach (var ins in block.Instructions)
            {
                if (ins.OpCode != OpCode.Phi || ins.Operands.Count != 3 || ins.Operands[0] is not LocalVariable phiLocal)
                    continue;

                if (!TryMatchSsaInductionPhi(phiLocal, ins, singleDefs, blockOf,
                        out var initSlot, out var stepSlot, out var initInstr, out var stepInstr, out var stepBlock, out var initExpr, out var stride))
                    continue;

                if (initExpr.BaseArray == null && stride == 1
                    && ((initExpr.InitVar == null && initExpr.InitConst >= 0 && initExpr.InitConst <= 64)
                        || (initExpr.InitVar != null && initExpr.InitScale == 1 && initExpr.InitConst >= -64 && initExpr.InitConst <= 64)))
                {
                    var key = (block, stepBlock);
                    if (!ssaCounters.TryGetValue(key, out var list))
                        ssaCounters[key] = list = [];
                    list.Add(new SsaCounterInfo(phiLocal, initExpr.InitVar, initExpr.InitConst));
                }
                else if (stride > 1 && stride <= 512 && (initExpr.BaseArray != null || initExpr.InitVar != null || initExpr.InitConst >= 0))
                {
                    ssaCandidates.Add(new SsaInductionCandidate(phiLocal, ins, block, initSlot, stepSlot, initInstr, stepInstr, stepBlock, initExpr, stride));
                }
            }
        }

        var unmatchedSsaPointerCandidates = new List<SsaInductionCandidate>();

        foreach (var cand in ssaCandidates)
        {
            if (ssaCounters.TryGetValue((cand.Header, cand.StepBlock), out var counters)
                && TryFindMatchingCounter(counters, cand.PhiLocal, cand.Init, cand.Stride, out var matchedCounter, out var constOff))
            {
                result[cand.PhiLocal] = new LoopInductionInfo(
                    cand.Init.BaseArray,
                    matchedCounter.Idx,
                    cand.Stride,
                    constOff,
                    cand.InitInstr,
                    cand.StepInstr,
                    cand.PhiInstr);
                continue;
            }

            if (cand.Init.BaseArray != null)
                unmatchedSsaPointerCandidates.Add(cand);
        }

        // ---- 1b) SSA 纯指针/倒计数数组循环：为缺少正序 i++ 计数器的数组指针 Phi 合成等价 SSA int 索引 ----
        if (unmatchedSsaPointerCandidates.Count > 0)
        {
            var uses = CollectUses(cfg);
            var synthId = 0;

            foreach (var cand in unmatchedSsaPointerCandidates)
            {
                if (result.ContainsKey(cand.PhiLocal))
                    continue;

                // 若同循环刚为另一数组合成了步长为 1 的共享索引，优先复用
                if (ssaCounters.TryGetValue((cand.Header, cand.StepBlock), out var existingCounters)
                    && TryFindMatchingCounter(existingCounters, cand.PhiLocal, cand.Init, cand.Stride, out var reusedCounter, out var reusedConstOff))
                {
                    result[cand.PhiLocal] = new LoopInductionInfo(
                        cand.Init.BaseArray,
                        reusedCounter.Idx,
                        cand.Stride,
                        reusedConstOff,
                        cand.InitInstr,
                        cand.StepInstr,
                        cand.PhiInstr);
                    continue;
                }

                if (cand.Header.Predecessors.Count != 2 || cand.PhiInstr.Operands.Count != 3)
                    continue;

                var arrType = cand.Init.BaseArray switch
                {
                    LocalVariable lv => lv.Type as SzArrayTypeAnalysisContext,
                    FieldReference fr => fr.ResultType as SzArrayTypeAnalysisContext,
                    _ => null,
                };
                if (arrType == null)
                    continue;

                var elemSize = EffectiveElementSize(arrType.ElementType, pointerSize);
                if (elemSize <= 0 || cand.Stride % elemSize != 0)
                    continue;

                var stepElem = cand.Stride / elemSize;
                if (stepElem < 1 || stepElem > 32)
                    continue;

                if (cand.Init.InitVar != null && cand.Init.InitScale != elemSize)
                    continue;

                var stepLocal = cand.StepInstr.Destination as LocalVariable;
                if (!TryFindPointerMinDisplacement(cand.PhiLocal, stepLocal, cand.Stride, uses, out var minDisp))
                    continue;

                var baseOff = cand.Init.InitConst + minDisp - ElementsOffset(pointerSize);
                if (baseOff < 0)
                    continue;

                var startDelta = baseOff / elemSize;
                if (startDelta < 0 || startDelta > 64)
                    continue;

                var initPredBlock = cand.Header.Predecessors[cand.InitSlot - 1];
                var latchBlock = cand.Header.Predecessors[cand.StepSlot - 1];
                if (initPredBlock == null || latchBlock == null)
                    continue;

                var int32Type = method.AppContext.SystemTypes.SystemInt32Type;
                var regName = $"LOOPIDX_{cand.Header.ID}_{synthId++}";
                var idxPhi = new LocalVariable($"loopIdx_{cand.Header.ID}_{synthId}", new Register(null, regName, 1))
                {
                    Type = int32Type
                };
                var idxNext = new LocalVariable($"loopIdx_{cand.Header.ID}_{synthId}_next", new Register(null, regName, 2))
                {
                    Type = int32Type
                };
                method.Locals.Add(idxPhi);
                method.Locals.Add(idxNext);

                IOperand idxInitOp;
                if (cand.Init.InitVar == null)
                {
                    idxInitOp = new Immediate(startDelta);
                }
                else if (startDelta == 0)
                {
                    idxInitOp = cand.Init.InitVar;
                }
                else
                {
                    var idxInitLocal = new LocalVariable($"loopIdx_{cand.Header.ID}_{synthId}_init", new Register(null, regName, 0))
                    {
                        Type = int32Type
                    };
                    method.Locals.Add(idxInitLocal);
                    var idxInitInstr = new Instruction(-1, OpCode.Add, idxInitLocal, cand.Init.InitVar, new Immediate(startDelta));
                    InsertBeforeTerminator(initPredBlock, idxInitInstr);
                    singleDefs[idxInitLocal] = idxInitInstr;
                    idxInitOp = idxInitLocal;
                }

                var slot1 = cand.InitSlot == 1 ? idxInitOp : idxNext;
                var slot2 = cand.InitSlot == 2 ? idxInitOp : idxNext;
                var idxPhiInstr = new Instruction(-1, OpCode.Phi, idxPhi, slot1, slot2);
                cand.Header.Instructions.Insert(0, idxPhiInstr);

                var idxNextInstr = new Instruction(-1, OpCode.Add, idxNext, idxPhi, new Immediate(stepElem));
                InsertBeforeTerminator(latchBlock, idxNextInstr);

                singleDefs[idxPhi] = idxPhiInstr;
                singleDefs[idxNext] = idxNextInstr;

                if (stepElem == 1)
                {
                    var key = (cand.Header, cand.StepBlock);
                    if (!ssaCounters.TryGetValue(key, out var list))
                        ssaCounters[key] = list = [];
                    list.Add(new SsaCounterInfo(idxPhi, cand.Init.InitVar, startDelta));
                }

                result[cand.PhiLocal] = new LoopInductionInfo(
                    cand.Init.BaseArray,
                    idxPhi,
                    elemSize,
                    cand.Init.InitConst - startDelta * elemSize,
                    cand.InitInstr,
                    cand.StepInstr,
                    cand.PhiInstr);
            }
        }

        // ---- 2) 退出 SSA 形态：恰好 2 个定义（initDef 在 P 块 + self-add stepDef 在 L 块） ----
        var postSsaCounters = new Dictionary<(Block InitBlock, Block StepBlock), List<SsaCounterInfo>>();
        var postSsaCandidates = new List<(LocalVariable Var, Block InitBlock, Block StepBlock, Instruction InitInstr, Instruction StepInstr, InductionInitExpr Init, long Stride)>();

        foreach (var kv in defsByLocal)
        {
            var local = kv.Key;
            var defs = kv.Value;
            if (defs.Count != 2)
                continue;

            var (b0, i0) = defs[0];
            var (b1, i1) = defs[1];
            if (ReferenceEquals(b0, b1))
                continue;

            Block initBlock, stepBlock;
            Instruction initInstr, stepInstr;
            long stride;

            if (TryMatchSelfAddStep(local, i1, b1, singleDefs, blockOf, out stride))
            {
                initBlock = b0; initInstr = i0;
                stepBlock = b1; stepInstr = i1;
            }
            else if (TryMatchSelfAddStep(local, i0, b0, singleDefs, blockOf, out stride))
            {
                initBlock = b1; initInstr = i1;
                stepBlock = b0; stepInstr = i0;
            }
            else
            {
                continue;
            }

            if (stride <= 0 || stride > 512)
                continue;

            if (!TryMatchInductionInitInstr(initInstr, singleDefs, out var initExpr))
                continue;

            if (initExpr.BaseArray == null && stride == 1
                && ((initExpr.InitVar == null && initExpr.InitConst >= 0 && initExpr.InitConst <= 64)
                    || (initExpr.InitVar != null && initExpr.InitScale == 1 && initExpr.InitConst >= -64 && initExpr.InitConst <= 64)))
            {
                var key = (initBlock, stepBlock);
                if (!postSsaCounters.TryGetValue(key, out var list))
                    postSsaCounters[key] = list = [];
                list.Add(new SsaCounterInfo(local, initExpr.InitVar, initExpr.InitConst));
            }
            else if (stride > 1 && (initExpr.BaseArray != null || initExpr.InitVar != null || initExpr.InitConst >= 0))
            {
                postSsaCandidates.Add((local, initBlock, stepBlock, initInstr, stepInstr, initExpr, stride));
            }
        }

        foreach (var cand in postSsaCandidates)
        {
            if (result.ContainsKey(cand.Var))
                continue;

            if (!postSsaCounters.TryGetValue((cand.InitBlock, cand.StepBlock), out var counters))
                continue;

            if (!TryFindMatchingCounter(counters, cand.Var, cand.Init, cand.Stride, out var counter, out var constOff))
                continue;

            result[cand.Var] = new LoopInductionInfo(
                cand.Init.BaseArray,
                counter.Idx,
                cand.Stride,
                constOff,
                cand.InitInstr,
                cand.StepInstr,
                null);
        }

        return result;
    }

    private static bool TryFindMatchingCounter(
        List<SsaCounterInfo> counters,
        LocalVariable candidateVar,
        InductionInitExpr init,
        long stride,
        out SsaCounterInfo matched,
        out long constOffset)
    {
        foreach (var counter in counters)
        {
            if (ReferenceEquals(counter.Idx, candidateVar))
                continue;

            if (init.InitVar == null && counter.InitVar == null)
            {
                matched = counter;
                constOffset = init.InitConst - counter.InitConst * stride;
                return true;
            }

            if (init.InitVar != null && counter.InitVar != null
                && SameLinearOperand(init.InitVar, counter.InitVar)
                && init.InitScale == stride)
            {
                matched = counter;
                constOffset = init.InitConst - counter.InitConst * stride;
                return true;
            }
        }

        matched = null!;
        constOffset = 0;
        return false;
    }

    private static bool TryFindPointerMinDisplacement(
        LocalVariable phiLocal,
        LocalVariable? stepLocal,
        long stride,
        Dictionary<LocalVariable, List<(Instruction Instruction, int OperandIndex)>> uses,
        out long minDisp)
    {
        var found = false;
        var bestDisp = long.MaxValue;

        void InspectUses(LocalVariable target, long baseDelta)
        {
            if (!uses.TryGetValue(target, out var sites))
                return;

            foreach (var (ins, opIdx) in sites)
            {
                var op = ins.Operands[opIdx];
                if (op is MemoryOperand mem && mem.Index == null && ReferenceEquals(mem.Base, target))
                {
                    var d = mem.Addend + baseDelta;
                    if (!found || d < bestDisp)
                        bestDisp = d;
                    found = true;
                }
                else if (ins.OpCode is OpCode.Call or OpCode.CallVoid && ReferenceEquals(op, target))
                {
                    var d = baseDelta;
                    if (!found || d < bestDisp)
                        bestDisp = d;
                    found = true;
                }
            }
        }

        InspectUses(phiLocal, 0);
        if (stepLocal != null)
            InspectUses(stepLocal, stride);

        minDisp = found ? bestDisp : 0;
        return found;
    }

    private static void InsertBeforeTerminator(Block block, Instruction instruction)
    {
        var insertAt = block.Instructions.Count;
        if (insertAt > 0 && !block.Instructions[insertAt - 1].IsFallThrough)
            insertAt--;
        block.Instructions.Insert(insertAt, instruction);
    }

    private static bool TryMatchSsaInductionPhi(
        LocalVariable phiLocal,
        Instruction phi,
        Dictionary<LocalVariable, Instruction?> singleDefs,
        Dictionary<Instruction, Block> blockOf,
        out int initSlot,
        out int stepSlot,
        out Instruction initInstr,
        out Instruction stepInstr,
        out Block stepBlock,
        out InductionInitExpr initExpr,
        out long stride)
    {
        initSlot = 0;
        stepSlot = 0;
        initInstr = null!;
        stepInstr = null!;
        stepBlock = null!;
        initExpr = default;
        stride = 0;

        for (var sSlot = 1; sSlot <= 2; sSlot++)
        {
            var iSlot = sSlot == 1 ? 2 : 1;
            if (phi.Operands[sSlot] is not LocalVariable stepVar)
                continue;
            if (!singleDefs.TryGetValue(stepVar, out var sDef) || sDef == null)
                continue;
            if (!TryMatchSelfAddStep(phiLocal, sDef, out stride) || stride <= 0 || stride > 512)
                continue;
            if (!blockOf.TryGetValue(sDef, out stepBlock!))
                continue;

            var initOp = phi.Operands[iSlot];
            if (TryEvaluateInductionInitOperand(initOp, singleDefs, out initExpr))
            {
                initSlot = iSlot;
                stepSlot = sSlot;
                initInstr = initOp is LocalVariable initVar && singleDefs.TryGetValue(initVar, out var iDef) && iDef != null ? iDef : phi;
                stepInstr = sDef;
                return true;
            }
        }

        return false;
    }

    private static bool TryMatchSelfAddStep(LocalVariable baseVar, Instruction instr, out long stride)
        => TryMatchSelfAddStep(baseVar, instr, null, null, null, out stride);

    private static bool TryMatchSelfAddStep(
        LocalVariable baseVar,
        Instruction instr,
        Block? stepBlock,
        Dictionary<LocalVariable, Instruction?>? singleDefs,
        Dictionary<Instruction, Block>? blockOf,
        out long stride)
    {
        stride = 0;

        // Post-SSA indirect back-edge copy when the old index stays live past the increment:
        //   next = baseVar + stride; ...; baseVar = next;
        if (instr.OpCode == OpCode.Move && instr.Operands.Count == 2
            && ReferenceEquals(instr.Operands[0], baseVar)
            && instr.Operands[1] is LocalVariable nextTmp
            && singleDefs != null && blockOf != null
            && singleDefs.TryGetValue(nextTmp, out var nextDef) && nextDef != null
            && (stepBlock == null || (blockOf.TryGetValue(nextDef, out var nextDefBlock) && ReferenceEquals(nextDefBlock, stepBlock))))
        {
            instr = nextDef;
        }

        if (instr.OpCode != OpCode.Add || instr.Operands.Count != 3)
            return false;

        if (ReferenceEquals(instr.Operands[1], baseVar) && instr.Operands[2] is Immediate c1 && c1.Value > 0)
        {
            stride = c1.Value;
            return true;
        }

        if (ReferenceEquals(instr.Operands[2], baseVar) && instr.Operands[1] is Immediate c2 && c2.Value > 0)
        {
            stride = c2.Value;
            return true;
        }

        return false;
    }

    private static bool TryMatchInductionInitInstr(
        Instruction initInstr,
        Dictionary<LocalVariable, Instruction?> singleDefs,
        out InductionInitExpr initExpr)
    {
        initExpr = default;
        if (initInstr.OpCode == OpCode.Move && initInstr.Operands.Count == 2)
            return TryEvaluateInductionInitOperand(initInstr.Operands[1], singleDefs, out initExpr);

        if (initInstr.Destination is LocalVariable dest && singleDefs.TryGetValue(dest, out var sDef) && ReferenceEquals(sDef, initInstr))
            return TryEvaluateInductionInitOperand(dest, singleDefs, out initExpr);

        return EvaluateInductionInitFromInstruction(initInstr, singleDefs, out initExpr);
    }

    private static bool EvaluateInductionInitFromInstruction(
        Instruction instr,
        Dictionary<LocalVariable, Instruction?> singleDefs,
        out InductionInitExpr initExpr)
    {
        initExpr = default;
        var terms = new List<(IOperand Operand, long Scale)>();
        var constOffset = 0L;

        void AddTerm(IOperand op, long scale)
        {
            for (var i = 0; i < terms.Count; i++)
            {
                if (SameLinearOperand(terms[i].Operand, op))
                {
                    terms[i] = (terms[i].Operand, terms[i].Scale + scale);
                    return;
                }
            }
            terms.Add((op, scale));
        }

        bool Expand(IOperand op, long scale, int depth)
        {
            if (terms.Count > 6)
                return false;

            if (op is Immediate imm)
            {
                constOffset += imm.Value * scale;
                return true;
            }

            if (op is FieldReference fr)
            {
                AddTerm(fr, scale);
                return true;
            }

            if (op is not LocalVariable local)
                return false;

            if (local.Type is SzArrayTypeAnalysisContext)
            {
                AddTerm(local, scale);
                return true;
            }

            if (depth >= 6 || !singleDefs.TryGetValue(local, out var def) || def == null)
            {
                AddTerm(local, scale);
                return true;
            }

            return ExpandInstr(def, local, scale, depth);
        }

        bool ExpandInstr(Instruction def, LocalVariable? fallbackLocal, long scale, int depth)
        {
            switch (def)
            {
                case { OpCode: OpCode.Move, Operands: [_, var src] } when src is LocalVariable or FieldReference or Immediate:
                    return Expand(src, scale, depth + 1);
                case { OpCode: OpCode.Add, Operands: [_, var a, var b] } when a is LocalVariable or FieldReference or Immediate && b is LocalVariable or FieldReference or Immediate:
                    return Expand(a, scale, depth + 1) && Expand(b, scale, depth + 1);
                case { OpCode: OpCode.Subtract, Operands: [_, var a, Immediate c] } when a is LocalVariable or FieldReference:
                    constOffset -= c.Value * scale;
                    return Expand(a, scale, depth + 1);
                case { OpCode: OpCode.ShiftLeft, Operands: [_, var a, Immediate { Value: >= 0 and <= 6 } sh] } when a is LocalVariable or FieldReference:
                    return Expand(a, scale << (int)sh.Value, depth + 1);
                case { OpCode: OpCode.Multiply, Operands: [_, var a, Immediate { Value: > 0 and <= 512 } f] } when a is LocalVariable or FieldReference:
                    return Expand(a, scale * f.Value, depth + 1);
                case { OpCode: OpCode.Multiply, Operands: [_, Immediate { Value: > 0 and <= 512 } f, var a] } when a is LocalVariable or FieldReference:
                    return Expand(a, scale * f.Value, depth + 1);
                default:
                    if (fallbackLocal == null)
                        return false;
                    AddTerm(fallbackLocal, scale);
                    return true;
            }
        }

        if (!ExpandInstr(instr, null, 1, 0))
            return false;

        return FinalizeInductionInit(terms, constOffset, out initExpr);
    }

    private static bool TryEvaluateInductionInitOperand(
        IOperand initOp,
        Dictionary<LocalVariable, Instruction?> singleDefs,
        out InductionInitExpr initExpr)
    {
        initExpr = default;
        var terms = new List<(IOperand Operand, long Scale)>();
        var constOffset = 0L;

        void AddTerm(IOperand op, long scale)
        {
            for (var i = 0; i < terms.Count; i++)
            {
                if (SameLinearOperand(terms[i].Operand, op))
                {
                    terms[i] = (terms[i].Operand, terms[i].Scale + scale);
                    return;
                }
            }
            terms.Add((op, scale));
        }

        bool Expand(IOperand op, long scale, int depth)
        {
            if (terms.Count > 6)
                return false;

            if (op is Immediate imm)
            {
                constOffset += imm.Value * scale;
                return true;
            }

            if (op is FieldReference fr)
            {
                AddTerm(fr, scale);
                return true;
            }

            if (op is not LocalVariable local)
                return false;

            if (local.Type is SzArrayTypeAnalysisContext)
            {
                AddTerm(local, scale);
                return true;
            }

            if (depth >= 6 || !singleDefs.TryGetValue(local, out var def) || def == null)
            {
                AddTerm(local, scale);
                return true;
            }

            switch (def)
            {
                case { OpCode: OpCode.Move, Operands: [_, var src] } when src is LocalVariable or FieldReference or Immediate:
                    return Expand(src, scale, depth + 1);
                case { OpCode: OpCode.Add, Operands: [_, var a, var b] } when a is LocalVariable or FieldReference or Immediate && b is LocalVariable or FieldReference or Immediate:
                    return Expand(a, scale, depth + 1) && Expand(b, scale, depth + 1);
                case { OpCode: OpCode.Subtract, Operands: [_, var a, Immediate c] } when a is LocalVariable or FieldReference:
                    constOffset -= c.Value * scale;
                    return Expand(a, scale, depth + 1);
                case { OpCode: OpCode.ShiftLeft, Operands: [_, var a, Immediate { Value: >= 0 and <= 6 } sh] } when a is LocalVariable or FieldReference:
                    return Expand(a, scale << (int)sh.Value, depth + 1);
                case { OpCode: OpCode.Multiply, Operands: [_, var a, Immediate { Value: > 0 and <= 512 } f] } when a is LocalVariable or FieldReference:
                    return Expand(a, scale * f.Value, depth + 1);
                case { OpCode: OpCode.Multiply, Operands: [_, Immediate { Value: > 0 and <= 512 } f, var a] } when a is LocalVariable or FieldReference:
                    return Expand(a, scale * f.Value, depth + 1);
                default:
                    AddTerm(local, scale);
                    return true;
            }
        }

        if (!Expand(initOp, 1, 0))
            return false;

        return FinalizeInductionInit(terms, constOffset, out initExpr);
    }

    private static bool FinalizeInductionInit(
        List<(IOperand Operand, long Scale)> terms,
        long constOffset,
        out InductionInitExpr initExpr)
    {
        initExpr = default;
        terms.RemoveAll(t => t.Scale == 0);

        IOperand? baseArray = null;
        IOperand? initVar = null;
        long initScale = 0;

        foreach (var (op, scale) in terms)
        {
            var t = op switch
            {
                LocalVariable lv => lv.Type,
                FieldReference fr => fr.ResultType,
                _ => null,
            };

            if (t is SzArrayTypeAnalysisContext && scale == 1)
            {
                if (baseArray != null)
                    return false;
                baseArray = op;
            }
            else
            {
                if (initVar != null)
                    return false;
                initVar = op;
                initScale = scale;
            }
        }

        initExpr = new InductionInitExpr(baseArray, initVar, initScale, constOffset);
        return true;
    }

    private static void CleanupDeadLoopInductions(
        ISILControlFlowGraph cfg,
        Dictionary<LocalVariable, LoopInductionInfo> loopInductions,
        HashSet<LocalVariable> usedInductionVars)
    {
        // 先统计每个局部的非自增使用次数（忽略 stepInstruction 自身和 dead Move/Add 链）
        // 多轮收敛：先清掉纯被原归纳指针喂养的死 Add 临时变量（如 `ptr = arr + off`），再清掉仅剩自循环的归纳变量本身。
        var uses = CollectUses(cfg);

        foreach (var indVar in usedInductionVars)
        {
            if (!loopInductions.TryGetValue(indVar, out var info))
                continue;

            // 先检查直接从 `indVar` 派生且已无任何使用者的死 `Add(tmp, arr, indVar)` 指令
            if (uses.TryGetValue(indVar, out var indUses))
            {
                foreach (var (uIns, _) in indUses)
                {
                    if (ReferenceEquals(uIns, info.StepInstruction) || ReferenceEquals(uIns, info.PhiInstruction))
                        continue;

                    if (uIns.OpCode == OpCode.Add && uIns.Destination is LocalVariable derived
                        && (!uses.TryGetValue(derived, out var derivedUses) || derivedUses.Count == 0))
                    {
                        uIns.OpCode = OpCode.Nop;
                        uIns.SetOperands();
                    }
                }
            }
        }

        // 重新统计使用关系，安全删除仅剩自身回边自增（无外部读取）的归纳变量定义
        uses = CollectUses(cfg);
        foreach (var indVar in usedInductionVars)
        {
            if (!loopInductions.TryGetValue(indVar, out var info))
                continue;

            // SSA 模式下若 `phi = Phi(init, step)` 与 `step = Add(phi, stride)` 互为唯一使用者（纯死自循环），安全一起清理
            if (info.PhiInstruction != null)
            {
                var phiHasExternalUse = uses.TryGetValue(indVar, out var phiUses)
                    && phiUses.Any(u => !ReferenceEquals(u.Instruction, info.StepInstruction));
                var stepLocal = info.StepInstruction.Destination as LocalVariable;
                var stepHasExternalUse = stepLocal != null && uses.TryGetValue(stepLocal, out var stepUses)
                    && stepUses.Any(u => !ReferenceEquals(u.Instruction, info.PhiInstruction));

                if (!phiHasExternalUse && !stepHasExternalUse)
                {
                    info.PhiInstruction.OpCode = OpCode.Nop;
                    info.PhiInstruction.SetOperands();
                    info.StepInstruction.OpCode = OpCode.Nop;
                    info.StepInstruction.SetOperands();
                }
                continue;
            }

            var hasExternalUse = uses.TryGetValue(indVar, out var remainingUses)
                && remainingUses.Any(u => !ReferenceEquals(u.Instruction, info.StepInstruction));

            if (!hasExternalUse)
            {
                info.InitInstruction.OpCode = OpCode.Nop;
                info.InitInstruction.SetOperands();
                info.StepInstruction.OpCode = OpCode.Nop;
                info.StepInstruction.SetOperands();
            }
        }
    }

    private static bool MatchSplitArrayAccess(
        MemoryOperand memory,
        int pointerSize,
        Dictionary<LocalVariable, Instruction?> definitions,
        Dictionary<LocalVariable, LoopInductionInfo> loopInductions,
        HashSet<LocalVariable> usedInductionVars,
        out IOperand arrayOperand,
        out SzArrayTypeAnalysisContext arrayType,
        out IOperand indexOperand,
        out long indexDelta)
    {
        arrayOperand = null!;
        arrayType = null!;
        indexOperand = null!;
        indexDelta = 0;

        // A byte-array subscript can itself be a sum (for example y * width + x).
        // Keep that SSA value intact when the entire data displacement is on the load/store.
        if (memory.Base is LocalVariable address && memory.Index == null
            && memory.Addend == ElementsOffset(pointerSize)
            && definitions.TryGetValue(address, out var addressDefinition)
            && addressDefinition is { OpCode: OpCode.Add, Operands: [_, LocalVariable left, LocalVariable right] })
        {
            foreach (var (buffer, subscript) in new[] { (left, right), (right, left) })
            {
                if (subscript.Type?.FullName is not ("System.Int32" or "System.UInt32"))
                    continue;

                IOperand origin = buffer;
                var bytes = buffer.Type as SzArrayTypeAnalysisContext;
                // A pointer-sized register reload from a stack struct reads its leading field.
                // Preserve the register snapshot when that reference feeds byte-array indexing.
                if (bytes == null && buffer.Type is { IsValueType: true } aggregate
                    && definitions.TryGetValue(buffer, out var load)
                    && load is { OpCode: OpCode.Move, Operands: [_, LocalVariable slot] }
                    && slot.Register.Name.StartsWith("stack_", StringComparison.Ordinal)
                    && slot.Type?.FullName == aggregate.FullName
                    && MetadataResolver.TryFindUnboxedStructFieldPath(aggregate, 0, out var first, out var path)
                    && first != null)
                {
                    var leading = new FieldReference(first, buffer, 0, path);
                    bytes = leading.ResultType as SzArrayTypeAnalysisContext;
                    origin = leading;
                }
                if (bytes != null && ElementSize(bytes.ElementType, pointerSize) == 1)
                {
                    arrayOperand = origin;
                    arrayType = bytes;
                    indexOperand = subscript;
                    return true;
                }
            }
        }

        var terms = new List<(IOperand Operand, long Scale)>();
        var touchedInductions = new List<LocalVariable>();
        var constOffset = memory.Addend;

        void AddTerm(IOperand op, long scale)
        {
            for (var i = 0; i < terms.Count; i++)
            {
                if (SameLinearOperand(terms[i].Operand, op))
                {
                    terms[i] = (terms[i].Operand, terms[i].Scale + scale);
                    return;
                }
            }
            terms.Add((op, scale));
        }

        bool Expand(IOperand op, long scale, int depth)
        {
            if (terms.Count > 6)
                return false;

            if (op is FieldReference fr)
            {
                AddTerm(fr, scale);
                return true;
            }

            if (op is not LocalVariable local)
                return false;

            if (local.Type is SzArrayTypeAnalysisContext)
            {
                AddTerm(local, scale);
                return true;
            }

            if (depth < 5 && loopInductions.TryGetValue(local, out var ind))
            {
                constOffset += ind.ConstOffset * scale;
                touchedInductions.Add(local);
                if (ind.BaseArray != null)
                    AddTerm(ind.BaseArray, scale);
                AddTerm(ind.IndexLocal, ind.Stride * scale);
                return true;
            }

            if (depth >= 4 || !definitions.TryGetValue(local, out var def) || def == null)
            {
                AddTerm(local, scale);
                return true;
            }

            switch (def)
            {
                case { OpCode: OpCode.Move, Operands: [_, LocalVariable src] }:
                    return Expand(src, scale, depth + 1);
                case { OpCode: OpCode.Move, Operands: [_, FieldReference srcField] }:
                    return Expand(srcField, scale, depth + 1);
                case { OpCode: OpCode.And, Operands: [_, var a, Immediate { Value: 0xFFFFFFFFL }] } when a is LocalVariable or FieldReference:
                    return Expand(a, scale, depth + 1);
                case { OpCode: OpCode.Add, Operands: [_, var a, var b] } when a is LocalVariable or FieldReference && b is LocalVariable or FieldReference:
                {
                    if (scale > 1)
                    {
                        var savedCount = terms.Count;
                        var savedTerms = terms.ToList();
                        var savedConst = constOffset;
                        var savedIndCount = touchedInductions.Count;
                        if (Expand(a, scale, depth + 1) && Expand(b, scale, depth + 1))
                        {
                            var nonZeroNew = terms.Count(t => t.Scale != 0);
                            var nonZeroBefore = savedTerms.Count(t => t.Scale != 0);
                            if (nonZeroNew <= nonZeroBefore + 1)
                                return true;
                        }
                        // Expanding an already-scaled index `a + b` (e.g. `arr[offset + i]`) split one index into 2 terms;
                        // roll back and preserve `local` intact as the single index operand!
                        terms.Clear();
                        terms.AddRange(savedTerms);
                        constOffset = savedConst;
                        if (touchedInductions.Count > savedIndCount)
                            touchedInductions.RemoveRange(savedIndCount, touchedInductions.Count - savedIndCount);
                        AddTerm(local, scale);
                        return true;
                    }
                    return Expand(a, scale, depth + 1) && Expand(b, scale, depth + 1);
                }
                case { OpCode: OpCode.Add, Operands: [_, var a, Immediate c] } when a is LocalVariable or FieldReference:
                    constOffset += c.Value * scale;
                    return Expand(a, scale, depth + 1);
                case { OpCode: OpCode.Add, Operands: [_, Immediate c, var a] } when a is LocalVariable or FieldReference:
                    constOffset += c.Value * scale;
                    return Expand(a, scale, depth + 1);
                case { OpCode: OpCode.Subtract, Operands: [_, var a, Immediate c] } when a is LocalVariable or FieldReference:
                    constOffset -= c.Value * scale;
                    return Expand(a, scale, depth + 1);
                case { OpCode: OpCode.ShiftLeft, Operands: [_, var a, Immediate { Value: >= 0 and <= 4 } sh] } when a is LocalVariable or FieldReference:
                    return Expand(a, scale << (int)sh.Value, depth + 1);
                case { OpCode: OpCode.Multiply, Operands: [_, var a, Immediate { Value: > 0 and <= 256 } f] } when a is LocalVariable or FieldReference:
                    return Expand(a, scale * f.Value, depth + 1);
                case { OpCode: OpCode.Multiply, Operands: [_, Immediate { Value: > 0 and <= 256 } f, var a] } when a is LocalVariable or FieldReference:
                    return Expand(a, scale * f.Value, depth + 1);
                default:
                    AddTerm(local, scale);
                    return true;
            }
        }

        if (memory.Base is not LocalVariable baseLocal || !Expand(baseLocal, 1, 0))
            return false;

        if (memory.Index is LocalVariable indexLocal && !Expand(indexLocal, Math.Max(memory.Scale, 1), 0))
            return false;

        terms.RemoveAll(t => t.Scale == 0);

        var arrayIndex = -1;
        SzArrayTypeAnalysisContext? matchedType = null;
        for (var i = 0; i < terms.Count; i++)
        {
            var termType = terms[i].Operand switch
            {
                LocalVariable lv => lv.Type,
                FieldReference fr => fr.ResultType,
                _ => null,
            };

            if (termType is SzArrayTypeAnalysisContext szArr && terms[i].Scale == 1)
            {
                if (arrayIndex >= 0)
                    return false;
                arrayIndex = i;
                matchedType = szArr;
            }
        }

        if (arrayIndex < 0 || matchedType == null)
            return false;

        arrayOperand = terms[arrayIndex].Operand;
        arrayType = matchedType;
        var elementSize = ElementSize(arrayType.ElementType, pointerSize);
        if (elementSize == 0)
            return false;

        var offset = constOffset - ElementsOffset(pointerSize);

        if (terms.Count == 1)
        {
            if (offset >= 0 && offset % elementSize == 0)
            {
                indexOperand = new Immediate(offset / elementSize);
                foreach (var tv in touchedInductions) usedInductionVars.Add(tv);
                return true;
            }
            return false;
        }

        if (terms.Count == 2)
        {
            var (idxOp, idxScale) = terms[1 - arrayIndex];
            if (SameLinearOperand(idxOp, arrayOperand) || idxScale != elementSize || idxOp is not (LocalVariable or FieldReference))
                return false;

            if (offset == 0)
            {
                indexOperand = idxOp;
                foreach (var tv in touchedInductions) usedInductionVars.Add(tv);
                return true;
            }

            if (offset % elementSize == 0)
            {
                var delta = offset / elementSize;
                if (delta >= -64 && delta <= 64)
                {
                    indexOperand = idxOp;
                    indexDelta = delta;
                    foreach (var tv in touchedInductions) usedInductionVars.Add(tv);
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ExpectsWholeStructElement(Instruction instruction, int operandIndex, TypeAnalysisContext elemType)
    {
        if (instruction.OpCode == OpCode.Move)
        {
            var other = operandIndex == 0 ? instruction.Operands[1] : instruction.Operands[0];
            var otherType = other switch
            {
                LocalVariable lv => lv.Type,
                FieldReference fr => fr.ResultType,
                _ => null,
            };
            return otherType != null && otherType.FullName == elemType.FullName;
        }

        if (instruction.IsCall && instruction.Operands[0] is MethodAnalysisContext callee)
        {
            var paramOffset = (instruction.OpCode == OpCode.Call ? 2 : 1) + (callee.IsStatic ? 0 : 1);
            var paramIdx = operandIndex - paramOffset;
            if (paramIdx >= 0 && paramIdx < callee.Parameters.Count)
            {
                var pt = callee.Parameters[paramIdx].ParameterType;
                return pt.FullName == elemType.FullName;
            }
        }

        return false;
    }

    /// <summary>
    /// 匹配值类型结构体数组（Color[] / Vector3[] / Vector2[] / ContactPoint[] / RaycastHit2D[] 等）的线性地址表达式。
    /// 支持系数合并（如 Vector3 步长 12 = 4 + 8、ContactPoint 步长 36 = 4 + 32）及 FieldReference 数组基址/索引。
    /// </summary>
    private static bool TryMatchStructArrayAccess(
        MemoryOperand memory,
        int pointerSize,
        Dictionary<LocalVariable, Instruction?> definitions,
        Dictionary<LocalVariable, LoopInductionInfo> loopInductions,
        HashSet<LocalVariable> usedInductionVars,
        out IOperand arrayOperand,
        out SzArrayTypeAnalysisContext arrayType,
        out IOperand indexOperand,
        out long indexDelta,
        out long fieldOffset)
    {
        arrayOperand = null!;
        arrayType = null!;
        indexOperand = null!;
        indexDelta = 0;
        fieldOffset = 0;

        var terms = new List<(IOperand Operand, long Scale)>();
        var touchedInductions = new List<LocalVariable>();
        var constOffset = memory.Addend;

        void AddTerm(IOperand op, long scale)
        {
            for (var i = 0; i < terms.Count; i++)
            {
                if (SameLinearOperand(terms[i].Operand, op))
                {
                    terms[i] = (terms[i].Operand, terms[i].Scale + scale);
                    return;
                }
            }
            terms.Add((op, scale));
        }

        bool Expand(IOperand op, long scale, int depth)
        {
            if (terms.Count > 6)
                return false;

            if (op is FieldReference fr)
            {
                AddTerm(fr, scale);
                return true;
            }

            if (op is not LocalVariable local)
                return false;

            if (local.Type is SzArrayTypeAnalysisContext)
            {
                AddTerm(local, scale);
                return true;
            }

            if (depth < 6 && loopInductions.TryGetValue(local, out var ind))
            {
                constOffset += ind.ConstOffset * scale;
                touchedInductions.Add(local);
                if (ind.BaseArray != null)
                    AddTerm(ind.BaseArray, scale);
                AddTerm(ind.IndexLocal, ind.Stride * scale);
                return true;
            }

            if (depth >= 6 || !definitions.TryGetValue(local, out var def) || def == null)
            {
                AddTerm(local, scale);
                return true;
            }

            switch (def)
            {
                case { OpCode: OpCode.Move, Operands: [_, LocalVariable src] }:
                    return Expand(src, scale, depth + 1);
                case { OpCode: OpCode.Move, Operands: [_, FieldReference srcField] }:
                    return Expand(srcField, scale, depth + 1);
                case { OpCode: OpCode.And, Operands: [_, var a, Immediate { Value: 0xFFFFFFFFL }] } when a is LocalVariable or FieldReference:
                    return Expand(a, scale, depth + 1);
                case { OpCode: OpCode.Add, Operands: [_, var a, var b] } when a is LocalVariable or FieldReference && b is LocalVariable or FieldReference:
                {
                    if (scale > 1)
                    {
                        var savedTerms = terms.ToList();
                        var savedConst = constOffset;
                        var savedIndCount = touchedInductions.Count;
                        if (Expand(a, scale, depth + 1) && Expand(b, scale, depth + 1))
                        {
                            var nonZeroNew = terms.Count(t => t.Scale != 0);
                            var nonZeroBefore = savedTerms.Count(t => t.Scale != 0);
                            if (nonZeroNew <= nonZeroBefore + 1)
                                return true;
                        }
                        // Preserve scaled composite index (e.g. `dst[offset + i]`) instead of splitting into 3 terms
                        terms.Clear();
                        terms.AddRange(savedTerms);
                        constOffset = savedConst;
                        if (touchedInductions.Count > savedIndCount)
                            touchedInductions.RemoveRange(savedIndCount, touchedInductions.Count - savedIndCount);
                        AddTerm(local, scale);
                        return true;
                    }
                    return Expand(a, scale, depth + 1) && Expand(b, scale, depth + 1);
                }
                case { OpCode: OpCode.Add, Operands: [_, var a, Immediate c] } when a is LocalVariable or FieldReference:
                    constOffset += c.Value * scale;
                    return Expand(a, scale, depth + 1);
                case { OpCode: OpCode.Add, Operands: [_, Immediate c, var a] } when a is LocalVariable or FieldReference:
                    constOffset += c.Value * scale;
                    return Expand(a, scale, depth + 1);
                case { OpCode: OpCode.Subtract, Operands: [_, var a, Immediate c] } when a is LocalVariable or FieldReference:
                    constOffset -= c.Value * scale;
                    return Expand(a, scale, depth + 1);
                case { OpCode: OpCode.ShiftLeft, Operands: [_, var a, Immediate { Value: >= 0 and <= 6 } sh] } when a is LocalVariable or FieldReference:
                    return Expand(a, scale << (int)sh.Value, depth + 1);
                case { OpCode: OpCode.Multiply, Operands: [_, var a, Immediate { Value: > 0 and <= 512 } f] } when a is LocalVariable or FieldReference:
                    return Expand(a, scale * f.Value, depth + 1);
                case { OpCode: OpCode.Multiply, Operands: [_, Immediate { Value: > 0 and <= 512 } f, var a] } when a is LocalVariable or FieldReference:
                    return Expand(a, scale * f.Value, depth + 1);
                default:
                    AddTerm(local, scale);
                    return true;
            }
        }

        if (memory.Base is not LocalVariable baseLocal || !Expand(baseLocal, 1, 0))
            return false;

        if (memory.Index is LocalVariable indexLocal && !Expand(indexLocal, Math.Max(memory.Scale, 1), 0))
            return false;

        // 移除合并后系数为 0 的项
        terms.RemoveAll(t => t.Scale == 0);

        var arrayIndex = -1;
        SzArrayTypeAnalysisContext? matchedArrayType = null;
        for (var i = 0; i < terms.Count; i++)
        {
            var termType = terms[i].Operand switch
            {
                LocalVariable lv => lv.Type,
                FieldReference fr => fr.ResultType,
                _ => null,
            };

            if (termType is SzArrayTypeAnalysisContext szArr && terms[i].Scale == 1)
            {
                if (arrayIndex >= 0)
                    return false;
                arrayIndex = i;
                matchedArrayType = szArr;
            }
        }

        if (arrayIndex < 0 || matchedArrayType == null)
            return false;

        var elementType = matchedArrayType.ElementType;
        if (!elementType.IsValueType || elementType.IsEnumType || ElementSize(elementType, pointerSize) != 0)
            return false;

        var stride = MetadataElementSize(elementType, pointerSize);
        if (stride <= 0)
            return false;

        var rawOffset = constOffset - ElementsOffset(pointerSize);

        arrayOperand = terms[arrayIndex].Operand;
        arrayType = matchedArrayType;

        if (terms.Count == 1)
        {
            if (rawOffset < 0)
                return false;
            indexOperand = new Immediate(rawOffset / stride);
            fieldOffset = rawOffset % stride;
            foreach (var tv in touchedInductions) usedInductionVars.Add(tv);
            return true;
        }

        if (terms.Count == 2)
        {
            var (idxOp, idxScale) = terms[1 - arrayIndex];
            if (SameLinearOperand(idxOp, arrayOperand) || idxScale != stride)
                return false;

            // Euclidean floor division supports negative deltas (e.g. `arr[offset++] = val` where ptr is biased by -stride)
            var rem = rawOffset % stride;
            if (rem < 0)
                rem += stride;
            var delta = (rawOffset - rem) / stride;
            if (delta < -64 || delta > 64)
                return false;

            indexOperand = idxOp;
            indexDelta = delta;
            fieldOffset = rem;
            foreach (var tv in touchedInductions) usedInductionVars.Add(tv);
            return true;
        }

        return false;
    }

    private static bool SameLinearOperand(IOperand a, IOperand b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is FieldReference fa && b is FieldReference fb)
            return ReferenceEquals(fa.Local, fb.Local) && ReferenceEquals(fa.Field, fb.Field) && fa.Offset == fb.Offset;
        return false;
    }

    // Group initializers after an array allocation together so ILSpy decompiles them better
    private static void GroupInitialisers(ISILControlFlowGraph cfg)
    {
        var movedAny = false;

        foreach (var block in cfg.Blocks.ToList())
        {
            foreach (var allocation in block.Instructions.ToList())
            {
                if (allocation.OpCode != OpCode.NewArr || allocation.Operands[0] is not LocalVariable array)
                    continue;

                var stores = new List<(Block Block, Instruction Instruction)>();
                var current = block;
                var index = current.Instructions.IndexOf(allocation) + 1;

                while (true)
                {
                    if (index >= current.Instructions.Count)
                    {
                        // only a straight-line run can be regrouped without changing what runs when
                        if (current.Successors.Count != 1 || current.Successors[0].Predecessors.Count != 1)
                            break;

                        current = current.Successors[0];
                        index = 0;
                        continue;
                    }

                    var instruction = current.Instructions[index];

                    if (IsElementStore(instruction, array))
                    {
                        stores.Add((current, instruction));
                        index++;
                        continue;
                    }

                    if (!ReadsArray(instruction, array))
                    {
                        index++;
                        continue;
                    }

                    // Found the first read. Move the allocation and its stores immediately in front, so the whole array is built in one chain with the elements already computed.
                    if (stores.Count > 1)
                    {
                        foreach (var (storeBlock, store) in stores)
                            storeBlock.Instructions.Remove(store);

                        block.Instructions.Remove(allocation);

                        var moved = new List<Instruction> { allocation };
                        moved.AddRange(stores.Select(s => s.Instruction));

                        current.Instructions.InsertRange(current.Instructions.IndexOf(instruction), moved);
                        movedAny = true;
                    }

                    break;
                }
            }
        }

        // Emptying a block out entirely leaves branches pointing at nothing to jump to
        if (movedAny)
            cfg.RemoveEmptyBlocks();
    }

    private static bool IsElementStore(Instruction instruction, LocalVariable array) =>
        instruction.OpCode == OpCode.Move && instruction.Operands[0] is ArrayAccess { Index: Immediate } stored
                                          && ReferenceEquals(stored.Array, array)
                                          && !ReadsArray(instruction, array);

    private static bool ReadsArray(Instruction instruction, LocalVariable array)
    {
        for (var i = 0; i < instruction.Operands.Count; i++)
        {
            if (i == 0 && instruction.OpCode == OpCode.Move)
                continue;

            var reads = instruction.Operands[i] switch
            {
                LocalVariable local => ReferenceEquals(local, array),
                ArrayAccess access => ReferenceEquals(access.Array, array),
                ArrayLength length => ReferenceEquals(length.Array, array),
                MemoryOperand memory => ReferenceEquals(memory.Base, array) || ReferenceEquals(memory.Index, array),
                AddressOf { Target: LocalVariable addressed } => ReferenceEquals(addressed, array),
                _ => false
            };

            if (reads)
                return true;
        }

        return false;
    }

    private static bool RecoverAllocation(Instruction instruction)
    {
        // Call "SzArrayNew", result, typeof(T[]), length, ...
        if (!instruction.IsCall || instruction.Operands is not [StringLiteral { Value: var name }, LocalVariable result, TypeAnalysisContext type, { } length, ..]
            || !ArrayNewFunctions.Contains(name))
            return false;

        instruction.OpCode = OpCode.NewArr;
        instruction.SetOperands(result, type, length);

        if (result.Type is not SzArrayTypeAnalysisContext)
            result.Type = type;

        return true;
    }

    private static IOperand? ElementIndex(MemoryOperand memory, SzArrayTypeAnalysisContext arrayType, int pointerSize)
    {
        var elementSize = ElementSize(arrayType.ElementType, pointerSize);
        var offset = memory.Addend - ElementsOffset(pointerSize);

        if (offset < 0 || elementSize == 0 || offset % elementSize != 0)
            return null;

        if (memory.Index == null)
            return memory.Scale == 0 ? new Immediate(offset / elementSize) : null;

        return memory.Scale == elementSize && offset == 0 ? memory.Index : null;
    }

    private static long ElementSize(TypeAnalysisContext elementType, int pointerSize)
    {
        if (!elementType.IsValueType)
            return pointerSize;

        if (elementType.IsEnumType)
        {
            var underlying = elementType.EnumUnderlyingType;
            if (underlying != null && !ReferenceEquals(underlying, elementType))
                return ElementSize(underlying, pointerSize);
            return 4;
        }

        return elementType.FullName switch
        {
            "System.Boolean" or "System.Byte" or "System.SByte" => 1,
            "System.Int16" or "System.UInt16" or "System.Char" => 2,
            "System.Int32" or "System.UInt32" or "System.Single" => 4,
            "System.Int64" or "System.UInt64" or "System.Double" => 8,
            "System.IntPtr" or "System.UIntPtr" => pointerSize,
            _ => 0 // struct arrays are handled by the element-address path, which sizes them from metadata
        };
    }

    // Recovers &array[i] over struct arrays. Struct elements are never loaded outright, the compiler
    // computes their address via lea chains and calls through it. We solve the index as a linear function
    // of a local and demand an exact hit on the metadata stride, so a real load can't match by accident.
    private static void RecoverStructElementAddresses(MethodAnalysisContext method)
    {
        var pointerSize = method.AppContext.Binary.PointerSizeBytes;
        var cfg = method.ControlFlowGraph!;

        var definitions = SingleDefinitions(cfg);
        var uses = CollectUses(cfg);

        foreach (var instruction in cfg.Instructions)
        {
            if (instruction.IsCall)
            {
                for (var i = 1; i < instruction.Operands.Count; i++)
                {
                    if (MatchElementAddress(instruction.Operands[i], pointerSize, definitions) is { } inlined)
                        instruction.SetOperand(i, inlined);
                }

                continue;
            }

            // a Move from memory could be a load or a lifted lea, and only the uses tell them apart
            if (instruction is not { OpCode: OpCode.Move, Operands: [LocalVariable destination, MemoryOperand] })
                continue;

            if (definitions.TryGetValue(destination, out var single) && single == null)
                continue;

            if (!uses.TryGetValue(destination, out var destinationUses) || destinationUses.Count == 0
                || !destinationUses.All(u => u.Instruction.IsCall || IsMemoryBase(u.Instruction.Operands[u.OperandIndex], destination)))
                continue;

            if (MatchElementAddress(instruction.Operands[1], pointerSize, definitions) is { } address)
                instruction.SetOperand(1, address);
        }
    }

    private static AddressOf? MatchElementAddress(IOperand operand, int pointerSize, Dictionary<LocalVariable, Instruction?> definitions)
    {
        if (operand is not MemoryOperand memory
            || memory.Base is not LocalVariable { Type: SzArrayTypeAnalysisContext arrayType } array)
            return null;

        var elementType = arrayType.ElementType;
        if (!elementType.IsValueType || ElementSize(elementType, pointerSize) != 0)
            return null;

        var elementSize = MetadataElementSize(elementType, pointerSize);
        if (elementSize <= 0)
            return null;

        return StructElementIndex(memory, array, elementSize, pointerSize, definitions) is { } index
            ? new AddressOf(new ArrayAccess(array, index))
            : null;
    }

    private static bool IsMemoryBase(IOperand operand, LocalVariable local)
        => operand is MemoryOperand { Base: LocalVariable baseLocal } && ReferenceEquals(baseLocal, local);

    private static long MetadataElementSize(TypeAnalysisContext elementType, int pointerSize)
        => TypeSizes.UnboxedSize(elementType, pointerSize);

    private static IOperand? StructElementIndex(MemoryOperand memory, LocalVariable array, long elementSize, int pointerSize,
        Dictionary<LocalVariable, Instruction?> definitions)
    {
        var indexAffine = memory.Index is LocalVariable indexLocal
            ? ScaleBy(Evaluate(indexLocal, definitions, 0), Math.Max(memory.Scale, 1))
            : new Affine(null, 0, 0);

        if (Sum(indexAffine, new Affine(null, 0, memory.Addend)) is not { } address)
            return null;

        if (ReferenceEquals(address.Root, array))
            return null;

        var offset = address.Offset - ElementsOffset(pointerSize);

        if (address.Root != null)
            return address.Multiplier == elementSize && offset == 0 ? address.Root : null;

        return offset >= 0 && offset % elementSize == 0 ? new Immediate(offset / elementSize) : null;
    }

    // value = Multiplier * Root + Offset (a null Root means it's just a constant)
    private readonly record struct Affine(LocalVariable? Root, long Multiplier, long Offset);

    private static Affine? Evaluate(IOperand operand, Dictionary<LocalVariable, Instruction?> definitions, int depth)
    {
        if (depth > 8)
            return null;

        switch (operand)
        {
            case Immediate { Value: var value }:
                return new Affine(null, 0, value);

            case LocalVariable local:
            {
                if (!definitions.TryGetValue(local, out var definition) || definition == null)
                    return new Affine(local, 1, 0);

                return definition switch
                {
                    { OpCode: OpCode.Move, Operands: [_, MemoryOperand lea] } => EvaluateLea(lea, definitions, depth + 1),
                    { OpCode: OpCode.Move, Operands: [_, var source] } => Evaluate(source, definitions, depth + 1),
                    { OpCode: OpCode.Add, Operands: [_, var left, var right] } => Sum(Evaluate(left, definitions, depth + 1), Evaluate(right, definitions, depth + 1)),
                    { OpCode: OpCode.ShiftLeft, Operands: [_, var left, Immediate { Value: >= 0 and < 32 } shift] } => ScaleBy(Evaluate(left, definitions, depth + 1), 1L << (int)shift.Value),
                    { OpCode: OpCode.Multiply, Operands: [_, var left, Immediate factor] } => ScaleBy(Evaluate(left, definitions, depth + 1), factor.Value),
                    _ => new Affine(local, 1, 0)
                };
            }

            default:
                return null;
        }
    }

    private static Affine? EvaluateLea(MemoryOperand lea, Dictionary<LocalVariable, Instruction?> definitions, int depth)
    {
        var result = (Affine?)new Affine(null, 0, lea.Addend);

        if (lea.Base != null)
            result = Sum(result, Evaluate(lea.Base, definitions, depth));

        if (lea.Index != null)
            result = Sum(result, ScaleBy(Evaluate(lea.Index, definitions, depth), Math.Max(lea.Scale, 1)));

        return result;
    }

    private static Affine? Sum(Affine? left, Affine? right)
    {
        if (left is not { } l || right is not { } r)
            return null;

        if (l.Root != null && r.Root != null && !ReferenceEquals(l.Root, r.Root))
            return null;

        return new Affine(l.Root ?? r.Root, l.Multiplier + r.Multiplier, l.Offset + r.Offset);
    }

    private static Affine? ScaleBy(Affine? value, long factor)
        => value is { } affine ? new Affine(affine.Root, affine.Multiplier * factor, affine.Offset * factor) : null;

    // null means the local has more than one definition
    private static Dictionary<LocalVariable, Instruction?> SingleDefinitions(ISILControlFlowGraph cfg)
    {
        var definitions = new Dictionary<LocalVariable, Instruction?>();

        foreach (var instruction in cfg.Instructions)
            if (instruction.Destination is LocalVariable destination)
                definitions[destination] = definitions.ContainsKey(destination) ? null : instruction;

        return definitions;
    }

    private static Dictionary<LocalVariable, List<(Instruction Instruction, int OperandIndex)>> CollectUses(ISILControlFlowGraph cfg)
    {
        var uses = new Dictionary<LocalVariable, List<(Instruction, int)>>();

        foreach (var instruction in cfg.Instructions)
        {
            for (var i = 0; i < instruction.Operands.Count; i++)
            {
                var operand = instruction.Operands[i];

                // 仅跳过纯局部变量写目标 `dest = ...`；对于写内存 `[base + idx] = val`，
                // `base` 和 `idx` 都是被读取的地址操作数，必须计入使用！
                if (ReferenceEquals(operand, instruction.Destination) && operand is LocalVariable)
                    continue;

                foreach (var local in OperandLocals(operand))
                {
                    if (!uses.TryGetValue(local, out var sites))
                        uses[local] = sites = [];
                    sites.Add((instruction, i));
                }
            }
        }

        return uses;
    }

    private static IEnumerable<LocalVariable> OperandLocals(IOperand operand)
    {
        switch (operand)
        {
            case LocalVariable direct:
                yield return direct;
                break;
            case MemoryOperand memory:
                if (memory.Base is LocalVariable baseLocal)
                    yield return baseLocal;
                if (memory.Index is LocalVariable indexLocal)
                    yield return indexLocal;
                break;
            case AddressOf { Target: LocalVariable addressed }:
                yield return addressed;
                break;
        }
    }
}
