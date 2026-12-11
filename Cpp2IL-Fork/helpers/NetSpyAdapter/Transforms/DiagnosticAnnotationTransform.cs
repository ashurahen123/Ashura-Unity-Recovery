using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using ICSharpCode.NRefactory.CSharp;

namespace NetSpyAdapter.Transforms
{
    /// <summary>
    /// Converts Cpp2IL diagnostic marker calls (`Console.WriteLine("Unmanaged memory load: ...")` /
    /// `Cpp2ILHelpers.NoteDecompilerIssue(...)`) into UREngine-style structured C# comments:
    ///   // [AnalysisError] Unmanaged memory load: ...
    ///   // [AnalysisWarning] Warning: ...
    /// and attaches a concise per-method summary header comment:
    ///   // [AnalysisSummary] 2 unresolved marker(s): Unmanaged memory load (x1), Method not found (x1)
    ///
    /// Importantly, the exact marker substring is preserved verbatim so CompileCheck's marker-free
    /// accounting remains 100% honest, while eliminating spurious CS0117 errors on stripped Unity
    /// mscorlib builds where System.Console.WriteLine(string) does not exist.
    /// Genuine game calls to Console.WriteLine are never touched.
    /// </summary>
    internal sealed class DiagnosticAnnotationTransform : DepthFirstAstVisitor
    {
        private static readonly (string Prefix, string Category, bool IsWarning)[] DiagnosticPrefixes =
        {
            ("Unmanaged memory load", "Unmanaged memory load", false),
            ("Method not found @", "Method not found", false),
            ("Indirect call:", "Indirect call", false),
            ("Indirect jump:", "Indirect jump", false),
            ("Invalid instruction:", "Invalid instruction", false),
            ("Unknown instruction:", "Unknown instruction", false),
            ("Not implemented instruction:", "Not implemented", false),
            ("Unknown call target operand:", "Unknown call target", false),
            ("Store into unknown operand:", "Store unknown operand", false),
            ("Stack shift:", "Stack shift", false),
            ("Non static method called without", "Missing receiver", false),
            ("Phi opcodes should not exist", "Phi error", false),
            ("Warning: ", "Analysis warning", true),
        };

        public override void VisitMethodDeclaration(MethodDeclaration methodDeclaration)
        {
            AnnotateMemberBody(methodDeclaration, methodDeclaration.Body);
            base.VisitMethodDeclaration(methodDeclaration);
        }

        public override void VisitConstructorDeclaration(ConstructorDeclaration constructorDeclaration)
        {
            AnnotateMemberBody(constructorDeclaration, constructorDeclaration.Body);
            base.VisitConstructorDeclaration(constructorDeclaration);
        }

        public override void VisitAccessor(Accessor accessor)
        {
            AnnotateMemberBody(accessor, accessor.Body);
            base.VisitAccessor(accessor);
        }

        private static void AnnotateMemberBody(AstNode memberDecl, BlockStatement body)
        {
            if (body == null || body.IsNull)
                return;

            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            int total = 0;

            foreach (var stmt in body.Descendants.OfType<ExpressionStatement>().ToList())
            {
                if (!TryMatchDiagnosticMarkerCall(stmt, out string message, out string category, out bool isWarning))
                    continue;

                total++;
                counts[category] = counts.TryGetValue(category, out int c) ? c + 1 : 1;

                string sanitizedMessage = message.Replace('\r', ' ').Replace('\n', ' ');
                string tag = isWarning ? "[AnalysisWarning]" : "[AnalysisError]";
                var comment = new Comment($" {tag} {sanitizedMessage}", CommentType.SingleLine);

                if (stmt.Parent is BlockStatement || stmt.Parent is SwitchSection)
                {
                    stmt.Parent.InsertChildBefore(stmt, comment, Roles.Comment);
                    stmt.Remove();
                }
                else if (stmt.Parent != null)
                {
                    // Single-statement branch (e.g. `if (cond) Console.WriteLine(...);`):
                    // replace with a block containing the comment so syntax stays 100% valid.
                    var emptyBlock = new BlockStatement();
                    emptyBlock.AddChild(comment, Roles.Comment);
                    stmt.ReplaceWith(emptyBlock);
                }
            }

            if (total > 0 && memberDecl != null)
            {
                string summaryParts = string.Join(", ",
                    counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key)
                        .Select(kv => $"{kv.Key} (x{kv.Value})"));
                var summaryComment = new Comment($" [AnalysisSummary] {total} unresolved marker(s): {summaryParts}", CommentType.SingleLine);
                memberDecl.InsertChildAfter(null, summaryComment, Roles.Comment);
            }
        }

        private static bool TryMatchDiagnosticMarkerCall(
            ExpressionStatement stmt,
            out string message,
            out string category,
            out bool isWarning)
        {
            message = null;
            category = null;
            isWarning = false;

            if (!(stmt.Expression is InvocationExpression inv) || inv.Arguments.Count != 1)
                return false;

            if (!(inv.Target is MemberReferenceExpression mre))
                return false;

            if (!(inv.Arguments.FirstOrNullObject() is PrimitiveExpression argPrim) || !(argPrim.Value is string msg))
                return false;

            bool isTargetDiagnosticSink = false;
            var methodRef = inv.Annotation<IMethod>() ?? mre.Annotation<IMethod>();
            if (methodRef != null)
            {
                string declType = methodRef.DeclaringType?.FullName ?? string.Empty;
                if ((declType == "System.Console" && methodRef.Name == "WriteLine")
                    || (declType.EndsWith("Cpp2ILHelpers", StringComparison.Ordinal) && methodRef.Name == "NoteDecompilerIssue"))
                {
                    isTargetDiagnosticSink = true;
                }
            }
            else if (mre.MemberName == "WriteLine" || mre.MemberName == "NoteDecompilerIssue")
            {
                string targetText = mre.Target.ToString();
                if (targetText.EndsWith("Console", StringComparison.Ordinal)
                    || targetText.EndsWith("Cpp2ILHelpers", StringComparison.Ordinal))
                {
                    isTargetDiagnosticSink = true;
                }
            }

            if (!isTargetDiagnosticSink)
                return false;

            for (int i = 0; i < DiagnosticPrefixes.Length; i++)
            {
                if (msg.StartsWith(DiagnosticPrefixes[i].Prefix, StringComparison.Ordinal))
                {
                    message = msg;
                    category = DiagnosticPrefixes[i].Category;
                    isWarning = DiagnosticPrefixes[i].IsWarning;
                    return true;
                }
            }

            return false;
        }
    }
}
