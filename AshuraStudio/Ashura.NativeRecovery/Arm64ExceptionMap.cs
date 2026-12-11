using System;
using System.Collections.Generic;
using System.IO;

namespace Ashura.NativeRecovery;

// Android ELF64 .eh_frame_hdr indexes FDEs by function address. An FDE may point
// to a language-specific table describing the landing pad for a protected call.
internal sealed class Arm64ExceptionMap
{
    internal readonly record struct Site(ulong Start, ulong End, ulong Landing, ulong Action);
    private readonly record struct Segment(ulong Address, int File, int Size);
    private readonly ReadOnlyMemory<byte> bytes;
    private readonly List<Segment> loads = new();
    private readonly ulong header;
    private readonly int entries;
    private readonly int table;

    internal Arm64ExceptionMap(ReadOnlyMemory<byte> image)
    {
        bytes = image;
        if (image.Length < 64 || U32(0) != 0x464c457f || image.Span[4] != 2 || image.Span[5] != 1 || U16(18) != 183) return;
        int stride = U16(54), count = U16(56);
        ulong ph = U64(32);
        if (stride < 56 || ph > (ulong)image.Length || (ulong)(stride * (long)count) > (ulong)image.Length - ph) return;
        for (int i = 0; i < count; i++)
        {
            int p = (int)ph + i * stride;
            ulong file = U64(p + 8), address = U64(p + 16), size = U64(p + 32);
            if (file > (ulong)image.Length || size > (ulong)image.Length - file) continue;
            if (U32(p) == 1) loads.Add(new Segment(address, (int)file, (int)size));
            if (U32(p) == 0x6474e550) header = address; // PT_GNU_EH_FRAME
        }
        if (header == 0 || Map(header, 12) is not (>= 0 and var h) ||
            U32(h) != 0x3b031b01 || U32(h + 8) > (int.MaxValue - 12) / 8) return;
        int n = (int)U32(h + 8);
        if (Map(header, 12 + n * 8) < 0) return;
        table = h + 12;
        entries = n;
    }

    internal Site[] Read(ulong function)
    {
        int lo = 0, hi = entries - 1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2, p = table + mid * 8;
            ulong address = Add(header, (int)U32(p));
            if (address < function) lo = mid + 1;
            else if (address > function) hi = mid - 1;
            else return ReadFrame(function, Add(header, (int)U32(p + 4)));
        }
        return Array.Empty<Site>();
    }

    private Site[] ReadFrame(ulong function, ulong fde)
    {
        var frame = Record(fde);
        ulong cieField = frame.Address;
        uint distance = (uint)frame.Unsigned(4);
        if (distance > cieField) throw new InvalidDataException("Invalid CIE reference.");
        var cie = Record(cieField - distance);
        if (cie.Unsigned(4) != 0 || cie.Byte() != 1) throw new NotSupportedException("Unsupported exception frame version.");
        string augmentation = cie.String();
        if (!augmentation.StartsWith("z", StringComparison.Ordinal) || !augmentation.Contains("L")) return Array.Empty<Site>();
        cie.Leb(); cie.SignedLeb(); cie.Byte(); // alignment factors and return address register
        var aug = cie.Slice(cie.Leb());
        int lsdaKind = 255, codeKind = 0;
        foreach (char kind in augmentation.Substring(1))
        {
            switch (kind)
            {
                case 'P': aug.Pointer(aug.Byte() & 127); break; // personality is not dereferenced here
                case 'L': lsdaKind = aug.Byte(); break;
                case 'R': codeKind = aug.Byte(); break;
                case 'S': break;
                default: throw new NotSupportedException("Unsupported CIE augmentation.");
            }
        }
        if (lsdaKind == 255) return Array.Empty<Site>();
        if (frame.Pointer(codeKind) != function) throw new InvalidDataException("FDE function address disagrees with index.");
        ulong size = frame.Pointer(codeKind & 15);
        var extra = frame.Slice(frame.Leb());
        if (extra.Remaining == 0) return Array.Empty<Site>();
        ulong lsda = extra.Pointer(lsdaKind);
        if (lsda == 0) return Array.Empty<Site>();
        var callSites = At(lsda);
        int baseKind = callSites.Byte();
        ulong landingBase = baseKind == 255 ? function : callSites.Pointer(baseKind);
        if (callSites.Byte() != 255) callSites.Leb(); // displacement to type table
        int encoding = callSites.Byte();
        if ((encoding & 0xf0) != 0) throw new NotSupportedException("Unsupported LSDA call-site encoding.");
        var rows = callSites.Slice(callSites.Leb());
        var result = new List<Site>();
        ulong previous = 0;
        while (rows.Remaining > 0)
        {
            ulong offset = rows.Pointer(encoding), length = rows.Pointer(encoding), landing = rows.Pointer(encoding), action = rows.Leb();
            if (offset < previous || offset > size || length > size - offset) throw new InvalidDataException("Invalid exception call range.");
            previous = offset + length;
            if (landing == 0 || length == 0) continue;
            ulong pad = checked(landingBase + landing);
            if (pad < function || pad - function >= size || (pad & 3) != 0) throw new NotSupportedException("Non-local exception landing pad.");
            result.Add(new Site(checked(function + offset), checked(function + offset + length), pad, action));
        }
        return result.ToArray();
    }

    private Cursor Record(ulong address)
    {
        var c = At(address);
        return c.Slice(c.Unsigned(4));
    }

    private Cursor At(ulong address)
    {
        foreach (var s in loads)
            if (address >= s.Address && address - s.Address < (ulong)s.Size)
                return new Cursor(bytes, s.File + (int)(address - s.Address), s.File + s.Size, address);
        throw new InvalidDataException("Unmapped exception table address.");
    }

    private int Map(ulong address, int size)
    {
        foreach (var s in loads)
            if (size <= s.Size && address >= s.Address && address - s.Address <= (ulong)(s.Size - size))
                return s.File + (int)(address - s.Address);
        return -1;
    }

    private ushort U16(int p) => (ushort)(bytes.Span[p] | bytes.Span[p + 1] << 8);
    private uint U32(int p) => (uint)(U16(p) | U16(p + 2) << 16);
    private ulong U64(int p) => U32(p) | (ulong)U32(p + 4) << 32;
    private static ulong Add(ulong address, long delta) => delta < 0 ? checked(address - (ulong)-delta) : checked(address + (ulong)delta);

    private sealed class Cursor(ReadOnlyMemory<byte> image, int pos, int limit, ulong address)
    {
        public ulong Address { get; private set; } = address;
        public int Remaining => limit - pos;
        public byte Byte()
        {
            if (pos >= limit) throw new InvalidDataException("Truncated exception data.");
            Address++;
            return image.Span[pos++];
        }
        public Cursor Slice(ulong count)
        {
            if (count > (ulong)Remaining) throw new InvalidDataException("Exception record exceeds table.");
            var sub = new Cursor(image, pos, pos + (int)count, Address);
            pos += (int)count;
            Address += count;
            return sub;
        }
        public string String()
        {
            int start = pos;
            while (Byte() != 0) { if (pos - start > 16) throw new NotSupportedException("Unknown CIE augmentation."); }
            return System.Text.Encoding.ASCII.GetString(image.Slice(start, pos - start - 1).ToArray());
        }
        public ulong Unsigned(int size)
        {
            ulong value = 0;
            for (int i = 0; i < size; i++) value |= (ulong)Byte() << (i * 8);
            return value;
        }
        public ulong Leb() => ReadLeb(false);
        public long SignedLeb() => (long)ReadLeb(true);
        private ulong ReadLeb(bool signed)
        {
            ulong value = 0;
            for (int shift = 0; shift < 64; shift += 7)
            {
                byte b = Byte();
                if (shift == 63 && (signed ? b != 0 && b != 127 : b > 1)) throw new InvalidDataException("Invalid LEB128 integer.");
                value |= (ulong)(b & 127) << shift;
                if ((b & 128) != 0) continue;
                if (signed && (b & 64) != 0 && shift < 57) value |= ulong.MaxValue << (shift + 7);
                return value;
            }
            throw new InvalidDataException("Unterminated LEB128 integer.");
        }
        public ulong Pointer(int kind)
        {
            if ((kind & 0xf0) is not (0 or 0x10)) throw new NotSupportedException("Unsupported unwind pointer encoding.");
            ulong origin = Address;
            ulong raw = (kind & 15) switch
            {
                0 or 4 => Unsigned(8), 1 => Leb(), 2 => Unsigned(2), 3 => Unsigned(4),
                9 => (ulong)SignedLeb(), 10 => (ulong)(long)(short)Unsigned(2),
                11 => (ulong)(long)(int)Unsigned(4), 12 => Unsigned(8),
                _ => throw new NotSupportedException("Unknown unwind pointer width.")
            };
            return raw == 0 || (kind & 0x10) == 0 ? raw : Add(origin, (long)raw);
        }
    }
}
