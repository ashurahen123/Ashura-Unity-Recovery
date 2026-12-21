using System.Buffers.Binary;
using System.Security.Cryptography;
using Ashura.NativeRecovery;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ashura.ConverterWorker;

internal static class NativeBodyPatterns
{
    public static int Restore(Arm64Image image, NativeMemberIndex index, string assembly, SyntaxNode root, List<TextChange> edits)
    {
        if (!index.Accepts(assembly)) return 0;
        int count = 0;
        foreach (var owner in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            bool nested = owner.Ancestors().OfType<TypeDeclarationSyntax>().Any();
            if (owner.TypeParameterList != null || (nested && assembly != "Obi.dll")) continue;
            string type = nested ? owner.Identifier.ValueText : string.Join(".", owner.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
                .Reverse().Select(n => n.Name.ToString()).Append(owner.Identifier.ValueText));
            var fields = owner.Members.OfType<FieldDeclarationSyntax>().Where(f => !f.Modifiers.Any(SyntaxKind.StaticKeyword))
                .SelectMany(f => f.Declaration.Variables.Select(v => (v.Identifier.ValueText, Type:f.Declaration.Type.ToString())))
                .ToLookup(f => f.ValueText, f => f.Type);
            foreach (var method in owner.Members.OfType<BaseMethodDeclarationSyntax>())
            {
                if (method.Body == null || method.ContainsDirectives || method.Modifiers.Any(SyntaxKind.StaticKeyword) ||
                    method.ParameterList.Parameters.Any(p => p.Modifiers.Count != 0) ||
                    method is ConstructorDeclarationSyntax { Initializer: { } init } &&
                    !(owner is StructDeclarationSyntax && init.IsKind(SyntaxKind.ThisConstructorInitializer) &&
                      init.ArgumentList.Arguments.Count == 0)) continue;
                string? name = method switch
                {
                    MethodDeclarationSyntax { TypeParameterList: null } m => m.Identifier.ValueText,
                    ConstructorDeclarationSyntax => ".ctor",
                    _ => null
                };
                if (name == null || index.Find(assembly,type,name,method.ParameterList.Parameters.Count) is not { } entry ||
                    entry.ValueType != (owner is StructDeclarationSyntax)) continue;
                if (assembly == "Obi.dll" && name != "Execute") continue;
                if (assembly == "EasySave3.dll" && !name.StartsWith("Start") && !name.StartsWith("End") &&
                    name is not ("Reset" or "OnApplicationQuit")) continue;
                if (assembly == "EasyRoads3Dv3.dll" && name is not (".ctor" or "SetOffsets" or "Copy")) continue;
                try
                {
                    var address = image.MethodAddress(assembly,entry.Row);
                    byte[] code = image.ReadMethod(address);
                    var offsets = image.MemberOffsets(entry);
                    if (offsets == null) continue;
                    string F(int offset,string expected)
                    {
                        if (!offsets.TryGetValue(offset,out string? member) || !SyntaxFacts.IsValidIdentifier(member) ||
                            fields[member].Count() != 1 || fields[member].Single() != expected) throw new NotSupportedException();
                        return "this." + member;
                    }
                    string result = method is MethodDeclarationSyntax decl ? decl.ReturnType.ToString() : "";
                    var args = method.ParameterList.Parameters;
                    string P(int i,string expected) => i < args.Count && args[i].Type?.ToString() == expected
                        ? args[i].Identifier.Text : throw new NotSupportedException();
                    string? body = null;
                    if (entry.ValueType && args.Count == 1 && (result == "" || result == "void") &&
                        args[0].Type?.ToString() == "global::" + type &&
                        Convert.ToHexString(code) == "28FC60D349FC60D30120002902240129C0035FD6" &&
                        offsets.Keys.Order().SequenceEqual(new[] {0,4,8,12}))
                        body = "this = " + args[0].Identifier.Text + ";";
                    body ??= assembly == "Obi.dll" && entry.ValueType && args.Count == 1 && result == "void"
                        ? Job(image,code,address,F,P(0,"int"))
                        : Stores(code,F,P,result,args.Count,entry.ValueType);
                    if (body == null) continue;
                    var replacement = SyntaxFactory.ParseStatement("{ " + body + " }");
                    if (replacement.ContainsDiagnostics) continue;
                    string indent = string.Concat(method.Body.GetLeadingTrivia().Where(t => t.IsKind(SyntaxKind.WhitespaceTrivia)));
                    string formatted = replacement.NormalizeWhitespace(indentation:"    ",eol:"\n").ToFullString()
                        .Replace("\n","\n"+indent);
                    edits.Add(new(method.Body.Span,formatted));
                    foreach (var t in method.GetLeadingTrivia())
                        if (t.IsKind(SyntaxKind.SingleLineCommentTrivia) && t.ToString().StartsWith("// [AnalysisSummary]"))
                            edits.Add(new(t.Span,""));
                    count++;
                }
                catch (Exception e) when (e is NotSupportedException or InvalidDataException or OverflowException) { }
            }
        }
        return count;
    }

    // Full instruction stream, including branches and stores. Unknown builds fall through.
    private static string? Job(Arm64Image image,byte[] code,ulong pc,Func<int,string,string> f,string index)
    {
        const string vector = "global::Unity.Mathematics.float4";
        string ArrayAt(int offset,string type) => f(offset,"global::Unity.Collections.NativeArray<" + type + ">");
        string Load(bool list = false)
        {
            string source = list ? f(0,"global::Unity.Collections.NativeList<int>") : ArrayAt(0,"int");
            return $"int i = {source}[{index}];";
        }
        switch (Convert.ToHexStringLower(SHA256.HashData(code)))
        {
            case "6ff5c5cbd9b337e6df40f39519909cde14382ca108152138495b9f331aaf6cf1":
                string output = ArrayAt(32,vector);
                return $$"""
                    {{Load()}}
                    var v = {{output}}[i];
                    if (v.w > 0f) v.xyz = v.xyz / v.w;
                    else { v.xyz = {{ArrayAt(16,vector)}}[i].xyz; v.w = 0f; }
                    {{output}}[i] = v;
                    """;
            case "75ab77e8d6c9b13d3d0f5b7e3af15e6b2f5832c93478aa212033466d1e531a6d":
                // ADRP constants are relative to the instruction page. Check the literal data as well.
                if ((pc+24)/4096 != 0x5a5c || !image.VerifyFloatPair(0x1293de0,0x3f800000,0) ||
                    !image.VerifyFloatPair(0x1294810,0,0x3f800000)) return null;
                string axes = ArrayAt(32,vector);
                return $$"""
                    {{Load()}}
                    float r = {{ArrayAt(16,vector)}}[i].x;
                    int j = 3*i;
                    {{axes}}[j] = new {{vector}}(1f,0f,0f,r);
                    {{axes}}[j+1] = new {{vector}}(0f,1f,0f,r);
                    {{axes}}[j+2] = new {{vector}}(0f,0f,1f,r);
                    """;
            case "e7fcbcca460feb28223502460f51d8491727b6090af4f0d5bd1baf5600216440":
                string velocity = ArrayAt(104,vector);
                return $$"""
                    {{Load(true)}}
                    if (!({{ArrayAt(32,"float")}}[i] > 0f)) return;
                    var p = {{ArrayAt(16,vector)}}[i].xyz;
                    var omega = {{f(48,vector)}}.xyz;
                    var v = {{velocity}}[i];
                    var spin = global::Unity.Mathematics.math.cross(omega,p);
                    var centrifugal = global::Unity.Mathematics.math.cross(omega,spin);
                    var coriolis = global::Unity.Mathematics.math.cross(omega,v.xyz);
                    var euler = global::Unity.Mathematics.math.cross({{f(80,vector)}}.xyz,p);
                    var angular = (euler + centrifugal) + (coriolis + coriolis);
                    var a = {{f(64,vector)}} * {{f(96,"float")}};
                    a.xyz = a.xyz + angular * {{f(100,"float")}};
                    {{velocity}}[i] = v - a * {{f(120,"float")}};
                    """;
            default: return null;
        }
    }

    private static string? Stores(byte[] code,Func<int,string,string> f,Func<int,string,string> p,string result,int arity,bool valueType)
    {
        uint Word(int n) => BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(n*4));
        if (code.Length < 8 || Word(code.Length/4-1) != 0xd65f03c0) return null;
        // LDR W8,[X0,#n]; ADD/SUB W8,W8,#1; STR W8,[X0,#n]; [MOV W0,WZR]; RET.
        if (!valueType && ((code.Length == 16 && result == "void") ||
            (code.Length == 20 && result == "bool" && Word(3) == 0x2a1f03e0)) &&
            (Word(0) & 0xffc003ff) == 0xb9400008 && Word(2) == (Word(0) & ~0x00400000u) &&
            Word(1) is 0x11000508 or 0x51000508)
        {
            string counter = f((int)((Word(0)>>10)&4095)*4,"int");
            string op = Word(1) == 0x11000508 ? "+" : "-";
            return $"{counter} = unchecked({counter} {op} 1);" + (result == "bool" ? " return false;" : "");
        }
        if (!valueType && result == "void" && arity == 0 && code.Length <= 36)
        {
            var stores = new List<string>();
            bool one = false;
            for (int i=0; i<code.Length/4-1; i++)
            {
                uint op = Word(i);
                if (op == 0x52800028) { one = true; continue; }
                if ((op & 0xffc003ff) == 0x3900001f || (one && (op & 0xffc003ff) == 0x39000008))
                    stores.Add(f((int)(op >> 10 & 4095),"bool") + ((op & 31)==31 ? " = false;" : " = true;"));
                else return null;
            }
            return stores.Count == 0 ? null : string.Join(" ",stores);
        }
        if (valueType && result == "")
        {
            string Int(int offset) => f(offset,"int");
            switch (Convert.ToHexString(code))
            {
                case "01080029C0035FD6" when arity==2:
                    return $"{Int(0)} = {p(0,"int")}; {Int(4)} = {p(1,"int")};";
                case "2800805201080029080800B9C0035FD6" when arity==2:
                    return $"{Int(0)} = {p(0,"int")}; {Int(4)} = {p(1,"int")}; {Int(8)} = 1;";
                case "48000012010000B908100039C0035FD6" when arity==2:
                    return $"{Int(0)} = {p(0,"int")}; {f(4,"bool")} = {p(1,"bool")};";
                case "2000621E000000FD1FFC00A9C0035FD6" when arity==1:
                    return $"{f(0,"double")} = {p(0,"int")}; " + string.Join(" ", new[]{8,12,16,20}.Select(i => f(i,"float")+" = 0f;"));
                case "E0E7076F08008012010000B9004000FC080C00B9C0035FD6" when arity==1:
                    return $"{Int(0)} = {p(0,"int")}; {Int(4)} = -1; {Int(8)} = -1; {Int(12)} = -1;";
            }
        }
        return null;
    }
}
