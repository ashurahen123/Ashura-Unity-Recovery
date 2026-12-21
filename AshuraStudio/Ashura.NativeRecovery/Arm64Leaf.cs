using System.Buffers.Binary;

namespace Ashura.NativeRecovery;

// Reconstruct bounded, acyclic scalar methods. Each branch retains its incoming register values.
public static class Arm64Leaf
{
    public static string Lift(byte[] code, string returnType, int argumentCount, ulong address = 0, Func<ulong, ManagedCall?>? resolve = null)
        => Lift(code, returnType, argumentCount, address, resolve, null);

    public static string Lift(byte[] code, string returnType, int argumentCount, ulong address, Func<ulong, ManagedCall?>? resolve,
        IReadOnlyDictionary<int, InstanceField>? instanceFields, Arm64Image? image = null)
    {
        var arguments = Enumerable.Range(0, argumentCount).Select(i => $"arg{i}").ToArray();
        string args = string.Join(", ", arguments.Select(name => $"{returnType} {name}"));
        return $"public {(instanceFields == null ? "static " : "")}{returnType} Invoke({args})\n" + LiftBody(code, returnType, arguments, address, resolve, instanceFields, image);
    }

    public static string LiftBody(byte[] code, string returnType, IReadOnlyList<string> arguments, ulong address = 0, Func<ulong, ManagedCall?>? resolve = null)
        => LiftBody(code, returnType, arguments, address, resolve, null);

    public static string LiftBody(byte[] code, string returnType, IReadOnlyList<string> arguments, ulong address, Func<ulong, ManagedCall?>? resolve,
        IReadOnlyDictionary<int, InstanceField>? instanceFields, Arm64Image? image = null)
    {
        if (returnType == "bool")
            return Arm64BooleanField.LiftBody(code, arguments, instanceFields);
        if (returnType == "float" && instanceFields != null && image != null)
            return Arm64InstanceFloat.Lift(code, arguments, address, instanceFields, image);
        if (returnType is "float" or "double")
            return Arm64FloatingPoint.LiftBody(code, returnType, arguments);
        var usedNames = arguments.Select(name => name.TrimStart('@')).ToHashSet(StringComparer.Ordinal);
        var unspecifiedUpper = new bool[31];
        var registers = new string?[31];
        var registerTypes = new string?[31];
        var lines = new List<string>();
        int firstArg = instanceFields == null ? 0 : 1;
        if (instanceFields != null) registers[0] = "this";
        for (int i = 0; i < arguments.Count; i++)
        {
            registers[firstArg + i] = arguments[i];
            unspecifiedUpper[firstArg + i] = true;
            registerTypes[firstArg + i] = returnType;
        }
        // Shared tails may be emitted on both branches. Keep the generated source proportional to the input.
        int expansionLimit = Math.Min(16384, code.Length / 4 * 3 + 16);
        int emitted = 0, suffix = 0;
        EmitPath(0, 1, registers, registerTypes, unspecifiedUpper, null, null);
        return "{\n" + string.Join("\n", lines) + "\n}";

        void EmitPath(int start, int depth, string?[] values, string?[] types, bool[] upperUnknown,
            Comparison? comparison, (int First, int? Second)? savedPair)
        {
            if (depth > 32) throw new NotSupportedException("Too many nested native branches.");
            void Emit(string line) => lines.Add(new string(' ', depth * 4) + line);
            for (int offset = start; offset < code.Length; offset += 4)
            {
                if (++emitted > expansionLimit) throw new NotSupportedException("Expanded method exceeds the instruction limit.");
                uint word = BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(offset));
                int rd = (int)(word & 31), rn = (int)(word >> 5 & 31), rm = (int)(word >> 16 & 31);
                string type = (word >> 31) != 0 ? "ulong" : "uint";
                string Read(int reg, string asType)
                {
                    if (reg == 31) return $"({asType})0";
                    var value = values[reg] ?? throw new InvalidDataException($"Unknown input register {reg} at +0x{offset:x}.");
                    if (value == "this") throw new NotSupportedException("Receiver used as a scalar.");
                    if (types[reg] == asType) return value;
                    if (upperUnknown[reg] && types[reg] is ("int" or "uint") && asType is ("long" or "ulong"))
                        throw new NotSupportedException("The upper bits of a 32-bit input register are unspecified.");
                    // A write to a W register clears the upper half of its X register.
                    if (types[reg] == "int" && asType is ("long" or "ulong"))
                        return $"unchecked(({asType})(uint)({value}))";
                    return $"unchecked(({asType})({value}))";
                }
                string expression;
                if (word == 0xd65f03c0)
                {
                    if (savedPair != null) throw new NotSupportedException("Unbalanced register save.");
                    if (values[0] == null) throw new InvalidDataException("Return register is undefined.");
                    Emit($"return {Read(0, returnType)};");
                    return;
                }
                if (Arm64Branch.Decode(word, offset) is { } branch)
                {
                    if (branch.Target <= offset || branch.Target >= code.Length)
                        throw new NotSupportedException("Branch does not stay within forward method code.");
                    if (branch.Test == BranchTest.Always)
                    {
                        offset = branch.Target - 4;
                        continue;
                    }
                    string op = (word & (1u << 24)) == 0 ? "==" : "!=";
                    int bit = (int)(((word >> 31) << 5) | ((word >> 19) & 31));
                    string condition = branch.Test switch
                    {
                        BranchTest.Flags when comparison is { } flags => flags.Test(word & 15),
                        BranchTest.Zero => $"{Read(rd, type)} {op} 0",
                        BranchTest.Bit => $"({Read(rd, type)} & 0x{1UL << bit:x}{(type == "uint" ? "u" : "ul")}) {op} 0",
                        _ => throw new NotSupportedException("Conditional branch reads unknown flags.")
                    };
                    Emit($"if ({condition})");
                    Emit("{");
                    EmitPath(branch.Target, depth + 1, (string?[])values.Clone(), (string?[])types.Clone(),
                        (bool[])upperUnknown.Clone(), comparison, savedPair);
                    Emit("}");
                    // B.HI skips exactly ADRP + ADD + indexed LDR. The taken path above
                    // already returns the default, leaving only the proven in-range case.
                    if (image != null && (word & 0xff00001f) == 0x54000008 &&
                        branch.Target == offset + 16 && comparison is { Limit: int limit } guard)
                    {
                        uint page = BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(offset + 4));
                        uint add = BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(offset + 8));
                        uint load = BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(offset + 12));
                        int reg = (int)(page & 31), index = (int)(load >> 16 & 31);
                        if ((page & 0x9f000000) == 0x90000000 && reg < 30 &&
                            (add & 0xffc00000) == 0x91000000 && (add & 1023) == reg * 33 &&
                            (load & 0xffe0fc00) is 0xb860d800 or 0xb8605800 &&
                            (load & 1023) == reg * 33 && index != reg && index != 31 &&
                            guard.Left == Read(index, "uint"))
                        {
                            long delta = (int)(((page >> 5 & 0x7ffff) << 2 | (page >> 29 & 3)) << 11) >> 11;
                            ulong table = checked((ulong)((((long)address + offset + 4) & ~4095L) +
                                delta * 4096 + (add >> 10 & 4095)));
                            var constants = image.ReadConstants(table, limit + 1);
                            string arms = string.Join(", ", constants.Select((value, i) =>
                                (i == limit ? "_" : $"{i}u") + $" => {value}u"));
                            string name = $"vTable{offset}";
                            while (!usedNames.Add(name)) name = $"vTable{offset}_{++suffix}";
                            Emit($"uint {name} = ({guard.Left}) switch {{ {arms} }};");
                            values[reg] = name;
                            types[reg] = "uint";
                            upperUnknown[reg] = false;
                            offset += 12;
                        }
                    }
                    continue;
                }
                // A compiler may defer saving LR until after its early-return guards.
                if (word == 0xf81f0ffe && savedPair == null) // STR X30,[SP,#-16]!
                {
                    savedPair = (30, null);
                    continue;
                }
                if (word == 0xf84107fe && savedPair == (30, null)) // LDR X30,[SP],#16
                {
                    savedPair = null;
                    continue;
                }
                int second = (int)(word >> 10 & 31);
                // STP Xa, Xb, [SP,#-16]! / LDP Xa, Xb, [SP],#16.
                if (offset == 0 && (word & 0xffff83e0) == 0xa9bf03e0 &&
                    rd != second && rd is >= 19 and <= 30 && second is >= 19 and <= 30 && (rd == 30 || second == 30))
                {
                    savedPair = (rd, second);
                    continue;
                }
                if ((word & 0xffff83e0) == 0xa8c103e0 && savedPair == (rd, second))
                {
                    values[rd] = values[second] = null;
                    savedPair = null;
                    continue;
                }
                if ((word & 0xfc000000) == 0x94000000) // BL with signed PC-relative displacement
                {
                    if (savedPair == null || resolve == null) throw new NotSupportedException("Unresolved direct call.");
                    int displacement = (int)(word << 6) >> 4;
                    ulong target = checked((ulong)((long)address + offset + displacement));
                    var callee = resolve(target) ?? throw new NotSupportedException("Direct call has no unique managed target.");
                    if (callee.Signature.ScalarType is "float" or "double")
                        throw new NotSupportedException("Call uses floating-point argument or result registers.");
                    var argumentsToCall = Enumerable.Range(0, callee.Signature.ArgumentCount).Select(i => Read(i, callee.Signature.ScalarType)).ToArray();
                    expression = $"{callee.Name}({string.Join(", ", argumentsToCall)})";
                    // X0-X18 and condition flags do not survive a managed call.
                    Array.Clear(values, 0, 19);
                    comparison = null;
                    rd = 0;
                    type = callee.Signature.ScalarType;
                }
                else if (instanceFields != null &&
                         (word & 0xbfc00000u) is 0xb9000000u or 0xb9400000u)
                {
                    int width = (word >> 30) == 3 ? 8 : 4;
                    int displacement = (int)((word >> 10) & 4095) * width;
                    if (rn == 31 || values[rn] != "this" || !instanceFields.TryGetValue(displacement, out var field) ||
                        field.Type is "bool" or "float" || (field.Type is "long" or "ulong" ? 8 : 4) != width)
                        throw new NotSupportedException("Memory access does not identify a scalar field on this receiver.");
                    if ((word & (1u << 22)) == 0)
                    {
                        if (!field.Writable) throw new NotSupportedException("Readonly field store.");
                        Emit($"this.@{field.Name} = {Read(rd, field.Type)};");
                        continue;
                    }
                    type = field.Type;
                    expression = $"this.@{field.Name}";
                }
                else if ((word & 0x7fe0ffe0) == 0x2a0003e0) // MOV Wd,Wm or Xd,Xm
                {
                    if (rd == 31) continue;
                    if (rd == 30) throw new NotSupportedException("Return address overwritten.");
                    if (rm != 31 && values[rm] == "this" && type == "ulong")
                    {
                        values[rd] = "this";
                        types[rd] = null;
                        continue;
                    }
                    values[rd] = Read(rm, type);
                    types[rd] = type;
                    upperUnknown[rd] = false;
                    continue;
                }
                else if ((word & 0x7f800000) is 0x12800000 or 0x52800000 or 0x72800000) // MOVN/Z/K
                {
                    int shift = (int)(word >> 21 & 3) * 16;
                    if (type == "uint" && shift >= 32) throw new NotSupportedException("Invalid W register shift.");
                    ulong literal = (ulong)(word >> 5 & 0xffff) << shift;
                    string suffixLiteral = type == "uint" ? "u" : "ul";
                    string bits = $"0x{literal:x}{suffixLiteral}";
                    expression = ((word >> 29) & 3) switch
                    {
                        0 => $"~{bits}",
                        2 => bits,
                        _ => $"({Read(rd, type)} & ~0x{0xffffUL << shift:x}{suffixLiteral}) | {bits}"
                    };
                }
                else if ((word & 0x7f800000) == 0x33000000) // BFM (BFI/BFXIL)
                {
                    int width = type == "uint" ? 32 : 64;
                    int rotate = (int)(word >> 16 & 63), end = (int)(word >> 10 & 63);
                    if (((word >> 22) & 1) != (word >> 31) || rotate >= width || end >= width)
                        throw new NotSupportedException("Invalid bitfield width.");
                    int count = end >= rotate ? end - rotate + 1 : end + 1;
                    int destinationShift = end >= rotate ? 0 : width - rotate;
                    ulong mask = (ulong.MaxValue >> (64 - count)) << destinationShift;
                    string maskLiteral = $"0x{mask:x}{(width == 32 ? "u" : "ul")}";
                    string source = Read(rn, type);
                    if (destinationShift != 0) source = $"({source} << {destinationShift})";
                    else if (rotate != 0) source = $"({source} >> {rotate})";
                    expression = $"({Read(rd, type)} & ~{maskLiteral}) | ({source} & {maskLiteral})";
                }
                else if ((word & 0x7fe0fc00) == 0x1ac02000) // LSLV
                    expression = $"{Read(rn, type)} << {Read(rm, "int")}";
                else if ((word & 0x1f000000) == 0x0a000000 && (word >> 29 & 3) != 3) // AND/ORR/EOR shifted register
                {
                    int shift = (int)(word >> 10 & 63);
                    int width = type == "uint" ? 32 : 64;
                    if (shift >= width) throw new NotSupportedException("Invalid logical register shift.");
                    string right = Read(rm, type);
                    if (shift != 0)
                    {
                        right = (word >> 22 & 3) switch
                        {
                            0 => $"({right} << {shift})",
                            1 => $"({right} >> {shift})",
                            2 => $"unchecked(({type})({Read(rm, width == 32 ? "int" : "long")} >> {shift}))",
                            _ => $"(({right} >> {shift}) | ({right} << {width - shift}))"
                        };
                    }
                    if ((word & (1u << 21)) != 0) right = "~" + right;
                    string op = (word >> 29 & 3) switch { 0 => "&", 1 => "|", _ => "^" };
                    expression = $"{Read(rn, type)} {op} {right}";
                }
                else if ((word & 0x3f800000) == 0x11000000 && rn != 31 && rd != 31) // ADD/SUB immediate
                {
                    uint immediate = (word >> 10) & 4095;
                    if ((word & (1u << 22)) != 0) immediate <<= 12;
                    string op = (word & (1u << 30)) == 0 ? "+" : "-";
                    expression = $"unchecked({Read(rn, type)} {op} ({type}){immediate})";
                }
                else if ((word & 0x7fe0fc00) == 0x1ac00800) // UDIV
                    expression = $"{Read(rm, type)} == 0 ? ({type})0 : {Read(rn, type)} / {Read(rm, type)}";
                else if ((word & 0x7f800000) == 0x71000000 && rn != 31 ||
                         (word & 0x7fe0fc00) == 0x6b000000) // SUBS immediate or unshifted register
                {
                    bool immediateForm = (word & 0x7f800000) == 0x71000000;
                    ulong immediate = (word >> 10) & 4095;
                    if ((word & (1u << 22)) != 0) immediate <<= 12;
                    string left = Read(rn, type), right = immediateForm ? $"({type}){immediate}" : Read(rm, type);
                    string signed = type == "uint" ? "int" : "long";
                    comparison = new Comparison(left, right, Read(rn, signed), immediateForm ? immediate.ToString(System.Globalization.CultureInfo.InvariantCulture) : Read(rm, signed),
                        immediateForm && rd == 31 && type == "uint" && immediate < 256 ? (int)immediate : null);
                    expression = $"unchecked(({type})({left} - {right}))";
                }
                else if ((word & 0x7fe0fc00) is 0x0b000000 or 0x4b000000) // unshifted ADD/SUB
                {
                    string op = (word & (1u << 30)) == 0 ? "+" : "-";
                    expression = $"unchecked({Read(rn, type)} {op} {Read(rm, type)})";
                }
                else if ((word & 0x7fe0fc00) == 0x1b007c00) // MUL
                    expression = $"unchecked({Read(rn, type)} * {Read(rm, type)})";
                else if ((word & 0x7fe00c00) == 0x1a800400 && comparison is { } inc) // CSINC
                    expression = $"{inc.Test((word >> 12) & 15)} ? {Read(rn, type)} : unchecked({Read(rm, type)} + 1u)";
                else if ((word & 0x7fe00c00) == 0x1a800000 && comparison is { } cmp)
                {
                    string condition = cmp.Test((word >> 12) & 15);
                    if ((type == "uint" && returnType == "int") || (type == "ulong" && returnType == "long"))
                        type = returnType;
                    expression = $"{condition} ? {Read(rn, type)} : {Read(rm, type)}";
                }
                else throw new NotSupportedException($"Unsupported instruction 0x{word:x8} at +0x{offset:x}.");
                if (rd == 31) continue;
                if (rd == 30) throw new NotSupportedException("Return address overwritten.");
                string result = $"v{offset}";
                while (!usedNames.Add(result)) result = $"v{offset}_{++suffix}";
                upperUnknown[rd] = (word & 0xfc000000) == 0x94000000;
                Emit($"{type} {result} = {expression};");
                values[rd] = result;
                types[rd] = type;
            }
            throw new InvalidDataException("Native path falls through without returning.");
        }
    }

    private readonly record struct Comparison(string Left, string Right, string SignedLeft, string SignedRight, int? Limit)
    {
        public string Test(uint condition) => condition switch
        {
            0 => $"{Left} == {Right}",
            1 => $"{Left} != {Right}",
            2 => $"{Left} >= {Right}",
            3 => $"{Left} < {Right}",
            8 => $"{Left} > {Right}",
            9 => $"{Left} <= {Right}",
            10 => $"{SignedLeft} >= {SignedRight}",
            11 => $"{SignedLeft} < {SignedRight}",
            12 => $"{SignedLeft} > {SignedRight}",
            13 => $"{SignedLeft} <= {SignedRight}",
            _ => throw new NotSupportedException($"Unsupported subtraction condition {condition}.")
        };
    }
}
