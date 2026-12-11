namespace Ashura.NativeRecovery;

internal enum BranchTest { Always, Flags, Zero, Bit }

internal readonly record struct Arm64Branch(BranchTest Test, int Target)
{
    public static Arm64Branch? Decode(uint instruction, int offset)
    {
        int Relative(int width, int shift)
        {
            int signed = (int)(instruction << (32 - width - shift)) >> (32 - width);
            return checked(offset + signed * 4);
        }
        if ((instruction & 0xfc000000) == 0x14000000)
            return new(BranchTest.Always, Relative(26, 0));
        if ((instruction & 0xff000010) == 0x54000000)
            return new(BranchTest.Flags, Relative(19, 5));
        if ((instruction & 0x7e000000) == 0x34000000)
            return new(BranchTest.Zero, Relative(19, 5));
        if ((instruction & 0x7e000000) == 0x36000000)
            return new(BranchTest.Bit, Relative(14, 5));
        return null;
    }
}
