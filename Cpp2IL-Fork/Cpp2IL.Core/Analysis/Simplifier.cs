using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Post-SSA copy/constant cleanup. The bulk of copy and constant propagation is done earlier, in SSA,
/// by <see cref="SsaSimplifier"/>; this pass mops up the copies that <em>destroying</em> SSA leaves
/// behind - each phi is lowered to a <c>Move</c> on every incoming edge, so the phi's result becomes a
/// single local with one definition per predecessor.
///
/// Those multiple definitions mean a value is no longer single-assignment: at the join the definitions
/// merge, and which one reaches a use is path-dependent. So unlike <see cref="SsaSimplifier"/>, this
/// pass cannot blindly forward a definition - it walks the CFG and refuses to carry a multiply-defined
/// local's value across the join its other definitions merge at (where the phi used to be).
/// </summary>
public static class Simplifier
{
    public static void Simplify(MethodAnalysisContext method)
    {
        new SimplifierContext(method).Process();
    }

    private readonly ref struct SimplifierContext(MethodAnalysisContext method)
    {
        private readonly Dictionary<Block, Dictionary<Instruction, OperandList>> _sourceCache = [];
        private readonly MethodAnalysisContext _method = method;
        private readonly ISILControlFlowGraph _graph = method.ControlFlowGraph!;

        public void Process()
        {
            PopulateSourceCache();

            InlineLocals();

            // Repeat until no change
            while (InlineConstantsSinglePass()) ;

            // More locals can now be inlined
            InlineLocals();

            _graph.RemoveNops();
            _graph.RemoveEmptyBlocks();
        }

        private void PopulateSourceCache()
        {
            #if NET5_0_OR_GREATER
            _sourceCache.EnsureCapacity(_graph.Blocks.Count);
            #endif

            foreach (var block in _graph.Blocks)
            {
                var sourceCache = new Dictionary<Instruction, OperandList>(block.Instructions.Count);
                foreach (var instruction in block.Instructions)
                {
                    sourceCache[instruction] = instruction.Sources;
                }

                _sourceCache[block] = sourceCache;
            }
        }

        private void UpdateSourceCache(Block block, Instruction instruction)
        {
            _sourceCache[block][instruction] = instruction.Operands;
        }

        private bool InlineConstantsSinglePass()
        {
            var changed = false;
            var definitionCounts = CountDefinitions();
            var protectedLocals = CollectProtectedLocals();

            var visited = new HashSet<Block>();
            var queue = new Queue<Block>(_graph.Blocks.Count);

#if NET5_0_OR_GREATER
            visited.EnsureCapacity(_graph.Blocks.Count);
#endif

            queue.Enqueue(_graph.EntryBlock);
            visited.Add(_graph.EntryBlock);

            while (queue.Count > 0)
            {
                var block = queue.Dequeue();

                for (var i = 0; i < block.Instructions.Count; i++)
                {
                    var instruction = block.Instructions[i];

                    // If it's move and it moves something to local, replace and remove it
                    if (instruction.OpCode == OpCode.Move && instruction.Operands[0] is LocalVariable local)
                    {
                        if (protectedLocals.Contains(local))
                            continue;

                        if (IsLocalUsedAfterInstruction(block, i + 1, local, out var usedByMemory))
                        {
                            // This can't be inlined into memory operand
                            if (usedByMemory) continue;

                            var rhs = instruction.Operands[1];
                            var rhsDeps = CollectOperandLocals(rhs);
                            var rhsReadsMemoryOrArray = ReadsMutableState(rhs);
                            var rhsField = rhs as FieldReference;

                            // A local with several definitions is not in SSA form, so its value at a join
                            // depends on the path taken; don't carry this definition across that join.
                            // Likewise, never carry a raw memory/array load or an operand depending on a
                            // multiply-defined local across a join (such as a loop header).
                            var stopAtJoins = (definitionCounts.TryGetValue(local, out var defs) && defs > 1)
                                || rhsReadsMemoryOrArray
                                || rhsDeps.Any(dep => definitionCounts.TryGetValue(dep, out var depDefs) && depDefs > 1);

                            // Replace local
                            ReplaceLocalsUntilReassignment(block, i + 1, local, rhs, stopAtJoins, rhsDeps, rhsReadsMemoryOrArray, rhsField);

                            // Only drop the defining move once the local has no remaining uses; if the
                            // replacement stopped at a join or side-effect barrier, the local is still live so the move stays.
                            if (IsLocalUsedAfterInstruction(block, i + 1, local, out _))
                                continue;

                            // Change that move to nop
                            instruction.OpCode = OpCode.Nop;
                            instruction.SetOperands();
                            UpdateSourceCache(block, instruction);

                            changed = true;
                        }
                    }
                }

                foreach (var successor in block.Successors)
                {
                    if (visited.Add(successor))
                        queue.Enqueue(successor);
                }
            }

            return changed;
        }

        private void InlineLocals()
        {
            var definitionCounts = CountDefinitions();
            var protectedLocals = CollectProtectedLocals();

            var visited = new HashSet<Block>();
            var queue = new Queue<Block>(_method.ControlFlowGraph!.Blocks.Count);

#if NET5_0_OR_GREATER
            visited.EnsureCapacity(_graph.Blocks.Count);
#endif

            queue.Enqueue(_graph.EntryBlock);
            visited.Add(_graph.EntryBlock);

            while (queue.Count > 0)
            {
                var block = queue.Dequeue();

                for (var i = 0; i < block.Instructions.Count; i++)
                {
                    var instruction = block.Instructions[i];

                    // If it's move and it moves local to local, replace and remove it
                    if (instruction is { OpCode: OpCode.Move, Operands: [LocalVariable local, LocalVariable source] })
                    {
                        // Never copy-propagate a local whose address is taken or a value-type struct whose
                        // fields are mutated in place (mutating a copy must not mutate the source!), nor
                        // across mismatched types (e.g. Vector3 vs Single).
                        if (protectedLocals.Contains(local))
                            continue;
                        if (local.Type != null && source.Type != null && !ReferenceEquals(local.Type, source.Type))
                            continue;

                        // A local with several definitions is not in SSA form, so its value at a join
                        // depends on the path taken; don't carry this definition across that join.
                        var sourceDeps = new HashSet<LocalVariable> { source };
                        var stopAtJoins = (definitionCounts.TryGetValue(local, out var defs) && defs > 1)
                            || (definitionCounts.TryGetValue(source, out var srcDefs) && srcDefs > 1);

                        // Replace local with source
                        ReplaceLocalsUntilReassignment(block, i + 1, local, source, stopAtJoins, sourceDeps, rhsReadsMemoryOrArray: false, rhsField: null);

                        // If the replacement stopped at a join merging another definition, the local is
                        // still live there - keep its defining move rather than dropping the value on this path.
                        if (IsLocalUsedAfterInstruction(block, i + 1, local, out _))
                            continue;

                        if (!_method.ParameterLocals.Contains(local))
                            _method.Locals.Remove(local);

                        // Change that move to nop
                        instruction.OpCode = OpCode.Nop;
                        instruction.SetOperands();
                        UpdateSourceCache(block, instruction);
                    }
                }

                foreach (var successor in block.Successors)
                {
                    if (visited.Add(successor))
                        queue.Enqueue(successor);
                }
            }
        }

        private HashSet<LocalVariable> CollectProtectedLocals()
        {
            var protectedLocals = new HashSet<LocalVariable>();

            foreach (var block in _graph.Blocks)
            {
                foreach (var instruction in block.Instructions)
                {
                    if (instruction.OpCode == OpCode.Move
                        && instruction.Operands.Count >= 1
                        && instruction.Operands[0] is FieldReference { Field.IsStatic: false, Local: { Type.IsValueType: true } mutatedStruct })
                    {
                        protectedLocals.Add(mutatedStruct);
                    }

                    foreach (var operand in instruction.Operands)
                    {
                        if (operand is AddressOf { Target: LocalVariable addressed })
                            protectedLocals.Add(addressed);
                        else if (operand is AddressOf { Target: FieldReference { Field.IsStatic: false, Local: { Type.IsValueType: true } addrStruct } })
                            protectedLocals.Add(addrStruct);
                    }
                }
            }

            return protectedLocals;
        }

        // Counts how many instructions define each local. A local with more than one definition is not in
        // SSA form: at a control-flow join its value depends on which predecessor was taken, so none of its
        // definitions may be propagated across that join - a phi would be needed there instead.
        private Dictionary<LocalVariable, int> CountDefinitions()
        {
            var counts = new Dictionary<LocalVariable, int>();

            foreach (var instruction in _graph.Blocks.SelectMany(block => block.Instructions))
            {
                if (instruction.Destination is LocalVariable local)
                    counts[local] = counts.TryGetValue(local, out var count) ? count + 1 : 1;
            }

            return counts;
        }

        private static bool ReadsMutableState(IOperand operand) =>
            operand is MemoryOperand or FieldReference or ArrayAccess;

        private static HashSet<LocalVariable> CollectOperandLocals(IOperand operand)
        {
            var locals = new HashSet<LocalVariable>();
            switch (operand)
            {
                case LocalVariable lv:
                    locals.Add(lv);
                    break;
                case MemoryOperand mem:
                    if (mem.Base is LocalVariable b) locals.Add(b);
                    if (mem.Index is LocalVariable idx) locals.Add(idx);
                    break;
                case FieldReference { Local: { } fl }:
                    locals.Add(fl);
                    break;
                case ArrayAccess arr:
                    locals.Add(arr.Array);
                    if (arr.Index is LocalVariable ai) locals.Add(ai);
                    break;
                case ArrayLength len:
                    locals.Add(len.Array);
                    break;
                case AddressOf { Target: LocalVariable al }:
                    locals.Add(al);
                    break;
                case AddressOf { Target: FieldReference { Local: { } afl } }:
                    locals.Add(afl);
                    break;
                case AddressOf { Target: ArrayAccess aa }:
                    locals.Add(aa.Array);
                    if (aa.Index is LocalVariable aai) locals.Add(aai);
                    break;
            }
            return locals;
        }

        private static bool IsMemoryMutatingInstruction(Instruction instruction) =>
            instruction.IsCall
            || instruction.OpCode is OpCode.IndirectCall or OpCode.IndirectJump
            || (instruction.OpCode == OpCode.Move && instruction.Operands.Count > 0 && instruction.Operands[0] is not LocalVariable);

        private static bool TakesAddressOfAny(Instruction instruction, HashSet<LocalVariable> deps)
        {
            if (deps.Count == 0)
                return false;

            foreach (var op in instruction.Operands)
            {
                if (op is AddressOf { Target: LocalVariable al } && deps.Contains(al))
                    return true;
                if (op is AddressOf { Target: FieldReference { Local: { } afl } } && deps.Contains(afl))
                    return true;
            }
            return false;
        }

        private static bool WritesSameField(Instruction instruction, FieldReference? rhsField) =>
            rhsField != null
            && instruction.OpCode == OpCode.Move
            && instruction.Operands.Count > 0
            && instruction.Operands[0] is FieldReference written
            && ReferenceEquals(written.Field, rhsField.Field)
            && written.Offset == rhsField.Offset;

        private void ReplaceLocalsUntilReassignment(Block startBlock, int startIndex, LocalVariable local,
            IOperand replacement, bool stopAtJoins, HashSet<LocalVariable> rhsDeps, bool rhsReadsMemoryOrArray, FieldReference? rhsField)
        {
            var visited = new HashSet<Block>();
            var remaining = new Stack<(Block, int)>(_graph.Blocks.Count);

#if NET5_0_OR_GREATER
            visited.EnsureCapacity(_graph.Blocks.Count);
#endif

            visited.Add(startBlock);
            remaining.Push((startBlock, startIndex));

            while (remaining.Count > 0)
            {
                var (currentBlock, index) = remaining.Pop();
                var stopped = false;

                // Process instructions starting at the given index
                for (var i = index; i < currentBlock.Instructions.Count; i++)
                {
                    var instruction = currentBlock.Instructions[i];
                    var destLocal = instruction.Destination as LocalVariable;
                    var destIndex = destLocal != null
                        ? (instruction.OpCode is OpCode.Call or OpCode.IndirectCall ? 1 : 0)
                        : -1;

                    // Replace read operands BEFORE checking whether this instruction redefines local/rhsDeps
                    // or mutates memory (reads of an instruction execute before its write/side-effect).
                    for (var j = 0; j < instruction.Operands.Count; j++)
                    {
                        if (j == destIndex)
                            continue;

                        var operand = instruction.Operands[j];

                        if (operand is LocalVariable usedLocal && usedLocal == local)
                        {
                            instruction.SetOperand(j, replacement);
                            UpdateSourceCache(currentBlock, instruction);
                        }

                        // A memory operand's base/index holds an address, so only a local replacement may
                        // be substituted there (copy propagation). A constant/value replacement is left in
                        // place - the caller sees the local is still used and keeps its defining move.
                        else if (operand is MemoryOperand memory && replacement is LocalVariable)
                        {
                            if (memory.Base is LocalVariable baseLocal && baseLocal == local)
                                memory.Base = replacement;

                            if (memory.Index is LocalVariable indexLocal && indexLocal == local)
                                memory.Index = replacement;

                            instruction.SetOperand(j, memory);
                            UpdateSourceCache(currentBlock, instruction);
                        }

                        // The object a field is accessed on is an address just like a memory base.
                        else if (operand is FieldReference field && replacement is LocalVariable fieldReplacement &&
                                 field.Local == local)
                        {
                            field.Local = fieldReplacement;
                        }
                        else if (operand is AddressOf { Target: FieldReference addrField } && replacement is LocalVariable addrFieldReplacement &&
                                 addrField.Local == local)
                        {
                            addrField.Local = addrFieldReplacement;
                        }
                    }

                    // Stop on this branch when local or any dependency inside replacement is reassigned,
                    // when a raw memory/array load crosses a call or store, or when the same field is written.
                    if ((destLocal != null && (destLocal == local || rhsDeps.Contains(destLocal)))
                        || (rhsReadsMemoryOrArray && IsMemoryMutatingInstruction(instruction))
                        || WritesSameField(instruction, rhsField)
                        || TakesAddressOfAny(instruction, rhsDeps))
                    {
                        stopped = true;
                        break;
                    }
                }

                if (stopped)
                    continue;

                // Process successors
                foreach (var successor in currentBlock.Successors)
                {
                    // A join merges this local's other definitions, so for a non-SSA (multiply-defined)
                    // local the replacement must not flow past it - the value there is path-dependent.
                    if (stopAtJoins && successor.Predecessors.Count > 1)
                        continue;

                    if (visited.Add(successor))
                        remaining.Push((successor, 0));
                }
            }
        }

        private bool IsLocalUsedAfterInstruction(Block startBlock, int startIndex, LocalVariable local, out bool usedByMemory)
        {
            var visited = new HashSet<Block>();
            var remaining = new Stack<(Block, int)>(_graph.Blocks.Count);

#if NET5_0_OR_GREATER
            visited.EnsureCapacity(_graph.Blocks.Count);
#endif

            visited.Add(startBlock);
            remaining.Push((startBlock, startIndex));

            usedByMemory = false;

            while (remaining.Count > 0)
            {
                var (currentBlock, index) = remaining.Pop();

                var blockSources = _sourceCache[currentBlock];

                // Process instructions
                for (var i = index; i < currentBlock.Instructions.Count; i++)
                {
                    var instruction = currentBlock.Instructions[i];
                    var sources = blockSources[instruction];

                    // Direct usage check
                    if (sources.Contains(local))
                        return true;

                    // A field access reads the object it is on, whether the field is being read or written,
                    // so the destination has to be considered too - a store is not in Sources.
                    foreach (var operand in instruction.Operands)
                    {
                        if (operand is FieldReference field && field.Local == local)
                        {
                            usedByMemory = true;
                            return true;
                        }

                        // Likewise, an array element or length reads the array, and taking a slot's address reads it
                        // however the callee uses it - none of which are in Sources when they sit in a destination position.
                        if (operand is ArrayAccess array && (array.Array == local || array.Index == local as IOperand))
                        {
                            usedByMemory = true;
                            return true;
                        }

                        if (operand is ArrayLength length && length.Array == local)
                        {
                            usedByMemory = true;
                            return true;
                        }

                        if (operand is AddressOf { Target: LocalVariable addressed } && addressed == local)
                        {
                            usedByMemory = true;
                            return true;
                        }

                        if (operand is AddressOf { Target: FieldReference { Local: { } addrFieldLocal } } && addrFieldLocal == local)
                        {
                            usedByMemory = true;
                            return true;
                        }

                        if (operand is AddressOf { Target: ArrayAccess addrArray } && (addrArray.Array == local || addrArray.Index == local as IOperand))
                        {
                            usedByMemory = true;
                            return true;
                        }
                    }

                    // Used in memory operand
                    foreach (var source in sources)
                    {
                        if (source is MemoryOperand memory)
                        {
                            if (memory.Base is LocalVariable memLocal && memLocal == local)
                            {
                                usedByMemory = true;
                                return true;
                            }

                            if (memory.Index is LocalVariable memLocal2 && memLocal2 == local)
                            {
                                usedByMemory = true;
                                return true;
                            }
                        }
                    }
                }

                // Process successors
                foreach (var successor in currentBlock.Successors)
                {
                    if (visited.Add(successor))
                        remaining.Push((successor, 0));
                }
            }

            return false;
        }
    }
}
