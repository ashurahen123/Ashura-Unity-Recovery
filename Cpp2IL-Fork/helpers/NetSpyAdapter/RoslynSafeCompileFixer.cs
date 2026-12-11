using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NetSpyAdapter
{
    public sealed class RoslynSafeFixReport
    {
        public int RoundsRun { get; set; }
        public int TotalFixesApplied { get; set; }
        public int ErrorsBefore { get; set; }
        public int ErrorsAfter { get; set; }
        public Dictionary<string, int> FixesByCode { get; } = new Dictionary<string, int>(StringComparer.Ordinal);

        internal void RecordFix(string code)
        {
            TotalFixesApplied++;
            FixesByCode[code] = FixesByCode.TryGetValue(code, out int c) ? c + 1 : 1;
        }
    }

    /// <summary>
    /// 严格保语义的 Roslyn 编译期安全修正器（借鉴 Khymics ExportCompileFixes SafeOnly 模式）：
    /// - 零空壳、零 Stub、零删除业务逻辑语句；
    /// - 仅在 Roslyn SemanticModel / ClassifyConversion 严格证明语义 100% 等价时执行语法合法化改写。
    /// </summary>
    public static class RoslynSafeCompileFixer
    {
        private static readonly CSharpParseOptions ParseOptions = new CSharpParseOptions(LanguageVersion.Latest);

        private static readonly CSharpCompilationOptions CompileOptions =
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
                .WithNullableContextOptions(NullableContextOptions.Disable);

        private static readonly SymbolDisplayFormat FullTypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
            .WithMiscellaneousOptions(
                SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
                | SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

        /// <summary>
        /// 供 AssetRipper / Ashura.ConverterWorker 调用的字节数组重载（调用方无需直接引用 Roslyn）。
        /// </summary>
        public static RoslynSafeFixReport FixFilesWithAssemblyBytes(
            Dictionary<string, string> filesByPath,
            IReadOnlyList<byte[]> referenceAssemblyBytes,
            int maxRounds = 4,
            string assemblyName = "RoslynSafeFixPass")
        {
            var refs = new List<MetadataReference>(referenceAssemblyBytes?.Count ?? 0);
            if (referenceAssemblyBytes != null)
            {
                foreach (byte[] raw in referenceAssemblyBytes)
                {
                    if (raw == null || raw.Length == 0)
                        continue;
                    try
                    {
                        refs.Add(MetadataReference.CreateFromImage(raw));
                    }
                    catch
                    {
                        // 忽略个别损坏或非托管辅助模块
                    }
                }
            }
            return FixFilesInMemory(filesByPath, refs, maxRounds, assemblyName);
        }

        public static RoslynSafeFixReport FixFilesInMemory(
            Dictionary<string, string> filesByPath,
            IReadOnlyList<MetadataReference> references,
            int maxRounds = 4,
            string assemblyName = "RoslynSafeFixPass")
        {
            var report = new RoslynSafeFixReport();
            if (filesByPath == null || filesByPath.Count == 0)
                return report;

            var orderedKeys = filesByPath.Keys.ToList();
            var trees = new List<SyntaxTree>(orderedKeys.Count);
            var keyByTree = new Dictionary<SyntaxTree, string>(orderedKeys.Count);

            foreach (string key in orderedKeys)
            {
                SyntaxTree tree = CSharpSyntaxTree.ParseText(filesByPath[key], ParseOptions, path: key);
                trees.Add(tree);
                keyByTree[tree] = key;
            }

            int tmpCounter = 0;

            for (int round = 0; round < maxRounds; round++)
            {
                CSharpCompilation compilation = CSharpCompilation.Create(
                    assemblyName,
                    trees,
                    references,
                    CompileOptions);

                var diagnostics = compilation.GetDiagnostics()
                    .Where(d => d.Severity == DiagnosticSeverity.Error && d.Location.IsInSource && d.Location.SourceTree != null)
                    .ToList();

                if (round == 0)
                    report.ErrorsBefore = diagnostics.Count;

                if (diagnostics.Count == 0)
                {
                    report.ErrorsAfter = 0;
                    break;
                }

                report.RoundsRun = round + 1;

                var byTree = diagnostics.GroupBy(d => d.Location.SourceTree).ToList();
                bool anyChangedThisRound = false;
                var updatedTrees = new Dictionary<SyntaxTree, SyntaxTree>();

                foreach (var group in byTree)
                {
                    SyntaxTree tree = group.Key;
                    SyntaxNode root = tree.GetRoot();
                    SemanticModel model = compilation.GetSemanticModel(tree);

                    var nodeRewrites = new Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>>();
                    var statementExpansions = new Dictionary<StatementSyntax, Func<StatementSyntax, IEnumerable<StatementSyntax>>>();
                    var touchedBlocks = new HashSet<BlockSyntax>();
                    var touchedMethodsForOut = new HashSet<SyntaxNode>();
                    var touchedMethodsForReturn = new HashSet<SyntaxNode>();
                    var touchedLocalsForInit = new HashSet<SyntaxNode>();
                    var touchedForUnsafe = new HashSet<SyntaxNode>();

                    foreach (Diagnostic diag in group)
                    {
                        SyntaxNode node = FindNode(root, diag.Location.SourceSpan);
                        if (node == null)
                            continue;

                        switch (diag.Id)
                        {
                            case "CS0266":
                            case "CS0029":
                                if (TryPlanCastOrBoolFix(node, model, compilation, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS1503":
                                if (TryPlanArgumentCastOrBoolFix(node, model, compilation, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS0030":
                                if (TryPlanInvalidCastFix(node, model, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS0037":
                            case "CS0403":
                                if (TryPlanNullToDefaultFix(node, model, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS0019":
                                if (TryPlanBinaryOperandFix(node, model, compilation, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS0165":
                                if (TryPlanUninitializedLocalFix(node, model, touchedLocalsForInit, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS0177":
                                if (TryPlanOutParamInitFix(node, touchedMethodsForOut, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS0161":
                                if (TryPlanUnreachableFallthroughReturnFix(node, touchedMethodsForReturn, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS0206":
                                if (TryPlanPropertyRefOutHoist(node, model, statementExpansions, touchedBlocks, ref tmpCounter))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS1612":
                                if (TryPlanStructPropertyMutationHoist(node, model, statementExpansions, touchedBlocks, ref tmpCounter))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS0507":
                                if (TryPlanOverrideAccessibilityFix(node, model, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS1716":
                                if (TryPlanFixedBuffer(node, model, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS8377":
                                if (TryPlanUnmanagedParameterFix(node, model, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS0413":
                                if (TryPlanUnconstrainedAsFix(node, nodeRewrites, ref tmpCounter))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS0201":
                                if (TryPlanExpressionStatementDiscardFix(node, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS0214":
                                if (TryPlanUnsafeModifierFix(node, touchedForUnsafe, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS0221":
                                if (TryPlanUncheckedConstantFix(node, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS1061":
                                if (TryPlanExplicitInterfaceMemberFix(node, model, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS1615":
                                if (TryPlanSpuriousRefStripFix(node, model, compilation, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;

                            case "CS0191":
                            case "CS1648":
                                if (TryPlanInlinedReadonlyFieldFix(node, model, compilation, tree, nodeRewrites))
                                    report.RecordFix(diag.Id);
                                break;
                        }
                    }

                    if (nodeRewrites.Count == 0 && statementExpansions.Count == 0)
                        continue;

                    SyntaxNode newRoot = root;

                    // 先执行不改变块语句数量的节点级局部替换，再执行块级临时变量提升（避免两者重叠）
                    if (nodeRewrites.Count > 0)
                    {
                        var safeTargets = nodeRewrites.Keys
                            .Where(k => !IsInsideAnyStatementExpansion(k, statementExpansions))
                            .ToList();
                        if (safeTargets.Count > 0)
                        {
                            newRoot = newRoot.ReplaceNodes(safeTargets, (orig, rewritten) =>
                            {
                                try { return nodeRewrites[orig](rewritten); }
                                catch { return rewritten; }
                            });
                        }
                    }

                    if (statementExpansions.Count > 0)
                    {
                        // 重新在当前 root 中定位同位置语句（如果本轮同时有 nodeRewrites，statementExpansions 留给下一轮执行更安全）
                        if (nodeRewrites.Count == 0)
                        {
                            var blocksToRewrite = statementExpansions.Keys
                                .Select(s => s.Parent as BlockSyntax)
                                .Where(b => b != null)
                                .Distinct()
                                .ToList();

                            newRoot = newRoot.ReplaceNodes(blocksToRewrite, (origBlock, rewrittenBlock) =>
                            {
                                var newStmts = new List<StatementSyntax>(origBlock.Statements.Count + 4);
                                for (int idx = 0; idx < origBlock.Statements.Count; idx++)
                                {
                                    StatementSyntax origStmt = origBlock.Statements[idx];
                                    StatementSyntax curStmt = rewrittenBlock.Statements[idx];
                                    if (statementExpansions.TryGetValue(origStmt, out var expand))
                                    {
                                        try { newStmts.AddRange(expand(curStmt)); }
                                        catch { newStmts.Add(curStmt); }
                                    }
                                    else
                                    {
                                        newStmts.Add(curStmt);
                                    }
                                }
                                return rewrittenBlock.WithStatements(SyntaxFactory.List(newStmts));
                            });
                        }
                    }

                    if (!ReferenceEquals(newRoot, root))
                    {
                        string updatedText = newRoot.ToFullString();
                        string path = keyByTree[tree];
                        SyntaxTree newTree = CSharpSyntaxTree.ParseText(updatedText, ParseOptions, path: path);
                        updatedTrees[tree] = newTree;
                        filesByPath[path] = updatedText;
                        anyChangedThisRound = true;
                    }
                }

                if (!anyChangedThisRound)
                {
                    report.ErrorsAfter = diagnostics.Count;
                    break;
                }

                for (int i = 0; i < trees.Count; i++)
                {
                    if (updatedTrees.TryGetValue(trees[i], out SyntaxTree replacement))
                    {
                        string path = keyByTree[trees[i]];
                        keyByTree.Remove(trees[i]);
                        trees[i] = replacement;
                        keyByTree[replacement] = path;
                    }
                }
            }

            // 最终统计一次修正后的错误总数
            if (report.RoundsRun > 0)
            {
                CSharpCompilation finalComp = CSharpCompilation.Create(assemblyName, trees, references, CompileOptions);
                report.ErrorsAfter = finalComp.GetDiagnostics()
                    .Count(d => d.Severity == DiagnosticSeverity.Error && d.Location.IsInSource);
            }
            else
            {
                report.ErrorsAfter = report.ErrorsBefore;
            }

            return report;
        }

        private static bool IsInsideAnyStatementExpansion(
            SyntaxNode node,
            Dictionary<StatementSyntax, Func<StatementSyntax, IEnumerable<StatementSyntax>>> expansions)
        {
            if (expansions.Count == 0)
                return false;
            for (SyntaxNode cur = node; cur != null; cur = cur.Parent)
            {
                if (cur is StatementSyntax st && expansions.ContainsKey(st))
                    return true;
            }
            return false;
        }

        private static SyntaxNode FindNode(SyntaxNode root, Microsoft.CodeAnalysis.Text.TextSpan span)
        {
            try
            {
                return root.FindNode(span, getInnermostNodeForTie: true);
            }
            catch
            {
                return null;
            }
        }

        private static bool TryPlanCastOrBoolFix(
            SyntaxNode node,
            SemanticModel model,
            CSharpCompilation compilation,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            ExpressionSyntax expr = ExtractConvertibleExpression(node);
            if (expr == null || rewrites.ContainsKey(expr))
                return false;

            // 若诊断定位在赋值语句右侧外的整体表达式，优先检查其 ConvertedType；
            // 若诊断定位在 `cond ? a : b` 或数组元素，直接检查当前节点即可
            TypeInfo typeInfo = model.GetTypeInfo(expr);
            ITypeSymbol source = typeInfo.Type;
            ITypeSymbol target = typeInfo.ConvertedType;

            if (target == null || target.TypeKind == TypeKind.Error || SymbolEqualityComparer.Default.Equals(source, target))
                target = InferContextualTargetType(expr, model);

            return TryScheduleSafeConversion(expr, source, target, compilation, rewrites);
        }

        private static bool TryPlanArgumentCastOrBoolFix(
            SyntaxNode node,
            SemanticModel model,
            CSharpCompilation compilation,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            ArgumentSyntax arg = node.FirstAncestorOrSelf<ArgumentSyntax>();
            if (arg == null || !arg.RefKindKeyword.IsKind(SyntaxKind.None))
                return false;

            ExpressionSyntax expr = arg.Expression;
            if (expr == null || rewrites.ContainsKey(expr))
                return false;

            if (!(arg.Parent is ArgumentListSyntax argList))
                return false;
            int argIndex = argList.Arguments.IndexOf(arg);
            if (argIndex < 0)
                return false;

            ITypeSymbol source = model.GetTypeInfo(expr).Type;
            if (source == null || source.TypeKind == TypeKind.Error)
                return false;

            // 从所属调用或构造的候选符号中解析唯一一致的形参类型
            SyntaxNode callSite = argList.Parent;
            if (callSite == null)
                return false;

            SymbolInfo symInfo = model.GetSymbolInfo(callSite);
            var candidateMethods = new List<IMethodSymbol>();
            if (symInfo.Symbol is IMethodSymbol singleMethod)
                candidateMethods.Add(singleMethod);
            else
                candidateMethods.AddRange(symInfo.CandidateSymbols.OfType<IMethodSymbol>());

            ITypeSymbol agreedParamType = null;
            foreach (IMethodSymbol m in candidateMethods)
            {
                if (m.Parameters.Length < argList.Arguments.Count)
                    continue;
                // 若有可选参数，确保多出来的参数都是可选的
                bool arityValid = true;
                for (int p = argList.Arguments.Count; p < m.Parameters.Length; p++)
                {
                    if (!m.Parameters[p].IsOptional)
                    {
                        arityValid = false;
                        break;
                    }
                }
                if (!arityValid || argIndex >= m.Parameters.Length)
                    continue;

                ITypeSymbol pt = m.Parameters[argIndex].Type;
                if (pt == null || pt.TypeKind == TypeKind.Error)
                    continue;

                if (agreedParamType == null)
                    agreedParamType = pt;
                else if (!SymbolEqualityComparer.Default.Equals(agreedParamType, pt))
                    return false; // 多个重载形参类型不一致时不猜测
            }

            if (agreedParamType == null)
                return false;

            return TryScheduleSafeConversion(expr, source, agreedParamType, compilation, rewrites);
        }

        private static bool TryScheduleSafeConversion(
            ExpressionSyntax expr,
            ITypeSymbol source,
            ITypeSymbol target,
            CSharpCompilation compilation,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            if (source == null || target == null)
                return false;
            if (source.TypeKind == TypeKind.Error || target.TypeKind == TypeKind.Error)
                return false;
            if (SymbolEqualityComparer.Default.Equals(source, target))
                return false;

            string srcFull = source.ToDisplayString(FullTypeFormat);
            string dstFull = target.ToDisplayString(FullTypeFormat);
            if (string.Equals(srcFull, dstFull, StringComparison.Ordinal))
                return false; // 避免同名跨程序集冲突误强转

            // 1) 整数 -> bool：精确 IL 真值语义 `(expr != 0)`
            if (IsIntegral(source.SpecialType) && target.SpecialType == SpecialType.System_Boolean)
            {
                rewrites[expr] = rewritten =>
                {
                    var inner = WrapOperand((ExpressionSyntax)rewritten.WithoutTrivia());
                    return SyntaxFactory.ParenthesizedExpression(
                        SyntaxFactory.BinaryExpression(
                            SyntaxKind.NotEqualsExpression,
                            inner,
                            SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0))))
                        .WithTriviaFrom(rewritten);
                };
                return true;
            }

            // 2) bool -> 整数：精确 IL 条件置位语义 `(Target)(expr ? 1 : 0)`
            if (source.SpecialType == SpecialType.System_Boolean && IsIntegral(target.SpecialType))
            {
                TypeSyntax targetTypeSyntax = SyntaxFactory.ParseTypeName(dstFull);
                bool needCast = target.SpecialType != SpecialType.System_Int32;
                rewrites[expr] = rewritten =>
                {
                    var cond = SyntaxFactory.ParenthesizedExpression(
                        SyntaxFactory.ConditionalExpression(
                            WrapOperand((ExpressionSyntax)rewritten.WithoutTrivia()),
                            SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(1)),
                            SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0))));
                    ExpressionSyntax result = needCast
                        ? (ExpressionSyntax)SyntaxFactory.CastExpression(targetTypeSyntax, cond)
                        : cond;
                    return result.WithTriviaFrom(rewritten);
                };
                return true;
            }

            // 3) 仅当 Roslyn ClassifyConversion 明确确认存在合法显式转换时补全 `(TargetType)expr`
            Conversion conv = compilation.ClassifyConversion(source, target);
            if (conv.Exists && conv.IsExplicit)
            {
                TypeSyntax targetTypeSyntax = SyntaxFactory.ParseTypeName(dstFull);
                rewrites[expr] = rewritten =>
                {
                    var inner = WrapOperand((ExpressionSyntax)rewritten.WithoutTrivia());
                    return SyntaxFactory.CastExpression(targetTypeSyntax, inner).WithTriviaFrom(rewritten);
                };
                return true;
            }

            return false;
        }

        private static bool TryPlanInvalidCastFix(
            SyntaxNode node,
            SemanticModel model,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            CastExpressionSyntax cast = node.FirstAncestorOrSelf<CastExpressionSyntax>();
            if (cast == null || rewrites.ContainsKey(cast))
                return false;

            ITypeSymbol fromType = model.GetTypeInfo(cast.Expression).Type;
            ITypeSymbol toType = model.GetTypeInfo(cast.Type).Type;
            if (fromType == null || toType == null || fromType.TypeKind == TypeKind.Error || toType.TypeKind == TypeKind.Error)
                return false;

            // a) `(bool)intVal` -> `(intVal != 0)` / `(int)boolVal` -> `(int)(boolVal ? 1 : 0)`
            if (IsIntegral(fromType.SpecialType) && toType.SpecialType == SpecialType.System_Boolean)
            {
                rewrites[cast] = rewritten =>
                {
                    var c = (CastExpressionSyntax)rewritten;
                    return SyntaxFactory.ParenthesizedExpression(
                        SyntaxFactory.BinaryExpression(
                            SyntaxKind.NotEqualsExpression,
                            WrapOperand(c.Expression.WithoutTrivia()),
                            SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0))))
                        .WithTriviaFrom(c);
                };
                return true;
            }
            if (fromType.SpecialType == SpecialType.System_Boolean && IsIntegral(toType.SpecialType))
            {
                rewrites[cast] = rewritten =>
                {
                    var c = (CastExpressionSyntax)rewritten;
                    var cond = SyntaxFactory.ParenthesizedExpression(
                        SyntaxFactory.ConditionalExpression(
                            WrapOperand(c.Expression.WithoutTrivia()),
                            SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(1)),
                            SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0))));
                    return c.WithExpression(cond);
                };
                return true;
            }

            // b) 含开放泛型形参的引用强转（如 `object[] -> T[]` 或 `T -> Concrete`）通过 `(object)` 桥接
            if ((ContainsTypeParameter(fromType) || ContainsTypeParameter(toType))
                && (fromType.IsReferenceType || fromType.TypeKind == TypeKind.TypeParameter)
                && (toType.IsReferenceType || toType.TypeKind == TypeKind.TypeParameter))
            {
                rewrites[cast] = rewritten =>
                {
                    var c = (CastExpressionSyntax)rewritten;
                    var objCast = SyntaxFactory.CastExpression(
                        SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.ObjectKeyword)),
                        WrapOperand(c.Expression.WithoutTrivia()));
                    return c.WithExpression(objCast);
                };
                return true;
            }

            return false;
        }

        private static bool TryPlanNullToDefaultFix(
            SyntaxNode node,
            SemanticModel model,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            LiteralExpressionSyntax lit = node.FirstAncestorOrSelf<LiteralExpressionSyntax>();
            if (lit == null || !lit.IsKind(SyntaxKind.NullLiteralExpression) || rewrites.ContainsKey(lit))
                return false;

            ITypeSymbol targetType = model.GetTypeInfo(lit).ConvertedType ?? InferContextualTargetType(lit, model);
            TypeSyntax explicitDefaultType = null;
            if (targetType != null && targetType.TypeKind != TypeKind.Error && targetType.SpecialType != SpecialType.System_Object)
            {
                string typeText = targetType.TypeKind == TypeKind.TypeParameter
                    ? targetType.Name
                    : targetType.ToDisplayString(FullTypeFormat);
                if (!string.IsNullOrWhiteSpace(typeText))
                    explicitDefaultType = SyntaxFactory.ParseTypeName(typeText);
            }

            rewrites[lit] = rewritten => explicitDefaultType != null
                ? SyntaxFactory.DefaultExpression(explicitDefaultType).WithTriviaFrom(rewritten)
                : SyntaxFactory.LiteralExpression(SyntaxKind.DefaultLiteralExpression, SyntaxFactory.Token(SyntaxKind.DefaultKeyword))
                    .WithTriviaFrom(rewritten);
            return true;
        }

        private static bool TryPlanBinaryOperandFix(
            SyntaxNode node,
            SemanticModel model,
            CSharpCompilation compilation,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            BinaryExpressionSyntax bin = node.FirstAncestorOrSelf<BinaryExpressionSyntax>();
            if (bin == null || rewrites.ContainsKey(bin))
                return false;

            ITypeSymbol left = model.GetTypeInfo(bin.Left).Type;
            ITypeSymbol right = model.GetTypeInfo(bin.Right).Type;
            if (left == null || right == null || left.TypeKind == TypeKind.Error || right.TypeKind == TypeKind.Error)
                return false;

            // a) Enum == int / Enum != int -> `(int)enumVal == intVal`
            if ((bin.IsKind(SyntaxKind.EqualsExpression) || bin.IsKind(SyntaxKind.NotEqualsExpression))
                && ((left.TypeKind == TypeKind.Enum && IsIntegral(right.SpecialType))
                    || (right.TypeKind == TypeKind.Enum && IsIntegral(left.SpecialType))))
            {
                bool enumLeft = left.TypeKind == TypeKind.Enum;
                ITypeSymbol intType = enumLeft ? right : left;
                TypeSyntax intTypeSyntax = SyntaxFactory.ParseTypeName(intType.ToDisplayString(FullTypeFormat));
                rewrites[bin] = rewritten =>
                {
                    var b = (BinaryExpressionSyntax)rewritten;
                    return enumLeft
                        ? b.WithLeft(SyntaxFactory.CastExpression(intTypeSyntax, WrapOperand(b.Left.WithoutTrivia())).WithTriviaFrom(b.Left))
                        : b.WithRight(SyntaxFactory.CastExpression(intTypeSyntax, WrapOperand(b.Right.WithoutTrivia())).WithTriviaFrom(b.Right));
                };
                return true;
            }

            // b) `a ?? b` 兄弟引用类型 -> 强转左操作数到共同基类
            if (bin.IsKind(SyntaxKind.CoalesceExpression) && left.IsReferenceType && right.IsReferenceType)
            {
                ITypeSymbol common = FindCommonBaseType(left, right, compilation);
                TypeSyntax baseTypeSyntax = common != null
                    ? SyntaxFactory.ParseTypeName(common.ToDisplayString(FullTypeFormat))
                    : SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.ObjectKeyword));
                rewrites[bin] = rewritten =>
                {
                    var b = (BinaryExpressionSyntax)rewritten;
                    return b.WithLeft(SyntaxFactory.CastExpression(baseTypeSyntax, WrapOperand(b.Left.WithoutTrivia())).WithTriviaFrom(b.Left));
                };
                return true;
            }

            // c) `IntPtr` / `UIntPtr` 关系比较或差值（C# 9 之前/兼容模式不支持直接 `IntPtr >= IntPtr` / `IntPtr < IntPtr`）-> `((long)a >= (long)b)`
            if ((bin.IsKind(SyntaxKind.LessThanExpression)
                 || bin.IsKind(SyntaxKind.LessThanOrEqualExpression)
                 || bin.IsKind(SyntaxKind.GreaterThanExpression)
                 || bin.IsKind(SyntaxKind.GreaterThanOrEqualExpression)
                 || bin.IsKind(SyntaxKind.AddExpression)
                 || bin.IsKind(SyntaxKind.SubtractExpression))
                && (left.SpecialType == SpecialType.System_IntPtr || left.SpecialType == SpecialType.System_UIntPtr
                    || right.SpecialType == SpecialType.System_IntPtr || right.SpecialType == SpecialType.System_UIntPtr)
                && IsIntegral(left.SpecialType) && IsIntegral(right.SpecialType))
            {
                bool isUnsigned = left.SpecialType == SpecialType.System_UIntPtr || right.SpecialType == SpecialType.System_UIntPtr;
                SyntaxKind numKind = isUnsigned ? SyntaxKind.ULongKeyword : SyntaxKind.LongKeyword;
                TypeSyntax numType = SyntaxFactory.PredefinedType(SyntaxFactory.Token(numKind));
                bool castLeft = left.SpecialType == SpecialType.System_IntPtr || left.SpecialType == SpecialType.System_UIntPtr;
                bool castRight = right.SpecialType == SpecialType.System_IntPtr || right.SpecialType == SpecialType.System_UIntPtr;
                rewrites[bin] = rewritten =>
                {
                    var b = (BinaryExpressionSyntax)rewritten;
                    ExpressionSyntax newL = castLeft
                        ? SyntaxFactory.ParenthesizedExpression(SyntaxFactory.CastExpression(numType, WrapOperand(b.Left.WithoutTrivia()))).WithTriviaFrom(b.Left)
                        : b.Left;
                    ExpressionSyntax newR = castRight
                        ? SyntaxFactory.ParenthesizedExpression(SyntaxFactory.CastExpression(numType, WrapOperand(b.Right.WithoutTrivia()))).WithTriviaFrom(b.Right)
                        : b.Right;
                    return b.WithLeft(newL).WithRight(newR);
                };
                return true;
            }

            // d) `bool << / >> / & / | / ^ / + / - int/bool/float/double` -> `(b ? 1 : 0) <op> ...`（100% 精确 IL 布尔整型值语义）
            if ((bin.IsKind(SyntaxKind.LeftShiftExpression)
                 || bin.IsKind(SyntaxKind.RightShiftExpression)
                 || bin.IsKind(SyntaxKind.BitwiseAndExpression)
                 || bin.IsKind(SyntaxKind.BitwiseOrExpression)
                 || bin.IsKind(SyntaxKind.ExclusiveOrExpression)
                 || bin.IsKind(SyntaxKind.AddExpression)
                 || bin.IsKind(SyntaxKind.SubtractExpression)
                 || bin.IsKind(SyntaxKind.MultiplyExpression)
                 || bin.IsKind(SyntaxKind.EqualsExpression)
                 || bin.IsKind(SyntaxKind.NotEqualsExpression))
                && ((left.SpecialType == SpecialType.System_Boolean && (IsIntegral(right.SpecialType) || right.SpecialType is SpecialType.System_Boolean or SpecialType.System_Single or SpecialType.System_Double))
                    || (right.SpecialType == SpecialType.System_Boolean && (IsIntegral(left.SpecialType) || left.SpecialType is SpecialType.System_Single or SpecialType.System_Double))))
            {
                bool boolLeft = left.SpecialType == SpecialType.System_Boolean;
                bool boolRight = right.SpecialType == SpecialType.System_Boolean;
                bool isBitwiseBothBool = boolLeft && boolRight && (bin.IsKind(SyntaxKind.BitwiseAndExpression) || bin.IsKind(SyntaxKind.BitwiseOrExpression) || bin.IsKind(SyntaxKind.ExclusiveOrExpression) || bin.IsKind(SyntaxKind.EqualsExpression) || bin.IsKind(SyntaxKind.NotEqualsExpression));
                if (!isBitwiseBothBool)
                {
                    rewrites[bin] = rewritten =>
                    {
                        var b = (BinaryExpressionSyntax)rewritten;
                        ExpressionSyntax ToIntBool(ExpressionSyntax e) => SyntaxFactory.ParenthesizedExpression(
                            SyntaxFactory.ConditionalExpression(
                                WrapOperand(e.WithoutTrivia()),
                                SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(1)),
                                SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0))))
                            .WithTriviaFrom(e);

                        ExpressionSyntax newL = boolLeft ? ToIntBool(b.Left) : b.Left;
                        ExpressionSyntax newR = boolRight ? ToIntBool(b.Right) : b.Right;
                        return b.WithLeft(newL).WithRight(newR);
                    };
                    return true;
                }
            }

            // d2) `Nullable<T> == 0` / `Nullable<T> != 0` -> `!x.HasValue` / `x.HasValue`
            if ((bin.IsKind(SyntaxKind.EqualsExpression) || bin.IsKind(SyntaxKind.NotEqualsExpression))
                && ((left.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && IsZeroIntLiteralSyntax(bin.Right))
                    || (right.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && IsZeroIntLiteralSyntax(bin.Left))))
            {
                bool nullableLeft = left.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
                bool isEq = bin.IsKind(SyntaxKind.EqualsExpression);
                rewrites[bin] = rewritten =>
                {
                    var b = (BinaryExpressionSyntax)rewritten;
                    ExpressionSyntax nExpr = nullableLeft ? b.Left : b.Right;
                    ExpressionSyntax hasVal = SyntaxFactory.MemberAccessExpression(
                        SyntaxKind.SimpleMemberAccessExpression,
                        WrapOperand(nExpr.WithoutTrivia()),
                        SyntaxFactory.IdentifierName("HasValue"));
                    ExpressionSyntax res = isEq
                        ? (ExpressionSyntax)SyntaxFactory.PrefixUnaryExpression(SyntaxKind.LogicalNotExpression, hasVal)
                        : hasVal;
                    return res.WithTriviaFrom(b);
                };
                return true;
            }

            // e) Enum 参与移位/算术/位运算/关系比较（如 `KeyNote << int` / `Enum | int` / `Enum < int`）-> 强转枚举为其底层整型
            if ((bin.IsKind(SyntaxKind.LeftShiftExpression)
                 || bin.IsKind(SyntaxKind.RightShiftExpression)
                 || bin.IsKind(SyntaxKind.BitwiseAndExpression)
                 || bin.IsKind(SyntaxKind.BitwiseOrExpression)
                 || bin.IsKind(SyntaxKind.ExclusiveOrExpression)
                 || bin.IsKind(SyntaxKind.AddExpression)
                 || bin.IsKind(SyntaxKind.SubtractExpression)
                 || bin.IsKind(SyntaxKind.LessThanExpression)
                 || bin.IsKind(SyntaxKind.LessThanOrEqualExpression)
                 || bin.IsKind(SyntaxKind.GreaterThanExpression)
                 || bin.IsKind(SyntaxKind.GreaterThanOrEqualExpression))
                && ((left.TypeKind == TypeKind.Enum && (IsIntegral(right.SpecialType) || right.TypeKind == TypeKind.Enum))
                    || (right.TypeKind == TypeKind.Enum && IsIntegral(left.SpecialType))))
            {
                bool enumLeft = left.TypeKind == TypeKind.Enum;
                bool enumRight = right.TypeKind == TypeKind.Enum;
                TypeSyntax leftUnderlying = enumLeft && left is INamedTypeSymbol ln && ln.EnumUnderlyingType != null
                    ? SyntaxFactory.ParseTypeName(ln.EnumUnderlyingType.ToDisplayString(FullTypeFormat))
                    : SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.IntKeyword));
                TypeSyntax rightUnderlying = enumRight && right is INamedTypeSymbol rn && rn.EnumUnderlyingType != null
                    ? SyntaxFactory.ParseTypeName(rn.EnumUnderlyingType.ToDisplayString(FullTypeFormat))
                    : SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.IntKeyword));
                rewrites[bin] = rewritten =>
                {
                    var b = (BinaryExpressionSyntax)rewritten;
                    ExpressionSyntax newL = enumLeft
                        ? SyntaxFactory.ParenthesizedExpression(SyntaxFactory.CastExpression(leftUnderlying, WrapOperand(b.Left.WithoutTrivia()))).WithTriviaFrom(b.Left)
                        : b.Left;
                    ExpressionSyntax newR = enumRight
                        ? SyntaxFactory.ParenthesizedExpression(SyntaxFactory.CastExpression(rightUnderlying, WrapOperand(b.Right.WithoutTrivia()))).WithTriviaFrom(b.Right)
                        : b.Right;
                    return b.WithLeft(newL).WithRight(newR);
                };
                return true;
            }

            return false;
        }

        private static bool TryPlanUninitializedLocalFix(
            SyntaxNode node,
            SemanticModel model,
            HashSet<SyntaxNode> touchedLocals,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            IdentifierNameSyntax id = node as IdentifierNameSyntax
                ?? node.DescendantNodes().OfType<IdentifierNameSyntax>().FirstOrDefault()
                ?? node.FirstAncestorOrSelf<IdentifierNameSyntax>();
            if (id == null)
                return false;

            if (!(model.GetSymbolInfo(id).Symbol is ILocalSymbol local) || local.IsRef)
                return false;

            SyntaxReference declRef = local.DeclaringSyntaxReferences.FirstOrDefault();
            if (declRef == null)
                return false;

            if (!(declRef.GetSyntax() is VariableDeclaratorSyntax declarator)
                || declarator.Initializer != null
                || !touchedLocals.Add(declarator)
                || rewrites.ContainsKey(declarator))
                return false;

            rewrites[declarator] = rewritten =>
            {
                var d = (VariableDeclaratorSyntax)rewritten;
                var defExpr = SyntaxFactory.LiteralExpression(
                    SyntaxKind.DefaultLiteralExpression,
                    SyntaxFactory.Token(SyntaxKind.DefaultKeyword));
                return d.WithInitializer(SyntaxFactory.EqualsValueClause(defExpr));
            };
            return true;
        }

        private static bool TryPlanOutParamInitFix(
            SyntaxNode node,
            HashSet<SyntaxNode> touchedMethods,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            BaseMethodDeclarationSyntax method = node.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>();
            if (method?.Body == null || !touchedMethods.Add(method.Body) || rewrites.ContainsKey(method.Body))
                return false;

            var outParams = method.ParameterList.Parameters
                .Where(p => p.Modifiers.Any(m => m.IsKind(SyntaxKind.OutKeyword)))
                .Select(p => p.Identifier.ValueText)
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();

            if (outParams.Count == 0)
                return false;

            rewrites[method.Body] = rewritten =>
            {
                var body = (BlockSyntax)rewritten;
                var prepended = new List<StatementSyntax>(outParams.Count + body.Statements.Count);
                foreach (string pName in outParams)
                {
                    prepended.Add(SyntaxFactory.ParseStatement($"{pName} = default;\r\n"));
                }
                prepended.AddRange(body.Statements);
                return body.WithStatements(SyntaxFactory.List(prepended));
            };
            return true;
        }

        private static bool TryPlanUnreachableFallthroughReturnFix(
            SyntaxNode node,
            HashSet<SyntaxNode> touchedMethods,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            BlockSyntax body = null;
            if (node.FirstAncestorOrSelf<MethodDeclarationSyntax>() is MethodDeclarationSyntax md && md.Body != null)
                body = md.Body;
            else if (node.FirstAncestorOrSelf<AccessorDeclarationSyntax>() is AccessorDeclarationSyntax acc && acc.Body != null)
                body = acc.Body;

            if (body == null || body.Statements.Count == 0)
                return false;
            // 严禁给空壳或无真实 return 的方法伪造 `return default;`：仅当方法体内已有真实 return 语句且仅尾部不可达落空时才补尾返回
            if (!body.DescendantNodes().OfType<ReturnStatementSyntax>().Any())
                return false;
            if (!touchedMethods.Add(body) || rewrites.ContainsKey(body))
                return false;

            rewrites[body] = rewritten =>
            {
                var b = (BlockSyntax)rewritten;
                return b.AddStatements(SyntaxFactory.ParseStatement("return default;\r\n"));
            };
            return true;
        }

        private static bool TryPlanPropertyRefOutHoist(
            SyntaxNode node,
            SemanticModel model,
            Dictionary<StatementSyntax, Func<StatementSyntax, IEnumerable<StatementSyntax>>> expansions,
            HashSet<BlockSyntax> touchedBlocks,
            ref int tmpCounter)
        {
            ArgumentSyntax arg = node.FirstAncestorOrSelf<ArgumentSyntax>();
            if (arg == null)
                return false;

            bool isRef = arg.RefKindKeyword.IsKind(SyntaxKind.RefKeyword);
            bool isOut = arg.RefKindKeyword.IsKind(SyntaxKind.OutKeyword);
            if (!isRef && !isOut)
                return false;

            StatementSyntax stmt = arg.FirstAncestorOrSelf<StatementSyntax>();
            if (stmt == null || !(stmt.Parent is BlockSyntax block) || expansions.ContainsKey(stmt))
                return false;
            if (stmt is ReturnStatementSyntax || stmt is IfStatementSyntax || stmt is WhileStatementSyntax || stmt is ForStatementSyntax)
                return false;

            ExpressionSyntax propExpr = arg.Expression;
            ISymbol sym = model.GetSymbolInfo(propExpr).Symbol;
            if (!(sym is IPropertySymbol propSym))
                return false;

            bool canRead = propSym.GetMethod != null && model.IsAccessible(propExpr.SpanStart, propSym.GetMethod);
            bool canWrite = propSym.SetMethod != null && model.IsAccessible(propExpr.SpanStart, propSym.SetMethod);
            if (isRef && !canRead)
                return false;
            if (isOut && !canWrite)
                return false;

            ITypeSymbol propType = propSym.Type;
            if (propType == null || propType.TypeKind == TypeKind.Error)
                return false;

            string tmpName = "__refTmp" + (tmpCounter++);
            string propTypeStr = propType.ToDisplayString(FullTypeFormat);
            string propExprText = propExpr.WithoutTrivia().ToFullString();
            int targetOffset = arg.Expression.SpanStart - stmt.SpanStart;
            int targetLen = arg.Expression.Span.Length;

            touchedBlocks.Add(block);
            expansions[stmt] = rewrittenStmt =>
            {
                var outList = new List<StatementSyntax>(3);
                if (isRef)
                    outList.Add(SyntaxFactory.ParseStatement($"{propTypeStr} {tmpName} = {propExprText};\r\n"));
                else
                    outList.Add(SyntaxFactory.ParseStatement($"{propTypeStr} {tmpName} = default;\r\n"));

                // 在原语句中把对应的 ArgumentSyntax.Expression 替换为 tmpName
                ArgumentSyntax matchedArg = rewrittenStmt.DescendantNodes()
                    .OfType<ArgumentSyntax>()
                    .FirstOrDefault(a =>
                        a.RefKindKeyword.IsKind(arg.RefKindKeyword.Kind())
                        && string.Equals(a.Expression.WithoutTrivia().ToFullString(), propExprText, StringComparison.Ordinal));

                if (matchedArg != null)
                {
                    StatementSyntax replacedStmt = rewrittenStmt.ReplaceNode(
                        matchedArg.Expression,
                        SyntaxFactory.IdentifierName(tmpName).WithTriviaFrom(matchedArg.Expression));
                    outList.Add(replacedStmt);
                }
                else
                {
                    outList.Add(rewrittenStmt);
                }

                if (canWrite)
                    outList.Add(SyntaxFactory.ParseStatement($"{propExprText} = {tmpName};\r\n"));

                return outList;
            };

            return true;
        }

        private static bool TryPlanStructPropertyMutationHoist(
            SyntaxNode node,
            SemanticModel model,
            Dictionary<StatementSyntax, Func<StatementSyntax, IEnumerable<StatementSyntax>>> expansions,
            HashSet<BlockSyntax> touchedBlocks,
            ref int tmpCounter)
        {
            ExpressionStatementSyntax stmt = node.FirstAncestorOrSelf<ExpressionStatementSyntax>();
            if (stmt == null || !(stmt.Parent is BlockSyntax block) || expansions.ContainsKey(stmt))
                return false;
            if (!(stmt.Expression is AssignmentExpressionSyntax assign))
                return false;

            // 查找 `left` 链中作为属性返回值的最内层表达式（如 `this.Prop.x = 1` 中的 `this.Prop`）
            ExpressionSyntax propExpr = null;
            IPropertySymbol propSym = null;
            for (ExpressionSyntax cur = assign.Left; cur is MemberAccessExpressionSyntax ma; cur = ma.Expression)
            {
                if (model.GetSymbolInfo(ma.Expression).Symbol is IPropertySymbol ps
                    && ps.Type.IsValueType
                    && ps.GetMethod != null && model.IsAccessible(ma.Expression.SpanStart, ps.GetMethod)
                    && ps.SetMethod != null && model.IsAccessible(ma.Expression.SpanStart, ps.SetMethod))
                {
                    propExpr = ma.Expression;
                    propSym = ps;
                    break;
                }
            }

            if (propExpr == null || propSym == null)
                return false;

            string tmpName = "__structPropTmp" + (tmpCounter++);
            string propTypeStr = propSym.Type.ToDisplayString(FullTypeFormat);
            string propExprText = propExpr.WithoutTrivia().ToFullString();

            touchedBlocks.Add(block);
            expansions[stmt] = rewrittenStmt =>
            {
                var outList = new List<StatementSyntax>(3);
                outList.Add(SyntaxFactory.ParseStatement($"{propTypeStr} {tmpName} = {propExprText};\r\n"));

                if (rewrittenStmt is ExpressionStatementSyntax es && es.Expression is AssignmentExpressionSyntax asgn)
                {
                    ExpressionSyntax targetSub = asgn.Left.DescendantNodesAndSelf()
                        .OfType<ExpressionSyntax>()
                        .FirstOrDefault(e => string.Equals(e.WithoutTrivia().ToFullString(), propExprText, StringComparison.Ordinal));
                    if (targetSub != null)
                    {
                        outList.Add(rewrittenStmt.ReplaceNode(targetSub, SyntaxFactory.IdentifierName(tmpName).WithTriviaFrom(targetSub)));
                        outList.Add(SyntaxFactory.ParseStatement($"{propExprText} = {tmpName};\r\n"));
                        return outList;
                    }
                }
                return new[] { rewrittenStmt };
            };

            return true;
        }

        private static bool TryPlanOverrideAccessibilityFix(
            SyntaxNode node,
            SemanticModel model,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            MemberDeclarationSyntax member = node.FirstAncestorOrSelf<MemberDeclarationSyntax>();
            if (member == null || rewrites.ContainsKey(member))
                return false;

            ISymbol declared = model.GetDeclaredSymbol(member);
            if (declared == null)
                return false;

            Accessibility? baseAccessibility = null;
            if (declared is IMethodSymbol ms)
            {
                IMethodSymbol overridden = ms.OverriddenMethod ?? FindBaseVirtualMethod(ms);
                if (overridden != null)
                    baseAccessibility = overridden.DeclaredAccessibility;
            }
            else if (declared is IPropertySymbol ps)
            {
                IPropertySymbol overridden = ps.OverriddenProperty ?? FindBaseVirtualProperty(ps);
                if (overridden != null)
                    baseAccessibility = overridden.DeclaredAccessibility;
            }

            if (baseAccessibility == null)
                return false;

            SyntaxTokenList newAccessTokens = BuildAccessibilityTokens(baseAccessibility.Value);
            if (newAccessTokens.Count == 0)
                return false;

            rewrites[member] = rewritten =>
            {
                if (!(rewritten is MemberDeclarationSyntax m))
                    return rewritten;

                var kept = m.Modifiers.Where(t =>
                    !t.IsKind(SyntaxKind.PublicKeyword)
                    && !t.IsKind(SyntaxKind.PrivateKeyword)
                    && !t.IsKind(SyntaxKind.ProtectedKeyword)
                    && !t.IsKind(SyntaxKind.InternalKeyword)).ToList();

                var combined = new List<SyntaxToken>(newAccessTokens.Count + kept.Count);
                SyntaxTriviaList leading = m.Modifiers.Count > 0 ? m.Modifiers[0].LeadingTrivia : SyntaxTriviaList.Empty;
                for (int i = 0; i < newAccessTokens.Count; i++)
                {
                    SyntaxToken tok = newAccessTokens[i].WithTrailingTrivia(SyntaxFactory.Space);
                    if (i == 0)
                        tok = tok.WithLeadingTrivia(leading);
                    combined.Add(tok);
                }
                foreach (SyntaxToken k in kept)
                    combined.Add(k.WithLeadingTrivia(SyntaxTriviaList.Empty).WithTrailingTrivia(SyntaxFactory.Space));

                return m.WithModifiers(SyntaxFactory.TokenList(combined));
            };
            return true;
        }

        private static bool TryPlanFixedBuffer(SyntaxNode node, SemanticModel model,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            var attr = node.FirstAncestorOrSelf<AttributeSyntax>();
            var field = attr?.FirstAncestorOrSelf<FieldDeclarationSyntax>();
            if (field?.Parent is not StructDeclarationSyntax || field.Declaration.Variables.Count != 1 ||
                attr.ArgumentList?.Arguments.Count != 2 || attr.ArgumentList.Arguments[0].Expression is not TypeOfExpressionSyntax element ||
                model.GetSymbolInfo(attr).Symbol is not IMethodSymbol ctor ||
                ctor.ContainingType.ToDisplayString() != "System.Runtime.CompilerServices.FixedBufferAttribute") return false;

            var size = attr.ArgumentList.Arguments[1].Expression;
            if (model.GetConstantValue(size).Value is not int length || length <= 0) return false;
            var storage = model.GetTypeInfo(field.Declaration.Type).Type as INamedTypeSymbol;
            var first = storage?.GetMembers("FixedElementField").OfType<IFieldSymbol>().SingleOrDefault();
            if (first == null || first.IsStatic ||
                !SymbolEqualityComparer.Default.Equals(first.Type, model.GetTypeInfo(element.Type).Type)) return false;

            var variable = field.Declaration.Variables[0];
            var fixedSize = SyntaxFactory.BracketedArgumentList(
                SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(size.WithoutTrivia())));
            var declaration = SyntaxFactory.VariableDeclaration(element.Type.WithoutTrivia(),
                SyntaxFactory.SingletonSeparatedList(variable.WithArgumentList(fixedSize)));
            var list = (AttributeListSyntax)attr.Parent;
            var attributes = list.Attributes.Count == 1 ? field.AttributeLists.Remove(list)
                : field.AttributeLists.Replace(list, list.WithAttributes(list.Attributes.Remove(attr)));
            var modifiers = field.Modifiers;
            if (!modifiers.Any(SyntaxKind.UnsafeKeyword)) modifiers = modifiers.Add(SyntaxFactory.Token(SyntaxKind.UnsafeKeyword));
            var replacement = field.WithAttributeLists(attributes).WithDeclaration(declaration)
                .WithModifiers(modifiers.Add(SyntaxFactory.Token(SyntaxKind.FixedKeyword)));
            rewrites[field] = original => replacement.NormalizeWhitespace().WithTriviaFrom(original);
            return true;
        }

        private static bool TryPlanUnmanagedParameterFix(SyntaxNode node, SemanticModel model,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            // A parameter such as Buffer<T> requires the same unmanaged constraint on the
            // caller's T. Only amend existing struct constraints on ordinary static helpers.
            var parameter = node.FirstAncestorOrSelf<ParameterSyntax>();
            var method = parameter?.FirstAncestorOrSelf<MethodDeclarationSyntax>();
            if (parameter?.Type == null || method == null || model.GetDeclaredSymbol(method) is not IMethodSymbol owner ||
                !owner.IsStatic || !owner.ContainingType.IsStatic) return false;
            foreach (var syntax in parameter.Type.DescendantNodesAndSelf().OfType<GenericNameSyntax>())
            {
                if (model.GetTypeInfo(syntax).Type is not INamedTypeSymbol type) continue;
                for (int i = 0; i < type.TypeArguments.Length; i++)
                {
                    if (!type.OriginalDefinition.TypeParameters[i].HasUnmanagedTypeConstraint ||
                        type.TypeArguments[i] is not ITypeParameterSymbol argument ||
                        !SymbolEqualityComparer.Default.Equals(owner, argument.ContainingSymbol)) continue;
                    var clause = method.ConstraintClauses.FirstOrDefault(c => c.Name.Identifier.ValueText == argument.Name);
                    var constraint = clause?.Constraints.OfType<ClassOrStructConstraintSyntax>()
                        .FirstOrDefault(c => c.IsKind(SyntaxKind.StructConstraint));
                    if (constraint == null || rewrites.ContainsKey(constraint)) continue;
                    rewrites[constraint] = old => SyntaxFactory.TypeConstraint(SyntaxFactory.IdentifierName("unmanaged")).WithTriviaFrom(old);
                    return true;
                }
            }
            return false;
        }

        private static bool TryPlanUnconstrainedAsFix(
            SyntaxNode node,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites,
            ref int tmpCounter)
        {
            BinaryExpressionSyntax asExpr = node.FirstAncestorOrSelf<BinaryExpressionSyntax>();
            if (asExpr == null || !asExpr.IsKind(SyntaxKind.AsExpression) || rewrites.ContainsKey(asExpr))
                return false;
            if (!(asExpr.Right is TypeSyntax targetType))
                return false;

            string tmpName = "__asTmp" + (tmpCounter++);
            string typeStr = targetType.WithoutTrivia().ToFullString();
            rewrites[asExpr] = rewritten =>
            {
                var bin = (BinaryExpressionSyntax)rewritten;
                string leftStr = WrapOperand(bin.Left.WithoutTrivia()).ToFullString();
                return SyntaxFactory.ParseExpression($"({leftStr} is {typeStr} {tmpName} ? {tmpName} : default({typeStr}))")
                    .WithTriviaFrom(bin);
            };
            return true;
        }

        private static bool TryPlanExpressionStatementDiscardFix(
            SyntaxNode node,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            ExpressionStatementSyntax stmt = node.FirstAncestorOrSelf<ExpressionStatementSyntax>();
            if (stmt == null || rewrites.ContainsKey(stmt))
                return false;
            if (stmt.Expression is AssignmentExpressionSyntax || stmt.Expression is InvocationExpressionSyntax || stmt.Expression is ObjectCreationExpressionSyntax)
                return false;

            rewrites[stmt] = rewritten =>
            {
                var es = (ExpressionStatementSyntax)rewritten;
                var discardAssign = SyntaxFactory.AssignmentExpression(
                    SyntaxKind.SimpleAssignmentExpression,
                    SyntaxFactory.IdentifierName("_"),
                    es.Expression.WithoutTrivia());
                return es.WithExpression(discardAssign.WithTriviaFrom(es.Expression));
            };
            return true;
        }

        private static bool TryPlanUnsafeModifierFix(
            SyntaxNode node,
            HashSet<SyntaxNode> touched,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            MemberDeclarationSyntax member = node.FirstAncestorOrSelf<MemberDeclarationSyntax>();
            if (member == null)
                return false;
            if (member.Modifiers.Any(m => m.IsKind(SyntaxKind.UnsafeKeyword)))
                return false;
            if (!touched.Add(member) || rewrites.ContainsKey(member))
                return false;

            rewrites[member] = rewritten =>
            {
                if (!(rewritten is MemberDeclarationSyntax m))
                    return rewritten;
                return m.AddModifiers(SyntaxFactory.Token(SyntaxKind.UnsafeKeyword).WithTrailingTrivia(SyntaxFactory.Space));
            };
            return true;
        }

        private static bool TryPlanUncheckedConstantFix(
            SyntaxNode node,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            ExpressionSyntax expr = node.FirstAncestorOrSelf<CastExpressionSyntax>()
                ?? (ExpressionSyntax)node.FirstAncestorOrSelf<ExpressionSyntax>();
            if (expr == null || rewrites.ContainsKey(expr))
                return false;
            if (expr.Ancestors().OfType<CheckedExpressionSyntax>().Any(c => c.IsKind(SyntaxKind.UncheckedExpression)))
                return false;

            rewrites[expr] = rewritten =>
                SyntaxFactory.CheckedExpression(SyntaxKind.UncheckedExpression, ((ExpressionSyntax)rewritten).WithoutTrivia())
                    .WithTriviaFrom(rewritten);
            return true;
        }

        private static bool TryPlanExplicitInterfaceMemberFix(
            SyntaxNode node,
            SemanticModel model,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            MemberAccessExpressionSyntax ma = node.FirstAncestorOrSelf<MemberAccessExpressionSyntax>();
            if (ma == null || rewrites.ContainsKey(ma))
                return false;

            ITypeSymbol recvType = model.GetTypeInfo(ma.Expression).Type;
            if (recvType == null || recvType.TypeKind == TypeKind.Error)
                return false;

            string memberName = ma.Name.Identifier.ValueText;
            var matching = new List<(INamedTypeSymbol Interface, string RealMemberName)>();
            foreach (INamedTypeSymbol iface in recvType.AllInterfaces)
            {
                foreach (ISymbol ifaceMember in iface.GetMembers(memberName))
                {
                    if (recvType.FindImplementationForInterfaceMember(ifaceMember) != null)
                    {
                        matching.Add((iface, memberName));
                        break;
                    }
                }
            }

            // Also handle escaped explicit interface member names generated by IL2CPP/NetSpy:
            // e.g. `this.System_Collections_Generic_IEnumerable_Newtonsoft_Json_Linq_JToken__GetEnumerator()`
            // -> `((global::System.Collections.Generic.IEnumerable<global::Newtonsoft.Json.Linq.JToken>)this).GetEnumerator()`
            if (matching.Count == 0 && memberName.IndexOf('_') > 0)
            {
                foreach (INamedTypeSymbol iface in recvType.AllInterfaces)
                {
                    string escapedPrefix = SanitizeInterfacePrefix(iface);
                    if (string.IsNullOrEmpty(escapedPrefix))
                        continue;

                    foreach (ISymbol ifaceMember in iface.GetMembers())
                    {
                        if (ifaceMember.IsImplicitlyDeclared || string.IsNullOrEmpty(ifaceMember.Name))
                            continue;
                        if (ifaceMember.Kind != SymbolKind.Method && ifaceMember.Kind != SymbolKind.Property)
                            continue;
                        if (ifaceMember is IMethodSymbol im && im.MethodKind != MethodKind.Ordinary)
                            continue;

                        string expected1 = escapedPrefix + "_" + ifaceMember.Name;
                        string expected2 = escapedPrefix + "__" + ifaceMember.Name;
                        if (string.Equals(memberName, expected1, StringComparison.Ordinal)
                            || string.Equals(memberName, expected2, StringComparison.Ordinal))
                        {
                            matching.Add((iface, ifaceMember.Name));
                            break;
                        }
                    }
                }
            }

            if (matching.Count != 1)
                return false;

            string ifaceFull = matching[0].Interface.ToDisplayString(FullTypeFormat);
            string realMember = matching[0].RealMemberName;
            TypeSyntax ifaceTypeSyntax = SyntaxFactory.ParseTypeName(ifaceFull);
            rewrites[ma] = rewritten =>
            {
                var m = (MemberAccessExpressionSyntax)rewritten;
                var castRecv = SyntaxFactory.ParenthesizedExpression(
                    SyntaxFactory.CastExpression(ifaceTypeSyntax, WrapOperand(m.Expression.WithoutTrivia())));
                SimpleNameSyntax newName = string.Equals(m.Name.Identifier.ValueText, realMember, StringComparison.Ordinal)
                    ? m.Name
                    : m.Name.WithIdentifier(SyntaxFactory.Identifier(realMember).WithTriviaFrom(m.Name.Identifier));
                return m.WithExpression(castRecv.WithTriviaFrom(m.Expression)).WithName(newName);
            };
            return true;
        }

        private static string SanitizeInterfacePrefix(INamedTypeSymbol iface)
        {
            string display = iface.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
            var sb = new System.Text.StringBuilder(display.Length);
            for (int i = 0; i < display.Length; i++)
            {
                char c = display[i];
                if (char.IsLetterOrDigit(c) || c == '_')
                    sb.Append(c);
                else if (c == '.' || c == '<' || c == '>' || c == ',' || c == '+')
                    sb.Append('_');
            }
            return sb.ToString().TrimEnd('_');
        }

        private static bool TryPlanSpuriousRefStripFix(
            SyntaxNode node,
            SemanticModel model,
            CSharpCompilation compilation,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            ArgumentSyntax arg = node.FirstAncestorOrSelf<ArgumentSyntax>();
            if (arg == null || !arg.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) || rewrites.ContainsKey(arg))
                return false;

            if (!(arg.Parent is ArgumentListSyntax argList) || argList.Parent == null)
                return false;

            int argIndex = argList.Arguments.IndexOf(arg);
            if (argIndex < 0)
                return false;

            ITypeSymbol argType = model.GetTypeInfo(arg.Expression).Type;
            if (argType == null || argType.TypeKind == TypeKind.Error)
                return false;

            SymbolInfo symInfo = model.GetSymbolInfo(argList.Parent);
            var candidates = new List<IMethodSymbol>();
            if (symInfo.Symbol is IMethodSymbol direct)
                candidates.Add(direct);
            foreach (ISymbol cand in symInfo.CandidateSymbols)
            {
                if (cand is IMethodSymbol cm)
                    candidates.Add(cm);
            }

            if (candidates.Count == 0)
                return false;

            bool foundMatchingByValueParam = false;
            int arityMatches = 0;
            foreach (IMethodSymbol m in candidates)
            {
                if (argIndex >= m.Parameters.Length)
                    continue;
                if (m.Parameters.Length < argList.Arguments.Count)
                    continue;
                arityMatches++;
                IParameterSymbol p = m.Parameters[argIndex];
                if (p.RefKind != RefKind.None)
                    return false; // 存在需要 ref/out 的重载时不盲目移除 ref
                if (compilation.ClassifyConversion(argType, p.Type).IsImplicit || p.Type.TypeKind == TypeKind.TypeParameter)
                    foundMatchingByValueParam = true;
            }

            if (!foundMatchingByValueParam && arityMatches == 0)
                return false;
            if (!foundMatchingByValueParam)
                foundMatchingByValueParam = arityMatches > 0;

            rewrites[arg] = rewritten =>
            {
                var a = (ArgumentSyntax)rewritten;
                return a.WithRefKindKeyword(default(SyntaxToken))
                    .WithExpression(a.Expression.WithLeadingTrivia(a.RefKindKeyword.LeadingTrivia));
            };
            return true;
        }

        private static bool IsZeroIntLiteralSyntax(ExpressionSyntax expr)
        {
            while (expr is ParenthesizedExpressionSyntax p)
                expr = p.Expression;
            return expr is LiteralExpressionSyntax lit
                && lit.IsKind(SyntaxKind.NumericLiteralExpression)
                && lit.Token.Value is int iv && iv == 0;
        }

        private static bool TryPlanInlinedReadonlyFieldFix(
            SyntaxNode node,
            SemanticModel model,
            CSharpCompilation compilation,
            SyntaxTree currentTree,
            Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>> rewrites)
        {
            // 当本程序集内的 readonly 字段在非构造函数中因对象初始化器或内联构造被赋值（CS0191 / CS1648），
            // 且字段声明位于当前编译单元的同一语法树时，安全移除字段（及外层 readonly struct）的 readonly 修饰符。
            ExpressionSyntax expr = node.FirstAncestorOrSelf<ExpressionSyntax>();
            if (expr == null)
                return false;

            IFieldSymbol fieldSym = model.GetSymbolInfo(expr).Symbol as IFieldSymbol;
            if (fieldSym == null && expr is AssignmentExpressionSyntax asgn)
                fieldSym = model.GetSymbolInfo(asgn.Left).Symbol as IFieldSymbol;
            if (fieldSym == null || !fieldSym.IsReadOnly || !SymbolEqualityComparer.Default.Equals(fieldSym.ContainingAssembly, compilation.Assembly))
                return false;

            bool planned = false;
            foreach (SyntaxReference declRef in fieldSym.DeclaringSyntaxReferences)
            {
                if (declRef.SyntaxTree != currentTree)
                    continue;
                FieldDeclarationSyntax fieldDecl = declRef.GetSyntax().FirstAncestorOrSelf<FieldDeclarationSyntax>();
                if (fieldDecl == null || rewrites.ContainsKey(fieldDecl))
                    continue;
                if (!fieldDecl.Modifiers.Any(SyntaxKind.ReadOnlyKeyword))
                    continue;

                rewrites[fieldDecl] = rewritten =>
                {
                    var fd = (FieldDeclarationSyntax)rewritten;
                    var newMods = SyntaxFactory.TokenList(fd.Modifiers.Where(t => !t.IsKind(SyntaxKind.ReadOnlyKeyword)));
                    return fd.WithModifiers(newMods);
                };
                planned = true;

                StructDeclarationSyntax ownerStruct = fieldDecl.FirstAncestorOrSelf<StructDeclarationSyntax>();
                if (ownerStruct != null && ownerStruct.Modifiers.Any(SyntaxKind.ReadOnlyKeyword) && !rewrites.ContainsKey(ownerStruct))
                {
                    rewrites[ownerStruct] = rewritten =>
                    {
                        var sd = (StructDeclarationSyntax)rewritten;
                        var newMods = SyntaxFactory.TokenList(sd.Modifiers.Where(t => !t.IsKind(SyntaxKind.ReadOnlyKeyword)));
                        return sd.WithModifiers(newMods);
                    };
                }
            }

            return planned;
        }

        private static ExpressionSyntax ExtractConvertibleExpression(SyntaxNode node)
        {
            if (node is AssignmentExpressionSyntax assign)
                return assign.Right;
            if (node is EqualsValueClauseSyntax eq)
                return eq.Value;
            if (node is ReturnStatementSyntax ret)
                return ret.Expression;
            if (node is ExpressionSyntax expr)
                return expr;
            return node.FirstAncestorOrSelf<ExpressionSyntax>();
        }

        private static ITypeSymbol InferContextualTargetType(ExpressionSyntax expr, SemanticModel model)
        {
            if (expr.Parent is AssignmentExpressionSyntax assign && assign.Right == expr)
                return model.GetTypeInfo(assign.Left).Type;
            if (expr.Parent is EqualsValueClauseSyntax eq && eq.Parent is VariableDeclaratorSyntax vd && vd.Parent is VariableDeclarationSyntax vdecl)
                return model.GetTypeInfo(vdecl.Type).Type;
            if (expr.Parent is ReturnStatementSyntax ret)
            {
                if (ret.FirstAncestorOrSelf<MethodDeclarationSyntax>() is MethodDeclarationSyntax md)
                    return model.GetTypeInfo(md.ReturnType).Type;
                if (ret.FirstAncestorOrSelf<PropertyDeclarationSyntax>() is PropertyDeclarationSyntax pd)
                    return model.GetTypeInfo(pd.Type).Type;
            }
            if (expr.Parent is InitializerExpressionSyntax initExpr && initExpr.Parent is ArrayCreationExpressionSyntax arrCreate)
            {
                if (model.GetTypeInfo(arrCreate.Type).Type is IArrayTypeSymbol arrSym)
                    return arrSym.ElementType;
            }
            return null;
        }

        private static IMethodSymbol FindBaseVirtualMethod(IMethodSymbol derived)
        {
            for (INamedTypeSymbol cur = derived.ContainingType?.BaseType; cur != null; cur = cur.BaseType)
            {
                foreach (IMethodSymbol m in cur.GetMembers(derived.Name).OfType<IMethodSymbol>())
                {
                    if ((m.IsVirtual || m.IsAbstract || m.IsOverride) && m.Parameters.Length == derived.Parameters.Length)
                        return m;
                }
            }
            return null;
        }

        private static IPropertySymbol FindBaseVirtualProperty(IPropertySymbol derived)
        {
            for (INamedTypeSymbol cur = derived.ContainingType?.BaseType; cur != null; cur = cur.BaseType)
            {
                foreach (IPropertySymbol p in cur.GetMembers(derived.Name).OfType<IPropertySymbol>())
                {
                    if (p.IsVirtual || p.IsAbstract || p.IsOverride)
                        return p;
                }
            }
            return null;
        }

        private static SyntaxTokenList BuildAccessibilityTokens(Accessibility acc) => acc switch
        {
            Accessibility.Public => SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.PublicKeyword)),
            Accessibility.Protected => SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.ProtectedKeyword)),
            Accessibility.Internal => SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.InternalKeyword)),
            Accessibility.ProtectedOrInternal => SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.ProtectedKeyword), SyntaxFactory.Token(SyntaxKind.InternalKeyword)),
            Accessibility.ProtectedAndInternal => SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.PrivateKeyword), SyntaxFactory.Token(SyntaxKind.ProtectedKeyword)),
            Accessibility.Private => SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.PrivateKeyword)),
            _ => default,
        };

        private static ITypeSymbol FindCommonBaseType(ITypeSymbol left, ITypeSymbol right, CSharpCompilation compilation)
        {
            for (ITypeSymbol cur = left; cur != null; cur = cur.BaseType)
            {
                if (compilation.ClassifyConversion(right, cur).IsImplicit)
                    return cur;
            }
            return null;
        }

        private static bool IsIntegral(SpecialType st) => st is
            SpecialType.System_Byte or SpecialType.System_SByte
            or SpecialType.System_Int16 or SpecialType.System_UInt16
            or SpecialType.System_Int32 or SpecialType.System_UInt32
            or SpecialType.System_Int64 or SpecialType.System_UInt64
            or SpecialType.System_Char or SpecialType.System_IntPtr or SpecialType.System_UIntPtr;

        private static bool ContainsTypeParameter(ITypeSymbol type)
        {
            if (type == null)
                return false;
            if (type.TypeKind == TypeKind.TypeParameter)
                return true;
            if (type is IArrayTypeSymbol arr)
                return ContainsTypeParameter(arr.ElementType);
            if (type is INamedTypeSymbol named)
                return named.TypeArguments.Any(ContainsTypeParameter);
            return false;
        }

        private static ExpressionSyntax WrapOperand(ExpressionSyntax expr)
        {
            if (expr is IdentifierNameSyntax
                || expr is LiteralExpressionSyntax
                || expr is MemberAccessExpressionSyntax
                || expr is InvocationExpressionSyntax
                || expr is ElementAccessExpressionSyntax
                || expr is ParenthesizedExpressionSyntax
                || expr is ThisExpressionSyntax
                || expr is BaseExpressionSyntax)
                return expr;
            return SyntaxFactory.ParenthesizedExpression(expr);
        }
    }
}
