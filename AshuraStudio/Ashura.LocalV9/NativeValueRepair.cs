using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ashura.LocalV9;

internal static class NativeValueRepair
{
    // The null register is shared with an IntPtr result in SWIG's wrapper.
    // Require a complete null check and a matching read from the same wrapper.
    private static readonly Regex NullPointer = new(
        @"\bbool (?<flag>flag\d*) = (?<arg>\w+) == null;\s+global::System\.IntPtr (?<ptr>intPtr\d*) = (?<init>\k<arg>);\s+if \(!\k<flag>\)\s*\{\s*\k<ptr> = \k<arg>\.swigCPtr;\s*\}",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static bool Unity2022(string scripts)
    {
        string version = Path.Combine(scripts, "..", "..", "ProjectSettings", "ProjectVersion.txt");
        return File.Exists(version) && File.ReadLines(version).Any(l => l.StartsWith("m_EditorVersion: 2022.3.", StringComparison.Ordinal));
    }

    internal static int Repair(string scripts)
    {
        if (!Directory.Exists(scripts)) return 0;
        int changed = 0;
        foreach (var file in Directory.EnumerateFiles(scripts, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "PackageRuntime" + Path.DirectorySeparatorChar)) continue;
            string source = File.ReadAllText(file);
            if (Path.GetFileName(file) == "NotNullAttribute.cs" &&
                Path.GetRelativePath(scripts, file).StartsWith("Zenject-usage" + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                Unity2022(scripts) && source.Contains("namespace JetBrains.Annotations") &&
                source.Contains("public sealed class NotNullAttribute : global::System.Attribute"))
            {
                // Unity 2022.3 already exposes this annotation through UnityEngine.CoreModule.
                File.WriteAllText(file, source.Replace("public sealed class NotNullAttribute :", "internal sealed class NotNullAttribute :"));
                changed++;
                continue;
            }
            if (!source.Contains(".swigCPtr;") && !source.Contains("struct ") && !source.Contains("_k__BackingField")) continue;
            var root = CSharpSyntaxTree.ParseText(source).GetRoot();
            if (root.ContainsDiagnostics) continue;
            var edits = new List<TextChange>();
            if (source.Contains(".swigCPtr;"))
            foreach (Match m in NullPointer.Matches(source))
            {
                var g = m.Groups["init"];
                var span = new TextSpan(g.Index,g.Length);
                if (root.FindNode(span) is IdentifierNameSyntax { Parent: EqualsValueClauseSyntax })
                    edits.Add(new(span,"global::System.IntPtr.Zero"));
            }
            if (source.Contains("_k__BackingField"))
            foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (type.Modifiers.Any(SyntaxKind.PartialKeyword)) continue;
                var fields = type.Members.OfType<FieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables)
                    .Select(v => v.Identifier.Text).ToHashSet();
                foreach (var prop in type.Members.OfType<PropertyDeclarationSyntax>())
                {
                    if (prop.AccessorList is not { } list || prop.ContainsDirectives || prop.Modifiers.Any(SyntaxKind.StaticKeyword) ||
                        prop.Modifiers.Any(SyntaxKind.AbstractKeyword) || !list.Accessors.Any(a => a.IsKind(SyntaxKind.GetAccessorDeclaration))) continue;
                    string backing = "_" + prop.Identifier.ValueText + "_k__BackingField";
                    if (fields.Contains(backing)) continue;
                    bool automatic = list.Accessors.All(a => a.SemicolonToken.IsKind(SyntaxKind.SemicolonToken));
                    if (!automatic)
                    {
                        if (!list.Accessors.All(a => a.Body != null && a.AttributeLists.Count == 1 &&
                            a.AttributeLists[0].ToString() == "[global::System.Runtime.CompilerServices.CompilerGenerated]" &&
                            a.Body.ToString().Contains("this." + backing) && !a.Body.ToString().Contains("[Analysis") &&
                            !a.Body.DescendantNodes().Any(n => n is InvocationExpressionSyntax or ThrowStatementSyntax or IfStatementSyntax ||
                                n is ObjectCreationExpressionSyntax create && create.Type.ToString() != prop.Type.ToString()) &&
                            a.Body.DescendantNodes().OfType<MemberAccessExpressionSyntax>().All(m => m.Expression is not ThisExpressionSyntax ||
                                m.Name.Identifier.Text == backing))) continue;
                        foreach (var a in list.Accessors) edits.Add(new(a.Body!.Span, ";"));
                    }
                    foreach (var ctor in type.Members.OfType<ConstructorDeclarationSyntax>())
                    foreach (var use in ctor.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    {
                        if (use.Expression is not ThisExpressionSyntax || use.Name.Identifier.Text != backing ||
                            use.Parent is not AssignmentExpressionSyntax assignment || assignment.Left != use ||
                            !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) ||
                            use.Ancestors().Any(n => n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)) continue;
                        edits.Add(new(use.Name.Span, prop.Identifier.Text));
                    }
                }
            }
            // Pre-C# 11 Unity compilers require all fields to be definitely assigned.
            // Use zero-initialization only for ordinary value types with missing field stores.
            foreach (var st in root.DescendantNodes().OfType<StructDeclarationSyntax>())
            {
                if (st.ContainsDirectives || st.Modifiers.Any(SyntaxKind.PartialKeyword) ||
                    st.Members.OfType<FieldDeclarationSyntax>().Any(f => f.Declaration.Variables.Any(v => v.Initializer != null))) continue;
                var fields = st.Members.OfType<FieldDeclarationSyntax>()
                    .Where(f => !f.Modifiers.Any(SyntaxKind.StaticKeyword) && !f.Modifiers.Any(SyntaxKind.ConstKeyword))
                    .SelectMany(f => f.Declaration.Variables).Select(v => v.Identifier.Text).ToArray();
                foreach (var ctor in st.Members.OfType<ConstructorDeclarationSyntax>())
                {
                    if (ctor.Body == null || ctor.Initializer != null || ctor.Modifiers.Any(SyntaxKind.StaticKeyword) ||
                        ctor.ParameterList.Parameters.Count == 0 || ctor.Body.DescendantNodes().OfType<AssignmentExpressionSyntax>()
                        .Any(a => a.Left is ThisExpressionSyntax)) continue;
                    var ids = ctor.Body.DescendantNodes().OfType<IdentifierNameSyntax>().Select(n => n.Identifier.Text).ToHashSet();
                    if (fields.Any(f => !ids.Contains(f)) ||
                        ctor.Body.DescendantNodes().OfType<ThisExpressionSyntax>().Any(n => n.Parent is EqualsValueClauseSyntax))
                        edits.Add(new(new TextSpan(ctor.ParameterList.Span.End,0)," : this()"));
                }
            }
            if (edits.Count == 0) continue;
            var result = root.GetText().WithChanges(edits).ToString();
            if (CSharpSyntaxTree.ParseText(result).GetRoot().ContainsDiagnostics) continue;
            File.WriteAllText(file,result);
            changed++;
        }
        return changed;
    }
}
