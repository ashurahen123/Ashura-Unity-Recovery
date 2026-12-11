namespace Ashura.NativeRecovery;

public sealed record ManagedCall(string Name, string Assembly, ScalarMethod Signature);

public sealed class DirectCalls
{
    private readonly Dictionary<ulong, ManagedCall> targets = new();

    public DirectCalls(Arm64Image image, string[] assemblies,
        Dictionary<(string Assembly, string Type, string Method), ScalarMethod> methods)
        : this(image, assemblies, methods.ToDictionary(pair => new ScalarMethodKey(pair.Key.Assembly, pair.Key.Type,
            pair.Key.Method, pair.Value.ScalarType, pair.Value.ArgumentCount), pair => pair.Value)) { }

    public DirectCalls(Arm64Image image, string[] assemblies, Dictionary<ScalarMethodKey, ScalarMethod> methods)
    {
        var shared = image.SharedMethods(assemblies);
        var ambiguousTypes = methods.Keys.GroupBy(key => key.Type, StringComparer.Ordinal)
            .Where(group => group.Select(key => key.Assembly).Distinct().Skip(1).Any())
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, method) in methods)
        {
            if (method.Instance != null || !method.Public || ambiguousTypes.Contains(key.Type)) continue;
            ulong address;
            try { address = image.MethodAddress(key.Assembly, method.Row); }
            catch (InvalidDataException) { continue; }
            if (shared.Contains(address)) continue;
            var parts = key.Type.Split('.').Append(key.Method).ToArray();
            if (!parts.All(s => s.Length > 0 && (char.IsLetter(s[0]) || s[0] == '_') &&
                    s.All(c => char.IsLetterOrDigit(c) || c == '_'))) continue;
            string name = "global::" + string.Join(".", parts.Select(s => "@" + s));
            targets.Add(address, new ManagedCall(name, key.Assembly, method));
        }
    }

    public ManagedCall? Resolve(ulong address) => targets.GetValueOrDefault(address);
}
