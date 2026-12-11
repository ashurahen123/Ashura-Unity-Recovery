using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using ICSharpCode.NRefactory.CSharp;

namespace NetSpyAdapter.Transforms
{
    /// <summary>
    /// 将 IL2CPP/NetSpy 残留的 <c>RuntimeHelpers.InitializeArray(arr, fieldof(&lt;PrivateImplementationDetails&gt;::...).FieldHandle)</c>
    /// 真实还原为合法的 C# 数组字面量 <c>new T[] { ... }</c>（支持所有基元类型及枚举类型；对于超大型字节表采用无损
    /// <c>Convert.FromBase64String(...)</c>），既彻底恢复原始数据语义，又根除跨类型引用编译器辅助类引发的 CS0400/CS0103。
    /// </summary>
    internal sealed class StaticArrayInitializerTransform : DepthFirstAstVisitor
    {
        private const int MaxInlineLiteralElements = 2048;

        private readonly ModuleDef _module;
        private readonly TypeDef _currentType;
        private readonly bool _fullyQualify;
        private Dictionary<string, TypeSig> _scopeTypes;

        public StaticArrayInitializerTransform(ModuleDef module, TypeDef currentType, bool fullyQualify)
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
            _scopeTypes = prev;
        }

        public override void VisitConstructorDeclaration(ConstructorDeclaration constructorDeclaration)
        {
            var prev = _scopeTypes;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(constructorDeclaration);
            base.VisitConstructorDeclaration(constructorDeclaration);
            _scopeTypes = prev;
        }

        public override void VisitAccessor(Accessor accessor)
        {
            var prev = _scopeTypes;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(accessor);
            base.VisitAccessor(accessor);
            _scopeTypes = prev;
        }

        public override void VisitBlockStatement(BlockStatement blockStatement)
        {
            base.VisitBlockStatement(blockStatement);
            if (blockStatement == null || blockStatement.Statements.Count == 0)
                return;

            var statements = blockStatement.Statements.ToList();
            for (int i = 0; i < statements.Count; i++)
            {
                if (!(statements[i] is ExpressionStatement exprStmt) || exprStmt.Parent == null)
                    continue;

                if (!TryMatchInitializeArray(exprStmt.Expression, out Expression arrayArg, out FieldDef rvaField))
                    continue;

                if (rvaField == null || !rvaField.HasFieldRVA || rvaField.InitialValue == null || rvaField.InitialValue.Length == 0)
                    continue;

                byte[] rawData = rvaField.InitialValue;

                // 情况 1：尝试向左合并到同一 Block 内的 `T[] arr = new T[N];` 或 `arr = new T[N];`
                if (TryMergeWithPrecedingArrayCreation(statements, i, arrayArg, rawData))
                {
                    exprStmt.Remove();
                    continue;
                }

                // 情况 2：若数组创建不在紧邻同块（例如跨分支、参数传入或字段已创建），
                // 保持严格语义等价地改写为 Array.Copy(new T[] { ... }, arr, len) 或 Buffer.BlockCopy(Convert.FromBase64String(...), 0, arr, 0, bytes)。
                if (TryInferArrayElementType(arrayArg, out TypeSig elemSig))
                {
                    Statement replacement = BuildFallbackCopyStatement(arrayArg, elemSig, rawData);
                    if (replacement != null)
                        exprStmt.ReplaceWith(replacement);
                }
            }
        }

        private bool TryMatchInitializeArray(Expression expr, out Expression arrayArg, out FieldDef rvaField)
        {
            arrayArg = null;
            rvaField = null;

            expr = AstTypeHelper.UnwrapParentheses(expr);
            if (!(expr is InvocationExpression inv) || inv.Arguments.Count != 2)
                return false;

            IMethod methodRef = inv.Annotation<IMethod>() ?? (inv.Target as MemberReferenceExpression)?.Annotation<IMethod>();
            bool isInitArray = false;
            if (methodRef != null)
            {
                isInitArray = methodRef.Name?.String == "InitializeArray"
                              && methodRef.DeclaringType?.FullName == "System.Runtime.CompilerServices.RuntimeHelpers";
            }
            else if (inv.Target is MemberReferenceExpression mre && mre.MemberName == "InitializeArray")
            {
                string targetText = mre.Target?.ToString() ?? string.Empty;
                isInitArray = targetText.EndsWith("RuntimeHelpers", StringComparison.Ordinal);
            }

            if (!isInitArray)
                return false;

            var args = inv.Arguments.ToList();
            arrayArg = AstTypeHelper.UnwrapParentheses(args[0]);
            rvaField = ExtractRvaField(args[1]);
            return rvaField != null;
        }

        private FieldDef ExtractRvaField(Expression handleExpr)
        {
            handleExpr = AstTypeHelper.UnwrapParentheses(handleExpr);
            if (handleExpr == null)
                return null;

            // 直接在节点及其子孙节点中查找 IField 注解（ILSpy/NetSpy 的 fieldof(...) 或 MemberReference 均携带 IField 注解）
            foreach (AstNode node in handleExpr.DescendantsAndSelf)
            {
                IField fieldRef = node.Annotation<IField>();
                if (fieldRef != null)
                {
                    FieldDef fd = fieldRef.ResolveFieldDef();
                    if (fd != null && fd.HasFieldRVA && fd.InitialValue != null && fd.InitialValue.Length > 0)
                        return fd;
                }
            }

            // 兜底：若 AST 注解丢失但表达式文本包含字段名，从模块的 <PrivateImplementationDetails> 类型按名精确匹配
            if (_module != null)
            {
                string memberName = null;
                if (handleExpr is MemberReferenceExpression outerMre && outerMre.MemberName == "FieldHandle")
                    handleExpr = AstTypeHelper.UnwrapParentheses(outerMre.Target);

                if (handleExpr is InvocationExpression fieldOfInv && fieldOfInv.Arguments.Count == 1)
                    handleExpr = AstTypeHelper.UnwrapParentheses(fieldOfInv.Arguments.First());

                if (handleExpr is MemberReferenceExpression fieldMre)
                    memberName = fieldMre.MemberName;

                if (!string.IsNullOrEmpty(memberName))
                {
                    foreach (TypeDef td in _module.GetTypes())
                    {
                        if (td.Name?.String == null || (td.Name.String.IndexOf("PrivateImplementationDetails", StringComparison.Ordinal) < 0
                            && (td.Namespace?.String?.IndexOf("PrivateImplementationDetails", StringComparison.Ordinal) ?? -1) < 0))
                            continue;

                        foreach (FieldDef fd in td.Fields)
                        {
                            if (fd.HasFieldRVA && fd.InitialValue != null && fd.InitialValue.Length > 0
                                && (string.Equals(fd.Name?.String, memberName, StringComparison.Ordinal)
                                    || string.Equals(EscapeIdent(fd.Name?.String), memberName, StringComparison.Ordinal)))
                                return fd;
                        }
                    }
                }
            }

            return null;
        }

        private bool TryMergeWithPrecedingArrayCreation(List<Statement> statements, int initIndex, Expression arrayArg, byte[] rawData)
        {
            string targetIdent = ExtractSimpleTargetName(arrayArg);
            if (string.IsNullOrEmpty(targetIdent))
                return false;

            for (int j = initIndex - 1; j >= 0; j--)
            {
                Statement prev = statements[j];
                if (prev == null || prev.Parent == null)
                    continue;

                // 若遇到标签或控制流跳转，不再跨越继续回找（确保创建必先于初始化且无分支绕过）
                if (prev is LabelStatement || prev is GotoStatement || prev is IfElseStatement
                    || prev is SwitchStatement || prev is WhileStatement || prev is ForStatement
                    || prev is ForeachStatement || prev is DoWhileStatement || prev is TryCatchStatement
                    || prev is ReturnStatement || prev is ThrowStatement)
                    return false;

                ArrayCreateExpression arrayCreate = null;
                TypeSig elemSig = null;

                if (prev is VariableDeclarationStatement varDecl && varDecl.Variables.Count == 1)
                {
                    VariableInitializer vi = varDecl.Variables.First();
                    if (vi.Name == targetIdent && AstTypeHelper.UnwrapParentheses(vi.Initializer) is ArrayCreateExpression ace)
                    {
                        arrayCreate = ace;
                        elemSig = ExtractElementTypeFromArrayCreate(ace, varDecl.Type);
                    }
                }
                else if (prev is ExpressionStatement assignStmt
                         && assignStmt.Expression is AssignmentExpression assign
                         && assign.Operator == AssignmentOperatorType.Assign
                         && ExtractSimpleTargetName(assign.Left) == targetIdent
                         && AstTypeHelper.UnwrapParentheses(assign.Right) is ArrayCreateExpression ace2)
                {
                    arrayCreate = ace2;
                    elemSig = ExtractElementTypeFromArrayCreate(ace2, null) ?? TryInferArrayElementTypeOrNull(assign.Left);
                }

                if (arrayCreate != null)
                {
                    if (arrayCreate.Arguments.Count != 1 || !TryGetInt32Constant(arrayCreate.Arguments.First(), out int arrayLen) || arrayLen < 0)
                        return false;

                    if (elemSig == null && !TryInferArrayElementType(arrayArg, out elemSig))
                        return false;

                    Expression replacementExpr = BuildInitializedArrayExpression(arrayCreate, elemSig, arrayLen, rawData);
                    if (replacementExpr == null)
                        return false;

                    arrayCreate.ReplaceWith(replacementExpr);
                    return true;
                }

                // 中间语句如果读写了 targetIdent，放弃合并
                if (ReferencesIdentifier(prev, targetIdent))
                    return false;
            }

            return false;
        }

        private Expression BuildInitializedArrayExpression(ArrayCreateExpression originalCreate, TypeSig elemSig, int arrayLen, byte[] rawData)
        {
            if (elemSig == null || arrayLen < 0)
                return null;

            TypeSig unwrapped = AstTypeHelper.UnwrapByRefAndPinned(elemSig);
            if (unwrapped == null)
                return null;

            // 超大 byte[] 静态数据块（如混淆器字符串表）直接用无损 Convert.FromBase64String，避免产生几十万元素字面量
            if (unwrapped.ElementType == ElementType.U1 && arrayLen > MaxInlineLiteralElements)
            {
                byte[] exact = rawData.Length == arrayLen ? rawData : SliceOrPad(rawData, arrayLen);
                return BuildFromBase64Call(exact);
            }

            if (arrayLen > MaxInlineLiteralElements)
                return null;

            if (!TryDecodeElements(unwrapped, arrayLen, rawData, out List<Expression> elements))
                return null;

            var newCreate = new ArrayCreateExpression
            {
                Type = originalCreate.Type.Clone(),
                Initializer = new ArrayInitializerExpression(elements)
            };
            // C# 语法：有初始化器时，用 `new T[] { ... }` 而不是 `new T[N] { ... }`（或两者均可，`new T[] { ... }` 最惯用）
            newCreate.AdditionalArraySpecifiers.Add(new ArraySpecifier(0));
            return newCreate;
        }

        private Statement BuildFallbackCopyStatement(Expression arrayArg, TypeSig elemSig, byte[] rawData)
        {
            TypeSig unwrapped = AstTypeHelper.UnwrapByRefAndPinned(elemSig);
            if (unwrapped == null)
                return null;

            if (!TryGetElementByteSize(unwrapped, out int elemBytes) || elemBytes <= 0)
                return null;

            int elemCount = rawData.Length / elemBytes;
            if (elemCount <= 0)
                return null;

            // 大字节块使用 Buffer.BlockCopy(Convert.FromBase64String(...), 0, arr, 0, rawData.Length)
            if (elemCount > MaxInlineLiteralElements)
            {
                Expression b64 = BuildFromBase64Call(rawData);
                var blockCopy = new InvocationExpression(
                    new MemberReferenceExpression(BuildSystemTypeRef("Buffer"), "BlockCopy"),
                    b64,
                    new PrimitiveExpression(0),
                    arrayArg.Clone(),
                    new PrimitiveExpression(0),
                    new PrimitiveExpression(rawData.Length));
                return new ExpressionStatement(blockCopy);
            }

            if (!TryDecodeElements(unwrapped, elemCount, rawData, out List<Expression> elements))
                return null;

            AstType elemAstType = BuildAstType(unwrapped);
            if (elemAstType == null)
                return null;

            var literalArray = new ArrayCreateExpression
            {
                Type = elemAstType,
                Initializer = new ArrayInitializerExpression(elements)
            };
            literalArray.AdditionalArraySpecifiers.Add(new ArraySpecifier(0));

            var arrayCopy = new InvocationExpression(
                new MemberReferenceExpression(BuildSystemTypeRef("Array"), "Copy"),
                literalArray,
                arrayArg.Clone(),
                new PrimitiveExpression(elemCount));
            return new ExpressionStatement(arrayCopy);
        }

        private bool TryDecodeElements(TypeSig elemSig, int count, byte[] rawData, out List<Expression> elements)
        {
            elements = null;
            if (count == 0)
            {
                elements = new List<Expression>();
                return true;
            }

            TypeDef enumDef = null;
            ElementType primKind = elemSig.ElementType;
            if (primKind == ElementType.ValueType)
            {
                TypeDef td = elemSig.TryGetTypeDefOrRef()?.ResolveTypeDef();
                if (td != null && td.IsEnum)
                {
                    enumDef = td;
                    TypeSig underlying = td.GetEnumUnderlyingType();
                    if (underlying == null)
                        return false;
                    primKind = underlying.ElementType;
                }
                else
                {
                    return false;
                }
            }

            if (!TryGetPrimitiveByteSize(primKind, out int stride) || stride <= 0)
                return false;

            if (rawData.Length < count * stride)
                return false;

            Dictionary<long, string> enumNames = null;
            AstType enumAstType = null;
            if (enumDef != null)
            {
                enumNames = BuildEnumValueMap(enumDef);
                enumAstType = BuildAstType(elemSig);
                if (enumAstType == null)
                    return false;
            }

            var result = new List<Expression>(count);
            for (int i = 0; i < count; i++)
            {
                int off = i * stride;
                Expression elemExpr;

                if (enumDef != null)
                {
                    long rawVal = ReadSignedOrUnsignedAsInt64(rawData, off, primKind);
                    if (enumNames != null && enumNames.TryGetValue(rawVal, out string memberName))
                    {
                        elemExpr = new MemberReferenceExpression(new TypeReferenceExpression(enumAstType.Clone()), memberName);
                    }
                    else
                    {
                        Expression numExpr = BuildPrimitiveLiteral(rawData, off, primKind);
                        elemExpr = new CastExpression(enumAstType.Clone(), numExpr);
                    }
                }
                else
                {
                    elemExpr = BuildPrimitiveLiteral(rawData, off, primKind);
                }

                if (elemExpr == null)
                    return false;
                result.Add(elemExpr);
            }

            elements = result;
            return true;
        }

        private Expression BuildPrimitiveLiteral(byte[] data, int off, ElementType kind)
        {
            switch (kind)
            {
                case ElementType.Boolean:
                    return new PrimitiveExpression(data[off] != 0);
                case ElementType.U1:
                    return new PrimitiveExpression(data[off]);
                case ElementType.I1:
                    return new PrimitiveExpression(unchecked((sbyte)data[off]));
                case ElementType.Char:
                    return new PrimitiveExpression((char)BitConverter.ToUInt16(data, off));
                case ElementType.I2:
                    return new PrimitiveExpression(BitConverter.ToInt16(data, off));
                case ElementType.U2:
                    return new PrimitiveExpression(BitConverter.ToUInt16(data, off));
                case ElementType.I4:
                    return new PrimitiveExpression(BitConverter.ToInt32(data, off));
                case ElementType.U4:
                    return new PrimitiveExpression(BitConverter.ToUInt32(data, off));
                case ElementType.I8:
                    return new PrimitiveExpression(BitConverter.ToInt64(data, off));
                case ElementType.U8:
                    return new PrimitiveExpression(BitConverter.ToUInt64(data, off));
                case ElementType.R4:
                    {
                        float f = BitConverter.ToSingle(data, off);
                        if (float.IsNaN(f)) return new MemberReferenceExpression(new TypeReferenceExpression(new PrimitiveType("float")), "NaN");
                        if (float.IsPositiveInfinity(f)) return new MemberReferenceExpression(new TypeReferenceExpression(new PrimitiveType("float")), "PositiveInfinity");
                        if (float.IsNegativeInfinity(f)) return new MemberReferenceExpression(new TypeReferenceExpression(new PrimitiveType("float")), "NegativeInfinity");
                        return new PrimitiveExpression(f);
                    }
                case ElementType.R8:
                    {
                        double d = BitConverter.ToDouble(data, off);
                        if (double.IsNaN(d)) return new MemberReferenceExpression(new TypeReferenceExpression(new PrimitiveType("double")), "NaN");
                        if (double.IsPositiveInfinity(d)) return new MemberReferenceExpression(new TypeReferenceExpression(new PrimitiveType("double")), "PositiveInfinity");
                        if (double.IsNegativeInfinity(d)) return new MemberReferenceExpression(new TypeReferenceExpression(new PrimitiveType("double")), "NegativeInfinity");
                        return new PrimitiveExpression(d);
                    }
                default:
                    return null;
            }
        }

        private static long ReadSignedOrUnsignedAsInt64(byte[] data, int off, ElementType kind)
        {
            switch (kind)
            {
                case ElementType.I1: return unchecked((sbyte)data[off]);
                case ElementType.U1: return data[off];
                case ElementType.I2: return BitConverter.ToInt16(data, off);
                case ElementType.U2: return BitConverter.ToUInt16(data, off);
                case ElementType.I4: return BitConverter.ToInt32(data, off);
                case ElementType.U4: return BitConverter.ToUInt32(data, off);
                case ElementType.I8: return BitConverter.ToInt64(data, off);
                case ElementType.U8: return unchecked((long)BitConverter.ToUInt64(data, off));
                default: return 0;
            }
        }

        private static Dictionary<long, string> BuildEnumValueMap(TypeDef enumDef)
        {
            var map = new Dictionary<long, string>();
            foreach (FieldDef f in enumDef.Fields)
            {
                if (!f.IsStatic || !f.IsLiteral || f.Constant == null || f.Constant.Value == null)
                    continue;
                string name = f.Name?.String;
                if (string.IsNullOrEmpty(name) || !IsValidCSharpIdentifier(name))
                    continue;
                if (TryConvertConstantToInt64(f.Constant.Value, out long val) && !map.ContainsKey(val))
                    map[val] = name;
            }
            return map;
        }

        private static bool TryConvertConstantToInt64(object v, out long val)
        {
            switch (v)
            {
                case sbyte sb: val = sb; return true;
                case byte b: val = b; return true;
                case short s: val = s; return true;
                case ushort us: val = us; return true;
                case int i: val = i; return true;
                case uint ui: val = ui; return true;
                case long l: val = l; return true;
                case ulong ul: val = unchecked((long)ul); return true;
                default: val = 0; return false;
            }
        }

        private static bool TryGetElementByteSize(TypeSig sig, out int size)
        {
            if (sig.ElementType == ElementType.ValueType)
            {
                TypeDef td = sig.TryGetTypeDefOrRef()?.ResolveTypeDef();
                if (td != null && td.IsEnum && td.GetEnumUnderlyingType() is TypeSig under)
                    return TryGetPrimitiveByteSize(under.ElementType, out size);
                size = 0;
                return false;
            }
            return TryGetPrimitiveByteSize(sig.ElementType, out size);
        }

        private static bool TryGetPrimitiveByteSize(ElementType kind, out int size)
        {
            switch (kind)
            {
                case ElementType.Boolean:
                case ElementType.I1:
                case ElementType.U1:
                    size = 1; return true;
                case ElementType.Char:
                case ElementType.I2:
                case ElementType.U2:
                    size = 2; return true;
                case ElementType.I4:
                case ElementType.U4:
                case ElementType.R4:
                    size = 4; return true;
                case ElementType.I8:
                case ElementType.U8:
                case ElementType.R8:
                    size = 8; return true;
                default:
                    size = 0; return false;
            }
        }

        private Expression BuildFromBase64Call(byte[] data)
        {
            return new InvocationExpression(
                new MemberReferenceExpression(BuildSystemTypeRef("Convert"), "FromBase64String"),
                new PrimitiveExpression(Convert.ToBase64String(data)));
        }

        private TypeReferenceExpression BuildSystemTypeRef(string typeName)
        {
            AstType astType = _fullyQualify
                ? (AstType)new MemberType(new MemberType(new SimpleType("global"), "System") { IsDoubleColon = true }, typeName)
                : new MemberType(new SimpleType("System"), typeName);
            return new TypeReferenceExpression(astType);
        }

        private AstType BuildAstType(TypeSig sig)
        {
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
                default:
                    return AstTypeHelper.CreateAstTypeFromTypeSig(sig, _fullyQualify);
            }
        }

        private TypeSig ExtractElementTypeFromArrayCreate(ArrayCreateExpression ace, AstType declType)
        {
            TypeSig fromAnnot = ace.Annotation<TypeSig>();
            if (fromAnnot is SZArraySig sz)
                return sz.Next;

            ITypeDefOrRef typeRef = ace.Type?.Annotation<ITypeDefOrRef>();
            if (typeRef != null)
                return typeRef.ToTypeSig();

            TypeSig typeAnnot = ace.Type?.Annotation<TypeSig>();
            if (typeAnnot != null)
                return typeAnnot;

            if (ace.Type is PrimitiveType pt)
                return PrimitiveTypeNameToSig(pt.Keyword);

            if (declType != null)
            {
                TypeSig declSig = declType.Annotation<TypeSig>();
                if (declSig is SZArraySig dsz)
                    return dsz.Next;
            }

            return null;
        }

        private TypeSig TryInferArrayElementTypeOrNull(Expression expr)
        {
            return TryInferArrayElementType(expr, out TypeSig sig) ? sig : null;
        }

        private bool TryInferArrayElementType(Expression expr, out TypeSig elemSig)
        {
            elemSig = null;
            TypeSig arrSig = AstTypeHelper.TryInferExpressionType(expr, _scopeTypes, _currentType, _module);
            arrSig = AstTypeHelper.UnwrapByRefAndPinned(arrSig);
            if (arrSig is SZArraySig sz)
            {
                elemSig = sz.Next;
                return elemSig != null;
            }
            return false;
        }

        private TypeSig PrimitiveTypeNameToSig(string keyword)
        {
            if (_module == null || string.IsNullOrEmpty(keyword))
                return null;
            switch (keyword)
            {
                case "bool": return _module.CorLibTypes.Boolean;
                case "byte": return _module.CorLibTypes.Byte;
                case "sbyte": return _module.CorLibTypes.SByte;
                case "char": return _module.CorLibTypes.Char;
                case "short": return _module.CorLibTypes.Int16;
                case "ushort": return _module.CorLibTypes.UInt16;
                case "int": return _module.CorLibTypes.Int32;
                case "uint": return _module.CorLibTypes.UInt32;
                case "long": return _module.CorLibTypes.Int64;
                case "ulong": return _module.CorLibTypes.UInt64;
                case "float": return _module.CorLibTypes.Single;
                case "double": return _module.CorLibTypes.Double;
                default: return null;
            }
        }

        private static string ExtractSimpleTargetName(Expression expr)
        {
            expr = AstTypeHelper.UnwrapParentheses(expr);
            if (expr is IdentifierExpression id)
                return id.Identifier;
            return null;
        }

        private static bool ReferencesIdentifier(AstNode node, string ident)
        {
            foreach (AstNode desc in node.DescendantsAndSelf)
            {
                if (desc is IdentifierExpression id && id.Identifier == ident)
                    return true;
            }
            return false;
        }

        private static bool TryGetInt32Constant(Expression expr, out int val)
        {
            expr = AstTypeHelper.UnwrapParentheses(expr);
            if (expr is PrimitiveExpression prim && prim.Value != null)
            {
                switch (prim.Value)
                {
                    case int i: val = i; return true;
                    case uint ui when ui <= int.MaxValue: val = (int)ui; return true;
                    case long l when l >= 0 && l <= int.MaxValue: val = (int)l; return true;
                    case short s: val = s; return true;
                    case ushort us: val = us; return true;
                    case byte b: val = b; return true;
                }
            }
            val = 0;
            return false;
        }

        private static byte[] SliceOrPad(byte[] src, int len)
        {
            byte[] dst = new byte[len];
            Buffer.BlockCopy(src, 0, dst, 0, Math.Min(src.Length, len));
            return dst;
        }

        private static string EscapeIdent(string s)
        {
            if (string.IsNullOrEmpty(s))
                return s;
            char[] buf = new char[s.Length];
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                buf[i] = (char.IsLetterOrDigit(c) || c == '_') ? c : '_';
            }
            return new string(buf);
        }

        private static bool IsValidCSharpIdentifier(string s)
        {
            if (string.IsNullOrEmpty(s))
                return false;
            if (!(char.IsLetter(s[0]) || s[0] == '_'))
                return false;
            for (int i = 1; i < s.Length; i++)
            {
                if (!(char.IsLetterOrDigit(s[i]) || s[i] == '_'))
                    return false;
            }
            return true;
        }
    }
}
