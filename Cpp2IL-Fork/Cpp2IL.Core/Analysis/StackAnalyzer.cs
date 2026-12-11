using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

public class StackAnalyzer
{
    [DebuggerDisplay("Size = {Size}")]
    private class StackState
    {
        public int Size;
        public StackState Copy() => new() { Size = this.Size };
    }

    // Recognises `lea frame, [rsp+k]` as a frame-pointer setup alongside the plain `mov frame, rsp` that
    // was already handled, and follows the resulting address through copies and constant displacements.
    // On by default; CPP2IL_FRAME_LEA=0 leaves only the plain copy form, which is what this pass used to
    // recognise. The flow-sensitivity below is not part of the switch - it is a fix on its own.
    private static readonly bool FrameAliases = Environment.GetEnvironmentVariable("CPP2IL_FRAME_LEA") != "0";

    private Dictionary<Block, StackState> _inComingState = [];
    private Dictionary<Block, StackState> _outGoingState = [];
    private Dictionary<Instruction, StackState> _instructionState = [];
    private readonly HashSet<Instruction> _stackRestoreInstructions = [];

    /// <summary>
    /// Max allowed count of blocks to visit (-1 for no limit).
    /// </summary>
    public static int MaxBlockVisitCount = 500000; //High enough to not be legitimately hit, but still give up if something loops infinitely.

    public static void Analyze(MethodAnalysisContext method)
    {
        var analyzer = new StackAnalyzer();

        var graph = method.ControlFlowGraph!;
        graph.RemoveUnreachableBlocks(); // Without this indirect jumps (in try catch i think) cause some weird stuff

        analyzer._inComingState = new Dictionary<Block, StackState> { { graph.EntryBlock, new StackState() } };

        analyzer.TraverseGraph(graph.EntryBlock, graph.ExitBlock);

        // 仅校验正常返回路径（排除 Throw / Interrupt 异常展开与 TailCall 块，这些路径按 ABI 不运行尾声恢复栈帧）。
        var unbalancedDelta = analyzer.FindUnbalancedNormalExit(graph);
        if (unbalancedDelta is { } delta && delta != 0)
        {
            var outText = delta < 0 ? "-" + (-delta).ToString("X") : delta.ToString("X");
            method.AddWarning($"Method ends with non empty stack ({outText}), the output could be wrong!");
        }

        analyzer.ResolveFrameAliases(graph);
        analyzer.CorrectOffsets(graph);
        ReplaceStackWithRegisters(method);
        ForwardStackAddressesBeforeSsa(graph);

        graph.RemoveNops();
        graph.RemoveEmptyBlocks();
    }

    private static bool IsNonReturningExitBlock(Block block)
    {
        if (block.BlockType is BlockType.Interrupt or BlockType.TailCall)
            return true;
        if (block.Instructions.Count > 0 && block.Instructions[^1].OpCode is OpCode.Throw or OpCode.Interrupt)
            return true;
        return false;
    }

    private int? FindUnbalancedNormalExit(ISILControlFlowGraph graph)
    {
        foreach (var pred in graph.ExitBlock.Predecessors)
        {
            if (IsNonReturningExitBlock(pred))
                continue;

            if (_outGoingState.TryGetValue(pred, out var state) && state.Size != 0)
                return state.Size;
        }

        return null;
    }

    // consider mov [reg], [stack pointer]
    // now we need to handle [reg] as if it were a stack pointer, forever.
    //
    // Flow-sensitive, because it has to be. An alias lives from the instruction that establishes it until
    // something else writes that register, and on x64 that "something else" is always the epilogue putting
    // the caller's frame pointer back. Asking flow-insensitively whether the register is ever written
    // again therefore answered yes for 19.451 of the 19.797 methods that set a frame pointer up at all,
    // and every frame-relative access in them stayed an unresolvable [untyped local + offset].
    private void ResolveFrameAliases(ISILControlFlowGraph graph)
    {
        // Register name -> distance of its value from the stack pointer AS IT WAS ON ENTRY. Measuring from
        // entry rather than from here is what makes the value survive the pushes and the frame allocation:
        // those move the stack pointer, not the alias.
        var incoming = new Dictionary<Block, Dictionary<string, int>>
        {
            { graph.EntryBlock, new Dictionary<string, int>() },
        };

        var pending = new Stack<Block>();
        pending.Push(graph.EntryBlock);
        var visits = 0;

        while (pending.Count > 0)
        {
            var block = pending.Pop();
            var state = new Dictionary<string, int>(incoming[block]);

            foreach (var instruction in block.Instructions)
                ApplyFrameAlias(instruction, state);

            if (MaxBlockVisitCount != -1 && ++visits > MaxBlockVisitCount)
                throw new DecompilerException($"Frame aliases not settling! ({visits} blocks already visited)");

            foreach (var successor in block.Successors)
            {
                if (!incoming.TryGetValue(successor, out var existing))
                {
                    incoming[successor] = new Dictionary<string, int>(state);
                    pending.Push(successor);
                    continue;
                }

                // A register is an alias at a join only if every path agrees it is, and agrees on where
                // the frame starts. The meet only ever drops entries, so this settles.
                var merged = existing.Where(e => state.TryGetValue(e.Key, out var mine) && mine == e.Value)
                    .ToDictionary(e => e.Key, e => e.Value);

                if (merged.Count == existing.Count)
                    continue;

                incoming[successor] = merged;
                pending.Push(successor);
            }
        }

        // Second walk, now that the entry state of every block is final: replay each block and rewrite the
        // frame-relative memory operands against the alias that is live exactly there.
        foreach (var block in graph.Blocks)
        {
            if (!incoming.TryGetValue(block, out var entryState))
                continue; // unreachable

            var state = new Dictionary<string, int>(entryState);

            foreach (var instruction in block.Instructions)
            {
                // Rewrite before applying the instruction: `mov rbp, [rbp+8]` reads through the old alias
                // and only then stops being one.
                if (_instructionState.TryGetValue(instruction, out var stackState))
                    for (var i = 0; i < instruction.Operands.Count; i++)
                    {
                        if (instruction.Operands[i] is not MemoryOperand { Index: null, Scale: 0, Base: Register frameBase } memory)
                            continue;

                        if (!state.TryGetValue(frameBase.Name, out var frameOffset))
                            continue;

                        // CorrectOffsets adds the stack state back, so hand it the value relative to the
                        // stack pointer here, not the entry-relative one this pass carries around.
                        instruction.SetOperand(i, new StackOffset((int)(frameOffset + memory.Addend - stackState.Size)));
                    }

                ApplyFrameAlias(instruction, state);
            }
        }
    }

    // One instruction's effect on the set of live frame aliases: it either establishes one, or it clobbers
    // the register it writes. ShiftStack has no destination and so leaves every alias intact - which is the
    // point of measuring them from the entry stack pointer.
    private void ApplyFrameAlias(Instruction instruction, Dictionary<string, int> state)
    {
        if (instruction.Destination is not Register written)
            return;

        if (FrameAliasDistance(instruction) is { } distance && _instructionState.TryGetValue(instruction, out var stackState))
        {
            state[written.Name] = stackState.Size + distance;
            return;
        }

        // A frame address stays a frame address across a plain copy and across a constant displacement.
        // The displacement case is not an optimisation: `lea rax, [rbp+30h]` arrives here as an Add,
        // because the lifter only keeps the address-of shape for leas measured from rsp itself.
        if (CarriedFrameOffset(instruction, state) is { } carried)
            state[written.Name] = carried;
        else
            state.Remove(written.Name);
    }

    private static int? CarriedFrameOffset(Instruction instruction, Dictionary<string, int> state)
    {
        if (!FrameAliases || instruction.Operands.Count < 2 || instruction.Operands[1] is not Register source)
            return null;

        if (!state.TryGetValue(source.Name, out var offset))
            return null;

        if (instruction.OpCode == OpCode.Move && instruction.Operands.Count == 2)
            return offset;

        if (instruction.Operands.Count == 3 && instruction.Operands[2] is Immediate shift)
            return instruction.OpCode switch
            {
                OpCode.Add => offset + (int)shift.Value,
                OpCode.Subtract => offset - (int)shift.Value,
                _ => null,
            };

        return null;
    }

    // How far the value this instruction writes sits from the stack pointer AS IT IS AT THIS INSTRUCTION,
    // or null if the instruction is not a frame-pointer setup at all.
    //
    // `mov rbp, rsp` copies the stack pointer itself. `lea rbp, [rsp+k]` - which the lifter hands over as
    // a move of the ADDRESS of a stack slot - puts a fixed distance from it into the register instead, and
    // that is what msvc emits whenever the frame is too big for the one-byte displacements a plain copy
    // would leave it needing. Both establish the same alias; only the constant differs. Recognising only
    // the first form left every access through the second as an unresolvable [untyped local + offset] -
    // measured as the single largest source of "Unmanaged memory load" markers in the whole output.
    private static bool IsStackPointerRegister(Register reg) => reg.Name is "rsp" or "SP";

    private static int? FrameAliasDistance(Instruction instruction) =>
        FrameAliases && instruction is { OpCode: OpCode.Move, Operands: [Register, AddressOf { Target: StackOffset slot }] }
            ? slot.Offset
            : instruction is { OpCode: OpCode.Move, Operands: [Register, Register src] } && IsStackPointerRegister(src)
                ? 0
                : null;

    private void CorrectOffsets(ISILControlFlowGraph graph)
    {
        foreach (var block in graph.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction is { OpCode: OpCode.ShiftStack } || _stackRestoreInstructions.Contains(instruction))
                {
                    // Nop the shift stack / frame-pointer stack restore instruction
                    instruction.OpCode = OpCode.Nop;
                    instruction.SetOperands();
                    continue;
                }

                int? state = null;

                // Correct offset for stack operands.
                for (var i = 0; i < instruction.Operands.Count; i++)
                {
                    var op = instruction.Operands[i];

                    var slot = op switch
                    {
                        StackOffset direct => direct,
                        AddressOf { Target: StackOffset addressed } => addressed,
                        _ => (StackOffset?)null
                    };

                    if (slot is { } offset)
                    {
                        // This can only be done before modifying any of the instruction operands,
                        // as doing so will make the dictionary lookup impossible.
                        state ??= _instructionState[instruction].Size;

                        var actual = new StackOffset(state.Value + offset.Offset);
                        instruction.SetOperand(i, op is AddressOf ? new AddressOf(actual) : actual);
                    }
                }
            }
        }
    }

    // Traverse the graph and calculate the stack state for each block and instruction
    private void TraverseGraph(Block initialBlock, Block exitBlock, int initialVisitedBlockCount = 0)
    {
        var incomingAliases = new Dictionary<Block, Dictionary<string, int>>
        {
            { initialBlock, new Dictionary<string, int>() }
        };

        var blockLevelState = new Stack<(Block, int)>();
        blockLevelState.Push((initialBlock, initialVisitedBlockCount));

        while (blockLevelState.Count > 0)
        {
            var (block, visitedBlockCount) = blockLevelState.Pop();

            // Copy current state
            var incomingState = _inComingState[block];
            var currentState = incomingState.Copy();
            var aliases = incomingAliases.TryGetValue(block, out var inAlias)
                ? new Dictionary<string, int>(inAlias)
                : new Dictionary<string, int>();

            // Process instructions
            foreach (var instruction in block.Instructions)
            {
                _instructionState[instruction] = currentState;

                if (instruction.OpCode == OpCode.ShiftStack)
                {
                    var offset = (int)((Immediate)instruction.Operands[0]).Value;
                    currentState = currentState.Copy();
                    currentState.Size += offset;
                }
                else if (instruction.Destination is Register destReg && IsStackPointerRegister(destReg))
                {
                    // ARM64 尾声帧指针恢复栈指针（如 `ADD SP, X29, #0` / `SUB SP, X29, #imm`）或动态 alloca 写回 SP
                    _stackRestoreInstructions.Add(instruction);
                    if (TryResolveStackRestoreOffset(instruction, aliases, out var restoredSize))
                    {
                        currentState = currentState.Copy();
                        currentState.Size = restoredSize;
                    }
                }
                else if (block.Instructions[^1] == instruction && block.BlockType == BlockType.TailCall)
                {
                    // Tail calls clear stack
                    currentState = currentState.Copy();
                    currentState.Size = 0;
                }
                else if (instruction.Destination is Register written)
                {
                    if (FrameAliasDistance(instruction) is { } distance)
                        aliases[written.Name] = currentState.Size + distance;
                    else if (CarriedFrameOffset(instruction, aliases) is { } carried)
                        aliases[written.Name] = carried;
                    else
                        aliases.Remove(written.Name);
                }
            }

            // Tail calls clear stack
            if (block.BlockType == BlockType.TailCall)
                currentState.Size = 0;

            _outGoingState[block] = currentState;

            visitedBlockCount++;

            if (MaxBlockVisitCount != -1 && visitedBlockCount > MaxBlockVisitCount)
                throw new DecompilerException($"Stack state not settling! ({visitedBlockCount} blocks already visited)");

            var isNonReturning = IsNonReturningExitBlock(block);

            // Visit successors
            foreach (var successor in block.Successors)
            {
                // Throw / Interrupt 块不参与 ExitBlock 栈深度汇总，避免无尾声异常路径冲垮正常返回栈平衡
                if (successor == exitBlock && isNonReturning)
                    continue;

                var stateChanged = false;
                if (_inComingState.TryGetValue(successor, out var existingState))
                {
                    if (existingState.Size != currentState.Size)
                    {
                        _inComingState[successor] = currentState.Copy();
                        stateChanged = true;
                    }
                }
                else
                {
                    _inComingState[successor] = currentState.Copy();
                    stateChanged = true;
                }

                var aliasChanged = false;
                if (!incomingAliases.TryGetValue(successor, out var existingAliases))
                {
                    incomingAliases[successor] = new Dictionary<string, int>(aliases);
                    aliasChanged = true;
                }
                else
                {
                    var merged = existingAliases
                        .Where(e => aliases.TryGetValue(e.Key, out var mine) && mine == e.Value)
                        .ToDictionary(e => e.Key, e => e.Value);
                    if (merged.Count != existingAliases.Count)
                    {
                        incomingAliases[successor] = merged;
                        aliasChanged = true;
                    }
                }

                if (stateChanged || aliasChanged)
                    blockLevelState.Push((successor, visitedBlockCount + 1));
            }
        }
    }

    private static bool TryResolveStackRestoreOffset(Instruction instruction, Dictionary<string, int> aliases, out int restoredSize)
    {
        restoredSize = 0;
        if (instruction.Operands.Count < 2 || instruction.Operands[1] is not Register src)
            return false;
        if (!aliases.TryGetValue(src.Name, out var baseEntryOffset))
            return false;

        if (instruction.OpCode == OpCode.Move && instruction.Operands.Count == 2)
        {
            restoredSize = baseEntryOffset;
            return true;
        }

        if (instruction.Operands.Count == 3 && instruction.Operands[2] is Immediate imm)
        {
            if (instruction.OpCode == OpCode.Add)
            {
                restoredSize = baseEntryOffset + (int)imm.Value;
                return true;
            }
            if (instruction.OpCode == OpCode.Subtract)
            {
                restoredSize = baseEntryOffset - (int)imm.Value;
                return true;
            }
        }

        return false;
    }

    private static void ReplaceStackWithRegisters(MethodAnalysisContext method)
    {
        var instructions = method.ControlFlowGraph!.Instructions;

        // Replace stack offset operands
        foreach (var instruction in instructions)
        {
            for (var i = 0; i < instruction.Operands.Count; i++)
            {
                var operand = instruction.Operands[i];

                if (operand is StackOffset offset)
                    instruction.SetOperand(i, new Register(null, NameForSlot(offset)));

                if (operand is AddressOf { Target: StackOffset addressed })
                    instruction.SetOperand(i, new AddressOf(new Register(null, NameForSlot(addressed))));
            }
        }

        // Replace params
        for (var i = 0; i < method.ParameterOperands.Count; i++)
        {
            var parameter = method.ParameterOperands[i];

            if (parameter is StackOffset offset)
                method.ParameterOperands[i] = new Register(null, NameForSlot(offset));
        }
    }

    private static string NameForSlot(StackOffset offset) => offset.Offset < 0 ? $"stack_-{-offset.Offset:X}" : $"stack_{offset.Offset:X}";

    /// <summary>
    /// Forwards <c>Move argReg, AddressOf(stackSlot)</c> directly into subsequent call operands across
    /// basic blocks BEFORE <see cref="SsaForm.Build"/> runs. On ARM64/Clang (-Os), address setup
    /// (<c>ADD X0, SP, #0x40</c>) is frequently scheduled BEFORE <c>FCSEL</c> diamonds and BEFORE the stores
    /// that populate the stack struct (<c>STR D1, [SP+0x40]; STR S0, [SP+0x48]</c>). Without cross-block
    /// forwarding, SSA snapshots <c>AddressOf</c> at the early <c>ADD</c> (binding an empty pre-store version)
    /// and <see cref="DeadCodeEliminator"/> deletes the real struct stores and all gameplay math feeding them.
    /// </summary>
    private static void ForwardStackAddressesBeforeSsa(ISILControlFlowGraph graph)
    {
        // Step 1: Forward dataflow (intersection meet across predecessors) mapping regName -> (StackReg, DefBlock, DefIdx)
        // Only single-origin agreements survive joins (exact same monotone pattern as ResolveFrameAliases).
        var incoming = new Dictionary<Block, Dictionary<string, (Register StackReg, Block DefBlock, int DefIdx)>>();
        incoming[graph.EntryBlock] = new Dictionary<string, (Register, Block, int)>(StringComparer.Ordinal);

        var pending = new Stack<Block>();
        pending.Push(graph.EntryBlock);
        var visits = 0;

        while (pending.Count > 0)
        {
            var block = pending.Pop();
            var state = new Dictionary<string, (Register StackReg, Block DefBlock, int DefIdx)>(incoming[block], StringComparer.Ordinal);

            for (var i = 0; i < block.Instructions.Count; i++)
                ApplyStackAddrTransfer(block, i, block.Instructions[i], state);

            if (MaxBlockVisitCount != -1 && ++visits > MaxBlockVisitCount)
                break;

            foreach (var succ in block.Successors)
            {
                if (!incoming.TryGetValue(succ, out var existing))
                {
                    incoming[succ] = new Dictionary<string, (Register, Block, int)>(state, StringComparer.Ordinal);
                    pending.Push(succ);
                    continue;
                }

                var merged = new Dictionary<string, (Register, Block, int)>(StringComparer.Ordinal);
                foreach (var kv in existing)
                {
                    if (state.TryGetValue(kv.Key, out var mine)
                        && kv.Value.StackReg.Name == mine.StackReg.Name
                        && ReferenceEquals(kv.Value.DefBlock, mine.DefBlock)
                        && kv.Value.DefIdx == mine.DefIdx)
                    {
                        merged[kv.Key] = kv.Value;
                    }
                }

                if (merged.Count == existing.Count)
                    continue;

                incoming[succ] = merged;
                pending.Push(succ);
            }
        }

        // Step 2: Replay every reachable block with converged entry state and forward into Call operands.
        var forwardedDefs = new HashSet<(Block Block, int Idx)>();
        var defRegBySite = new Dictionary<(Block Block, int Idx), string>();

        foreach (var block in graph.Blocks)
        {
            if (!incoming.TryGetValue(block, out var entryState))
                continue;

            var state = new Dictionary<string, (Register StackReg, Block DefBlock, int DefIdx)>(entryState, StringComparer.Ordinal);

            for (var i = 0; i < block.Instructions.Count; i++)
            {
                var ins = block.Instructions[i];

                if (ins.IsCall || ins.OpCode is OpCode.IndirectCall or OpCode.IndirectJump)
                {
                    var startOp = ins.OpCode is OpCode.Call or OpCode.IndirectCall ? 2 : 1;
                    for (var oi = startOp; oi < ins.Operands.Count; oi++)
                    {
                        if (ins.Operands[oi] is Register argReg
                            && argReg.Name != "X8"
                            && state.TryGetValue(argReg.Name, out var entry))
                        {
                            ins.SetOperand(oi, new AddressOf(entry.StackReg.Copy()));
                            var site = (entry.DefBlock, entry.DefIdx);
                            forwardedDefs.Add(site);
                            defRegBySite[site] = argReg.Name;
                        }
                    }
                }

                ApplyStackAddrTransfer(block, i, ins, state);
            }
        }

        // Step 3: Nop out each forwarded early `Move reg, AddressOf(stack_*)` if `reg` has NO remaining
        // reachable reads before being overwritten or clobbered by a call on every path forward.
        foreach (var site in forwardedDefs)
        {
            if (!defRegBySite.TryGetValue(site, out var regName))
                continue;

            if (!IsRegisterReadBeforeKill(site.Block, site.Idx + 1, regName))
            {
                var deadMove = site.Block.Instructions[site.Idx];
                deadMove.OpCode = OpCode.Nop;
                deadMove.SetOperands();
            }
        }
    }

    private static void ApplyStackAddrTransfer(
        Block block,
        int idx,
        Instruction ins,
        Dictionary<string, (Register StackReg, Block DefBlock, int DefIdx)> state)
    {
        if (ins.IsCall || ins.OpCode is OpCode.IndirectCall or OpCode.IndirectJump)
        {
            var toClear = new List<string>();
            foreach (var kv in state)
            {
                if (IsCallerSavedArgRegister(kv.Key))
                    toClear.Add(kv.Key);
            }
            foreach (var k in toClear)
                state.Remove(k);

            if (ins.Destination is Register callDst)
                state.Remove(callDst.Name);
            return;
        }

        if (ins.OpCode == OpCode.Move && ins.Operands is [Register dstReg, AddressOf { Target: Register stackReg }]
            && dstReg.Name != "X8"
            && stackReg.Name.StartsWith("stack_", StringComparison.Ordinal))
        {
            state[dstReg.Name] = (stackReg, block, idx);
            return;
        }

        if (ins.Destination is Register overwritten)
            state.Remove(overwritten.Name);
    }

    private static bool IsRegisterReadBeforeKill(Block startBlock, int startIdx, string regName)
    {
        var isCallerSaved = IsCallerSavedArgRegister(regName);
        var visited = new HashSet<Block>();
        var queue = new Queue<(Block Block, int StartIdx)>();
        queue.Enqueue((startBlock, startIdx));

        while (queue.Count > 0)
        {
            var (block, fromIdx) = queue.Dequeue();
            var killed = false;

            for (var i = fromIdx; i < block.Instructions.Count; i++)
            {
                var ins = block.Instructions[i];
                var dstIdx = ins.Destination is Register ? (ins.OpCode is OpCode.Call or OpCode.IndirectCall ? 1 : 0) : -1;

                for (var oi = 0; oi < ins.Operands.Count; oi++)
                {
                    if (oi == dstIdx)
                        continue;

                    var reads = ins.Operands[oi] switch
                    {
                        Register r => r.Name == regName,
                        MemoryOperand mem => (mem.Base is Register br && br.Name == regName)
                            || (mem.Index is Register ir && ir.Name == regName),
                        AddressOf { Target: Register ar } => ar.Name == regName,
                        _ => false,
                    };
                    if (reads)
                        return true;
                }

                if ((ins.Destination is Register d && d.Name == regName)
                    || (isCallerSaved && (ins.IsCall || ins.OpCode is OpCode.IndirectCall or OpCode.IndirectJump)))
                {
                    killed = true;
                    break;
                }
            }

            if (killed)
                continue;

            foreach (var succ in block.Successors)
            {
                if (visited.Add(succ))
                    queue.Enqueue((succ, 0));
            }
        }

        return false;
    }

    private static bool IsCallerSavedArgRegister(string? name) => name is
        "X0" or "X1" or "X2" or "X3" or "X4" or "X5" or "X6" or "X7"
        or "X9" or "X10" or "X11" or "X12" or "X13" or "X14" or "X15"
        or "rcx" or "rdx" or "r8" or "r9" or "rdi" or "rsi" or "rax";
}
