using System;
using System.IO;

using var writer = new BinaryWriter(File.Create(args[0]));
for (int i = -4096; i <= 8192; i++)
{
    float input = i / 4096f;
    writer.Write(RootProbe.Arc(input));
    writer.Write(RootProbe.Threshold(input));
    writer.Write(RootProbe.Root(input));
}
foreach (float input in new[] { -0f, float.Epsilon, MathF.BitDecrement(10f/11f), 10f/11f, MathF.BitIncrement(10f/11f), float.MaxValue, float.PositiveInfinity })
{
    writer.Write(RootProbe.Arc(input));
    writer.Write(RootProbe.Threshold(input));
    writer.Write(RootProbe.Root(input));
}
