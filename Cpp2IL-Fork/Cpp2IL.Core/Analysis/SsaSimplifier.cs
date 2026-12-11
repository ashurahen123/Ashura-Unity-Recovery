using System.Collections.Generic;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Copy and constant propagation, performed while the graph is still in SSA form.
/// </summary>
public static class SsaSimplifier
{
    public static void Run(MethodAnalysisContext method) => Run(method.ControlFlowGraph!, method.ParameterLocals);

    public static void Run(ISILControlFlowGraph cfg, List<LocalVariable> parameterLocals)
    {
        // Never forward a local that has multiple definitions (e.g. rewritten hidden-return slot)
        // or whose address is taken (callee may write through the pointer after an initial zero-init).
        var defCounts = new Dictionary<LocalVariable, int>();
        var addressedLocals = new HashSet<LocalVariable>();
        // SsaForm's `_clobbering` splits an address-taken physical stack slot into multiple SSA versions
        // (e.g. `Move stack_-18_v1, DateTime.Now` followed by `DateTime.get_Ticks(&stack_-18_v2)`).
        // Forwarding/deleting `stack_-18_v1` drops the write that initializes the memory read via
        // `&stack_-18_v2` before CopyCoalescer can merge the two versions back into one local!
        var escapedStackSlotNumbers = new HashSet<int>();
        foreach (var block in cfg.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.Destination is LocalVariable defined)
                    defCounts[defined] = defCounts.TryGetValue(defined, out var c) ? c + 1 : 1;

                if (instruction.OpCode == OpCode.Move
                    && instruction.Operands.Count >= 1
                    && instruction.Operands[0] is FieldReference { Field.IsStatic: false, Local: { Type.IsValueType: true } mutatedStruct })
                {
                    addressedLocals.Add(mutatedStruct);
                    if (mutatedStruct.Register.Name?.StartsWith("stack_", System.StringComparison.Ordinal) == true)
                        escapedStackSlotNumbers.Add(mutatedStruct.Register.Number);
                }

                foreach (var op in instruction.Operands)
                {
                    if (op is AddressOf { Target: LocalVariable addressed })
                    {
                        addressedLocals.Add(addressed);
                        if (addressed.Register.Name?.StartsWith("stack_", System.StringComparison.Ordinal) == true)
                            escapedStackSlotNumbers.Add(addressed.Register.Number);
                    }
                    else if (op is AddressOf { Target: FieldReference { Field.IsStatic: false, Local: { Type.IsValueType: true } addressedFieldLocal } })
                    {
                        addressedLocals.Add(addressedFieldLocal);
                        if (addressedFieldLocal.Register.Name?.StartsWith("stack_", System.StringComparison.Ordinal) == true)
                            escapedStackSlotNumbers.Add(addressedFieldLocal.Register.Number);
                    }
                }
            }
        }

        // dest -> value for every forwardable copy/constant.
        var forwarded = new Dictionary<LocalVariable, IOperand>();

        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                if (instruction.OpCode == OpCode.Move
                    && instruction.Operands[0] is LocalVariable dest
                    && !parameterLocals.Contains(dest)
                    && !addressedLocals.Contains(dest)
                    && !escapedStackSlotNumbers.Contains(dest.Register.Number)
                    && defCounts.TryGetValue(dest, out var count) && count == 1
                    && IsForwardable(instruction.Operands[1]))
                    forwarded[dest] = instruction.Operands[1];

        if (forwarded.Count == 0)
            return;

        // Collapse copy chains (t1 := a; t2 := t1; ...) so each local maps straight to its final value.
        var resolved = new Dictionary<LocalVariable, IOperand>();
        foreach (var dest in forwarded.Keys)
            resolved[dest] = Resolve(dest, forwarded);

        // One global substitution of every use.
        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                ReplaceUses(instruction, resolved);

        // A forwarded local is dead now - unless a use could not take its value (a constant cannot be
        // a memory base/index, so such a use keeps the original local). Drop the defining Move only
        // once the local truly has no reads left; the leftover nops are cleared by SsaForm.Remove.
        var reads = CollectReadLocals(cfg);
        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                if (instruction.OpCode == OpCode.Move
                    && instruction.Operands[0] is LocalVariable dest
                    && forwarded.ContainsKey(dest)
                    && !reads.Contains(dest))
                {
                    instruction.OpCode = OpCode.Nop;
                    instruction.SetOperands();
                }
    }

    // Follows local-to-local copies to the end of the chain. The visited set guards against a cycle a
    // malformed graph could present; a well-formed SSA graph (definitions dominate uses) has none.
    private static IOperand Resolve(LocalVariable dest, Dictionary<LocalVariable, IOperand> forwarded)
    {
        var value = forwarded[dest];
        var visited = new HashSet<LocalVariable> { dest };

        while (value is LocalVariable next && forwarded.TryGetValue(next, out var nextValue) && visited.Add(next))
            value = nextValue;

        return value;
    }

    private static void ReplaceUses(Instruction instruction, Dictionary<LocalVariable, IOperand> resolved)
    {
        // The single definition position (a Move/Call destination local) must not be rewritten - only
        // reads are forwarded. In SSA the local being eliminated never appears as a use of itself, so
        // skipping just its own definition operand is sufficient.
        var destination = instruction.Destination;

        for (var i = 0; i < instruction.Operands.Count; i++)
        {
            switch (instruction.Operands[i])
            {
                case LocalVariable local when !ReferenceEquals(local, destination) && resolved.TryGetValue(local, out var value):
                    instruction.SetOperand(i, value);
                    break;

                // A memory base/index must stay an address-holding local, so only a local replacement
                // is substituted there; a constant is left in place (which keeps the source Move alive).
                case MemoryOperand memory:
                    if (memory.Base is LocalVariable baseLocal && resolved.TryGetValue(baseLocal, out var baseValue) && baseValue is LocalVariable baseReplacement)
                        memory.Base = baseReplacement;
                    if (memory.Index is LocalVariable indexLocal && resolved.TryGetValue(indexLocal, out var indexValue) && indexValue is LocalVariable indexReplacement)
                        memory.Index = indexReplacement;
                    instruction.SetOperand(i, memory); // MemoryOperand is a struct, write the copy back
                    break;

                // Same as a memory base: the object a field is read from must stay a local.
                case FieldReference { Local: { } fieldLocal } field when resolved.TryGetValue(fieldLocal, out var fieldValue) && fieldValue is LocalVariable fieldReplacement:
                    field.Local = fieldReplacement;
                    break;

                case AddressOf { Target: FieldReference { Local: { } addrFieldLocal } addrField } when resolved.TryGetValue(addrFieldLocal, out var addrFieldValue) && addrFieldValue is LocalVariable addrFieldReplacement:
                    addrField.Local = addrFieldReplacement;
                    break;

                case AddressOf { Target: ArrayAccess addrArr }:
                    if (resolved.TryGetValue(addrArr.Array, out var arrVal) && arrVal is LocalVariable arrRepl)
                        addrArr.Array = arrRepl;
                    if (addrArr.Index is LocalVariable arrIdx && resolved.TryGetValue(arrIdx, out var idxVal) && idxVal is LocalVariable or Immediate)
                        addrArr.Index = idxVal;
                    break;
            }
        }
    }

    // Every local read by some instruction. The single write position (a plain local destination) is
    // excluded; memory and field operands always contribute their address/object locals as reads.
    private static HashSet<LocalVariable> CollectReadLocals(ISILControlFlowGraph cfg)
    {
        var reads = new HashSet<LocalVariable>();

        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
            {
                var destination = instruction.Destination;

                foreach (var operand in instruction.Operands)
                {
                    switch (operand)
                    {
                        case LocalVariable local when !ReferenceEquals(local, destination):
                            reads.Add(local);
                            break;
                        case MemoryOperand memory:
                            if (memory.Base is LocalVariable baseLocal)
                                reads.Add(baseLocal);
                            if (memory.Index is LocalVariable indexLocal)
                                reads.Add(indexLocal);
                            break;
                        case FieldReference field when field.Local is { } fieldLocal:
                            reads.Add(fieldLocal);
                            break;
                        case AddressOf { Target: LocalVariable addrLocal }:
                            reads.Add(addrLocal);
                            break;
                        case AddressOf { Target: FieldReference { Local: { } addrFieldLocal } }:
                            reads.Add(addrFieldLocal);
                            break;
                        case AddressOf { Target: ArrayAccess addrArr }:
                            reads.Add(addrArr.Array);
                            if (addrArr.Index is LocalVariable addrIdx)
                                reads.Add(addrIdx);
                            break;
                        case ArrayAccess arr:
                            reads.Add(arr.Array);
                            if (arr.Index is LocalVariable arrIdx)
                                reads.Add(arrIdx);
                            break;
                        case ArrayLength arrLen:
                            reads.Add(arrLen.Array);
                            break;
                    }
                }
            }

        return reads;
    }

    // Pure values that are safe to duplicate across uses: other locals (copies) and constants. Memory
    // and field loads are excluded so a load is never re-executed; they are handled post-SSA instead.
    private static bool IsForwardable(IOperand value) =>
        value switch
        {
            LocalVariable => true,
            MemoryOperand or ArrayAccess => false,
            FieldReference => false,
            _ => true
        };
}
