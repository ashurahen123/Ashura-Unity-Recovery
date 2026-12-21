using System.IO.Compression;
using Ashura.NativeRecovery;

if (args.Length != 4)
{
    Console.Error.WriteLine("Usage: Ashura.NativeRecovery <apk> <assembly.dll> <qualified type> <method or method(type,...)>");
    return 2;
}
try
{
    using var archive = ZipFile.OpenRead(args[0]);
    byte[] Read(string name)
    {
        var entry = archive.GetEntry(name) ?? throw new InvalidDataException("Missing " + name);
        if (entry.Length > 512L * 1024 * 1024) throw new NotSupportedException("Entry exceeds 512 MiB.");
        using var stream = entry.Open();
        var bytes = new byte[checked((int)entry.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }
    var methods = Metadata31.IndexSignatures(Read("assets/bin/Data/Managed/Metadata/global-metadata.dat"), null, out var images, out var overloaded, includeInstances: true);
    string selector = args[3].Replace(" ", "");
    if (overloaded.Contains((args[1], args[2], selector)))
        throw new NotSupportedException("Overloaded method. Specify its parameter types, for example Reward(uint,uint).");
    var matches = methods.Where(pair => pair.Key.Assembly == args[1] && pair.Key.Type == args[2] &&
        (pair.Key.Method == selector || pair.Key.ParameterSignature == selector)).Take(2).ToArray();
    if (matches.Length != 1)
        throw new NotSupportedException("No unique supported scalar method with this name and signature.");
    var signature = matches[0].Value;
    var elf = new Arm64Image(Read("lib/arm64-v8a/libil2cpp.so"));
    var address = elf.MethodAddress(args[1], signature.Row);
    var calls = new Lazy<DirectCalls>(() => new DirectCalls(elf, images, methods));
    var code = elf.ReadMethod(address);
    Console.WriteLine(Arm64Leaf.Lift(code, signature.ScalarType, signature.ArgumentCount, address, target => calls.Value.Resolve(target),
        signature.Instance == null ? null : elf.InstanceFields(signature.Instance), elf));
    return 0;
}
catch (Exception error) when (error is IOException or InvalidDataException or FormatException or OverflowException or ArgumentException or NotSupportedException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
