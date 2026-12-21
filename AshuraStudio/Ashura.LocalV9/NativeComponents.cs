using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ashura.LocalV9;

internal static class NativeComponents
{
    // Some exports materialize the first 32-bit lane as a pointer cast even
    // after the other lanes have become typed element reads. Require both
    // the 16-byte stride and an independent, same-index read of the same array.
    public static int Repair(string scripts)
    {
        int count=0;
        foreach(var library in new[]{"Assembly-CSharp","Obi"})
        {
            var dir=Path.Combine(scripts,library);
            if(!Directory.Exists(dir)) continue;
            foreach(var file in Directory.EnumerateFiles(dir,"*.cs",SearchOption.AllDirectories))
            {
                var text=File.ReadAllText(file);
                if(!text.Contains("NativeArray<global::Unity.Mathematics.") || !text.Contains(" << 4;")) continue;
                var tree=CSharpSyntaxTree.ParseText(text);
                var root=tree.GetRoot();
                if(root.ContainsDiagnostics) continue;
                var edits=new List<TextChange>();
                foreach(var block in root.DescendantNodes().OfType<BlockSyntax>())
                {
                    var lines=block.Statements;
                    for(int i=1;i<lines.Count-1;i++)
                    {
                        if(lines[i-1] is not LocalDeclarationStatementSyntax shift ||
                           shift.Declaration.Variables.Count!=1 ||
                           shift.Declaration.Variables[0].Initializer?.Value is not BinaryExpressionSyntax
                           {Left:IdentifierNameSyntax idx,Right:LiteralExpressionSyntax {Token.Value:4}} mul ||
                           !mul.IsKind(SyntaxKind.LeftShiftExpression)) continue;
                        var delta=shift.Declaration.Variables[0].Identifier.Text;
                        string name,raw;
                        bool inplace=false;
                        if(lines[i] is ExpressionStatementSyntax {Expression: AssignmentExpressionSyntax
                            {Left:IdentifierNameSyntax lhs,Right:IdentifierNameSyntax inc} add} &&
                            add.IsKind(SyntaxKind.AddAssignmentExpression) && inc.Identifier.Text==delta)
                        {
                            name=lhs.Identifier.Text; raw=name+".m_Buffer"; inplace=true;
                        }
                        else if(lines[i] is LocalDeclarationStatementSyntax pointer &&
                            pointer.Declaration.Type.ToString()=="int" && pointer.Declaration.Variables.Count==1 &&
                            pointer.Declaration.Variables[0].Initializer?.Value is BinaryExpressionSyntax
                            {Left:IdentifierNameSyntax source,Right:IdentifierNameSyntax rhs} sum &&
                            sum.IsKind(SyntaxKind.AddExpression) && rhs.Identifier.Text==delta)
                        {
                            name=source.Identifier.Text; raw=pointer.Declaration.Variables[0].Identifier.Text;
                        }
                        else continue;
                        if(lines.Skip(i+1).Any(l=>l.DescendantNodes().OfType<IdentifierNameSyntax>()
                            .Any(id=>id.Identifier.Text==delta))) continue;
                        var declarations=block.AncestorsAndSelf().OfType<BlockSyntax>()
                            .SelectMany(b=>b.Statements.OfType<LocalDeclarationStatementSyntax>())
                            .Where(d=>d.SpanStart<shift.SpanStart && d.Declaration.Variables.Any(v=>v.Identifier.Text==name)).ToArray();
                        if(declarations.Length!=1) continue;
                        string? lane=declarations[0].Declaration.Type.ToString() switch
                        {
                            "global::Unity.Collections.NativeArray<global::Unity.Mathematics.quaternion>"=>".value.x",
                            "global::Unity.Collections.NativeArray<global::Unity.Mathematics.float4>"=>".x",
                            _=>null
                        };
                        if(lane==null) continue;
                        string element=name+"["+idx.Identifier.Text+"]";
                        var reads=new List<CastExpressionSyntax>();
                        bool matched=false;
                        foreach(var line in lines.Skip(i+1))
                        {
                            if(line is not LocalDeclarationStatementSyntax || line.DescendantNodes().Any(n=>
                                n is AssignmentExpressionSyntax or InvocationExpressionSyntax or PostfixUnaryExpressionSyntax)) break;
                            if(line.DescendantNodes().OfType<ElementAccessExpressionSyntax>().Any(x=>x.ToString()==element)) matched=true;
                            foreach(var cast in line.DescendantNodes().OfType<CastExpressionSyntax>())
                            {
                                if(cast.Type.ToString()!="float") continue;
                                var op=cast.Expression.ToString();
                                if(op==raw || op=="((double)"+raw+")") reads.Add(cast);
                            }
                        }
                        if(!matched || reads.Count==0) continue;
                        var refs=lines.Skip(i+1).SelectMany(l=>l.DescendantNodes()).OfType<IdentifierNameSyntax>()
                            .Where(id=>id.Identifier.Text==(inplace?name:raw));
                        if(refs.Any(id=>!reads.Any(c=>c.Span.Contains(id.Span)) &&
                            !(inplace && id.Parent is ElementAccessExpressionSyntax el && el.Expression==id))) continue;
                        edits.Add(new(shift.Span,""));
                        edits.Add(new(lines[i].Span,""));
                        foreach(var read in reads) edits.Add(new(read.Span,element+lane));
                        count+=reads.Count;
                    }
                }
                if(edits.Count>0) File.WriteAllText(file,tree.GetText().WithChanges(edits).ToString());
            }
        }
        return count;
    }
}
