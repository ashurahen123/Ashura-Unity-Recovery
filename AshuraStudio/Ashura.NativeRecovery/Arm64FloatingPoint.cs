using System.Buffers.Binary;

namespace Ashura.NativeRecovery;

internal static class Arm64FloatingPoint
{
    public static string LiftBody(byte[] code, string type, IReadOnlyList<string> arguments)
    {
        // AAPCS64 uses S0-S7 or D0-D7 for scalar floating-point arguments.
        if (arguments.Count > 8) throw new NotSupportedException("Floating-point arguments on the stack.");
        var values = new string?[32];
        for (int i = 0; i < arguments.Count; i++) values[i] = arguments[i];
        var names = arguments.Select(name => name.TrimStart('@')).ToHashSet(StringComparer.Ordinal);
        var lines = new List<string> { "{" };
        string Read(int register) => values[register] ?? throw new NotSupportedException("Undefined floating-point register.");

        (string Left, string Right)? comparison = null;
        for (int offset = 0; offset < code.Length; offset += 4)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(offset));
            if (word == 0xd65f03c0)
            {
                lines.Add($"    return {Read(0)};");
                lines.Add("}");
                return string.Join("\n", lines);
            }

            uint operation = word & 0xffa0fc00;
            bool isDouble = (word & 0x00400000) != 0;
            if (isDouble != (type == "double"))
                throw new NotSupportedException("Mixed floating-point widths.");
            int dest = (int)(word & 31), left = (int)(word >> 5 & 31), right = (int)(word >> 16 & 31);
            if ((word & 0xffa0fc1f) == 0x1e202000 || (word & 0xffbffc1f) == 0x1e202008) // FCMP
            {
                comparison = (Read(left), (word & 8) == 0 ? Read(right) : "0");
                continue;
            }
            string expression;
            if ((word & 0xffa01fe0) == 0x1e201000) // FMOV immediate
            {
                int immediate = (int)(word >> 13 & 255);
                int exponent = ((immediate & 64) == 0 ? 1 : -3) + ((immediate >> 4) & 3);
                double value = Math.ScaleB(16 + (immediate & 15), exponent - 4);
                if ((immediate & 128) != 0) value = -value;
                expression = value.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + (isDouble ? "d" : "f");
            }
            else if ((word & 0xffbffc00) == 0x1e204000) // FMOV register
                expression = Read(left);
            else if ((word & 0xffbffc00) == 0x1e20c000) // FABS
                expression = $"global::System.Math.Abs({Read(left)})";
            else if ((word & 0xffbffc00) == 0x1e214000) // FNEG
                expression = $"-{Read(left)}";
            else if ((word & 0xffa00c00) == 0x1e200c00 && comparison is { } flags) // FCSEL
                expression = $"{Condition((word >> 12) & 15, flags.Left, flags.Right, type)} ? {Read(left)} : {Read(right)}";
            else
            {
                string symbol = operation switch
                {
                    0x1e200800 => "*",
                    0x1e201800 => "/",
                    0x1e202800 => "+",
                    0x1e203800 => "-",
                    _ => throw new NotSupportedException($"Unsupported floating-point instruction 0x{word:x8}.")
                };
                expression = $"{Read(left)} {symbol} {Read(right)}";
            }
            string name = $"v{offset}";
            while (!names.Add(name)) name += "_";
            lines.Add($"    {type} {name} = {expression};");
            values[dest] = name;
        }
        throw new InvalidDataException("Floating-point method falls through without returning.");
    }

    // FCMP sets NZCV to 0011 for unordered operands. Conditions that agree for
    // finite values can therefore require different C# comparisons when a value is NaN.
    private static string Condition(uint condition, string a, string b, string type) => condition switch
    {
        0 => $"{a} == {b}",
        1 => $"{a} != {b}",
        2 or 5 => $"!({a} < {b})",
        3 or 4 => $"{a} < {b}",
        6 => $"({type}.IsNaN({a}) || {type}.IsNaN({b}))",
        7 => $"!({type}.IsNaN({a}) || {type}.IsNaN({b}))",
        8 => $"!({a} <= {b})",
        9 => $"{a} <= {b}",
        10 => $"{a} >= {b}",
        11 => $"!({a} >= {b})",
        12 => $"{a} > {b}",
        13 => $"!({a} > {b})",
        _ => "true"
    };
}
