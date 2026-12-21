using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal sealed class ScriptAudit
{
    public int Files { get; private set; }
    public int FilesWithSyntaxErrors { get; private set; }
    public int Members { get; private set; }
    public int Marked { get; private set; }
    public int WithoutBody { get; private set; }
    public int Empty { get; private set; }
    public int LiteralOrDefaultReturn { get; private set; }
    public int ThrowOnly { get; private set; }
    public List<string> ThrowOnlyLocations { get; } = new();
    public sealed record Diagnostic(string File, int Line, string Kind, string Message);
    public List<Diagnostic> Diagnostics { get; } = new();
    public int Other => Members - Marked - WithoutBody - Empty - LiteralOrDefaultReturn - ThrowOnly;
    public List<string> ByValueReturnInRefMembers { get; } = new();
    public List<string> MarkedLocations { get; } = new();

    public string Describe() => Files == 0 ? "未找到导出的 C# 脚本" :
        $"脚本审计 · {Files} 个文件，{FilesWithSyntaxErrors} 个文件有语法错误，{Members} 个成员，{Marked} 个带未解析标记，{Empty} 个空体，{ThrowOnly} 个仅抛异常，{LiteralOrDefaultReturn} 个仅返回常量或默认值（静态统计）";

    public static ScriptAudit Read(string directory)
    {
        var audit = new ScriptAudit();
        if (!Directory.Exists(directory)) return audit;
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file));
            var root = tree.GetRoot();
            audit.Files++;
            if (root.ContainsDiagnostics && tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
                audit.FilesWithSyntaxErrors++;
            var relativeFile = Path.GetRelativePath(directory, file);
            foreach (var trivia in root.DescendantTrivia().Where(IsMarker))
            {
                var comment = trivia.ToString();
                int end = trivia.IsKind(SyntaxKind.MultiLineCommentTrivia) && comment.EndsWith("*/", StringComparison.Ordinal)
                    ? comment.Length - 2 : comment.Length;
                var text = comment.AsSpan(2, end - 2).Trim();
                int bracket = text.IndexOf(']');
                int line = trivia.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                audit.Diagnostics.Add(new(relativeFile, line, text[1..bracket].ToString(), text[(bracket + 1)..].Trim().ToString()));
            }
            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case BaseMethodDeclarationSyntax method:
                        audit.Count(file, directory, method, method.Body, method.ExpressionBody);
                        break;
                    case AccessorDeclarationSyntax accessor:
                        audit.Count(file, directory, accessor, accessor.Body, accessor.ExpressionBody);
                        break;
                    case BasePropertyDeclarationSyntax property when property is PropertyDeclarationSyntax { ExpressionBody: { } } or IndexerDeclarationSyntax { ExpressionBody: { } }:
                        var expression = property is PropertyDeclarationSyntax p ? p.ExpressionBody : ((IndexerDeclarationSyntax)property).ExpressionBody;
                        audit.Count(file, directory, property, null, expression);
                        break;
                }
            }
        }
        return audit;
    }

    private void Count(string file, string directory, SyntaxNode node, BlockSyntax? body, ArrowExpressionClauseSyntax? arrow)
    {
        Members++;
        var declaration = node is AccessorDeclarationSyntax ? node.Parent?.Parent : node;
        bool returnsReference = declaration is MethodDeclarationSyntax { ReturnType: RefTypeSyntax } or
            PropertyDeclarationSyntax { Type: RefTypeSyntax } or IndexerDeclarationSyntax { Type: RefTypeSyntax };
        if (returnsReference)
        {
            // Returns inside lambdas and local functions belong to a separate signature.
            var statements = body?.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                .OfType<ReturnStatementSyntax>();
            if (arrow?.Expression is not (null or RefExpressionSyntax or ThrowExpressionSyntax) ||
                statements?.Any(r => r.Expression is not (null or RefExpressionSyntax or ThrowExpressionSyntax)) == true)
            {
                int line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                ByValueReturnInRefMembers.Add($"{Path.GetRelativePath(directory, file)}:{line}");
            }
        }
        if (node.DescendantTrivia().Any(IsMarker))
        {
            Marked++;
            int line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            MarkedLocations.Add($"{Path.GetRelativePath(directory, file)}:{line}");
        }
        else if (body == null && arrow == null) WithoutBody++;
        else if (body?.Statements.Count == 0 || body?.Statements is [ReturnStatementSyntax { Expression: null }]) Empty++;
        else
        {
            var returned = arrow?.Expression ?? (body?.Statements is [ReturnStatementSyntax statement] ? statement.Expression : null);
            while (returned is ParenthesizedExpressionSyntax wrapped) returned = wrapped.Expression;
            if (body?.Statements is [ThrowStatementSyntax] || returned is ThrowExpressionSyntax)
            {
                ThrowOnly++;
                int line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                ThrowOnlyLocations.Add($"{Path.GetRelativePath(directory, file)}:{line}");
            }
            else if (returned is LiteralExpressionSyntax or DefaultExpressionSyntax) LiteralOrDefaultReturn++;
        }
    }

    private static bool IsMarker(SyntaxTrivia trivia)
    {
        if (!trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) && !trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)) return false;
        var value = trivia.ToString().AsSpan(2).TrimStart();
        return value.StartsWith("[AnalysisError]") || value.StartsWith("[AnalysisWarning]") ||
            value.StartsWith("[AnalysisSummary]") || value.StartsWith("[DecompilerNote]");
    }
}
