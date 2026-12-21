#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace NetSpyAdapter;

// Re-bind the final lowered C# after the class libraries have been restored.
// Only commit a batch if the second binding removes errors without adding any.
public static class RecoveredTypes
{
    private static string? EditorFor(string scripts)
    {
        var configured=Environment.GetEnvironmentVariable("UNITY_EDITOR_PATH");
        if(File.Exists(configured)) return configured;
        string versionFile=Path.Combine(scripts,"..","..","ProjectSettings","ProjectVersion.txt");
        var hub=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"UnityHub","editors-v2.json");
        if(!File.Exists(versionFile) || !File.Exists(hub)) return null;
        try
        {
            const string key="m_EditorVersion:";
            var line=File.ReadLines(versionFile).FirstOrDefault(s=>s.StartsWith(key,StringComparison.Ordinal));
            if(line==null) return null;
            var version=line.Substring(key.Length).Trim();
            using var data=System.Text.Json.JsonDocument.Parse(File.ReadAllText(hub));
            if(!data.RootElement.TryGetProperty("data",out var entries)) return null;
            foreach(var item in entries.EnumerateArray())
            {
                if(!item.TryGetProperty("version",out var v) || v.GetString()!=version ||
                    !item.TryGetProperty("location",out var locations)) continue;
                foreach(var location in locations.EnumerateArray())
                {
                    var path=location.GetString();
                    if(path!=null && Path.IsPathFullyQualified(path) && File.Exists(path)) return path;
                }
            }
        }
        catch(Exception e) when(e is IOException or InvalidOperationException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // Without the matching editor, leave engine-dependent types unresolved.
        }
        return null;
    }

    private static IEnumerable<MetadataReference> References(string scripts)
    {
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var asm in new[]{typeof(object).Assembly,typeof(List<>).Assembly,typeof(Enumerable).Assembly})
            if(File.Exists(asm.Location)) paths.Add(asm.Location);
        var runtime=Path.GetDirectoryName(typeof(object).Assembly.Location);
        if(runtime!=null)
            foreach(string file in new[]{"System.Runtime.dll","System.Collections.dll","netstandard.dll"})
                if(File.Exists(Path.Combine(runtime,file))) paths.Add(Path.Combine(runtime,file));
        string? editor=EditorFor(scripts);
        if(File.Exists(editor))
        {
            var modules=Path.Combine(Path.GetDirectoryName(editor)!,"Data","Managed","UnityEngine");
            if(Directory.Exists(modules))
                foreach(var file in Directory.EnumerateFiles(modules,"UnityEngine*.dll")) paths.Add(file);
        }
        foreach(string file in paths) yield return MetadataReference.CreateFromFile(file);
    }

    public static int Repair(string scripts)
    {
        if(!Directory.Exists(scripts)) return 0;
        int changed=0;
        var refs=References(scripts).ToArray();
        if(refs.Length==0) return 0;
        foreach(string folder in Directory.EnumerateDirectories(scripts))
        {
            if((Path.GetFileName(folder)!="Assembly-CSharp" && !File.Exists(Path.Combine(folder,Path.GetFileName(folder)+".asmdef"))) ||
                Directory.Exists(Path.Combine(folder,"PackageRuntime")) || Directory.Exists(Path.Combine(folder,"Runtime"))) continue;
            var files=Directory.GetFiles(folder,"*.cs",SearchOption.AllDirectories);
            var trees=new List<SyntaxTree>();
            var selected=new List<SyntaxTree>();
            foreach(string path in files)
            {
                string code=File.ReadAllText(path);
                var tree=CSharpSyntaxTree.ParseText(code,path:path);
                trees.Add(tree);
                if(code.Contains("[Analysis") || code.Contains(" >> 32") || code.Contains("default(object)") ||
                    code.Contains("(global::System.IntPtr)0")) selected.Add(tree);
            }
            if(selected.Count==0) continue;
            var comp=CSharpCompilation.Create("RecoveredBindings",trees,refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,allowUnsafe:true,concurrentBuild:false));
            foreach(var tree in selected)
            {
                var model=comp.GetSemanticModel(tree);
                var errors=model.GetDiagnostics().Where(d=>d.Severity==DiagnosticSeverity.Error).ToArray();
                if(errors.Length==0) continue;
                var edits=new Dictionary<TextSpan,string>();
                var root=tree.GetRoot();
                foreach(var diag in errors)
                {
                    var node=root.FindNode(diag.Location.SourceSpan,getInnermostNodeForTie:true);
                    Infer(model,diag.Id,node,edits);
                }
                if(edits.Count==0) continue;
                var changes=edits.OrderBy(e=>e.Key.Start).Select(e=>new TextChange(e.Key,e.Value)).ToArray();
                if(changes.Zip(changes.Skip(1)).Any(pair=>pair.First.Span.End>pair.Second.Span.Start)) continue;
                // A conflict in one method should not prevent independent
                // inferences elsewhere. Only method-local edits are allowed.
                static Dictionary<int,List<Diagnostic>> Group(SyntaxNode root,Diagnostic[] list,out Dictionary<MethodDeclarationSyntax,int> ids)
                {
                    var index=root.DescendantNodes().OfType<MethodDeclarationSyntax>().Select((m,i)=>(m,i)).ToDictionary(p=>p.m,p=>p.i);
                    ids=index;
                    return list.GroupBy(d=>root.FindToken(d.Location.SourceSpan.Start).Parent?.FirstAncestorOrSelf<MethodDeclarationSyntax>()
                        is {} m ? index[m] : -1).ToDictionary(g=>g.Key,g=>g.ToList());
                }
                var before=Group(root,errors,out var methods);
                for(int attempt=0;attempt<2 && changes.Length>0;attempt++)
                {
                    var text=tree.GetText().WithChanges(changes);
                    var next=tree.WithChangedText(text);
                    var retry=comp.ReplaceSyntaxTree(tree,next).GetSemanticModel(next);
                    var remaining=retry.GetDiagnostics().Where(d=>d.Severity==DiagnosticSeverity.Error).ToArray();
                    var after=Group(next.GetRoot(),remaining,out var nextMethods);
                    if(nextMethods.Count!=methods.Count || after.Keys.Any(k=>!before.ContainsKey(k))) break;
                    var proven=new HashSet<int>();
                    foreach(var (key,prior) in before)
                    {
                        var now=after.GetValueOrDefault(key);
                        if(now==null){proven.Add(key);continue;}
                        if(now.Count>=prior.Count) continue;
                        var old=prior.GroupBy(d=>(d.Id,d.GetMessage())).ToDictionary(g=>g.Key,g=>g.Count());
                        if(now.GroupBy(d=>(d.Id,d.GetMessage())).All(g=>g.Count()<=old.GetValueOrDefault(g.Key))) proven.Add(key);
                    }
                    var good=changes.Where(c=>root.FindToken(c.Span.Start).Parent?.FirstAncestorOrSelf<MethodDeclarationSyntax>()
                        is {} m && proven.Contains(methods[m])).ToArray();
                    if(good.Length!=changes.Length){changes=good;continue;}
                    File.WriteAllText(tree.FilePath,text.ToString());
                    changed+=changes.Length;
                    break;
                }
            }
        }
        return changed;
    }

    private static bool Same(ISymbol? a,ISymbol? b) => a!=null && SymbolEqualityComparer.Default.Equals(a,b);
    private static bool Word(ITypeSymbol? t) => t?.SpecialType is SpecialType.System_Int32 or SpecialType.System_UInt32;
    private static bool Integer(ITypeSymbol? t) => Word(t) || t?.SpecialType is SpecialType.System_Int64 or SpecialType.System_UInt64 or
        SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16;

    private static void Infer(SemanticModel model,string code,SyntaxNode node,Dictionary<TextSpan,string> edits)
    {
        ITypeSymbol? Type(ExpressionSyntax e) => model.GetTypeInfo(e).Type;
        ISymbol? Symbol(ExpressionSyntax e) => model.GetSymbolInfo(e).Symbol;
        if(node.FirstAncestorOrSelf<MethodDeclarationSyntax>() is not {Body:{} body} method || method.ContainsDirectives) return;
        // A native reference comparison against the zero register must use
        // identity. C#'s == may dispatch a user-defined Unity operator.
        if(code is "CS0030" or "CS0019" && node.FirstAncestorOrSelf<BinaryExpressionSyntax>() is {} cmp &&
            (cmp.IsKind(SyntaxKind.EqualsExpression)||cmp.IsKind(SyntaxKind.NotEqualsExpression)))
        {
            bool Zero(ExpressionSyntax e) => e is CastExpressionSyntax {Expression: LiteralExpressionSyntax {Token.Value:0}}
                && Type(e)?.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr;
            var other=Zero(cmp.Right)?cmp.Left:Zero(cmp.Left)?cmp.Right:null;
            if(other is CastExpressionSyntax cast && Type(cast)?.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr)
                other=cast.Expression;
            if(other is IdentifierNameSyntax or MemberAccessExpressionSyntax && Type(other) is {IsReferenceType:true,TypeKind:not TypeKind.Error})
                edits[cmp.Span]="((object)"+other+" "+cmp.OperatorToken.Text+" null)";
        }

        // A split List.Add is recognizable from the slow path and the
        // matching fast-path backing store. The value at offset 24 is a
        // live size, not the address or the size at initial allocation.
        if(code=="CS0019" && node.FirstAncestorOrSelf<BinaryExpressionSyntax>() is
            {Left:IdentifierNameSyntax boxed,Right:CastExpressionSyntax
                {Expression:MemberAccessExpressionSyntax {Name.Identifier.Text:"Length",Expression:IdentifierNameSyntax array}} limit,
             Parent:IfStatementSyntax {Statement:BlockSyntax yes,Else.Statement:BlockSyntax no,Parent:BlockSyntax block} test} range &&
            range.IsKind(SyntaxKind.LessThanExpression) && Type(limit)?.SpecialType==SpecialType.System_UInt32 &&
            Type(boxed)?.SpecialType==SpecialType.System_Object && Type(array) is IArrayTypeSymbol {Rank:1} items &&
            no.Statements.FirstOrDefault() is ExpressionStatementSyntax {Expression:InvocationExpressionSyntax
                {Expression:MemberAccessExpressionSyntax {Expression:IdentifierNameSyntax list,Name.Identifier.Text:"Add"},
                ArgumentList.Arguments:[{Expression:IdentifierNameSyntax item}]}} &&
            Type(list) is INamedTypeSymbol {TypeArguments:[var element]} container &&
            container.OriginalDefinition.ToDisplayString()=="System.Collections.Generic.List<T>" && Same(element,items.ElementType) &&
            yes.Statements.Count>=2 && yes.Statements[0] is LocalDeclarationStatementSyntax
                {Declaration.Variables:[{Initializer.Value:BinaryExpressionSyntax inc} next]} &&
            inc.ToString()=="(int)"+boxed+" + 1" && (yes.Statements.Count==2 || yes.Statements[1].ToString()==boxed+" = "+next.Identifier.Text+";") &&
            yes.Statements[yes.Statements.Count==2?1:2] is ExpressionStatementSyntax {Expression:AssignmentExpressionSyntax
                {Left:ElementAccessExpressionSyntax {Expression:IdentifierNameSyntax dest,
                 ArgumentList.Arguments:[{Expression:CastExpressionSyntax {Expression:IdentifierNameSyntax savedIndex}}]},
                 Right:IdentifierNameSyntax value} store} && store.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
            Same(Symbol(dest),Symbol(array)) && Same(Symbol(item),Symbol(value)) &&
            Symbol(savedIndex) is ILocalSymbol old && old.DeclaringSyntaxReferences[0].GetSyntax() is VariableDeclaratorSyntax
                {Initializer.Value:IdentifierNameSyntax copy,Parent.Parent:LocalDeclarationStatementSyntax snapshot} &&
            snapshot.Parent==block && Same(Symbol(copy),Symbol(boxed)) &&
            block.Statements.IndexOf(test)>block.Statements.IndexOf(snapshot) &&
            block.Statements.Skip(block.Statements.IndexOf(snapshot)+1).Take(block.Statements.IndexOf(test)-block.Statements.IndexOf(snapshot)-1)
                .All(st=>st is LocalDeclarationStatementSyntax && !st.DescendantNodes().Any(x=>x is InvocationExpressionSyntax or AssignmentExpressionSyntax)) &&
            model.Compilation.GetTypeByMetadataName("AshuraGenerated.MonoList")?.GetMembers("SetSize").Length==1)
        {
            edits[copy.Span]=list+".Count";
            edits[boxed.Span]="(uint)(int)"+savedIndex;
            edits[inc.Span]="(int)"+savedIndex+" + 1";
            var update="global::AshuraGenerated.MonoList.SetSize("+list+", (int)"+next.Identifier.Text+");";
            if(yes.Statements.Count==2) edits[yes.Statements[1].Span]=update+" "+yes.Statements[1];
            else edits[yes.Statements[1].Span]=yes.Statements[1]+" "+update;
        }
        // An IL2CPP List<T> size pointer can survive the merge as an
        // object. Re-read Count on each transfer, not at pointer creation.
        if(code=="CS0019" && node.FirstAncestorOrSelf<BinaryExpressionSyntax>() is
            {Left:IdentifierNameSyntax owner,Right:LiteralExpressionSyntax {Token.Value:24},
             Parent:EqualsValueClauseSyntax {Parent:VariableDeclaratorSyntax ptr}} add &&
            add.IsKind(SyntaxKind.AddExpression) && Type(owner) is INamedTypeSymbol listType &&
            listType.OriginalDefinition.ToDisplayString()=="System.Collections.Generic.List<T>" &&
            Symbol(owner) is ILocalSymbol listSymbol &&
            model.GetDeclaredSymbol(ptr) is ILocalSymbol {Type.SpecialType:SpecialType.System_Object} pointer &&
            body.ToString().Contains("global::AshuraGenerated.MonoList.SetSize("+owner+","))
        {
            var refs=body.DescendantNodes().OfType<IdentifierNameSyntax>().Where(id=>id.Identifier.ValueText==pointer.Name &&
                Same(Symbol(id),pointer)).ToArray();
            if(refs.Length>0 && refs.All(id=>id.Parent is AssignmentExpressionSyntax
                {Left:IdentifierNameSyntax counter} move && move.Right==id && move.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
                Type(counter)?.SpecialType==SpecialType.System_Object &&
                Same(model.LookupSymbols(id.SpanStart,name:listSymbol.Name).FirstOrDefault(),listSymbol) &&
                body.ToString().Contains(counter+" < (uint)")))
            {
                edits[add.Span]=owner.ToString();
                foreach(var id in refs) edits[id.Span]="((global::System.Collections.ICollection)"+id+").Count";
            }
        }
        // Split a register only over a straight-line lifetime ending at
        // its next definition. Don't let a later aggregate use dictate the
        // type of the scalar arithmetic between the two writes.
        if(code=="CS0029" && node.FirstAncestorOrSelf<AssignmentExpressionSyntax>() is
            {Left:IdentifierNameSyntax slot,Parent:ExpressionStatementSyntax {Parent:BlockSyntax scope} line} write &&
            write.IsKind(SyntaxKind.SimpleAssignmentExpression) && Symbol(slot) is ILocalSymbol {RefKind:RefKind.None} register &&
            Type(write.Right) is {} produced && Integer(produced) && !Integer(register.Type) &&
            register.Type.SpecialType!=SpecialType.System_Object &&
            !model.Compilation.ClassifyConversion(produced,register.Type).IsImplicit)
        {
            var uses=new List<IdentifierNameSyntax>();
            int start=scope.Statements.IndexOf(line);
            bool closed=false;
            for(int j=start+1;j<scope.Statements.Count;j++)
            {
                var stmt=scope.Statements[j];
                if(stmt is not (ExpressionStatementSyntax or LocalDeclarationStatementSyntax)) break;
                var mentions=stmt.DescendantNodes().OfType<IdentifierNameSyntax>().Where(i=>i.Identifier.ValueText==register.Name &&
                    Same(Symbol(i),register)).ToArray();
                if(mentions.Length==0) continue;
                if(stmt is ExpressionStatementSyntax {Expression:AssignmentExpressionSyntax {Left:IdentifierNameSyntax dst} reset} &&
                    reset.IsKind(SyntaxKind.SimpleAssignmentExpression) && mentions.Length==1 && mentions[0]==dst)
                {
                    closed=true;
                    break;
                }
                if(mentions.Any(i=>i.Parent is not BinaryExpressionSyntax op || !Integer(Type(op.Left==i?op.Right:op.Left)))) break;
                uses.AddRange(mentions);
                if(j==scope.Statements.Count-1 && scope==body) closed=true;
            }
            string name="recoveredScalar"+line.SpanStart;
            if(closed && uses.Count!=0 && !body.ToString().Contains(name))
            {
                edits[slot.Span]="var "+name;
                foreach(var use in uses) edits[use.Span]=name;
            }
        }
        // All definitions of the pointer (including copies) must resolve
        // to one runtime type. Require a matching cast of the same object.
        if(code=="CS0019" && node.FirstAncestorOrSelf<BinaryExpressionSyntax>() is
            {Left:IdentifierNameSyntax reference,Right:IdentifierNameSyntax handle} check &&
            (check.IsKind(SyntaxKind.EqualsExpression)||check.IsKind(SyntaxKind.NotEqualsExpression)) &&
            Type(reference) is {IsReferenceType:true} && Symbol(handle) is ILocalSymbol {Type.SpecialType:SpecialType.System_IntPtr} first)
        {
            var pending=new Queue<ILocalSymbol>();
            var seen=new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            pending.Enqueue(first);
            ITypeSymbol? target=null;
            while(pending.TryDequeue(out var current))
            {
                if(!seen.Add(current)) continue;
                if(current.RefKind!=RefKind.None || current.DeclaringSyntaxReferences.Length!=1 ||
                    current.DeclaringSyntaxReferences[0].GetSyntax() is not VariableDeclaratorSyntax varDecl) return;
                var producers=new List<ExpressionSyntax>();
                if(varDecl.Initializer is {} init && init.Value is not DefaultExpressionSyntax) producers.Add(init.Value);
                foreach(var use in body.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    if(use.Identifier.ValueText!=current.Name || !Same(Symbol(use),current)) continue;
                    if(use.Parent is AssignmentExpressionSyntax assignment && assignment.Left==use)
                    {
                        if(!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)) return;
                        producers.Add(assignment.Right);
                    }
                    if(use.Parent is ArgumentSyntax {RefKindKeyword.RawKind:not 0} or RefExpressionSyntax or
                        PostfixUnaryExpressionSyntax or PrefixUnaryExpressionSyntax) return;
                }
                if(producers.Count==0) return;
                foreach(var producer in producers)
                {
                    if(producer is IdentifierNameSyntax source && Symbol(source) is ILocalSymbol {Type.SpecialType:SpecialType.System_IntPtr} link)
                    {
                        pending.Enqueue(link);
                        continue;
                    }
                    if(producer is not MemberAccessExpressionSyntax {Name.Identifier.Text:"Value",Expression:MemberAccessExpressionSyntax
                        {Name.Identifier.Text:"TypeHandle",Expression:TypeOfExpressionSyntax token}} ||
                        Type(token.Type) is not {TypeKind:TypeKind.Class,IsSealed:true} klass || target!=null && !Same(klass,target)) return;
                    target=klass;
                }
            }
            if(target!=null && body.DescendantNodes().OfType<CastExpressionSyntax>().Any(c=>c.Expression is IdentifierNameSyntax id &&
                id.Identifier.Text==reference.Identifier.Text && Same(Symbol(id),Symbol(reference)) && Same(Type(c),target)))
            {
                edits[check.Span]=(check.IsKind(SyntaxKind.EqualsExpression)?"":"!")+"((object)"+reference+" is "+
                    target.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)+")";
            }
        }

        // Integer truth tests are emitted as ?: conditions on ARM64. Preserve
        // the full expression and test nonzero rather than narrowing to bit 0.
        if(code=="CS0029" && node.FirstAncestorOrSelf<ConditionalExpressionSyntax>() is {} choose &&
            choose.Condition.Span.Contains(node.Span) && Integer(Type(choose.Condition)) &&
            choose.Condition.DescendantNodesAndSelf().OfType<ConditionalExpressionSyntax>()
                .Any(c=>c.WhenTrue.ToString()=="1" && c.WhenFalse.ToString()=="0" && Type(c.Condition)?.SpecialType==SpecialType.System_Boolean))
            edits[choose.Condition.Span]="("+choose.Condition+") != 0";
        // When every definition of a register addresses an entire array
        // element and all its consumers expect that same value type, recover
        // a typed indexer at the address calculation. Restrict the layout
        // proof to sequential 32-bit fields without packing or padding.
        if(code=="CS0019" && node.FirstAncestorOrSelf<BinaryExpressionSyntax>() is
            {Left:MemberAccessExpressionSyntax {Expression:ThisExpressionSyntax} buffer,Right:IdentifierNameSyntax stride} addr &&
            addr.IsKind(SyntaxKind.AddExpression) && Type(buffer) is INamedTypeSymbol {TypeArguments:[INamedTypeSymbol elem]} native &&
            native.OriginalDefinition.ToDisplayString()=="Unity.Collections.NativeArray<T>" &&
            elem is {TypeKind:TypeKind.Struct,DeclaringSyntaxReferences.Length:1} &&
            !elem.GetAttributes().Any(a=>a.AttributeClass?.Name=="StructLayoutAttribute") &&
            addr.FirstAncestorOrSelf<StatementSyntax>() is {Parent:BlockSyntax zone} addressLine)
        {
            var layout=elem.GetMembers().OfType<IFieldSymbol>().Where(f=>!f.IsStatic).ToArray();
            bool Scalar(ITypeSymbol t) => Word(t) || t.SpecialType==SpecialType.System_Single ||
                t is INamedTypeSymbol {TypeKind:TypeKind.Enum} e && Word(e.EnumUnderlyingType);
            if(layout.Length==0 || layout.Any(f=>!Scalar(f.Type)||f.IsImplicitlyDeclared||f.DeclaredAccessibility!=Accessibility.Public)) return;
            int k=zone.Statements.IndexOf(addressLine);
            if(k<=0 || zone.Statements[k-1] is not LocalDeclarationStatementSyntax
                {Declaration.Variables:[{Initializer.Value:BinaryExpressionSyntax {Right:LiteralExpressionSyntax {Token.Value:int shift}} multiply} bytes]} ||
                !Same(Symbol(stride),model.GetDeclaredSymbol(bytes)) || !multiply.IsKind(SyntaxKind.LeftShiftExpression) ||
                shift is <2 or >12 || 1<<shift!=layout.Length*4 || !Word(Type(multiply.Left)) ||
                multiply.Left is not (IdentifierNameSyntax or MemberAccessExpressionSyntax)) return;
            ILocalSymbol? pointerLocal=addr.Parent switch
            {
                EqualsValueClauseSyntax {Parent:VariableDeclaratorSyntax v} => model.GetDeclaredSymbol(v) as ILocalSymbol,
                AssignmentExpressionSyntax {Left:IdentifierNameSyntax l} => Symbol(l) as ILocalSymbol,
                _=>null
            };
            if(pointerLocal is not {Type.SpecialType:SpecialType.System_Int32,DeclaringSyntaxReferences.Length:1} ||
                pointerLocal.DeclaringSyntaxReferences[0].GetSyntax() is not VariableDeclaratorSyntax
                {Parent:VariableDeclarationSyntax {Variables.Count:1} declaration} entry) return;
            var consumers=body.DescendantNodes().OfType<IdentifierNameSyntax>().Where(id=>id.Identifier.ValueText==pointerLocal.Name &&
                Same(Symbol(id),pointerLocal) && !(id.Parent is AssignmentExpressionSyntax a && a.Left==id)).ToArray();
            if(consumers.Length!=1) return;
            var consumer=consumers[0];
            ILocalSymbol? targetLocal=consumer.Parent switch
            {
                EqualsValueClauseSyntax {Parent:VariableDeclaratorSyntax v} => model.GetDeclaredSymbol(v) as ILocalSymbol,
                AssignmentExpressionSyntax {Left:IdentifierNameSyntax l} => Symbol(l) as ILocalSymbol,
                _=>null
            };
            if(targetLocal==null || !Same(targetLocal.Type,elem) ||
                consumer.FirstAncestorOrSelf<StatementSyntax>() is not {Parent:BlockSyntax scope2} get) return;
            int j=scope2.Statements.IndexOf(get)+1;
            if(j>=scope2.Statements.Count) return;
            var read=scope2.Statements[j];
            var match=System.Text.RegularExpressions.Regex.Match(read.GetLeadingTrivia().ToString(),
                @"\[AnalysisError\] Unmanaged memory load: \[v\d+ @ X\d+_v\d+ \(System.Int32\)\+([A-Fa-f0-9]{1,4})\]");
            if(!match.Success) return;
            int offset=Convert.ToInt32(match.Groups[1].Value,16);
            if(offset%4!=0 || offset/4>=layout.Length || layout[offset/4].Type.SpecialType!=SpecialType.System_Single) return;
            var zero=read.DescendantNodes().OfType<CastExpressionSyntax>().FirstOrDefault(c=>c.ToString()=="(float)0");
            if(zero==null || zero.Parent is not (AssignmentExpressionSyntax or EqualsValueClauseSyntax)) return;
            var elementName=elem.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            edits[addr.Span]=buffer+"["+multiply.Left+"]";
            edits[declaration.Type.Span]=elementName;
            if(entry.Initializer?.Value is DefaultExpressionSyntax def) edits[def.Type.Span]=elementName;
            edits[zero.Span]=targetLocal.Name+"."+layout[offset/4].Name;
        }
        // Infer a local from its complete write set, not from the first bad use.
        // Require a unique non-error source type. Ref escapes, captures, mixed
        // producers and compound writes are barriers.
        if(code=="CS0029" || code=="CS0266" || code=="CS0019")
        {
            void Resolve(ILocalSymbol local)
            {
                if(local.Type.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T ||
                    local.RefKind!=RefKind.None || local.IsConst || local.DeclaringSyntaxReferences.Length!=1 ||
                    local.DeclaringSyntaxReferences[0].GetSyntax() is not VariableDeclaratorSyntax
                    {Parent:VariableDeclarationSyntax {Variables.Count:1,Parent:LocalDeclarationStatementSyntax} decl} binding ||
                    decl.Type.IsVar || edits.ContainsKey(decl.Type.Span)) return;
                var writes=new List<ExpressionSyntax>();
                if(binding.Initializer!=null) writes.Add(binding.Initializer.Value);
                var reads=new List<IdentifierNameSyntax>();
                foreach(var id in body.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    if(id.Identifier.ValueText!=local.Name || !Same(Symbol(id),local)) continue;
                    if(id.Ancestors().Any(n=>n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)) return;
                    if(id.Parent is AssignmentExpressionSyntax ass && ass.Left==id)
                    {
                        if(!ass.IsKind(SyntaxKind.SimpleAssignmentExpression)) return;
                        writes.Add(ass.Right);
                    }
                    else if(id.Parent is RefExpressionSyntax or PostfixUnaryExpressionSyntax or
                        ArgumentSyntax {RefKindKeyword.RawKind: not 0} || id.Parent is PrefixUnaryExpressionSyntax pre &&
                        (pre.IsKind(SyntaxKind.PreIncrementExpression)||pre.IsKind(SyntaxKind.PreDecrementExpression)||
                         pre.IsKind(SyntaxKind.AddressOfExpression))) return;
                    else reads.Add(id);
                }
                var sources=writes.Where(x=>x is not DefaultExpressionSyntax && !x.IsKind(SyntaxKind.DefaultLiteralExpression)
                    && !x.IsKind(SyntaxKind.NullLiteralExpression)).ToArray();
                if(sources.OfType<IdentifierNameSyntax>().Any(x=>Symbol(x) is ILocalSymbol v &&
                    v.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax().Parent is VariableDeclarationSyntax producer &&
                    edits.ContainsKey(producer.Type.Span))) return;
                if(sources.Length==0 || Type(sources[0]) is not {} inferred || Same(inferred,local.Type) ||
                    inferred.TypeKind is TypeKind.Error or TypeKind.Pointer or TypeKind.Dynamic or TypeKind.FunctionPointer ||
                    inferred.IsAnonymousType || inferred.IsRefLikeType || inferred.SpecialType is SpecialType.System_Object or SpecialType.System_Void ||
                    sources.Any(x=>!Same(Type(x),inferred))) return;
                if(writes.Any(x=>x.IsKind(SyntaxKind.NullLiteralExpression)) && inferred.IsValueType) return;
                // Never reinterpret an already valid numeric conversion or an
                // upcast merely because the source has a more specific type.
                if(local.Type.SpecialType!=SpecialType.System_Object &&
                    model.Compilation.ClassifyConversion(inferred,local.Type).IsImplicit) return;
                if(local.Type.SpecialType==SpecialType.System_Object &&
                    (!Integer(inferred) && inferred.TypeKind!=TypeKind.Enum || reads.Count==0 ||
                     reads.Any(r=>r.Parent is not BinaryExpressionSyntax))) return;
                string name=inferred.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                edits[decl.Type.Span]=name;
                foreach(var def in writes.OfType<DefaultExpressionSyntax>())
                    if(Same(Type(def),local.Type)) edits[def.Type.Span]=name;
            }
            if(node.FirstAncestorOrSelf<VariableDeclaratorSyntax>() is {} dec && model.GetDeclaredSymbol(dec) is ILocalSymbol init)
                Resolve(init);
            if(node.FirstAncestorOrSelf<AssignmentExpressionSyntax>() is {Left:IdentifierNameSyntax dst} && Symbol(dst) is ILocalSymbol variable)
                Resolve(variable);
            if(node.FirstAncestorOrSelf<BinaryExpressionSyntax>() is {} expr)
                foreach(var id in expr.ChildNodes().OfType<IdentifierNameSyntax>())
                    if(Symbol(id) is ILocalSymbol {Type.SpecialType:SpecialType.System_Object} obj) Resolve(obj);
        }
        if(code=="CS0019" && node.FirstAncestorOrSelf<BinaryExpressionSyntax>() is {} bin)
        {
            var left=Type(bin.Left);
            var right=Type(bin.Right);
            if(bin.IsKind(SyntaxKind.RightShiftExpression) && bin.Right is LiteralExpressionSyntax {Token.Value:32} &&
                bin.Left is IdentifierNameSyntax low && left is INamedTypeSymbol {TypeKind:TypeKind.Struct} packed &&
                bin.Parent is EqualsValueClauseSyntax {Parent:VariableDeclaratorSyntax alias} &&
                model.GetDeclaredSymbol(alias) is ILocalSymbol {Type.SpecialType:SpecialType.System_Object} high &&
                Symbol(low) is ILocalSymbol local)
            {
                // A packed LDR supplies the low and high words of a sequential
                // value. Demand independent evidence from the high-word cast.
                var fields=packed.GetMembers().OfType<IFieldSymbol>().Where(f=>!f.IsStatic).ToArray();
                if(fields.Length<2 || !fields.Take(2).All(f=>Word(f.Type) && !f.IsImplicitlyDeclared) ||
                    packed.DeclaringSyntaxReferences.Length!=1 ||
                    packed.GetAttributes().Any(a=>a.AttributeClass?.Name=="StructLayoutAttribute")) return;
                var uses=body.DescendantNodes().OfType<IdentifierNameSyntax>().Where(i=>i.Identifier.Text==alias.Identifier.Text &&
                    Same(Symbol(i),high)).ToArray();
                if(uses.Length==0 || uses.Any(i=>i.Parent is not CastExpressionSyntax {Parent:ParenthesizedExpressionSyntax
                    {Parent:MemberAccessExpressionSyntax read}} cast || !Same(Type(cast),packed) || !Same(Symbol(read),fields[0]))) return;
                edits[bin.Span]=low+"."+fields[1].Name;
                foreach(var use in uses)
                    edits[use.Parent!.Parent!.Parent!.Span]="("+fields[1].Type.ToDisplayString()+")"+use;
                foreach(var id in body.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    if(id.Identifier.Text!=low.Identifier.Text || !Same(Symbol(id),local) || id.Parent is not BinaryExpressionSyntax op ||
                        !(op.IsKind(SyntaxKind.EqualsExpression)||op.IsKind(SyntaxKind.NotEqualsExpression))) continue;
                    if(Word(Type(op.Left==id?op.Right:op.Left))) edits[id.Span]=id+"."+fields[0].Name;
                }
            }
        }
    }
}
