using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ashura.ConverterWorker;

internal static class BurstUnsafeLibrary
{
    internal sealed record Package(string Assembly, string Name, string Version, string DllHash,
        Dictionary<string, string> Sources, string Subfolder = "");

    private static readonly Dictionary<string, string> BurstSources = new(StringComparer.Ordinal)
    {
        ["Properties/AssemblyInfo.cs"] = "f6b0ed403bf4b3c49e15780c6c8f145a3c85b2e8fe121a4bbe2fe523d6853ff1",
        ["System/Runtime/CompilerServices/IsReadOnlyAttribute.cs"] = "80eeca844c3ccc748c7d7b5aea9a9770fef8de8acb28d19ff5232f24bee5a30e",
        ["System/Runtime/Versioning/NonVersionableAttribute.cs"] = "3b8171f887665979fbd3b4f653058807e80a2bfb81fb7c352545a3ff5df1d532",
        ["Unity/Burst/Unsafe.cs"] = "44a69b075cb6e9bbd72137494f5280e8ab4ba0e06549682e331d6ca5137460ff"
    };

    private static readonly Package[] Known =
    [
        new("Unity.Burst.Unsafe", "com.unity.burst", "1.8.24", BurstHash, BurstSources),
        new("Unity.Burst.Unsafe", "com.unity.burst", "1.8.21", BurstHash, BurstSources),
        new("Unity.Collections.LowLevel.ILSupport", "com.unity.collections", "1.4.0",
            "dbd7fb37e353bf6609938be1565c14c952ff6b6a67d2e6436ae3147a084d40f1",
            new(StringComparer.Ordinal)
            {
                ["Properties/AssemblyInfo.cs"] = "646fc480d2e91ce26e6eac99ecb0f65f72d3d064efdc6e7860e0a7f681b3c060",
                ["Microsoft/CodeAnalysis/EmbeddedAttribute.cs"] = "1003bc23dee8607542901fe2a43b9fa589a008025becc10ba0c3c3002175db08",
                ["System/Runtime/CompilerServices/IsReadOnlyAttribute.cs"] = "f83ee77c6333c39abefc62d981b36295320f932a54f83a342fc78b26838b8a98",
                ["Unity/Collections/LowLevel/Unsafe/ILSupport.cs"] = "5b032e3b19bce1f6c060324bdb6baf5d80f6b06971196e9bb493f2e132d7e92e"
            }, "Unity.Collections.LowLevel.ILSupport")
    ];
    private const string BurstHash = "9d9c1ff52411decbee5d9f0d1cd61ebeaa222077aa77a52101ea3debafae98e2";

    internal static Package[] Identify(byte[] metadata) => Known.Where(p => Matches(metadata, p)).ToArray();

    private static bool Matches(ReadOnlySpan<byte> metadata, Package package)
    {
        var prefix = Encoding.UTF8.GetBytes(package.Name + "@");
        var version = Encoding.UTF8.GetBytes(package.Version);
        bool seen = false;
        int offset;
        while ((offset = metadata.IndexOf(prefix)) >= 0)
        {
            metadata = metadata[(offset + prefix.Length)..];
            if (!metadata.StartsWith(version) || metadata.Length <= version.Length ||
                metadata[version.Length] is not (47 or 92)) return false;
            seen = true;
        }
        return seen;
    }

    private static string SourceHash(string path)
    {
        string text = File.ReadAllText(path).ReplaceLineEndings("\n");
        // Only these compiler attribute declarations changed visibility in 9.5.
        if (Path.GetFileName(path) == "IsReadOnlyAttribute.cs")
            text = text.Replace("internal sealed class IsReadOnlyAttribute", "public sealed class IsReadOnlyAttribute");
        if (Path.GetFileName(path) == "EmbeddedAttribute.cs")
            text = text.Replace("public sealed class EmbeddedAttribute", "internal sealed class EmbeddedAttribute");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    internal static void Restore(string project, Package package, Action<string> log)
    {
        string AssemblyName = package.Assembly;
        var Sources = package.Sources;
        string assets = Path.Combine(project, "Assets");
        string folder = Path.Combine(assets, "Scripts", AssemblyName);
        string definition = Path.Combine(folder, AssemblyName + ".asmdef");
        if (!File.Exists(definition) || Directory.EnumerateFiles(assets, AssemblyName + ".dll", SearchOption.AllDirectories).Any()) return;
        string[] files = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories);
        if (files.Length != Sources.Count || files.Any(path =>
            !Sources.TryGetValue(Path.GetRelativePath(folder, path).Replace('\\','/'), out var expected) ||
            SourceHash(path) != expected)) return;

        string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unity", "cache", "packages");
        string dllName = AssemblyName + ".dll";
        string? source = null;
        foreach (string registry in new[] { "packages.unity.com", "packages.unity.cn" })
        {
            string root = Path.Combine(cache, registry);
            if (!Directory.Exists(root)) continue;
            source = Directory.GetDirectories(root, package.Name + "@*")
                .OrderByDescending(p => Path.GetFileName(p) == package.Name + "@" + package.Version)
                .FirstOrDefault(p => File.Exists(Path.Combine(p, package.Subfolder, dllName)) &&
                    File.Exists(Path.Combine(p, "LICENSE.md")) &&
                    Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(p, package.Subfolder, dllName)))) == package.DllHash);
            if (source != null) break;
        }
        if (source == null) { log($"No verified local DLL for {package.Name}@{package.Version}. Keeping {AssemblyName}."); return; }

        string? guid = File.Exists(definition + ".meta") ? File.ReadLines(definition + ".meta").FirstOrDefault(l => l.StartsWith("guid: "))?[6..].Trim() : null;

        bool ReferencesAssembly(string? value) => value == AssemblyName || (guid != null && string.Equals(value, "GUID:" + guid, StringComparison.OrdinalIgnoreCase));
        foreach (var path in Directory.EnumerateFiles(assets, "*.asmref", SearchOption.AllDirectories))
            if (ReferencesAssembly(JsonNode.Parse(File.ReadAllText(path))?["reference"]?.GetValue<string>())) return;

        var updates = new List<(string File, JsonObject Definition)>();
        foreach (var path in Directory.EnumerateFiles(assets, "*.asmdef", SearchOption.AllDirectories))
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject asm || asm["references"] is not JsonArray refs) continue;
            var old = refs.Where(r => ReferencesAssembly(r?.GetValue<string>())).ToArray();
            if (old.Length == 0) continue;
            foreach (var item in old) refs.Remove(item);
            if (asm["overrideReferences"]?.GetValue<bool>() == true)
            {
                var plugins = asm["precompiledReferences"] as JsonArray ?? new JsonArray();
                if (!plugins.Any(p => p?.GetValue<string>() == dllName)) plugins.Add(dllName);
                if (asm["precompiledReferences"] == null) asm["precompiledReferences"] = plugins;
            }
            updates.Add((path, asm));
        }
        // Unity imports the managed DLL as an auto-referenced plugin. All mutations are
        // confined to the export staging directory, before the project is published.
        File.Copy(Path.Combine(source, package.Subfolder, dllName), Path.Combine(folder, dllName));
        File.Copy(Path.Combine(source, "LICENSE.md"), Path.Combine(folder, AssemblyName + "-LICENSE.txt"));
        foreach (var update in updates)
            File.WriteAllText(update.File, update.Definition.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        foreach (var file in files.Append(definition)) { File.Delete(file); File.Delete(file + ".meta"); }
        log($"Restored {dllName} verified against {package.Name}@{package.Version} (SHA-256 {package.DllHash}).");
    }
}
