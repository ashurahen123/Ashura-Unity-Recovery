using Ashura.ConverterWorker;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Ashura.LocalV9;

// Keep the original APKs for manifest and code recovery. Only the resource
// loader needs a unified Android directory for files spanning package splits.
internal static class AndroidPackageSet
{
    internal static List<string> Select(List<string> paths, string root, Action<string> log)
    {
        paths.Sort(StringComparer.Ordinal);
        string Relative(string p) => Path.GetRelativePath(root, p).Replace('\\', '/');
        bool IsStandalone(string p) =>
            Relative(p).StartsWith("standalones/", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(p).Equals("universal.apk", StringComparison.OrdinalIgnoreCase);
        if (paths.Any(p => Relative(p).StartsWith("splits/", StringComparison.OrdinalIgnoreCase)
                           && Path.GetExtension(p).Equals(".apk", StringComparison.OrdinalIgnoreCase)))
        {
            int ignored = paths.RemoveAll(IsStandalone);
            if (ignored > 0) log($"使用 splits 分包集，排除 {ignored} 个独立安装变体。");
        }
        return paths;
    }

    internal static List<string> Prepare(List<string> paths, string work, Action<string> log)
    {
        if (paths.Count < 2) return paths;
        string root = Path.Combine(work, "android");
        Directory.CreateDirectory(root);
        var owner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fragments = new Dictionary<string, SortedSet<int>>(StringComparer.OrdinalIgnoreCase);
        var extras = new List<string>();
        AndroidPlayerSettings.Manifest? identity = null;
        string? baseName = null;
        foreach (string path in paths)
        {
            bool apk = Path.GetExtension(path).Equals(".apk", StringComparison.OrdinalIgnoreCase);
            if (!apk && !IsZip(path))
            {
                extras.Add(path); // An OBB can itself be a Unity bundle.
                continue;
            }
            using var archive = ZipFile.OpenRead(path);
            string label = Path.GetRelativePath(Path.Combine(work, "unpacked"), path);
            if (apk && AndroidPlayerSettings.ReadManifest(archive) is { } id)
            {
                if (identity is { } first && (first.Package != id.Package ||
                    first.Version != id.Version || first.VersionMajor != id.VersionMajor))
                    throw new InvalidDataException($"分包应用或版本不同：{first.Package} / {id.Package}（{label}）。请分别导入。");
                identity ??= id;
                if (!id.IsSplit)
                {
                    if (baseName != null)
                        throw new InvalidDataException($"发现多个主包：{baseName}、{label}。请选择同一安装变体。");
                    baseName = label;
                }
            }

            foreach (var entry in archive.Entries)
            {
                if (entry.Name.Length == 0) continue;
                string key = entry.FullName.Replace('\\', '/');
                if (!key.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) &&
                    !key.StartsWith("lib/", StringComparison.OrdinalIgnoreCase))
                {
                    if (!apk) key = "assets/" + key;
                    else continue;
                }
                if (key.Split('/').Any(s => s.Length == 0 || s is "." or ".." ||
                    s.EndsWith('.') || s.EndsWith(' ') || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                    throw new InvalidDataException($"无效分包资源路径：{key}");
                string dest = Path.GetFullPath(Path.Combine(root, key));
                if (!dest.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"无效分包资源路径：{key}");
                if (owner.TryGetValue(key, out var previous))
                {
                    using var earlier = File.OpenRead(dest);
                    using var current = entry.Open();
                    if (earlier.Length != entry.Length ||
                        !SHA256.HashData(earlier).AsSpan().SequenceEqual(SHA256.HashData(current)))
                        throw new InvalidDataException($"分包资源冲突：{key}（{previous} / {label}）。请只提供一组匹配的分包。");
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest);
                owner.Add(key, label);
                int marker = key.LastIndexOf(".split", StringComparison.OrdinalIgnoreCase);
                if (marker > 0 && key.StartsWith("assets/bin/Data/", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(key.AsSpan(marker + 6), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int index))
                {
                    string prefix = key[..marker];
                    if (!fragments.TryGetValue(prefix, out var group)) fragments[prefix] = group = [];
                    group.Add(index);
                }
            }
        }
        if (!Directory.Exists(Path.Combine(root, "assets", "bin", "Data"))) return paths;
        foreach (var (prefix, parts) in fragments)
        {
            int next = 0;
            foreach (int index in parts)
            {
                if (index != next) throw new InvalidDataException($"缺少分片：{prefix}.split{next}，请补齐分包。");
                next++;
            }
        }
        log($"分包合并完成：{owner.Count} 个文件，{fragments.Count} 组 Unity 分片。");
        return [root, .. extras];
    }

    // Android stores StreamingAssets directly below assets/, not only below
    // assets/StreamingAssets/. The engine's assets/bin/Data is already imported.
    internal static void RestoreStreaming(string? data, string project, Action<string> log)
    {
        if (string.IsNullOrEmpty(data)) return;
        var dir = new DirectoryInfo(data);
        if (!dir.Name.Equals("Data", StringComparison.OrdinalIgnoreCase) ||
            dir.Parent is not { Name: "bin", Parent: { } assets } ||
            !assets.Name.Equals("assets", StringComparison.OrdinalIgnoreCase)) return;
        string output = Path.Combine(project, "Assets", "StreamingAssets");
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        int count = 0;
        long bytes = 0;
        foreach (var item in assets.EnumerateFileSystemInfos())
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0 ||
                item.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                item.Name.Equals("StreamingAssets", StringComparison.OrdinalIgnoreCase)) continue;
            IEnumerable<FileInfo> files = item is DirectoryInfo folder
                ? folder.EnumerateFiles("*", options) : [(FileInfo)item];
            foreach (var file in files)
            {
                string relative = Path.GetRelativePath(assets.FullName, file.FullName);
                if (file.Extension.Equals(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                string dest = Path.Combine(output, relative);
                if (File.Exists(dest))
                {
                    using var old = File.OpenRead(dest);
                    using var incoming = file.OpenRead();
                    if (old.Length != incoming.Length ||
                        !SHA256.HashData(old).AsSpan().SequenceEqual(SHA256.HashData(incoming)))
                        throw new InvalidDataException($"StreamingAssets 中存在同名不同内容的文件：{relative}");
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                file.CopyTo(dest);
                bytes += file.Length;
                count++;
            }
        }
        if (count > 0) log($"从 Android assets 补回 {count} 个 StreamingAssets 文件（{bytes:N0} 字节）。");
    }

    private static bool IsZip(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> sig = stackalloc byte[4];
        return file.ReadAtLeast(sig, 4, false) == 4 && sig.SequenceEqual("PK\x03\x04"u8);
    }
}
