using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ashura.LocalV9;

// For split IL2CPP operations that cannot be folded to Add, model the Mono List layout.
// Never apply the adapter to unrelated containers or to a custom field with the same name.
internal static class SplitList
{
    const string Bridge = "global::AshuraGenerated.MonoList";
    const string Adapter = """
// Generated for Unity's Mono List<T>. Field metadata is cached per element type.
namespace AshuraGenerated
{
    using System;
    using System.Reflection;
    using System.Collections.Generic;
    internal static class MonoList
    {
        private static class Fields<T>
        {
            static FieldInfo Field(string name, Type type)
            {
                var f = typeof(List<T>).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null || f.FieldType != type) throw new NotSupportedException("Unknown List<T> layout: " + name);
                return f;
            }
            internal static readonly FieldInfo Items = Field("_items", typeof(T[]));
            internal static readonly FieldInfo Size = Field("_size", typeof(int));
            internal static readonly FieldInfo Version = Field("_version", typeof(int));
        }
        public static T[] Items<T>(List<T> list) => (T[])Fields<T>.Items.GetValue(list);
        public static int Version<T>(List<T> list) => (int)Fields<T>.Version.GetValue(list);
        public static void SetVersion<T>(List<T> list, int value) => Fields<T>.Version.SetValue(list, value);
        public static void SetSize<T>(List<T> list, int value)
        {
            if ((uint)value > (uint)list.Capacity) throw new ArgumentOutOfRangeException(nameof(value));
            Fields<T>.Size.SetValue(list, value);
        }
    }
}
""";
    public static int Repair(string scripts)
    {
        int total = 0;
        if (!Directory.Exists(scripts)) return total;
        foreach (string folder in Directory.EnumerateDirectories(scripts))
        {
            string helper = Path.Combine(folder, "AshuraMonoList.cs");
            bool predefined = Path.GetFileName(folder) == "Assembly-CSharp";
            if (!predefined && !File.Exists(Path.Combine(folder, Path.GetFileName(folder) + ".asmdef"))) continue;
            if (File.Exists(helper) && File.ReadAllText(helper) != Adapter) continue;
            if (Directory.EnumerateFiles(folder, "*.asmdef", SearchOption.AllDirectories).Skip(predefined ? 0 : 1).Any()) continue;
            bool used = false;
            foreach (string file in Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories))
            {
                string source = File.ReadAllText(file);
                if ((!source.Contains("._version") && !source.Contains("._items") && !source.Contains("._size")) ||
                    !source.Contains("global::System.Collections.Generic.List<")) continue;
                var root = CSharpSyntaxTree.ParseText(source).GetRoot();
                if (root.ContainsDiagnostics) continue;
                var edits = new List<TextChange>();
                foreach (var method in root.DescendantNodes().OfType<BaseMethodDeclarationSyntax>())
                {
                    if (method.Body == null || method.ContainsDirectives) continue;
                    var vars = method.Body.DescendantNodes().OfType<VariableDeclaratorSyntax>().Where(v =>
                        v.Parent is VariableDeclarationSyntax d && d.Type.ToString().StartsWith("global::System.Collections.Generic.List<", StringComparison.Ordinal) &&
                        d.Type is QualifiedNameSyntax { Right: GenericNameSyntax }).Select(v => v.Identifier.Text)
                        .Concat(method.ParameterList.Parameters.Where(p => p.Type is QualifiedNameSyntax { Right: GenericNameSyntax } &&
                            p.Type.ToString().StartsWith("global::System.Collections.Generic.List<", StringComparison.Ordinal)).Select(p => p.Identifier.Text))
                        .ToHashSet(StringComparer.Ordinal);
                    if (vars.Count == 0) continue;
                    foreach (var member in method.Body.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    {
                        if (member.Expression is not IdentifierNameSyntax id || !vars.Contains(id.Identifier.Text) ||
                            member.Name.Identifier.Text is not ("_size" or "_items" or "_version")) continue;
                        string target = id.Identifier.Text;
                        string field = member.Name.Identifier.Text;
                        if (member.Parent is AssignmentExpressionSyntax assignment && assignment.Left == member)
                        {
                            if (!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) ||
                                assignment.Parent is not ExpressionStatementSyntax { Parent: BlockSyntax block } statement ||
                                field == "_items" || assignment.Right is not (IdentifierNameSyntax or LiteralExpressionSyntax)) continue;
                            string api = field == "_version" ? "SetVersion" : "SetSize";
                            edits.Add(new(assignment.Span, $"{Bridge}.{api}({target}, {assignment.Right})"));
                            if (field == "_size") RepairIndex(block, statement, target, assignment.Right.ToString(), edits);
                        }
                        else if (member.Parent is EqualsValueClauseSyntax or BinaryExpressionSyntax or AssignmentExpressionSyntax ||
                            member.Parent is ArgumentSyntax arg && arg.RefKindKeyword.RawKind == 0 && field == "_items")
                        {
                            string read = field switch
                            {
                                "_items" => $"{Bridge}.Items({target})",
                                "_version" => $"{Bridge}.Version({target})",
                                _ => $"{target}.Count"
                            };
                            edits.Add(new(member.Span, read));
                        }
                    }
                }
                if (edits.Count == 0) continue;
                var ordered = edits.OrderBy(e => e.Span.Start).ToArray();
                if (ordered.Zip(ordered.Skip(1)).Any(p => p.First.Span.OverlapsWith(p.Second.Span))) continue;
                string result = root.GetText().WithChanges(ordered).ToString();
                if (CSharpSyntaxTree.ParseText(result).GetRoot().ContainsDiagnostics) continue;
                File.WriteAllText(file, result);
                used = true;
                total++;
            }
            if (used && !File.Exists(helper)) File.WriteAllText(helper, Adapter);
        }
        return total;
    }

    private static void RepairIndex(BlockSyntax block, StatementSyntax set, string list, string newSize, List<TextChange> edits)
    {
        int i = block.Statements.IndexOf(set);
        if (i < 1 || block.Statements[i-1].ToString() != $"int {newSize} = {list}.Count + 1;") return;
        // The old count, not the incremented size, is the destination for every vector component.
        for (int j = i + 1; j + 1 < block.Statements.Count; j++)
        {
            var current = block.Statements[j];
            if (current is LocalDeclarationStatementSyntax decl && decl.Declaration.Variables.Count == 1 &&
                decl.Declaration.Variables[0] is { Initializer.Value: MemberAccessExpressionSyntax count } v &&
                count.ToString() == list + ".Count")
            {
                var next = block.Statements[j+1];
                var element = next.DescendantNodes().OfType<ElementAccessExpressionSyntax>().FirstOrDefault(e =>
                    e.ArgumentList.ToString() == "[" + v.Identifier.Text + "]" &&
                    (e.Parent is RefExpressionSyntax || e.Parent is AssignmentExpressionSyntax a && a.Left == e));
                if (element == null) break;
                // Write the backing slot directly. List<T>.this[int] would increment the version a second time.
                edits.Add(new(count.Span, list + ".Count - 1"));
                if (element.Expression.ToString() == list)
                    edits.Add(new(element.Expression.Span, $"{Bridge}.Items({list})"));
                j++;
                continue;
            }
            if (current is LocalDeclarationStatementSyntax reload && reload.ToString().EndsWith($" = {list}._items;", StringComparison.Ordinal)) continue;
            if (current is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax m } } &&
                m.Expression.ToString().StartsWith("ptr", StringComparison.Ordinal)) continue;
            break;
        }
    }
}
