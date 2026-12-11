using System.Collections.Generic;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Removes pure instructions whose result is never used. This eliminates, among other things, the
/// dead flag/temporary computations the x86 lifter emits eagerly for every comparison - a single
/// <c>cmp</c>/<c>test</c> produces all of CF/OF/SF/ZF/PF plus scratch temporaries, but the branch
/// that follows only consumes one of them.
///
/// Must run while the graph is still in SSA form (every local is assigned exactly once), so that a
/// global use count of zero is sufficient to prove a definition dead. Instructions are turned into
/// nops rather than spliced out; the structural cleanup happens later, out of SSA, where it is safe
/// for phi nodes.
/// </summary>
public static class DeadCodeEliminator
{
    public static void Run(MethodAnalysisContext method, bool preserveAddressedStackSubSlots = false)
        => Run(method.ControlFlowGraph!, preserveAddressedStackSubSlots);

    public static void Run(ISILControlFlowGraph cfg, bool preserveAddressedStackSubSlots = false)
    {
        // Before struct types are resolved, writes to sibling stack sub-slots inside an address-taken
        // stack struct (e.g. `stack_-4C` / `stack_-48` for `.y` / `.z` of `&stack_-50` passed to a call)
        // have no direct SSA uses yet. Protecting them until LocalVariables binds them to FieldReferences
        // prevents silently deleting real struct-initialization math (e.g. Vector3 Euler angles).
        var addressedStackOffsets = preserveAddressedStackSubSlots ? CollectAddressedStackOffsets(cfg) : null;

        // Even after struct typing, SsaForm's `_clobbering` creates a fresh SSA version (`stack_-18_v2`)
        // on `&stack_-18` whenever the slot is read afterwards. A preceding write to an earlier SSA version
        // of the EXACT SAME physical stack slot (`Move stack_-18_v1, SceneManager.GetActiveScene()` or
        // `Move stack_-20_v1, DateTime.Now`) initializes the memory read via `&stack_-18_v2` and will be
        // coalesced back together by CopyCoalescer.FindEscapedSlotGroups - so it must NOT be deleted here!
        var escapedStackSlotNumbers = CollectEscapedStackSlotNumbers(cfg);

        // Removing a dead definition can make its operands dead in turn, so iterate to a fixpoint.
        // This is monotonic (each pass only nops instructions) and therefore always terminates.
        var changed = true;
        while (changed)
        {
            changed = false;

            var useCounts = CountUses(cfg);

            foreach (var block in cfg.Blocks)
            {
                foreach (var instruction in block.Instructions)
                {
                    if (!IsRemovable(instruction.OpCode))
                        continue;

                    // Only definitions of a register local are candidates. Stores have a memory or
                    // field destination (Destination is not a local) and are never dead.
                    if (instruction.Destination is not LocalVariable destination)
                        continue;

                    if (useCounts.TryGetValue(destination, out var count) && count > 0)
                        continue;

                    if (addressedStackOffsets != null && IsInsideAddressedStackStruct(destination, addressedStackOffsets))
                        continue;

                    if (instruction.OpCode != OpCode.Phi
                        && escapedStackSlotNumbers != null
                        && escapedStackSlotNumbers.Contains(destination.Register.Number))
                        continue;

                    instruction.OpCode = OpCode.Nop;
                    instruction.SetOperands();
                    changed = true;
                }
            }
        }
    }

    private static HashSet<int>? CollectEscapedStackSlotNumbers(ISILControlFlowGraph cfg)
    {
        HashSet<int>? slots = null;
        foreach (var block in cfg.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                foreach (var operand in instruction.Operands)
                {
                    LocalVariable? addressed = operand switch
                    {
                        AddressOf { Target: LocalVariable lv } => lv,
                        AddressOf { Target: FieldReference { Field.IsStatic: false, Local: { } flv } } => flv,
                        _ => null,
                    };

                    if (addressed != null && TryParseStackOffset(addressed.Register.Name, out _))
                    {
                        slots ??= [];
                        slots.Add(addressed.Register.Number);
                    }
                }
            }
        }
        return slots;
    }

    private static List<long>? CollectAddressedStackOffsets(ISILControlFlowGraph cfg)
    {
        HashSet<long>? offsets = null;
        foreach (var block in cfg.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                foreach (var operand in instruction.Operands)
                {
                    if (operand is AddressOf { Target: LocalVariable addressed }
                        && TryParseStackOffset(addressed.Register.Name, out var off))
                    {
                        offsets ??= [];
                        offsets.Add(off);
                    }
                }
            }
        }
        return offsets == null ? null : new List<long>(offsets);
    }

    private static bool IsInsideAddressedStackStruct(LocalVariable local, List<long> addressedOffsets)
    {
        if (!TryParseStackOffset(local.Register.Name, out var slotOff))
            return false;

        foreach (var baseOff in addressedOffsets)
        {
            var rel = slotOff - baseOff;
            if (rel > 0 && rel < 64)
                return true;
        }
        return false;
    }

    internal static bool TryParseStackOffset(string? regName, out long offset)
    {
        offset = 0;
        if (string.IsNullOrEmpty(regName) || !regName!.StartsWith("stack_", System.StringComparison.Ordinal))
            return false;

        var span = regName.Substring("stack_".Length);
        var neg = span.StartsWith("-", System.StringComparison.Ordinal);
        if (neg)
            span = span.Substring(1);

        var under = span.IndexOf('_');
        if (under >= 0)
            span = span.Substring(0, under);

        if (!long.TryParse(span, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var mag))
            return false;

        offset = neg ? -mag : mag;
        return true;
    }

    private static Dictionary<LocalVariable, int> CountUses(ISILControlFlowGraph cfg)
    {
        var counts = new Dictionary<LocalVariable, int>();

        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                foreach (var used in UsedLocals(instruction))
                    counts[used] = counts.TryGetValue(used, out var c) ? c + 1 : 1;

        return counts;
    }

    /// <summary>
    /// Every local read by the instruction. The single write position - a plain local destination -
    /// is excluded. Memory and field operands always contribute their address/object locals as
    /// reads, even when they are the destination of a store.
    /// </summary>
    private static IEnumerable<LocalVariable> UsedLocals(Instruction instruction)
    {
        var destination = instruction.Destination as LocalVariable;

        foreach (var operand in instruction.Operands)
        {
            switch (operand)
            {
                case LocalVariable local when !ReferenceEquals(local, destination):
                    yield return local;
                    break;
                case MemoryOperand memory:
                    if (memory.Base is LocalVariable baseLocal)
                        yield return baseLocal;
                    if (memory.Index is LocalVariable indexLocal)
                        yield return indexLocal;
                    break;
                // A static field access doesn't read the storage pointer it was resolved from, so that
                // pointer (and the class load feeding it) is free to die.
                case FieldReference { Field.IsStatic: false, Local: { } fieldLocal }:
                    yield return fieldLocal;
                    break;
                // Handing out a slot's address is a read of it as far as we can tell, whatever the callee then does with it.
                case AddressOf { Target: LocalVariable addressed }:
                    yield return addressed;
                    break;
                case AddressOf { Target: FieldReference { Field.IsStatic: false, Local: { } addressedFieldLocal } }:
                    yield return addressedFieldLocal;
                    break;
                case AddressOf { Target: ArrayAccess addressedElement }:
                    foreach (var used in ArrayAccessLocals(addressedElement))
                        yield return used;
                    break;
                case ArrayAccess access:
                    foreach (var used in ArrayAccessLocals(access))
                        yield return used;
                    break;
                case ArrayLength { Array: { } lengthArray }:
                    yield return lengthArray;
                    break;
            }
        }
    }

    private static IEnumerable<LocalVariable> ArrayAccessLocals(ArrayAccess access)
    {
        yield return access.Array;

        if (access.Index is LocalVariable index)
            yield return index;
    }

    /// <summary>
    /// Opcodes with no side effects, so removing a never-read result is safe. Calls, stores,
    /// returns and branches are intentionally excluded.
    /// </summary>
    private static bool IsRemovable(OpCode opCode) =>
        opCode switch
        {
            OpCode.Move or OpCode.Phi or OpCode.Pack
                or OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide or OpCode.Modulo
                or OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.ShiftRightUnsigned
                or OpCode.And or OpCode.Or or OpCode.Xor
                or OpCode.FloatTruncate or OpCode.FloatFraction or OpCode.FloatFloor or OpCode.FloatCeiling or OpCode.FloatSquareRoot or OpCode.ArmFloatToSigned
                or OpCode.Not or OpCode.Negate => true,
            >= OpCode.CheckEqual and <= OpCode.CheckLessOrEqual => true,
            _ => false
        };
}
