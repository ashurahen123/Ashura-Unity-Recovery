using Cpp2IL.Core.Analysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ashura.LocalV9;

internal static class JobReceivers
{
    public static int Repair(string scripts,JobReceiverEvidence evidence)
    {
        string dir=Path.Combine(scripts,"Assembly-CSharp");
        if(!Directory.Exists(dir)) return 0;
        int total=0;
        foreach(string file in Directory.EnumerateFiles(dir,"*Job.cs",SearchOption.AllDirectories))
        {
            var tree=CSharpSyntaxTree.ParseText(File.ReadAllText(file));
            var root=tree.GetRoot();
            if(root.ContainsDiagnostics) continue;
            var edits=new List<TextChange>();
            foreach(var owner in root.DescendantNodes().OfType<StructDeclarationSyntax>())
            {
                if(owner.TypeParameterList!=null || owner.Ancestors().OfType<TypeDeclarationSyntax>().Any()) continue;
                string type=string.Join(".",owner.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
                    .Reverse().Select(x=>x.Name.ToString()).Append(owner.Identifier.ValueText));
                var methods=owner.Members.OfType<MethodDeclarationSyntax>().ToLookup(m=>(m.Identifier.ValueText,m.ParameterList.Parameters.Count));
                foreach(var group in methods)
                {
                    if(group.Count()!=1) continue;
                    var method=group.Single();
                    if(method.Body==null || method.Modifiers.Any(SyntaxKind.StaticKeyword)) continue;
                    bool verified=false;
                    foreach(var call in method.Body.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        if(call.Expression is not MemberAccessExpressionSyntax { Expression: DefaultExpressionSyntax receiver } access ||
                            receiver.Type.ToString()!="global::"+type ||
                            call.Ancestors().Any(x=>x is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)) continue;
                        string target=access.Name.Identifier.ValueText;
                        int count=call.ArgumentList.Arguments.Count;
                        if(methods[(target,count)].Count()!=1 ||
                            !evidence.Confirmed(type,group.Key.ValueText,group.Key.Count,target,count)) continue;
                        edits.Add(new(receiver.Span,"this"));
                        verified=true;
                    }
                    if(verified) RecoverSelector(method,edits);
                }
            }
            if(edits.Count==0) continue;
            File.WriteAllText(file,tree.GetText().WithChanges(edits).ToString());
            total+=edits.Count(e=>e.NewText=="this");
        }
        return total;
    }

    // A promoted enum load can be replicated across comparisons and the range guard
    // of a jump table. Only tie them back together for one identical SSA address.
    private static void RecoverSelector(MethodDeclarationSyntax method,List<TextChange> edits)
    {
        if(method.Body==null || method.ParameterList.Parameters.Count!=1 ||
            method.ParameterList.Parameters[0].Type?.ToString()!="int") return;
        var index=method.ParameterList.Parameters[0].Identifier.Text;
        if(method.Body.DescendantNodes().Any(x=>x is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax ||
            x is AssignmentExpressionSyntax assign && assign.Left.ToString()==index ||
            x is PostfixUnaryExpressionSyntax post && post.Operand.ToString()==index ||
            x is PrefixUnaryExpressionSyntax pre && pre.Operand.ToString()==index ||
            x is ArgumentSyntax arg && arg.RefKindKeyword.RawKind!=0 && arg.Expression.ToString()==index)) return;
        var comments=method.Body.DescendantTrivia().Where(t=>t.IsKind(SyntaxKind.SingleLineCommentTrivia) &&
            t.ToString().StartsWith("// [AnalysisError]",StringComparison.Ordinal)).ToArray();
        if(comments.Length<3 || comments.Select(t=>t.ToString()).Distinct().Count()!=1) return;
        var address=System.Text.RegularExpressions.Regex.Match(comments[0].ToString(),
            @"^// \[AnalysisError\] Unmanaged memory load: \[v\d+ @ X\d+_v\d+ \(Unity.Collections.NativeArray" + (char)96 +
            @"1<([\w.]+)>\)\+(\w+) @ X1 \(System.Int32\)\*4\]$");
        if(!address.Success || address.Groups[2].Value!=index) return;
        var statements=comments.Select(c=>c.Token.Parent?.AncestorsAndSelf().OfType<StatementSyntax>().FirstOrDefault()).ToArray();
        if(statements[0] is not LocalDeclarationStatementSyntax first || first.Parent!=method.Body ||
            first.Declaration.Type.ToString()!="int" || first.Declaration.Variables.Count!=1 ||
            first.Declaration.Variables[0].Initializer?.Value.ToString()!="0") return;
        int pos=method.Body.Statements.IndexOf(first);
        if(pos<1 || method.Body.Statements[pos-1] is not LocalDeclarationStatementSyntax source ||
            source.Declaration.Type.ToString()!="global::Unity.Collections.NativeArray<global::"+address.Groups[1].Value+">" ||
            source.Declaration.Variables.Count!=1 ||
            source.Declaration.Variables[0].Initializer?.Value is not MemberAccessExpressionSyntax { Expression:ThisExpressionSyntax }) return;
        var key=first.Declaration.Variables[0].Identifier.Text;
        var buffer=source.Declaration.Variables[0].Identifier.Text;
        var changes=new List<TextChange>();
        bool range=false;
        for(int i=0;i<statements.Length;i++)
        {
            var stmt=statements[i];
            if(stmt==null || stmt.GetFirstToken()!=comments[i].Token) return;
            if(stmt is LocalDeclarationStatementSyntax local && local.Declaration.Type.ToString()=="object" &&
                local.Declaration.Variables.Count==1 &&
                local.Declaration.Variables[0].Initializer?.Value is BinaryExpressionSyntax minus &&
                minus.IsKind(SyntaxKind.SubtractExpression) && minus.Left.ToString()=="(long)((global::System.IntPtr)0)" &&
                minus.Right is LiteralExpressionSyntax { Token.Value:long delta } && delta>0 && delta<=int.MaxValue)
            {
                if(range || local.Parent!=method.Body) return;
                string name=local.Declaration.Variables[0].Identifier.Text;
                var n=method.Body.Statements.IndexOf(local)+1;
                if(n>=method.Body.Statements.Count || method.Body.Statements[n] is not IfStatementSyntax guard ||
                    !guard.Condition.ToString().StartsWith(name+" <= (uint)",StringComparison.Ordinal)) return;
                changes.Add(new(local.Span,$"uint {name} = unchecked((uint)({key} - {delta}));"));
                range=true;
            }
            else
            {
                ExpressionSyntax? expr=stmt switch
                {
                    LocalDeclarationStatementSyntax decl when decl.Declaration.Variables.Count==1 =>
                        decl.Declaration.Variables[0].Initializer?.Value,
                    IfStatementSyntax cond => cond.Condition,
                    _=>null
                };
                if(expr==null || expr.GetFirstToken().Text!="0" ||
                    i>0 && expr is not BinaryExpressionSyntax) return;
                if(i>0 && expr.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>()
                    .Count(x=>x.Token.Text=="0")!=1) return;
                changes.Add(new(expr.GetFirstToken().Span,i==0?$"(int){buffer}[{index}]":key));
            }
            changes.Add(new(comments[i].Span,""));
        }
        if(!range) return;
        foreach(var t in method.GetLeadingTrivia())
            if(t.IsKind(SyntaxKind.SingleLineCommentTrivia) && t.ToString().StartsWith(
                $"// [AnalysisSummary] {comments.Length} unresolved marker(s): Unmanaged memory load (x{comments.Length})",StringComparison.Ordinal))
                changes.Add(new(t.Span,""));
        edits.AddRange(changes);
    }
}
