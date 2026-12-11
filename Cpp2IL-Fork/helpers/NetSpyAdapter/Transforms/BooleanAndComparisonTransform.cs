using System;
using System.Collections.Generic;
using dnlib.DotNet;
using ICSharpCode.Decompiler.Ast;
using ICSharpCode.NRefactory.CSharp;

namespace NetSpyAdapter.Transforms
{
    /// <summary>
    /// Cleans up IL2CPP boolean-integer idioms, reference-to-zero comparisons (ReferenceNullTests),
    /// and zero-literal assignments/returns to non-primitive structs or reference types.
    /// </summary>
    internal sealed class BooleanAndComparisonTransform : DepthFirstAstVisitor
    {
        private readonly ModuleDef _module;
        private readonly TypeDef _currentType;
        private readonly bool _fullyQualify;
        private Dictionary<string, TypeSig> _scopeTypes;
        private TypeSig _currentReturnType;

        public BooleanAndComparisonTransform(ModuleDef module, TypeDef currentType, bool fullyQualify)
        {
            _module = module;
            _currentType = currentType;
            _fullyQualify = fullyQualify;
        }

        public override void VisitMethodDeclaration(MethodDeclaration methodDeclaration)
        {
            var prevScope = _scopeTypes;
            var prevRet = _currentReturnType;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(methodDeclaration);
            _currentReturnType = AstTypeHelper.TryGetTypeSigFromAstType(methodDeclaration.ReturnType);
            base.VisitMethodDeclaration(methodDeclaration);
            _scopeTypes = prevScope;
            _currentReturnType = prevRet;
        }

        public override void VisitConstructorDeclaration(ConstructorDeclaration constructorDeclaration)
        {
            var prevScope = _scopeTypes;
            var prevRet = _currentReturnType;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(constructorDeclaration);
            _currentReturnType = null;
            base.VisitConstructorDeclaration(constructorDeclaration);
            _scopeTypes = prevScope;
            _currentReturnType = prevRet;
        }

        public override void VisitAccessor(Accessor accessor)
        {
            var prevScope = _scopeTypes;
            var prevRet = _currentReturnType;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(accessor);
            if (accessor.Role == PropertyDeclaration.GetterRole && accessor.Parent is PropertyDeclaration propDecl)
                _currentReturnType = AstTypeHelper.TryGetTypeSigFromAstType(propDecl.ReturnType);
            else
                _currentReturnType = null;
            base.VisitAccessor(accessor);
            _scopeTypes = prevScope;
            _currentReturnType = prevRet;
        }

        public override void VisitUnaryOperatorExpression(UnaryOperatorExpression unary)
        {
            base.VisitUnaryOperatorExpression(unary);
            if (unary.Parent == null)
                return;

            // `~boolExpr` -> `!boolExpr`
            if (unary.Operator == UnaryOperatorType.BitNot)
            {
                var operandSig = AstTypeHelper.TryInferExpressionType(unary.Expression, _scopeTypes, _currentType, _module);
                if (AstTypeHelper.IsBoolType(operandSig))
                {
                    unary.Operator = UnaryOperatorType.Not;
                }
            }

            // `!(!expr)` -> `expr`
            if (unary.Operator == UnaryOperatorType.Not)
            {
                var inner = AstTypeHelper.UnwrapParentheses(unary.Expression);
                if (inner is UnaryOperatorExpression innerNot && innerNot.Operator == UnaryOperatorType.Not)
                {
                    unary.ReplaceWith(innerNot.Expression.Detach());
                    return;
                }
            }
        }

        public override void VisitBinaryOperatorExpression(BinaryOperatorExpression bin)
        {
            base.VisitBinaryOperatorExpression(bin);
            if (bin.Parent == null)
                return;

            if (bin.Operator != BinaryOperatorType.Equality && bin.Operator != BinaryOperatorType.InEquality)
                return;

            bool isEq = bin.Operator == BinaryOperatorType.Equality;

            // 1) Fold `(cond ? 1 : 0) == 0 / != 0 / == 1 / != 1 / == null / != null`
            if (TryFoldConditionalBoolInt(bin.Left, bin.Right, isEq, out var folded)
                || TryFoldConditionalBoolInt(bin.Right, bin.Left, isEq, out folded))
            {
                bin.ReplaceWith(folded);
                return;
            }

            // 2) Fold `expr == true`, `expr == false`, `expr != true`, `expr != false`
            if (TryFoldBoolLiteralComparison(bin.Left, bin.Right, isEq, out var boolFolded)
                || TryFoldBoolLiteralComparison(bin.Right, bin.Left, isEq, out boolFolded))
            {
                bin.ReplaceWith(boolFolded);
                return;
            }

            // 3) ReferenceNullTests: `refExpr == 0` / `refExpr != 0` -> `refExpr == null` / `refExpr != null`
            if (AstTypeHelper.IsZeroIntegerLiteral(bin.Right))
            {
                var leftSig = AstTypeHelper.TryInferExpressionType(bin.Left, _scopeTypes, _currentType, _module);
                if (AstTypeHelper.IsDefiniteReferenceType(leftSig))
                {
                    bin.Right.ReplaceWith(new NullReferenceExpression());
                    return;
                }
            }
            else if (AstTypeHelper.IsZeroIntegerLiteral(bin.Left))
            {
                var rightSig = AstTypeHelper.TryInferExpressionType(bin.Right, _scopeTypes, _currentType, _module);
                if (AstTypeHelper.IsDefiniteReferenceType(rightSig))
                {
                    bin.Left.ReplaceWith(new NullReferenceExpression());
                    return;
                }
            }
        }

        public override void VisitAssignmentExpression(AssignmentExpression assign)
        {
            base.VisitAssignmentExpression(assign);
            if (assign.Parent == null || assign.Operator != AssignmentOperatorType.Assign)
                return;

            var lhsSig = AstTypeHelper.TryInferExpressionType(assign.Left, _scopeTypes, _currentType, _module);
            if (lhsSig == null)
                return;

            FixValueForTargetType(assign.Right, lhsSig);
        }

        public override void VisitVariableInitializer(VariableInitializer initializer)
        {
            base.VisitVariableInitializer(initializer);
            if (initializer.Parent == null || initializer.Initializer.IsNull)
                return;

            TypeSig varSig = AstTypeHelper.TryGetTypeSigFromAnnotation(initializer);
            if (varSig == null && initializer.Parent is VariableDeclarationStatement vds)
                varSig = AstTypeHelper.TryGetTypeSigFromAstType(vds.Type);
            else if (varSig == null && initializer.Parent is FieldDeclaration fd)
                varSig = AstTypeHelper.TryGetTypeSigFromAstType(fd.ReturnType);

            if (varSig == null)
                return;

            FixValueForTargetType(initializer.Initializer, varSig);
        }

        public override void VisitReturnStatement(ReturnStatement returnStatement)
        {
            base.VisitReturnStatement(returnStatement);
            if (returnStatement.Parent == null || returnStatement.Expression.IsNull || _currentReturnType == null)
                return;

            FixValueForTargetType(returnStatement.Expression, _currentReturnType);
        }

        private void FixValueForTargetType(Expression valueExpr, TypeSig targetSig)
        {
            if (valueExpr == null || valueExpr.IsNull)
                return;

            // `structVar = 0` or `structVar = null` -> `default(T)` (never emit bare untyped `default` unless AST type construction fails)
            if (AstTypeHelper.IsNonPrimitiveStructType(targetSig))
            {
                var unwrapped = AstTypeHelper.UnwrapParentheses(valueExpr);
                if (AstTypeHelper.IsZeroIntegerLiteral(unwrapped) || unwrapped is NullReferenceExpression)
                {
                    var astType = AstTypeHelper.CreateAstTypeFromTypeSig(targetSig, _fullyQualify);
                    if (astType != null)
                        valueExpr.ReplaceWith(new DefaultValueExpression(astType));
                    else
                        valueExpr.ReplaceWith(new IdentifierExpression("default"));
                }
                return;
            }

            // `refVar = 0` -> `null` (exclude System.Object where boxing 0 might be valid, though usually ref null)
            if (AstTypeHelper.IsDefiniteReferenceType(targetSig)
                && targetSig.ElementType != ElementType.Object
                && AstTypeHelper.IsZeroIntegerLiteral(valueExpr))
            {
                valueExpr.ReplaceWith(new NullReferenceExpression());
            }
        }

        private static bool TryFoldConditionalBoolInt(Expression condSide, Expression constSide, bool isEq, out Expression result)
        {
            result = null;
            var condExpr = AstTypeHelper.UnwrapParentheses(condSide) as ConditionalExpression;
            if (condExpr == null)
                return false;

            if (!TryReadInt01(condExpr.TrueExpression, out int tVal) || !TryReadInt01(condExpr.FalseExpression, out int fVal))
                return false;
            if (tVal == fVal)
                return false;

            var cUnwrapped = AstTypeHelper.UnwrapParentheses(constSide);
            int cmpVal;
            if (cUnwrapped is NullReferenceExpression)
                cmpVal = 0;
            else if (!TryReadInt01(cUnwrapped, out cmpVal))
                return false;

            // Determine whether result is `cond` or `!cond`.
            bool matchesTrueBranch = isEq ? (tVal == cmpVal) : (tVal != cmpVal);
            var inner = condExpr.Condition.Detach();
            result = matchesTrueBranch ? inner : NegateExpression(inner);
            return true;
        }

        private static bool TryReadInt01(Expression expr, out int value)
        {
            value = -1;
            expr = AstTypeHelper.UnwrapParentheses(expr);
            if (expr is PrimitiveExpression p && p.Value != null)
            {
                switch (p.Value)
                {
                    case int i when i == 0 || i == 1: value = i; return true;
                    case uint u when u == 0 || u == 1: value = (int)u; return true;
                    case long l when l == 0 || l == 1: value = (int)l; return true;
                    case byte b when b == 0 || b == 1: value = b; return true;
                }
            }
            return false;
        }

        private static bool TryFoldBoolLiteralComparison(Expression exprSide, Expression litSide, bool isEq, out Expression result)
        {
            result = null;
            var unwrappedLit = AstTypeHelper.UnwrapParentheses(litSide);
            if (!(unwrappedLit is PrimitiveExpression prim) || !(prim.Value is bool b))
                return false;

            // Only fold when the other side is already clearly boolean (avoid changing `object == true` or `bool? == true`).
            var inner = AstTypeHelper.UnwrapParentheses(exprSide);
            bool clearlyBool = inner is UnaryOperatorExpression { Operator: UnaryOperatorType.Not }
                || (inner is BinaryOperatorExpression bo && (
                    bo.Operator == BinaryOperatorType.Equality || bo.Operator == BinaryOperatorType.InEquality
                    || bo.Operator == BinaryOperatorType.LessThan || bo.Operator == BinaryOperatorType.LessThanOrEqual
                    || bo.Operator == BinaryOperatorType.GreaterThan || bo.Operator == BinaryOperatorType.GreaterThanOrEqual
                    || bo.Operator == BinaryOperatorType.ConditionalAnd || bo.Operator == BinaryOperatorType.ConditionalOr));
            if (!clearlyBool)
                return false;

            bool keepPositive = isEq ? b : !b;
            var detached = exprSide.Detach();
            result = keepPositive ? detached : NegateExpression(detached);
            return true;
        }

        private static Expression NegateExpression(Expression expr)
        {
            var unwrapped = AstTypeHelper.UnwrapParentheses(expr);
            if (unwrapped is UnaryOperatorExpression u && u.Operator == UnaryOperatorType.Not)
                return u.Expression.Detach();
            if (unwrapped is IdentifierExpression || unwrapped is MemberReferenceExpression || unwrapped is InvocationExpression)
                return new UnaryOperatorExpression(UnaryOperatorType.Not, unwrapped.Detach());
            return new UnaryOperatorExpression(UnaryOperatorType.Not, new ParenthesizedExpression(unwrapped.Detach()));
        }
    }
}
