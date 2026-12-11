using System;
using System.Collections.Generic;
using System.Linq;
using ICSharpCode.Decompiler.Ast;
using ICSharpCode.NRefactory.CSharp;

namespace NetSpyAdapter.Transforms
{
    /// <summary>
    /// Cleans up redundant control-flow artifacts emitted by IL decompilation (inspired by Cpp2CS GotoCleanup):
    /// - Removes fallthrough `goto L;` immediately followed by `L:`.
    /// - Removes trivial `if (pureCond) { goto L; } L:` branches.
    /// - Flips `if (cond) { } else { body }` into `if (!cond) { body }`.
    /// - Removes unreferenced labels after goto cleanup.
    /// Runs to a bounded fixpoint per method/constructor/accessor body.
    /// </summary>
    internal sealed class GotoAndControlFlowCleanupTransform : DepthFirstAstVisitor
    {
        public override void VisitMethodDeclaration(MethodDeclaration methodDeclaration)
        {
            CleanBody(methodDeclaration.Body);
            base.VisitMethodDeclaration(methodDeclaration);
        }

        public override void VisitConstructorDeclaration(ConstructorDeclaration constructorDeclaration)
        {
            CleanBody(constructorDeclaration.Body);
            base.VisitConstructorDeclaration(constructorDeclaration);
        }

        public override void VisitAccessor(Accessor accessor)
        {
            CleanBody(accessor.Body);
            base.VisitAccessor(accessor);
        }

        private static void CleanBody(BlockStatement body)
        {
            if (body == null || body.IsNull)
                return;

            for (int iter = 0; iter < 5; iter++)
            {
                bool changed = false;
                changed |= PruneRedundantNullCheckGotos(body);
                changed |= LiftSharedLoopExit(body);
                changed |= InlineExclusiveCatchTail(body);
                changed |= InlineOutOfScopeTerminalGotos(body);
                changed |= CleanBlock(body);
                changed |= RemoveUnusedLabelsAndDeadThrowBlocks(body);
                if (!changed)
                    break;
            }
        }

        // An emitted catch may consist of a jump to a private handler block at
        // the end of the loop. Restore that code inside the catch if it can
        // only be reached from this clause and rejoins immediately after try.
        private static bool InlineExclusiveCatchTail(BlockStatement method)
        {
            foreach (var statement in method.Descendants.OfType<TryCatchStatement>())
            {
                if (!statement.FinallyBlock.IsNull || statement.CatchClauses.Count != 1 ||
                    !(statement.Parent is BlockStatement parent)) continue;
                var clause = statement.CatchClauses.Single();
                if (clause.Body.Statements.Count != 1 || !(clause.Body.Statements.Single() is GotoStatement jump)) continue;
                var siblings = parent.Statements.ToList();
                int position = siblings.IndexOf(statement);
                if (position + 1 >= siblings.Count || !(siblings[position + 1] is LabelStatement continuation)) continue;
                int entry = siblings.FindIndex(position + 2, s => s is LabelStatement l && l.Label == jump.Label);
                if (entry < 0 || method.Descendants.OfType<GotoStatement>().Count(g => g.Label == jump.Label) != 1) continue;
                var previous = siblings[entry - 1];
                if (!(previous is GotoStatement || previous is ContinueStatement || previous is BreakStatement ||
                    previous is ReturnStatement || previous is ThrowStatement)) continue;
                int end = entry + 1;
                while (end < siblings.Count && (siblings[end] is ExpressionStatement || siblings[end] is VariableDeclarationStatement)) end++;
                if (end == entry + 1 || end >= siblings.Count || !(siblings[end] is GotoStatement back) || back.Label != continuation.Label) continue;
                var sequence = siblings.Skip(entry + 1).Take(end - entry - 1).ToList();
                var nodes = new HashSet<AstNode>(sequence.SelectMany(s => s.DescendantsAndSelf));
                if (nodes.Any(n => n is LambdaExpression || n is AnonymousMethodExpression || n is UnaryOperatorExpression unary && unary.Operator == UnaryOperatorType.Await)) continue;
                var locals = new HashSet<string>(nodes.OfType<VariableInitializer>().Select(v => v.Name));
                if (method.Descendants.OfType<IdentifierExpression>().Any(id => !nodes.Contains(id) && locals.Contains(id.Identifier))) continue;
                // Declarations between try and the old target cannot be used from the catch.
                var later = new HashSet<string>(siblings.Skip(position + 1).Take(entry - position - 1)
                    .SelectMany(s => s.DescendantsAndSelf).OfType<VariableInitializer>().Select(v => v.Name));
                if (nodes.OfType<IdentifierExpression>().Any(id => later.Contains(id.Identifier))) continue;
                if (!string.IsNullOrEmpty(clause.VariableName) && (locals.Contains(clause.VariableName) ||
                    nodes.OfType<IdentifierExpression>().Any(id => id.Identifier == clause.VariableName))) continue;
                jump.Remove();
                foreach (var item in sequence)
                {
                    item.Remove();
                    clause.Body.Statements.Add(item);
                }
                siblings[entry].Remove();
                back.Remove();
                if (previous is GotoStatement dead && entry >= 2 &&
                    (siblings[entry - 2] is ContinueStatement || siblings[entry - 2] is BreakStatement ||
                     siblings[entry - 2] is ReturnStatement || siblings[entry - 2] is ThrowStatement))
                    dead.Remove();
                return true;
            }
            return false;
        }
        // When both loop exhaustion and the last iteration enter the same return block,
        // place that block after the loop. The former fallthrough inside the loop becomes break.
        private static bool LiftSharedLoopExit(BlockStatement body)
        {
            foreach (var loop in body.Descendants.OfType<WhileStatement>().ToList())
            {
                if (!(loop.Parent is BlockStatement outer) || !(loop.EmbeddedStatement is BlockStatement inner)
                    || !(outer.Statements.SkipWhile(s => s != loop).Skip(1).FirstOrDefault() is GotoStatement jump))
                    continue;
                var statements = inner.Statements.ToList();
                int index = statements.FindIndex(s => s is LabelStatement l && l.Label == jump.Label);
                if (index < 0 || !(statements.Last() is ReturnStatement))
                    continue;
                var tail = statements.Skip(index + 1).ToList();
                var nodes = tail.SelectMany(s => s.DescendantsAndSelf).ToList();
                if (nodes.Any(n => n is GotoStatement || n is LabelStatement || n is BreakStatement
                    || n is ContinueStatement || n is VariableDeclarationStatement || n is LambdaExpression
                    || n is AnonymousMethodExpression || n is TryCatchStatement))
                    continue;
                var loopLocals = new HashSet<string>(inner.Descendants.OfType<VariableInitializer>().Select(v => v.Name));
                if (nodes.OfType<IdentifierExpression>().Any(id => loopLocals.Contains(id.Identifier)))
                    continue;
                foreach (var s in statements.Skip(index))
                {
                    s.Remove();
                    outer.InsertChildBefore(jump, s, BlockStatement.StatementRole);
                }
                inner.Statements.Add(new BreakStatement());
                jump.Remove();
                return true;
            }
            return false;
        }

        /// <summary>
        /// 修复 ILSpy/NetSpy 块结构化造成的 CS0159 跨作用域悬空 goto（例如 `if (a == null) { IL_0896: throw new NullReferenceException(); } ... goto IL_0896;`）：
        /// 当某 `goto L;` 指向的标签 `L:` 位于不可达的子块作用域内（不在 `goto` 的祖先块中），
        /// 且 `L:` 后是一段纯终结语句序列（`throw ...;` 或 `return ...;`），原地内联克隆该终结序列，语义 100% 等价且彻底消除 CS0159。
        /// </summary>
        private static bool InlineOutOfScopeTerminalGotos(BlockStatement body)
        {
            var labelNodes = new Dictionary<string, (LabelStatement Label, BlockStatement Block, int Index)>(StringComparer.Ordinal);
            foreach (BlockStatement block in body.DescendantsAndSelf.OfType<BlockStatement>())
            {
                var stmts = block.Statements.ToList();
                for (int i = 0; i < stmts.Count; i++)
                {
                    if (stmts[i] is LabelStatement ls && !string.IsNullOrEmpty(ls.Label) && !labelNodes.ContainsKey(ls.Label))
                        labelNodes[ls.Label] = (ls, block, i);
                }
            }

            if (labelNodes.Count == 0)
                return false;

            bool changed = false;
            foreach (GotoStatement go in body.Descendants.OfType<GotoStatement>().ToList())
            {
                if (go.Parent == null || string.IsNullOrEmpty(go.Label))
                    continue;
                if (!labelNodes.TryGetValue(go.Label, out var target))
                    continue;

                // C# 作用域规则：goto 仅可跳转到与其共享同一封闭块（或外层祖先块）内的标签，不可跳入嵌套子块或跨兄弟块
                if (IsLabelInScopeOfGoto(go, target.Block))
                    continue;

                var terminalSeq = ExtractPureTerminalSequence(target.Block, target.Index + 1, labelNodes, depth: 0);
                if (terminalSeq == null || terminalSeq.Count == 0)
                    continue;

                if (terminalSeq.Count == 1)
                {
                    go.ReplaceWith(terminalSeq[0].Clone());
                    changed = true;
                }
                else if (go.Parent is BlockStatement goBlock)
                {
                    foreach (Statement ts in terminalSeq)
                        goBlock.InsertChildBefore(go, ts.Clone(), BlockStatement.StatementRole);
                    go.Remove();
                    changed = true;
                }
                else
                {
                    var wrapped = new BlockStatement();
                    foreach (Statement ts in terminalSeq)
                        wrapped.Statements.Add(ts.Clone());
                    go.ReplaceWith(wrapped);
                    changed = true;
                }
            }

            return changed;
        }

        private static bool IsLabelInScopeOfGoto(GotoStatement go, BlockStatement labelBlock)
        {
            for (AstNode cur = go.Parent; cur != null; cur = cur.Parent)
            {
                if (ReferenceEquals(cur, labelBlock))
                    return true;
                // 不能从 finally 块跳出
                if (cur is TryCatchStatement tcs && ReferenceEquals(tcs.FinallyBlock, cur))
                    return false;
            }
            return false;
        }

        private static List<Statement> ExtractPureTerminalSequence(
            BlockStatement block,
            int startIndex,
            Dictionary<string, (LabelStatement Label, BlockStatement Block, int Index)> allLabels,
            int depth)
        {
            if (depth > 3)
                return null;

            var stmts = block.Statements.ToList();
            var collected = new List<Statement>();
            int limit = Math.Min(stmts.Count, startIndex + 4);

            for (int i = startIndex; i < limit; i++)
            {
                Statement s = stmts[i];
                if (s is LabelStatement)
                    continue;

                if (s is ThrowStatement)
                {
                    collected.Add(s);
                    return collected;
                }

                if (s is ReturnStatement ret)
                {
                    if (ret.Expression.IsNull || IsSideEffectFreeExpression(ret.Expression))
                    {
                        collected.Add(s);
                        return collected;
                    }
                    return null;
                }

                if (s is GotoStatement chained && collected.Count == 0 && allLabels.TryGetValue(chained.Label, out var nextTarget))
                {
                    return ExtractPureTerminalSequence(nextTarget.Block, nextTarget.Index + 1, allLabels, depth + 1);
                }

                // 允许终结 throw 之前构造临时异常局部变量（如 `NullReferenceException ex = new NullReferenceException(); throw ex;`）
                if (s is VariableDeclarationStatement vds && vds.Variables.Count == 1)
                {
                    VariableInitializer vi = vds.Variables.FirstOrNullObject();
                    if (vi != null && vi.Initializer is ObjectCreateExpression)
                    {
                        collected.Add(s);
                        continue;
                    }
                }
                if (s is ExpressionStatement es && es.Expression is AssignmentExpression asgn
                    && asgn.Operator == AssignmentOperatorType.Assign
                    && asgn.Left is IdentifierExpression
                    && asgn.Right is ObjectCreateExpression)
                {
                    collected.Add(s);
                    continue;
                }

                return null;
            }

            return null;
        }

        /// <summary>
        /// 识别并剪枝 IL2CPP 机械注入的冗余空检查跳转守卫：
        /// 当标签 `L:` 仅用于抛出 `System.NullReferenceException`（无任何其他副作用）时，
        /// 剪枝形如 `if (pureExpr == null) goto L;` 的守卫语句（以及 `if (pureExpr != null) { body } else { goto L; }` 的空检查包装），
        /// 并在标签失去全部引用且不可达后一并移除死异常块。
        /// 绝不触碰业务异常（如 ArgumentNullException / InvalidOperationException）或带副作用的条件表达式。
        /// </summary>
        private static bool PruneRedundantNullCheckGotos(BlockStatement body)
        {
            var pureNreLabels = CollectPureNullRefThrowLabels(body);
            if (pureNreLabels.Count == 0)
                return false;

            bool changed = false;

            // 遍历所有 IfElseStatement（先拷贝列表避免遍历中修改集合）
            foreach (IfElseStatement ifStmt in body.Descendants.OfType<IfElseStatement>().ToList())
            {
                if (ifStmt.Parent == null)
                    continue;

                // 形态 A：`if (pureExpr == null) { goto L_nre; }`（无 else）
                if (ifStmt.FalseStatement.IsNull
                    && TryGetSingleGotoLabel(ifStmt.TrueStatement, out string trueTarget)
                    && pureNreLabels.Contains(trueTarget)
                    && IsPureNullCheckCondition(ifStmt.Condition, expectEqualsNull: true))
                {
                    ifStmt.Remove();
                    changed = true;
                    continue;
                }

                // 形态 B：`if (pureExpr != null) { body... } else { goto L_nre; }`
                if (!ifStmt.FalseStatement.IsNull
                    && TryGetSingleGotoLabel(ifStmt.FalseStatement, out string falseTarget)
                    && pureNreLabels.Contains(falseTarget)
                    && IsPureNullCheckCondition(ifStmt.Condition, expectEqualsNull: false)
                    && ifStmt.Parent is BlockStatement parentBlock)
                {
                    if (ifStmt.TrueStatement is BlockStatement tb)
                    {
                        foreach (Statement s in tb.Statements.ToList())
                        {
                            parentBlock.InsertChildBefore(ifStmt, s.Detach(), BlockStatement.StatementRole);
                        }
                        ifStmt.Remove();
                        changed = true;
                        continue;
                    }
                    else if (!ifStmt.TrueStatement.IsNull)
                    {
                        parentBlock.InsertChildBefore(ifStmt, ifStmt.TrueStatement.Detach(), BlockStatement.StatementRole);
                        ifStmt.Remove();
                        changed = true;
                        continue;
                    }
                }
            }

            return changed;
        }

        private static HashSet<string> CollectPureNullRefThrowLabels(BlockStatement body)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            var labelToNext = new Dictionary<string, (BlockStatement Block, int Index)>(StringComparer.Ordinal);

            foreach (BlockStatement block in body.DescendantsAndSelf.OfType<BlockStatement>())
            {
                var stmts = block.Statements.ToList();
                for (int i = 0; i < stmts.Count; i++)
                {
                    if (stmts[i] is LabelStatement ls && !string.IsNullOrEmpty(ls.Label))
                    {
                        labelToNext[ls.Label] = (block, i + 1);
                    }
                }
            }

            // 最多两轮传递，以支持 `L1: goto L2; L2: throw new NullReferenceException();`
            for (int pass = 0; pass < 3; pass++)
            {
                bool added = false;
                foreach (var kv in labelToNext)
                {
                    if (result.Contains(kv.Key))
                        continue;

                    var stmts = kv.Value.Block.Statements.ToList();
                    if (IsPureNullRefThrowSequence(stmts, kv.Value.Index, result, out _))
                    {
                        result.Add(kv.Key);
                        added = true;
                    }
                }
                if (!added)
                    break;
            }

            return result;
        }

        private static bool IsPureNullRefThrowSequence(
            List<Statement> stmts,
            int startIndex,
            HashSet<string> knownPureNreLabels,
            out int endExclusive)
        {
            endExclusive = startIndex;
            if (startIndex >= stmts.Count)
                return false;

            string tempExVar = null;
            int limit = Math.Min(stmts.Count, startIndex + 4);

            for (int i = startIndex; i < limit; i++)
            {
                Statement s = stmts[i];

                // 跳过串联的标签（多个标签指向同一个 throw 块）
                if (s is LabelStatement)
                    continue;

                // 1) `throw new System.NullReferenceException();`
                if (s is ThrowStatement ts)
                {
                    if (IsNewNullReferenceException(ts.Expression)
                        || (!string.IsNullOrEmpty(tempExVar) && ts.Expression is IdentifierExpression tid && tid.Identifier == tempExVar))
                    {
                        endExclusive = i + 1;
                        return true;
                    }
                    return false;
                }

                // 2) `goto L2;` 且 `L2` 已证实是纯 NRE 抛出标签
                if (s is GotoStatement gs && knownPureNreLabels.Contains(gs.Label))
                {
                    endExclusive = i + 1;
                    return true;
                }

                // 3) 临时异常局部：`NullReferenceException ex = new NullReferenceException();` 或 `ex = new NullReferenceException();`
                if (tempExVar == null && s is VariableDeclarationStatement vds && vds.Variables.Count == 1)
                {
                    VariableInitializer vi = vds.Variables.FirstOrNullObject();
                    if (vi != null && IsNewNullReferenceException(vi.Initializer))
                    {
                        tempExVar = vi.Name;
                        continue;
                    }
                }
                if (tempExVar == null && s is ExpressionStatement es && es.Expression is AssignmentExpression assign
                    && assign.Operator == AssignmentOperatorType.Assign
                    && assign.Left is IdentifierExpression lid
                    && IsNewNullReferenceException(assign.Right))
                {
                    tempExVar = lid.Identifier;
                    continue;
                }

                return false;
            }

            return false;
        }

        private static bool IsNewNullReferenceException(Expression expr)
        {
            expr = AstTypeHelper.UnwrapParentheses(expr);
            if (!(expr is ObjectCreateExpression oce) || oce.Arguments.Count != 0)
                return false;

            string typeText = oce.Type.ToString().Trim();
            return typeText == "NullReferenceException"
                || typeText == "System.NullReferenceException"
                || typeText == "global::System.NullReferenceException";
        }

        private static bool IsPureNullCheckCondition(Expression cond, bool expectEqualsNull)
        {
            cond = AstTypeHelper.UnwrapParentheses(cond);
            if (!(cond is BinaryOperatorExpression bin))
                return false;

            BinaryOperatorType expectedOp = expectEqualsNull ? BinaryOperatorType.Equality : BinaryOperatorType.InEquality;
            if (bin.Operator != expectedOp)
                return false;

            Expression left = AstTypeHelper.UnwrapParentheses(bin.Left);
            Expression right = AstTypeHelper.UnwrapParentheses(bin.Right);

            if (right is NullReferenceExpression && IsSideEffectFreeNullCheckTarget(left))
                return true;
            if (left is NullReferenceExpression && IsSideEffectFreeNullCheckTarget(right))
                return true;
            return false;
        }

        private static bool IsSideEffectFreeNullCheckTarget(Expression expr)
        {
            if (expr == null || expr.IsNull)
                return false;
            switch (expr)
            {
                case IdentifierExpression _:
                case ThisReferenceExpression _:
                case BaseReferenceExpression _:
                    return true;
                case ParenthesizedExpression p:
                    return IsSideEffectFreeNullCheckTarget(p.Expression);
                case MemberReferenceExpression mre:
                    return mre.Target is TypeReferenceExpression || IsSideEffectFreeNullCheckTarget(mre.Target);
                case CastExpression cast:
                    return IsSideEffectFreeNullCheckTarget(cast.Expression);
                default:
                    return false;
            }
        }

        private static bool CleanBlock(BlockStatement block)
        {
            bool changed = false;

            // Recurse into nested statements first so inner blocks simplify before outer checks.
            foreach (var stmt in block.Statements.ToList())
            {
                changed |= RecurseIntoChildren(stmt);
            }

            var statements = block.Statements.ToList();
            for (int i = 0; i < statements.Count; i++)
            {
                var stmt = statements[i];
                if (stmt.Parent == null)
                    continue;

                // 1) `if (cond) { } else { body }` -> `if (!cond) { body }`
                if (stmt is IfElseStatement ifElse)
                {
                    if (IsEmptyStatementOrBlock(ifElse.TrueStatement)
                        && !ifElse.FalseStatement.IsNull
                        && !IsEmptyStatementOrBlock(ifElse.FalseStatement))
                    {
                        var cond = ifElse.Condition.Detach();
                        var falseBranch = ifElse.FalseStatement.Detach();
                        ifElse.Condition = NegateCondition(cond);
                        ifElse.TrueStatement = falseBranch;
                        ifElse.FalseStatement = Statement.Null;
                        changed = true;
                    }
                    else if (!ifElse.FalseStatement.IsNull && IsEmptyStatementOrBlock(ifElse.FalseStatement))
                    {
                        ifElse.FalseStatement = Statement.Null;
                        changed = true;
                    }
                }

                // 2) `goto L;` immediately followed by `L:` -> remove `goto L;`
                if (stmt is GotoStatement go && i + 1 < statements.Count && statements[i + 1] is LabelStatement nextLabel
                    && string.Equals(go.Label, nextLabel.Label, StringComparison.Ordinal))
                {
                    go.Remove();
                    changed = true;
                    continue;
                }

                // 3) `if (pureCond) { goto L; } L:` (no else) -> remove trivial jump-to-next
                if (stmt is IfElseStatement ifGoto
                    && ifGoto.FalseStatement.IsNull
                    && i + 1 < statements.Count
                    && statements[i + 1] is LabelStatement afterIfLabel
                    && TryGetSingleGotoLabel(ifGoto.TrueStatement, out string targetLabel)
                    && string.Equals(targetLabel, afterIfLabel.Label, StringComparison.Ordinal)
                    && IsSideEffectFreeExpression(ifGoto.Condition))
                {
                    ifGoto.Remove();
                    changed = true;
                    continue;
                }

                // 4) Inside `if (cond) { ...; goto L; }` immediately before `L:`, remove trailing `goto L;`
                if (stmt is IfElseStatement ifFallthrough
                    && i + 1 < statements.Count
                    && statements[i + 1] is LabelStatement fallthroughLabel)
                {
                    if (TrimTrailingGotoTo(ifFallthrough.TrueStatement, fallthroughLabel.Label))
                        changed = true;
                    if (!ifFallthrough.FalseStatement.IsNull && TrimTrailingGotoTo(ifFallthrough.FalseStatement, fallthroughLabel.Label))
                        changed = true;
                }
            }

            return changed;
        }

        private static bool RecurseIntoChildren(Statement stmt)
        {
            bool changed = false;
            switch (stmt)
            {
                case BlockStatement nestedBlock:
                    changed |= CleanBlock(nestedBlock);
                    break;
                case IfElseStatement ifElse:
                    if (ifElse.TrueStatement is BlockStatement tb) changed |= CleanBlock(tb);
                    else if (!ifElse.TrueStatement.IsNull) changed |= RecurseIntoChildren(ifElse.TrueStatement);
                    if (ifElse.FalseStatement is BlockStatement fb) changed |= CleanBlock(fb);
                    else if (!ifElse.FalseStatement.IsNull) changed |= RecurseIntoChildren(ifElse.FalseStatement);
                    break;
                case WhileStatement ws:
                    if (ws.EmbeddedStatement is BlockStatement wb) changed |= CleanBlock(wb);
                    break;
                case DoWhileStatement dws:
                    if (dws.EmbeddedStatement is BlockStatement dwb) changed |= CleanBlock(dwb);
                    break;
                case ForStatement fs:
                    if (fs.EmbeddedStatement is BlockStatement forB) changed |= CleanBlock(forB);
                    break;
                case ForeachStatement fes:
                    if (fes.EmbeddedStatement is BlockStatement feB) changed |= CleanBlock(feB);
                    break;
                case TryCatchStatement tcs:
                    changed |= CleanBlock(tcs.TryBlock);
                    foreach (var cc in tcs.CatchClauses)
                        changed |= CleanBlock(cc.Body);
                    if (!tcs.FinallyBlock.IsNull)
                        changed |= CleanBlock(tcs.FinallyBlock);
                    break;
                case SwitchStatement sw:
                    foreach (var sec in sw.SwitchSections)
                    {
                        foreach (var s in sec.Statements.ToList())
                            changed |= RecurseIntoChildren(s);
                    }
                    break;
            }
            return changed;
        }

        private static bool RemoveUnusedLabelsAndDeadThrowBlocks(BlockStatement body)
        {
            var referenced = new HashSet<string>(StringComparer.Ordinal);
            foreach (var g in body.Descendants.OfType<GotoStatement>())
            {
                if (!string.IsNullOrEmpty(g.Label))
                    referenced.Add(g.Label);
            }

            bool changed = false;
            foreach (BlockStatement block in body.DescendantsAndSelf.OfType<BlockStatement>().ToList())
            {
                var stmts = block.Statements.ToList();
                for (int i = 0; i < stmts.Count; i++)
                {
                    if (!(stmts[i] is LabelStatement label) || label.Parent == null)
                        continue;

                    if (referenced.Contains(label.Label))
                        continue;

                    // 若此死标签之前紧接的语句是无条件终止语句（return / throw / goto / break / continue），
                    // 且其后是纯 NullReferenceException 抛出序列，则该异常抛出块已彻底不可达，一并删除！
                    if (i > 0 && IsUnconditionalTerminator(stmts[i - 1])
                        && IsPureNullRefThrowSequence(stmts, i + 1, new HashSet<string>(StringComparer.Ordinal), out int endExcl))
                    {
                        bool hasReferencedInnerLabel = false;
                        for (int k = i + 1; k < endExcl; k++)
                        {
                            if (stmts[k] is LabelStatement innerLs && referenced.Contains(innerLs.Label))
                            {
                                hasReferencedInnerLabel = true;
                                break;
                            }
                        }

                        if (!hasReferencedInnerLabel)
                        {
                            for (int k = i; k < endExcl; k++)
                            {
                                if (stmts[k].Parent != null)
                                    stmts[k].Remove();
                            }
                            changed = true;
                            i = endExcl - 1;
                            continue;
                        }
                    }

                    label.Remove();
                    changed = true;
                }
            }
            return changed;
        }

        private static bool IsUnconditionalTerminator(Statement stmt)
        {
            return stmt is ReturnStatement
                || stmt is ThrowStatement
                || stmt is GotoStatement
                || stmt is BreakStatement
                || stmt is ContinueStatement;
        }

        private static bool IsEmptyStatementOrBlock(Statement stmt)
        {
            if (stmt == null || stmt.IsNull || stmt is EmptyStatement)
                return true;
            if (stmt is BlockStatement block)
                return block.Statements.Count == 0 && !block.Children.OfType<Comment>().Any();
            return false;
        }

        private static bool TryGetSingleGotoLabel(Statement stmt, out string label)
        {
            label = null;
            if (stmt is GotoStatement direct)
            {
                label = direct.Label;
                return true;
            }
            if (stmt is BlockStatement block && block.Statements.Count == 1 && block.Statements.FirstOrNullObject() is GotoStatement inner)
            {
                label = inner.Label;
                return true;
            }
            return false;
        }

        private static bool TrimTrailingGotoTo(Statement branch, string targetLabel)
        {
            if (branch is BlockStatement block && block.Statements.Count > 0)
            {
                var last = block.Statements.LastOrNullObject();
                if (last is GotoStatement g && string.Equals(g.Label, targetLabel, StringComparison.Ordinal))
                {
                    g.Remove();
                    return true;
                }
            }
            return false;
        }

        private static bool IsSideEffectFreeExpression(Expression expr)
        {
            if (expr == null || expr.IsNull)
                return false;

            switch (expr)
            {
                case PrimitiveExpression _:
                case NullReferenceExpression _:
                case IdentifierExpression _:
                case ThisReferenceExpression _:
                    return true;
                case ParenthesizedExpression paren:
                    return IsSideEffectFreeExpression(paren.Expression);
                case UnaryOperatorExpression unary:
                    return (unary.Operator == UnaryOperatorType.Not
                            || unary.Operator == UnaryOperatorType.BitNot
                            || unary.Operator == UnaryOperatorType.Minus
                            || unary.Operator == UnaryOperatorType.Plus)
                        && IsSideEffectFreeExpression(unary.Expression);
                case BinaryOperatorExpression bin:
                    return IsSideEffectFreeExpression(bin.Left) && IsSideEffectFreeExpression(bin.Right);
                case CastExpression cast:
                    return IsSideEffectFreeExpression(cast.Expression);
                default:
                    return false;
            }
        }

        private static Expression NegateCondition(Expression cond)
        {
            var unwrapped = AstTypeHelper.UnwrapParentheses(cond);
            if (unwrapped is UnaryOperatorExpression u && u.Operator == UnaryOperatorType.Not)
                return u.Expression.Detach();
            if (unwrapped is BinaryOperatorExpression bin)
            {
                BinaryOperatorType? negatedOp = null;
                switch (bin.Operator)
                {
                    case BinaryOperatorType.Equality: negatedOp = BinaryOperatorType.InEquality; break;
                    case BinaryOperatorType.InEquality: negatedOp = BinaryOperatorType.Equality; break;
                    case BinaryOperatorType.LessThan: negatedOp = BinaryOperatorType.GreaterThanOrEqual; break;
                    case BinaryOperatorType.LessThanOrEqual: negatedOp = BinaryOperatorType.GreaterThan; break;
                    case BinaryOperatorType.GreaterThan: negatedOp = BinaryOperatorType.LessThanOrEqual; break;
                    case BinaryOperatorType.GreaterThanOrEqual: negatedOp = BinaryOperatorType.LessThan; break;
                }
                if (negatedOp.HasValue)
                {
                    return new BinaryOperatorExpression(bin.Left.Detach(), negatedOp.Value, bin.Right.Detach());
                }
            }
            if (unwrapped is IdentifierExpression || unwrapped is MemberReferenceExpression || unwrapped is InvocationExpression)
                return new UnaryOperatorExpression(UnaryOperatorType.Not, unwrapped.Detach());
            return new UnaryOperatorExpression(UnaryOperatorType.Not, new ParenthesizedExpression(unwrapped.Detach()));
        }
    }
}
