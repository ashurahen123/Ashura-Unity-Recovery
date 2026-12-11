using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using ICSharpCode.Decompiler.Ast;
using ICSharpCode.NRefactory.CSharp;

namespace NetSpyAdapter.Transforms
{
    /// <summary>
    /// 方案 1 AST 后段矢量/SIMD 精细重构：
    /// 1) 折叠连续的矢量分量赋值/对象初始化（例如 `dst = new Vector3 { x = p.x }; dst.y = p.y; dst.z = p.z;`
    ///    或 `dst.x = a.x - b.x; dst.y = a.y - b.y; dst.z = a.z - b.z;`）还原为 `dst = p;` / `dst = a - b;` / `dst = new Vector3(vx, vy, vz);`；
    /// 2) 清理无效左值 `default(T).field = val;`（CS0131）；
    /// 3) 兜底还原残余 64-bit `long` 打包浮点常量赋给 `UnityEngine.Vector2` -> `new Vector2(loF, hiF)`。
    /// </summary>
    internal sealed class SimdAndVectorReconstructionTransform : DepthFirstAstVisitor
    {
        private static readonly Dictionary<string, string[]> VectorComponents = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            { "UnityEngine.Vector2", new[] { "x", "y" } },
            { "UnityEngine.Vector3", new[] { "x", "y", "z" } },
            { "UnityEngine.Vector4", new[] { "x", "y", "z", "w" } },
            { "UnityEngine.Color", new[] { "r", "g", "b", "a" } },
            { "UnityEngine.Quaternion", new[] { "x", "y", "z", "w" } },
        };

        private readonly ModuleDef _module;
        private readonly TypeDef _currentType;
        private readonly bool _fullyQualify;
        private Dictionary<string, TypeSig> _scopeTypes;

        public SimdAndVectorReconstructionTransform(ModuleDef module, TypeDef currentType, bool fullyQualify)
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
            RewriteBlockRecursive(methodDeclaration.Body);
            _scopeTypes = prev;
        }

        public override void VisitConstructorDeclaration(ConstructorDeclaration constructorDeclaration)
        {
            var prev = _scopeTypes;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(constructorDeclaration);
            base.VisitConstructorDeclaration(constructorDeclaration);
            RewriteBlockRecursive(constructorDeclaration.Body);
            _scopeTypes = prev;
        }

        public override void VisitAccessor(Accessor accessor)
        {
            var prev = _scopeTypes;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(accessor);
            base.VisitAccessor(accessor);
            RewriteBlockRecursive(accessor.Body);
            _scopeTypes = prev;
        }

        public override void VisitExpressionStatement(ExpressionStatement expressionStatement)
        {
            base.VisitExpressionStatement(expressionStatement);
            if (expressionStatement.Parent == null)
                return;

            // 2) 清理无效左值 `default(T).field = rhs;`（CS0131）
            if (expressionStatement.Expression is AssignmentExpression assign && IsRootedAtDefaultValue(assign.Left))
            {
                Expression rhs = assign.Right;
                if (IsPureExpression(rhs))
                {
                    expressionStatement.Remove();
                }
                else if (rhs is InvocationExpression || rhs is ObjectCreateExpression || rhs is AssignmentExpression)
                {
                    expressionStatement.Expression = rhs.Detach();
                }
                else
                {
                    expressionStatement.Remove();
                }
            }
        }

        public override void VisitAssignmentExpression(AssignmentExpression assign)
        {
            base.VisitAssignmentExpression(assign);
            if (assign.Parent == null || assign.Operator != AssignmentOperatorType.Assign)
                return;

            // 3) 残余 64-bit 打包浮点常量赋给 Vector2 -> new Vector2(loF, hiF)
            TypeSig lhsSig = AstTypeHelper.TryInferExpressionType(assign.Left, _scopeTypes, _currentType, _module);
            if (lhsSig != null && AstTypeHelper.GetFullName(lhsSig) == "UnityEngine.Vector2"
                && TryUnpackPackedVector2Literal(assign.Right, out float loF, out float hiF))
            {
                assign.Right.ReplaceWith(CreateVectorConstructor("UnityEngine.Vector2", new Expression[]
                {
                    new PrimitiveExpression(loF),
                    new PrimitiveExpression(hiF)
                }));
            }
        }

        public override void VisitVariableInitializer(VariableInitializer vi)
        {
            base.VisitVariableInitializer(vi);
            if (vi.Parent == null || vi.Initializer.IsNull)
                return;

            TypeSig varSig = AstTypeHelper.TryGetTypeSigFromAnnotation(vi);
            if (varSig == null && vi.Parent is VariableDeclarationStatement vds)
                varSig = AstTypeHelper.TryGetTypeSigFromAstType(vds.Type);

            if (varSig != null && AstTypeHelper.GetFullName(varSig) == "UnityEngine.Vector2"
                && TryUnpackPackedVector2Literal(vi.Initializer, out float loF, out float hiF))
            {
                vi.Initializer.ReplaceWith(CreateVectorConstructor("UnityEngine.Vector2", new Expression[]
                {
                    new PrimitiveExpression(loF),
                    new PrimitiveExpression(hiF)
                }));
            }
        }

        private void RewriteBlockRecursive(BlockStatement block)
        {
            if (block == null || block.IsNull)
                return;

            foreach (Statement stmt in block.Statements.ToList())
            {
                RecurseNested(stmt);
            }

            var stmts = block.Statements.ToList();
            for (int i = 0; i < stmts.Count; i++)
            {
                if (stmts[i].Parent == null)
                    continue;

                if (TryCollapseComponentAssignments(stmts, i, out int consumed))
                {
                    i += consumed - 1;
                }
            }
        }

        private void RecurseNested(Statement stmt)
        {
            switch (stmt)
            {
                case BlockStatement b: RewriteBlockRecursive(b); break;
                case IfElseStatement ifs:
                    if (ifs.TrueStatement is BlockStatement tb) RewriteBlockRecursive(tb);
                    else if (!ifs.TrueStatement.IsNull) RecurseNested(ifs.TrueStatement);
                    if (ifs.FalseStatement is BlockStatement fb) RewriteBlockRecursive(fb);
                    else if (!ifs.FalseStatement.IsNull) RecurseNested(ifs.FalseStatement);
                    break;
                case WhileStatement ws:
                    if (ws.EmbeddedStatement is BlockStatement wb) RewriteBlockRecursive(wb);
                    break;
                case DoWhileStatement dws:
                    if (dws.EmbeddedStatement is BlockStatement dwb) RewriteBlockRecursive(dwb);
                    break;
                case ForStatement fs:
                    if (fs.EmbeddedStatement is BlockStatement forB) RewriteBlockRecursive(forB);
                    break;
                case ForeachStatement fes:
                    if (fes.EmbeddedStatement is BlockStatement feB) RewriteBlockRecursive(feB);
                    break;
                case TryCatchStatement tcs:
                    RewriteBlockRecursive(tcs.TryBlock);
                    foreach (var cc in tcs.CatchClauses) RewriteBlockRecursive(cc.Body);
                    if (!tcs.FinallyBlock.IsNull) RewriteBlockRecursive(tcs.FinallyBlock);
                    break;
            }
        }

        /// <summary>
        /// 折叠连续的对同一矢量目标的全分量初始化或赋值：
        /// 形态 A：`dst = new Vector3 { x = vx }; dst.y = vy; dst.z = vz;`
        /// 形态 B：`Vector3 v = new Vector3 { x = vx }; v.y = vy; v.z = vz;`
        /// 形态 C：`dst.x = vx; dst.y = vy; dst.z = vz;`
        /// 当分量同源（`src.x, src.y, src.z`）时折叠为 `dst = src;`；
        /// 当分量是同运算符矢量运算时折叠为 `dst = a +/- b;` 或 `dst = a * s;`；
        /// 否则折叠为 `dst = new Vector3(vx, vy, vz);`。
        /// </summary>
        private bool TryCollapseComponentAssignments(List<Statement> stmts, int start, out int consumed)
        {
            consumed = 0;

            if (!TryMatchFirstComponentWrite(
                stmts[start],
                out bool isVarDecl,
                out VariableDeclarationStatement varDeclStmt,
                out Expression targetExpr,
                out string vectorTypeName,
                out string firstCompName,
                out Expression firstValue,
                out bool cameFromObjectInitializer))
            {
                return false;
            }

            if (!VectorComponents.TryGetValue(vectorTypeName, out string[] comps))
                return false;
            if (firstCompName != comps[0])
                return false;

            int need = comps.Length;
            if (start + need > stmts.Count)
                return false;

            string targetKey = targetExpr.ToString().Trim();
            if (string.IsNullOrEmpty(targetKey))
                return false;

            var compValues = new Expression[need];
            compValues[0] = firstValue;

            for (int k = 1; k < need; k++)
            {
                if (!TryMatchSimpleComponentWrite(stmts[start + k], targetKey, comps[k], out Expression val))
                    return false;
                compValues[k] = val;
            }

            // 如果首句不是 `new T { x = ... }` 而是普通 `dst.x = ...; dst.y = ...; dst.z = ...;`，
            // 检查能否进一步化简为整矢量赋值或矢量算术；若目标本身是简单变量/字段也可安全合并为 `dst = new T(...)`
            Expression replacementRhs = TryFoldComponentExpressions(vectorTypeName, comps, compValues)
                ?? CreateVectorConstructor(vectorTypeName, compValues.Select(v => v.Clone()).ToArray());

            if (!cameFromObjectInitializer && replacementRhs is ObjectCreateExpression)
            {
                // 避免当 compValues[k] 引用了 dst 自身（如 `v.x = v.x + 1; v.y = v.x; ...`）造成求值顺序偏差
                for (int k = 1; k < need; k++)
                {
                    if (ReferencesTarget(compValues[k], targetKey))
                        return false;
                }
            }
            else if (cameFromObjectInitializer)
            {
                for (int k = 1; k < need; k++)
                {
                    if (ReferencesTarget(compValues[k], targetKey))
                        return false;
                }
            }

            if (isVarDecl && varDeclStmt != null)
            {
                VariableInitializer vi = varDeclStmt.Variables.FirstOrNullObject();
                vi.Initializer.ReplaceWith(replacementRhs);
            }
            else
            {
                var newAssign = new ExpressionStatement(
                    new AssignmentExpression(targetExpr.Clone(), AssignmentOperatorType.Assign, replacementRhs));
                stmts[start].ReplaceWith(newAssign);
            }

            for (int k = 1; k < need; k++)
            {
                if (stmts[start + k].Parent != null)
                    stmts[start + k].Remove();
            }

            consumed = need;
            return true;
        }

        private bool TryMatchFirstComponentWrite(
            Statement stmt,
            out bool isVarDecl,
            out VariableDeclarationStatement varDeclStmt,
            out Expression targetExpr,
            out string vectorTypeName,
            out string compName,
            out Expression valueExpr,
            out bool cameFromObjInit)
        {
            isVarDecl = false;
            varDeclStmt = null;
            targetExpr = null;
            vectorTypeName = null;
            compName = null;
            valueExpr = null;
            cameFromObjInit = false;

            // 形态 B：`Vector3 v = new Vector3 { x = vx };`
            if (stmt is VariableDeclarationStatement vds && vds.Variables.Count == 1)
            {
                VariableInitializer vi = vds.Variables.FirstOrNullObject();
                if (vi != null && !vi.Initializer.IsNull
                    && TryMatchSingleFieldObjectInit(vi.Initializer, out vectorTypeName, out compName, out valueExpr))
                {
                    isVarDecl = true;
                    varDeclStmt = vds;
                    targetExpr = new IdentifierExpression(vi.Name);
                    cameFromObjInit = true;
                    return true;
                }
                return false;
            }

            if (!(stmt is ExpressionStatement es) || !(es.Expression is AssignmentExpression assign)
                || assign.Operator != AssignmentOperatorType.Assign)
                return false;

            // 形态 A：`dst = new Vector3 { x = vx };`
            if (TryMatchSingleFieldObjectInit(assign.Right, out vectorTypeName, out compName, out valueExpr)
                && IsPureLValueTarget(assign.Left))
            {
                targetExpr = assign.Left;
                cameFromObjInit = true;
                return true;
            }

            // 形态 C：`dst.x = vx;`
            if (assign.Left is MemberReferenceExpression mre && IsPureLValueTarget(mre.Target))
            {
                TypeSig targetSig = AstTypeHelper.TryInferExpressionType(mre.Target, _scopeTypes, _currentType, _module);
                string fn = targetSig != null ? AstTypeHelper.GetFullName(targetSig) : null;
                if (fn != null && VectorComponents.ContainsKey(fn))
                {
                    targetExpr = mre.Target;
                    vectorTypeName = fn;
                    compName = mre.MemberName;
                    valueExpr = assign.Right;
                    cameFromObjInit = false;
                    return true;
                }
            }

            return false;
        }

        private bool TryMatchSingleFieldObjectInit(
            Expression expr,
            out string vectorTypeName,
            out string compName,
            out Expression valueExpr)
        {
            vectorTypeName = null;
            compName = null;
            valueExpr = null;

            if (!(expr is ObjectCreateExpression oce) || oce.Arguments.Count != 0)
                return false;
            if (oce.Initializer.IsNull || oce.Initializer.Elements.Count != 1)
                return false;

            TypeSig sig = AstTypeHelper.TryGetTypeSigFromAstType(oce.Type);
            string fn = sig != null ? AstTypeHelper.GetFullName(sig) : NormalizeTypeText(oce.Type.ToString());
            if (fn == null || !VectorComponents.ContainsKey(fn))
                return false;

            Expression elem = oce.Initializer.Elements.FirstOrNullObject();
            if (!(elem is NamedExpression ne))
                return false;

            vectorTypeName = fn;
            compName = ne.Name;
            valueExpr = ne.Expression;
            return true;
        }

        private static bool TryMatchSimpleComponentWrite(Statement stmt, string targetKey, string expectedComp, out Expression valueExpr)
        {
            valueExpr = null;
            if (!(stmt is ExpressionStatement es) || !(es.Expression is AssignmentExpression assign)
                || assign.Operator != AssignmentOperatorType.Assign)
                return false;
            if (!(assign.Left is MemberReferenceExpression mre) || mre.MemberName != expectedComp)
                return false;
            if (mre.Target.ToString().Trim() != targetKey)
                return false;

            valueExpr = assign.Right;
            return true;
        }

        /// <summary>
        /// 若全部有序分量是同一同类型表达式 `src.x, src.y, src.z` 则折叠为 `src`；
        /// 若全部是 `a.c +/- b.c` 则折叠为 `a +/- b`；若全部是 `a.c * s` 或 `s * a.c` 则折叠为 `a * s`。
        /// </summary>
        private Expression TryFoldComponentExpressions(string vectorTypeName, string[] comps, Expression[] values)
        {
            // 1) 同源复制：`src.x, src.y, src.z` -> `src`
            if (TryExtractCommonVectorSource(vectorTypeName, comps, values, out Expression sameSrc))
                return sameSrc.Clone();

            // 仅对支持 +/-/* 运算符重载的 Vector2/Vector3/Vector4/Color 做矢量算术折叠（排除 Quaternion）
            if (vectorTypeName == "UnityEngine.Quaternion")
                return null;

            // 2) 同运算符逐分量二元运算
            if (values.All(v => AstTypeHelper.UnwrapParentheses(v) is BinaryOperatorExpression))
            {
                var bins = values.Select(v => (BinaryOperatorExpression)AstTypeHelper.UnwrapParentheses(v)).ToArray();
                BinaryOperatorType op = bins[0].Operator;
                if (bins.All(b => b.Operator == op))
                {
                    if (op == BinaryOperatorType.Add || op == BinaryOperatorType.Subtract)
                    {
                        var lefts = bins.Select(b => b.Left).ToArray();
                        var rights = bins.Select(b => b.Right).ToArray();
                        if (TryExtractCommonVectorSource(vectorTypeName, comps, lefts, out Expression lhsVec)
                            && TryExtractCommonVectorSource(vectorTypeName, comps, rights, out Expression rhsVec))
                        {
                            return new BinaryOperatorExpression(lhsVec.Clone(), op, rhsVec.Clone());
                        }
                    }
                    else if (op == BinaryOperatorType.Multiply || op == BinaryOperatorType.Divide)
                    {
                        var lefts = bins.Select(b => b.Left).ToArray();
                        var rights = bins.Select(b => b.Right).ToArray();
                        if (TryExtractCommonVectorSource(vectorTypeName, comps, lefts, out Expression lhsVec)
                            && AllSameScalarExpr(rights, out Expression scalarR))
                        {
                            return new BinaryOperatorExpression(lhsVec.Clone(), op, scalarR.Clone());
                        }
                        if (op == BinaryOperatorType.Multiply
                            && AllSameScalarExpr(lefts, out Expression scalarL)
                            && TryExtractCommonVectorSource(vectorTypeName, comps, rights, out Expression rhsVec))
                        {
                            return new BinaryOperatorExpression(scalarL.Clone(), op, rhsVec.Clone());
                        }
                    }
                }
            }

            return null;
        }

        private bool TryExtractCommonVectorSource(string expectedTypeName, string[] comps, Expression[] exprs, out Expression commonSrc)
        {
            commonSrc = null;
            string commonKey = null;

            for (int i = 0; i < comps.Length; i++)
            {
                Expression e = AstTypeHelper.UnwrapParentheses(exprs[i]);
                if (!(e is MemberReferenceExpression mre) || mre.MemberName != comps[i])
                    return false;
                if (!IsPureLValueTarget(mre.Target))
                    return false;

                TypeSig sig = AstTypeHelper.TryInferExpressionType(mre.Target, _scopeTypes, _currentType, _module);
                if (sig == null || AstTypeHelper.GetFullName(sig) != expectedTypeName)
                    return false;

                string key = mre.Target.ToString().Trim();
                if (commonSrc == null)
                {
                    commonSrc = mre.Target;
                    commonKey = key;
                }
                else if (key != commonKey)
                {
                    return false;
                }
            }

            return commonSrc != null;
        }

        private static bool AllSameScalarExpr(Expression[] exprs, out Expression common)
        {
            common = null;
            string key = null;
            for (int i = 0; i < exprs.Length; i++)
            {
                Expression e = AstTypeHelper.UnwrapParentheses(exprs[i]);
                if (!IsPureExpression(e))
                    return false;
                string k = e.ToString().Trim();
                if (common == null) { common = e; key = k; }
                else if (k != key) return false;
            }
            return common != null;
        }

        private ObjectCreateExpression CreateVectorConstructor(string fullTypeName, Expression[] args)
        {
            AstType astType = AstTypeHelper.CreateSimpleOrMemberType(fullTypeName, _fullyQualify);
            var oce = new ObjectCreateExpression(astType);
            foreach (Expression a in args)
                oce.Arguments.Add(a);
            return oce;
        }

        private static bool TryUnpackPackedVector2Literal(Expression expr, out float loF, out float hiF)
        {
            loF = 0f;
            hiF = 0f;
            expr = AstTypeHelper.UnwrapParentheses(expr);
            if (!(expr is PrimitiveExpression prim) || !(prim.Value is long lv) || lv == 0)
                return false;

            ulong bits = unchecked((ulong)lv);
            int loBits = unchecked((int)(bits & 0xFFFFFFFFUL));
            int hiBits = unchecked((int)(bits >> 32));
            loF = BitConverter.Int32BitsToSingle(loBits);
            hiF = BitConverter.Int32BitsToSingle(hiBits);

            return IsPlausibleFloat(loF) && IsPlausibleFloat(hiF);
        }

        private static bool IsPlausibleFloat(float f)
        {
            if (float.IsNaN(f) || float.IsInfinity(f))
                return false;
            if (f == 0f)
                return true;
            float abs = Math.Abs(f);
            return abs >= 1e-6f && abs <= 1e7f;
        }

        private static bool IsRootedAtDefaultValue(Expression expr)
        {
            while (expr is MemberReferenceExpression mre)
                expr = AstTypeHelper.UnwrapParentheses(mre.Target);
            return expr is DefaultValueExpression;
        }

        private static bool IsPureLValueTarget(Expression expr)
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
                    return mre.Target is TypeReferenceExpression || IsPureLValueTarget(mre.Target);
                default:
                    return false;
            }
        }

        private static bool IsPureExpression(Expression expr)
        {
            if (expr == null || expr.IsNull)
                return false;
            switch (expr)
            {
                case PrimitiveExpression _:
                case NullReferenceExpression _:
                case IdentifierExpression _:
                case ThisReferenceExpression _:
                case DefaultValueExpression _:
                    return true;
                case ParenthesizedExpression p:
                    return IsPureExpression(p.Expression);
                case MemberReferenceExpression mre:
                    return mre.Target is TypeReferenceExpression || IsPureExpression(mre.Target);
                case CastExpression cast:
                    return IsPureExpression(cast.Expression);
                case UnaryOperatorExpression u:
                    return u.Operator is UnaryOperatorType.Minus or UnaryOperatorType.Plus or UnaryOperatorType.Not or UnaryOperatorType.BitNot
                        && IsPureExpression(u.Expression);
                default:
                    return false;
            }
        }

        private static bool ReferencesTarget(Expression expr, string targetKey)
        {
            if (expr == null || expr.IsNull)
                return false;
            if (expr.ToString().Trim() == targetKey)
                return true;
            foreach (AstNode child in expr.Descendants)
            {
                if (child is Expression ce && ce.ToString().Trim() == targetKey)
                    return true;
            }
            return false;
        }

        private static string NormalizeTypeText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return null;
            text = text.Trim();
            if (text.StartsWith("global::", StringComparison.Ordinal))
                text = text.Substring("global::".Length);
            return text;
        }
    }
}
