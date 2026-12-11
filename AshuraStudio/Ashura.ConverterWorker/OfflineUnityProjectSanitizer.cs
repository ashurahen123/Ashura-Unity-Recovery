using AssetRipper.Import.Structure.Assembly;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Ashura.ConverterWorker;

/// <summary>
/// 离线无权柄 Unity 完整工程清洗管线：
/// 默认保留程序集与包依赖；调用方启用 SDK 剥离时才清理在线包引用。
/// </summary>
internal static class OfflineUnityProjectSanitizer
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly Regex CloudIdLineRegex = new(
        @"^([ \t]*(?:cloudProjectId|organizationId)\s*:).*$",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex CrashReportLineRegex = new(
        @"^([ \t]*enableCrashReportAPI\s*:).*$",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex AllowUnsafeLineRegex = new(
        @"^([ \t]*allowUnsafeCode\s*:).*$",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly string[] ToolHandleFileNames =
    [
        "AI_RESTORE_PROMPT.md",
        "AshuraConversionReport.txt",
        "AssetRipper.log",
        "Cpp2IL.log",
        "path_id_map.json",
    ];

    public sealed record SanitizeSummary(
        int RemovedToolFiles,
        int CleanedScripts,
        int CleanedAsmdefs,
        bool CleanedManifest,
        bool CleanedProjectSettings,
        int TotalScripts,
        int TotalScenes,
        int TotalPrefabs,
        int RemainingCpp2IlRefs,
        int TotalShaders,
        int OriginalShaders,
        int ReconstructedDualRpShaders,
        int UpgradedFallbackShaders,
        int RemainingBareDummyShaders,
        int ShaderStructuralErrors);

    public static SanitizeSummary Sanitize(string unityProjectRoot, Action<string> log, bool stripSdks = false)
    {
        if (string.IsNullOrWhiteSpace(unityProjectRoot) || !Directory.Exists(unityProjectRoot))
            throw new DirectoryNotFoundException($"Unity 工程根目录不存在: {unityProjectRoot}");

        int removedToolFiles = 0;
        int cleanedScripts = 0;
        int cleanedAsmdefs = 0;
        PlayableShaderReconstructor.ShaderAuditSummary shaderAudit = new(0, 0, 0, 0, 0, 0);

        // 1) 清除根目录与子目录中的工具辅助/权柄/报告文件及 Cpp2ILInjected 目录
        removedToolFiles += RemoveToolHandles(unityProjectRoot);

        // 2) 清洗全部导出 C# 脚本、asmdef，并对所有 Shader 执行双管线可渲染重构与结构校验
        string assetsDir = Path.Combine(unityProjectRoot, "Assets");
        if (Directory.Exists(assetsDir))
        {
            cleanedScripts = SanitizeScripts(assetsDir);
            cleanedAsmdefs = SanitizeAsmdefs(assetsDir, stripSdks && ThirdPartySdkFilter.IsStrippingEnabledByEnvironment);
            shaderAudit = PlayableShaderReconstructor.ReconstructAndValidate(assetsDir, log);
        }

        // 3) 清洗 Packages/manifest.json：仅保留本地离线内置模块，剔除遥测与在线包依赖
        bool cleanedManifest = stripSdks && ThirdPartySdkFilter.IsStrippingEnabledByEnvironment && SanitizePackageManifest(unityProjectRoot);

        // 4) 清洗 ProjectSettings/ProjectSettings.asset：清除原发行商云端工程 ID / 组织 ID / 崩溃上报绑定
        bool cleanedProjectSettings = SanitizeProjectSettings(unityProjectRoot);

        // 5) 最终离线完整度自检
        int totalScripts = Directory.Exists(assetsDir)
            ? Directory.GetFiles(assetsDir, "*.cs", SearchOption.AllDirectories).Length
            : 0;
        int totalScenes = Directory.Exists(assetsDir)
            ? Directory.GetFiles(assetsDir, "*.unity", SearchOption.AllDirectories).Length
            : 0;
        int totalPrefabs = Directory.Exists(assetsDir)
            ? Directory.GetFiles(assetsDir, "*.prefab", SearchOption.AllDirectories).Length
            : 0;
        int remainingCpp2Il = CountRemainingCpp2IlReferences(assetsDir);

        var summary = new SanitizeSummary(
            removedToolFiles,
            cleanedScripts,
            cleanedAsmdefs,
            cleanedManifest,
            cleanedProjectSettings,
            totalScripts,
            totalScenes,
            totalPrefabs,
            remainingCpp2Il,
            shaderAudit.TotalShaders,
            shaderAudit.OriginalShaders,
            shaderAudit.ReconstructedDualRpShaders,
            shaderAudit.UpgradedFallbackShaders,
            shaderAudit.RemainingBareDummyShaders,
            shaderAudit.StructuralErrors);

        log($"[离线纯净清洗完成] 移除工具残留={removedToolFiles}, 清洗脚本={cleanedScripts}, 修正asmdef={cleanedAsmdefs}, " +
            $"包清单已修改={cleanedManifest}, 云端绑定清除={cleanedProjectSettings} | " +
            $"工程资产: {totalScripts} 脚本 / {totalScenes} 场景 / {totalPrefabs} 预制体 / " +
            $"{shaderAudit.TotalShaders} Shader(原版={shaderAudit.OriginalShaders}, 双管线重构={shaderAudit.ReconstructedDualRpShaders}, 裸Dummy={shaderAudit.RemainingBareDummyShaders}) / 工具残留={remainingCpp2Il}");

        return summary;
    }

    private static int RemoveToolHandles(string projectRoot)
    {
        int removed = 0;

        // 删除根目录下的工具说明、路径映射、辅助目录（保留合法 Unity 工程目录 Assets / Packages / ProjectSettings）
        foreach (string name in ToolHandleFileNames)
        {
            string p = Path.Combine(projectRoot, name);
            if (File.Exists(p))
            {
                File.Delete(p);
                removed++;
            }
            string meta = p + ".meta";
            if (File.Exists(meta))
            {
                File.Delete(meta);
                removed++;
            }
        }

        string auxDir = Path.Combine(projectRoot, "AuxiliaryFiles");
        if (Directory.Exists(auxDir))
        {
            Directory.Delete(auxDir, recursive: true);
            removed++;
        }

        // 删除 Assets 下任何 Cpp2ILInjected 目录或 Cpp2ILHelpers 文件
        string assetsDir = Path.Combine(projectRoot, "Assets");
        if (Directory.Exists(assetsDir))
        {
            foreach (string dir in Directory.GetDirectories(assetsDir, "Cpp2ILInjected", SearchOption.AllDirectories).ToList())
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                    removed++;
                }
                string meta = dir + ".meta";
                if (File.Exists(meta))
                {
                    File.Delete(meta);
                    removed++;
                }
            }

            foreach (string file in Directory.GetFiles(assetsDir, "Cpp2ILHelpers.cs", SearchOption.AllDirectories).ToList())
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                    removed++;
                }
                string meta = file + ".meta";
                if (File.Exists(meta))
                {
                    File.Delete(meta);
                    removed++;
                }
            }

        }

        return removed;
    }

    private static int SanitizeScripts(string assetsDir)
    {
        int cleaned = 0;
        foreach (string csFile in Directory.GetFiles(assetsDir, "*.cs", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(csFile, Encoding.UTF8);
            if (!text.Contains("Cpp2ILInjected", StringComparison.Ordinal)
                && !text.Contains("NoteDecompilerIssue", StringComparison.Ordinal))
            {
                continue;
            }

            string updated = CleanInjectedSyntax(text);

            if (!string.Equals(updated, text, StringComparison.Ordinal))
            {
                File.WriteAllText(csFile, updated, Utf8NoBom);
                cleaned++;
            }
        }
        return cleaned;
    }

    private static string CleanInjectedSyntax(string text)
    {
        var source = SourceText.From(text);
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        var changes = new List<TextChange>();
        static bool IsInjected(string? name) => name is "Cpp2ILInjected" or "global::Cpp2ILInjected" ||
            name?.StartsWith("Cpp2ILInjected.", StringComparison.Ordinal) == true ||
            name?.StartsWith("global::Cpp2ILInjected.", StringComparison.Ordinal) == true;

        foreach (var node in root.DescendantNodes())
        {
            if (node is UsingDirectiveSyntax directive && IsInjected(directive.Name?.ToString()))
                changes.Add(new TextChange(directive.Span, ""));
            else if (node is AttributeListSyntax list && list.Attributes.Any(a => IsInjected(a.Name.ToString())))
            {
                var keep = list.Attributes;
                for (int index = keep.Count - 1; index >= 0; index--)
                    if (IsInjected(keep[index].Name.ToString())) keep = keep.RemoveAt(index);
                changes.Add(new TextChange(list.Span, keep.Count == 0 ? "" : list.WithAttributes(keep).ToString()));
            }
            else if (node is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax call } statement &&
                call.Expression.ToString() is "Cpp2ILHelpers.NoteDecompilerIssue" or
                    "Cpp2ILInjected.Cpp2ILHelpers.NoteDecompilerIssue" or "global::Cpp2ILInjected.Cpp2ILHelpers.NoteDecompilerIssue" &&
                call.ArgumentList.Arguments is [var arg] && arg.Expression.IsKind(SyntaxKind.StringLiteralExpression))
            {
                string message = arg.Expression.ToString().Replace("*/", "* /");
                string replacement = $"/* [DecompilerNote] {message} */";
                if (statement.Parent is not (BlockSyntax or SwitchSectionSyntax)) replacement = "{ " + replacement + " }";
                changes.Add(new TextChange(statement.Span, replacement));
            }
        }
        return changes.Count == 0 ? text : source.WithChanges(changes).ToString();
    }

    private static int SanitizeAsmdefs(string assetsDir, bool stripSdks)
    {
        var asmdefFiles = Directory.GetFiles(assetsDir, "*.asmdef", SearchOption.AllDirectories);
        if (asmdefFiles.Length == 0)
            return 0;

        int cleaned = 0;
        foreach (string asmdefPath in asmdefFiles)
        {
            try
            {
                string raw = File.ReadAllText(asmdefPath, Encoding.UTF8);
                JsonNode? root = JsonNode.Parse(raw);
                if (root is not JsonObject obj)
                    continue;

                bool changed = false;
                if (obj["references"] is JsonArray refs)
                {
                    for (int i = refs.Count - 1; i >= 0; i--)
                    {
                        string? refName = refs[i]?.GetValue<string>();
                        if (string.IsNullOrWhiteSpace(refName))
                            continue;

                        if (refName.Equals("Cpp2ILInjected", StringComparison.OrdinalIgnoreCase) ||
                            (stripSdks && ThirdPartySdkFilter.IsSdkAssembly(refName)))
                        {
                            refs.RemoveAt(i);
                            changed = true;
                        }
                    }
                }

                // 启用 allowUnsafeCode=true，确保少数含指针/fixed 语法的还原脚本在 Unity 内无缝编译
                if (obj["allowUnsafeCode"] == null || !obj["allowUnsafeCode"]!.GetValue<bool>())
                {
                    obj["allowUnsafeCode"] = true;
                    changed = true;
                }

                if (changed)
                {
                    var opts = new JsonSerializerOptions { WriteIndented = true };
                    File.WriteAllText(asmdefPath, obj.ToJsonString(opts), Utf8NoBom);
                    cleaned++;
                }
            }
            catch
            {
                // 保持非标准 asmdef 原样
            }
        }
        return cleaned;
    }

    private static bool SanitizePackageManifest(string projectRoot)
    {
        string manifestPath = Path.Combine(projectRoot, "Packages", "manifest.json");
        if (!File.Exists(manifestPath))
            return false;

        try
        {
            string raw = File.ReadAllText(manifestPath, Encoding.UTF8);
            JsonNode? root = JsonNode.Parse(raw);
            if (root is not JsonObject obj)
                return false;

            bool changed = false;

            // 移除任何外部 scopedRegistries，杜绝离线打开时访问外网包源
            if (obj.Remove("scopedRegistries"))
                changed = true;

            if (obj["dependencies"] is JsonObject deps)
            {
                var toRemove = new List<string>();
                foreach (var kv in deps)
                {
                    string pkg = kv.Key;
                    string ver = kv.Value?.GetValue<string>() ?? "";

                    // 保留本地内置模块（com.unity.modules.*，剔除 unityanalytics）与本地 file: 路径包
                    if (pkg.Equals("com.unity.modules.unityanalytics", StringComparison.OrdinalIgnoreCase))
                    {
                        toRemove.Add(pkg);
                        continue;
                    }
                    if (!pkg.StartsWith("com.unity.modules.", StringComparison.OrdinalIgnoreCase)
                        && !ver.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                    {
                        toRemove.Add(pkg);
                    }
                }

                foreach (string key in toRemove)
                {
                    deps.Remove(key);
                    changed = true;
                }
            }

            if (changed)
            {
                var opts = new JsonSerializerOptions { WriteIndented = true };
                File.WriteAllText(manifestPath, obj.ToJsonString(opts), Utf8NoBom);
            }
            return changed;
        }
        catch
        {
            return false;
        }
    }

    private static bool SanitizeProjectSettings(string projectRoot)
    {
        string settingsPath = Path.Combine(projectRoot, "ProjectSettings", "ProjectSettings.asset");
        if (!File.Exists(settingsPath))
            return false;

        string raw = File.ReadAllText(settingsPath, Encoding.UTF8);
        string updated = CloudIdLineRegex.Replace(raw, "$1 ");
        updated = CrashReportLineRegex.Replace(updated, "$1 0");
        updated = AllowUnsafeLineRegex.Replace(updated, "$1 1");

        if (!string.Equals(updated, raw, StringComparison.Ordinal))
        {
            File.WriteAllText(settingsPath, updated, Utf8NoBom);
            return true;
        }
        return false;
    }

    private static int CountRemainingCpp2IlReferences(string assetsDir)
    {
        if (!Directory.Exists(assetsDir))
            return 0;

        int count = 0;
        foreach (string csFile in Directory.GetFiles(assetsDir, "*.cs", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(csFile, Encoding.UTF8);
            if (text.Contains("Cpp2ILInjected", StringComparison.Ordinal)
                || text.Contains("Cpp2ILHelpers.NoteDecompilerIssue", StringComparison.Ordinal))
                count++;
        }
        return count;
    }
}
