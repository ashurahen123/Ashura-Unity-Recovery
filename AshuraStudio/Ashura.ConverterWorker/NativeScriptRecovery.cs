using System.IO.Compression;
using System.Text.Json;
using Ashura.NativeRecovery;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ashura.ConverterWorker;

internal static class NativeScriptRecovery
{
    public static void Restore(string project, IReadOnlyList<string> inputs, Action<string> log, Action<byte[]>? inspectMetadata = null)
    {
        var scripts = Path.Combine(project, "Assets", "Scripts");
        if (!Directory.Exists(scripts)) return;
        try
        {
            var pair = FindCodePackages(inputs, log);
            if (pair == null) return;
            using var metadataApk = ZipFile.OpenRead(pair.Value.Metadata);
            using var split = pair.Value.Native == pair.Value.Metadata ? null : ZipFile.OpenRead(pair.Value.Native);
            var metadata = metadataApk.GetEntry(MetadataPath);
            var native = (split ?? metadataApk).GetEntry(NativePath);
            if (metadata == null || native == null) return;
            var directories = Directory.GetDirectories(scripts);
            var assemblies = directories.Select(path => Path.GetFileName(path) + ".dll").ToHashSet(StringComparer.Ordinal);
            var metadataBytes = Read(metadata);
            inspectMetadata?.Invoke(metadataBytes);
            var members = new NativeMemberIndex();
            var methods = Metadata31.IndexSignatures(metadataBytes, assemblies, out var images, out _, includeInstances: true, members: members);
            if (methods.Count == 0 && !assemblies.Any(members.Accepts)) return;
            var image = new Arm64Image(Read(native));
            var calls = new Lazy<DirectCalls>(() => new DirectCalls(image, images, methods));
            int restored = 0;
            foreach (string directory in directories)
            {
                string assembly = Path.GetFileName(directory) + ".dll";
                if (!members.Accepts(assembly) && !methods.Keys.Any(k => k.Assembly == assembly)) continue;
                var references = ReferencedAssemblies(directory);
                foreach (string file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
                {
                    var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file));
                    var syntax = tree.GetRoot();
                    if (syntax.ContainsDiagnostics) continue;
                    var changes = new List<TextChange>();
                    int recovered = NativeBodyPatterns.Restore(image, members, assembly, syntax, changes);
                    if (recovered > 0)
                    {
                        restored += recovered;
                        log($"ARM64 {assembly}/{Path.GetFileName(file)}: {recovered} verified native bodies");
                    }
                    foreach (var method in syntax.DescendantNodes().OfType<MethodDeclarationSyntax>())
                    {
                        if (method.Body == null || changes.Any(e => e.Span.OverlapsWith(method.Body.Span)) || method.Body.ContainsDirectives || method.TypeParameterList != null ||
                            method.Modifiers.Any(SyntaxKind.AsyncKeyword) ||
                            method.Parent is not TypeDeclarationSyntax owner || owner.TypeParameterList != null ||
                            owner.Ancestors().OfType<TypeDeclarationSyntax>().Any()) continue;
                        var namespaces = owner.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString());
                        string type = string.Join(".", namespaces.Append(owner.Identifier.ValueText));
                        var parameters = method.ParameterList.Parameters;
                        string scalarType = method.ReturnType.ToString();
                        if (parameters.Any(p => p.Type?.ToString() != scalarType || p.Modifiers.Count != 0)) continue;
                        var key = new ScalarMethodKey(assembly, type, method.Identifier.ValueText, scalarType, parameters.Count);
                        if (!methods.TryGetValue(key, out var scalar) ||
                            (scalar.Instance == null) != method.Modifiers.Any(SyntaxKind.StaticKeyword)) continue;
                        string body;
                        try
                        {
                            var pc = image.MethodAddress(assembly, scalar.Row);
                            var code = image.ReadMethod(pc);
                            var fields = scalar.Instance == null ? null : image.InstanceFields(scalar.Instance)
                                .Where(p => HasMatchingMember(owner, p.Value))
                                .ToDictionary();
                            body = Arm64Leaf.LiftBody(code, scalar.ScalarType, parameters.Select(p => p.Identifier.Text).ToArray(), pc, target =>
                            {
                                var call = calls.Value.Resolve(target);
                                if (call == null || call.Assembly == assembly || references.Contains(call.Assembly)) return call;
                                // Predefined Unity assemblies can see auto-referenced scripts. An existing
                                // fully qualified call also confirms visibility for GUID-based references.
                                string expected = call.Name.Replace("@", "");
                                bool visible = method.Body.DescendantNodes().OfType<InvocationExpressionSyntax>()
                                    .Any(i => i.Expression.ToString().Replace("@", "") == expected);
                                return visible ? call : null;
                            }, fields, image);
                            if (fields != null) log($"自研实例方法 {type}.{method.Identifier.ValueText}");
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or OverflowException) { continue; }
                        var source = tree.GetText();
                        var line = source.Lines.GetLineFromPosition(method.Body.SpanStart);
                        string indent = new string(line.ToString().TakeWhile(char.IsWhiteSpace).ToArray());
                        string newline = source.Lines[0].EndIncludingLineBreak - source.Lines[0].End == 2 ? "\r\n" : "\n";
                        foreach (var trivia in method.GetLeadingTrivia())
                            if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) &&
                                trivia.ToString().StartsWith("// [AnalysisSummary]", StringComparison.Ordinal))
                                changes.Add(new TextChange(trivia.Span, ""));
                        restored++;
                        changes.Add(new TextChange(method.Body.Span, body.Replace("\n", newline + indent)));
                    }
                    if (changes.Count == 0) continue;
                    File.WriteAllText(file, tree.GetText().WithChanges(changes).ToString());

                }
            }
            log($"自研 ARM64 逻辑还原完成，共写入 {restored} 个方法体。");
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException or OverflowException)
        {
            log($"跳过未支持的 ARM64 映像或元数据：{ex.Message}");
        }
    }

    private const string MetadataPath = "assets/bin/Data/Managed/Metadata/global-metadata.dat";
    private const string NativePath = "lib/arm64-v8a/libil2cpp.so";

    internal static (string Metadata, string Native)? FindCodePackages(IReadOnlyList<string> inputs, Action<string> log)
    {
        string? metadata = null, native = null;
        AndroidPlayerSettings.Manifest? metadataId = null, nativeId = null;
        foreach (string path in inputs)
        {
            if (!File.Exists(path) || !Path.GetExtension(path).Equals(".apk", StringComparison.OrdinalIgnoreCase)) continue;
            using var apk = ZipFile.OpenRead(path);
            bool hasMetadata = apk.GetEntry(MetadataPath) != null;
            bool hasNative = apk.GetEntry(NativePath) != null;
            if (!hasMetadata && !hasNative) continue;
            if ((hasMetadata && metadata != null) || (hasNative && native != null))
            {
                log("跳过 ARM64 方法恢复：分包内存在多个元数据或代码候选。");
                return null;
            }
            var identity = hasMetadata && hasNative ? null : AndroidPlayerSettings.ReadManifest(apk);
            if (hasMetadata) { metadata = path; metadataId = identity; }
            if (hasNative) { native = path; nativeId = identity; }
        }
        if (metadata == null || native == null) return null;
        if (metadata != native)
        {
            if (metadataId is not { } m || nativeId is not { } n || m.Package != n.Package ||
                m.Version != n.Version || m.VersionMajor != n.VersionMajor || (!m.IsSplit && !n.IsSplit))
            {
                log("跳过 ARM64 方法恢复：无法确认元数据与代码来自同一应用版本的分包。");
                return null;
            }
            log($"已匹配 ARM64 分包：{m.Package}，元数据来自 {Path.GetFileName(metadata)}，代码来自 {Path.GetFileName(native)}。");
        }
        return (metadata, native);
    }

    private static bool HasMatchingMember(TypeDeclarationSyntax owner, InstanceField field)
    {
        if (!field.AutoProperty)
            return owner.Members.OfType<FieldDeclarationSyntax>().Any(f =>
                !f.Modifiers.Any(SyntaxKind.StaticKeyword) && f.Declaration.Type.ToString() == field.Type &&
                (!field.Writable || !f.Modifiers.Any(SyntaxKind.ReadOnlyKeyword)) &&
                f.Declaration.Variables.Any(v => v.Identifier.ValueText == field.Name));
        // Replacing a backing-field access with an accessor call is valid only
        // for an ordinary auto-property on this receiver with no user code.
        return owner.Members.OfType<PropertyDeclarationSyntax>().Any(p =>
            p.Identifier.ValueText == field.Name && p.Type.ToString() == field.Type &&
            !p.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword) || m.IsKind(SyntaxKind.VirtualKeyword) ||
                m.IsKind(SyntaxKind.AbstractKeyword) || m.IsKind(SyntaxKind.OverrideKeyword) || m.IsKind(SyntaxKind.ExternKeyword)) &&
            p.AccessorList is { } access && access.Accessors.All(a => a.Body == null && a.ExpressionBody == null && !a.SemicolonToken.IsMissing) &&
            access.Accessors.Any(a => a.IsKind(SyntaxKind.GetAccessorDeclaration)) &&
            (!field.Writable || access.Accessors.Any(a => a.IsKind(SyntaxKind.SetAccessorDeclaration))));
    }
    private static HashSet<string> ReferencedAssemblies(string directory)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        string path = Path.Combine(directory, Path.GetFileName(directory) + ".asmdef");
        if (!File.Exists(path)) return names;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            if (json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("references", out var refs) && refs.ValueKind == JsonValueKind.Array)
                foreach (var item in refs.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String) names.Add(item.GetString() + ".dll");
        }
        catch (JsonException) { }
        return names;
    }

    private static byte[] Read(ZipArchiveEntry entry)
    {
        if (entry.Length > 512L * 1024 * 1024) throw new NotSupportedException("Entry exceeds 512 MiB.");
        using var stream = entry.Open();
        var bytes = new byte[checked((int)entry.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
