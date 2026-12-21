using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ashura.LocalV9;

// A class hierarchy probe has no managed address. Recognize only complete
// cast guards with a known object, target type, and success/failure edge.
internal static class RuntimeTypeGuards
{
    private const string NullPtr = @"\(global::System\.IntPtr\)0";
    private const string Temp = @"(?:object\w+=(?:\(long\)\(" + NullPtr + @"\)-1L|" + NullPtr + @");|int\w+=(?:0<<3|0\+\w+);)";
    private const string Head = @"^if\((?<id>@?\w+)!=null\)\{(?:global::System\.IntPtr\w+=typeof\((?<hint>global::[\w.]+)\)\.TypeHandle\.Value;)?" + Temp + "*";
    private const string Type = @"typeof\((?<type>global::[\w.]+)\)";
    private const string Assign = @"(?<assign>this\.\w+=\(\k<type>\)\k<id>;)";
    private const string Flow = @"goto(?<label>IL_[0-9A-Fa-f]+);";
    private const string Limit = @"\(uint\)\(" + NullPtr + @"\)";
    private static readonly Regex Success = new(Head + @"if\(\(uint\)0>=\(uint\)0\)\{" + Temp +
        @"+if\(null==" + Type + @"\)\{(?:" + Assign + @"if\(" + Limit + @">=\w+\)\{" + Temp +
        @"+if\(null==typeof\(\k<type>\)\)\{)?"+ Flow + @"(?(assign)\}\})\}\}thrownewglobal::System.InvalidCastException\(\);\}$",
        RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(200));
    private static readonly Regex Failure = new(Head + @"if\(\(uint\)0<\(uint\)0\)\{" + Flow + @"\}" + Temp +
        @"+if\(null!=" + Type + @"\)\{goto\k<label>;\}" + Assign + @"if\(" + Limit + @"<\w+\)\{goto\k<label>;\}" +
        Temp + @"+if\(null!=typeof\(\k<type>\)\)\{goto\k<label>;\}\}$", RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(200));

    public static int Repair(string scripts)
    {
        int count=0;
        foreach(var path in Directory.EnumerateFiles(scripts,"*.cs",SearchOption.AllDirectories))
        {
            var source=File.ReadAllText(path);
            if(!source.Contains("null == typeof(") && !source.Contains("null != typeof(")) continue;
            var root=CSharpSyntaxTree.ParseText(source).GetRoot();
            if(root.ContainsDiagnostics) continue;
            var edits=new List<TextChange>();
            foreach(var node in root.DescendantNodes().OfType<IfStatementSyntax>())
            {
                if(node.Statement is not BlockSyntax body || body.Span.Length>2400 ||
                    !node.Condition.IsKind(SyntaxKind.NotEqualsExpression) ||
                    !body.ToString().Contains("[AnalysisError] Unmanaged memory load:") || body.ContainsDirectives) continue;
                // Preserve the original outer null check and any else branch.
                var tokens=node.IfKeyword.Text+"("+
                    string.Concat(node.Condition.DescendantTokens().Select(t=>t.Text))+")"+
                    string.Concat(body.DescendantTokens().Select(t=>t.Text));
                var m=Success.Match(tokens);
                bool success=m.Success;
                if(!success) m=Failure.Match(tokens);
                if(!m.Success) continue;
                string id=m.Groups["id"].Value,type=m.Groups["type"].Value;
                if(m.Groups["hint"].Success && m.Groups["hint"].Value!=type) continue;
                if(!m.Groups["hint"].Success && !m.Groups["assign"].Success) continue;
                var jump="goto "+m.Groups["label"].Value+";";
                var fail=success?"throw new global::System.InvalidCastException();":jump;
                string assign=m.Groups["assign"].Value;
                // Cast via object so a statically unrelated source does not
                // invoke custom conversion operators in the hierarchy check.
                string replacement="{ if (!((object)"+id+" is "+type+")) "+fail+" "+assign+(success?" "+jump:"")+" }";
                if(SyntaxFactory.ParseStatement(replacement).ContainsDiagnostics) continue;
                edits.Add(new TextChange(body.Span,replacement));
            }
            if(edits.Count==0) continue;
            File.WriteAllText(path,SourceText.From(source).WithChanges(edits).ToString());
            count+=edits.Count;
        }
        return count;
    }
}
