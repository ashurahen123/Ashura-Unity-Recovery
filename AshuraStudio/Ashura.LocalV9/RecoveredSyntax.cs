using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ashura.LocalV9;

// C#-only legalization of recovered declarations. No gameplay statements
// are substituted with stubs, and ambiguous names remain for manual review.
internal static class RecoveredSyntax
{
    public static int Repair(string scripts)
    {
        int count = 0;
        if (!Directory.Exists(scripts)) return count;
        foreach (string path in Directory.EnumerateFiles(scripts, "*.cs", SearchOption.AllDirectories))
        {
            string source = File.ReadAllText(path);
            string result = Rewrite(source);
            if (source == result) continue;
            File.WriteAllText(path, result);
            count++;
        }
        return count;
    }

    internal static string Rewrite(string source)
    {
        bool finalizers = source.Contains("base.Finalize()");
        bool closures = source.Contains("class __c");
        bool generics = source.Contains("global::") && source.Contains(">.") && source.Contains('<');
        bool metadata = source.Contains("using Unity.IL2CPP.Metadata;");
        bool delegates = source.Contains("= delegate(") && source.Contains("_i__Field");
        bool embedded = source.Contains("class EmbeddedAttribute");
        bool adds = source.Contains("._version = ") && source.Contains("._items;");
        if (!(metadata || adds || closures || finalizers || generics || delegates || embedded)) return source;
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        var edits = new List<TextChange>();
        if (metadata)
            foreach (var directive in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
                if (directive.ToString() == "using Unity.IL2CPP.Metadata;" && !directive.ContainsDirectives)
                    edits.Add(new(directive.Span, ""));
        if (closures)
        {
            foreach (var owner in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                var groups = owner.Members.OfType<ClassDeclarationSyntax>()
                    .Where(t => (t.Identifier.ValueText == "__c" || t.Identifier.ValueText.StartsWith("__c__DisplayClass", StringComparison.Ordinal)) &&
                        t.Members.All(m => m is FieldDeclarationSyntax) && !t.ContainsDirectives)
                    .GroupBy(t => t.Identifier.ValueText);
                foreach (var group in groups)
                {
                    if (group.Count() != 2) continue;
                    var first = group.First();
                    var last = group.Last();
                    if (!last.AttributeLists.Any(a => a.ToString() == "[global::System.Runtime.CompilerServices.CompilerGenerated]")) continue;
                    if (!first.AttributeLists.All(a => last.AttributeLists.Any(b => SyntaxFactory.AreEquivalent(b, a))) ||
                        !SyntaxFactory.AreEquivalent(first.WithMembers(default).WithAttributeLists(default),
                            last.WithMembers(default).WithAttributeLists(default))) continue;
                    // Two exports of a compiler closure can contain different cached
                    // delegates. Retain all distinct fields and reject conflicting ones.
                    var extra = first.Members.Where(m => !last.Members.Any(n => SyntaxFactory.AreEquivalent(m, n))).ToList();
                    var names = last.Members.OfType<FieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables)
                        .Select(v => v.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
                    if (extra.OfType<FieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables)
                        .Any(v => v.Initializer != null || !names.Add(v.Identifier.ValueText))) continue;
                    if (extra.Count > 0)
                        edits.Add(new(new TextSpan(last.CloseBraceToken.SpanStart, 0), string.Concat(extra.Select(m => m.ToFullString()))));
                    edits.Add(new(first.Span, ""));
                }
            }
        }
        if (generics)
        {
            // Explicit interface bridges can incorrectly qualify in-scope generic
            // parameters as global namespace types, including nested tuple arguments.
            foreach (var spec in root.DescendantNodes().OfType<ExplicitInterfaceSpecifierSyntax>())
            {
                var names = spec.Ancestors().OfType<TypeDeclarationSyntax>()
                    .SelectMany(t => t.TypeParameterList?.Parameters ?? default)
                    .Select(p => p.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
                if (names.Count == 0) continue;
                foreach (var token in spec.DescendantNodes().OfType<AliasQualifiedNameSyntax>())
                    if (token.Alias.Identifier.Text == "global" && token.Name is IdentifierNameSyntax id &&
                        names.Contains(id.Identifier.ValueText) && token.Parent is not QualifiedNameSyntax)
                        edits.Add(new(token.Span, id.ToString()));
            }
        }
        if (embedded)
            foreach (var cls in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
                if (cls.Identifier.Text == "EmbeddedAttribute" && cls.Parent is BaseNamespaceDeclarationSyntax ns &&
                    ns.Name.ToString() == "Microsoft.CodeAnalysis" && cls.Modifiers.Any(SyntaxKind.SealedKeyword))
                    foreach (var mod in cls.Modifiers.Where(m => m.IsKind(SyntaxKind.PublicKeyword)))
                        edits.Add(new(mod.Span, "internal"));
        if (finalizers)
            foreach (var destructor in root.DescendantNodes().OfType<DestructorDeclarationSyntax>())
                if (destructor.Body?.Statements.LastOrDefault() is ExpressionStatementSyntax stmt &&
                    stmt.Expression.ToString() == "base.Finalize()" && !stmt.ContainsDirectives)
                    edits.Add(new(stmt.Span, ""));
        if (delegates)
        {
            // A recovered var predicate cannot be typed until its LINQ source is known.
            foreach (var decl in root.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
            {
                if (!decl.Declaration.Type.IsVar || decl.Declaration.Variables.Count != 1 ||
                    decl.Declaration.Variables[0].Initializer?.Value is not AnonymousMethodExpressionSyntax fn ||
                    fn.ParameterList?.Parameters.Count != 1 || fn.Block == null || decl.ContainsDirectives ||
                    decl.Parent is not BlockSyntax block) continue;
                int next = block.Statements.IndexOf(decl) + 1;
                if (next >= block.Statements.Count) continue;
                var name = decl.Declaration.Variables[0].Identifier.ValueText;
                var uses = block.DescendantNodes().OfType<IdentifierNameSyntax>().Where(id => id.Identifier.ValueText == name).Take(2).ToArray();
                if (uses.Length != 1 || !block.Statements[next].Span.Contains(uses[0].Span) ||
                    uses[0].Parent is not ArgumentSyntax arg || arg.Parent?.Parent is not InvocationExpressionSyntax call ||
                    call.Expression is not MemberAccessExpressionSyntax access || access.Expression is not IdentifierNameSyntax ||
                    access.Name.Identifier.Text is not ("Where" or "Select" or "SelectMany") ||
                    call.ArgumentList.Arguments.Count != 1 || edits.Any(e => decl.Span.OverlapsWith(e.Span))) continue;
                string lambda = fn.ParameterList + " => " + fn.Block;
                if (SyntaxFactory.ParseExpression(lambda).ContainsDiagnostics) continue;
                edits.Add(new(decl.Span, ""));
                edits.Add(new(uses[0].Span, lambda));
            }
        }
        if (adds) RestoreAdds(root, edits);
        if (edits.Count == 0) return source;
        var result = root.GetText().WithChanges(edits).ToString();
        return !root.ContainsDiagnostics && CSharpSyntaxTree.ParseText(result).GetDiagnostics()
            .Any(d => d.Severity == DiagnosticSeverity.Error) ? source : result;
    }
    // Recover the two equivalent arms of List<T>.Add emitted by IL2CPP.
    // Require identical appended expressions and matching tails. Skip split struct
    // writes, branches with additional effects and temporaries used after the if.
    private static void RestoreAdds(SyntaxNode root, List<TextChange> edits)
    {
        foreach (var branch in root.DescendantNodes().OfType<IfStatementSyntax>())
        {
            if (branch.Parent is not BlockSyntax parent || branch.Statement is not BlockSyntax fast ||
                branch.Else?.Statement is not BlockSyntax slow || slow.Statements.Count == 0 ||
                branch.Condition is not BinaryExpressionSyntax test || !test.IsKind(SyntaxKind.LessThanExpression) ||
                fast.Statements.Count < 4 || branch.ContainsDirectives || branch.ContainsDiagnostics) continue;
            var statements = parent.Statements;
            int i = statements.IndexOf(branch);
            if (i < 3 || statements[i-3] is not LocalDeclarationStatementSyntax array ||
                array.Declaration.Variables.Count != 1 || array.Declaration.Type is not ArrayTypeSyntax ||
                array.Declaration.Variables[0].Initializer?.Value is not MemberAccessExpressionSyntax items ||
                items.Name.Identifier.Text != "_items" || items.Expression is not IdentifierNameSyntax list ||
                statements[i-2] is not LocalDeclarationStatementSyntax version ||
                version.Declaration.Variables.Count != 1 || fast.Statements[0] is not LocalDeclarationStatementSyntax size ||
                size.Declaration.Variables.Count != 1) continue;
            string target = list.ToString(), storage = array.Declaration.Variables[0].Identifier.Text;
            string v = version.Declaration.Variables[0].Identifier.Text;
            string n = size.Declaration.Variables[0].Identifier.Text;
            if (test.ToString() != $"(uint){target}.Count < (uint){storage}.Length" ||
                version.ToString() != $"int {v} = {target}._version + 1;" ||
                statements[i-1].ToString() != $"{target}._version = {v};" ||
                size.ToString() != $"int {n} = {target}.Count + 1;" ||
                fast.Statements[1].ToString() != $"{target}._size = {n};") continue;
            int j = 2;
            string dest = storage;
            if (fast.Statements[j] is LocalDeclarationStatementSyntax reload && reload.Declaration.Type is ArrayTypeSyntax &&
                reload.Declaration.Variables.Count == 1 && reload.Declaration.Variables[0].Initializer?.Value.ToString() == items.ToString())
            {
                dest = reload.Declaration.Variables[0].Identifier.Text;
                j++;
            }
            if (fast.Statements.Count != j + 1 + slow.Statements.Count ||
                fast.Statements[j] is not LocalDeclarationStatementSyntax count || count.Declaration.Variables.Count != 1 ||
                count.Declaration.Variables[0].Initializer?.Value.ToString() != target + ".Count" ||
                fast.Statements[j+1] is not ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax write } ||
                !write.IsKind(SyntaxKind.SimpleAssignmentExpression) ||
                slow.Statements[0] is not ExpressionStatementSyntax { Expression: InvocationExpressionSyntax add } ||
                add.Expression.ToString() != target + ".Add" || add.ArgumentList.Arguments.Count != 1 ||
                !SyntaxFactory.AreEquivalent(write.Right, add.ArgumentList.Arguments[0].Expression)) continue;
            string index = "[" + count.Declaration.Variables[0].Identifier.Text + "]";
            if (write.Left.ToString() != dest + index && write.Left.ToString() != target + index) continue;
            if (!fast.Statements.Skip(j+2).Select(s => s.ToString()).SequenceEqual(slow.Statements.Skip(1).Select(s => s.ToString()))) continue;
            var span = TextSpan.FromBounds(array.SpanStart, branch.Span.End);
            if (edits.Any(e => span.OverlapsWith(e.Span)) ||
                root.DescendantTrivia(span).Any(t => !t.IsKind(SyntaxKind.WhitespaceTrivia) && !t.IsKind(SyntaxKind.EndOfLineTrivia))) continue;
            if (parent.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id =>
                id.SpanStart >= slow.SpanStart && (id.Identifier.Text == storage || id.Identifier.Text == v))) continue;
            edits.Add(new(span, slow.Statements.Count == 1 ? add + ";" : slow.ToString()));
        }
    }
}
