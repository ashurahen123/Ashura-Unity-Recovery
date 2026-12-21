namespace Ashura.LocalV9;

// Make a clean-room Unity project for inspecting motions even when the main
// project can't compile. Never import scripts, plugins or build hooks from it.
internal static class MotionProject
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".controller", ".anim", ".overrideController", ".mask", ".avatar", ".blendtree" };

    public static int Create(string[] args)
    {
        try
        {
            if (args.Length is not (3 or 4)) throw new ArgumentException("--motion-project <Unity工程目录> <新目录> [角色.prefab]");
            string input = Path.GetFullPath(args[1]);
            string assets = Path.Combine(input, "Assets");
            string output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[2]));
            if (Path.Exists(output) || output.StartsWith(Path.TrimEndingDirectorySeparator(input) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("请使用原工程外部的新目录。");
            string version = Path.Combine(input, "ProjectSettings", "ProjectVersion.txt");
            if (!Directory.Exists(assets) || !File.Exists(version)) throw new IOException("未找到 Unity 工程。");
            var files = new List<string>();
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
            foreach (string file in Directory.EnumerateFiles(assets, "*", options))
            {
                string ext = Path.GetExtension(file);
                if (Extensions.Contains(ext) || (ext.Equals(".asset", StringComparison.OrdinalIgnoreCase) && HasHeader(file, "Avatar:", "AvatarMask:", "BlendTree:")))
                    files.Add(file);
            }
            if (files.Count == 0) throw new IOException("没有找到动画资源。");
            string stage = output + ".building-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(stage);
            try
            {
                Directory.CreateDirectory(Path.Combine(stage, "ProjectSettings"));
                File.Copy(version, Path.Combine(stage, "ProjectSettings", "ProjectVersion.txt"));
                int missing = 0;
                foreach (string file in files)
                {
                    string dest = Path.Combine(stage, "Assets", "Motion", Path.GetRelativePath(assets, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(file, dest);
                    if (File.Exists(file + ".meta")) File.Copy(file + ".meta", dest + ".meta");
                    else missing++;
                }
                if (args.Length == 4) CopyRig(args[3], stage);
                Directory.Move(stage, output);
                Console.WriteLine($"动画检查工程 {output}，资源 {files.Count}，缺少 meta {missing}。未复制游戏脚本、场景及插件。");
            }
            finally
            {
                if (Directory.Exists(stage)) Directory.Delete(stage, true);
            }
            return 0;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }
    }

    private static void CopyRig(string input, string stage)
    {
        if (!Path.GetExtension(input).Equals(".prefab", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("骨架输入必须是 Unity YAML 预制体。");
        var blocks = System.Text.RegularExpressions.Regex.Split(File.ReadAllText(input).Replace("\r\n", "\n"),
            @"(?m)(?=^--- !u!)");
        if (!blocks[0].StartsWith("%YAML", StringComparison.Ordinal))
            throw new InvalidDataException("不支持非 YAML 预制体。");
        var kept = new List<string>();
        var ids = new HashSet<string>();
        bool animator = false;
        foreach (string block in blocks.Skip(1))
        {
            var match = System.Text.RegularExpressions.Regex.Match(block, @"^--- !u!(1|4|95|224) &(-?\d+)\n");
            if (!match.Success) continue;
            animator |= match.Groups[1].Value == "95";
            ids.Add(match.Groups[2].Value);
            kept.Add(block);
        }
        if (!animator) throw new InvalidDataException("预制体中没有可独立加载的 Animator。");
        // Retain local IDs and hierarchy. Never bring executable behaviours into this projection.
        var yaml = System.Text.RegularExpressions.Regex.Replace(string.Concat(kept),
            @"(?m)^  - component: \{fileID: (-?\d+)\}\n",
            m => ids.Contains(m.Groups[1].Value) ? m.Value : "");
        File.WriteAllText(Path.Combine(stage, "Assets", "Rig.prefab"), blocks[0] + yaml);
    }

    private static bool HasHeader(string path, params string[] labels)
    {
        using var reader = new StreamReader(path);
        Span<char> header = stackalloc char[512];
        string value = new string(header[..reader.ReadBlock(header)]);
        return value.StartsWith("%YAML", StringComparison.Ordinal) &&
            labels.Any(label => value.Contains("\n" + label + "\n", StringComparison.Ordinal) ||
                                value.Contains("\n" + label + "\r\n", StringComparison.Ordinal));
    }
}
