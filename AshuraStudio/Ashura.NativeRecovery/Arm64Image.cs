using System.Buffers.Binary;
using System.Text;

namespace Ashura.NativeRecovery;

public sealed partial class Arm64Image
{
    private readonly byte[] data;
    private readonly List<(ulong Address, ulong Offset, ulong Size, bool Executable, bool ReadOnly)> segments = new();
    private readonly Dictionary<ulong, ulong> pointers = new();
    private ulong[]? executableEntries;
    private Arm64ExceptionMap? unwind;
    private ushort U16(int p) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p));
    private uint U32(int p) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p));
    private ulong U64(int p) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(p));

    public Arm64Image(byte[] bytes)
    {
        data = bytes;
        if (!data.AsSpan(0, 7).SequenceEqual(new byte[] { 127, 69, 76, 70, 2, 1, 1 }) || U16(18) != 183 ||
            U16(54) < 56 || U16(58) < 64)
            throw new InvalidDataException("Expected little-endian ARM64 ELF64.");
        checked
        {
            for (int i = 0; i < U16(56); i++)
            {
                int p = (int)U64(32) + i * U16(54);
                if (U32(p) != 1) continue;
                ulong offset = U64(p + 8), size = U64(p + 32);
                if (offset + size > (ulong)data.Length) throw new InvalidDataException("Invalid ELF segment.");
                segments.Add((U64(p + 16), offset, size, (U32(p + 4) & 1) != 0, (U32(p + 4) & 6) == 4));
            }
            for (int i = 0; i < U16(60); i++)
            {
                int p = (int)U64(40) + i * U16(58);
                if (U32(p + 4) != 4) continue; // SHT_RELA
                int first = (int)U64(p + 24), size = (int)U64(p + 32);
                if (U64(p + 56) != 24 || size % 24 != 0 || first + size > data.Length)
                    throw new InvalidDataException("Invalid ELF relocation table.");
                for (int j = first; j < first + size; j += 24)
                    if (U64(j + 8) == 1027) pointers.Add(U64(j), U64(j + 16)); // R_AARCH64_RELATIVE
            }
        }
    }

    internal uint[] ReadConstants(ulong address, int count)
    {
        if ((address & 3) != 0 || count is < 1 or > 256)
            throw new InvalidDataException("Invalid switch table size or alignment.");
        ulong length = (ulong)count * 4;
        foreach (var s in segments)
        {
            if (!s.ReadOnly || address < s.Address || s.Size < length || address - s.Address > s.Size - length) continue;
            int start = checked((int)(s.Offset + (address - s.Address)));
            var words = new uint[count];
            for (int i = 0; i < count; i++)
            {
                ulong at = address + (ulong)i * 4;
                if (pointers.ContainsKey(at) || (at >= 4 && pointers.ContainsKey(at - 4)))
                    throw new NotSupportedException("Relocated switch table.");
                words[i] = U32(start + i * 4);
            }
            return words;
        }
        throw new NotSupportedException("Expected file-backed read-only switch data.");
    }

    private int Offset(ulong address, int count, bool executable = false)
    {
        foreach (var s in segments)
            if ((!executable || s.Executable) && address >= s.Address && s.Size >= (ulong)count &&
                address - s.Address <= s.Size - (ulong)count)
                return checked((int)(s.Offset + (address - s.Address)));
        return -1;
    }

    private readonly Dictionary<string, (ulong Table, uint Count)?> moduleCache = new(StringComparer.Ordinal);

    private (ulong Table, uint Count)? FindModule(string assembly)
    {
        if (moduleCache.TryGetValue(assembly, out var cached)) return cached;
        byte[] name = Encoding.UTF8.GetBytes(assembly + "\0");
        var candidates = new HashSet<(ulong, uint)>();
        foreach (var (module, nameAddress) in pointers)
        {
            int n = Offset(nameAddress, name.Length);
            if (n < 0 || !data.AsSpan(n, name.Length).SequenceEqual(name)) continue;
            int m = Offset(module, 24);
            if (m < 0 || !pointers.TryGetValue(checked(module + 16), out ulong table)) continue;
            uint count = U32(m + 8);
            if (count > 0 && count <= int.MaxValue / 8 && Offset(table, (int)count * 8) >= 0)
                candidates.Add((table, count));
        }
        return moduleCache[assembly] = candidates.Count == 1 ? candidates.Single() : null;
    }

    public ulong MethodAddress(string assembly, int methodRow)
    {
        if (FindModule(assembly) is not { } module || methodRow <= 0 || methodRow > module.Count ||
            !pointers.TryGetValue(checked(module.Table + (ulong)(methodRow - 1) * 8), out ulong address) ||
            Offset(address, 4, true) < 0 || (address & 3) != 0)
            throw new InvalidDataException("Expected one native method in the module's relocated method table.");
        return address;
    }

    public HashSet<ulong> SharedMethods(IEnumerable<string> assemblies)
    {
        var seen = new HashSet<ulong>();
        var shared = new HashSet<ulong>();
        foreach (string assembly in assemblies)
        {
            if (FindModule(assembly) is not { } module) continue;
            for (uint i = 0; i < module.Count; i++)
                if (pointers.TryGetValue(module.Table + (ulong)i * 8, out ulong pc) && !seen.Add(pc))
                    shared.Add(pc);
        }
        return shared;
    }

    public byte[] FindLeaf(string assembly, int methodRow) => ReadMethod(MethodAddress(assembly, methodRow));

    public byte[] ReadMethod(ulong address)
    {
        unwind ??= new Arm64ExceptionMap(data);
        if (unwind.Read(address).Length != 0)
            throw new NotSupportedException("A scalar body cannot replace a method with exception landing pads.");
        int first = Offset(address, 4, true);
        if (first < 0) throw new InvalidDataException("Missing executable method bytes.");
        // A forward branch can reach a second return after the first one. Follow both
        // paths, but never scan into another known entry point or outside the segment.
        executableEntries ??= pointers.Values.Where(p => (p & 3) == 0 && Offset(p, 4, true) >= 0).Distinct().Order().ToArray();
        int found = Array.BinarySearch(executableEntries, address);
        int next = found >= 0 ? found + 1 : ~found;
        int limit = next < executableEntries.Length ? (int)Math.Min(65536UL, executableEntries[next] - address) : 65536;
        var pending = new Stack<int>();
        var visited = new HashSet<int>();
        pending.Push(0);
        int end = 0;
        while (pending.TryPop(out int offset))
        {
            for (; visited.Add(offset); offset += 4)
            {
                if (offset < 0 || offset > limit - 4 || Offset(address, offset + 4, true) != first)
                    throw new NotSupportedException("Control flow leaves the supported method extent.");
                uint word = U32(first + offset);
                end = Math.Max(end, offset + 4);
                if (word == 0xd65f03c0) break;
                if (Arm64Branch.Decode(word, offset) is not { } branch) continue;
                if (branch.Target <= offset || branch.Target > limit - 4)
                    throw new NotSupportedException("Branch leaves the supported forward method extent.");
                pending.Push(branch.Target);
                if (branch.Test == BranchTest.Always) break;
            }
        }
        return data.AsSpan(first, end).ToArray();
    }
}
