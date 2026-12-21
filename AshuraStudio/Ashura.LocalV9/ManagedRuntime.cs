using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ashura.LocalV9;

internal static class ManagedRuntime
{
    private sealed record Runtime(string Name, string Version, string[] Digests);
    // Fingerprints are of exported C# (not APKs). Never replace by assembly name alone.
    private static readonly Runtime[] Known =
    [
        new("UniRx", "7.1.0", [
            "9593615bbfa2e7d1ab2758abf1a0667de1e0f0c0d070adbcb2f111390a5c1b81",
            "36ea4f41725e86b0f3e0aa5f9a80323511578e3b23ac6afe8d82878540a3f278"]),
        new("Google.Protobuf", "3.12.4", [
            "0a077a1dcb3e413cb12272887123a7ced9c2f488b4d609e27e799db536a52ca9",
            "fd6ac05fcc726bb9aae72cea44302b59525b3d92237def08c7fd3998183cc492"])
    ];

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // Only operate on Ashura's newly staged exports, or write into a new standalone directory.
    internal static int Restore(string scripts, string output, Action<string> log)
    {
        int installed = 0;
        foreach (var runtime in Known)
        {
            string source = Path.Combine(scripts, runtime.Name);
            string asm = Path.Combine(source, runtime.Name + ".asmdef");
            if (!File.Exists(asm)) continue;
            using var definition = JsonDocument.Parse(File.ReadAllText(asm));
            if (!definition.RootElement.TryGetProperty("name", out var name) || name.GetString() != runtime.Name) continue;
            var files = Directory.GetFiles(source, "*.cs", SearchOption.AllDirectories)
                .ToDictionary(p => Path.GetRelativePath(source, p).Replace('\\','/'), StringComparer.Ordinal);
            string digest = Hash(string.Concat(files.Keys.Order(StringComparer.Ordinal).Select(key =>
                key + "\n" + Hash(File.ReadAllText(files[key]).ReplaceLineEndings("\n")) + "\n")));
            if (!runtime.Digests.Contains(digest))
            {
                log($"{runtime.Name}: unverified source inventory {digest}, skipped.");
                continue;
            }
            using var stream = typeof(ManagedRuntime).Assembly.GetManifestResourceStream(runtime.Name + "." + runtime.Version)
                ?? throw new InvalidDataException(runtime.Name);
            using var zip = new ZipArchive(stream);
            string target = Path.Combine(output, runtime.Name);
            string runtimeDir = Path.Combine(target, "Runtime");
            if (Directory.Exists(runtimeDir)) continue;
            var entries = zip.Entries.Where(e => e.Name.EndsWith(".cs", StringComparison.Ordinal)).ToArray();
            var byName = entries.GroupBy(e => e.Name).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
            var originals = files.Values.GroupBy(p => Path.GetFileName(p)).Where(g => g.Count() == 1 && byName.ContainsKey(g.Key))
                .ToDictionary(g => byName[g.Key], g => g.Single());
            if (files.Values.Any(f => !originals.ContainsValue(f) &&
                (File.ReadAllText(f).Contains(": global::UnityEngine.MonoBehaviour") ||
                 File.ReadAllText(f).Contains(": global::UniRx.Triggers.ObservableTriggerBase")))) continue;
            Directory.CreateDirectory(runtimeDir);
            if (scripts != output)
            {
                File.Copy(asm, Path.Combine(target, Path.GetFileName(asm)));
                if (File.Exists(asm + ".meta")) File.Copy(asm + ".meta", Path.Combine(target, Path.GetFileName(asm) + ".meta"));
            }
            foreach (var entry in entries)
            {
                string dest = Path.GetFullPath(Path.Combine(runtimeDir, entry.FullName));
                if (!dest.StartsWith(Path.GetFullPath(runtimeDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest);
                if (originals.TryGetValue(entry, out var old) && File.Exists(old + ".meta"))
                    File.Copy(old + ".meta", dest + ".meta");
            }
            zip.GetEntry("LICENSE")!.ExtractToFile(Path.Combine(runtimeDir, "LICENSE.txt"));
            if (scripts == output)
                foreach (string file in files.Values)
                {
                    File.Delete(file);
                    File.Delete(file + ".meta");
                }
            log($"{runtime.Name}: compatible source {runtime.Version}, {entries.Length} scripts, {originals.Count} unique name matches.");
            installed++;
        }
        return installed;
    }
}
