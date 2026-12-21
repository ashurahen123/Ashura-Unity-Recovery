using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using ICSharpCode.Decompiler.Ast;
using ICSharpCode.NRefactory.CSharp;

namespace NetSpyAdapter.Transforms
{
    /// <summary>
    /// Fixes structural/compilability issues emitted by NetSpy on stripped Unity/IL2CPP assemblies:
    /// 1) Strips stripped-out runtime-internal attributes (MethodImpl/...) causing CS0234.
    /// 2) Drops redundant `using` directives pointing to escaped compiler/obfuscator namespaces (CS0246 under FullyQualifyAllTypes).
    /// 3) Removes illegal initializers on non-auto properties (CS8050).
    /// 4) Folds constant integer casts that overflow in checked context (CS0221 / CS0220).
    /// 5) Promotes private fields of compiler-generated state machines/closures to internal so outer class initializers compile (CS0122).
    /// 6) Replaces unbound escaped generic parameter placeholders `typeof(_0)` / `typeof(__0)` with `typeof(object)` (CS0246).
    /// 7) Disambiguates empty private nested structs that collide with sibling method names (CS0102).
    /// 8) Strips stray `ref` on right-hand side of non-ref assignments (CS8373 / CS8172).
    /// </summary>
    internal sealed class CompilabilityAndAttributeCleanupTransform : DepthFirstAstVisitor
    {
        private static readonly HashSet<string> StrippableInternalAttributes = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.Runtime.CompilerServices.MethodImplAttribute",
            "System.Runtime.InteropServices.MarshalAsAttribute",
            "System.Runtime.InteropServices.InAttribute",
            "System.Runtime.InteropServices.OutAttribute",
            "System.Runtime.CompilerServices.TupleElementNamesAttribute",
            "System.Runtime.CompilerServices.IndexerNameAttribute",
            "System.Runtime.InteropServices.DefaultCharSetAttribute",
        };

        private static readonly Regex CompilerGenNestedRegex = new Regex(
            @"(?:[>_]d__\d+|[<>_]{2}c(?:__DisplayClass.*)?|DisplayClass\d+_\d+)$",
            RegexOptions.Compiled);

        private static readonly Regex UnboundGenericPlaceholderRegex = new Regex(
            @"^[!_]+\d+$",
            RegexOptions.Compiled);

        private readonly ModuleDef _module;
        private readonly bool _fullyQualify;
        private readonly HashSet<string> _escapedSpecialNamespaces;
        private readonly Dictionary<string, bool> _attrResolvableCache = new Dictionary<string, bool>(StringComparer.Ordinal);
        private readonly Stack<HashSet<string>> _genericParamScopes = new Stack<HashSet<string>>();

        public CompilabilityAndAttributeCleanupTransform(ModuleDef module, bool fullyQualify, HashSet<string> escapedSpecialNamespaces)
        {
            _module = module;
            _fullyQualify = fullyQualify;
            _escapedSpecialNamespaces = escapedSpecialNamespaces;
        }

        public override void VisitUsingDeclaration(UsingDeclaration usingDeclaration)
        {
            base.VisitUsingDeclaration(usingDeclaration);
            if (!_fullyQualify || usingDeclaration.Parent == null)
                return;

            string ns = usingDeclaration.Namespace;
            if (string.IsNullOrEmpty(ns))
                return;

            if ((_escapedSpecialNamespaces != null && _escapedSpecialNamespaces.Contains(ns))
                || ns.IndexOf("PrivateImplementationDetails", StringComparison.Ordinal) >= 0
                || ns.IndexOf('<') >= 0
                || ns.IndexOf('{') >= 0)
            {
                usingDeclaration.Remove();
            }
        }

        public override void VisitAttributeSection(AttributeSection attributeSection)
        {
            base.VisitAttributeSection(attributeSection);
            if (attributeSection.Parent == null)
                return;

            foreach (var attr in attributeSection.Attributes.ToList())
            {
                if (ShouldDropAttribute(attr))
                    attr.Remove();
            }

            if (attributeSection.Attributes.Count == 0)
                attributeSection.Remove();
        }

        public override void VisitTypeDeclaration(TypeDeclaration typeDeclaration)
        {
            var scope = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tp in typeDeclaration.TypeParameters)
            {
                if (!string.IsNullOrEmpty(tp.Name))
                    scope.Add(tp.Name);
            }
            _genericParamScopes.Push(scope);

            // 5) Promote private fields on compiler-generated nested state machines/closures to internal.
            if (IsCompilerGeneratedNestedType(typeDeclaration))
            {
                foreach (var fieldDecl in typeDeclaration.Members.OfType<FieldDeclaration>())
                {
                    if ((fieldDecl.Modifiers & Modifiers.Private) != 0)
                    {
                        fieldDecl.Modifiers = (fieldDecl.Modifiers & ~Modifiers.Private) | Modifiers.Internal;
                    }
                    else if ((fieldDecl.Modifiers & (Modifiers.Public | Modifiers.Internal | Modifiers.Protected)) == 0)
                    {
                        fieldDecl.Modifiers |= Modifiers.Internal;
                    }
                }
            }

            // 7) Disambiguate empty private nested structs/classes colliding with sibling method names (CS0102).
            DisambiguateCollidingNestedTypes(typeDeclaration);

            base.VisitTypeDeclaration(typeDeclaration);

            // 9) Synthesize missing `: base(default(...))` ctor when IL2CPP stripped derived type's instance ctor
            //    while base class has no accessible parameterless ctor (CS7036, e.g. ES3Type_*Array : ES3ArrayType).
            SynthesizeMissingBaseConstructorIfNeeded(typeDeclaration);

            // 10) Reconcile obfuscated explicit interface property names (e.g. UniTask `AsyncTriggerBase<T>.bjd.Prev` -> `uhh`)
            //     and emit explicit interface property forwarders when an obfuscator renamed an interface property (`tyl`)
            //     and the implementing class property (`tyt`) differently while both share the same IL accessor name (`get_SkinSet`) (CS0539 / CS0535).
            ReconcileExplicitInterfacePropertyNames(typeDeclaration);
            SynthesizeRenamedInterfacePropertyForwarders(typeDeclaration);

            // 11) Lower C# 8 Default Interface Methods (DIM) for Unity/mscorlib runtime compatibility (CS8701 / CS0535 / CS0738):
            //     strip DIM bodies on interfaces and synthesize exact explicit forwarding implementations on implementing classes/structs.
            LowerDefaultInterfaceMethods(typeDeclaration);

            _genericParamScopes.Pop();
        }

        public override void VisitMethodDeclaration(MethodDeclaration methodDeclaration)
        {
            var scope = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tp in methodDeclaration.TypeParameters)
            {
                if (!string.IsNullOrEmpty(tp.Name))
                    scope.Add(tp.Name);
            }
            _genericParamScopes.Push(scope);

            // Restore obfuscated explicit interface method name from IL MethodImpl (.override) metadata (CS0539 / CS0535).
            if (!methodDeclaration.PrivateImplementationType.IsNull)
            {
                var md = methodDeclaration.Annotation<MethodDef>();
                if (md != null && md.Overrides.Count == 1 && md.Overrides[0].MethodDeclaration != null)
                {
                    string expected = ExtractSimpleMemberName(md.Overrides[0].MethodDeclaration.Name.String);
                    if (!string.IsNullOrEmpty(expected) && methodDeclaration.Name != expected)
                        methodDeclaration.Name = expected;
                }
            }

            // CS0412: Parameters and locals cannot share the same name as a method type parameter.
            if (scope.Count > 0)
            {
                DisambiguateMethodTypeParamCollisions(methodDeclaration, scope);
            }

            base.VisitMethodDeclaration(methodDeclaration);
            _genericParamScopes.Pop();
        }

        public override void VisitPropertyDeclaration(PropertyDeclaration propertyDeclaration)
        {
            // Restore obfuscated explicit interface property name from IL MethodImpl (.override) metadata (CS0539 / CS0535).
            if (!propertyDeclaration.PrivateImplementationType.IsNull)
            {
                MethodDef accessorDef = propertyDeclaration.Getter.Annotation<MethodDef>()
                    ?? propertyDeclaration.Setter.Annotation<MethodDef>();
                if (accessorDef == null)
                {
                    var propDef = propertyDeclaration.Annotation<PropertyDef>();
                    accessorDef = propDef?.GetMethod ?? propDef?.SetMethod;
                }
                if (accessorDef != null && accessorDef.Overrides.Count == 1 && accessorDef.Overrides[0].MethodDeclaration != null)
                {
                    string ovName = ExtractSimpleMemberName(accessorDef.Overrides[0].MethodDeclaration.Name.String);
                    if (ovName.StartsWith("get_", StringComparison.Ordinal) || ovName.StartsWith("set_", StringComparison.Ordinal))
                        ovName = ovName.Substring(4);
                    if (!string.IsNullOrEmpty(ovName) && propertyDeclaration.Name != ovName)
                        propertyDeclaration.Name = ovName;
                }
            }

            base.VisitPropertyDeclaration(propertyDeclaration);

            // 3) CS8050: Only auto-implemented properties can have initializers.
            if (propertyDeclaration.Variables.Count > 0)
            {
                bool hasExplicitBody =
                    (!propertyDeclaration.Getter.IsNull && !propertyDeclaration.Getter.Body.IsNull)
                    || (!propertyDeclaration.Setter.IsNull && !propertyDeclaration.Setter.Body.IsNull);

                if (hasExplicitBody)
                {
                    propertyDeclaration.Variables.Clear();
                }
            }
        }

        public override void VisitCastExpression(CastExpression castExpression)
        {
            base.VisitCastExpression(castExpression);
            if (castExpression.Parent == null)
                return;

            // 4) CS0221 / CS0220: Fold overflowing constant casts to target integer or enum type via unchecked arithmetic.
            if (!TryExtractIntegerConstant(castExpression.Expression, out long signedVal, out ulong unsignedVal, out bool isUnsigned))
                return;

            if (!(castExpression.Type is PrimitiveType primType))
            {
                TryFoldOverflowingEnumCast(castExpression, signedVal, unsignedVal, isUnsigned);
                return;
            }

            switch (primType.Keyword)
            {
                case "int":
                    if (isUnsigned ? unsignedVal > int.MaxValue : (signedVal < int.MinValue || signedVal > int.MaxValue))
                    {
                        int folded = isUnsigned ? unchecked((int)unsignedVal) : unchecked((int)signedVal);
                        castExpression.ReplaceWith(CreateSignedLiteral(folded));
                    }
                    break;
                case "uint":
                    if (!isUnsigned && (signedVal < 0 || signedVal > uint.MaxValue) || (isUnsigned && unsignedVal > uint.MaxValue))
                    {
                        uint folded = isUnsigned ? unchecked((uint)unsignedVal) : unchecked((uint)signedVal);
                        castExpression.ReplaceWith(new PrimitiveExpression(folded));
                    }
                    break;
                case "short":
                    if (isUnsigned ? unsignedVal > (ulong)short.MaxValue : (signedVal < short.MinValue || signedVal > short.MaxValue))
                    {
                        short folded = isUnsigned ? unchecked((short)unsignedVal) : unchecked((short)signedVal);
                        castExpression.ReplaceWith(new CastExpression(new PrimitiveType("short"), CreateSignedLiteral(folded)));
                    }
                    break;
                case "ushort":
                    if (!isUnsigned && (signedVal < 0 || signedVal > ushort.MaxValue) || (isUnsigned && unsignedVal > ushort.MaxValue))
                    {
                        ushort folded = isUnsigned ? unchecked((ushort)unsignedVal) : unchecked((ushort)signedVal);
                        castExpression.ReplaceWith(new CastExpression(new PrimitiveType("ushort"), new PrimitiveExpression((int)folded)));
                    }
                    break;
                case "sbyte":
                    if (isUnsigned ? unsignedVal > (ulong)sbyte.MaxValue : (signedVal < sbyte.MinValue || signedVal > sbyte.MaxValue))
                    {
                        sbyte folded = isUnsigned ? unchecked((sbyte)unsignedVal) : unchecked((sbyte)signedVal);
                        castExpression.ReplaceWith(new CastExpression(new PrimitiveType("sbyte"), CreateSignedLiteral(folded)));
                    }
                    break;
                case "byte":
                    if (!isUnsigned && (signedVal < 0 || signedVal > byte.MaxValue) || (isUnsigned && unsignedVal > byte.MaxValue))
                    {
                        byte folded = isUnsigned ? unchecked((byte)unsignedVal) : unchecked((byte)signedVal);
                        castExpression.ReplaceWith(new CastExpression(new PrimitiveType("byte"), new PrimitiveExpression((int)folded)));
                    }
                    break;
                case "char":
                    if (isUnsigned ? unsignedVal > char.MaxValue : (signedVal < 0 || signedVal > char.MaxValue))
                    {
                        char folded = isUnsigned ? unchecked((char)unsignedVal) : unchecked((char)signedVal);
                        castExpression.ReplaceWith(new CastExpression(new PrimitiveType("char"), new PrimitiveExpression((int)folded)));
                    }
                    break;
                case "long":
                    if (isUnsigned && unsignedVal > long.MaxValue)
                    {
                        long folded = unchecked((long)unsignedVal);
                        castExpression.ReplaceWith(CreateSignedLongLiteral(folded));
                    }
                    break;
                case "ulong":
                    if (!isUnsigned && signedVal < 0)
                    {
                        ulong folded = unchecked((ulong)signedVal);
                        castExpression.ReplaceWith(new PrimitiveExpression(folded));
                    }
                    break;
            }
        }

        public override void VisitTypeOfExpression(TypeOfExpression typeOfExpression)
        {
            base.VisitTypeOfExpression(typeOfExpression);
            if (typeOfExpression.Parent == null)
                return;

            // 6) Replace unbound escaped generic parameter placeholder `typeof(_0)` / `typeof(__0)` with `typeof(object)`.
            if (typeOfExpression.Type is SimpleType st
                && st.TypeArguments.Count == 0
                && UnboundGenericPlaceholderRegex.IsMatch(st.Identifier)
                && !IsDeclaredGenericParameter(st.Identifier))
            {
                typeOfExpression.Type = new PrimitiveType("object");
            }
        }

        public override void VisitAssignmentExpression(AssignmentExpression assignmentExpression)
        {
            base.VisitAssignmentExpression(assignmentExpression);
            if (assignmentExpression.Parent == null)
                return;

            // 8) CS8373: `x = ref expr` when `x` is not a ref local -> `x = expr`.
            if (assignmentExpression.Operator == AssignmentOperatorType.Assign
                && assignmentExpression.Right is DirectionExpression dir
                && dir.FieldDirection == FieldDirection.Ref)
            {
                assignmentExpression.Right.ReplaceWith(dir.Expression.Detach());
            }
        }

        public override void VisitVariableInitializer(VariableInitializer variableInitializer)
        {
            base.VisitVariableInitializer(variableInitializer);
            if (variableInitializer.Parent == null)
                return;

            // 8b) CS8172: `T x = ref expr;` when declaration type is not `ref T` -> `T x = expr;`.
            if (variableInitializer.Initializer is DirectionExpression dir
                && dir.FieldDirection == FieldDirection.Ref
                && variableInitializer.Parent is VariableDeclarationStatement vds
                && !vds.Type.ToString().TrimStart().StartsWith("ref ", StringComparison.Ordinal))
            {
                variableInitializer.Initializer.ReplaceWith(dir.Expression.Detach());
            }
        }

        private bool ShouldDropAttribute(ICSharpCode.NRefactory.CSharp.Attribute attr)
        {
            string fullName = null;
            var typeRef = attr.Type.Annotation<ITypeDefOrRef>();
            if (typeRef != null)
                fullName = typeRef.FullName;

            if (string.IsNullOrEmpty(fullName))
            {
                string raw = attr.Type.ToString().Trim();
                if (raw.StartsWith("global::", StringComparison.Ordinal))
                    raw = raw.Substring("global::".Length);
                if (!raw.EndsWith("Attribute", StringComparison.Ordinal))
                    raw += "Attribute";
                fullName = raw;
            }

            if (!StrippableInternalAttributes.Contains(fullName))
                return false;

            if (fullName == "System.Runtime.CompilerServices.TupleElementNamesAttribute")
                return true;

            if (_attrResolvableCache.TryGetValue(fullName, out bool exists))
                return !exists;

            bool resolvable = false;
            try
            {
                if (typeRef != null)
                {
                    resolvable = typeRef.ResolveTypeDef() != null;
                }
                else if (_module != null)
                {
                    int lastDot = fullName.LastIndexOf('.');
                    string ns = lastDot > 0 ? fullName.Substring(0, lastDot) : string.Empty;
                    string name = lastDot > 0 ? fullName.Substring(lastDot + 1) : fullName;
                    var tr = new TypeRefUser(_module, ns, name, _module.CorLibTypes.AssemblyRef);
                    resolvable = tr.Resolve() != null;
                }
            }
            catch
            {
                resolvable = false;
            }

            _attrResolvableCache[fullName] = resolvable;
            return !resolvable;
        }

        private static bool IsCompilerGeneratedNestedType(TypeDeclaration typeDeclaration)
        {
            if (!(typeDeclaration.Parent is TypeDeclaration))
                return false;

            var td = typeDeclaration.Annotation<TypeDef>();
            if (td != null && td.CustomAttributes.Any(ca => ca.TypeFullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute"))
                return true;

            return CompilerGenNestedRegex.IsMatch(typeDeclaration.Name ?? string.Empty);
        }

        private static string ExtractSimpleMemberName(string rawName)
        {
            if (string.IsNullOrEmpty(rawName))
                return rawName;
            int lastDot = rawName.LastIndexOf('.');
            return lastDot >= 0 ? rawName.Substring(lastDot + 1) : rawName;
        }

        private static void DisambiguateMethodTypeParamCollisions(MethodDeclaration methodDeclaration, HashSet<string> methodTypeParams)
        {
            var usedNames = new HashSet<string>(methodTypeParams, StringComparer.Ordinal);
            foreach (var p in methodDeclaration.Parameters)
                if (!string.IsNullOrEmpty(p.Name)) usedNames.Add(p.Name);
            if (!methodDeclaration.Body.IsNull)
            {
                foreach (var v in methodDeclaration.Body.Descendants.OfType<VariableInitializer>())
                    if (!string.IsNullOrEmpty(v.Name)) usedNames.Add(v.Name);
            }

            var renamed = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var p in methodDeclaration.Parameters)
            {
                if (!string.IsNullOrEmpty(p.Name) && methodTypeParams.Contains(p.Name))
                {
                    string oldName = p.Name;
                    string newName = oldName + "__p";
                    while (usedNames.Contains(newName)) newName += "_";
                    p.Name = newName;
                    usedNames.Add(newName);
                    renamed[oldName] = newName;
                }
            }

            if (!methodDeclaration.Body.IsNull)
            {
                foreach (var v in methodDeclaration.Body.Descendants.OfType<VariableInitializer>())
                {
                    if (!string.IsNullOrEmpty(v.Name) && methodTypeParams.Contains(v.Name))
                    {
                        string oldName = v.Name;
                        if (!renamed.TryGetValue(oldName, out string newName))
                        {
                            newName = oldName + "__v";
                            while (usedNames.Contains(newName)) newName += "_";
                            usedNames.Add(newName);
                            renamed[oldName] = newName;
                        }
                        v.Name = newName;
                    }
                }

                if (renamed.Count > 0)
                {
                    foreach (var id in methodDeclaration.Body.Descendants.OfType<IdentifierExpression>())
                    {
                        if (renamed.TryGetValue(id.Identifier, out string newName))
                        {
                            // Never rename a type reference (SimpleType is a different AST node type)
                            // or the member name of `obj.a` (MemberReferenceExpression has MemberName, not IdentifierExpression).
                            id.Identifier = newName;
                        }
                    }
                }
            }
        }

        private static void DisambiguateCollidingNestedTypes(TypeDeclaration typeDeclaration)
        {
            var usedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in typeDeclaration.Members.OfType<MethodDeclaration>())
            {
                if (!string.IsNullOrEmpty(m.Name))
                    usedNames.Add(m.Name);
            }
            foreach (var p in typeDeclaration.Members.OfType<PropertyDeclaration>())
            {
                if (!string.IsNullOrEmpty(p.Name))
                    usedNames.Add(p.Name);
            }

            // 1) Rename nested types that collide with a sibling method/property (or another nested type).
            //    Preserve methods because external callers invoke them (e.g. obfuscator helper classes).
            var renamedNested = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var nested in typeDeclaration.Members.OfType<TypeDeclaration>())
            {
                if (string.IsNullOrEmpty(nested.Name))
                    continue;

                // Generic arity is part of a C# type identity. IAdapter and
                // IAdapter<T> can be siblings and must not redirect each other.
                if (nested.TypeParameters.Count != 0 && !typeDeclaration.Members.Any(m =>
                    (m is MethodDeclaration || m is PropertyDeclaration) && m.Name == nested.Name))
                {
                    usedNames.Add(nested.Name + "`" + nested.TypeParameters.Count);
                    continue;
                }
                if (!usedNames.Contains(nested.Name))
                {
                    usedNames.Add(nested.Name);
                    continue;
                }

                // Only rename empty/layout helper nested types to avoid breaking external references to real nested types.
                if (nested.Members.Count > 0)
                    continue;

                string oldName = nested.Name;
                string newName = oldName + "__nested";
                while (usedNames.Contains(newName))
                    newName += "_";

                nested.Name = newName;
                usedNames.Add(newName);
                renamedNested[oldName] = newName;
            }

            if (renamedNested.Count > 0)
            {
                foreach (var st in typeDeclaration.Descendants.OfType<SimpleType>())
                {
                    if (st.TypeArguments.Count == 0 && renamedNested.TryGetValue(st.Identifier, out string mapped))
                        st.Identifier = mapped;
                }
                foreach (var mt in typeDeclaration.Descendants.OfType<MemberType>())
                {
                    if (mt.TypeArguments.Count == 0 && renamedNested.TryGetValue(mt.MemberName, out string mapped))
                    {
                        var td = mt.Annotation<ITypeDefOrRef>();
                        if (td == null || td.Name.String == mt.MemberName)
                            mt.MemberName = mapped;
                    }
                }
            }

            // 2) Rename fields that collide with a sibling method/property/nested type (CS0102).
            var renamedFields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var fieldDecl in typeDeclaration.Members.OfType<FieldDeclaration>())
            {
                foreach (var v in fieldDecl.Variables)
                {
                    if (string.IsNullOrEmpty(v.Name))
                        continue;

                    if (!usedNames.Contains(v.Name))
                    {
                        usedNames.Add(v.Name);
                        continue;
                    }

                    string oldName = v.Name;
                    string newName = oldName + "__field";
                    while (usedNames.Contains(newName))
                        newName += "_";

                    v.Name = newName;
                    usedNames.Add(newName);
                    renamedFields[oldName] = newName;
                }
            }

            if (renamedFields.Count > 0)
            {
                foreach (var mre in typeDeclaration.Descendants.OfType<MemberReferenceExpression>())
                {
                    if (renamedFields.TryGetValue(mre.MemberName, out string mapped)
                        && !(mre.Parent is InvocationExpression inv && inv.Target == mre)
                        && mre.Annotation<IField>() != null)
                    {
                        mre.MemberName = mapped;
                    }
                }
                foreach (var id in typeDeclaration.Descendants.OfType<IdentifierExpression>())
                {
                    if (renamedFields.TryGetValue(id.Identifier, out string mapped)
                        && !(id.Parent is InvocationExpression inv && inv.Target == id)
                        && id.Annotation<IField>() != null)
                    {
                        id.Identifier = mapped;
                    }
                }
            }
        }

        private bool IsDeclaredGenericParameter(string name)
        {
            foreach (var scope in _genericParamScopes)
            {
                if (scope.Contains(name))
                    return true;
            }
            return false;
        }

        private void TryFoldOverflowingEnumCast(CastExpression castExpression, long signedVal, ulong unsignedVal, bool isUnsigned)
        {
            var enumTypeRef = castExpression.Type.Annotation<ITypeDefOrRef>();
            TypeDef enumDef = enumTypeRef?.ResolveTypeDef();
            if (enumDef == null && _module != null)
            {
                string typeText = castExpression.Type.ToString().Replace("global::", string.Empty).Trim();
                if (!string.IsNullOrEmpty(typeText))
                {
                    enumDef = _module.Find(typeText, isReflectionName: false)
                        ?? _module.Find(typeText.Replace('.', '/'), isReflectionName: false);
                }
            }

            if (enumDef == null || !enumDef.IsEnum)
                return;

            TypeSig underlying = enumDef.GetEnumUnderlyingType();
            if (underlying == null)
                return;

            Expression replacementInner = null;
            switch (underlying.ElementType)
            {
                case ElementType.I4:
                    if (isUnsigned ? unsignedVal > int.MaxValue : (signedVal < int.MinValue || signedVal > int.MaxValue))
                        replacementInner = CreateSignedLiteral(isUnsigned ? unchecked((int)unsignedVal) : unchecked((int)signedVal));
                    break;
                case ElementType.U4:
                    if ((!isUnsigned && (signedVal < 0 || signedVal > uint.MaxValue)) || (isUnsigned && unsignedVal > uint.MaxValue))
                        replacementInner = new PrimitiveExpression(isUnsigned ? unchecked((uint)unsignedVal) : unchecked((uint)signedVal));
                    break;
                case ElementType.I2:
                    if (isUnsigned ? unsignedVal > (ulong)short.MaxValue : (signedVal < short.MinValue || signedVal > short.MaxValue))
                        replacementInner = CreateSignedLiteral(isUnsigned ? unchecked((short)unsignedVal) : unchecked((short)signedVal));
                    break;
                case ElementType.U2:
                    if ((!isUnsigned && (signedVal < 0 || signedVal > ushort.MaxValue)) || (isUnsigned && unsignedVal > ushort.MaxValue))
                        replacementInner = new PrimitiveExpression((int)(isUnsigned ? unchecked((ushort)unsignedVal) : unchecked((ushort)signedVal)));
                    break;
                case ElementType.I1:
                    if (isUnsigned ? unsignedVal > (ulong)sbyte.MaxValue : (signedVal < sbyte.MinValue || signedVal > sbyte.MaxValue))
                        replacementInner = CreateSignedLiteral(isUnsigned ? unchecked((sbyte)unsignedVal) : unchecked((sbyte)signedVal));
                    break;
                case ElementType.U1:
                    if ((!isUnsigned && (signedVal < 0 || signedVal > byte.MaxValue)) || (isUnsigned && unsignedVal > byte.MaxValue))
                        replacementInner = new PrimitiveExpression((int)(isUnsigned ? unchecked((byte)unsignedVal) : unchecked((byte)signedVal)));
                    break;
                case ElementType.I8:
                    if (isUnsigned && unsignedVal > long.MaxValue)
                        replacementInner = CreateSignedLongLiteral(unchecked((long)unsignedVal));
                    break;
                case ElementType.U8:
                    if (!isUnsigned && signedVal < 0)
                        replacementInner = new PrimitiveExpression(unchecked((ulong)signedVal));
                    break;
            }

            if (replacementInner != null)
            {
                castExpression.Expression.ReplaceWith(replacementInner);
            }
        }

        private static bool TryExtractIntegerConstant(Expression expr, out long signedVal, out ulong unsignedVal, out bool isUnsigned)
        {
            signedVal = 0;
            unsignedVal = 0;
            isUnsigned = false;

            expr = AstTypeHelper.UnwrapParentheses(expr);
            if (expr is UnaryOperatorExpression unary && unary.Operator == UnaryOperatorType.Minus)
            {
                if (TryExtractIntegerConstant(unary.Expression, out var innerSigned, out var innerUnsigned, out var innerUnsignedFlag))
                {
                    if (!innerUnsignedFlag)
                    {
                        signedVal = unchecked(-innerSigned);
                        return true;
                    }
                    if (innerUnsigned <= (ulong)long.MaxValue)
                    {
                        signedVal = -(long)innerUnsigned;
                        return true;
                    }
                }
                return false;
            }

            if (expr is PrimitiveExpression prim && prim.Value != null)
            {
                switch (prim.Value)
                {
                    case sbyte sb: signedVal = sb; return true;
                    case byte b: signedVal = b; return true;
                    case short s: signedVal = s; return true;
                    case ushort us: signedVal = us; return true;
                    case int i: signedVal = i; return true;
                    case uint ui: signedVal = ui; return true;
                    case long l: signedVal = l; return true;
                    case ulong ul: unsignedVal = ul; isUnsigned = true; return true;
                }
            }

            return false;
        }

        /// <summary>
        /// CS7036 修复：当非静态非抽象派生类在 IL2CPP 裁剪后没有任何实例构造函数（或构造函数缺 `: base(...)`），
        /// 而其基类没有可访问的无参构造函数时，合成最小参数列表的 `: base(default(...))` 转发构造函数。
        /// </summary>
        private void SynthesizeMissingBaseConstructorIfNeeded(TypeDeclaration typeDeclaration)
        {
            if (typeDeclaration.ClassType != ClassType.Class)
                return;
            if ((typeDeclaration.Modifiers & (Modifiers.Static | Modifiers.Abstract)) != Modifiers.None)
                return;

            TypeDef td = typeDeclaration.Annotation<TypeDef>();
            if (td == null || td.IsAbstract || td.IsInterface || td.IsValueType)
                return;

            TypeDef baseDef = td.BaseType?.ResolveTypeDef();
            if (baseDef == null || baseDef.FullName == "System.Object" || baseDef.FullName == "System.ValueType")
                return;

            // 收集基类全部可从 td 访问的实例构造函数
            var accessibleBaseCtors = new List<MethodDef>();
            foreach (MethodDef m in baseDef.Methods)
            {
                if (!m.IsInstanceConstructor)
                    continue;
                if (m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly
                    || ((m.IsAssembly || m.IsFamilyAndAssembly) && ReferenceEquals(m.Module, td.Module)))
                {
                    accessibleBaseCtors.Add(m);
                }
            }

            if (accessibleBaseCtors.Count == 0)
                return;

            // 若基类已有可访问的无参构造（或全部参数都有默认值），C# 隐式 `: base()` 已合法
            foreach (MethodDef bc in accessibleBaseCtors)
            {
                int pCount = bc.MethodSig?.Params?.Count ?? 0;
                if (pCount == 0)
                    return;
                bool allOptional = true;
                foreach (ParamDef pd in bc.ParamDefs)
                {
                    if (pd.Sequence > 0 && !pd.IsOptional)
                    {
                        allOptional = false;
                        break;
                    }
                }
                if (allOptional && bc.ParamDefs.Count(p => p.Sequence > 0) == pCount)
                    return;
            }

            // 选择参数最少的基类构造函数
            MethodDef chosenBaseCtor = accessibleBaseCtors
                .OrderBy(c => c.MethodSig?.Params?.Count ?? 0)
                .First();

            var instanceCtors = typeDeclaration.Members
                .OfType<ConstructorDeclaration>()
                .Where(c => (c.Modifiers & Modifiers.Static) == Modifiers.None)
                .ToList();

            ConstructorInitializer BuildBaseInitializer()
            {
                var init = new ConstructorInitializer { ConstructorInitializerType = ConstructorInitializerType.Base };
                var ps = chosenBaseCtor.MethodSig?.Params;
                if (ps != null)
                {
                    foreach (TypeSig paramSig in ps)
                    {
                        AstType pType = AstTypeHelper.CreateAstTypeFromTypeSig(paramSig, _fullyQualify) ?? new PrimitiveType("object");
                        init.Arguments.Add(new DefaultValueExpression(pType));
                    }
                }
                return init;
            }

            if (instanceCtors.Count == 0)
            {
                var synthCtor = new ConstructorDeclaration
                {
                    Modifiers = Modifiers.Public,
                    Name = typeDeclaration.Name,
                    Initializer = BuildBaseInitializer(),
                    Body = new BlockStatement(),
                };
                typeDeclaration.Members.Add(synthCtor);
            }
            else
            {
                foreach (ConstructorDeclaration ctor in instanceCtors)
                {
                    if (ctor.Initializer.IsNull)
                        ctor.Initializer = BuildBaseInitializer();
                }
            }
        }

        /// <summary>
        /// CS0539 / CS0535 修复：混淆器重命名了接口属性（如 `CDCECEIFFFIGGDJ&lt;T&gt;.uhh`/`uhi`），
        /// 但实现类上的显式接口属性仍保留旧元数据名（如 `Prev`/`Next`），导致 CS0539。
        /// 优先通过 getter/setter 的 IL `.override` 与访问器名定位精确接口属性名，缺失时在同接口未实现属性中按访问器形态与返回类型唯一/顺序对齐。
        /// </summary>
        private static void ReconcileExplicitInterfacePropertyNames(TypeDeclaration typeDeclaration)
        {
            if (typeDeclaration.ClassType != ClassType.Class && typeDeclaration.ClassType != ClassType.Struct)
                return;

            var unmatchedByIface = new Dictionary<TypeDef, List<PropertyDeclaration>>();
            var usedNamesByIface = new Dictionary<TypeDef, HashSet<string>>();

            foreach (PropertyDeclaration prop in typeDeclaration.Members.OfType<PropertyDeclaration>())
            {
                if (prop.PrivateImplementationType.IsNull || string.IsNullOrEmpty(prop.Name))
                    continue;

                TypeDef ifaceDef = prop.PrivateImplementationType.Annotation<ITypeDefOrRef>()?.ResolveTypeDef();
                if (ifaceDef == null || !ifaceDef.IsInterface || !ifaceDef.HasProperties)
                    continue;

                if (!usedNamesByIface.TryGetValue(ifaceDef, out var usedNames))
                {
                    usedNames = new HashSet<string>(StringComparer.Ordinal);
                    usedNamesByIface[ifaceDef] = usedNames;
                }

                if (ifaceDef.Properties.Any(p => p.Name.String == prop.Name))
                {
                    usedNames.Add(prop.Name);
                    continue;
                }

                // 1) 从 getter/setter 的 IL `.override` 精确还原接口属性名
                string resolvedName = TryResolveExplicitPropNameFromOverrides(prop, ifaceDef);
                if (!string.IsNullOrEmpty(resolvedName))
                {
                    prop.Name = resolvedName;
                    usedNames.Add(resolvedName);
                    continue;
                }

                if (!unmatchedByIface.TryGetValue(ifaceDef, out var list))
                {
                    list = new List<PropertyDeclaration>();
                    unmatchedByIface[ifaceDef] = list;
                }
                list.Add(prop);
            }

            // 2) 当混淆器同时剥离了 `.override` 时，在同接口未实现的非索引属性中按访问器形态（get/set）对齐
            foreach (var kv in unmatchedByIface)
            {
                TypeDef ifaceDef = kv.Key;
                List<PropertyDeclaration> unmatchedProps = kv.Value;
                HashSet<string> usedNames = usedNamesByIface[ifaceDef];

                var availableIfaceProps = ifaceDef.Properties
                    .Where(p => p != null && (p.PropertySig?.Params?.Count ?? 0) == 0 && !usedNames.Contains(p.Name.String))
                    .ToList();

                foreach (PropertyDeclaration prop in unmatchedProps)
                {
                    bool hasGet = !prop.Getter.IsNull;
                    bool hasSet = !prop.Setter.IsNull;
                    PropertyDef match = availableIfaceProps.FirstOrDefault(ip =>
                        (ip.GetMethod != null) == hasGet && (ip.SetMethod != null) == hasSet);
                    if (match != null)
                    {
                        prop.Name = match.Name.String;
                        usedNames.Add(match.Name.String);
                        availableIfaceProps.Remove(match);
                    }
                }
            }
        }

        private static string TryResolveExplicitPropNameFromOverrides(PropertyDeclaration prop, TypeDef ifaceDef)
        {
            MethodDef[] accessors = { prop.Getter?.Annotation<MethodDef>(), prop.Setter?.Annotation<MethodDef>() };
            foreach (MethodDef acc in accessors)
            {
                if (acc == null)
                    continue;
                foreach (var ov in acc.Overrides)
                {
                    string ovName = ExtractSimpleMemberName(ov.MethodDeclaration?.Name?.String);
                    if (string.IsNullOrEmpty(ovName))
                        continue;
                    foreach (PropertyDef ip in ifaceDef.Properties)
                    {
                        if ((ip.GetMethod != null && ExtractSimpleMemberName(ip.GetMethod.Name.String) == ovName)
                            || (ip.SetMethod != null && ExtractSimpleMemberName(ip.SetMethod.Name.String) == ovName))
                        {
                            return ip.Name.String;
                        }
                    }
                    if ((ovName.StartsWith("get_", StringComparison.Ordinal) || ovName.StartsWith("set_", StringComparison.Ordinal)) && ovName.Length > 4)
                    {
                        string stripped = ovName.Substring(4);
                        if (ifaceDef.Properties.Any(p => p.Name.String == stripped))
                            return stripped;
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// CS0535 修复：混淆器将接口属性（如 `FHHGHDCFJEDHGIG.tyl`）与实现类属性（如 `SO_BaseSkin_Head.tyt`）重命名为不同名字，
        /// 但底层 IL getter/setter 方法名相同（如均为 `get_SkinSet`）。CLR 按方法名匹配接口槽，C# 按属性名匹配，
        /// 因此在实现类上补一条显式接口属性转发（`SkinSet I.tyl { get { return this.tyt; } }`），100% 保持原 IL 语义。
        /// </summary>
        private void SynthesizeRenamedInterfacePropertyForwarders(TypeDeclaration typeDeclaration)
        {
            if (typeDeclaration.ClassType != ClassType.Class && typeDeclaration.ClassType != ClassType.Struct)
                return;

            TypeDef td = typeDeclaration.Annotation<TypeDef>();
            if (td == null || td.IsInterface || td.IsAbstract || !td.HasInterfaces)
                return;

            // 收集本类型已有属性名与按底层 getter/setter 方法名索引的属性
            var existingPropNames = new HashSet<string>(StringComparer.Ordinal);
            var existingExplicitKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (PropertyDeclaration pd in typeDeclaration.Members.OfType<PropertyDeclaration>())
            {
                if (pd.PrivateImplementationType.IsNull)
                    existingPropNames.Add(pd.Name);
                else
                    existingExplicitKeys.Add(pd.PrivateImplementationType.ToString().Trim() + "." + pd.Name);
            }

            // 沿继承链收集属性（按底层 getter/setter 方法名映射）
            var byGetterMethodName = new Dictionary<string, PropertyDef>(StringComparer.Ordinal);
            var bySetterMethodName = new Dictionary<string, PropertyDef>(StringComparer.Ordinal);
            for (TypeDef cur = td; cur != null; cur = cur.BaseType?.ResolveTypeDef())
            {
                foreach (PropertyDef p in cur.Properties)
                {
                    if (p == null || (p.PropertySig?.Params?.Count ?? 0) > 0)
                        continue;
                    if (p.GetMethod != null && !p.GetMethod.IsStatic && !byGetterMethodName.ContainsKey(p.GetMethod.Name.String))
                        byGetterMethodName[p.GetMethod.Name.String] = p;
                    if (p.SetMethod != null && !p.SetMethod.IsStatic && !bySetterMethodName.ContainsKey(p.SetMethod.Name.String))
                        bySetterMethodName[p.SetMethod.Name.String] = p;
                }
            }

            foreach (InterfaceImpl ifaceImpl in td.Interfaces)
            {
                ITypeDefOrRef ifaceRef = ifaceImpl?.Interface;
                TypeDef ifaceDef = ifaceRef?.ResolveTypeDef();
                if (ifaceDef == null || !ifaceDef.IsInterface || !ifaceDef.HasProperties)
                    continue;

                // 跳过泛型接口实例化（避免未替换类型形参）
                if (ifaceDef.HasGenericParameters)
                    continue;

                AstType ifaceAstType = AstTypeHelper.CreateAstTypeFromTypeSig(ifaceDef.ToTypeSig(), _fullyQualify);
                if (ifaceAstType == null)
                    continue;
                string ifaceTypeText = ifaceAstType.ToString().Trim();

                foreach (PropertyDef ifaceProp in ifaceDef.Properties)
                {
                    if (ifaceProp == null || (ifaceProp.PropertySig?.Params?.Count ?? 0) > 0)
                        continue;
                    string ifacePropName = ifaceProp.Name?.String;
                    if (string.IsNullOrEmpty(ifacePropName))
                        continue;
                    if (existingPropNames.Contains(ifacePropName))
                        continue;
                    if (existingExplicitKeys.Contains(ifaceTypeText + "." + ifacePropName))
                        continue;

                    PropertyDef matchedImpl = null;
                    if (ifaceProp.GetMethod != null && byGetterMethodName.TryGetValue(ifaceProp.GetMethod.Name.String, out PropertyDef gm))
                        matchedImpl = gm;
                    else if (ifaceProp.SetMethod != null && bySetterMethodName.TryGetValue(ifaceProp.SetMethod.Name.String, out PropertyDef sm))
                        matchedImpl = sm;

                    if (matchedImpl == null || string.IsNullOrEmpty(matchedImpl.Name?.String))
                        continue;

                    // 确认实现的属性包含接口要求的全部访问器
                    if (ifaceProp.GetMethod != null && matchedImpl.GetMethod == null)
                        continue;
                    if (ifaceProp.SetMethod != null && matchedImpl.SetMethod == null)
                        continue;

                    AstType propRetType = AstTypeHelper.CreateAstTypeFromTypeSig(ifaceProp.PropertySig?.RetType, _fullyQualify);
                    if (propRetType == null)
                        continue;

                    var forwarder = new PropertyDeclaration
                    {
                        ReturnType = propRetType,
                        PrivateImplementationType = ifaceAstType.Clone(),
                        Name = ifacePropName,
                    };

                    if (ifaceProp.GetMethod != null)
                    {
                        var getterBody = new BlockStatement();
                        getterBody.Add(new ReturnStatement(new MemberReferenceExpression(new ThisReferenceExpression(), matchedImpl.Name.String)));
                        forwarder.Getter = new Accessor { Body = getterBody };
                    }
                    if (ifaceProp.SetMethod != null)
                    {
                        var setterBody = new BlockStatement();
                        setterBody.Add(new ExpressionStatement(
                            new AssignmentExpression(
                                new MemberReferenceExpression(new ThisReferenceExpression(), matchedImpl.Name.String),
                                AssignmentOperatorType.Assign,
                                new IdentifierExpression("value"))));
                        forwarder.Setter = new Accessor { Body = setterBody };
                    }

                    typeDeclaration.Members.Add(forwarder);
                    existingExplicitKeys.Add(ifaceTypeText + "." + ifacePropName);
                }
            }
        }

        /// <summary>
        /// CS8701 / CS0535 / CS0738 修复：Unity 裁剪版 mscorlib 不支持 C# 8 默认接口实现（DIM），
        /// 例如 UniTask 中 `IUniTaskSource` 通过 DIM 转发 `IValueTaskSource.{GetStatus,GetResult,OnCompleted}`。
        /// 1) 在接口声明上移除显式 DIM 覆盖（基接口已声明）并剥离残留默认方法体，消除 CS8701；
        /// 2) 在直接实现该接口的类/结构体（含 abstract 类）上，按 DIM 的真实 IL 转发体合成等价的显式接口实现，消除 CS0535/CS0738。
        /// </summary>
        private void LowerDefaultInterfaceMethods(TypeDeclaration typeDeclaration)
        {
            if (typeDeclaration.ClassType == ClassType.Interface)
            {
                foreach (MethodDeclaration m in typeDeclaration.Members.OfType<MethodDeclaration>().ToList())
                {
                    if (m.Body.IsNull)
                        continue;

                    MethodDef md = m.Annotation<MethodDef>();
                    // 绝不能把接口上的非抽象默认实现方法（!md.IsAbstract）改成无体抽象方法——那样会凭空制造一个所有实现类都未实现的 CS0535 抽象槽！
                    // 直接从接口声明移除（其目标接口方法已由基接口声明，并在下方为实现类合成等价的显式转发实现）。
                    if (md == null || !md.IsAbstract || md.Overrides.Count > 0 || !m.PrivateImplementationType.IsNull)
                    {
                        m.Remove();
                    }
                    else
                    {
                        m.Body = BlockStatement.Null;
                    }
                }
                foreach (PropertyDeclaration p in typeDeclaration.Members.OfType<PropertyDeclaration>().ToList())
                {
                    if (!p.Getter.IsNull && !p.Getter.Body.IsNull)
                        p.Getter.Body = BlockStatement.Null;
                    if (!p.Setter.IsNull && !p.Setter.Body.IsNull)
                        p.Setter.Body = BlockStatement.Null;
                }
                return;
            }

            if (typeDeclaration.ClassType != ClassType.Class && typeDeclaration.ClassType != ClassType.Struct)
                return;

            TypeDef td = typeDeclaration.Annotation<TypeDef>();
            if (td == null || td.IsInterface || !td.HasInterfaces)
                return;

            var ownIfaces = new List<(TypeDef Def, IList<TypeSig> GenArgs)>();
            var visitedOwn = new HashSet<string>(StringComparer.Ordinal);
            CollectInterfacesTransitive(td, null, ownIfaces, visitedOwn);

            var baseIfaces = new HashSet<string>(StringComparer.Ordinal);
            TypeDef baseTd = td.BaseType?.ResolveTypeDef();
            if (baseTd != null)
            {
                var baseList = new List<(TypeDef Def, IList<TypeSig> GenArgs)>();
                CollectInterfacesTransitive(baseTd, (td.BaseType as TypeSpec)?.TypeSig is GenericInstSig bgi ? bgi.GenericArguments : null, baseList, baseIfaces);
            }

            var existingExplicit = new HashSet<string>(StringComparer.Ordinal);
            foreach (MethodDeclaration m in typeDeclaration.Members.OfType<MethodDeclaration>())
            {
                if (!m.PrivateImplementationType.IsNull)
                {
                    existingExplicit.Add($"{m.PrivateImplementationType.ToString().Trim()}.{m.Name}/{m.Parameters.Count}");
                }
            }

            foreach (var (ifaceDef, ifaceGenArgs) in ownIfaces)
            {
                if (baseIfaces.Contains(ifaceDef.FullName))
                    continue;

                foreach (MethodDef dim in ifaceDef.Methods)
                {
                    if (dim == null || dim.IsStatic || dim.IsAbstract || !dim.HasBody || dim.Body?.Instructions == null)
                        continue;

                    var dimTargets = ResolveDimOverriddenInterfaceMethods(ifaceDef, ifaceGenArgs, dim);
                    if (dimTargets.Count == 0)
                        continue;

                    if (!TryExtractSimpleDimForwardingCall(dim, out IMethod forwardedMethod, out List<int> forwardedParamIndices))
                        continue;

                    TypeSig fwdOwnerSig = forwardedMethod.DeclaringType != null
                        ? SubstituteGenericArgs(forwardedMethod.DeclaringType.ToTypeSig(), ifaceGenArgs)
                        : (ifaceGenArgs != null && ifaceGenArgs.Count > 0
                            ? new GenericInstSig(ifaceDef.ToTypeSig() as ClassOrValueTypeSig, ifaceGenArgs)
                            : ifaceDef.ToTypeSig());
                    AstType dimOwnerAst = AstTypeHelper.CreateAstTypeFromTypeSig(fwdOwnerSig, _fullyQualify);
                    if (dimOwnerAst == null)
                        continue;

                    foreach (var (baseIfaceSig, baseMethodName, targetRetSig, targetParamSigs) in dimTargets)
                    {
                        AstType baseIfaceAst = AstTypeHelper.CreateAstTypeFromTypeSig(baseIfaceSig, _fullyQualify);
                        if (baseIfaceAst == null)
                            continue;

                        int paramCount = targetParamSigs?.Count ?? 0;
                        string explicitKey = $"{baseIfaceAst.ToString().Trim()}.{baseMethodName}/{paramCount}";
                        if (existingExplicit.Contains(explicitKey))
                            continue;

                        // 若本类型已有签名与返回类型完全匹配的 public 同名方法，则 C# 隐式接口实现已满足（避免多余显式实现）
                        if (HasMatchingPublicMethod(typeDeclaration, baseMethodName, targetRetSig, paramCount))
                            continue;

                        bool isVoid = targetRetSig == null || targetRetSig.ElementType == ElementType.Void;
                        AstType retAst = isVoid
                            ? new PrimitiveType("void")
                            : AstTypeHelper.CreateAstTypeFromTypeSig(targetRetSig, _fullyQualify);
                        if (retAst == null)
                            continue;

                        var synth = new MethodDeclaration
                        {
                            ReturnType = retAst,
                            PrivateImplementationType = baseIfaceAst.Clone(),
                            Name = baseMethodName,
                            Body = new BlockStatement(),
                        };

                        var paramNames = new List<string>(paramCount);
                        for (int i = 0; i < paramCount; i++)
                        {
                            TypeSig pSig = targetParamSigs[i];
                            AstType pAst = AstTypeHelper.CreateAstTypeFromTypeSig(pSig, _fullyQualify) ?? new PrimitiveType("object");
                            string pName = "p" + i;
                            synth.Parameters.Add(new ParameterDeclaration(pAst, pName));
                            paramNames.Add(pName);
                        }

                        string forwardedName = ExtractSimpleMemberName(forwardedMethod.Name?.String);
                        Expression receiver = new ParenthesizedExpression(new CastExpression(dimOwnerAst.Clone(), new ThisReferenceExpression()));
                        var callExpr = new InvocationExpression(new MemberReferenceExpression(receiver, forwardedName));
                        foreach (int pIdx in forwardedParamIndices)
                        {
                            if (pIdx >= 0 && pIdx < paramNames.Count)
                                callExpr.Arguments.Add(new IdentifierExpression(paramNames[pIdx]));
                        }

                        if (isVoid)
                        {
                            synth.Body.Add(new ExpressionStatement(callExpr));
                        }
                        else
                        {
                            Expression retExpr = callExpr;
                            TypeSig fwdRetSig = SubstituteGenericArgs(forwardedMethod.MethodSig?.RetType, ifaceGenArgs);
                            if (fwdRetSig == null || fwdRetSig.FullName != targetRetSig.FullName)
                                retExpr = new CastExpression(retAst.Clone(), callExpr);
                            synth.Body.Add(new ReturnStatement(retExpr));
                        }

                        typeDeclaration.Members.Add(synth);
                        existingExplicit.Add(explicitKey);
                    }
                }
            }
        }

        private static bool HasMatchingPublicMethod(TypeDeclaration td, string name, TypeSig expectedRet, int paramCount)
        {
            string expectedRetName = expectedRet?.FullName;
            foreach (MethodDeclaration m in td.Members.OfType<MethodDeclaration>())
            {
                if (!m.PrivateImplementationType.IsNull || m.Name != name || m.Parameters.Count != paramCount)
                    continue;
                if ((m.Modifiers & Modifiers.Public) == Modifiers.None)
                    continue;
                MethodDef md = m.Annotation<MethodDef>();
                if (md != null && expectedRetName != null && md.ReturnType?.FullName == expectedRetName)
                    return true;
            }
            return false;
        }

        private static List<(TypeSig IfaceSig, string Name, TypeSig Ret, IList<TypeSig> Params)> ResolveDimOverriddenInterfaceMethods(
            TypeDef ifaceDef,
            IList<TypeSig> ifaceGenArgs,
            MethodDef dim)
        {
            var result = new List<(TypeSig IfaceSig, string Name, TypeSig Ret, IList<TypeSig> Params)>();

            // 1) 首选 IL MethodImpl `.override` 精确元数据
            if (dim.Overrides.Count == 1 && dim.Overrides[0].MethodDeclaration is IMethodDefOrRef overridden && overridden.DeclaringType != null)
            {
                string mn = ExtractSimpleMemberName(overridden.Name?.String);
                if (!string.IsNullOrEmpty(mn) && !mn.StartsWith("get_", StringComparison.Ordinal) && !mn.StartsWith("set_", StringComparison.Ordinal))
                {
                    TypeSig baseIfaceSig = SubstituteGenericArgs(overridden.DeclaringType.ToTypeSig(), ifaceGenArgs);
                    TypeSig retSig = SubstituteGenericArgs(dim.ReturnType, ifaceGenArgs);
                    IList<TypeSig> paramSigs = (dim.MethodSig?.Params ?? Array.Empty<TypeSig>()).Select(p => SubstituteGenericArgs(p, ifaceGenArgs)).ToList();
                    result.Add((baseIfaceSig, mn, retSig, paramSigs));
                    return result;
                }
            }

            // 2) 混淆器剥离 `.override` 并重命名 DIM（如 UniTask `ezl`/`ezj`/`ezk`/`ezo`/`ezm`/`ezn`）：
            //    在 ifaceDef 的全部基接口抽象方法中按返回类型 + 完整形参列表精确匹配；
            //    若多个基接口（如 IValueTaskSource 与 IValueTaskSource<T>）声明了同名同签名的抽象方法，则为每个匹配基接口均生成显式转发。
            TypeSig dimRet = SubstituteGenericArgs(dim.ReturnType, ifaceGenArgs);
            var dimParams = (dim.MethodSig?.Params ?? Array.Empty<TypeSig>()).Select(p => SubstituteGenericArgs(p, ifaceGenArgs)).ToList();

            var matches = new List<(TypeSig IfaceSig, string Name, TypeSig Ret, IList<TypeSig> Params)>();
            var baseList = new List<(TypeDef Def, IList<TypeSig> GenArgs)>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            CollectInterfacesTransitive(ifaceDef, ifaceGenArgs, baseList, visited);

            foreach (var (bDef, bGenArgs) in baseList)
            {
                TypeSig bSig = bGenArgs != null && bGenArgs.Count > 0
                    ? new GenericInstSig(bDef.ToTypeSig() as ClassOrValueTypeSig, bGenArgs)
                    : bDef.ToTypeSig();
                foreach (MethodDef bm in bDef.Methods)
                {
                    if (bm == null || bm.IsStatic || !bm.IsAbstract || bm.HasGenericParameters)
                        continue;
                    string bName = ExtractSimpleMemberName(bm.Name?.String);
                    if (string.IsNullOrEmpty(bName) || bName.StartsWith("get_", StringComparison.Ordinal) || bName.StartsWith("set_", StringComparison.Ordinal))
                        continue;
                    var bParams = bm.MethodSig?.Params;
                    if ((bParams?.Count ?? 0) != dimParams.Count)
                        continue;
                    TypeSig bRet = SubstituteGenericArgs(bm.ReturnType, bGenArgs);
                    if (bRet?.FullName != dimRet?.FullName)
                        continue;

                    bool paramsMatch = true;
                    var resolvedBParams = new List<TypeSig>(dimParams.Count);
                    for (int i = 0; i < dimParams.Count; i++)
                    {
                        TypeSig bp = SubstituteGenericArgs(bParams[i], bGenArgs);
                        if (bp?.FullName != dimParams[i]?.FullName)
                        {
                            paramsMatch = false;
                            break;
                        }
                        resolvedBParams.Add(bp);
                    }
                    if (paramsMatch)
                        matches.Add((bSig, bName, bRet, resolvedBParams));
                }
            }

            if (matches.Count == 1)
                return matches;

            // 若多个不同基接口恰好声明了完全同名同签名的方法（如 IValueTaskSource.OnCompleted 与 IValueTaskSource<T>.OnCompleted），全部返回
            if (matches.Count > 1 && matches.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() == 1)
                return matches;

            return result;
        }

        private static void CollectInterfacesTransitive(
            TypeDef td,
            IList<TypeSig> currentGenArgs,
            List<(TypeDef Def, IList<TypeSig> GenArgs)> output,
            HashSet<string> visited)
        {
            if (td == null)
                return;

            for (TypeDef cur = td; cur != null; cur = cur.BaseType?.ResolveTypeDef())
            {
                foreach (InterfaceImpl impl in cur.Interfaces)
                {
                    ITypeDefOrRef iRef = impl?.Interface;
                    TypeDef iDef = iRef?.ResolveTypeDef();
                    if (iDef == null || !iDef.IsInterface)
                        continue;

                    IList<TypeSig> iGenArgs = null;
                    if (iRef is TypeSpec ts && ts.TypeSig is GenericInstSig gi)
                    {
                        iGenArgs = gi.GenericArguments.Select(a => SubstituteGenericArgs(a, currentGenArgs)).ToList();
                    }

                    if (visited.Add(iDef.FullName))
                    {
                        output.Add((iDef, iGenArgs));
                        CollectInterfacesTransitive(iDef, iGenArgs, output, visited);
                    }
                }
                if (cur.IsInterface)
                    break;
            }
        }

        private static TypeSig SubstituteGenericArgs(TypeSig sig, IList<TypeSig> genArgs)
        {
            if (sig == null || genArgs == null || genArgs.Count == 0)
                return sig;
            if (sig is GenericVar gv && gv.Number < genArgs.Count)
                return genArgs[(int)gv.Number];
            if (sig is GenericInstSig gi)
                return new GenericInstSig(gi.GenericType, gi.GenericArguments.Select(a => SubstituteGenericArgs(a, genArgs)).ToList());
            if (sig is SZArraySig sz)
                return new SZArraySig(SubstituteGenericArgs(sz.Next, genArgs));
            if (sig is ByRefSig br)
                return new ByRefSig(SubstituteGenericArgs(br.Next, genArgs));
            return sig;
        }

        private static bool TryExtractSimpleDimForwardingCall(
            MethodDef dim,
            out IMethod forwardedMethod,
            out List<int> forwardedParamIndices)
        {
            forwardedMethod = null;
            forwardedParamIndices = null;

            var instrs = dim.Body.Instructions;
            var args = new List<int>();
            bool sawThis = false;

            for (int i = 0; i < instrs.Count; i++)
            {
                Instruction ins = instrs[i];
                switch (ins.OpCode.Code)
                {
                    case Code.Nop:
                    case Code.Ret:
                    case Code.Pop:
                    case Code.Dup:
                    case Code.Br:
                    case Code.Br_S:
                    case Code.Brfalse:
                    case Code.Brfalse_S:
                    case Code.Brtrue:
                    case Code.Brtrue_S:
                    case Code.Beq:
                    case Code.Beq_S:
                    case Code.Bne_Un:
                    case Code.Bne_Un_S:
                    case Code.Initobj:
                    case Code.Ldnull:
                    case Code.Ldc_I4_0:
                    case Code.Ldc_I4_1:
                    case Code.Ldc_I4_M1:
                    case Code.Ldc_I4:
                    case Code.Ldc_I4_S:
                    case Code.And:
                    case Code.Box:
                    case Code.Unbox_Any:
                    case Code.Castclass:
                    case Code.Constrained:
                    case Code.Conv_I:
                    case Code.Conv_I1:
                    case Code.Conv_I2:
                    case Code.Conv_I4:
                    case Code.Conv_I8:
                    case Code.Conv_U:
                    case Code.Conv_U1:
                    case Code.Conv_U2:
                    case Code.Conv_U4:
                    case Code.Conv_U8:
                    case Code.Stloc_0:
                    case Code.Stloc_1:
                    case Code.Stloc_2:
                    case Code.Stloc_3:
                    case Code.Stloc_S:
                    case Code.Stloc:
                    case Code.Ldloc_0:
                    case Code.Ldloc_1:
                    case Code.Ldloc_2:
                    case Code.Ldloc_3:
                    case Code.Ldloc_S:
                    case Code.Ldloc:
                    case Code.Ldloca_S:
                    case Code.Ldloca:
                        break;
                    case Code.Ldarg_0:
                        if (forwardedMethod == null)
                            sawThis = true;
                        break;
                    case Code.Ldarg_1:
                        if (forwardedMethod == null && sawThis) args.Add(0);
                        break;
                    case Code.Ldarg_2:
                        if (forwardedMethod == null && sawThis) args.Add(1);
                        break;
                    case Code.Ldarg_3:
                        if (forwardedMethod == null && sawThis) args.Add(2);
                        break;
                    case Code.Ldarg_S:
                    case Code.Ldarg:
                        if (forwardedMethod == null && sawThis && ins.Operand is Parameter p && p.Index > 0)
                            args.Add(p.Index - 1);
                        break;
                    case Code.Call:
                    case Code.Callvirt:
                        if (forwardedMethod != null)
                            return false; // 超过一次调用的非简单转发，跳过
                        if (!sawThis || !(ins.Operand is IMethod m) || m.MethodSig == null || !m.MethodSig.HasThis)
                            return false;
                        forwardedMethod = m;
                        break;
                    default:
                        return false;
                }
            }

            if (forwardedMethod == null)
                return false;

            int expectedArgs = forwardedMethod.MethodSig.Params.Count;
            if (args.Count < expectedArgs)
                return false;
            if (args.Count > expectedArgs)
                args = args.Skip(args.Count - expectedArgs).ToList();

            forwardedParamIndices = args;
            return true;
        }

        private static Expression CreateSignedLiteral(int val)
        {
            if (val == int.MinValue)
                return new PrimitiveExpression(int.MinValue);
            if (val < 0)
                return new UnaryOperatorExpression(UnaryOperatorType.Minus, new PrimitiveExpression(-val));
            return new PrimitiveExpression(val);
        }

        private static Expression CreateSignedLongLiteral(long val)
        {
            if (val == long.MinValue)
                return new PrimitiveExpression(long.MinValue);
            if (val < 0)
                return new UnaryOperatorExpression(UnaryOperatorType.Minus, new PrimitiveExpression(-val));
            return new PrimitiveExpression(val);
        }
    }
}
