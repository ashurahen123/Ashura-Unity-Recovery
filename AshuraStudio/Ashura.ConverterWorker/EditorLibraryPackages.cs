using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Ashura.ConverterWorker;

internal static class EditorLibraryPackages
{
    // Versions compatible with the 2022.3 editor. Only replace pure code libraries in freshly staged exports.
    private sealed record Library(string Assembly, string Package, string Version, string Signature, bool IsPlugin);
    private static readonly Library[] Libraries =
    [
        new("Unity.Mathematics", "com.unity.mathematics", "1.2.6", "Unity/Mathematics/float3x3.cs", false),
        new("Unity.Timeline", "com.unity.timeline", "1.7.7", "UnityEngine/Timeline/TimelineAsset.cs", false),
        new("Newtonsoft.Json", "com.unity.nuget.newtonsoft-json", "3.2.1", "Newtonsoft/Json/JsonConvert.cs", true),
    ];

    public static void Restore(string project, Action<string> log)
    {
        string versionFile = Path.Combine(project, "ProjectSettings", "ProjectVersion.txt");
        if (!File.Exists(versionFile) || !File.ReadLines(versionFile).Any(l => l.StartsWith("m_EditorVersion: 2022.3.", StringComparison.Ordinal))) return;
        string manifest = Path.Combine(project, "Packages", "manifest.json");
        if (!File.Exists(manifest) || JsonNode.Parse(File.ReadAllText(manifest)) is not JsonObject root ||
            root["dependencies"] is not JsonObject dependencies) return;
        string scripts = Path.Combine(project, "Assets", "Scripts");
        ReferenceContainerSources.Restore(scripts, log);
        RestoreAdjustRuntime(scripts, log);
        RestoreGooglePlayRuntime(scripts, "Google.Play.Common", "1.9.2", log);
        RestoreGooglePlayRuntime(scripts, "Google.Play.Core", "1.8.6", log);
        var candidates = Libraries.Where(lib => File.Exists(Path.Combine(scripts, lib.Assembly, lib.Signature)) &&
            File.Exists(Path.Combine(scripts, lib.Assembly, lib.Assembly + ".asmdef")) && !dependencies.ContainsKey(lib.Package)).ToArray();
        if (candidates.Length == 0) return;
        var owners = new Dictionary<string, Library>(StringComparer.OrdinalIgnoreCase);
        foreach (var lib in candidates)
        {
            foreach (string meta in Directory.EnumerateFiles(Path.Combine(scripts, lib.Assembly), "*.meta", SearchOption.AllDirectories))
            {
                string? line = File.ReadLines(meta).FirstOrDefault(l => l.StartsWith("guid: ", StringComparison.Ordinal));
                if (line != null) owners[line[6..].Trim()] = lib;
            }
        }
        var referenced = new HashSet<Library>();
        var guidPattern = new Regex(@"(?:guid:\s*|GUID:)([a-fA-F0-9]{32})");
        foreach (string directory in new[] { Path.Combine(project, "Assets"), Path.Combine(project, "ProjectSettings") })
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            // Exported serialized assets are Unity YAML. GUID-based assembly references also occur in JSON.
            // Unity metadata, generated code and media do not store serialized
            // YAML object references. Avoid opening thousands of these on large exports.
            if (Path.GetExtension(file).ToLowerInvariant() is ".meta" or ".cs" or ".png" or ".jpg"
                or ".wav" or ".ogg" or ".bundle" or ".dll" or ".mp4") continue;
            using var stream = File.OpenRead(file);
            var prefix = new byte[5];
            bool yaml = stream.Read(prefix) == prefix.Length && prefix.AsSpan().SequenceEqual("%YAML"u8);
            if (!yaml && Path.GetExtension(file) is not (".asmdef" or ".asmref")) continue;
            stream.Position = 0;
            using var reader = new StreamReader(stream);
            // Scene and mesh files may exceed 100 MB. Unity writes each GUID
            // on one line. Bound memory even for very long vertex data lines.
            char[] block = System.Buffers.ArrayPool<char>.Shared.Rent(65536);
            try
            {
                int tail = 0, count;
                while ((count = reader.ReadBlock(block, tail, block.Length - tail)) != 0)
                {
                    int size = count + tail;
                    var span = block.AsSpan(0, size);
                    if (span.Contains("guid:", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (Match m in guidPattern.Matches(new string(span)))
                            if (owners.TryGetValue(m.Groups[1].Value, out var lib)) referenced.Add(lib);
                    }
                    if (referenced.Count == candidates.Length) return;
                    tail = Math.Min(128, size);
                    span[^tail..].CopyTo(block);
                }
            }
            finally { System.Buffers.ArrayPool<char>.Shared.Return(block); }
        }
        var restored = candidates.Where(lib => !referenced.Contains(lib)).ToArray();
        if (restored.Length == 0) return;
        foreach (var lib in restored)
        {
            dependencies[lib.Package] = lib.Version;
            Directory.Delete(Path.Combine(scripts, lib.Assembly), recursive: true);
            File.Delete(Path.Combine(scripts, lib.Assembly + ".meta"));
            log($"Unity Package Manager: {lib.Assembly} -> {lib.Package}@{lib.Version}");
        }
        var plugins = restored.Where(l => l.IsPlugin).Select(l => l.Assembly).ToHashSet(StringComparer.Ordinal);
        // Auto-referenced plugin DLLs do not have an asmdef to place in references[].
        foreach (string file in Directory.EnumerateFiles(scripts, "*.asmdef", SearchOption.AllDirectories))
        {
            if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject asm || asm["references"] is not JsonArray refs) continue;
            var remove = refs.Where(r => r != null && plugins.Contains(r.GetValue<string>())).ToArray();
            if (remove.Length == 0) continue;
            foreach (var item in remove) refs.Remove(item);
            File.WriteAllText(file, asm.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        File.WriteAllText(manifest, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    // Match the complete exported type inventory. Retain every existing script path and Unity GUID.
    private static void RestoreGooglePlayRuntime(string scripts, string assembly, string version, Action<string> log)
    {
        string directory = Path.Combine(scripts, assembly);
        if (!File.Exists(Path.Combine(directory, assembly + ".asmdef"))) return;
        using var resource = typeof(EditorLibraryPackages).Assembly.GetManifestResourceStream(assembly + "." + version);
        if (resource == null) return;
        using var zip = new ZipArchive(resource);
        var sources = zip.Entries.Where(e => e.Name.EndsWith(".cs", StringComparison.Ordinal)).ToDictionary(e => e.Name);
        var matches = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
        {
            string name = Path.GetFileName(file);
            if (name == "_PrivateImplementationDetails_.cs") continue;
            name = Regex.Replace(name, @"`\d+\.cs$", ".cs");
            if (!sources.ContainsKey(name) || !matches.TryAdd(name, file)) return;
        }
        if (matches.Count != sources.Count) return;
        foreach (var (name, file) in matches) sources[name].ExtractToFile(file, overwrite: true);
        zip.GetEntry("LICENSE")!.ExtractToFile(Path.Combine(directory, assembly + "-LICENSE.txt"), overwrite: true);
        log($"{assembly}: installed compatible Google Play runtime source {version}, retaining component GUIDs.");
    }
    private static void RestoreAdjustRuntime(string scripts, Action<string> log)
    {
        string assembly = Path.Combine(scripts, "AdjustSdk.Scripts");
        string runtime = Path.Combine(assembly, "AdjustSdk");
        string android = Path.Combine(runtime, "AdjustAndroid.cs");
        if (!File.Exists(android) || !File.Exists(Path.Combine(assembly, "AdjustSdk.Scripts.asmdef")) ||
            !File.ReadAllText(android).Contains("const string sdkPrefix = \"unity5.0.5\"", StringComparison.Ordinal)) return;
        using var resource = typeof(EditorLibraryPackages).Assembly.GetManifestResourceStream("Adjust.Runtime.5.0.5");
        if (resource == null) return;
        using var zip = new ZipArchive(resource);
        var official = zip.Entries.Where(e => e.Name.EndsWith(".cs", StringComparison.Ordinal)).ToDictionary(e => e.Name);
        // These metadata types share official source files or are compiler-generated.
        var merged = new HashSet<string>(StringComparer.Ordinal) {
            "JSONClass.cs", "JSONNode.cs", "JSONArray.cs", "JSONBinaryTag.cs", "JSONLazyCreator.cs",
            "JSONData.cs", "JSON.cs", "AdjustEnvironmentExtension.cs", "AdjustLogLevelExtension.cs", "_PrivateImplementationDetails_.cs"
        };
        string[] files = Directory.GetFiles(assembly, "*.cs", SearchOption.AllDirectories);
        if (files.GroupBy(f => Path.GetFileName(f)).Any(g => g.Count() > 1) ||
            files.Any(f => !official.ContainsKey(Path.GetFileName(f)) && !merged.Contains(Path.GetFileName(f)))) return;
        var existing = files.ToDictionary(f => Path.GetFileName(f));
        foreach (var (name, entry) in official)
            entry.ExtractToFile(existing.GetValueOrDefault(name) ?? Path.Combine(runtime, name), overwrite: true);
        foreach (string name in merged)
        {
            if (!existing.TryGetValue(name, out var file)) continue;
            File.Delete(file);
            File.Delete(file + ".meta");
        }
        zip.GetEntry("LICENSE")!.ExtractToFile(Path.Combine(assembly, "Adjust-LICENSE.txt"), overwrite: true);
        log("Adjust SDK 5.0.5: restored official runtime scripts and retained component GUIDs.");
    }
}
