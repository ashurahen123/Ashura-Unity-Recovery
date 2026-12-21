namespace Ashura.NativeRecovery;

public sealed partial class Arm64Image
{
    private sealed record Registration(ulong Offsets, ulong Types, int TypeCount);
    private readonly Dictionary<int, Registration?> registrations = new();
    private readonly Dictionary<InstanceLayout, IReadOnlyDictionary<int, InstanceField>> layouts = new();

    // In v31 the field-offset and type-size arrays have one pointer per type definition.
    // Check both adjacent counts, their mapped arrays and the preceding Il2CppType table.
    private Registration? FieldRegistration(int definitions)
    {
        if (registrations.TryGetValue(definitions, out var cached)) return cached;
        Registration? found = null;
        foreach (var (slot, offsets) in pointers)
        {
            if (slot < 40 || (slot & 7) != 0) continue;
            int p = Offset(slot - 40, 72);
            if (p < 0 || U64(p + 32) != (ulong)definitions || U64(p + 48) != (ulong)definitions ||
                !pointers.TryGetValue(slot + 16, out ulong sizes) ||
                !pointers.TryGetValue(slot - 32, out ulong types)) continue;
            ulong typeCount = U64(p);
            if (typeCount == 0 || typeCount > int.MaxValue / 8 ||
                Offset(types, (int)typeCount * 8) < 0 || Offset(offsets, checked(definitions * 8)) < 0 ||
                Offset(sizes, checked(definitions * 8)) < 0) continue;
            if (found != null) return registrations[definitions] = null;
            found = new Registration(offsets, types, (int)typeCount);
        }
        return registrations[definitions] = found;
    }

    public IReadOnlyDictionary<int, InstanceField> InstanceFields(InstanceLayout layout)
    {
        if (layouts.TryGetValue(layout, out var cached)) return cached;
        var fields = new Dictionary<int, InstanceField>();
        if (FieldRegistration(layout.TypeCount) is { } reg &&
            pointers.TryGetValue(reg.Offsets + (ulong)layout.TypeRow * 8, out ulong offsets) &&
            Offset(offsets, checked(layout.Fields.Count * 4)) is >= 0 and var start)
        {
            for (int i = 0; i < layout.Fields.Count; i++)
            {
                var (name, index) = layout.Fields[i];
                if ((uint)index >= reg.TypeCount || !pointers.TryGetValue(reg.Types + (ulong)index * 8, out ulong descriptor))
                    continue;
                int p = Offset(descriptor, 12);
                if (p < 0) continue;
                uint bits = U32(p + 8);
                if ((bits & 0x7f000050) != 0) continue; // Static, literal, modified, by-ref or pinned.
                string? type = ((bits >> 16) & 255) switch { 2 => "bool", 8 => "int", 9 => "uint", 10 => "long", 11 => "ulong", 12 => "float", _ => null };
                int offset = unchecked((int)U32(start + 4 * i));
                const string backingSuffix = ">k__BackingField";
                bool autoProperty = type == "bool" && name.StartsWith("<", StringComparison.Ordinal) && name.EndsWith(backingSuffix, StringComparison.Ordinal);
                if (autoProperty) name = name.Substring(1, name.Length - backingSuffix.Length - 1);
                if (type == null || offset < 16 || name.Length == 0 ||
                    !(char.IsLetter(name[0]) || name[0] == '_') || !name.All(c => char.IsLetterOrDigit(c) || c == '_')) continue;
                fields.Add(offset, new InstanceField(name, type, (bits & 0x20) == 0, autoProperty));
            }
        }
        return layouts[layout] = fields;
    }
}
