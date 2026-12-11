using System;
using System.IO;

using var output = new BinaryWriter(File.Create(args[0]));
VectorReturnProbe.ISample[] sources = { new VectorReturnProbe.Forward(), new VectorReturnProbe.Reverse() };
foreach (var source in sources)
{
    for (int i = -2048; i < 2048; i++)
    {
        float time = i / 37f;
        output.Write(VectorReturnProbe.Apply(time, source));
    }
}
