using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ashura.LocalV9;

// IL2CPP sometimes reuses a scalar register for a field of a reference type.
// Only split a straight-line store when both field symbols can be resolved locally.
internal static class RegisterReuse
{
    internal static int Repair(string scripts)
    {
        if (!Directory.Exists(scripts) || !File.Exists(typeof(object).Assembly.Location)) return 0;
        int changed = 0;
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        foreach (string folder in Directory.EnumerateDirectories(scripts))
        {
            if (!File.Exists(Path.Combine(folder, Path.GetFileName(folder) + ".asmdef"))) continue;
            var paths = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories).Take(257).ToArray();
            if (paths.Length > 256) continue;
            var candidates = paths.Where(p =>
            {
                string text = File.ReadAllText(p);
                return text.Contains("= default(") && (text.Contains("double num") || text.Contains("float num")) &&
                    text.Contains(" = num") && text.Contains("global::");
            }).ToHashSet();
            if (candidates.Count == 0) continue;
            var compilation = CSharpCompilation.Create("RegisterAnalysis",
                paths.Select(p => CSharpSyntaxTree.ParseText(File.ReadAllText(p), path: p)), [core]);
            foreach (var tree in compilation.SyntaxTrees.Where(t => candidates.Contains(t.FilePath)))
            {
                var root = tree.GetRoot();
                if (root.ContainsDiagnostics) continue;
                var model = compilation.GetSemanticModel(tree);
                var edits = new List<TextChange>();
                foreach (var a in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                {
                    if (a.Left is not IdentifierNameSyntax id || !id.Identifier.Text.StartsWith("num", StringComparison.Ordinal) ||
                        !a.IsKind(SyntaxKind.SimpleAssignmentExpression) || a.Right is not MemberAccessExpressionSyntax ||
                        a.Parent is not ExpressionStatementSyntax { Parent: BlockSyntax block } ||
                        block.ContainsDirectives || block.DescendantNodes().OfType<LabeledStatementSyntax>().Any() ||
                        model.GetSymbolInfo(id).Symbol is not ILocalSymbol { Type.SpecialType: SpecialType.System_Single or SpecialType.System_Double } scalar ||
                        model.GetSymbolInfo(a.Right).Symbol is not IFieldSymbol { Type.TypeKind: TypeKind.Class } field ||
                        field.Type.Locations.All(l => !l.IsInSource) ||
                        scalar.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax().Parent?.Parent is not LocalDeclarationStatementSyntax declaration ||
                        !(declaration.Parent == block || block.Parent is IfStatementSyntax branch && branch.Parent == declaration.Parent) ||
                        declaration.Span.End >= a.SpanStart || scalar.RefKind != RefKind.None) continue;
                    var method = block.AncestorsAndSelf().OfType<MethodDeclarationSyntax>().FirstOrDefault();
                    if (method == null || method.ContainsDirectives ||
                        method.DescendantNodes().Any(n => n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or GotoStatementSyntax)) continue;
                    var names = method.DescendantNodes().OfType<IdentifierNameSyntax>().ToArray();
                    var reads = names.Where(n => n.SpanStart > a.Span.End && n.Identifier.Text == id.Identifier.Text &&
                        SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(n).Symbol, scalar)).ToArray();
                    if (reads.Length is < 1 or > 2 ||
                        reads[0].Parent is not AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax dest } store ||
                        store.Right != reads[0] || !store.IsKind(SyntaxKind.SimpleAssignmentExpression) ||
                        store.Parent?.Parent != block || model.GetSymbolInfo(dest).Symbol is not IFieldSymbol target ||
                        !SymbolEqualityComparer.Default.Equals(target.Type, field.Type)) continue;
                    var changes = new List<TextChange>();
                    if (reads.Length == 2)
                    {
                        if (reads[1].Parent is not AssignmentExpressionSyntax { Left: IdentifierNameSyntax copy } extra ||
                            extra.Right != reads[1] || !extra.IsKind(SyntaxKind.SimpleAssignmentExpression) ||
                            extra.Parent is not ExpressionStatementSyntax drop || drop.Parent != block ||
                            drop.DescendantTrivia().Any(t => t.IsKind(SyntaxKind.MultiLineCommentTrivia)) ||
                            model.GetSymbolInfo(copy).Symbol is not ILocalSymbol local ||
                            !DeadCopies(local, names, model)) continue;
                        changes.Add(new(drop.Span, ""));
                    }
                    string name = id.Identifier.Text + "Ref";
                    if (method.DescendantTokens().Any(t => t.ValueText == name)) continue;
                    changes.Add(new(id.Span, "var " + name));
                    changes.Add(new(reads[0].Span, name));
                    if (!changes.Any(c => edits.Any(e => e.Span.OverlapsWith(c.Span)))) edits.AddRange(changes);
                }
                if (edits.Count == 0) continue;
                string result = root.GetText().WithChanges(edits).ToString();
                if (CSharpSyntaxTree.ParseText(result).GetRoot().ContainsDiagnostics) continue;
                File.WriteAllText(tree.FilePath, result);
                changed++;
            }
        }
        return changed;
    }

    // Follow copy cycles. A single observable use, conversion or alias disqualifies the drop.
    private static bool DeadCopies(ILocalSymbol start, IdentifierNameSyntax[] names, SemanticModel model)
    {
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var work = new Stack<ILocalSymbol>();
        work.Push(start);
        while (work.TryPop(out var current))
        {
            if (!seen.Add(current)) continue;
            if (current.RefKind != RefKind.None || !SymbolEqualityComparer.Default.Equals(current.Type, start.Type) ||
                current.Type.SpecialType is not (SpecialType.System_Double or SpecialType.System_Single)) return false;
            foreach (var n in names.Where(n => n.Identifier.ValueText == current.Name &&
                SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(n).Symbol, current)))
            {
                if (n.Parent is AssignmentExpressionSyntax a && a.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
                    a.Parent is ExpressionStatementSyntax)
                {
                    if (a.Left == n) continue;
                    if (a.Right == n && model.GetSymbolInfo(a.Left).Symbol is ILocalSymbol next)
                    {
                        work.Push(next);
                        continue;
                    }
                }
                if (n.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax v } &&
                    model.GetDeclaredSymbol(v) is ILocalSymbol init)
                {
                    work.Push(init);
                    continue;
                }
                return false;
            }
        }
        return true;
    }
}
