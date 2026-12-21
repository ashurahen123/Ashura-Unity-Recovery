using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Text.RegularExpressions;

namespace Ashura.LocalV9;

internal static class LibraryBodies
{
    public static int Repair(string scripts)
    {
        int total = 0;
        foreach (var lib in new[]{"EasySave3","EasyRoads3Dv3"})
        {
            string dir = Path.Combine(scripts,lib);
            if (!Directory.Exists(dir)) continue;
            foreach (var path in Directory.EnumerateFiles(dir,lib=="EasySave3"?"ES3Type_*.cs":"BinaryWriterEx.cs",SearchOption.AllDirectories))
            {
                if (lib=="EasySave3" && !path.EndsWith("Module.cs",StringComparison.Ordinal) &&
                    Path.GetFileName(path)!="ES3Type_ParticleSystem.cs") continue;
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path));
                var root = tree.GetRoot();
                if (root.ContainsDiagnostics) continue;
                var edits = new List<TextChange>();
                foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    if (method.Body == null || method.ContainsDirectives || method.Parent is not ClassDeclarationSyntax owner) continue;
                    string? body = lib!="EasySave3" ? Bytes(method) : owner.Identifier.Text=="ES3Type_ParticleSystem"
                        ? Dispatch(method,Path.GetDirectoryName(path)!) : Module(owner,method);
                    if (body == null) continue;
                    var block = SyntaxFactory.ParseStatement(body);
                    if (block.ContainsDiagnostics) continue;
                    edits.Add(new(method.Body.Span,block.NormalizeWhitespace().ToFullString().Replace("\r\n","\r\n\t\t")));
                }
                if (edits.Count == 0) continue;
                File.WriteAllText(path,tree.GetText().WithChanges(edits).ToString());
                total += edits.Count;
            }
        }
        return total;
    }

    // Require the complete lost-store pattern, including all four byte reads and offsets.
    static string? Bytes(MethodDeclarationSyntax method)
    {
        if (method.Identifier.Text!="Write" || method.ParameterList.Parameters.Count!=1 ||
            method.ParameterList.Parameters[0].Type?.ToString() is not ("float[]" or "int[]") ||
            method.ParameterList.Parameters[0].Identifier.Text!="array") return null;
        const string shape = """
            {
            int num=array.Length<<2; byte[] array2=new byte[num]; byte[] array3=array2;
            if(array.Length>=1){int num2=0;int num3=0;do{
            byte[] bytes=global::System.BitConverter.GetBytes(array[num2]);
            array3[num3]=bytes[0];int num4=num3+1;int num5=array2+num4;byte b=bytes[1];
            int num6=num3+2;int num7=array2+num6;byte b2=bytes[2];
            int num8=num3+3;int num9=array2+num8;num2++;num3+=4;byte b3=bytes[3];
            }while(num2<array.Length);}base.Write(array2);
            }
            """;
        if (!SyntaxFactory.AreEquivalent(method.Body,SyntaxFactory.ParseStatement(shape))) return null;
        return "{ byte[] data = new byte[array.Length << 2]; global::System.Buffer.BlockCopy(array,0,data,0,data.Length); base.Write(data); }";
    }

    // Recover the values merged into a single incorrect register at a shared call site.
    static string? Dispatch(MethodDeclarationSyntax m,string dir)
    {
        string body=m.Body!.ToString();
        const string decl="global::ES3Reader es3Reader = default(global::ES3Reader);";
        const string call="reader.ReadComponent(es3Reader, global::ES3Types.ES3Type_SubEmittersModule.Instance);";
        if (!body.Contains(decl) || !body.Contains(call) || !body.Contains("reader.Properties")) return null;
        var branches=Regex.Matches(body,@"global::UnityEngine\.ParticleSystem\.(\w+Module) (\w+) = \(\(global::UnityEngine\.ParticleSystem\)obj\)\.(\w+);\s*object obj3 = default\(object\);\s*es3Reader = \(global::UnityEngine\.ParticleSystem\.ForceOverLifetimeModule\)obj3;\s*goto IL_1D2F;");
        if (branches.Count<2 || branches.Count!=Regex.Matches(body,@"goto IL_1D2F;").Count ||
            Regex.Matches(body,@"\bes3Reader\b").Count!=branches.Count+2) return null;
        foreach (Match b in branches)
        {
            string type=b.Groups[1].Value, key=b.Groups[3].Value;
            string path=Path.Combine(dir,"ES3Type_"+type+".cs");
            int label=body.LastIndexOf("== \"",b.Index,StringComparison.Ordinal);
            if (label<0 || !body.AsSpan(label).StartsWith("== \""+key+"\"") || !File.Exists(path) ||
                !File.ReadAllText(path).Contains("typeof(global::UnityEngine.ParticleSystem."+type+")")) return null;
        }
        foreach (Match b in branches.Cast<Match>().Reverse())
        {
            string type=b.Groups[1].Value;
            string replacement=b.Value[..(b.Value.IndexOf(';')+1)]+" reader.ReadInto<global::UnityEngine.ParticleSystem."+
                type+">("+b.Groups[2].Value+", global::ES3Types.ES3Type_"+type+".Instance); continue;";
            body=body.Remove(b.Index,b.Length).Insert(b.Index,replacement);
        }
        return body.Replace(decl,"").Replace("IL_1D2F:","").Replace(call,"");
    }

    // Correlate the serialized keys with both accessor types and the decoder in each branch.
    static string? Module(ClassDeclarationSyntax owner,MethodDeclarationSyntax m)
    {
        if (m.Identifier.Text!="ReadInto" || m.ParameterList.Parameters.Count!=2 ||
            m.ParameterList.Parameters[0].Identifier.Text!="reader" || m.ParameterList.Parameters[1].Identifier.Text!="obj") return null;
        var writers=owner.Members.OfType<MethodDeclarationSyntax>().Where(x=>x.Identifier.Text=="Write").ToArray();
        if (writers.Length!=1 || writers[0].Body==null) return null;
        string write=writers[0].Body!.ToString(), read=m.Body!.ToString();
        var cast=Regex.Match(write,@"(global::UnityEngine\.ParticleSystem\.\w+Module) (\w+) = \(\1\)obj;");
        if (!cast.Success || !read.Contains("reader.Skip();") || !read.Contains("reader.ReadPropertyName()") ||
            !read.Contains("global::System.IntPtr") || read.Contains("switch (")) return null;
        string type=cast.Groups[1].Value, variable=cast.Groups[2].Value;
        var keys=owner.AttributeLists.SelectMany(a=>a.Attributes)
            .Where(a=>a.Name.ToString()=="global::ES3Types.ES3Properties")
            .SelectMany(a=>a.DescendantNodes().OfType<LiteralExpressionSyntax>()).Select(l=>l.Token.ValueText).ToHashSet();
        bool alias = type.EndsWith(".MainModule",StringComparison.Ordinal) && keys.Contains("randomizeRotationDirection") &&
            read.Contains("text3 = \"flipRotation\";") && read.Contains("text3 = \"randomizeRotationDirection\";") &&
            read.Contains("text2 == text3") && read.Contains("mainModule.flipRotation = ");
        if(alias)
        {
            keys.Remove("randomizeRotationDirection");
            keys.Add("flipRotation");
            read=read.Replace("text2 == text3","text2 == \"flipRotation\"");
        }
        var labels=Regex.Matches(read,"== \"(\\w+)\"").ToArray();
        if (keys.Count==0 || labels.Length!=keys.Count || Regex.Matches(read,@"reader\.Read<").Count!=keys.Count ||
            Regex.Matches(write,@"writer\.WriteProperty(?:ByRef)?\(").Count!=keys.Count) return null;
        var cases=new List<string>();
        for(int i=0;i<labels.Length;i++)
        {
            string key=labels[i].Groups[1].Value;
            if(!keys.Remove(key) || !SyntaxFacts.IsValidIdentifier(key)) return null;
            string branch=read[labels[i].Index..(i+1<labels.Length?labels[i+1].Index:read.Length)];
            var decoder=Regex.Match(branch,@"reader\.Read<([\w.:]+)>\(((?:global::ES3Types\.\w+\.Instance)?)\);");
            if(!decoder.Success || !branch.Contains("."+key+" = ") ||
               !write.Contains(decoder.Groups[1].Value+" "+key+" = "+variable+"."+key+";")) return null;
            string serializer=decoder.Groups[2].Value;
            if(!write.Contains("writer.WritePropertyByRef(\""+key+"\", "+key+");") && !Regex.IsMatch(write,"writer\\.WriteProperty\\(\""+key+"\", \\w+"+
                (serializer==""?"":", "+Regex.Escape(serializer))+"\\);")) return null;
            if(alias && key=="flipRotation") cases.Add("case \"randomizeRotationDirection\":");
            cases.Add("case \""+key+"\": module."+key+" = "+decoder.Value+" break;");
        }
        return "{ var module=("+type+")obj; string key; while((key=reader.ReadPropertyName())!=null){switch(key){"+
            string.Join(" ",cases)+" default: reader.Skip(); break;}}}";
    }
}
