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
        new("DOTween", "1.1.595", ["05c7f6392c5de77b46bdaebf60591f4ab0878f94dd75e9209554cee1e8d36376",
            "b16f7b8577f29c77ff50f8f3ee898da06980d67b79de0439824e921c00793286",
            "e73d5f8906e5fca96921ce7078ffa168fd61147bb6f4fb167cc1097cf3f5e6d5"]),
        new("DOTween46", "1.1.595", ["716d14544fb5d35227c6607132cd9ba71e35cc242730004561f50ce94612cee1"]),
        new("QRCoder", "1.4.3", ["b708096b005eec2e8e373eb4d8fc6beab0521b78064db9d6ea4aebf26ea03809",
            "e3b603efb409415018c564b04b67cdd3800651c2fea0bf535249cc7b582431d0",
            "16595e5565c2ac99675601d34bcd0821d7d6d51a7c9c61f14a12f5fe074e61cf",
            "8bed7fb1bb64572772d9d6cbc666b0d97e7f5b23bc0a6d1627816f3769527252"]),
        new("UniTask.Addressables", "2.5.10", ["e0b78c1df6945d6b9b83d66ea5f6b9ab219bd4ca8d1619d852a9cd133b5e2422"]),
        new("UnityDebugSheet", "1.5.4", ["34a243e19b6b0fe442a5a9b9fe88f9d825ea38f7820ef5a4fe46858d7fb5a857",
            "87d76c4d52af25d0f6d6508f1828376b81fb7e02b7dacec78cf9306aa3fda268"]),
        new("Zenject", "9.2.0", ["87e15de7139c567d173cb3098cdc322c19b4571c7cde616ee85f7318a3c443d3",
            "a26aca0d92a6048ca93bf61f07d085a0634aaf280cd0450c7d9ff5b5854ce496",
            "0d0f3b1d1d7fcd70b34a7aba3622eca215ca9cf0bdeb578773bab937e7071411",
            "efdd2ef9ec46bf8f2ee9096d40f5f15f727ef39a75a7366f30551efa1f24852c",
            "4e6442eb57f81a83322d1cd9b82273138e2b5308eb30d83747d3966b31a150df",
            "e6dc07ce46b253beb23dc33bc942deaecf4d911fc51dcf8386cc93251841ee17"]),
        new("UniTask", "2.5.10", ["606382be3673c6c3714937a2271f1e33cc7dfa7715c853f6b352a12df5dca690"]),
        new("UniRx", "7.1.0", [
            "9593615bbfa2e7d1ab2758abf1a0667de1e0f0c0d070adbcb2f111390a5c1b81",
            "36ea4f41725e86b0f3e0aa5f9a80323511578e3b23ac6afe8d82878540a3f278"]),
        new("Google.Protobuf", "3.12.4", [
            "2ea258705ac3ed2779c9c7da03b967a529291085cecc355454022bbd0dff753a",
            "ef505e54dd075e70e130127ec0a1ec3ae3971d4ff108dd828e423a359ff8c015",
            "0a077a1dcb3e413cb12272887123a7ced9c2f488b4d609e27e799db536a52ca9",
            "fd6ac05fcc726bb9aae72cea44302b59525b3d92237def08c7fd3998183cc492",
            "41c34a4221f29efb7197ee05e8eb5af91ca0bcb8e6b4d46a37456e05322f37e1",
            "3cd582239c6fb1ef33df9cc0bd160f93431007dcb18d2a891eb5de33d2fe6243",
            "ca84df597a88a3ade233400aaaceb124f6ad0992992ef3efd0f58f8f80186649",
            "bc8f2d72ae1c0124e2f1ab76d120bf25a1f5716a25a23eba43e24e094c859153"])
    ];

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // Only operate on Ashura's newly staged exports, or write into a new standalone directory.
    internal static int Restore(string scripts, string output, Action<string> log, int? phase = null)
    {
        int installed = 0;
        foreach (var runtime in Known)
        {
            // Legacy fingerprints predate closure and list recovery.
            bool legacy = runtime.Name is "UniRx" or "Google.Protobuf";
            int expected = legacy ? 0 : runtime.Name == "Zenject" ? 2 : 1;
            if (phase.HasValue && expected != phase.Value) continue;
            string source = Path.Combine(scripts, runtime.Name);
            string asm = Path.Combine(source, runtime.Name + ".asmdef");
            if (!File.Exists(asm) || Directory.Exists(Path.Combine(source, "Runtime"))) continue;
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
                (System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"\bclass\s+\w+\s*:\s*global::UnityEngine\.(MonoBehaviour|ScriptableObject)\b") ||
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
            foreach (var doc in new[] { "README.md", "readme.txt" })
                zip.GetEntry(doc)?.ExtractToFile(Path.Combine(runtimeDir, doc));
            log($"{runtime.Name}: compatible source {runtime.Version}, {entries.Length} scripts, {originals.Count} unique name matches.");
            installed++;
        }
        return installed;
    }
}
