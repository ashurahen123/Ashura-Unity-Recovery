using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using ICSharpCode.Decompiler.Ast;
using ICSharpCode.NRefactory.CSharp;

namespace NetSpyAdapter.Transforms
{
    /// <summary>
    /// Cleans up IL2CPP constructor calls that NetSpy did not convert into constructor initializers
    /// (e.g. `base._ctor(...)`, `this._ctor(...)`, and orphaned `((object)x)._ctor()` calls).
    /// Also inlines pure prefix local initializers (e.g. `var t = typeof(X); base._ctor(t);`)
    /// so parameterized base/this constructor chains promote cleanly to `: base(...)` / `: this(...)`.
    /// </summary>
    internal sealed class ConstructorChainTransform : DepthFirstAstVisitor
    {
        public override void VisitConstructorDeclaration(ConstructorDeclaration ctor)
        {
            base.VisitConstructorDeclaration(ctor);
            if (ctor.Body == null || ctor.Body.IsNull)
                return;

            RestoreReadonlyReceiver(ctor);
            var statements = ctor.Body.Statements.ToList();
            for (int i = 0; i < statements.Count; i++)
            {
                if (!TryMatchCtorCall(statements[i], out var inv, out var isBase, out var isThis))
                    continue;

                if (ctor.Initializer.IsNull && (isBase || isThis)
                    && TryBuildPromotedArguments(inv, statements, i, out var promotedArgs, out var usedPrefixStmts))
                {
                    if (!(isBase && promotedArgs.Count == 0))
                    {
                        var init = new ConstructorInitializer
                        {
                            ConstructorInitializerType = isBase
                                ? ConstructorInitializerType.Base
                                : ConstructorInitializerType.This
                        };
                        foreach (var arg in promotedArgs)
                            init.Arguments.Add(arg);
                        ctor.Initializer = init;
                    }

                    statements[i].Remove();

                    // Remove prefix local declarations that were only used to feed the promoted ctor call.
                    if (usedPrefixStmts.Count > 0)
                    {
                        var usedSet = new HashSet<Statement>(usedPrefixStmts);
                        var remainingIds = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var id in ctor.Body.Descendants.OfType<IdentifierExpression>())
                        {
                            if (!IsInsideAny(id, usedSet))
                                remainingIds.Add(id.Identifier);
                        }

                        for (int p = usedPrefixStmts.Count - 1; p >= 0; p--)
                        {
                            var prefixStmt = usedPrefixStmts[p];
                            if (prefixStmt.Parent == null)
                                continue;
                            if (prefixStmt is VariableDeclarationStatement vds
                                && vds.Variables.Count == 1
                                && !remainingIds.Contains(vds.Variables.FirstOrNullObject().Name))
                            {
                                prefixStmt.Remove();
                            }
                        }
                    }

                    continue;
                }

                // Parameterless base._ctor() inside a constructor body is redundant with C#'s implicit
                // base() call and never compiles as a method call -> drop it safely.
                if (isBase && inv.Arguments.Count == 0)
                {
                    statements[i].Remove();
                }
            }
        }

        // IL permits storing a readonly field through a register containing this.
        // Preserve the null-receiver failure when reconstructing a conditional register alias.
        private static void RestoreReadonlyReceiver(ConstructorDeclaration ctor)
        {
            var allNames = ctor.Body.Descendants.OfType<IdentifierExpression>().ToLookup(id => id.Identifier);
            foreach (var declaration in ctor.Body.Descendants.OfType<VariableDeclarationStatement>().ToList())
            {
                if (declaration.Variables.Count != 1) continue;
                var variable = declaration.Variables.First();
                if (!(variable.Initializer is DefaultValueExpression) || allNames[variable.Name].Count() != 3)
                    continue;
                IdentifierExpression receiver = null;
                bool fromThis = false, fromNull = false;
                foreach (var id in allNames[variable.Name])
                {
                    if (id.Parent is AssignmentExpression write && write.Left == id && write.Operator == AssignmentOperatorType.Assign)
                    {
                        fromThis |= write.Right is ThisReferenceExpression;
                        fromNull |= write.Right is NullReferenceExpression;
                    }
                    else if (id.Parent is MemberReferenceExpression member && member.Target == id
                        && member.Parent is AssignmentExpression store && store.Left == member && store.Operator == AssignmentOperatorType.Assign
                        && store.Right is IdentifierExpression argument && ctor.Parameters.Any(p => p.Name == argument.Identifier)
                        && store.Parent is ExpressionStatement && store.Parent.Parent is BlockStatement
                        && member.Annotation<IField>()?.ResolveFieldDef() is FieldDef field && field.IsInitOnly
                        && field.DeclaringType == ctor.Annotation<IMethod>()?.DeclaringType)
                        receiver = id;
                }
                if (!fromThis || !fromNull || receiver == null) continue;
                var statement = (ExpressionStatement)receiver.Parent.Parent.Parent;
                var check = new BinaryOperatorExpression(new CastExpression(new PrimitiveType("object"), receiver.Clone()),
                    BinaryOperatorType.Equality, new NullReferenceExpression());
                var system = new MemberType(new SimpleType("global"), "System") { IsDoubleColon = true };
                var exception = new ObjectCreateExpression(new MemberType(system, "NullReferenceException"));
                ((BlockStatement)statement.Parent).InsertChildBefore(statement, new IfElseStatement(check, new ThrowStatement(exception)), BlockStatement.StatementRole);
                receiver.ReplaceWith(new ThisReferenceExpression());
            }
        }

        public override void VisitExpressionStatement(ExpressionStatement stmt)
        {
            base.VisitExpressionStatement(stmt);
            if (stmt.Parent == null)
                return;

            // Remove orphaned `((object)x)._ctor();` or explicit `Object..ctor` calls left in regular methods.
            if (stmt.Expression is InvocationExpression inv
                && inv.Target is MemberReferenceExpression mre
                && (mre.MemberName == "_ctor" || mre.MemberName == ".ctor")
                && inv.Arguments.Count == 0)
            {
                var method = inv.Annotation<IMethod>() ?? mre.Annotation<IMethod>();
                bool isObjectCtor = method?.DeclaringType?.FullName == "System.Object";
                bool isCastToObject = AstTypeHelper.UnwrapParentheses(mre.Target) is CastExpression cast
                    && (cast.Type.ToString() == "object" || cast.Type.ToString() == "global::System.Object");

                if (isObjectCtor || isCastToObject)
                {
                    RemoveStatementSafely(stmt);
                }
            }
        }

        private static bool TryMatchCtorCall(Statement stmt, out InvocationExpression inv, out bool isBase, out bool isThis)
        {
            inv = null;
            isBase = false;
            isThis = false;

            if (!(stmt is ExpressionStatement es))
                return false;
            if (!(es.Expression is InvocationExpression invocation))
                return false;
            if (!(invocation.Target is MemberReferenceExpression mre))
                return false;
            if (mre.MemberName != "_ctor" && mre.MemberName != ".ctor")
                return false;

            if (mre.Target is BaseReferenceExpression)
            {
                inv = invocation;
                isBase = true;
                return true;
            }
            if (mre.Target is ThisReferenceExpression)
            {
                inv = invocation;
                isThis = true;
                return true;
            }
            return false;
        }

        private static bool TryBuildPromotedArguments(
            InvocationExpression inv,
            List<Statement> statements,
            int callIndex,
            out List<Expression> promotedArgs,
            out List<Statement> usedPrefixStmts)
        {
            promotedArgs = new List<Expression>();
            usedPrefixStmts = new List<Statement>();

            if (inv.Arguments.Count == 0)
                return true;

            var declaredLocals = new HashSet<string>(StringComparer.Ordinal);
            var localInits = new Dictionary<string, (Expression Expr, Statement Stmt)>(StringComparer.Ordinal);
            var mutatedLocals = new HashSet<string>(StringComparer.Ordinal);

            for (int j = 0; j < callIndex; j++)
            {
                var st = statements[j];
                if (st is VariableDeclarationStatement vds && vds.Variables.Count == 1)
                {
                    var vi = vds.Variables.FirstOrNullObject();
                    if (!string.IsNullOrEmpty(vi.Name))
                    {
                        declaredLocals.Add(vi.Name);
                        if (!vi.Initializer.IsNull && !ReferencesThisOrBase(vi.Initializer))
                            localInits[vi.Name] = (vi.Initializer, st);
                    }
                    continue;
                }

                foreach (var v in st.DescendantsAndSelf.OfType<VariableInitializer>())
                {
                    if (!string.IsNullOrEmpty(v.Name))
                        declaredLocals.Add(v.Name);
                }
                foreach (var assign in st.DescendantsAndSelf.OfType<AssignmentExpression>())
                {
                    if (assign.Left is IdentifierExpression lhsId)
                        mutatedLocals.Add(lhsId.Identifier);
                }
            }

            var usedStmtSet = new HashSet<Statement>();
            foreach (var rawArg in inv.Arguments)
            {
                var inlined = TryInlineLocals(rawArg.Clone(), declaredLocals, localInits, mutatedLocals, usedStmtSet, 0);
                if (inlined == null || ReferencesThisOrBase(inlined))
                    return false;
                promotedArgs.Add(inlined);
            }

            usedPrefixStmts.AddRange(usedStmtSet);
            return true;
        }

        private static Expression TryInlineLocals(
            Expression expr,
            HashSet<string> declaredLocals,
            Dictionary<string, (Expression Expr, Statement Stmt)> localInits,
            HashSet<string> mutatedLocals,
            HashSet<Statement> usedStmts,
            int depth)
        {
            if (depth > 6)
                return null;

            if (expr is IdentifierExpression rootId)
            {
                if (!declaredLocals.Contains(rootId.Identifier))
                    return expr;
                if (mutatedLocals.Contains(rootId.Identifier) || !localInits.TryGetValue(rootId.Identifier, out var info))
                    return null;

                usedStmts.Add(info.Stmt);
                return TryInlineLocals(info.Expr.Clone(), declaredLocals, localInits, mutatedLocals, usedStmts, depth + 1);
            }

            foreach (var id in expr.Descendants.OfType<IdentifierExpression>().ToList())
            {
                if (id.Parent == null || !declaredLocals.Contains(id.Identifier))
                    continue;
                if (mutatedLocals.Contains(id.Identifier) || !localInits.TryGetValue(id.Identifier, out var info))
                    return null;

                usedStmts.Add(info.Stmt);
                var replacement = TryInlineLocals(info.Expr.Clone(), declaredLocals, localInits, mutatedLocals, usedStmts, depth + 1);
                if (replacement == null)
                    return null;
                id.ReplaceWith(replacement);
            }

            return expr;
        }

        private static bool ReferencesThisOrBase(AstNode node)
        {
            return node.DescendantsAndSelf.Any(n => n is ThisReferenceExpression || n is BaseReferenceExpression);
        }

        private static bool IsInsideAny(AstNode node, HashSet<Statement> ancestors)
        {
            for (var cur = node; cur != null; cur = cur.Parent)
            {
                if (cur is Statement s && ancestors.Contains(s))
                    return true;
            }
            return false;
        }

        private static void RemoveStatementSafely(Statement stmt)
        {
            if (stmt.Parent is BlockStatement || stmt.Parent is SwitchSection)
                stmt.Remove();
            else
                stmt.ReplaceWith(new EmptyStatement());
        }
    }
}
