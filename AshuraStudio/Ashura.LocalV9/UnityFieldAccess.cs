using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ashura.LocalV9;

internal static class UnityFieldAccess
{
    // Restrict to engine types whose public API preserves these values.
    private static string? Property(string type, string field) => (type,field) switch
    {
        ("global::UnityEngine.Bounds","m_Extents") => "extents",
        ("global::UnityEngine.Bounds","m_Center") => "center",
        ("global::UnityEngine.Vector2Int" or "global::UnityEngine.Vector3Int","m_X") => "x",
        ("global::UnityEngine.Vector2Int" or "global::UnityEngine.Vector3Int","m_Y") => "y",
        ("global::UnityEngine.Vector3Int","m_Z") => "z",
        ("global::UnityEngine.BoneWeight","m_BoneIndex0") => "boneIndex0",
        ("global::UnityEngine.BoneWeight","m_Weight0") => "weight0",
        ("global::UnityEngine.UI.GridLayoutGroup","m_CellSize") => "cellSize",
        ("global::UnityEngine.UI.GridLayoutGroup","m_Spacing") => "spacing",
        ("global::UnityEngine.AI.NavMeshBuildSettings","m_AgentClimb") => "agentClimb",
        (_, "m_Length") when type.StartsWith("global::Unity.Collections.NativeArray<", StringComparison.Ordinal) => "Length",
        _ => null
    };

    internal static int Repair(string scripts)
    {
        if (!Directory.Exists(scripts)) return 0;
        int changed = 0;
        foreach (var file in Directory.EnumerateFiles(scripts, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            if (!text.Contains(".m_") || !text.Contains("global::Unity")) continue;
            var root = CSharpSyntaxTree.ParseText(text).GetRoot();
            if (root.ContainsDiagnostics) continue;
            var edits = new List<TextChange>();
            foreach (var access in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
            {
                string field = access.Name.Identifier.Text;
                if (!field.StartsWith("m_", StringComparison.Ordinal) || access.ContainsDirectives ||
                    access.Parent is RefExpressionSyntax or ArgumentSyntax { RefKindKeyword.RawKind: not 0 } ||
                    edits.Any(e => e.Span.OverlapsWith(access.Span))) continue;
                var owner = access.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
                if (owner == null) continue;
                string? type = null;
                if (access.Expression is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member)
                {
                    type = owner.Members.OfType<FieldDeclarationSyntax>()
                        .FirstOrDefault(f => f.Declaration.Variables.Any(v => v.Identifier.Text == member.Name.Identifier.Text))?.Declaration.Type.ToString();
                }
                else if (access.Expression is IdentifierNameSyntax name)
                {
                    var method = access.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault();
                    if (method == null) continue;
                    var types = method.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                        .Where(v => v.Identifier.Text == name.Identifier.Text && v.Parent is VariableDeclarationSyntax)
                        .Select(v => ((VariableDeclarationSyntax)v.Parent!).Type.ToString())
                        .Concat(method.ParameterList.Parameters.Where(p => p.Identifier.Text == name.Identifier.Text).Select(p => p.Type?.ToString()))
                        .Distinct().ToArray();
                    if (types.Length == 1) type = types[0];
                }
                if (type == null || Property(type,field) is not string property) continue;
                if (access.Parent is AssignmentExpressionSyntax assign && assign.Left == access && property == "Length") continue;
                if (access.Parent is MemberAccessExpressionSyntax part && part.Parent is AssignmentExpressionSyntax store &&
                    store.Left == part)
                {
                    if (type != "global::UnityEngine.Bounds" || !store.IsKind(SyntaxKind.SimpleAssignmentExpression) ||
                        store.Parent is not ExpressionStatementSyntax statement || statement.ContainsDirectives ||
                        part.Name.Identifier.Text is not ("x" or "y" or "z") || store.Right.ToString().Contains(".m_")) continue;
                    // Unity returns a Vector3 copy. Mutate the copy and assign it back once.
                    string tmp = "ashuraBounds" + store.SpanStart;
                    if (text.Contains(tmp)) continue;
                    string receiver = access.Expression + "." + property;
                    edits.Add(new(statement.Span, $"{{ var {tmp} = {receiver}; {tmp}.{part.Name} = {store.Right}; {receiver} = {tmp}; }}"));
                }
                else edits.Add(new(access.Name.Span,property));
            }
            if (edits.Count == 0) continue;
            string result = root.GetText().WithChanges(edits).ToString();
            if (CSharpSyntaxTree.ParseText(result).GetRoot().ContainsDiagnostics) continue;
            File.WriteAllText(file,result);
            changed++;
        }
        return changed;
    }
}
