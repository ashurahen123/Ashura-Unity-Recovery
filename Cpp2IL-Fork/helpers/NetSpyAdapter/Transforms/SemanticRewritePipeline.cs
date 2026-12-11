using System;
using System.Collections.Generic;
using System.Text;
using dnlib.DotNet;
using ICSharpCode.Decompiler;
using ICSharpCode.NRefactory.CSharp;

namespace NetSpyAdapter.Transforms
{
    /// <summary>
    /// 跨同一 ModuleDef 内所有类型共享的语义反写缓存上下文（避免重复执行解密 .cctor 和重复扫描属性体）。
    /// </summary>
    public sealed class SemanticModuleContext
    {
        public HashSet<string> EscapedSpecialNamespaces { get; }
        public ObfuscatedStringEvaluator StringEvaluator { get; }
        public BackingFieldPropertyResolver BackingFieldResolver { get; }
        public CrossTypeInlinedMemberSet CrossTypeInlinedMembers { get; }

        public SemanticModuleContext(ModuleDef module)
        {
            EscapedSpecialNamespaces = SemanticRewritePipeline.CollectEscapedSpecialNamespaces(module);
            StringEvaluator = new ObfuscatedStringEvaluator();
            BackingFieldResolver = new BackingFieldPropertyResolver();
            CrossTypeInlinedMembers = CrossTypeInlinedMemberSet.Build(module, BackingFieldResolver);
        }
    }

    /// <summary>
    /// Modular C# AST semantic rewrite and legalisation pipeline executed right after NetSpy's
    /// built-in transformations and before C# code generation.
    /// Toggle with env var `CPP2IL_SEMANTIC_AST=0` for clean A/B benchmarking.
    /// </summary>
    public static class SemanticRewritePipeline
    {
        private static readonly bool Enabled = Environment.GetEnvironmentVariable("CPP2IL_SEMANTIC_AST") != "0";

        public static SemanticModuleContext CreateModuleContext(ModuleDef module)
        {
            return new SemanticModuleContext(module);
        }

        public static HashSet<string> CollectEscapedSpecialNamespaces(ModuleDef module)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            if (module == null)
                return result;

            foreach (var type in module.Types)
            {
                string ns = type?.Namespace?.String;
                if (string.IsNullOrEmpty(ns))
                    continue;

                if (ContainsIllegalNamespaceChar(ns))
                {
                    result.Add(ns);
                    result.Add(EscapeNamespace(ns));
                }
            }

            return result;
        }

        public static void Run(
            SyntaxTree syntaxTree,
            ModuleDef module,
            TypeDef type,
            DecompilerSettings settings,
            HashSet<string> escapedSpecialNamespaces = null,
            SemanticModuleContext moduleContext = null)
        {
            if (!Enabled || syntaxTree == null)
                return;

            bool fullyQualify = settings?.FullyQualifyAllTypes ?? true;
            var escapedNs = moduleContext?.EscapedSpecialNamespaces ?? escapedSpecialNamespaces;
            var stringEvaluator = moduleContext?.StringEvaluator ?? new ObfuscatedStringEvaluator();
            var backingResolver = moduleContext?.BackingFieldResolver ?? new BackingFieldPropertyResolver();
            var crossTypeInlined = moduleContext?.CrossTypeInlinedMembers;

            syntaxTree.AcceptVisitor(new ObfuscatedStringEvaluationTransform(stringEvaluator, type));
            syntaxTree.AcceptVisitor(new UnityAndBclInternalsTransform(module, type));
            syntaxTree.AcceptVisitor(new BackingFieldToPropertyTransform(module, type, fullyQualify, backingResolver, crossTypeInlined));
            syntaxTree.AcceptVisitor(new CollectionAndFrameworkInliningTransform(module, type, fullyQualify));
            syntaxTree.AcceptVisitor(new ConstructorChainTransform());
            syntaxTree.AcceptVisitor(new BooleanAndComparisonTransform(module, type, fullyQualify));
            syntaxTree.AcceptVisitor(new SimdAndVectorReconstructionTransform(module, type, fullyQualify));
            syntaxTree.AcceptVisitor(new CompilabilityAndAttributeCleanupTransform(module, fullyQualify, escapedNs));
            syntaxTree.AcceptVisitor(new GotoAndControlFlowCleanupTransform());
            syntaxTree.AcceptVisitor(new StaticArrayInitializerTransform(module, type, fullyQualify));
            syntaxTree.AcceptVisitor(new DiagnosticAnnotationTransform());
        }

        private static bool ContainsIllegalNamespaceChar(string ns)
        {
            for (int i = 0; i < ns.Length; i++)
            {
                char c = ns[i];
                if (c == '<' || c == '>' || c == '{' || c == '}' || c == '-' || c == '$' || c == ' ')
                    return true;
            }
            return false;
        }

        private static string EscapeNamespace(string ns)
        {
            var sb = new StringBuilder(ns.Length);
            for (int i = 0; i < ns.Length; i++)
            {
                char c = ns[i];
                if (char.IsLetterOrDigit(c) || c == '_' || c == '.')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            return sb.ToString();
        }
    }
}
