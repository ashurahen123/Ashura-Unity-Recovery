using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ashura.LocalV9;

internal static class DelegateRecovery
{
    internal static int Restore(string scripts)
    {
        if (!Directory.Exists(scripts)) return 0;
        int count = 0;
        foreach (string file in Directory.EnumerateFiles(scripts, "*.cs", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(file);
            if (!source.Contains(" event ") || !source.Contains("Delegate.Combine") || !source.Contains("__BackingField")) continue;
            var root = CSharpSyntaxTree.ParseText(source).GetRoot();
            if (root.ContainsDiagnostics) continue;
            var edits = new List<TextChange>();
            foreach (var evt in root.DescendantNodes().OfType<EventDeclarationSyntax>())
            {
                if (evt.Parent is not ClassDeclarationSyntax owner || evt.ContainsDirectives ||
                    evt.Modifiers.Any(SyntaxKind.StaticKeyword) || evt.AccessorList is not { Accessors.Count: 2 } accessors) continue;
                string field = evt.Identifier.ValueText + "__BackingField";
                if (!owner.Members.OfType<FieldDeclarationSyntax>().Any(f => f.Declaration.Variables.Count == 1 &&
                    f.Modifiers.Any(SyntaxKind.PrivateKeyword) && !f.Modifiers.Any(SyntaxKind.StaticKeyword) &&
                    !f.Modifiers.Any(SyntaxKind.ReadOnlyKeyword) && f.Declaration.Variables[0].Identifier.ValueText == field &&
                    SyntaxFactory.AreEquivalent(f.Declaration.Type, evt.Type))) continue;
                if (!accessors.Accessors.All(a => Matches(a,field))) continue;
                foreach (var a in accessors.Accessors)
                {
                    string op = a.IsKind(SyntaxKind.AddAccessorDeclaration) ? "Combine" : "Remove";
                    // Keep the backing field. Other recovered methods read and invoke it directly.
                    string body = $$"""
                    {
                        {{evt.Type}} before, after;
                        do
                        {
                            before = this.{{field}};
                            after = ({{evt.Type}})global::System.Delegate.{{op}}(before, value);
                        }
                        while (!global::System.Object.ReferenceEquals(
                            global::System.Threading.Interlocked.CompareExchange(ref this.{{field}}, after, before), before));
                    }
                    """;
                    edits.Add(new(a.Body!.Span,body));
                }
            }
            if (edits.Count == 0) continue;
            string result = root.GetText().WithChanges(edits).ToString();
            if (CSharpSyntaxTree.ParseText(result).GetRoot().ContainsDiagnostics) continue;
            File.WriteAllText(file,result);
            count += edits.Count / 2;
        }
        return count;
    }

    private static bool Matches(AccessorDeclarationSyntax a, string field)
    {
        if (a.Body == null || a.AttributeLists.Count != 1 ||
            a.AttributeLists[0].ToString() != "[global::System.Runtime.CompilerServices.CompilerGenerated]" ||
            !a.Body.ToString().Contains("this + ") || !a.Body.ToString().Contains("this." + field)) return false;
        string op = a.IsKind(SyntaxKind.AddAccessorDeclaration) ? "Combine" : "Remove";
        int found = 0;
        foreach (var node in a.Body.DescendantNodes())
        {
            if (node is MemberAccessExpressionSyntax m && m.Expression is ThisExpressionSyntax && m.Name.Identifier.Text != field) return false;
            if (node is InvocationExpressionSyntax call)
            {
                if (call.Expression.ToString() == "global::System.Delegate." + op && call.ArgumentList.Arguments.Count == 2 &&
                    call.ArgumentList.Arguments[1].ToString() == "value") found++;
                else if (call.Expression is not MemberAccessExpressionSyntax { Name.Identifier.Text: "GetType" }) return false;
            }
        }
        return found == 1;
    }
}
