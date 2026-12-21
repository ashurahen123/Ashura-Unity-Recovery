using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Ashura.LocalV9;

// Only called on a fresh export; never install packages globally or change the cache.
internal static class CachedUnityRuntime
{
    internal record Package(string Name, string Version, string Assembly, string Folder, string Inventory, string Hash);
    private static readonly Package[] Known =
    [
        new("com.unity.barracuda", "3.0.0", "Unity.Barracuda", "Barracuda/Runtime/Core",
            "590c9539d6826e8af55b7d76b3ddc00ab77a5e7bbdf50179f1b6d4c4f416664d", "760b7ddd59db7576378e13b46b0ba4c002de2030ac0c886c95fc6968db9a0355"),
        new("com.unity.barracuda", "3.0.0", "Unity.Barracuda.BurstBLAS", "Barracuda/Runtime/Plugins/Burst",
            "627cf87829935e79e745dfb7aec7aade3f152c26aae686fb340f24ef2b0f13b0", "aaf40ffc5f982210c3e92c4cceff45d5ea49ba78874f2f6ee5e1fa2c07dc4fab"),
        new("com.unity.ugui", "1.0.0", "UnityEngine.UI", "Runtime",
            "4026034677f6132a8e75faa87721d1a87a783c2219c7c62e1ccf562f8287c51a", "854b08435d28b41d105604be557a2c393c2ecae4a986fce4427817f3de18bb82"),
        new("com.unity.burst", "1.8.21", "Unity.Burst", "Runtime",
            "3c0c7dae024117962a03cef64de95e8988bcf8714993e4ccfd82e303f2fa183e", "24c87be15bb182cb0e8d05533995726b0380bbf14efc2baa57da50acc43c9c3f"),
        new("com.unity.collections", "1.4.0", "Unity.Collections", "Unity.Collections",
            "806f4b71299e20eebf4d7fb446a99289ab9ea3857c1df5e6c70bd720ae9cc89c", "e9955acc8dbb07bf82f93b586c9f9442e4971a97b0fec44dac6a8670a5456e9c"),
        new("com.unity.inputsystem", "1.14.0", "Unity.InputSystem", "InputSystem",
            "0a7f4bb4b2ca5b3b2802f264aa57a3a1424dfb7408b3fe53c81a43f6763d7491", "160cf09811a051f33849b6492896f0e41c1386c0f453bbb12674e24ff9a2e314"),
        new("com.unity.textmeshpro", "3.0.7", "Unity.TextMeshPro", "Scripts/Runtime",
            "7fd9f7949607346e233df92e09dd99260cfca82708d5d177aead04f0c5252b41", "9a97a8751abd3a081591630d0aacafcee0cb5f3eebd8a6c51d647a5b97391479")
    ];

    internal static Package[] Identify(byte[] metadata)
    {
        var result = new List<Package>();
        foreach (var p in Known)
        {
            var prefix = Encoding.ASCII.GetBytes(p.Name + "@");
            ReadOnlySpan<byte> rest = metadata;
            var versions = new HashSet<string>();
            while (rest.IndexOf(prefix) is int i && i >= 0)
            {
                rest = rest[(i + prefix.Length)..];
                int end = rest.IndexOfAny((byte)'/', (byte)'\\', (byte)0);
                if (end is <= 0 or > 32) continue;
                string version = Encoding.ASCII.GetString(rest[..end]);
                if (version.Count(c => c == '.') >= 2) versions.Add(version);
            }
            if (versions.SetEquals([p.Version])) result.Add(p);
        }
        return result.ToArray();
    }

    static Dictionary<string,string> Inventory(string dir) => Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
        .Where(f => !f.Contains(Path.DirectorySeparatorChar + "InputForUI" + Path.DirectorySeparatorChar))
        .ToDictionary(f => Path.GetRelativePath(dir, f).Replace('\\','/'), StringComparer.Ordinal);
    static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static IEnumerable<string> Candidates(Package p, string cache)
    {
        if (p.Name == "com.unity.ugui")
        {
            var editors = new List<string?> {Environment.GetEnvironmentVariable("UNITY_EDITOR_PATH")};
            try
            {
                string hub = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"UnityHub","editors-v2.json");
                if (File.Exists(hub))
                {
                    using var data = System.Text.Json.JsonDocument.Parse(File.ReadAllText(hub));
                    foreach (var item in data.RootElement.GetProperty("data").EnumerateArray())
                        if (item.GetProperty("version").GetString()?.StartsWith("2022.3.", StringComparison.Ordinal) == true)
                            editors.AddRange(item.GetProperty("location").EnumerateArray().Select(loc => loc.GetString()));
                }
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or KeyNotFoundException or System.Text.Json.JsonException or UnauthorizedAccessException) { }
            foreach (var editor in editors.Where(e => !string.IsNullOrEmpty(e) && Path.IsPathFullyQualified(e) && File.Exists(e)))
                yield return Path.Combine(Path.GetDirectoryName(editor!)!, "Data","Resources","PackageManager","BuiltInPackages",p.Name);
        }
        foreach (var registry in new[] {"packages.unity.com","packages.unity.cn"})
            yield return Path.Combine(cache,registry,p.Name + "@" + p.Version);
    }

    internal static void Install(string scripts, Package[] matches, Action<string> log)
    {
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unity", "cache", "packages");
        foreach (var p in matches)
        {
            string dir = Path.Combine(scripts, p.Assembly);
            string target = Path.Combine(dir, "PackageRuntime");
            if (!File.Exists(Path.Combine(dir, p.Assembly + ".asmdef")) || Directory.Exists(target)) continue;
            if (p.Assembly == "Unity.Burst" && !File.Exists(Path.Combine(scripts, "Unity.Burst.Unsafe", "Unity.Burst.Unsafe.dll"))) continue;
            if (p.Assembly == "Unity.Collections" && !File.Exists(Path.Combine(scripts, "Unity.Collections.LowLevel.ILSupport", "Unity.Collections.LowLevel.ILSupport.dll"))) continue;
            var original = Inventory(dir);
            if (Hash(Encoding.UTF8.GetBytes(string.Concat(original.Keys.Order(StringComparer.Ordinal).Select(k => k + "\n")))) != p.Inventory) continue;
            if (p.Assembly == "Unity.TextMeshPro" && !Directory.Exists(Path.Combine(scripts, "UnityEngine.UI","PackageRuntime"))) continue;
            foreach (var package in Candidates(p,cache))
            {
                string root = Path.Combine(package, p.Folder);
                if (!Directory.Exists(root) || !File.Exists(Path.Combine(package,"LICENSE.md"))) continue;
                var sources = Inventory(root);
                string digest = Hash(Encoding.UTF8.GetBytes(string.Concat(sources.Keys.Order(StringComparer.Ordinal)
                    .Select(k => k + "\n" + Hash(File.ReadAllBytes(sources[k])) + "\n"))));
                if (digest != p.Hash) continue;
                var unique = sources.Keys.GroupBy(k => Path.GetFileName(k)).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
                var pairs = original.Values.GroupBy(f => Path.GetFileName(f)).Where(g => g.Count() == 1 && unique.ContainsKey(g.Key))
                    .ToDictionary(g => unique[g.Key], g => g.Single());
                if (original.Values.Except(pairs.Values).Any(f => Regex.IsMatch(File.ReadAllText(f),
                    @"class\s+\w+\s*:\s*global::UnityEngine\.(MonoBehaviour|ScriptableObject)\b"))) break;
                foreach (var (name,file) in sources)
                {
                    string dest = Path.Combine(target,name);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    if (p.Assembly == "Unity.InputSystem" && File.ReadAllText(file).Contains("UNITY_INPUT_SYSTEM_ENABLE_UI") &&
                        File.Exists(Path.Combine(scripts,"UnityEngine.UI","UnityEngine.UI.asmdef")))
                        File.WriteAllText(dest,"#define UNITY_INPUT_SYSTEM_ENABLE_UI\n" + File.ReadAllText(file).Replace("using UnityEditor.EventSystems;", ""));
                    else File.Copy(file,dest);
                    if (pairs.TryGetValue(name, out var old) && File.Exists(old + ".meta")) File.Copy(old + ".meta",dest + ".meta");
                }
                File.Copy(Path.Combine(package,"LICENSE.md"),Path.Combine(target,"LICENSE.md"));
                foreach (var old in original.Values)
                {
                    File.Delete(old);
                    File.Delete(old + ".meta");
                }
                if (p.Assembly == "Unity.Collections")
                {
                    // The registration pass adds an internal marker that is not public in the source package.
                    foreach (var stub in Directory.EnumerateFiles(scripts,"__JobReflectionRegistrationOutput__*.cs", SearchOption.AllDirectories))
                    {
                        var text = File.ReadAllText(stub);
                        if (text.Contains("[global::Unity.Jobs.DOTSCompilerGenerated]") &&
                            text.Contains("class " + Path.GetFileNameWithoutExtension(stub)))
                            File.WriteAllText(stub, text.Replace("[global::Unity.Jobs.DOTSCompilerGenerated]", ""));
                    }
                }
                log($"Unity cache: {p.Name}@{p.Version} ({sources.Count} scripts, {pairs.Count} unique matches)");
                break;
            }
        }
    }
}
