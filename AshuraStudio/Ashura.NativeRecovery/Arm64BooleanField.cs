using System.Buffers.Binary;

namespace Ashura.NativeRecovery;

internal static class Arm64BooleanField
{
    // A byte load followed by a conditional byte store is common for entering
    // and leaving a gameplay state. Both the branch and the returned predicate
    // test the original byte, which must survive the store sequence.
    internal static string LiftBody(byte[] code, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<int, InstanceField>? fields)
    {
        uint Word(int index) => BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(index * 4));
        if (arguments.Count != 0 || fields == null || code.Length is not (8 or 28) ||
            Word(code.Length / 4 - 1) != 0xd65f03c0)
            throw new NotSupportedException("Unsupported boolean method shape.");
        uint load = Word(0);
        int offset = (int)((load >> 10) & 0xfff), old = (int)(load & 31);
        if ((load & 0xffc003e0) != 0x39400000 || !fields.TryGetValue(offset, out var field) || field.Type != "bool")
            throw new NotSupportedException("Expected a boolean byte load from the receiver.");
        string member = "this.@" + field.Name;
        if (code.Length == 8 && old == 0) return "{\n    return " + member + ";\n}";
        if (code.Length != 28 || old is < 1 or > 18 || !field.Writable)
            throw new NotSupportedException("Boolean transition cannot preserve the receiver or write the field.");
        uint branch = Word(1), move = Word(2), store = Word(3), compare = Word(4), set = Word(5);
        uint valueReg = move & 31;
        // CBZ/CBNZ Wold,+12; MOVZ Wtmp,#0/1; STRB Wtmp,[X0,#field];
        // CMP Wold,#0; CSET W0,EQ/NE; RET.
        if ((branch & 0xfeffffff) != (0x34000060u | (uint)old) ||
            (move & 0xffffffc0) != 0x52800000 || valueReg is 0 or > 18 || valueReg == old ||
            store != (0x39000000u | ((uint)offset << 10) | valueReg) ||
            compare != (0x7100001fu | ((uint)old << 5)) || set is not (0x1a9f17e0 or 0x1a9f07e0))
            throw new NotSupportedException("Boolean branch, store and return predicate do not form a supported transition.");
        bool skipWhenTrue = (branch & 0x01000000) != 0;
        bool negateResult = set == 0x1a9f17e0;
        string Test(bool value) => value ? "true" : "false";
        string guard = skipWhenTrue ? member : "!" + member;
        return "{\n    if (" + guard + ") return " + Test(skipWhenTrue != negateResult) +
               ";\n    " + member + " = " + Test((move & 32) != 0) +
               ";\n    return " + Test(skipWhenTrue == negateResult) + ";\n}";
    }
}
