namespace Ashura.NativeRecovery;

// Overloads with the same arity are deliberately ambiguous. No selection by source order.
public sealed class NativeMemberIndex
{
    public sealed record Entry(int Row, InstanceLayout Layout, bool ValueType);
    private readonly Dictionary<(string,string,string,int), Entry?> index = new();
    public bool Accepts(string assembly) => assembly is "Obi.dll" or "EasyRoads3Dv3.dll" or "EasySave3.dll";
    internal void Add(string assembly,string type,string name,int arity,int row,InstanceLayout layout,bool valueType)
    {
        var key = (assembly,type,name,arity);
        if (!index.TryAdd(key,new Entry(row,layout,valueType))) index[key] = null;
    }
    public Entry? Find(string assembly,string type,string name,int arity) =>
        index.GetValueOrDefault((assembly,type,name,arity));
}

public sealed partial class Arm64Image
{
    public bool VerifyFloatPair(ulong address, uint x, uint y)
    {
        var words = ReadConstants(address, 2);
        return words[0] == x && words[1] == y;
    }

    public Dictionary<int,string>? MemberOffsets(NativeMemberIndex.Entry entry)
    {
        var layout = entry.Layout;
        if (FieldRegistration(layout.TypeCount) is not { } reg ||
            !pointers.TryGetValue(reg.Offsets + (ulong)layout.TypeRow * 8, out ulong offsets) ||
            Offset(offsets, checked(layout.Fields.Count * 4)) is not (>= 0 and var start)) return null;
        var result = new Dictionary<int,string>();
        for (int i = 0; i < layout.Fields.Count; i++)
        {
            var (name, index) = layout.Fields[i];
            if ((uint)index >= reg.TypeCount || !pointers.TryGetValue(reg.Types + (ulong)index * 8, out ulong descriptor)) return null;
            int p = Offset(descriptor,12);
            if (p < 0) return null;
            if ((U32(p+8) & 0x7f000050) != 0) continue;
            int field = unchecked((int)U32(start + i*4));
            // Metadata offsets include the 16-byte boxed header. Value type methods take an unboxed receiver.
            if (field < 16 || !result.TryAdd(field - (entry.ValueType ? 16 : 0), name)) return null;
        }
        return result;
    }
}
