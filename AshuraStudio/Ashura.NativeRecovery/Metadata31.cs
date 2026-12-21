using System.Buffers.Binary;
using System.Text;

namespace Ashura.NativeRecovery;

public record ScalarMethod(int Row, string ScalarType, int ArgumentCount, bool Public = false)
{
    public InstanceLayout? Instance { get; init; }
}

public sealed record InstanceLayout(int TypeRow, int TypeCount, IReadOnlyList<(string Name, int TypeIndex)> Fields);
public sealed record InstanceField(string Name, string Type, bool Writable, bool AutoProperty = false);

public readonly record struct ScalarMethodKey(string Assembly, string Type, string Method, string ScalarType, int ArgumentCount)
{
    public string ParameterSignature => Method + "(" + string.Join(",", Enumerable.Repeat(ScalarType, ArgumentCount)) + ")";
}
public static class Metadata31
{
    public static Dictionary<(string Assembly, string Type, string Method), ScalarMethod> Index(byte[] data, HashSet<string>? assemblies)
        => Index(data, assemblies, out _);

    public static Dictionary<(string Assembly, string Type, string Method), ScalarMethod> Index(byte[] data, HashSet<string>? assemblies, out string[] imageNames)
    {
        var methods = IndexSignatures(data, assemblies, out imageNames, out var overloaded);
        return methods.Where(pair => !overloaded.Contains((pair.Key.Assembly, pair.Key.Type, pair.Key.Method)))
            .ToDictionary(pair => (pair.Key.Assembly, pair.Key.Type, pair.Key.Method), pair => pair.Value);
    }

    public static Dictionary<ScalarMethodKey, ScalarMethod> IndexSignatures(byte[] data, HashSet<string>? assemblies,
        out string[] imageNames, out HashSet<(string Assembly, string Type, string Method)> overloaded)
        => IndexSignatures(data, assemblies, out imageNames, out overloaded, false);

    public static Dictionary<ScalarMethodKey, ScalarMethod> IndexSignatures(byte[] data, HashSet<string>? assemblies,
        out string[] imageNames, out HashSet<(string Assembly, string Type, string Method)> overloaded, bool includeInstances)
        => IndexSignatures(data, assemblies, out imageNames, out overloaded, includeInstances, null);

    public static Dictionary<ScalarMethodKey, ScalarMethod> IndexSignatures(byte[] data, HashSet<string>? assemblies,
        out string[] imageNames, out HashSet<(string Assembly, string Type, string Method)> overloaded,
        bool includeInstances, NativeMemberIndex? members)
    {
        overloaded = [];
        int Int(int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));
        ushort Short(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
        if (Int(0) != unchecked((int)0xfab11baf) || Int(4) != 31)
            throw new NotSupportedException("Expected IL2CPP metadata version 31.");
        (int Start, int Count) Table(int index, int stride)
        {
            int start = Int(8 + index * 8), size = Int(12 + index * 8);
            if (start < 0 || size < 0 || size % stride != 0 || start > data.Length - size)
                throw new InvalidDataException("Invalid metadata table bounds.");
            return (start, size / stride);
        }
        var strings = Table(2, 1);
        var images = Table(20, 40);
        var types = Table(19, 88);
        var methods = Table(5, 36);
        var parameters = Table(10, 12);
        var fields = Table(11, 12);

        string Name(int field)
        {
            int index = Int(field);
            if ((uint)index >= (uint)strings.Count) throw new InvalidDataException("Invalid string index.");
            int begin = strings.Start + index;
            int end = Array.IndexOf(data, (byte)0, begin, strings.Count - index);
            if (end < 0) throw new InvalidDataException("Unterminated metadata string.");
            return Encoding.UTF8.GetString(data, begin, end - begin);
        }
        IEnumerable<int> Rows(int first, int count, (int Start, int Count) table, int stride)
        {
            if (count < 0 || (count > 0 && (first < 0 || first > table.Count - count)))
                throw new InvalidDataException("Invalid metadata row range.");
            for (int i = 0; i < count; i++) yield return table.Start + (first + i) * stride;
        }
        imageNames = Rows(0, images.Count, images, 40).Select(Name).ToArray();
        var scalars = new Dictionary<int, string>();
        foreach (int image in Rows(0, images.Count, images, 40))
        {
            if (Name(image) != "mscorlib.dll") continue;
            foreach (int t in Rows(Int(image + 8), Int(image + 12), types, 88))
            {
                string name = Name(t);
                if (Name(t + 4) == "System" && name is "Boolean" or "Int32" or "UInt32" or "Int64" or "UInt64" or "Single" or "Double")
                    scalars.Add(Int(t + 8), name switch { "Boolean" => "bool", "Int32" => "int", "UInt32" => "uint", "Int64" => "long", "Single" => "float", "Double" => "double", _ => "ulong" });
            }
        }
        var result = new Dictionary<ScalarMethodKey, ScalarMethod>();
        var ambiguous = new HashSet<ScalarMethodKey>();
        foreach (int image in Rows(0, images.Count, images, 40))
        {
            string assembly = Name(image);
            if (assemblies != null && !assemblies.Contains(assembly)) continue;
            foreach (int t in Rows(Int(image + 8), Int(image + 12), types, 88))
            {
                bool nested = Int(t + 12) != -1;
                if (Int(t + 24) != -1 || (nested && (members == null || assembly != "Obi.dll"))) continue;
                string ns = Name(t + 4), type = ns.Length == 0 ? Name(t) : ns + "." + Name(t);
                InstanceLayout? layout = null;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (int m in Rows(Int(t + 36), Short(t + 64), methods, 36))
                {
                    string method = Name(m);
                    if (!nested && !seen.Add(method)) overloaded.Add((assembly, type, method));
                    int token = Int(m + 24), returnIndex = Int(m + 8), arity = Short(m + 34);
                    bool instance = (Short(m + 28) & 16) == 0;
                    if (instance && members != null && members.Accepts(assembly) &&
                        (token >> 24) == 6 && (token & 0xffffff) != 0 && Int(m + 20) == -1)
                    {
                        layout ??= new InstanceLayout((t - types.Start) / 88, types.Count,
                            Rows(Int(t + 32), Short(t + 68), fields, 12).Select(f => (Name(f), Int(f + 4))).ToArray());
                        members.Add(assembly, type, method, arity, token & 0xffffff, layout, (Int(t + 80) & 1) != 0);
                    }
                    if (nested) continue;
                    if (instance && (!includeInstances || arity > 7 || (Int(t + 80) & 1) != 0 ||
                        (Int(t + 28) & 0x18) == 0x10)) continue;
                    if ((token >> 24) != 6 || (token & 0xffffff) == 0 ||
                        Int(m + 20) != -1 || arity > 8 || !scalars.TryGetValue(returnIndex, out string? scalarType)) continue;
                    if (instance && scalarType is ("float" or "double")) continue;
                    if (scalarType == "bool" && (!instance || arity != 0)) continue;
                    if (!Rows(Int(m + 16), arity, parameters, 12).All(a => Int(a + 8) == returnIndex)) continue;
                    var key = new ScalarMethodKey(assembly, type, method, scalarType, arity);
                    if (ambiguous.Contains(key)) continue;
                    var candidate = new ScalarMethod(token & 0xffffff, scalarType, arity, (Short(m + 28) & 7) == 6 && (Int(t + 28) & 7) == 1);
                    if (instance)
                    {
                        layout ??= new InstanceLayout((t - types.Start) / 88, types.Count,
                            Rows(Int(t + 32), Short(t + 68), fields, 12).Select(f => (Name(f), Int(f + 4))).ToArray());
                        candidate = candidate with { Instance = layout };
                    }
                    if (!result.TryAdd(key, candidate))
                    {
                        ambiguous.Add(key);
                        result.Remove(key);
                    }
                }
            }
        }
        return result;
    }
}
