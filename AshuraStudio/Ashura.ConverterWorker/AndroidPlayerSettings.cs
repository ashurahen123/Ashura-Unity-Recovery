using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Ashura.ConverterWorker;

internal static class AndroidPlayerSettings
{
    internal readonly record struct Manifest(string Package, int Version, int MinSdk, int TargetSdk, bool IsSplit, uint VersionMajor);

    public static void Restore(string project, IEnumerable<string> inputs)
    {
        int architectures = 0;
        Manifest? manifest = null;
        foreach (string input in inputs.Where(p => File.Exists(p) && Path.GetExtension(p).Equals(".apk", StringComparison.OrdinalIgnoreCase)))
        {
            using var apk = ZipFile.OpenRead(input);
            foreach (var (abi, flag) in new[] { ("armeabi-v7a", 1), ("arm64-v8a", 2), ("x86", 4), ("x86_64", 8) })
                if (apk.GetEntry($"lib/{abi}/libil2cpp.so") != null) architectures |= flag;
            if (ReadManifest(apk) is { IsSplit: false } candidate)
            {
                if (manifest.HasValue && candidate != manifest.Value) return;
                manifest = candidate;
            }
        }
        string path = Path.Combine(project, "ProjectSettings", "ProjectSettings.asset");
        if (manifest is not { } android || !File.Exists(path)) return;
        string yaml = File.ReadAllText(path);
        string newline = yaml.Contains("\r\n") ? "\r\n" : "\n";
        yaml = yaml.Replace("\r\n", "\n");
        yaml = Regex.Replace(yaml, @"(?m)^  AndroidBundleVersionCode: \d+$", $"  AndroidBundleVersionCode: {android.Version}");
        if (android.MinSdk > 0)
            yaml = Regex.Replace(yaml, @"(?m)^  AndroidMinSdkVersion: \d+$", $"  AndroidMinSdkVersion: {android.MinSdk}");
        if (android.TargetSdk > 0)
            yaml = Regex.Replace(yaml, @"(?m)^  AndroidTargetSdkVersion: \d+$", $"  AndroidTargetSdkVersion: {android.TargetSdk}");
        yaml = SetAndroidMapping(yaml, "applicationIdentifier", android.Package);
        yaml = Regex.Replace(yaml, @"(?m)^  overrideDefaultApplicationIdentifier: 0$", "  overrideDefaultApplicationIdentifier: 1");
        if (architectures != 0)
        {
            yaml = Regex.Replace(yaml, @"(?m)^  AndroidTargetArchitectures: \d+$", $"  AndroidTargetArchitectures: {architectures}");
            yaml = SetAndroidMapping(yaml, "scriptingBackend", "1");
        }
        File.WriteAllText(path, yaml.Replace("\n", newline));
    }

    private static string SetAndroidMapping(string yaml, string field, string value)
    {
        string header = $"  {field}:";
        return Regex.Replace(yaml, "(?m)^" + header + @"(?: \{\}|(?:\n    [^\n]+)*)$", match =>
        {
            string mapping = match.Value.Replace(" {}", "");
            string row = $"    Android: {value}";
            return Regex.IsMatch(mapping, @"(?m)^    Android:.*$")
                ? Regex.Replace(mapping, @"(?m)^    Android:.*$", row)
                : mapping + "\n" + row;
        });
    }

    internal static Manifest? ReadManifest(ZipArchive apk)
    {
        if (apk.GetEntry("AndroidManifest.xml") is not { Length: > 0 and <= 16777216 } entry) return null;
        using var stream = entry.Open();
        var bytes = new byte[(int)entry.Length];
        stream.ReadExactly(bytes);
        return ParseManifest(bytes);
    }

    // Android resource XML uses offsets relative to each chunk.
    private static Manifest? ParseManifest(byte[] data)
    {
        int U16(int i) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(i));
        uint U32(int i) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i));
        if (data.Length < 8 || U16(0) != 3 || U16(2) != 8 || U32(4) != data.Length) return null;
        int pool = 0, poolEnd = 0;
        string? StringAt(uint index)
        {
            if (pool == 0 || index >= U32(pool + 8)) return null;
            long record = (long)pool + U16(pool + 2) + 4L * index;
            if (record > poolEnd - 4) return null;
            long raw = (long)pool + U32(pool + 20) + U32((int)record);
            if (raw >= poolEnd) return null;
            int i = (int)raw;
            if ((U32(pool + 16) & 256) != 0)
            {
                int Length8()
                {
                    if (i >= poolEnd) return -1;
                    int n = data[i++];
                    return n < 128 ? n : i < poolEnd ? ((n & 127) << 8) | data[i++] : -1;
                }
                if (Length8() < 0) return null;
                int bytes = Length8();
                return bytes >= 0 && bytes < poolEnd - i ? Encoding.UTF8.GetString(data, i, bytes) : null;
            }
            if (i > poolEnd - 2) return null;
            long chars = U16(i);
            i += 2;
            if ((chars & 32768) != 0)
            {
                if (i > poolEnd - 2) return null;
                chars = ((chars & 32767) << 16) | (uint)U16(i);
                i += 2;
            }
            return chars * 2 <= poolEnd - i - 2 ? Encoding.Unicode.GetString(data, i, (int)chars * 2) : null;
        }

        const string androidNamespace = "http://schemas.android.com/apk/res/android";
        string? package = null;
        bool isSplit = false;
        uint versionMajor = 0;
        int version = 0, minSdk = 0, targetSdk = 0, depth = 0;
        for (int p = 8; p <= data.Length - 8;)
        {
            int header = U16(p + 2);
            uint size = U32(p + 4);
            if (header < 8 || size < header || size > data.Length - p) return null;
            int end = p + (int)size;
            if (U16(p) == 1 && header >= 28) { pool = p; poolEnd = end; }
            if (U16(p) == 0x102)
            {
                int node = p + header;
                if (end - node < 20) return null;
                string? element = StringAt(U32(node + 4));
                bool root = depth == 0;
                bool sdk = depth == 1 && element == "uses-sdk";
                if (root && element != "manifest") return null;
                depth++;
                if (!root && !sdk) { p = end; continue; }
                int stride = U16(node + 10), count = U16(node + 12), attrStart = U16(node + 8);
                if (stride < 20 || attrStart < 20 || attrStart + (long)count * stride > end - node) return null;
                for (int j = 0; j < count; j++)
                {
                    int a = node + attrStart + j * stride;
                    string? name = StringAt(U32(a + 4));
                    uint ns = U32(a), value = U32(a + 16);
                    if (root && ns == uint.MaxValue && name == "split") isSplit = true;
                    if (root && ns == uint.MaxValue && name == "package" && data[a + 15] == 3) package = StringAt(value);
                    if (StringAt(ns) != androidNamespace || data[a + 15] is not (16 or 17)) continue;
                    if (root && name == "versionCodeMajor") versionMajor = value;
                    if (value > int.MaxValue) continue;
                    if (root && name == "versionCode") version = (int)value;
                    if (sdk && name == "minSdkVersion") minSdk = (int)value;
                    if (sdk && name == "targetSdkVersion") targetSdk = (int)value;
                }
            }
            else if (U16(p) == 0x103)
            {
                if (depth <= 0) return null;
                if (--depth == 0)
                    return version > 0 && package != null && Regex.IsMatch(package, @"\A[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+\z")
                        ? new Manifest(package, version, minSdk, targetSdk, isSplit, versionMajor) : null;
            }
            p = end;
        }
        return null;
    }
}
