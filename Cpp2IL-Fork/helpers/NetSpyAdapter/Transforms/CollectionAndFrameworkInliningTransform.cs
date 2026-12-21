using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using ICSharpCode.Decompiler.Ast;
using ICSharpCode.NRefactory.CSharp;

namespace NetSpyAdapter.Transforms
{
    /// <summary>
    /// 通用集合与 BCL/框架内联语义反写：
    /// 1) `System.Array.EmptyArray&lt;T&gt;.Value` -> `global::System.Array.Empty&lt;T&gt;()`；
    /// 2) 索引器调用还原：`target.get_Item(i)` -> `target[i]`、`target.set_Item(i, v);` -> `target[i] = v;`、`str.get_Chars(i)` -> `str[i]`；
    /// 3) IL2CPP 内联 `List&lt;T&gt;.Clear()` 语句簇还原为 `list.Clear();`；
    /// 4) IL2CPP 内联 `List&lt;T&gt;.Add(item)`（含 `_version` + `_size` + `_items` + `AddWithResize`/`Add`）还原为 `list.Add(item);`；
    /// 5) 独立残余 `list._items[i]` / 单用途 `T[] items = list._items; ... items[i]` 还原为 `list[i]`。
    /// </summary>
    internal sealed class CollectionAndFrameworkInliningTransform : DepthFirstAstVisitor
    {
        private readonly ModuleDef _module;
        private readonly TypeDef _currentType;
        private readonly bool _fullyQualify;
        private Dictionary<string, TypeSig> _scopeTypes;
        private Dictionary<string, string> _listAliases;

        public CollectionAndFrameworkInliningTransform(ModuleDef module, TypeDef currentType, bool fullyQualify)
        {
            _module = module;
            _currentType = currentType;
            _fullyQualify = fullyQualify;
        }

        public override void VisitMethodDeclaration(MethodDeclaration methodDeclaration)
        {
            var prev = _scopeTypes;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(methodDeclaration);
            base.VisitMethodDeclaration(methodDeclaration);
            RewriteBodyBlocks(methodDeclaration.Body);
            _scopeTypes = prev;
        }

        public override void VisitConstructorDeclaration(ConstructorDeclaration constructorDeclaration)
        {
            var prev = _scopeTypes;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(constructorDeclaration);
            base.VisitConstructorDeclaration(constructorDeclaration);
            RewriteBodyBlocks(constructorDeclaration.Body);
            _scopeTypes = prev;
        }

        public override void VisitAccessor(Accessor accessor)
        {
            var prev = _scopeTypes;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(accessor);
            base.VisitAccessor(accessor);
            RewriteBodyBlocks(accessor.Body);
            _scopeTypes = prev;
        }

        public override void VisitMemberReferenceExpression(MemberReferenceExpression mre)
        {
            base.VisitMemberReferenceExpression(mre);
            if (mre.Parent == null)
                return;

            // 1) `System.Array.EmptyArray<T>.Value` -> `global::System.Array.Empty<T>()`
            if (mre.MemberName == "Value" && TryExtractEmptyArrayTypeArg(mre, out AstType elemAstType))
            {
                AstType arrayType = _fullyQualify
                    ? (AstType)new MemberType(new MemberType(new SimpleType("global"), "System") { IsDoubleColon = true }, "Array")
                    : new MemberType(new SimpleType("System"), "Array");
                var emptyCallTarget = new MemberReferenceExpression(new TypeReferenceExpression(arrayType), "Empty");
                emptyCallTarget.TypeArguments.Add(elemAstType);
                var invocation = new InvocationExpression(emptyCallTarget);
                mre.ReplaceWith(invocation);
                return;
            }
        }

        public override void VisitInvocationExpression(InvocationExpression inv)
        {
            base.VisitInvocationExpression(inv);
            if (inv.Parent == null)
                return;

            if (!(inv.Target is MemberReferenceExpression mre))
                return;

            // 2a) `str.get_Chars(idx)` -> `str[idx]`
            if (mre.MemberName == "get_Chars" && inv.Arguments.Count == 1 && IsStringMethod(inv, mre))
            {
                Expression target = mre.Target.Detach();
                Expression idx = inv.Arguments.FirstOrNullObject().Detach();
                inv.ReplaceWith(new IndexerExpression(WrapTargetIfNeeded(target), idx));
                return;
            }

            // 2b) `obj.get_Item(idx...)` -> `obj[idx...]`
            if (mre.MemberName == "get_Item" && inv.Arguments.Count >= 1 && IsIndexerMethod(inv, mre, "get_Item"))
            {
                Expression target = mre.Target.Detach();
                var indexer = new IndexerExpression(WrapTargetIfNeeded(target));
                foreach (Expression arg in inv.Arguments.ToList())
                    indexer.Arguments.Add(arg.Detach());
                inv.ReplaceWith(indexer);
                return;
            }

            // 2c) 语句级 `obj.set_Item(idx..., val);` -> `obj[idx...] = val;`
            if (mre.MemberName == "set_Item"
                && inv.Arguments.Count >= 2
                && inv.Parent is ExpressionStatement
                && IsIndexerMethod(inv, mre, "set_Item"))
            {
                var args = inv.Arguments.ToList();
                Expression valueExpr = args[args.Count - 1].Detach();
                Expression target = mre.Target.Detach();
                var indexer = new IndexerExpression(WrapTargetIfNeeded(target));
                for (int i = 0; i < args.Count - 1; i++)
                    indexer.Arguments.Add(args[i].Detach());
                inv.ReplaceWith(new AssignmentExpression(indexer, AssignmentOperatorType.Assign, valueExpr));
                return;
            }
        }

        private void RewriteBodyBlocks(BlockStatement body)
        {
            if (body == null || body.IsNull)
                return;

            // 构建方法内单赋值 List<T> 局部别名映射（例如 `List<T> list = this.rbList;`），
            // 使快路径使用局部别名 `list`、慢路径直接使用字段 `this.rbList` 的内联 Add/Clear 也能统一识别。
            _listAliases = BuildSingleAssignListAliases(body);

            // 递归处理所有嵌套块中的内联 List<T>.Clear() 与 List<T>.Add(item)
            RewriteBlockRecursive(body);

            // 清理大结构体数组/局部赋值旁由 ARM64 尾字拷贝产生的冗余逐字段重复拷贝
            // （如 Keyframe[] 的 `ptr.m_OutWeight = keyframe.m_OutWeight;`、Analytics.Param[] 的 `ptr._StringValue_k__BackingField = param.StringValue;`）
            EliminateRedundantStructFieldCopiesRecursive(body);

            // 还原 Unity 6000 `span = arr + 32` -> `new Span<T>(arr)` 并解包 `GeometryUtility.TestPlanesAABB(readOnlySpan, bounds)` -> `TestPlanesAABB(arr, bounds)`
            RewriteSpanFromArrayAndGeometryUtilityRecursive(body);

            // 清理残余直接 `list._items[i]` -> `list[i]` 以及单用途 `T[] items = list._items;`
            RewriteResidualListItemsAccesses(body);

            _listAliases = null;
        }

        private Dictionary<string, string> BuildSingleAssignListAliases(BlockStatement body)
        {
            var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (VariableDeclarationStatement vds in body.Descendants.OfType<VariableDeclarationStatement>())
            {
                if (vds.Variables.Count != 1)
                    continue;
                VariableInitializer vi = vds.Variables.FirstOrNullObject();
                if (vi == null || vi.IsNull || vi.Initializer.IsNull)
                    continue;
                if (string.IsNullOrEmpty(vi.Name) || !IsSimpleReusableExpr(vi.Initializer) || !IsListTarget(vi.Initializer))
                    continue;
                if (IsIdentifierReassignedInBody(body, vi.Name, vds))
                    continue;

                string rhsKey = ExprKey(vi.Initializer);
                if (!string.IsNullOrEmpty(rhsKey) && rhsKey != vi.Name)
                    aliases[vi.Name] = rhsKey;
            }
            return aliases;
        }

        private string CanonicalKey(Expression expr)
        {
            string key = ExprKey(expr);
            if (string.IsNullOrEmpty(key) || _listAliases == null || _listAliases.Count == 0)
                return key;

            for (int depth = 0; depth < 4; depth++)
            {
                if (!_listAliases.TryGetValue(key, out string next) || next == key)
                    break;
                key = next;
            }
            return key;
        }

        private void RewriteBlockRecursive(BlockStatement block)
        {
            if (block == null || block.IsNull)
                return;

            foreach (Statement stmt in block.Statements.ToList())
            {
                RecurseIntoNestedBlocks(stmt);
            }

            var stmts = block.Statements.ToList();
            for (int i = 0; i < stmts.Count; i++)
            {
                if (stmts[i].Parent == null)
                    continue;

                if (TryCollapseInlineListClear(stmts, i, out int consumedClear))
                {
                    i += consumedClear - 1;
                    continue;
                }

                if (TryRestoreBranchedListAdd(stmts, i, out int listEnd))
                {
                    i = listEnd;
                    continue;
                }
                if (TryCollapseInlineListAdd(stmts, i, out int consumedAdd))
                {
                    i += consumedAdd - 1;
                    continue;
                }
            }
        }

        private void RecurseIntoNestedBlocks(Statement stmt)
        {
            switch (stmt)
            {
                case BlockStatement b:
                    RewriteBlockRecursive(b);
                    break;
                case IfElseStatement ifs:
                    if (ifs.TrueStatement is BlockStatement tb) RewriteBlockRecursive(tb);
                    else if (!ifs.TrueStatement.IsNull) RecurseIntoNestedBlocks(ifs.TrueStatement);
                    if (ifs.FalseStatement is BlockStatement fb) RewriteBlockRecursive(fb);
                    else if (!ifs.FalseStatement.IsNull) RecurseIntoNestedBlocks(ifs.FalseStatement);
                    break;
                case WhileStatement ws:
                    if (ws.EmbeddedStatement is BlockStatement wb) RewriteBlockRecursive(wb);
                    break;
                case DoWhileStatement dws:
                    if (dws.EmbeddedStatement is BlockStatement dwb) RewriteBlockRecursive(dwb);
                    break;
                case ForStatement fs:
                    if (fs.EmbeddedStatement is BlockStatement fb2) RewriteBlockRecursive(fb2);
                    break;
                case ForeachStatement fes:
                    if (fes.EmbeddedStatement is BlockStatement feb) RewriteBlockRecursive(feb);
                    break;
                case TryCatchStatement tcs:
                    RewriteBlockRecursive(tcs.TryBlock);
                    foreach (var cc in tcs.CatchClauses)
                        RewriteBlockRecursive(cc.Body);
                    if (!tcs.FinallyBlock.IsNull)
                        RewriteBlockRecursive(tcs.FinallyBlock);
                    break;
            }
        }

        /// <summary>
        /// 识别并折叠 IL2CPP 内联的 `List&lt;T&gt;.Clear()` 语句序列：
        /// 典型形态（语句顺序可变）：
        ///   - `int v = list._version + 1; list._size = 0; list._version = v;`
        ///   - `list._version++; int n = list.Count; list._size = 0; if (n > 0) Array.Clear(list._items, 0, n);`
        ///   - 带 `RuntimeHelpers.IsReferenceOrContainsReferences&lt;T&gt;()` 的 .NET 6+/Unity 2022 Clear 内联体
        /// </summary>
        private bool TryCollapseInlineListClear(List<Statement> stmts, int start, out int consumed)
        {
            consumed = 0;
            // 在最多 6 条连续语句窗口内同时看到对同一 List<T> 的 `_version` 自增与 `_size = 0`
            Expression listExpr = null;
            string listKey = null;
            bool sawVersionInc = false;
            bool sawSizeZero = false;
            bool sawArrayClear = false;
            string versionTmpName = null;
            string sizeTmpName = null;
            string refCheckFlagName = null;
            int lastMatched = -1;
            int endLimit = Math.Min(stmts.Count, start + 8);

            for (int k = start; k < endLimit; k++)
            {
                Statement s = stmts[k];
                if (s.Parent == null)
                    break;

                // a) `int v = list._version + 1;` 或 `v = list._version + 1;`
                if (TryMatchListVersionPlusOneToTemp(s, out Expression lvExpr, out string vTmp))
                {
                    if (!BindOrMatchList(ref listExpr, ref listKey, lvExpr))
                        break;
                    versionTmpName = vTmp;
                    lastMatched = k;
                    continue;
                }

                // b) `list._version = v;` / `list._version = list._version + 1;` / `list._version++;`
                if (TryMatchListVersionStore(s, versionTmpName, out Expression lvStoreExpr))
                {
                    if (!BindOrMatchList(ref listExpr, ref listKey, lvStoreExpr))
                        break;
                    sawVersionInc = true;
                    lastMatched = k;
                    continue;
                }

                // b2) Unity 2022 / .NET 6+：`bool flag = RuntimeHelpers.IsReferenceOrContainsReferences<T>();`
                if (listKey != null && sawVersionInc && TryMatchIsReferenceCheckToFlag(s, out string flagName))
                {
                    refCheckFlagName = flagName;
                    lastMatched = k;
                    continue;
                }

                // b3) Unity 2022 / .NET 6+：
                //   `if (flag) { list._size = 0; if (list.Count >= 1) Array.Clear(list._items, 0, list.Count); } else { list._size = 0; }`
                //   或 `if (RuntimeHelpers.IsReferenceOrContainsReferences<T>()) { ... } else { list._size = 0; }`
                if (listKey != null && sawVersionInc && TryMatchNet6InlineListClearBranch(s, listKey, refCheckFlagName))
                {
                    sawSizeZero = true;
                    lastMatched = k;
                    continue;
                }

                // c) `int oldSize = list.Count;` 或 `int oldSize = list._size;`
                if (TryMatchListSizeReadToTemp(s, out Expression lsReadExpr, out string sTmp))
                {
                    if (!BindOrMatchList(ref listExpr, ref listKey, lsReadExpr))
                        break;
                    sizeTmpName = sTmp;
                    lastMatched = k;
                    continue;
                }

                // d) `list._size = 0;`
                if (TryMatchListSizeZeroStore(s, out Expression lsZeroExpr))
                {
                    if (!BindOrMatchList(ref listExpr, ref listKey, lsZeroExpr))
                        break;
                    sawSizeZero = true;
                    lastMatched = k;
                    continue;
                }

                // e) 紧随其后的 `Array.Clear(list._items, 0, ...)` 或 `if (oldSize > 0 / IsReferenceOrContainsReferences) { Array.Clear(...); }`
                //    也支持 `Array.Clear(list._items, 0, list.Count); list._size = 0; list._version++;` 先清数组后清长度的顺序
                if (listKey != null && IsArrayClearGuardForList(s, listKey, sizeTmpName))
                {
                    sawArrayClear = true;
                    lastMatched = k;
                    continue;
                }
                if (listKey == null && TryExtractListFromArrayClearGuard(s, out Expression clearListExpr))
                {
                    if (!BindOrMatchList(ref listExpr, ref listKey, clearListExpr))
                        break;
                    sawArrayClear = true;
                    lastMatched = k;
                    continue;
                }

                break;
            }

            if ((!sawVersionInc && !sawArrayClear) || !sawSizeZero || listExpr == null || lastMatched < start)
                return false;

            // 将 [start .. lastMatched] 整体替换为 `list.Clear();`
            var clearCall = new ExpressionStatement(
                new InvocationExpression(new MemberReferenceExpression(WrapTargetIfNeeded(listExpr.Clone()), "Clear")));
            stmts[start].ReplaceWith(clearCall);
            for (int k = start + 1; k <= lastMatched; k++)
            {
                if (stmts[k].Parent != null)
                    stmts[k].Remove();
            }

            consumed = lastMatched - start + 1;
            return true;
        }

        // The caller can do extra work only when Add grows the backing array. Retain that
        // branch (and any early return) while replacing the inlined fast path with Add.
        private bool TryRestoreBranchedListAdd(List<Statement> statements, int start, out int end)
        {
            end = start;
            if (start + 3 >= statements.Count
                || !(statements[start] is VariableDeclarationStatement)
                || !TryMatchListItemsReadToTemp(statements[start], out var receiver, out var items)
                || !(receiver is IdentifierExpression) || !IsListTarget(receiver)
                || !(statements[start + 1] is VariableDeclarationStatement)
                || !TryMatchListVersionPlusOneToTemp(statements[start + 1], out var versionReceiver, out var version)
                || !TryMatchListVersionStore(statements[start + 2], version, out var storeReceiver)
                || !(statements[start + 3] is IfElseStatement branch)) return false;

            string key = CanonicalKey(receiver);
            if (CanonicalKey(versionReceiver) != key || CanonicalKey(storeReceiver) != key
                || !TryMatchCapacityCheck(branch.Condition, key, items, null, null, false, out var inverted)) return false;

            var slow = (inverted ? branch.TrueStatement : branch.FalseStatement) as BlockStatement;
            if (slow == null || !slow.Statements.Any()
                || !TryMatchSlowPathAddCall(slow.Statements.First(), key, out var value)
                || !(value is IdentifierExpression)) return false;

            var fast = (inverted ? branch.FalseStatement : branch.TrueStatement) as BlockStatement;
            bool tail = fast == null && inverted && branch.FalseStatement.IsNull;
            if (tail && (!(slow.Statements.Last() is ReturnStatement) || start + 8 >= statements.Count)) return false;
            var body = tail ? statements.Skip(start + 4).Take(5).ToList() : fast?.Statements.ToList();
            if (body == null || body.Count != 5
                || !(body[0] is VariableDeclarationStatement decl) || decl.Variables.Count != 1
                || !TryMatchListFieldPlusOne(decl.Variables.First().Initializer, "Count", out var countReceiver)
                || CanonicalKey(countReceiver) != key
                || !(body[1] is ExpressionStatement setSize) || !(setSize.Expression is AssignmentExpression size)
                || size.Operator != AssignmentOperatorType.Assign || !(size.Left is MemberReferenceExpression field)
                || field.MemberName != "_size" || CanonicalKey(field.Target) != key
                || !(size.Right is IdentifierExpression newSize) || newSize.Identifier != decl.Variables.First().Name
                || !(body[2] is VariableDeclarationStatement) || !TryMatchListItemsReadToTemp(body[2], out var arrayReceiver, out var buffer)
                || CanonicalKey(arrayReceiver) != key || !(body[3] is VariableDeclarationStatement)
                || !TryMatchListSizeReadToTemp(body[3], out var indexReceiver, out var index)
                || CanonicalKey(indexReceiver) != key || !(body[4] is ExpressionStatement write)
                || !(write.Expression is AssignmentExpression assignment) || assignment.Operator != AssignmentOperatorType.Assign
                || !(assignment.Left is IndexerExpression element) || !(element.Target is IdentifierExpression bufferRef) || bufferRef.Identifier != buffer
                || element.Arguments.Count != 1 || !(element.Arguments.First() is IdentifierExpression subscript)
                || subscript.Identifier != index || !(assignment.Right is IdentifierExpression item) || item.Identifier != ((IdentifierExpression)value).Identifier) return false;

            var removedNames = new HashSet<string> { items, version, newSize.Identifier, buffer, index };
            end = start + (tail ? 8 : 3);
            if (slow.Descendants.OfType<IdentifierExpression>().Any(id => removedNames.Contains(id.Identifier))
                || statements.Skip(end + 1).SelectMany(statement => statement.Descendants.OfType<IdentifierExpression>())
                    .Any(id => removedNames.Contains(id.Identifier))) return false;

            // Change only the capacity read so that reloads and control flow on the slow path
            // keep their original order. Count and Capacity are nonnegative on a valid list.
            branch.Condition = new BinaryOperatorExpression(new MemberReferenceExpression(receiver.Clone(), "Count"),
                inverted ? BinaryOperatorType.GreaterThanOrEqual : BinaryOperatorType.LessThan,
                new MemberReferenceExpression(receiver.Clone(), "Capacity"));
            var add = new ExpressionStatement(new InvocationExpression(new MemberReferenceExpression(receiver.Clone(), "Add"), value.Clone()));
            slow.Statements.First().ReplaceWith(add.Clone());
            body[0].ReplaceWith(add);
            foreach (var statement in body.Skip(1)) statement.Remove();
            for (int i = 0; i < 3; i++) statements[start + i].Remove();
            return true;
        }
        /// <summary>
        /// 识别并折叠 IL2CPP 内联的 `List&lt;T&gt;.Add(item)` 语句序列：
        ///   `T[] items = list._items;`（可选）
        ///   `list._version = list._version + 1;`（支持经由局部临时变量）
        ///   `int size = list.Count;`（可选）
        ///   `if (size < items.Length) { list._size = size + 1; items[size] = item; } else { list.Add(item); }`
        /// </summary>
        private bool TryCollapseInlineListAdd(List<Statement> stmts, int start, out int consumed)
        {
            consumed = 0;
            Expression listExpr = null;
            string listKey = null;
            string itemsLocalName = null;
            string versionTmpName = null;
            string sizeTmpName = null;
            string itemsNullFlagName = null;
            string capFlagName = null;
            bool capFlagInverted = false;
            bool sawVersionInc = false;
            var interleaved = new List<Statement>();
            int endLimit = Math.Min(stmts.Count, start + 18);

            for (int k = start; k < endLimit; k++)
            {
                Statement s = stmts[k];
                if (s.Parent == null)
                    break;

                // a) `T[] items = list._items;` 或 `items = list._items;`
                if (TryMatchListItemsReadToTemp(s, out Expression liExpr, out string iTmp))
                {
                    if (!BindOrMatchList(ref listExpr, ref listKey, liExpr))
                        break;
                    itemsLocalName = iTmp;
                    continue;
                }

                // b) `int v = list._version + 1;`
                if (TryMatchListVersionPlusOneToTemp(s, out Expression lvExpr, out string vTmp))
                {
                    if (!BindOrMatchList(ref listExpr, ref listKey, lvExpr))
                        break;
                    versionTmpName = vTmp;
                    continue;
                }

                // c) `list._version = ...;`
                if (TryMatchListVersionStore(s, versionTmpName, out Expression lvStoreExpr))
                {
                    if (!BindOrMatchList(ref listExpr, ref listKey, lvStoreExpr))
                        break;
                    sawVersionInc = true;
                    continue;
                }

                // d) `int size = list.Count;`
                if (TryMatchListSizeReadToTemp(s, out Expression lsReadExpr, out string sTmp))
                {
                    if (!BindOrMatchList(ref listExpr, ref listKey, lsReadExpr))
                        break;
                    sizeTmpName = sTmp;
                    continue;
                }

                // d1) `bool flag = list.Count < items.Length;` / `bool flag = list.Count >= items.Length;`
                if (listKey != null && TryMatchCapacityCheckToFlag(s, listKey, itemsLocalName, sizeTmpName, out string cFlag, out bool cInv))
                {
                    capFlagName = cFlag;
                    capFlagInverted = cInv;
                    continue;
                }

                // d2) 跳过内联 Add 中的 `bool flag = list._items == null;` / `if (list._items == null) throw/goto ...;` 空检查守卫
                if (listKey != null && TryMatchListItemsNullCheckToFlag(s, listKey, itemsLocalName, out string nullFlag))
                {
                    itemsNullFlagName = nullFlag;
                    continue;
                }

                if (listKey != null && IsListItemsNullGuardStatement(s, listKey, itemsLocalName, itemsNullFlagName))
                {
                    continue;
                }

                // e) 命中核心 `if (size < items.Length) { list._size = size + 1; items[size] = item; } else { list.Add(item); }`
                //    以及外包单层 `if (list._items != null) { <coreIfElse> }` 或 `if (!nullFlag) { <coreIfElse> }`
                //    同时也支持早返回 / goto 尾部展开形式：
                //    `if (size < items.Length) { list._size = size + 1; list[c] = item; return/goto L; } [T tmp = ...;] list.Add(item); [return/goto L;]`
                if (sawVersionInc && listExpr != null && s is IfElseStatement ifElse)
                {
                    IfElseStatement coreIfElse = UnwrapItemsNonNullGuardIfNeeded(ifElse, listKey, itemsLocalName, itemsNullFlagName) ?? ifElse;
                    if (TryExtractAddedItemFromInlineAddBranch(
                            coreIfElse, listKey, itemsLocalName, sizeTmpName, capFlagName, capFlagInverted,
                            out Expression addedItem, out List<Statement> slowLeading, out Statement commonTrailing))
                    {
                        EmitCollapsedListAdd(stmts, start, k, listExpr, addedItem, interleaved, slowLeading, commonTrailing, emitReturnAfter: false);
                        consumed = k - start + 1;
                        return true;
                    }

                    // 尾部早返回 / 尾跳转形态：`if (list.Count < items.Length) { ...; return/goto L; } [T tmp = ...;] list.Add(item);`
                    if (coreIfElse == ifElse
                        && coreIfElse.FalseStatement.IsNull
                        && k + 1 < stmts.Count
                        && TryExtractAddedItemFromTailInlineAdd(
                            coreIfElse, stmts, k, listKey, itemsLocalName, sizeTmpName, capFlagName, capFlagInverted,
                            out Expression tailItem, out List<Statement> tailLeading, out int tailEndIdx, out bool emitReturnAfter))
                    {
                        EmitCollapsedListAdd(stmts, start, tailEndIdx, listExpr, tailItem, interleaved, tailLeading, null, emitReturnAfter);
                        consumed = tailEndIdx - start + 1;
                        return true;
                    }
                }

                // f) 在看到 listKey 之后、进入核心 if 之前，容忍最多 6 条无副作用局部声明/赋值（如 Clang 调度的字段读取或计数自减）
                if (listKey != null && interleaved.Count < 6
                    && IsSafeInterleavedStatement(s, listKey, itemsLocalName, sizeTmpName, versionTmpName))
                {
                    interleaved.Add(s);
                    continue;
                }

                break;
            }

            return false;
        }

        private static void EmitCollapsedListAdd(
            List<Statement> stmts,
            int start,
            int endInclusive,
            Expression listExpr,
            Expression addedItem,
            List<Statement> interleaved,
            List<Statement> slowLeading,
            Statement commonTrailing,
            bool emitReturnAfter)
        {
            var addCall = new ExpressionStatement(
                new InvocationExpression(
                    new MemberReferenceExpression(WrapTargetIfNeeded(listExpr.Clone()), "Add"),
                    addedItem.Clone()));

            foreach (Statement kept in interleaved)
            {
                if (kept.Parent != null)
                {
                    // The cleanup loop removes the original nodes by identity. Insert a clone.
                    stmts[start].Parent.InsertChildBefore(stmts[start], kept.Clone(), BlockStatement.StatementRole);
                }
            }

            if (slowLeading != null)
            {
                foreach (Statement lead in slowLeading)
                {
                    stmts[start].Parent.InsertChildBefore(stmts[start], lead.Clone(), BlockStatement.StatementRole);
                }
            }

            stmts[start].ReplaceWith(addCall);

            Statement anchor = addCall;
            if (commonTrailing != null)
            {
                Statement clonedTrail = commonTrailing.Clone();
                addCall.Parent.InsertChildAfter(anchor, clonedTrail, BlockStatement.StatementRole);
                anchor = clonedTrail;
            }

            if (emitReturnAfter)
            {
                addCall.Parent.InsertChildAfter(anchor, new ReturnStatement(), BlockStatement.StatementRole);
            }

            for (int r = start + 1; r <= endInclusive; r++)
            {
                if (stmts[r].Parent != null)
                    stmts[r].Remove();
            }
        }

        private bool TryMatchListItemsNullCheckToFlag(Statement stmt, string listKey, string itemsLocalName, out string flagName)
        {
            flagName = null;
            Expression rhs = null;
            if (stmt is VariableDeclarationStatement vds && vds.Variables.Count == 1)
            {
                VariableInitializer vi = vds.Variables.FirstOrNullObject();
                if (vi != null && !vi.IsNull && !vi.Initializer.IsNull)
                {
                    flagName = vi.Name;
                    rhs = vi.Initializer;
                }
            }
            else if (stmt is ExpressionStatement es && es.Expression is AssignmentExpression asgn
                && asgn.Operator == AssignmentOperatorType.Assign && asgn.Left is IdentifierExpression lid)
            {
                flagName = lid.Identifier;
                rhs = asgn.Right;
            }

            if (rhs == null || string.IsNullOrEmpty(flagName))
                return false;

            rhs = AstTypeHelper.UnwrapParentheses(rhs);
            if (!(rhs is BinaryOperatorExpression bin) || bin.Operator != BinaryOperatorType.Equality)
                return false;

            bool leftIsNull = bin.Left is NullReferenceExpression;
            bool rightIsNull = bin.Right is NullReferenceExpression;
            if (!leftIsNull && !rightIsNull)
                return false;

            Expression other = AstTypeHelper.UnwrapParentheses(leftIsNull ? bin.Right : bin.Left);
            return IsItemsExprForList(other, listKey, itemsLocalName);
        }

        private bool IsListItemsNullGuardStatement(Statement stmt, string listKey, string itemsLocalName, string itemsNullFlagName)
        {
            if (!(stmt is IfElseStatement ifs) || !ifs.FalseStatement.IsNull)
                return false;

            Expression cond = AstTypeHelper.UnwrapParentheses(ifs.Condition);
            if (!IsItemsNullCondition(cond, listKey, itemsLocalName, itemsNullFlagName))
                return false;

            Statement body = UnwrapSingleStatement(ifs.TrueStatement);
            return body is ThrowStatement || body is GotoStatement;
        }

        private bool IsItemsNullCondition(Expression cond, string listKey, string itemsLocalName, string itemsNullFlagName)
        {
            if (!string.IsNullOrEmpty(itemsNullFlagName) && cond is IdentifierExpression cid && cid.Identifier == itemsNullFlagName)
                return true;
            if (cond is BinaryOperatorExpression bin && bin.Operator == BinaryOperatorType.Equality)
            {
                if (bin.Left is NullReferenceExpression && IsItemsExprForList(AstTypeHelper.UnwrapParentheses(bin.Right), listKey, itemsLocalName))
                    return true;
                if (bin.Right is NullReferenceExpression && IsItemsExprForList(AstTypeHelper.UnwrapParentheses(bin.Left), listKey, itemsLocalName))
                    return true;
            }
            return false;
        }

        private IfElseStatement UnwrapItemsNonNullGuardIfNeeded(IfElseStatement ifs, string listKey, string itemsLocalName, string itemsNullFlagName)
        {
            if (ifs == null)
                return null;

            Expression cond = AstTypeHelper.UnwrapParentheses(ifs.Condition);

            // 形态 1：`if (!flag) { <coreIfElse> }` 或 `if (items != null) { <coreIfElse> }`
            if (ifs.FalseStatement.IsNull)
            {
                bool condIsItemsNonNull = false;
                if (!string.IsNullOrEmpty(itemsNullFlagName) && cond is UnaryOperatorExpression u
                    && u.Operator == UnaryOperatorType.Not
                    && AstTypeHelper.UnwrapParentheses(u.Expression) is IdentifierExpression cid && cid.Identifier == itemsNullFlagName)
                {
                    condIsItemsNonNull = true;
                }
                else if (cond is BinaryOperatorExpression bin && bin.Operator == BinaryOperatorType.InEquality)
                {
                    if (bin.Left is NullReferenceExpression && IsItemsExprForList(AstTypeHelper.UnwrapParentheses(bin.Right), listKey, itemsLocalName))
                        condIsItemsNonNull = true;
                    else if (bin.Right is NullReferenceExpression && IsItemsExprForList(AstTypeHelper.UnwrapParentheses(bin.Left), listKey, itemsLocalName))
                        condIsItemsNonNull = true;
                }

                if (condIsItemsNonNull)
                    return UnwrapSingleStatement(ifs.TrueStatement) as IfElseStatement;
                return null;
            }

            // 形态 2：`if (nullFlag) { throw/goto ...; } else { <coreIfElse> }`
            if (IsItemsNullCondition(cond, listKey, itemsLocalName, itemsNullFlagName))
            {
                Statement trueBody = UnwrapSingleStatement(ifs.TrueStatement);
                if (trueBody is ThrowStatement || trueBody is GotoStatement)
                    return UnwrapSingleStatement(ifs.FalseStatement) as IfElseStatement;
            }

            return null;
        }

        private bool IsItemsExprForList(Expression expr, string listKey, string itemsLocalName)
        {
            if (!string.IsNullOrEmpty(itemsLocalName) && expr is IdentifierExpression id && id.Identifier == itemsLocalName)
                return true;
            return expr is MemberReferenceExpression mre && mre.MemberName == "_items" && CanonicalKey(mre.Target) == listKey;
        }

        private bool TryMatchCapacityCheckToFlag(
            Statement stmt,
            string listKey,
            string itemsLocalName,
            string sizeTmpName,
            out string flagName,
            out bool inverted)
        {
            flagName = null;
            inverted = false;
            Expression rhs = null;
            if (stmt is VariableDeclarationStatement vds && vds.Variables.Count == 1)
            {
                VariableInitializer vi = vds.Variables.FirstOrNullObject();
                if (vi != null && !vi.IsNull && !vi.Initializer.IsNull)
                {
                    flagName = vi.Name;
                    rhs = vi.Initializer;
                }
            }
            else if (stmt is ExpressionStatement es && es.Expression is AssignmentExpression asgn
                && asgn.Operator == AssignmentOperatorType.Assign && asgn.Left is IdentifierExpression lid)
            {
                flagName = lid.Identifier;
                rhs = asgn.Right;
            }

            if (rhs == null || string.IsNullOrEmpty(flagName))
                return false;

            return TryMatchCapacityCheck(rhs, listKey, itemsLocalName, sizeTmpName, null, false, out inverted);
        }

        private static bool IsSafeInterleavedStatement(
            Statement stmt,
            string listKey,
            string itemsLocalName,
            string sizeTmpName,
            string versionTmpName)
        {
            if (stmt is VariableDeclarationStatement vds && vds.Variables.Count == 1)
            {
                VariableInitializer vi = vds.Variables.FirstOrNullObject();
                if (vi == null || vi.IsNull)
                    return false;
                if (vi.Name == itemsLocalName || vi.Name == listKey || vi.Name == sizeTmpName || vi.Name == versionTmpName)
                    return false;
                if (vi.Initializer.IsNull)
                    return true;
                return IsPureSimpleOperand(vi.Initializer);
            }

            if (stmt is ExpressionStatement ues && ues.Expression is UnaryOperatorExpression uo
                && (uo.Operator == UnaryOperatorType.Increment || uo.Operator == UnaryOperatorType.Decrement
                    || uo.Operator == UnaryOperatorType.PostIncrement || uo.Operator == UnaryOperatorType.PostDecrement)
                && uo.Expression is IdentifierExpression uid
                && uid.Identifier != itemsLocalName && uid.Identifier != listKey
                && uid.Identifier != sizeTmpName && uid.Identifier != versionTmpName)
            {
                return true;
            }

            if (!(stmt is ExpressionStatement es) || !(es.Expression is AssignmentExpression asgn))
                return false;
            if (asgn.Operator != AssignmentOperatorType.Assign
                && asgn.Operator != AssignmentOperatorType.Add
                && asgn.Operator != AssignmentOperatorType.Subtract
                && asgn.Operator != AssignmentOperatorType.Multiply
                && asgn.Operator != AssignmentOperatorType.Divide)
                return false;
            if (!(asgn.Left is IdentifierExpression lid))
                return false;
            if (lid.Identifier == itemsLocalName || lid.Identifier == listKey
                || lid.Identifier == sizeTmpName || lid.Identifier == versionTmpName)
                return false;

            return IsPureSimpleOperand(asgn.Right);
        }

        private static bool IsPureSimpleOperand(Expression expr)
        {
            Expression rhs = AstTypeHelper.UnwrapParentheses(expr);
            while (rhs is CastExpression ce)
                rhs = AstTypeHelper.UnwrapParentheses(ce.Expression);

            if (rhs is PrimitiveExpression || rhs is NullReferenceExpression || rhs is ThisReferenceExpression
                || rhs is IdentifierExpression || rhs is DefaultValueExpression || rhs is TypeReferenceExpression)
                return true;

            if (rhs is MemberReferenceExpression mre)
                return mre.MemberName != "_items" && mre.MemberName != "_size" && mre.MemberName != "_version"
                    && IsPureSimpleOperand(mre.Target);

            if (rhs is ObjectCreateExpression oce)
                return oce.Initializer.IsNull && oce.Arguments.All(IsPureSimpleOperand);

            if (rhs is UnaryOperatorExpression uo && (uo.Operator == UnaryOperatorType.Minus || uo.Operator == UnaryOperatorType.Plus || uo.Operator == UnaryOperatorType.Not))
                return IsPureSimpleOperand(uo.Expression);

            if (rhs is BinaryOperatorExpression bin)
                return IsPureSimpleOperand(bin.Left) && IsPureSimpleOperand(bin.Right);

            return false;
        }

        private bool TryExtractAddedItemFromInlineAddBranch(
            IfElseStatement ifElse,
            string listKey,
            string itemsLocalName,
            string sizeTmpName,
            string capFlagName,
            bool capFlagInverted,
            out Expression addedItem,
            out List<Statement> slowLeading,
            out Statement commonTrailing)
        {
            addedItem = null;
            slowLeading = null;
            commonTrailing = null;
            if (ifElse.TrueStatement.IsNull || ifElse.FalseStatement.IsNull)
                return false;

            // 检查条件是否类似 `size < items.Length` 或 `(uint)size < (uint)items.Length`（或其反转 `>=` / 布尔临时变量）
            if (!TryMatchCapacityCheck(ifElse.Condition, listKey, itemsLocalName, sizeTmpName, capFlagName, capFlagInverted, out bool inverted))
                return false;

            Statement fastPath = inverted ? ifElse.FalseStatement : ifElse.TrueStatement;
            Statement slowPath = inverted ? ifElse.TrueStatement : ifElse.FalseStatement;

            // slowPath 允许包含前置简单局部声明（如 `object obj = default(object);` / `bool flag4 = vector.x < 0f;`）+ `list.Add(item);` + 与 fastPath 相同的尾部局部赋值
            if (!TryMatchSlowPathAddBlock(slowPath, listKey, out Expression slowArg, out slowLeading, out Statement slowTrailing))
                return false;

            // 若 slowPath 有尾部局部赋值（如 `intPtr2 = (IntPtr)0;`），要求 fastPath 末尾也有完全相同的语句，才可安全提取到公共尾部
            if (slowTrailing != null)
            {
                var fastStmts = fastPath is BlockStatement fb ? fb.Statements.ToList() : new List<Statement> { fastPath };
                if (fastStmts.Count < 2 || !string.Equals(fastStmts[fastStmts.Count - 1].ToString().Trim(), slowTrailing.ToString().Trim(), StringComparison.Ordinal))
                    return false;
                commonTrailing = slowTrailing;
            }

            // fastPath 中必须存在对 `list._size` 赋值为 `size + 1` 且写入对应元素，且没有未知外部调用
            if (!VerifyFastPathInlineAdd(fastPath, listKey, itemsLocalName, ignoreTrailingCount: commonTrailing != null ? 1 : 0))
                return false;

            addedItem = slowArg;
            return true;
        }

        private bool TryExtractAddedItemFromTailInlineAdd(
            IfElseStatement ifElse,
            List<Statement> stmts,
            int ifIdx,
            string listKey,
            string itemsLocalName,
            string sizeTmpName,
            string capFlagName,
            bool capFlagInverted,
            out Expression addedItem,
            out List<Statement> tailLeading,
            out int tailEndIdx,
            out bool emitReturnAfter)
        {
            addedItem = null;
            tailLeading = null;
            tailEndIdx = -1;
            emitReturnAfter = false;

            if (!TryMatchCapacityCheck(ifElse.Condition, listKey, itemsLocalName, sizeTmpName, capFlagName, capFlagInverted, out bool inverted) || inverted)
                return false;

            // 允许在 `if (...) { ...; return/goto L; }` 与 `list.Add(item);` 之间有最多 1 条无副作用局部声明（例如 `Vector2 vector = new Vector2(num, num2);`）
            int addStmtIdx = ifIdx + 1;
            Expression slowArg;
            if (!TryMatchSlowPathAddCall(stmts[addStmtIdx], listKey, out slowArg))
            {
                if (ifIdx + 2 < stmts.Count
                    && stmts[ifIdx + 1] is VariableDeclarationStatement leadVds && leadVds.Variables.Count == 1
                    && !leadVds.Variables.FirstOrNullObject().Initializer.IsNull
                    && IsPureSimpleOperand(leadVds.Variables.FirstOrNullObject().Initializer)
                    && TryMatchSlowPathAddCall(stmts[ifIdx + 2], listKey, out slowArg))
                {
                    tailLeading = new List<Statement> { leadVds };
                    addStmtIdx = ifIdx + 2;
                }
                else
                {
                    return false;
                }
            }

            var fastStmts = ifElse.TrueStatement is BlockStatement fb
                ? fb.Statements.ToList()
                : new List<Statement> { ifElse.TrueStatement };
            if (fastStmts.Count < 2)
                return false;

            Statement fastTerm = fastStmts[fastStmts.Count - 1];
            bool endsWithReturn = fastTerm is ReturnStatement ret && ret.Expression.IsNull;
            bool endsWithGoto = fastTerm is GotoStatement;
            bool endsWithBreak = fastTerm is BreakStatement;
            bool endsWithContinue = fastTerm is ContinueStatement;

            if (endsWithReturn)
            {
                bool nextIsReturn = addStmtIdx + 1 < stmts.Count && stmts[addStmtIdx + 1] is ReturnStatement nr && nr.Expression.IsNull;
                bool isBlockTail = addStmtIdx == stmts.Count - 1;
                if (!nextIsReturn && !isBlockTail)
                    return false;

                bool isTopLevelBodyEnd = isBlockTail && (ifElse.Parent?.Parent is MethodDeclaration
                    || ifElse.Parent?.Parent is ConstructorDeclaration
                    || ifElse.Parent?.Parent is Accessor);
                emitReturnAfter = !nextIsReturn && !isTopLevelBodyEnd;
            }
            else if (endsWithGoto)
            {
                string fastLabel = ((GotoStatement)fastTerm).Label;
                if (addStmtIdx + 1 >= stmts.Count || !(stmts[addStmtIdx + 1] is GotoStatement g2) || g2.Label != fastLabel)
                    return false;
            }
            else if (endsWithBreak)
            {
                if (addStmtIdx + 1 >= stmts.Count || !(stmts[addStmtIdx + 1] is BreakStatement))
                    return false;
            }
            else if (endsWithContinue)
            {
                if (addStmtIdx + 1 >= stmts.Count || !(stmts[addStmtIdx + 1] is ContinueStatement))
                    return false;
            }
            else
            {
                return false;
            }

            if (!VerifyFastPathInlineAdd(ifElse.TrueStatement, listKey, itemsLocalName, ignoreTrailingCount: 1))
                return false;

            addedItem = slowArg;
            tailEndIdx = addStmtIdx;
            return true;
        }

        private bool TryMatchCapacityCheck(
            Expression cond,
            string listKey,
            string itemsLocalName,
            string sizeTmpName,
            string capFlagName,
            bool capFlagInverted,
            out bool inverted)
        {
            inverted = false;
            cond = AstTypeHelper.UnwrapParentheses(cond);

            if (!string.IsNullOrEmpty(capFlagName))
            {
                if (cond is IdentifierExpression fid && fid.Identifier == capFlagName)
                {
                    inverted = capFlagInverted;
                    return true;
                }
                if (cond is UnaryOperatorExpression uo && uo.Operator == UnaryOperatorType.Not
                    && AstTypeHelper.UnwrapParentheses(uo.Expression) is IdentifierExpression nfid && nfid.Identifier == capFlagName)
                {
                    inverted = !capFlagInverted;
                    return true;
                }
            }

            if (!(cond is BinaryOperatorExpression bin))
                return false;

            if (bin.Operator == BinaryOperatorType.LessThan)
                inverted = false;
            else if (bin.Operator == BinaryOperatorType.GreaterThanOrEqual)
                inverted = true;
            else
                return false;

            // 右侧必须是 `items.Length` 或 `list._items.Length`
            Expression right = StripNumericCast(bin.Right);
            if (!(right is MemberReferenceExpression lenMre) || lenMre.MemberName != "Length")
                return false;

            bool rightMatchesItems = (!string.IsNullOrEmpty(itemsLocalName) && lenMre.Target is IdentifierExpression id && id.Identifier == itemsLocalName)
                || (lenMre.Target is MemberReferenceExpression itemsMre && itemsMre.MemberName == "_items" && CanonicalKey(itemsMre.Target) == listKey);
            if (!rightMatchesItems)
                return false;

            // 左侧必须是 `sizeTmp` / `list.Count` / `list._size`
            Expression left = StripNumericCast(bin.Left);
            if (!string.IsNullOrEmpty(sizeTmpName) && left is IdentifierExpression lid && lid.Identifier == sizeTmpName)
                return true;
            if (left is MemberReferenceExpression lmre && (lmre.MemberName == "Count" || lmre.MemberName == "_size") && CanonicalKey(lmre.Target) == listKey)
                return true;

            return false;
        }

        private bool TryMatchSlowPathAddCall(Statement slowPath, string listKey, out Expression arg)
        {
            arg = null;
            Statement single = UnwrapSingleStatement(slowPath);
            if (!(single is ExpressionStatement es) || !(es.Expression is InvocationExpression inv))
                return false;
            if (inv.Arguments.Count != 1 || !(inv.Target is MemberReferenceExpression mre))
                return false;
            if (mre.MemberName != "Add" && mre.MemberName != "AddWithResize")
                return false;
            if (CanonicalKey(mre.Target) != listKey)
                return false;

            arg = inv.Arguments.FirstOrNullObject();
            return arg != null && !arg.IsNull;
        }

        private bool TryMatchSlowPathAddBlock(
            Statement slowPath,
            string listKey,
            out Expression arg,
            out List<Statement> leadingDecls,
            out Statement trailingAssign)
        {
            arg = null;
            leadingDecls = null;
            trailingAssign = null;

            var stmts = slowPath is BlockStatement b ? b.Statements.ToList() : new List<Statement> { slowPath };
            if (stmts.Count == 0 || stmts.Count > 4)
                return false;

            int addIdx = -1;
            for (int i = 0; i < stmts.Count; i++)
            {
                if (TryMatchSlowPathAddCall(stmts[i], listKey, out Expression found))
                {
                    if (addIdx >= 0)
                        return false;
                    addIdx = i;
                    arg = found;
                }
            }

            if (addIdx < 0)
                return false;

            // 允许在 Add 之前有简单无副作用局部声明（例如 `object obj = default(object);`）
            for (int i = 0; i < addIdx; i++)
            {
                if (stmts[i] is VariableDeclarationStatement vds && vds.Variables.Count == 1)
                {
                    VariableInitializer vi = vds.Variables.FirstOrNullObject();
                    if (vi != null && !vi.IsNull && (vi.Initializer.IsNull || IsPureSimpleOperand(vi.Initializer)))
                    {
                        leadingDecls = leadingDecls ?? new List<Statement>();
                        leadingDecls.Add(stmts[i]);
                        continue;
                    }
                }
                return false;
            }

            // 允许在 Add 之后有最多 1 条简单局部赋值或控制流终结语句（要求与 fastPath 尾部完全一致，由调用方校验）
            if (addIdx + 1 == stmts.Count - 1)
            {
                Statement trail = stmts[stmts.Count - 1];
                if (trail is BreakStatement || trail is ContinueStatement || trail is GotoStatement
                    || (trail is ReturnStatement rt && (rt.Expression.IsNull || IsPureSimpleOperand(rt.Expression))))
                {
                    trailingAssign = trail;
                }
                else if (trail is ExpressionStatement es && es.Expression is AssignmentExpression asgn
                    && asgn.Operator == AssignmentOperatorType.Assign
                    && asgn.Left is IdentifierExpression
                    && IsPureSimpleOperand(asgn.Right))
                {
                    trailingAssign = trail;
                }
                else
                {
                    return false;
                }
            }
            else if (addIdx + 1 < stmts.Count)
            {
                return false;
            }

            return true;
        }

        private bool VerifyFastPathInlineAdd(Statement fastPath, string listKey, string itemsLocalName, int ignoreTrailingCount = 0)
        {
            var statements = fastPath is BlockStatement b ? b.Statements.ToList() : new List<Statement> { fastPath };
            int checkCount = statements.Count - ignoreTrailingCount;
            if (checkCount <= 0 || checkCount > 18)
                return false;

            bool sawSizeWrite = false;
            bool sawItemWrite = false;
            var itemAliases = new HashSet<string>(StringComparer.Ordinal);
            var refElemAliases = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(itemsLocalName))
                itemAliases.Add(itemsLocalName);

            for (int i = 0; i < checkCount; i++)
            {
                Statement s = statements[i];
                if (s is VariableDeclarationStatement vds)
                {
                    foreach (VariableInitializer vi in vds.Variables)
                    {
                        if (vi.Initializer.IsNull)
                            continue;
                        if (vi.Initializer is MemberReferenceExpression im && im.MemberName == "_items" && CanonicalKey(im.Target) == listKey)
                        {
                            itemAliases.Add(vi.Name);
                            continue;
                        }
                        // 支持结构体元素逐字段写：`ref Vector2 ptr = ref list[count];` / `ref T ptr = ref items[count];`
                        if (vi.Initializer is DirectionExpression dir && dir.FieldDirection == FieldDirection.Ref
                            && dir.Expression is IndexerExpression refIdx
                            && IsListOrItemsIndexerTarget(refIdx.Target, listKey, itemAliases))
                        {
                            refElemAliases.Add(vi.Name);
                            continue;
                        }
                    }
                    continue;
                }
                if (s is ExpressionStatement es && es.Expression is AssignmentExpression assign && assign.Operator == AssignmentOperatorType.Assign)
                {
                    if (assign.Left is MemberReferenceExpression lmre && lmre.MemberName == "_size" && CanonicalKey(lmre.Target) == listKey)
                    {
                        sawSizeWrite = true;
                        continue;
                    }
                    if (assign.Left is IndexerExpression idxExpr && IsListOrItemsIndexerTarget(idxExpr.Target, listKey, itemAliases))
                    {
                        sawItemWrite = true;
                        continue;
                    }
                    // `ptr.x = point.x;` 经由 `ref T ptr = ref list[count];` 写入结构体元素字段
                    if (assign.Left is MemberReferenceExpression refFieldMre)
                    {
                        string rootId = ExtractRootIdentifier(refFieldMre.Target);
                        if (!string.IsNullOrEmpty(rootId) && refElemAliases.Contains(rootId))
                        {
                            sawItemWrite = true;
                            continue;
                        }
                    }
                    // 任何对无关字段/属性的写入都拒绝折叠，确保不吞掉真实副作用
                    if (!(assign.Left is IdentifierExpression))
                        return false;
                    continue;
                }
                // fastPath 内若出现外部方法调用或控制流语句则拒绝折叠
                return false;
            }

            return sawSizeWrite && sawItemWrite;
        }

        private bool IsListOrItemsIndexerTarget(Expression target, string listKey, HashSet<string> itemAliases)
        {
            if (target is IdentifierExpression id && itemAliases.Contains(id.Identifier))
                return true;
            if (target is MemberReferenceExpression im && im.MemberName == "_items" && CanonicalKey(im.Target) == listKey)
                return true;
            return CanonicalKey(target) == listKey;
        }

        /// <summary>
        /// 处理未被 Clear/Add 折叠但残余的 `list._items[i]` 直接索引访问，以及仅用于索引器的单用途局部变量 `T[] items = list._items;`。
        /// </summary>
        private void RewriteResidualListItemsAccesses(BlockStatement body)
        {
            // 1) 直接形式：`list._items[idx]` -> `list[idx]`
            foreach (IndexerExpression indexer in body.Descendants.OfType<IndexerExpression>().ToList())
            {
                if (indexer.Parent == null || indexer.Arguments.Count != 1)
                    continue;
                if (indexer.Target is MemberReferenceExpression mre && mre.MemberName == "_items" && IsListTarget(mre.Target))
                {
                    Expression listTarget = mre.Target.Detach();
                    indexer.Target.ReplaceWith(WrapTargetIfNeeded(listTarget));
                }
            }

            // 2) 单赋值局部形式：`T[] items = list._items;` 且所有对 `items` 的读取均仅在 `items[idx]` 索引器中（无其他如 `items + 4`、`items.Length` 或外部调用）
            var candidates = new List<(Statement DeclStmt, string LocalName, Expression ListExpr)>();
            foreach (VariableDeclarationStatement vds in body.Descendants.OfType<VariableDeclarationStatement>().ToList())
            {
                if (vds.Variables.Count != 1)
                    continue;
                VariableInitializer vi = vds.Variables.FirstOrNullObject();
                if (vi == null || vi.IsNull || vi.Initializer.IsNull)
                    continue;
                if (vi.Initializer is MemberReferenceExpression mre && mre.MemberName == "_items" && IsListTarget(mre.Target)
                    && IsSimpleReusableExpr(mre.Target))
                {
                    candidates.Add((vds, vi.Name, mre.Target));
                }
            }

            foreach (var cand in candidates)
            {
                if (cand.DeclStmt.Parent == null)
                    continue;

                // 确认该局部在方法体内无二次赋值，且所有引用均是 `items[idx]` 的 Target
                var refs = body.Descendants.OfType<IdentifierExpression>()
                    .Where(id => id.Identifier == cand.LocalName)
                    .ToList();
                if (refs.Count == 0)
                    continue;

                bool allIndexerTargets = true;
                foreach (IdentifierExpression id in refs)
                {
                    if (AstTypeHelper.IsAssignmentTarget(id))
                    {
                        allIndexerTargets = false;
                        break;
                    }
                    if (!(id.Parent is IndexerExpression idx && idx.Target == id && idx.Arguments.Count == 1))
                    {
                        allIndexerTargets = false;
                        break;
                    }
                }

                if (!allIndexerTargets)
                    continue;

                // 确认 list 变量本身在方法体内没有被重新赋值，防止替换后指向不同 List 实例
                string rootListId = ExtractRootIdentifier(cand.ListExpr);
                if (!string.IsNullOrEmpty(rootListId) && IsIdentifierReassignedInBody(body, rootListId, cand.DeclStmt))
                    continue;

                foreach (IdentifierExpression id in refs)
                {
                    id.ReplaceWith(WrapTargetIfNeeded(cand.ListExpr.Clone()));
                }
                cand.DeclStmt.Remove();
            }
        }

        private bool IsListTarget(Expression expr)
        {
            TypeSig sig = AstTypeHelper.TryInferExpressionType(expr, _scopeTypes, _currentType, _module);
            if (sig == null)
                return false;
            return AstTypeHelper.GetFullName(sig) == "System.Collections.Generic.List`1";
        }

        private bool BindOrMatchList(ref Expression listExpr, ref string listKey, Expression candidate)
        {
            if (candidate == null || candidate.IsNull || !IsSimpleReusableExpr(candidate))
                return false;
            if (!IsListTarget(candidate))
                return false;

            string key = CanonicalKey(candidate);
            if (string.IsNullOrEmpty(key))
                return false;

            if (listExpr == null)
            {
                listExpr = candidate;
                listKey = key;
                return true;
            }
            return string.Equals(listKey, key, StringComparison.Ordinal);
        }

        private static bool TryMatchListVersionPlusOneToTemp(Statement stmt, out Expression listExpr, out string tempName)
        {
            listExpr = null;
            tempName = null;
            if (stmt is VariableDeclarationStatement vds && vds.Variables.Count == 1)
            {
                VariableInitializer vi = vds.Variables.FirstOrNullObject();
                if (vi != null && !vi.Initializer.IsNull && TryMatchListFieldPlusOne(vi.Initializer, "_version", out listExpr))
                {
                    tempName = vi.Name;
                    return true;
                }
            }
            else if (stmt is ExpressionStatement es && es.Expression is AssignmentExpression assign
                && assign.Operator == AssignmentOperatorType.Assign
                && assign.Left is IdentifierExpression id
                && TryMatchListFieldPlusOne(assign.Right, "_version", out listExpr))
            {
                tempName = id.Identifier;
                return true;
            }
            return false;
        }

        private bool TryMatchListVersionStore(Statement stmt, string versionTmpName, out Expression listExpr)
        {
            listExpr = null;
            if (!(stmt is ExpressionStatement es))
                return false;

            if (es.Expression is UnaryOperatorExpression unary
                && (unary.Operator == UnaryOperatorType.Increment || unary.Operator == UnaryOperatorType.PostIncrement)
                && unary.Expression is MemberReferenceExpression umre && umre.MemberName == "_version")
            {
                listExpr = umre.Target;
                return true;
            }

            if (es.Expression is AssignmentExpression assign && assign.Left is MemberReferenceExpression mre && mre.MemberName == "_version")
            {
                if (assign.Operator == AssignmentOperatorType.Add && IsOneLiteral(assign.Right))
                {
                    listExpr = mre.Target;
                    return true;
                }
                if (assign.Operator == AssignmentOperatorType.Assign)
                {
                    if (TryMatchListFieldPlusOne(assign.Right, "_version", out Expression rhsList)
                        && CanonicalKey(rhsList) == CanonicalKey(mre.Target))
                    {
                        listExpr = mre.Target;
                        return true;
                    }
                    if (!string.IsNullOrEmpty(versionTmpName)
                        && assign.Right is IdentifierExpression rid && rid.Identifier == versionTmpName)
                    {
                        listExpr = mre.Target;
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool TryMatchListSizeReadToTemp(Statement stmt, out Expression listExpr, out string tempName)
        {
            listExpr = null;
            tempName = null;
            if (stmt is VariableDeclarationStatement vds && vds.Variables.Count == 1)
            {
                VariableInitializer vi = vds.Variables.FirstOrNullObject();
                if (vi != null && vi.Initializer is MemberReferenceExpression mre
                    && (mre.MemberName == "_size" || mre.MemberName == "Count"))
                {
                    listExpr = mre.Target;
                    tempName = vi.Name;
                    return true;
                }
            }
            else if (stmt is ExpressionStatement es && es.Expression is AssignmentExpression assign
                && assign.Operator == AssignmentOperatorType.Assign
                && assign.Left is IdentifierExpression id
                && assign.Right is MemberReferenceExpression mre
                && (mre.MemberName == "_size" || mre.MemberName == "Count"))
            {
                listExpr = mre.Target;
                tempName = id.Identifier;
                return true;
            }
            return false;
        }

        private static bool TryMatchListItemsReadToTemp(Statement stmt, out Expression listExpr, out string tempName)
        {
            listExpr = null;
            tempName = null;
            if (stmt is VariableDeclarationStatement vds && vds.Variables.Count == 1)
            {
                VariableInitializer vi = vds.Variables.FirstOrNullObject();
                if (vi != null && vi.Initializer is MemberReferenceExpression mre && mre.MemberName == "_items")
                {
                    listExpr = mre.Target;
                    tempName = vi.Name;
                    return true;
                }
            }
            else if (stmt is ExpressionStatement es && es.Expression is AssignmentExpression assign
                && assign.Operator == AssignmentOperatorType.Assign
                && assign.Left is IdentifierExpression id
                && assign.Right is MemberReferenceExpression mre && mre.MemberName == "_items")
            {
                listExpr = mre.Target;
                tempName = id.Identifier;
                return true;
            }
            return false;
        }

        private static bool TryMatchListSizeZeroStore(Statement stmt, out Expression listExpr)
        {
            listExpr = null;
            if (stmt is ExpressionStatement es && es.Expression is AssignmentExpression assign
                && assign.Operator == AssignmentOperatorType.Assign
                && assign.Left is MemberReferenceExpression mre && mre.MemberName == "_size"
                && AstTypeHelper.IsZeroIntegerLiteral(assign.Right))
            {
                listExpr = mre.Target;
                return true;
            }
            return false;
        }

        private bool TryExtractListFromArrayClearGuard(Statement stmt, out Expression listExpr)
        {
            listExpr = null;
            if (TryExtractListFromArrayClearCall(stmt, out listExpr))
                return true;

            if (stmt is IfElseStatement ifs && ifs.FalseStatement.IsNull)
            {
                Statement inner = UnwrapSingleStatement(ifs.TrueStatement);
                if (TryExtractListFromArrayClearCall(inner, out listExpr))
                    return true;
                if (inner is IfElseStatement nestedIf && nestedIf.FalseStatement.IsNull
                    && TryExtractListFromArrayClearCall(UnwrapSingleStatement(nestedIf.TrueStatement), out listExpr))
                    return true;
            }

            return false;
        }

        private bool TryExtractListFromArrayClearCall(Statement stmt, out Expression listExpr)
        {
            listExpr = null;
            if (!(stmt is ExpressionStatement es) || !(es.Expression is InvocationExpression inv))
                return false;
            if (!(inv.Target is MemberReferenceExpression mre) || mre.MemberName != "Clear")
                return false;
            string targetText = mre.Target.ToString();
            if (!targetText.EndsWith("Array", StringComparison.Ordinal))
                return false;
            if (inv.Arguments.Count < 1)
                return false;
            Expression firstArg = inv.Arguments.FirstOrNullObject();
            if (firstArg is MemberReferenceExpression argMre && argMre.MemberName == "_items" && IsListTarget(argMre.Target))
            {
                listExpr = argMre.Target;
                return true;
            }
            return false;
        }

        private bool IsArrayClearGuardForList(Statement stmt, string listKey, string sizeTmpName)
        {
            if (IsArrayClearCallForList(stmt, listKey))
                return true;

            if (stmt is IfElseStatement ifs && ifs.FalseStatement.IsNull)
            {
                Statement inner = UnwrapSingleStatement(ifs.TrueStatement);
                if (IsArrayClearCallForList(inner, listKey))
                    return true;
                if (inner is IfElseStatement nestedIf && nestedIf.FalseStatement.IsNull
                    && IsArrayClearCallForList(UnwrapSingleStatement(nestedIf.TrueStatement), listKey))
                    return true;
            }

            return false;
        }

        private bool IsArrayClearCallForList(Statement stmt, string listKey)
        {
            if (!(stmt is ExpressionStatement es) || !(es.Expression is InvocationExpression inv))
                return false;
            if (!(inv.Target is MemberReferenceExpression mre) || mre.MemberName != "Clear")
                return false;
            string targetText = mre.Target.ToString();
            if (!targetText.EndsWith("Array", StringComparison.Ordinal))
                return false;
            if (inv.Arguments.Count < 1)
                return false;
            Expression firstArg = inv.Arguments.FirstOrNullObject();
            if (firstArg is MemberReferenceExpression argMre && argMre.MemberName == "_items" && CanonicalKey(argMre.Target) == listKey)
                return true;
            return false;
        }

        private static bool TryMatchListFieldPlusOne(Expression expr, string fieldName, out Expression listExpr)
        {
            listExpr = null;
            expr = AstTypeHelper.UnwrapParentheses(expr);
            if (!(expr is BinaryOperatorExpression bin) || bin.Operator != BinaryOperatorType.Add)
                return false;

            if (bin.Left is MemberReferenceExpression lmre && lmre.MemberName == fieldName && IsOneLiteral(bin.Right))
            {
                listExpr = lmre.Target;
                return true;
            }
            if (bin.Right is MemberReferenceExpression rmre && rmre.MemberName == fieldName && IsOneLiteral(bin.Left))
            {
                listExpr = rmre.Target;
                return true;
            }
            return false;
        }

        private static bool IsOneLiteral(Expression expr)
        {
            expr = AstTypeHelper.UnwrapParentheses(expr);
            if (expr is PrimitiveExpression p && p.Value != null)
            {
                switch (p.Value)
                {
                    case int i: return i == 1;
                    case uint u: return u == 1;
                    case long l: return l == 1;
                }
            }
            return false;
        }

        private static bool TryExtractEmptyArrayTypeArg(MemberReferenceExpression mre, out AstType elemAstType)
        {
            elemAstType = null;

            // 途径 1：通过 IField 注解精确核实 DeclaringType 为 System.Array/EmptyArray`1<T>
            IField f = mre.Annotation<IField>();
            if (f?.DeclaringType != null)
            {
                TypeSig declSig = f.DeclaringType.ToTypeSig();
                if (declSig is GenericInstSig gis
                    && gis.GenericType != null
                    && gis.GenericType.FullName.EndsWith("EmptyArray`1", StringComparison.Ordinal)
                    && gis.GenericArguments.Count == 1)
                {
                    elemAstType = AstTypeHelper.CreateAstTypeFromTypeSig(gis.GenericArguments[0], true);
                    if (elemAstType != null)
                        return true;
                }
            }

            // 途径 2：通过 AST 的 TypeReferenceExpression 识别 `...EmptyArray<T>.Value`
            if (mre.Target is TypeReferenceExpression tre)
            {
                if (tre.Type is MemberType mt && mt.MemberName == "EmptyArray" && mt.TypeArguments.Count == 1)
                {
                    elemAstType = mt.TypeArguments.FirstOrNullObject().Clone();
                    return elemAstType != null && !elemAstType.IsNull;
                }
                if (tre.Type is SimpleType st && st.Identifier == "EmptyArray" && st.TypeArguments.Count == 1)
                {
                    elemAstType = st.TypeArguments.FirstOrNullObject().Clone();
                    return elemAstType != null && !elemAstType.IsNull;
                }
            }

            return false;
        }

        private bool IsStringMethod(InvocationExpression inv, MemberReferenceExpression mre)
        {
            IMethod m = inv.Annotation<IMethod>() ?? mre.Annotation<IMethod>();
            MethodDef md = m?.ResolveMethodDef();
            if (md?.DeclaringType != null)
            {
                if (md.DeclaringType.FullName != "System.String")
                    return false;
                return HasDefaultMemberAttribute(md.DeclaringType, "Chars");
            }
            return false;
        }

        private bool IsIndexerMethod(InvocationExpression inv, MemberReferenceExpression mre, string expectedName)
        {
            // 必须是实例调用（不是静态方法）
            if (mre.Target is TypeReferenceExpression)
                return false;

            IMethod m = inv.Annotation<IMethod>() ?? mre.Annotation<IMethod>();
            if (m == null)
                return false;
            if (m.Name?.String != expectedName || m.MethodSig == null || !m.MethodSig.HasThis)
                return false;

            MethodDef md = m.ResolveMethodDef();
            if (md == null || !md.IsSpecialName || mre.Target is BaseReferenceExpression)
                return false;

            TypeDef decl = md.DeclaringType;
            if (decl == null)
                return false;

            // 严格验证目标类型确实声明了匹配的索引器属性（含 getter）与 [DefaultMember(propName)]，避免对被裁剪元数据的桩类型产生 CS0021 / CS1546
            PropertyDef matchedProp = decl.Properties.FirstOrDefault(p =>
                (p.GetMethod == md || p.SetMethod == md) && (p.PropertySig?.Params?.Count ?? 0) >= 1);
            if (matchedProp == null || matchedProp.GetMethod == null)
                return false;

            return HasDefaultMemberAttribute(decl, matchedProp.Name?.String);
        }

        private static bool HasDefaultMemberAttribute(TypeDef typeDef, string expectedMemberName)
        {
            if (typeDef == null || string.IsNullOrEmpty(expectedMemberName))
                return false;

            for (TypeDef cur = typeDef; cur != null; cur = cur.BaseType?.ResolveTypeDef())
            {
                foreach (CustomAttribute ca in cur.CustomAttributes)
                {
                    if (ca.TypeFullName == "System.Reflection.DefaultMemberAttribute"
                        && ca.ConstructorArguments.Count == 1
                        && ca.ConstructorArguments[0].Value != null)
                    {
                        string attrVal = ca.ConstructorArguments[0].Value.ToString();
                        if (string.Equals(attrVal, expectedMemberName, StringComparison.Ordinal))
                            return true;
                    }
                }
            }

            return false;
        }

        private static bool TryMatchIsReferenceCheckToFlag(Statement stmt, out string flagName)
        {
            flagName = null;
            Expression rhs = null;
            if (stmt is VariableDeclarationStatement vds && vds.Variables.Count == 1)
            {
                VariableInitializer vi = vds.Variables.FirstOrNullObject();
                if (vi != null && !vi.Initializer.IsNull)
                {
                    flagName = vi.Name;
                    rhs = vi.Initializer;
                }
            }
            else if (stmt is ExpressionStatement es && es.Expression is AssignmentExpression assign
                && assign.Operator == AssignmentOperatorType.Assign
                && assign.Left is IdentifierExpression lid)
            {
                flagName = lid.Identifier;
                rhs = assign.Right;
            }

            return !string.IsNullOrEmpty(flagName) && IsReferenceOrContainsReferencesCall(rhs);
        }

        private static bool IsReferenceOrContainsReferencesCall(Expression expr)
        {
            expr = AstTypeHelper.UnwrapParentheses(expr);
            if (expr is UnaryOperatorExpression uo && uo.Operator == UnaryOperatorType.Not)
                expr = AstTypeHelper.UnwrapParentheses(uo.Expression);
            return expr is InvocationExpression inv
                && inv.Arguments.Count == 0
                && inv.Target is MemberReferenceExpression mre
                && mre.MemberName == "IsReferenceOrContainsReferences";
        }

        private bool TryMatchNet6InlineListClearBranch(Statement stmt, string listKey, string refCheckFlagName)
        {
            if (!(stmt is IfElseStatement ifs) || ifs.TrueStatement.IsNull)
                return false;

            Expression cond = AstTypeHelper.UnwrapParentheses(ifs.Condition);
            bool inverted = false;
            if (cond is UnaryOperatorExpression uo && uo.Operator == UnaryOperatorType.Not)
            {
                inverted = true;
                cond = AstTypeHelper.UnwrapParentheses(uo.Expression);
            }

            bool condMatches = (!string.IsNullOrEmpty(refCheckFlagName) && cond is IdentifierExpression cid && cid.Identifier == refCheckFlagName)
                || IsReferenceOrContainsReferencesCall(cond);
            if (!condMatches)
                return false;

            Statement refBranch = inverted ? ifs.FalseStatement : ifs.TrueStatement;
            Statement valBranch = inverted ? ifs.TrueStatement : ifs.FalseStatement;
            if (refBranch.IsNull)
                return false;

            // 值类型分支必须为空或仅含 `list._size = 0;`
            if (!valBranch.IsNull)
            {
                Statement valSingle = UnwrapSingleStatement(valBranch);
                if (!TryMatchListSizeZeroStore(valSingle, out Expression vz) || CanonicalKey(vz) != listKey)
                    return false;
            }

            // 引用类型分支只能由 `int n = list.Count;` / `list._size = 0;` / `if (n > 0) Array.Clear(list._items, 0, n);` 构成
            var refStmts = refBranch is BlockStatement rb ? rb.Statements.ToList() : new List<Statement> { refBranch };
            if (refStmts.Count == 0 || refStmts.Count > 4)
                return false;

            bool sawZero = false;
            bool sawClear = false;
            string localSizeName = null;
            foreach (Statement rs in refStmts)
            {
                if (TryMatchListSizeReadToTemp(rs, out Expression lsr, out string sTmp) && CanonicalKey(lsr) == listKey)
                {
                    localSizeName = sTmp;
                    continue;
                }
                if (TryMatchListSizeZeroStore(rs, out Expression lsz) && CanonicalKey(lsz) == listKey)
                {
                    sawZero = true;
                    continue;
                }
                if (IsArrayClearGuardForList(rs, listKey, localSizeName))
                {
                    sawClear = true;
                    continue;
                }
                return false;
            }

            return sawZero && sawClear;
        }

        private void EliminateRedundantStructFieldCopiesRecursive(BlockStatement block)
        {
            if (block == null || block.IsNull)
                return;

            foreach (Statement stmt in block.Statements.ToList())
            {
                switch (stmt)
                {
                    case BlockStatement b:
                        EliminateRedundantStructFieldCopiesRecursive(b);
                        break;
                    case IfElseStatement ifs:
                        if (ifs.TrueStatement is BlockStatement tb) EliminateRedundantStructFieldCopiesRecursive(tb);
                        if (ifs.FalseStatement is BlockStatement fb) EliminateRedundantStructFieldCopiesRecursive(fb);
                        break;
                    case WhileStatement ws when ws.EmbeddedStatement is BlockStatement wb:
                        EliminateRedundantStructFieldCopiesRecursive(wb);
                        break;
                    case DoWhileStatement dws when dws.EmbeddedStatement is BlockStatement dwb:
                        EliminateRedundantStructFieldCopiesRecursive(dwb);
                        break;
                    case ForStatement fs when fs.EmbeddedStatement is BlockStatement fsb:
                        EliminateRedundantStructFieldCopiesRecursive(fsb);
                        break;
                    case ForeachStatement fes when fes.EmbeddedStatement is BlockStatement feb:
                        EliminateRedundantStructFieldCopiesRecursive(feb);
                        break;
                    case TryCatchStatement tcs:
                        EliminateRedundantStructFieldCopiesRecursive(tcs.TryBlock);
                        foreach (var cc in tcs.CatchClauses) EliminateRedundantStructFieldCopiesRecursive(cc.Body);
                        if (!tcs.FinallyBlock.IsNull) EliminateRedundantStructFieldCopiesRecursive(tcs.FinallyBlock);
                        break;
                }
            }

            // 收集块内单赋值数组别名（如 `Keyframe[] array3 = array2;`）
            var arrAliases = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Statement s in block.Statements)
            {
                if (s is VariableDeclarationStatement vds && vds.Variables.Count == 1)
                {
                    VariableInitializer vi = vds.Variables.FirstOrNullObject();
                    if (vi != null && !vi.IsNull && vi.Initializer is IdentifierExpression rhsId && !string.IsNullOrEmpty(vi.Name))
                        arrAliases[vi.Name] = rhsId.Identifier;
                }
            }

            string ResolveAlias(string name)
            {
                for (int d = 0; d < 4 && !string.IsNullOrEmpty(name); d++)
                {
                    if (!arrAliases.TryGetValue(name, out string next) || next == name)
                        break;
                    name = next;
                }
                return name;
            }

            var stmts = block.Statements.ToList();

            // Pass A: `dst = src;` 紧跟 `dst.f = src.f;`（完全冗余的结构体尾字段拷贝，如 `this._axis_k__BackingField = value; this._axis_k__BackingField.y = value.y;`）
            for (int i = 0; i < stmts.Count; i++)
            {
                if (stmts[i].Parent == null)
                    continue;
                if (!TryExtractSimpleAssign(stmts[i], out Expression dstExpr, out Expression srcExpr))
                    continue;
                if (!IsSimpleReusableExpr(dstExpr) || !IsSimpleReusableExpr(srcExpr))
                    continue;
                string dstKey = ExprKey(dstExpr);
                string srcKey = ExprKey(srcExpr);
                if (string.IsNullOrEmpty(dstKey) || string.IsNullOrEmpty(srcKey) || dstKey == srcKey)
                    continue;

                for (int j = i + 1; j < Math.Min(stmts.Count, i + 6); j++)
                {
                    if (stmts[j].Parent == null)
                        continue;
                    if (stmts[j] is ExpressionStatement es && es.Expression is AssignmentExpression asgn
                        && asgn.Operator == AssignmentOperatorType.Assign
                        && asgn.Left is MemberReferenceExpression lmre
                        && asgn.Right is MemberReferenceExpression rmre
                        && ExprKey(lmre.Target) == dstKey
                        && ExprKey(rmre.Target) == srcKey
                        && IsSameOrBackingFieldPair(lmre.MemberName, rmre.MemberName))
                    {
                        stmts[j].Remove();
                        continue;
                    }
                    break;
                }
            }

            // Pass B: `arr[idx] = src;` 前后相邻的 `ref T ptr = ref arrAlias[idx]; ptr.f = src.f;` 冗余尾字拷贝
            stmts = block.Statements.ToList();
            for (int i = 0; i < stmts.Count; i++)
            {
                if (stmts[i].Parent == null)
                    continue;
                if (!(stmts[i] is ExpressionStatement assignStmt)
                    || !(assignStmt.Expression is AssignmentExpression wholeAssign)
                    || wholeAssign.Operator != AssignmentOperatorType.Assign
                    || !(wholeAssign.Left is IndexerExpression wholeIdx)
                    || wholeIdx.Arguments.Count != 1
                    || !(wholeIdx.Target is IdentifierExpression wholeArrId)
                    || !(wholeAssign.Right is IdentifierExpression srcLocalId))
                {
                    continue;
                }

                string canonArr = ResolveAlias(wholeArrId.Identifier);
                string idxKey = ExprKey(wholeIdx.Arguments.FirstOrNullObject());
                string srcName = srcLocalId.Identifier;

                int winStart = Math.Max(0, i - 8);
                int winEnd = Math.Min(stmts.Count - 1, i + 8);
                for (int j = winStart; j <= winEnd - 1; j++)
                {
                    if (j == i || j + 1 == i)
                        continue;
                    if (stmts[j].Parent == null || stmts[j + 1].Parent == null)
                        continue;

                    if (TryMatchRedundantRefElementFieldCopy(stmts[j], stmts[j + 1], canonArr, idxKey, srcName, ResolveAlias, block))
                    {
                        // 确认 j 和 i 之间没有对 srcName 或 arr[idx] 进行其他修改
                        bool safe = true;
                        int lo = Math.Min(j, i) + 1;
                        int hi = Math.Max(j, i);
                        for (int m = lo; m < hi; m++)
                        {
                            if (m == j + 1 || stmts[m].Parent == null)
                                continue;
                            if (StatementMutatesIdentifierOrCallsExternal(stmts[m], srcName))
                            {
                                safe = false;
                                break;
                            }
                        }

                        if (safe)
                        {
                            stmts[j].Remove();
                            stmts[j + 1].Remove();
                            j++;
                        }
                    }
                }
            }
        }

        private static bool TryExtractSimpleAssign(Statement stmt, out Expression dst, out Expression src)
        {
            dst = null;
            src = null;
            if (stmt is VariableDeclarationStatement vds && vds.Variables.Count == 1)
            {
                VariableInitializer vi = vds.Variables.FirstOrNullObject();
                if (vi != null && !vi.IsNull && !vi.Initializer.IsNull)
                {
                    dst = new IdentifierExpression(vi.Name);
                    src = vi.Initializer;
                    return true;
                }
            }
            else if (stmt is ExpressionStatement es && es.Expression is AssignmentExpression asgn
                && asgn.Operator == AssignmentOperatorType.Assign)
            {
                dst = asgn.Left;
                src = asgn.Right;
                return true;
            }
            return false;
        }

        private static bool IsSameOrBackingFieldPair(string fieldName, string otherMemberName)
        {
            if (string.Equals(fieldName, otherMemberName, StringComparison.Ordinal))
                return true;
            // 匹配 `_StringValue_k__BackingField` <-> `StringValue` 或 `m_OutWeight` <-> `outWeight`
            string normA = NormalizeMemberName(fieldName);
            string normB = NormalizeMemberName(otherMemberName);
            return !string.IsNullOrEmpty(normA) && string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeMemberName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;
            const string suffix = "k__BackingField";
            if (name.EndsWith(suffix, StringComparison.Ordinal) && name.Length > suffix.Length + 2)
            {
                char first = name[0];
                char before = name[name.Length - suffix.Length - 1];
                if ((first == '_' && before == '_') || (first == '<' && before == '>'))
                    return name.Substring(1, name.Length - suffix.Length - 2);
            }
            if (name.StartsWith("m_", StringComparison.Ordinal) && name.Length > 2)
                return name.Substring(2);
            if (name.StartsWith("_", StringComparison.Ordinal) && name.Length > 1)
                return name.Substring(1);
            return name;
        }

        private static bool TryMatchRedundantRefElementFieldCopy(
            Statement refDeclStmt,
            Statement fieldAssignStmt,
            string canonArr,
            string idxKey,
            string srcName,
            Func<string, string> resolveAlias,
            BlockStatement enclosingBlock)
        {
            if (!(refDeclStmt is VariableDeclarationStatement vds) || vds.Variables.Count != 1)
                return false;
            VariableInitializer vi = vds.Variables.FirstOrNullObject();
            if (vi == null || vi.IsNull || !(vi.Initializer is DirectionExpression dir)
                || dir.FieldDirection != FieldDirection.Ref
                || !(dir.Expression is IndexerExpression refIdx)
                || refIdx.Arguments.Count != 1
                || !(refIdx.Target is IdentifierExpression refArrId))
            {
                return false;
            }

            if (resolveAlias(refArrId.Identifier) != canonArr)
                return false;
            if (ExprKey(refIdx.Arguments.FirstOrNullObject()) != idxKey)
                return false;

            if (!(fieldAssignStmt is ExpressionStatement es)
                || !(es.Expression is AssignmentExpression asgn)
                || asgn.Operator != AssignmentOperatorType.Assign
                || !(asgn.Left is MemberReferenceExpression lmre)
                || !(lmre.Target is IdentifierExpression ptrId)
                || ptrId.Identifier != vi.Name
                || !(asgn.Right is MemberReferenceExpression rmre)
                || !(rmre.Target is IdentifierExpression rhsRoot)
                || rhsRoot.Identifier != srcName)
            {
                return false;
            }

            if (!IsSameOrBackingFieldPair(lmre.MemberName, rmre.MemberName))
                return false;

            // 确认 `ptr` 在整个块内只在这条赋值语句中使用了这一次
            int refUses = enclosingBlock.Descendants.OfType<IdentifierExpression>().Count(id => id.Identifier == vi.Name);
            return refUses == 1;
        }

        private static bool StatementMutatesIdentifierOrCallsExternal(Statement stmt, string ident)
        {
            if (stmt.Descendants.OfType<InvocationExpression>().Any())
                return true;
            foreach (AssignmentExpression asgn in stmt.Descendants.OfType<AssignmentExpression>())
            {
                if (asgn.Left is IdentifierExpression lid && lid.Identifier == ident)
                    return true;
                if (asgn.Left is MemberReferenceExpression lmre && ExtractRootIdentifier(lmre.Target) == ident)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 还原 Unity 6000 / .NET 8+ 中 IL2CPP 内联 `new Span&lt;T&gt;(T[])` 产生的 `span = arr + 32;` 指针算术，
        /// 并将 `GeometryUtility.TestPlanesAABB(readOnlySpan, bounds)` 的实参还原为原始 `Plane[]` 数组（消除 CS0019 + CS1503）。
        /// </summary>
        private void RewriteSpanFromArrayAndGeometryUtilityRecursive(BlockStatement block)
        {
            if (block == null || block.IsNull)
                return;

            foreach (Statement stmt in block.Statements.ToList())
            {
                switch (stmt)
                {
                    case BlockStatement b:
                        RewriteSpanFromArrayAndGeometryUtilityRecursive(b);
                        break;
                    case IfElseStatement ifs:
                        if (ifs.TrueStatement is BlockStatement tb) RewriteSpanFromArrayAndGeometryUtilityRecursive(tb);
                        if (ifs.FalseStatement is BlockStatement fb) RewriteSpanFromArrayAndGeometryUtilityRecursive(fb);
                        break;
                    case WhileStatement ws when ws.EmbeddedStatement is BlockStatement wb:
                        RewriteSpanFromArrayAndGeometryUtilityRecursive(wb);
                        break;
                    case DoWhileStatement dws when dws.EmbeddedStatement is BlockStatement dwb:
                        RewriteSpanFromArrayAndGeometryUtilityRecursive(dwb);
                        break;
                    case ForStatement fs when fs.EmbeddedStatement is BlockStatement fsb:
                        RewriteSpanFromArrayAndGeometryUtilityRecursive(fsb);
                        break;
                    case ForeachStatement fes when fes.EmbeddedStatement is BlockStatement feb:
                        RewriteSpanFromArrayAndGeometryUtilityRecursive(feb);
                        break;
                    case TryCatchStatement tcs:
                        RewriteSpanFromArrayAndGeometryUtilityRecursive(tcs.TryBlock);
                        foreach (var cc in tcs.CatchClauses) RewriteSpanFromArrayAndGeometryUtilityRecursive(cc.Body);
                        if (!tcs.FinallyBlock.IsNull) RewriteSpanFromArrayAndGeometryUtilityRecursive(tcs.FinallyBlock);
                        break;
                }
            }

            // Step 1: 块内任何 `spanVar = arrExpr + 32`（或 32 位下 +16）改写为 `spanVar = new Span<T>(arrExpr)` / `new ReadOnlySpan<T>(arrExpr)`
            foreach (AssignmentExpression assign in block.Descendants.OfType<AssignmentExpression>().ToList())
            {
                if (assign.Parent == null || assign.Operator != AssignmentOperatorType.Assign)
                    continue;
                if (!(assign.Left is IdentifierExpression spanId))
                    continue;
                if (!TryGetSpanTypeSig(spanId.Identifier, out TypeSig spanSig, out bool isReadOnlySpan))
                    continue;
                if (TryExtractArrayFromDataOffsetAdd(assign.Right, out Expression arrExpr))
                {
                    AstType spanAstType = AstTypeHelper.CreateAstTypeFromTypeSig(spanSig, _fullyQualify);
                    if (spanAstType != null)
                    {
                        var newSpan = new ObjectCreateExpression(spanAstType, arrExpr.Clone());
                        assign.Right.ReplaceWith(newSpan);
                    }
                }
            }

            // Step 2: 折叠 `if (arr != null) { span = new Span<T>(arr); } else { span = default(Span<T>); }` -> `span = new Span<T>(arr);`
            // （.NET 规范中 `new Span<T>((T[])null)` 恒返回 `default(Span<T>)`，语义 100% 等价）
            var stmts = block.Statements.ToList();
            for (int i = 0; i < stmts.Count; i++)
            {
                if (stmts[i].Parent == null || !(stmts[i] is IfElseStatement ifs) || ifs.FalseStatement.IsNull)
                    continue;

                if (TryMatchNullGuardedNewSpan(ifs, out string spanVarName, out Expression newSpanExpr))
                {
                    var collapsed = new ExpressionStatement(
                        new AssignmentExpression(new IdentifierExpression(spanVarName), AssignmentOperatorType.Assign, newSpanExpr.Clone()));
                    ifs.ReplaceWith(collapsed);
                }
            }

            // Step 3: 追踪 `span -> arr`、`readOnlySpan -> span -> arr`，把 `GeometryUtility.TestPlanesAABB(readOnlySpan, bounds)` 还原为 `TestPlanesAABB(arr, bounds)`
            var spanToArray = new Dictionary<string, (Expression ArrExpr, List<Statement> SetupStmts)>(StringComparer.Ordinal);
            stmts = block.Statements.ToList();
            for (int i = 0; i < stmts.Count; i++)
            {
                Statement s = stmts[i];
                if (s.Parent == null)
                    continue;

                if (s is VariableDeclarationStatement vds && vds.Variables.Count == 1)
                {
                    VariableInitializer vi = vds.Variables.FirstOrNullObject();
                    if (vi == null || vi.IsNull)
                        continue;

                    if (vi.Initializer is DefaultValueExpression && TryGetSpanTypeSig(vi.Name, out _, out _))
                    {
                        spanToArray[vi.Name] = (null, new List<Statement> { s });
                        continue;
                    }
                    if (TryExtractArrayFromSpanCtor(vi.Initializer, out Expression a1))
                    {
                        spanToArray[vi.Name] = (a1, new List<Statement> { s });
                        continue;
                    }
                    if (vi.Initializer is IdentifierExpression srcSpanId && spanToArray.TryGetValue(srcSpanId.Identifier, out var srcEntry) && srcEntry.ArrExpr != null)
                    {
                        var chain = new List<Statement>(srcEntry.SetupStmts) { s };
                        spanToArray[vi.Name] = (srcEntry.ArrExpr, chain);
                        continue;
                    }
                }
                else if (s is ExpressionStatement es && es.Expression is AssignmentExpression asgn
                    && asgn.Operator == AssignmentOperatorType.Assign && asgn.Left is IdentifierExpression lhsId)
                {
                    if (TryExtractArrayFromSpanCtor(asgn.Right, out Expression a2))
                    {
                        var list = spanToArray.TryGetValue(lhsId.Identifier, out var prev) ? prev.SetupStmts : new List<Statement>();
                        list.Add(s);
                        spanToArray[lhsId.Identifier] = (a2, list);
                        continue;
                    }
                    if (asgn.Right is IdentifierExpression srcSpanId2 && spanToArray.TryGetValue(srcSpanId2.Identifier, out var srcEntry2) && srcEntry2.ArrExpr != null)
                    {
                        var list = new List<Statement>(srcEntry2.SetupStmts) { s };
                        spanToArray[lhsId.Identifier] = (srcEntry2.ArrExpr, list);
                        continue;
                    }
                }

                // 查找该语句内的 `GeometryUtility.TestPlanesAABB(spanArg, bounds)`
                foreach (InvocationExpression inv in s.Descendants.OfType<InvocationExpression>().ToList())
                {
                    if (inv.Arguments.Count != 2 || !(inv.Target is MemberReferenceExpression mre) || mre.MemberName != "TestPlanesAABB")
                        continue;
                    string targetStr = mre.Target?.ToString() ?? "";
                    if (!targetStr.EndsWith("GeometryUtility", StringComparison.Ordinal))
                        continue;

                    Expression firstArg = inv.Arguments.FirstOrNullObject();
                    if (firstArg is IdentifierExpression spanArgId
                        && spanToArray.TryGetValue(spanArgId.Identifier, out var entry)
                        && entry.ArrExpr != null)
                    {
                        firstArg.ReplaceWith(entry.ArrExpr.Clone());
                        // 若辅助 span / readOnlySpan 局部不再被任何其他地方读取，顺手清理掉冗余声明
                        CleanupUnusedSpanSetup(block, entry.SetupStmts);
                    }
                }
            }
        }

        private bool TryGetSpanTypeSig(string localName, out TypeSig spanSig, out bool isReadOnly)
        {
            spanSig = null;
            isReadOnly = false;
            if (_scopeTypes == null || !_scopeTypes.TryGetValue(localName, out TypeSig sig) || sig == null)
                return false;
            string fn = AstTypeHelper.GetFullName(sig);
            if (fn == "System.Span`1")
            {
                spanSig = sig;
                isReadOnly = false;
                return true;
            }
            if (fn == "System.ReadOnlySpan`1")
            {
                spanSig = sig;
                isReadOnly = true;
                return true;
            }
            return false;
        }

        private bool TryExtractArrayFromDataOffsetAdd(Expression expr, out Expression arrExpr)
        {
            arrExpr = null;
            expr = AstTypeHelper.UnwrapParentheses(expr);
            if (!(expr is BinaryOperatorExpression bin) || bin.Operator != BinaryOperatorType.Add)
                return false;

            if (!(bin.Right is PrimitiveExpression pe) || !TryGetInt64Primitive(pe, out long offset))
                return false;
            if (offset != 32 && offset != 16)
                return false;

            TypeSig leftSig = AstTypeHelper.TryInferExpressionType(bin.Left, _scopeTypes, _currentType, _module);
            if (leftSig == null)
                return false;
            leftSig = AstTypeHelper.UnwrapByRefAndPinned(leftSig);
            if (!(leftSig is SZArraySig))
                return false;

            arrExpr = bin.Left;
            return true;
        }

        private static bool TryGetInt64Primitive(PrimitiveExpression pe, out long value)
        {
            switch (pe.Value)
            {
                case int i: value = i; return true;
                case long l: value = l; return true;
                case uint ui: value = ui; return true;
                case ulong ul when ul <= long.MaxValue: value = (long)ul; return true;
                case short s: value = s; return true;
                case byte b: value = b; return true;
                default: value = 0; return false;
            }
        }

        private static bool TryExtractArrayFromSpanCtor(Expression expr, out Expression arrExpr)
        {
            arrExpr = null;
            if (expr is ObjectCreateExpression oce && oce.Arguments.Count == 1)
            {
                string tName = oce.Type?.ToString() ?? "";
                if (tName.Contains("Span<"))
                {
                    arrExpr = oce.Arguments.FirstOrNullObject();
                    return arrExpr != null && !arrExpr.IsNull;
                }
            }
            return false;
        }

        private static bool TryMatchNullGuardedNewSpan(IfElseStatement ifs, out string spanVarName, out Expression newSpanExpr)
        {
            spanVarName = null;
            newSpanExpr = null;

            Expression cond = AstTypeHelper.UnwrapParentheses(ifs.Condition);
            if (!(cond is BinaryOperatorExpression bin) || (bin.Operator != BinaryOperatorType.InEquality && bin.Operator != BinaryOperatorType.Equality))
                return false;

            Expression arrCondExpr = null;
            if (bin.Left is NullReferenceExpression) arrCondExpr = AstTypeHelper.UnwrapParentheses(bin.Right);
            else if (bin.Right is NullReferenceExpression) arrCondExpr = AstTypeHelper.UnwrapParentheses(bin.Left);
            if (arrCondExpr == null)
                return false;

            bool trueIsNonNull = bin.Operator == BinaryOperatorType.InEquality;
            Statement nonNullBranch = UnwrapSingleStatement(trueIsNonNull ? ifs.TrueStatement : ifs.FalseStatement);
            Statement nullBranch = UnwrapSingleStatement(trueIsNonNull ? ifs.FalseStatement : ifs.TrueStatement);

            if (!(nonNullBranch is ExpressionStatement es1) || !(es1.Expression is AssignmentExpression a1)
                || a1.Operator != AssignmentOperatorType.Assign || !(a1.Left is IdentifierExpression id1)
                || !TryExtractArrayFromSpanCtor(a1.Right, out Expression ctorArr))
                return false;

            if (ExprKey(ctorArr) != ExprKey(arrCondExpr))
                return false;

            if (!(nullBranch is ExpressionStatement es2) || !(es2.Expression is AssignmentExpression a2)
                || a2.Operator != AssignmentOperatorType.Assign || !(a2.Left is IdentifierExpression id2)
                || id2.Identifier != id1.Identifier
                || !(a2.Right is DefaultValueExpression))
                return false;

            spanVarName = id1.Identifier;
            newSpanExpr = a1.Right;
            return true;
        }

        private static void CleanupUnusedSpanSetup(BlockStatement block, List<Statement> setupStmts)
        {
            for (int i = setupStmts.Count - 1; i >= 0; i--)
            {
                Statement s = setupStmts[i];
                if (s.Parent == null)
                    continue;

                string varName = null;
                if (s is VariableDeclarationStatement vds && vds.Variables.Count == 1)
                    varName = vds.Variables.FirstOrNullObject()?.Name;
                else if (s is ExpressionStatement es && es.Expression is AssignmentExpression asgn && asgn.Left is IdentifierExpression id)
                    varName = id.Identifier;

                if (string.IsNullOrEmpty(varName))
                    continue;

                // 统计不在 setupStmts 内的引用次数
                bool usedElsewhere = false;
                foreach (IdentifierExpression idRef in block.Descendants.OfType<IdentifierExpression>())
                {
                    if (idRef.Identifier != varName)
                        continue;
                    bool insideSetup = false;
                    for (AstNode p = idRef; p != null && p != block; p = p.Parent)
                    {
                        if (p is Statement st && setupStmts.Contains(st))
                        {
                            insideSetup = true;
                            break;
                        }
                    }
                    if (!insideSetup)
                    {
                        usedElsewhere = true;
                        break;
                    }
                }

                if (!usedElsewhere)
                    s.Remove();
            }
        }

        private static Statement UnwrapSingleStatement(Statement stmt)
        {
            while (stmt is BlockStatement block && block.Statements.Count == 1)
                stmt = block.Statements.FirstOrNullObject();
            return stmt;
        }

        private static Expression StripNumericCast(Expression expr)
        {
            expr = AstTypeHelper.UnwrapParentheses(expr);
            while (expr is CastExpression cast && cast.Type is PrimitiveType)
                expr = AstTypeHelper.UnwrapParentheses(cast.Expression);
            return expr;
        }

        private static bool IsSimpleReusableExpr(Expression expr)
        {
            if (expr == null || expr.IsNull)
                return false;
            switch (expr)
            {
                case IdentifierExpression _:
                case ThisReferenceExpression _:
                case BaseReferenceExpression _:
                    return true;
                case MemberReferenceExpression mre:
                    return mre.Target is TypeReferenceExpression || IsSimpleReusableExpr(mre.Target);
                default:
                    return false;
            }
        }

        private static string ExprKey(Expression expr)
        {
            if (expr == null || expr.IsNull)
                return null;
            return expr.ToString().Trim();
        }

        private static string ExtractRootIdentifier(Expression expr)
        {
            while (expr is MemberReferenceExpression mre)
                expr = mre.Target;
            return expr is IdentifierExpression id ? id.Identifier : null;
        }

        private static bool IsIdentifierReassignedInBody(BlockStatement body, string ident, Statement ignoreDeclStmt)
        {
            foreach (AssignmentExpression assign in body.Descendants.OfType<AssignmentExpression>())
            {
                if (assign.Left is IdentifierExpression lid && lid.Identifier == ident)
                {
                    if (assign.Parent == ignoreDeclStmt)
                        continue;
                    return true;
                }
            }
            return false;
        }

        private static Expression WrapTargetIfNeeded(Expression expr)
        {
            if (expr is IdentifierExpression
                || expr is MemberReferenceExpression
                || expr is ThisReferenceExpression
                || expr is BaseReferenceExpression
                || expr is InvocationExpression
                || expr is IndexerExpression)
                return expr;
            return new ParenthesizedExpression(expr);
        }
    }
}
