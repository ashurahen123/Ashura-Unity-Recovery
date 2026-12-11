using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ashura.ConverterWorker;

internal static class BurstUnsafeLibrary
{
    private const string AssemblyName = "Unity.Burst.Unsafe";
    private const string VerifiedVersion = "1.8.24";
    private const string DllHash = "9d9c1ff52411decbee5d9f0d1cd61ebeaa222077aa77a52101ea3debafae98e2";
    private static readonly Dictionary<string, string> Sources = new(StringComparer.Ordinal)
    {
        ["Properties/AssemblyInfo.cs"] = "f6b0ed403bf4b3c49e15780c6c8f145a3c85b2e8fe121a4bbe2fe523d6853ff1",
        ["System/Runtime/CompilerServices/IsReadOnlyAttribute.cs"] = "80eeca844c3ccc748c7d7b5aea9a9770fef8de8acb28d19ff5232f24bee5a30e",
        ["System/Runtime/Versioning/NonVersionableAttribute.cs"] = "3b8171f887665979fbd3b4f653058807e80a2bfb81fb7c352545a3ff5df1d532",
        ["Unity/Burst/Unsafe.cs"] = "44a69b075cb6e9bbd72137494f5280e8ab4ba0e06549682e331d6ca5137460ff"
    };

    internal static bool MatchesPackage(ReadOnlySpan<byte> metadata)
    {
        ReadOnlySpan<byte> prefix = "com.unity.burst@"u8;
        bool seen = false;
        int offset;
        while ((offset = metadata.IndexOf(prefix)) >= 0)
        {
            metadata = metadata[(offset + prefix.Length)..];
            if (!metadata.StartsWith("1.8.24/"u8) && !metadata.StartsWith("1.8.24\\"u8)) return false;
            seen = true;
        }
        return seen;
    }

    internal static void Restore(string project, Action<string> log)
    {
        string assets = Path.Combine(project, "Assets");
        string folder = Path.Combine(assets, "Scripts", AssemblyName);
        string definition = Path.Combine(folder, AssemblyName + ".asmdef");
        if (!File.Exists(definition) || Directory.EnumerateFiles(assets, AssemblyName + ".dll", SearchOption.AllDirectories).Any()) return;
        string[] files = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories);
        if (files.Length != Sources.Count || files.Any(path =>
            !Sources.TryGetValue(Path.GetRelativePath(folder, path).Replace('\\','/'), out var expected) ||
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(path).ReplaceLineEndings("\n")))) != expected)) return;

        var cached = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unity", "cache", "packages", "packages.unity.com");
        if (!Directory.Exists(cached)) return;
        string dllName = AssemblyName + ".dll";
        var candidates = Directory.GetDirectories(cached, "com.unity.burst@*").OrderByDescending(p => Path.GetFileName(p) == "com.unity.burst@" + VerifiedVersion);
        string? source = candidates.FirstOrDefault(p => File.Exists(Path.Combine(p, dllName)) &&
            File.Exists(Path.Combine(p, "LICENSE.md")) && Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(p, dllName)))) == DllHash);
        if (source == null) { log($"No cached DLL matching Burst {VerifiedVersion}. Keeping the exported {AssemblyName} scripts."); return; }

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
        File.Copy(Path.Combine(source, dllName), Path.Combine(folder, dllName));
        File.Copy(Path.Combine(source, "LICENSE.md"), Path.Combine(folder, "Burst-LICENSE.txt"));
        foreach (var update in updates)
            File.WriteAllText(update.File, update.Definition.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        foreach (var file in files.Append(definition)) { File.Delete(file); File.Delete(file + ".meta"); }
        log($"Restored {dllName} verified against com.unity.burst@{VerifiedVersion} (SHA-256 {DllHash}).");
    }
}
