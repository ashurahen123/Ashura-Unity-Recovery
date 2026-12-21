using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ashura.LocalV9;

internal static class NativeForwarding
{
    // A one-word load of a container parameter can be printed as its
    // private buffer. Only restore the container when the callee agrees.
    public static int Repair(string scripts)
    {
        int count=0;
        foreach(var path in Directory.EnumerateFiles(scripts,"*.cs",SearchOption.AllDirectories))
        {
            var source=File.ReadAllText(path);
            if(!source.Contains(".m_Buffer") || !source.Contains("global::Unity.Collections.Native")) continue;
            var root=CSharpSyntaxTree.ParseText(source).GetRoot();
            if(root.ContainsDiagnostics) continue;
            var edits=new List<TextChange>();
            foreach(var owner in root.DescendantNodes().OfType<StructDeclarationSyntax>())
            foreach(var method in owner.Members.OfType<MethodDeclarationSyntax>())
            {
                if(method.Body is not { } body || method.Modifiers.Any(SyntaxKind.StaticKeyword) ||
                    !body.ToString().Contains(".m_Buffer")) continue;
                var args=method.ParameterList.Parameters;
                var targets=owner.Members.OfType<MethodDeclarationSyntax>().Where(m=>
                    m.ExplicitInterfaceSpecifier==null && !m.Modifiers.Any(SyntaxKind.StaticKeyword)).ToArray();
                var locals=body.DescendantNodes().OfType<VariableDeclaratorSyntax>().ToArray();
                var calls=body.DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
                var ids=body.DescendantNodes().OfType<IdentifierNameSyntax>().ToArray();
                bool Self(ExpressionSyntax expr) => expr is ThisExpressionSyntax ||
                    expr is DefaultExpressionSyntax d && d.Type.ToString().EndsWith("."+owner.Identifier.Text,StringComparison.Ordinal) ||
                    expr is IdentifierNameSyntax id && locals.Any(v=>v.Identifier.Text==id.Identifier.Text &&
                        v.Initializer?.Value is DefaultExpressionSyntax init && init.Type.ToString().EndsWith("."+owner.Identifier.Text,StringComparison.Ordinal));
                // A compiler-generated explicit implementation with the same
                // signature and a single tail call forwards all parameters.
                if(method.ExplicitInterfaceSpecifier!=null && method.ReturnType.ToString()=="void" &&
                    calls is [var call] && call.Expression is MemberAccessExpressionSyntax access &&
                    access.Name.Identifier.Text==method.Identifier.Text && Self(access.Expression) &&
                    body.Statements.LastOrDefault() is ExpressionStatementSyntax {Expression:InvocationExpressionSyntax} &&
                    body.Statements.SkipLast(1).All(x=>x is LocalDeclarationStatementSyntax loc &&
                        loc.Declaration.Variables.All(v=>v.Initializer?.Value is DefaultExpressionSyntax or IdentifierNameSyntax or
                            MemberAccessExpressionSyntax {Name.Identifier.Text:"m_Buffer"})) &&
                    targets.Count(t=>t.Identifier.Text==method.Identifier.Text && t.ParameterList.IsEquivalentTo(method.ParameterList))==1 &&
                    args.Count==call.ArgumentList.Arguments.Count &&
                    args.All(p=>p.Modifiers.All(m=>m.IsKind(SyntaxKind.InKeyword))) &&
                    call.ArgumentList.Arguments.Select((a,i)=>a.Expression is IdentifierNameSyntax id &&
                        (id.Identifier.Text==args[i].Identifier.Text || locals.Any(v=>v.Identifier.Text==id.Identifier.Text))).All(ok=>ok))
                {
                    string list=string.Join(", ",args.Select(p=>(p.Modifiers.Count!=0?"in ":"")+p.Identifier.Text));
                    edits.Add(new TextChange(body.Span,"{ this."+method.Identifier.Text+"("+list+"); }"));
                    continue;
                }
                foreach(var local in locals)
                {
                    if(local.Parent is not VariableDeclarationSyntax {Type:PointerTypeSyntax,Variables.Count:1} decl ||
                        local.Initializer?.Value is not MemberAccessExpressionSyntax
                            {Expression:IdentifierNameSyntax input,Name.Identifier.Text:"m_Buffer"} buffer) continue;
                    var param=args.FirstOrDefault(p=>p.Identifier.Text==input.Identifier.Text);
                    if(param?.Type is not { } type || !type.ToString().StartsWith("global::Unity.Collections.Native",StringComparison.Ordinal)) continue;
                    var uses=ids.Where(x=>x.Identifier.Text==local.Identifier.Text).ToArray();
                    bool Matches(IdentifierNameSyntax use)
                    {
                        if(use.Parent is not ArgumentSyntax a || a.NameColon!=null || a.Parent is not ArgumentListSyntax list ||
                            list.Parent is not InvocationExpressionSyntax {Expression:MemberAccessExpressionSyntax target} ||
                            !Self(target.Expression)) return false;
                        int i=list.Arguments.IndexOf(a);
                        var candidates=targets.Where(t=>t.Identifier.Text==target.Name.Identifier.Text &&
                            t.ParameterList.Parameters.Count==list.Arguments.Count).ToArray();
                        return candidates is [var m] && m.ParameterList.Parameters[i].Type?.ToString()==type.ToString();
                    }
                    if(uses.Length==0 || !uses.All(Matches)) continue;
                    edits.Add(new TextChange(decl.Type.Span,type.ToString()));
                    edits.Add(new TextChange(buffer.Span,input.Identifier.Text));
                }
            }
            if(edits.Count==0) continue;
            var output=SourceText.From(source).WithChanges(edits).ToString();
            if(CSharpSyntaxTree.ParseText(output).GetRoot().ContainsDiagnostics) continue;
            File.WriteAllText(path,output);
            count+=edits.Count;
        }
        return count;
    }
}
