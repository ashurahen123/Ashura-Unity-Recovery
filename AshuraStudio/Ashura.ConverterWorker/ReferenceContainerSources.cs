using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ashura.ConverterWorker;

internal static class ReferenceContainerSources
{
    private const string Package = "com.unity.render-pipelines.core";
    private const string Version = "14.0.12";

    // Match both exported types before restoring their implementation. Other package builds
    // and locally modified types may have different layout, bounds checks or iterator state.
    private sealed record Container(string Name, string ExportedType, string ExportedExtensions, string PackageSource);
    private static readonly Container[] Containers =
    [
        new("DynamicArray", "dec0a9d472716cbe2e49ca33d8ead55f093647b9c3797c9e3b6eff3959990f7e",
            "8fa619637874168efcb285869175358a057489ee92db5981e0c67996abbefb39", "68f8c27c89568b1337a0f382d1f0f39a222be33119458660207e2561e7603dc2"),
        new("ListBuffer", "cf8454750749eacc396af68bdcb2d561f110b224f7d3c08d44ad2852eb89bcda",
            "0d1438bd4e87b5da4083bb178d92fb9941dfba3b889a8b3d34f75e1420cb56ca", "a5f86b8cc7d037ed38efceb9d1c594d8dac4e5bdbf4e380a28ae3f078b8e9495")
    ];

    internal static void Restore(string scripts, Action<string> log)
    {
        var directory = Path.Combine(scripts, "Unity.RenderPipelines.Core.Runtime", "UnityEngine", "Rendering");
        var marker = Path.Combine(directory, "Hammersley.cs");
        if (!File.Exists(marker) || !File.ReadAllText(marker).Contains($"/PackageCache/{Package}@{Version}/", StringComparison.Ordinal)) return;
        foreach (string packageRoot in PackageRoots().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string manifest = Path.Combine(packageRoot, "package.json");
            string license = Path.Combine(packageRoot, "LICENSE.md");
            if (!File.Exists(manifest) || !File.Exists(license)) continue;
            using var metadata = JsonDocument.Parse(File.ReadAllText(manifest));
            if (!metadata.RootElement.TryGetProperty("version", out var version) || version.GetString() != Version ||
                !metadata.RootElement.TryGetProperty("name", out var name) || name.GetString() != Package) continue;
            RestoreImmediatePass(directory, packageRoot, license, log);
            foreach (var container in Containers)
            {
                string exported = Path.Combine(directory, container.Name + "`1.cs");
                string extension = Path.Combine(directory, container.Name + "Extensions.cs");
                string source = Path.Combine(packageRoot, "Runtime", "Common", container.Name + ".cs");
                if (!Matches(exported, container.ExportedType) || !Matches(extension, container.ExportedExtensions) ||
                    !Matches(source, container.PackageSource)) continue;
                // The SDK ships the container and its extension class together. Split them back
                // across the existing files so both Unity script GUIDs remain valid.
                var unit = CSharpSyntaxTree.ParseText(File.ReadAllText(source)).GetCompilationUnitRoot();
                var types = unit.DescendantNodes().OfType<NamespaceDeclarationSyntax>().Single().Members;
                if (types.Count != 2 || types[0] is not TypeDeclarationSyntax first || first.Identifier.ValueText != container.Name ||
                    types[1] is not ClassDeclarationSyntax second || second.Identifier.ValueText != container.Name + "Extensions") continue;
                File.WriteAllText(exported, unit.RemoveNode(second, SyntaxRemoveOptions.KeepNoTrivia)!.ToFullString());
                File.WriteAllText(extension, unit.RemoveNode(first, SyntaxRemoveOptions.KeepNoTrivia)!.ToFullString());
                File.Copy(license, Path.Combine(directory, "CoreRP-LICENSE.txt"), overwrite: true);
                log($"Restored {container.Name} and its extensions from {Package}@{Version}.");
            }
        }
    }

    private static void RestoreImmediatePass(string rendering, string packageRoot, string license, Action<string> log)
    {
        string target = Path.GetFullPath(Path.Combine(rendering, "..", "Experimental", "Rendering", "RenderGraphModule", "RenderGraph.cs"));
        string source = Path.Combine(packageRoot, "Runtime", "RenderGraph", "RenderGraph.cs");
        if (!Matches(target, "31ad3487ac3cb33a8bfddaf291465fbf0e40d6afd7bbbd9b7351dabc3e2a9b9e") ||
            !Matches(source, "d9853b8bbec38f7e1568887027e39bdfee33d33dc5c5ed410ce21684b9cc0796")) return;
        var output = CSharpSyntaxTree.ParseText(File.ReadAllText(target)).GetRoot();
        // Android release metadata contains the release fields only. Select the corresponding
        // SDK implementation, including pass reset, resource registration and index increment.
        var sdk = CSharpSyntaxTree.ParseText(File.ReadAllText(source)).GetRoot();
        static IEnumerable<MethodDeclarationSyntax> Methods(SyntaxNode tree) =>
            tree.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m =>
                m.Parent is TypeDeclarationSyntax type &&
                ((type.Identifier.ValueText == "RenderGraph" && m.Identifier.ValueText == "CompilePassImmediatly") ||
                 (type.Identifier.ValueText == "CompiledPassInfo" && m.Identifier.ValueText == "Reset")));
        var originals = Methods(sdk).ToDictionary(m => m.Identifier.ValueText);
        var declarations = Methods(output).ToArray();
        if (originals.Count != 2 || declarations.Length != 2) return;
        var updated = output.ReplaceNodes(declarations, (method, _) =>
        {
            var body = originals[method.Identifier.ValueText].Body!;
            var disabled = body.DescendantTrivia().Where(t => t.IsDirective || t.IsKind(SyntaxKind.DisabledTextTrivia));
            return method.WithBody(body.ReplaceTrivia(disabled, (_, _) => default).WithTriviaFrom(method.Body!));
        });
        File.WriteAllText(target, updated.ToFullString());
        File.Copy(license, Path.Combine(rendering, "CoreRP-LICENSE.txt"), overwrite: true);
        log($"Restored RenderGraph immediate pass and CompiledPassInfo.Reset from {Package}@{Version} (release).");
    }

    private static bool Matches(string file, string hash) => File.Exists(file) &&
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(file).ReplaceLineEndings("\n")))) == hash;

    private static IEnumerable<string> PackageRoots()
    {
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unity", "cache",
            "packages", "packages.unity.com", Package + "@" + Version);
        var hub = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UnityHub", "editors-v2.json");
        if (!File.Exists(hub)) yield break;
        JsonElement editors;
        try
        {
            using var data = JsonDocument.Parse(File.ReadAllText(hub));
            if (!data.RootElement.TryGetProperty("data", out var entries) || entries.ValueKind != JsonValueKind.Array) yield break;
            editors = entries.Clone();
        }
        catch (JsonException) { yield break; }
        foreach (var editor in editors.EnumerateArray())
        {
            if (!editor.TryGetProperty("location", out var locations) || locations.ValueKind != JsonValueKind.Array) continue;
            foreach (var location in locations.EnumerateArray())
                if (location.ValueKind == JsonValueKind.String && Path.GetDirectoryName(location.GetString()) is string folder)
                    yield return Path.Combine(folder, "Data", "Resources", "PackageManager", "BuiltInPackages", Package);
        }
    }
}
