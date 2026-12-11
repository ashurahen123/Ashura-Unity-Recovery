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
    public int Other => Members - Marked - WithoutBody - Empty - LiteralOrDefaultReturn;
    public List<string> ByValueReturnInRefMembers { get; } = new();
    public List<string> MarkedLocations { get; } = new();

    public string Describe() => Files == 0 ? "未找到默认游戏程序集的 C# 文件" :
        $"Assembly-CSharp · {Members} 个成员，{Marked} 个带未解析标记，{Empty} 个空体";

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
        else if (body?.Statements.Count == 0) Empty++;
        else
        {
            var returned = arrow?.Expression ?? (body?.Statements is [ReturnStatementSyntax statement] ? statement.Expression : null);
            if (returned is LiteralExpressionSyntax or DefaultExpressionSyntax) LiteralOrDefaultReturn++;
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
