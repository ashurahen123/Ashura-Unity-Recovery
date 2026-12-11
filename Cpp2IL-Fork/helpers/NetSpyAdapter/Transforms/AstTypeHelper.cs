using System;
using System.Collections.Generic;
using dnlib.DotNet;
using ICSharpCode.Decompiler.ILAst;
using ICSharpCode.NRefactory.CSharp;

namespace NetSpyAdapter.Transforms
{
    /// <summary>
    /// Shared dnlib + NRefactory AST type inference helpers for semantic rewrite transforms.
    /// </summary>
    internal static class AstTypeHelper
    {
        public static TypeSig UnwrapByRefAndPinned(TypeSig sig)
        {
            while (sig != null)
            {
                if (sig is ByRefSig || sig is PinnedSig || sig is CModOptSig || sig is CModReqdSig)
                    sig = sig.Next;
                else
                    break;
            }
            return sig;
        }

        public static string GetFullName(ITypeDefOrRef typeRef)
        {
            if (typeRef == null)
                return null;
            return typeRef.FullName;
        }

        public static string GetFullName(TypeSig sig)
        {
            sig = UnwrapByRefAndPinned(sig);
            if (sig == null)
                return null;
            if (sig is GenericInstSig gis && gis.GenericType != null)
                return gis.GenericType.FullName;
            return sig.FullName;
        }

        public static bool IsZeroIntegerLiteral(Expression expr)
        {
            expr = UnwrapParentheses(expr);
            if (expr is PrimitiveExpression prim && prim.Value != null)
            {
                switch (prim.Value)
                {
                    case int i: return i == 0;
                    case uint u: return u == 0;
                    case long l: return l == 0;
                    case ulong ul: return ul == 0;
                    case short s: return s == 0;
                    case ushort us: return us == 0;
                    case byte b: return b == 0;
                    case sbyte sb: return sb == 0;
                }
            }
            return false;
        }

        public static bool TryGetFloatValue(Expression expr, out double value)
        {
            value = 0;
            expr = UnwrapParentheses(expr);
            if (expr is PrimitiveExpression prim && prim.Value != null)
            {
                switch (prim.Value)
                {
                    case float f: value = f; return true;
                    case double d: value = d; return true;
                    case int i: value = i; return true;
                    case long l: value = l; return true;
                }
            }
            if (expr is CastExpression cast && TryGetFloatValue(cast.Expression, out value))
                return true;
            if (expr is UnaryOperatorExpression unary && unary.Operator == UnaryOperatorType.Minus
                && TryGetFloatValue(unary.Expression, out var inner))
            {
                value = -inner;
                return true;
            }
            return false;
        }

        public static Expression UnwrapParentheses(Expression expr)
        {
            while (expr is ParenthesizedExpression paren)
                expr = paren.Expression;
            return expr;
        }

        public static bool IsAssignmentTarget(Expression expr)
        {
            AstNode current = expr;
            while (current.Parent is ParenthesizedExpression)
                current = current.Parent;

            if (current.Parent is AssignmentExpression assign && assign.Left == current)
                return true;
            if (current.Parent is DirectionExpression)
                return true;
            if (current.Parent is UnaryOperatorExpression unary &&
                (unary.Operator == UnaryOperatorType.Increment
                 || unary.Operator == UnaryOperatorType.Decrement
                 || unary.Operator == UnaryOperatorType.PostIncrement
                 || unary.Operator == UnaryOperatorType.PostDecrement
                 || unary.Operator == UnaryOperatorType.AddressOf))
                return true;
            return false;
        }

        public static Dictionary<string, TypeSig> CollectMethodScopeTypes(AstNode methodOrAccessor)
        {
            var map = new Dictionary<string, TypeSig>(StringComparer.Ordinal);
            if (methodOrAccessor == null)
                return map;

            // Collect parameters
            foreach (var paramDecl in methodOrAccessor.GetChildrenByRole(Roles.Parameter))
            {
                TypeSig sig = TryGetTypeSigFromParameter(paramDecl);
                if (sig != null && !string.IsNullOrEmpty(paramDecl.Name))
                    map[paramDecl.Name] = sig;
            }

            // For property setter, implicit `value` parameter
            if (methodOrAccessor is Accessor accessor && accessor.Role == PropertyDeclaration.SetterRole)
            {
                if (accessor.Parent is PropertyDeclaration propDecl)
                {
                    var propSig = TryGetTypeSigFromAstType(propDecl.ReturnType);
                    if (propSig != null)
                        map["value"] = propSig;
                }
            }

            // Collect declared locals across the body
            foreach (var node in methodOrAccessor.Descendants)
            {
                if (node is VariableDeclarationStatement vds)
                {
                    TypeSig declSig = TryGetTypeSigFromAstType(vds.Type);
                    foreach (var v in vds.Variables)
                    {
                        TypeSig sig = TryGetTypeSigFromAnnotation(v) ?? declSig;
                        if (sig != null && !string.IsNullOrEmpty(v.Name))
                            map[v.Name] = sig;
                    }
                }
                else if (node is ForeachStatement fe)
                {
                    TypeSig sig = TryGetTypeSigFromAnnotation(fe) ?? TryGetTypeSigFromAstType(fe.VariableType);
                    if (sig != null && !string.IsNullOrEmpty(fe.VariableName))
                        map[fe.VariableName] = sig;
                }
                else if (node is CatchClause cc && !string.IsNullOrEmpty(cc.VariableName))
                {
                    TypeSig sig = TryGetTypeSigFromAstType(cc.Type);
                    if (sig != null)
                        map[cc.VariableName] = sig;
                }
            }

            return map;
        }

        public static TypeSig TryGetTypeSigFromParameter(ParameterDeclaration paramDecl)
        {
            var p = paramDecl.Annotation<Parameter>();
            if (p != null && p.Type != null)
                return UnwrapByRefAndPinned(p.Type);
            return TryGetTypeSigFromAstType(paramDecl.Type);
        }

        public static TypeSig TryGetTypeSigFromAnnotation(AstNode node)
        {
            if (node == null)
                return null;

            var ilVar = node.Annotation<ILVariable>();
            if (ilVar != null && ilVar.Type != null)
                return UnwrapByRefAndPinned(ilVar.Type);

            var param = node.Annotation<Parameter>();
            if (param != null && param.Type != null)
                return UnwrapByRefAndPinned(param.Type);

            var field = node.Annotation<IField>();
            if (field != null && field.FieldSig != null)
                return UnwrapByRefAndPinned(field.FieldSig.Type);

            var prop = node.Annotation<PropertyDef>();
            if (prop != null && prop.PropertySig != null)
                return UnwrapByRefAndPinned(prop.PropertySig.RetType);

            var method = node.Annotation<IMethod>();
            if (method != null && method.MethodSig != null)
                return UnwrapByRefAndPinned(method.MethodSig.RetType);

            var sig = node.Annotation<TypeSig>();
            if (sig != null)
                return UnwrapByRefAndPinned(sig);

            var typeRef = node.Annotation<ITypeDefOrRef>();
            if (typeRef != null)
                return typeRef.ToTypeSig();

            return null;
        }

        public static TypeSig TryGetTypeSigFromAstType(AstType astType)
        {
            if (astType == null || astType.IsNull)
                return null;

            var sig = astType.Annotation<TypeSig>();
            if (sig != null)
                return UnwrapByRefAndPinned(sig);

            var typeRef = astType.Annotation<ITypeDefOrRef>();
            if (typeRef != null)
                return typeRef.ToTypeSig();

            if (astType is ComposedType composed)
            {
                var baseSig = TryGetTypeSigFromAstType(composed.BaseType);
                if (baseSig != null)
                {
                    foreach (var spec in composed.ArraySpecifiers)
                    {
                        baseSig = spec.Dimensions <= 1
                            ? (TypeSig)new SZArraySig(baseSig)
                            : new ArraySig(baseSig, (uint)spec.Dimensions);
                    }
                    return baseSig;
                }
            }

            return null;
        }

        public static TypeSig TryInferExpressionType(
            Expression expr,
            Dictionary<string, TypeSig> scopeTypes,
            TypeDef currentType,
            ModuleDef module)
        {
            if (expr == null || expr.IsNull)
                return null;

            expr = UnwrapParentheses(expr);

            if (expr is ThisReferenceExpression)
                return currentType != null ? currentType.ToTypeSig() : null;

            if (expr is BaseReferenceExpression)
                return currentType?.BaseType != null ? currentType.BaseType.ToTypeSig() : null;

            if (expr is PrimitiveExpression prim)
            {
                if (module == null || prim.Value == null)
                    return null;
                switch (prim.Value)
                {
                    case bool _: return module.CorLibTypes.Boolean;
                    case int _: return module.CorLibTypes.Int32;
                    case uint _: return module.CorLibTypes.UInt32;
                    case long _: return module.CorLibTypes.Int64;
                    case ulong _: return module.CorLibTypes.UInt64;
                    case float _: return module.CorLibTypes.Single;
                    case double _: return module.CorLibTypes.Double;
                    case string _: return module.CorLibTypes.String;
                    case char _: return module.CorLibTypes.Char;
                    case byte _: return module.CorLibTypes.Byte;
                    case sbyte _: return module.CorLibTypes.SByte;
                    case short _: return module.CorLibTypes.Int16;
                    case ushort _: return module.CorLibTypes.UInt16;
                }
                return null;
            }

            if (expr is IdentifierExpression idExpr)
            {
                var fromAnn = TryGetTypeSigFromAnnotation(idExpr);
                if (fromAnn != null)
                    return fromAnn;
                if (scopeTypes != null && scopeTypes.TryGetValue(idExpr.Identifier, out var localSig))
                    return localSig;
                return null;
            }

            if (expr is MemberReferenceExpression mre)
            {
                var fromAnn = TryGetTypeSigFromAnnotation(mre);
                if (fromAnn != null)
                    return fromAnn;
                return null;
            }

            if (expr is InvocationExpression inv)
            {
                var fromAnn = TryGetTypeSigFromAnnotation(inv) ?? TryGetTypeSigFromAnnotation(inv.Target);
                if (fromAnn != null)
                    return fromAnn;
                return null;
            }

            if (expr is IndexerExpression idx)
            {
                var fromAnn = TryGetTypeSigFromAnnotation(idx);
                if (fromAnn != null)
                    return fromAnn;
                var targetSig = TryInferExpressionType(idx.Target, scopeTypes, currentType, module);
                if (targetSig is ArraySigBase arraySig)
                    return UnwrapByRefAndPinned(arraySig.Next);
                return null;
            }

            if (expr is CastExpression cast)
                return TryGetTypeSigFromAstType(cast.Type);

            if (expr is AsExpression asExpr)
                return TryGetTypeSigFromAstType(asExpr.Type);

            if (expr is ObjectCreateExpression oce)
                return TryGetTypeSigFromAstType(oce.Type);

            if (expr is DefaultValueExpression dve)
                return TryGetTypeSigFromAstType(dve.Type);

            if (expr is ArrayCreateExpression ace)
            {
                var elemSig = TryGetTypeSigFromAstType(ace.Type);
                if (elemSig != null)
                    return new SZArraySig(elemSig);
            }

            if (expr is BinaryOperatorExpression bin)
            {
                switch (bin.Operator)
                {
                    case BinaryOperatorType.Equality:
                    case BinaryOperatorType.InEquality:
                    case BinaryOperatorType.LessThan:
                    case BinaryOperatorType.LessThanOrEqual:
                    case BinaryOperatorType.GreaterThan:
                    case BinaryOperatorType.GreaterThanOrEqual:
                    case BinaryOperatorType.ConditionalAnd:
                    case BinaryOperatorType.ConditionalOr:
                        return module != null ? module.CorLibTypes.Boolean : null;
                }
            }

            if (expr is UnaryOperatorExpression unary)
            {
                if (unary.Operator == UnaryOperatorType.Not)
                    return module != null ? module.CorLibTypes.Boolean : null;
                return TryInferExpressionType(unary.Expression, scopeTypes, currentType, module);
            }

            return TryGetTypeSigFromAnnotation(expr);
        }

        public static bool IsDefiniteReferenceType(TypeSig sig)
        {
            sig = UnwrapByRefAndPinned(sig);
            if (sig == null)
                return false;

            switch (sig.ElementType)
            {
                case ElementType.Class:
                case ElementType.String:
                case ElementType.Object:
                case ElementType.SZArray:
                case ElementType.Array:
                    return true;
                case ElementType.GenericInst:
                    var gis = (GenericInstSig)sig;
                    return gis.GenericType is ClassSig;
                default:
                    return false;
            }
        }

        public static bool IsNonPrimitiveStructType(TypeSig sig)
        {
            sig = UnwrapByRefAndPinned(sig);
            if (sig == null)
                return false;

            if (sig.ElementType == ElementType.ValueType)
            {
                var td = sig.TryGetTypeDef();
                if (td != null && td.IsEnum)
                    return false;
                var fn = sig.FullName;
                if (fn == "System.Decimal" || fn == "System.IntPtr" || fn == "System.UIntPtr"
                    || fn == "System.Void")
                    return false;
                return true;
            }

            if (sig.ElementType == ElementType.GenericInst)
            {
                var gis = (GenericInstSig)sig;
                if (gis.GenericType is ValueTypeSig)
                {
                    // System.Nullable<T> can be null, not forced to default(T) unless needed, though default works too.
                    return gis.GenericType.FullName != "System.Nullable`1";
                }
            }

            return false;
        }

        public static bool IsBoolType(TypeSig sig)
        {
            sig = UnwrapByRefAndPinned(sig);
            return sig != null && sig.ElementType == ElementType.Boolean;
        }

        public static AstType CreateAstTypeFromTypeSig(TypeSig sig, bool fullyQualify)
        {
            sig = UnwrapByRefAndPinned(sig);
            if (sig == null)
                return null;

            if (sig is GenericInstSig gis && gis.GenericType != null)
            {
                var baseType = CreateSimpleOrMemberType(gis.GenericType.FullName, fullyQualify);
                if (baseType == null)
                    return null;
                foreach (var arg in gis.GenericArguments)
                {
                    var argAst = CreateAstTypeFromTypeSig(arg, fullyQualify);
                    if (argAst == null)
                        return null;
                    if (baseType is MemberType mt)
                        mt.TypeArguments.Add(argAst);
                    else if (baseType is SimpleType st)
                        st.TypeArguments.Add(argAst);
                }
                return baseType;
            }

            switch (sig.ElementType)
            {
                case ElementType.Boolean: return new PrimitiveType("bool");
                case ElementType.U1: return new PrimitiveType("byte");
                case ElementType.I1: return new PrimitiveType("sbyte");
                case ElementType.Char: return new PrimitiveType("char");
                case ElementType.I2: return new PrimitiveType("short");
                case ElementType.U2: return new PrimitiveType("ushort");
                case ElementType.I4: return new PrimitiveType("int");
                case ElementType.U4: return new PrimitiveType("uint");
                case ElementType.I8: return new PrimitiveType("long");
                case ElementType.U8: return new PrimitiveType("ulong");
                case ElementType.R4: return new PrimitiveType("float");
                case ElementType.R8: return new PrimitiveType("double");
                case ElementType.String: return new PrimitiveType("string");
                case ElementType.Object: return new PrimitiveType("object");
            }

            if (sig is SZArraySig sz)
            {
                var elem = CreateAstTypeFromTypeSig(sz.Next, fullyQualify);
                if (elem == null)
                    return null;
                return elem.MakeArrayType();
            }

            return CreateSimpleOrMemberType(sig.FullName, fullyQualify);
        }

        public static AstType CreateSimpleOrMemberType(string fullName, bool fullyQualify)
        {
            if (string.IsNullOrEmpty(fullName))
                return null;

            // Strip generic arity suffix (`1, `2, etc.) from segments
            string normalized = fullName.Replace('/', '.');
            string[] parts = normalized.Split('.');
            AstType current = null;

            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                int tick = part.IndexOf('`');
                if (tick >= 0)
                    part = part.Substring(0, tick);

                if (string.IsNullOrEmpty(part))
                    return null;

                if (i == 0)
                {
                    current = fullyQualify
                        ? (AstType)new MemberType(new SimpleType("global"), part) { IsDoubleColon = true }
                        : new SimpleType(part);
                }
                else
                {
                    current = new MemberType(current, part);
                }
            }

            return current;
        }
    }
}
