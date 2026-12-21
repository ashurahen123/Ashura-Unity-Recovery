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
        bool animator = source.Contains("AnimatorStateInfo") && source.Contains(".m_Loop");
        bool backing = source.Contains("_k__BackingField =");
        bool offsets = source.Contains("object ") && source.Contains(" - ");
        if (!(backing || offsets || animator || metadata || adds || closures || finalizers || generics || delegates || embedded)) return source;
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        var edits = new List<TextChange>();
        if (animator) RestoreAnimatorState(root, edits);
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
        if (backing) RestoreInitializers(root, edits);
        if (offsets) RemoveDeadOffsets(root, edits);
        if (edits.Count == 0) return source;
        var result = root.GetText().WithChanges(edits).ToString();
        return !root.ContainsDiagnostics && CSharpSyntaxTree.ParseText(result).GetDiagnostics()
            .Any(d => d.Severity == DiagnosticSeverity.Error) ? source : result;
    }
    // Run after library fingerprinting. Preserve both the original predicates and unresolved call markers.
    internal static int RepairBodies(string scripts)
    {
        if (!Directory.Exists(scripts)) return 0;
        int changed = 0;
        foreach (var path in Directory.EnumerateFiles(scripts, "*.cs", SearchOption.AllDirectories))
        {
            string source = File.ReadAllText(path);
            string result = RewriteBody(source);
            if (result == source) continue;
            File.WriteAllText(path, result);
            changed++;
        }
        return changed;
    }

    internal static string RewriteBody(string source)
    {
        bool adds = source.Contains("._version = ") && source.Contains("._items;");
        bool captures = source.Contains("= delegate") && source.Contains("global::");
        if (!adds && !captures) return source;
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        if (root.ContainsDiagnostics) return source;
        var edits = new List<TextChange>();
        if (adds) RestoreAdds(root, edits, split: true);
        if (captures)
        foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            if (method.Body is not { } body || body.ContainsDirectives || !body.DescendantNodes().OfType<AnonymousMethodExpressionSyntax>().Any()) continue;
            foreach (var local in body.Statements.OfType<LocalDeclarationStatementSyntax>())
            {
                if (local.Declaration.Variables.Count != 1 || local.Modifiers.Count != 0 ||
                    local.UsingKeyword.RawKind != 0 || edits.Any(e => e.Span.OverlapsWith(local.Span)) ||
                    local.DescendantTrivia().Any(t => t.IsKind(SyntaxKind.MultiLineCommentTrivia))) continue;
                var v = local.Declaration.Variables[0];
                if (v.Initializer?.Value is not IdentifierNameSyntax id || id.Identifier.Text != v.Identifier.Text ||
                    !method.ParameterList.Parameters.Any(p => p.Identifier.Text == v.Identifier.Text && p.Modifiers.Count == 0 &&
                        SyntaxFactory.AreEquivalent(p.Type, local.Declaration.Type))) continue;
                // Illegal "T arg = arg;" from a captured parameter. Refuse writes or aliases.
                var uses = body.DescendantNodes().OfType<IdentifierNameSyntax>().Where(n => n.Identifier.Text == v.Identifier.Text).ToArray();
                if (!uses.Any(n => n.Ancestors().OfType<AnonymousMethodExpressionSyntax>().Any()) ||
                    uses.Any(n => n.Parent is PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax ||
                        n.Parent is ArgumentSyntax a && a.RefKindKeyword.RawKind != 0 ||
                        n.Ancestors().OfType<AssignmentExpressionSyntax>().Any(a => a.Left.Span.Contains(n.Span)))) continue;
                edits.Add(new(local.Span, ""));
            }
        }
        if (edits.Count == 0) return source;
        string result = root.GetText().WithChanges(edits).ToString();
        return CSharpSyntaxTree.ParseText(result).GetRoot().ContainsDiagnostics ? source : result;
    }

    // Recover the two equivalent arms of List<T>.Add emitted by IL2CPP.
    // Require identical appended expressions and matching tails. Skip split struct
    // writes, branches with additional effects and temporaries used after the if.
    private static void RestoreAdds(SyntaxNode root, List<TextChange> edits, bool split = false)
    {
        foreach (var branch in root.DescendantNodes().OfType<IfStatementSyntax>())
        {
            if (branch.Parent is not BlockSyntax parent || branch.Statement is not BlockSyntax fast ||
                branch.Else?.Statement is not BlockSyntax slow || slow.Statements.Count == 0 ||
                branch.Condition is not BinaryExpressionSyntax test || !test.IsKind(SyntaxKind.LessThanExpression) ||
                fast.Statements.Count < 4 || branch.ContainsDirectives || branch.ContainsDiagnostics) continue;
            var statements = parent.Statements;
            int i = statements.IndexOf(branch);
            // An unrelated register spill sometimes separates the version write and test.
            LocalDeclarationStatementSyntax? spill = null;
            if (split && i > 3 && statements[i-1] is LocalDeclarationStatementSyntax temp &&
                temp.Declaration.Type.ToString() == "global::System.IntPtr" && temp.Declaration.Variables.Count == 1 &&
                temp.Declaration.Variables[0].Initializer?.Value.ToString() == "default(global::System.IntPtr)")
            {
                spill = temp;
                i--;
            }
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
            if (fast.Statements.Count < j + 2 ||
                fast.Statements[j] is not LocalDeclarationStatementSyntax count || count.Declaration.Variables.Count != 1 ||
                count.Declaration.Variables[0].Initializer?.Value.ToString() != target + ".Count" ||
                fast.Statements[j+1] is not ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax write } ||
                !write.IsKind(SyntaxKind.SimpleAssignmentExpression) ||
                slow.Statements[0] is not ExpressionStatementSyntax { Expression: InvocationExpressionSyntax add } ||
                add.Expression.ToString() != target + ".Add" || add.ArgumentList.Arguments.Count != 1 ||
                !SyntaxFactory.AreEquivalent(write.Right, add.ArgumentList.Arguments[0].Expression)) continue;
            string index = "[" + count.Declaration.Variables[0].Identifier.Text + "]";
            if (write.Left.ToString() != dest + index && write.Left.ToString() != target + index) continue;
            bool commonTail = fast.Statements.Skip(j+2).Select(s => s.ToString()).SequenceEqual(slow.Statements.Skip(1).Select(s => s.ToString()));
            if (!split && !commonTail) continue;
            if (split && !commonTail)
            {
                // Preserve the branch predicate before Add changes the count and capacity.
                // Only allow the observed extra register reset, never move arbitrary effects.
                if (fast.Statements.Count != j + 2 || slow.Statements.Count != 2 ||
                    slow.Statements[1] is not ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax reset } ||
                    reset.Left is not IdentifierNameSyntax reg || !reset.IsKind(SyntaxKind.SimpleAssignmentExpression) ||
                    reset.Right.ToString() != "(global::System.IntPtr)0" ||
                    !branch.Ancestors().OfType<BlockSyntax>().Any(b => b.Statements.OfType<LocalDeclarationStatementSyntax>()
                        .Any(l => l.Span.End < branch.SpanStart && l.Declaration.Type.ToString() == "global::System.IntPtr" &&
                            l.Declaration.Variables.Any(vr => vr.Identifier.Text == reg.Identifier.Text)))) continue;
            }
            var span = TextSpan.FromBounds(array.SpanStart, branch.Span.End);
            if (edits.Any(e => span.OverlapsWith(e.Span)) ||
                root.DescendantTrivia(span).Any(t => !t.IsKind(SyntaxKind.WhitespaceTrivia) && !t.IsKind(SyntaxKind.EndOfLineTrivia))) continue;
            if (parent.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id =>
                id.SpanStart >= slow.SpanStart && (id.Identifier.Text == storage || id.Identifier.Text == v))) continue;
            string prefix = spill == null ? "" : spill + Environment.NewLine;
            string replacement = commonTail ? (slow.Statements.Count == 1 ? add + ";" : slow.ToString()) :
                $"if ({target}.Count < {target}.Capacity) {{ {add}; }} else {slow}";
            edits.Add(new(span, prefix + replacement));
        }
    }
    // An IL2CPP struct copy may be printed as writes to Unity's private fields.
    // Match the complete copy sequence, not the layout of any one Unity version.
    private static void RestoreAnimatorState(SyntaxNode root, List<TextChange> edits)
    {
        const string info = "global::UnityEngine.AnimatorStateInfo";
        foreach (var prop in root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
        {
            if (prop.Type.ToString() != info || prop.AccessorList is not { Accessors.Count: 2 } accessors ||
                prop.ContainsDirectives || !accessors.ToString().Contains("return this;") ||
                !accessors.ToString().Contains("this." + prop.Identifier.Text + ".m_Loop") ||
                !accessors.Accessors.All(a => a.Body != null && a.AttributeLists.Count == 1 &&
                    a.AttributeLists[0].ToString() == "[global::System.Runtime.CompilerServices.CompilerGenerated]" &&
                    !a.Body.DescendantNodes().OfType<InvocationExpressionSyntax>().Any())) continue;
            foreach (var accessor in accessors.Accessors)
                edits.Add(new(accessor.Body!.Span, ";"));
        }
        foreach (var method in root.DescendantNodes().OfType<BaseMethodDeclarationSyntax>())
        {
            if (method is not ConstructorDeclarationSyntax &&
                method is not MethodDeclarationSyntax { Identifier.ValueText: "OnStateEnter" or "OnStateExit" or "OnStateUpdate" or "OnStateIK" or "OnStateMove" }) continue;
            var candidates = method.ParameterList.Parameters.Where(p => p.Type?.ToString() == info).ToArray();
            if (candidates.Length != 1) continue;
            string source = candidates[0].Identifier.Text;
            foreach (var block in method.DescendantNodes().OfType<BlockSyntax>())
            {
                var stmts = block.Statements;
                for (int i = 0; i + 4 < stmts.Count; i++)
                {
                    if (stmts[i] is not LocalDeclarationStatementSyntax temp || temp.Declaration.Type.ToString() != info ||
                        temp.Declaration.Variables.Count != 1 || temp.Declaration.Variables[0].Initializer?.Value is not MemberAccessExpressionSyntax dest ||
                        dest.Expression is not (ThisExpressionSyntax or IdentifierNameSyntax)) continue;
                    string name = temp.Declaration.Variables[0].Identifier.Text;
                    if (stmts[i+4].ToString() != $"{dest} = {name};") continue;
                    var writes = stmts.Skip(i+1).Take(3).OfType<ExpressionStatementSyntax>()
                        .Select(s => s.Expression).OfType<AssignmentExpressionSyntax>().ToArray();
                    if (writes.Length != 3 || writes.Any(a => !a.IsKind(SyntaxKind.SimpleAssignmentExpression)) ||
                        writes[0].Left.ToString() != name + ".m_Loop" || writes[1].Left.ToString() != name + ".m_Name" ||
                        writes[2].Left.ToString() != name + ".m_Loop" || writes[0].Right is not CastExpressionSyntax cast ||
                        cast.Type.ToString() != "int") continue;
                    var reads = new List<LocalDeclarationStatementSyntax>();
                    bool FromField(ExpressionSyntax expression, string field)
                    {
                        string member = source + "." + field;
                        if (expression.ToString() == member) return true;
                        if (expression is not IdentifierNameSyntax id) return false;
                        var local = stmts.Take(i).OfType<LocalDeclarationStatementSyntax>().LastOrDefault(l =>
                            l.Declaration.Variables.Count == 1 && l.Declaration.Variables[0].Identifier.Text == id.Identifier.Text &&
                            l.Declaration.Variables[0].Initializer?.Value.ToString() == member);
                        if (local == null || block.DescendantNodes().OfType<IdentifierNameSyntax>()
                            .Count(t => t.Identifier.Text == id.Identifier.Text) != 1) return false;
                        reads.Add(local);
                        return true;
                    }
                    if (!FromField(cast.Expression, "m_Length") || !FromField(writes[1].Right, "m_Name") ||
                        !FromField(writes[2].Right, "m_Loop") || block.DescendantNodes().OfType<IdentifierNameSyntax>()
                            .Count(t => t.Identifier.Text == name) != 4 || block.ContainsDirectives) continue;
                    foreach (var read in reads) edits.Add(new(read.Span, ""));
                    edits.Add(new(TextSpan.FromBounds(temp.SpanStart, stmts[i+4].Span.End), $"{dest} = {source};"));
                }
            }
        }
    }
    private static void RestoreInitializers(SyntaxNode root, List<TextChange> edits)
    {
        var types = root.DescendantNodes().OfType<TypeDeclarationSyntax>()
            .Where(t => t.TypeParameterList == null)
            .ToLookup(t => "global::" + string.Join(".", t.AncestorsAndSelf().Reverse().Select(n => n switch
            {
                TypeDeclarationSyntax c => c.Identifier.Text,
                BaseNamespaceDeclarationSyntax ns => ns.Name.ToString(),
                _ => null
            }).Where(n => n != null)));
        foreach (var creation in root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
        {
            if (creation.Initializer == null) continue;
            var matches = types[creation.Type.ToString()];
            if (matches.Count() != 1) continue;
            var members = matches.First().Members;
            foreach (var set in creation.Initializer.Expressions.OfType<AssignmentExpressionSyntax>())
            {
                if (set.Left is not IdentifierNameSyntax id || !set.IsKind(SyntaxKind.SimpleAssignmentExpression)) continue;
                string raw = id.Identifier.ValueText;
                const string suffix = "_k__BackingField";
                if (!raw.StartsWith('_') || !raw.EndsWith(suffix, StringComparison.Ordinal) || raw.Length <= suffix.Length + 1) continue;
                string name = raw[1..^suffix.Length];
                if (members.OfType<FieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables).Any(v => v.Identifier.ValueText == raw)) continue;
                var property = members.OfType<PropertyDeclarationSyntax>().FirstOrDefault(p => p.Identifier.ValueText == name &&
                    p.Modifiers.Any(SyntaxKind.PublicKeyword) && p.AccessorList?.Accessors.Any(a =>
                        a.IsKind(SyntaxKind.SetAccessorDeclaration) && a.Modifiers.Count == 0 && a.SemicolonToken.IsKind(SyntaxKind.SemicolonToken)) == true);
                if (property != null && !edits.Any(e => e.Span.OverlapsWith(id.Span)))
                    edits.Add(new(id.Span, property.Identifier.Text));
            }
        }
    }

    // Unused IL2CPP stack-address temporaries can surface as illegal object -
    // integer expressions. Only discard a dead calculation or an initialization
    // immediately overwritten by an out argument. Leave live operands untouched.
    private static void RemoveDeadOffsets(SyntaxNode root, List<TextChange> edits)
    {
        foreach (var method in root.DescendantNodes().OfType<BaseMethodDeclarationSyntax>())
        {
            if (method.Body == null || method.ContainsDirectives) continue;
            var locals = method.Body.DescendantNodes().OfType<LocalDeclarationStatementSyntax>()
                .Where(l => l.Declaration.Type.ToString() == "object" && l.Declaration.Variables.Count == 1).ToArray();
            if (locals.Length < 2) continue;
            var uses = method.Body.DescendantNodes().OfType<IdentifierNameSyntax>().ToLookup(x => x.Identifier.Text);
            foreach (var local in locals)
            {
                var variable = local.Declaration.Variables[0];
                if (variable.Initializer?.Value is not BinaryExpressionSyntax sub || !sub.IsKind(SyntaxKind.SubtractExpression) ||
                    sub.Left is not IdentifierNameSyntax left || sub.Right is not LiteralExpressionSyntax { Token.Value: int offset } ||
                    offset <= 0 || offset % 4 != 0 || local.Parent is not BlockSyntax block ||
                    local.Modifiers.Count > 0 || edits.Any(e => e.Span.OverlapsWith(local.Span))) continue;
                var bases = locals.Where(l => l.Declaration.Variables[0].Identifier.Text == left.Identifier.Text &&
                    l.Span.End < local.SpanStart && l.Parent is BlockSyntax scope && scope.Span.Contains(local.Span)).ToList();
                if (bases.Count != 1) continue;
                var references = uses[variable.Identifier.Text].ToArray();
                if (references.Length == 0)
                    edits.Add(new(local.Span, ""));
                else if (references[0].Parent is ArgumentSyntax arg && arg.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) &&
                    arg.Parent?.Parent is InvocationExpressionSyntax call &&
                    block.Statements.ElementAtOrDefault(block.Statements.IndexOf(local)+1) is StatementSyntax next &&
                    (next is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax action } && action == call ||
                     next is LocalDeclarationStatementSyntax decl && decl.Declaration.Variables.FirstOrDefault()?.Initializer?.Value == call))
                    edits.Add(new(variable.Initializer.Span, ""));
            }
        }
    }
}
