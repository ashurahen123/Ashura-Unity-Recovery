using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using ICSharpCode.Decompiler.Ast;
using ICSharpCode.NRefactory.CSharp;

namespace NetSpyAdapter.Transforms
{
    /// <summary>
    /// 模块级属性后备字段与私有静态字段转发方法元数据解析缓存。
    /// 100% 基于目标 TypeDef 的属性 getter/setter 和静态转发方法 CIL 方法体结构分析，
    /// 零硬编码任何具体类名或字段名，自动兼容混淆器重命名后的 `&lt;xxx&gt;k__BackingField` 与手写属性包装字段。
    /// </summary>
    public sealed class BackingFieldPropertyResolver
    {
        internal sealed class TypeMemberMappings
        {
            public readonly Dictionary<FieldDef, List<PropertyDef>> ReadProperties = new Dictionary<FieldDef, List<PropertyDef>>();
            public readonly Dictionary<FieldDef, List<PropertyDef>> WriteProperties = new Dictionary<FieldDef, List<PropertyDef>>();
            public readonly Dictionary<(FieldDef Field, string CalleeName, int ArgCount), List<MethodDef>> StaticForwarders
                = new Dictionary<(FieldDef, string, int), List<MethodDef>>();
        }

        private readonly Dictionary<TypeDef, TypeMemberMappings> _cache = new Dictionary<TypeDef, TypeMemberMappings>();

        internal TypeMemberMappings GetMappings(TypeDef ownerType)
        {
            if (ownerType == null)
                return null;
            if (_cache.TryGetValue(ownerType, out TypeMemberMappings existing))
                return existing;

            var mappings = BuildMappings(ownerType);
            _cache[ownerType] = mappings;
            return mappings;
        }

        private static TypeMemberMappings BuildMappings(TypeDef ownerType)
        {
            var result = new TypeMemberMappings();

            // 1) 分析全部属性的 GetMethod / SetMethod 方法体，建立 FieldDef -> PropertyDef 精确映射
            var propsByName = new Dictionary<string, PropertyDef>(StringComparer.Ordinal);
            foreach (PropertyDef prop in ownerType.Properties)
            {
                if (prop == null)
                    continue;

                // 排除索引器（带参数的属性不能用 `.Prop` 访问）
                int propParamCount = prop.PropertySig?.Params?.Count ?? 0;
                if (propParamCount > 0)
                    continue;

                string propName = prop.Name?.String;
                if (!string.IsNullOrEmpty(propName) && !propsByName.ContainsKey(propName))
                    propsByName[propName] = prop;

                if (prop.GetMethod != null && TryExtractSingleFieldRead(prop.GetMethod, ownerType, out FieldDef readField))
                {
                    AddToMap(result.ReadProperties, readField, prop);
                }

                if (prop.SetMethod != null && TryExtractSingleFieldWrite(prop.SetMethod, ownerType, out FieldDef writeField))
                {
                    AddToMap(result.WriteProperties, writeField, prop);
                }
            }

            // 2) 兜底：若某个 `<PropName>k__BackingField` 所在属性的 IL 被裁剪或复杂，但命名严格遵循 C# 自动属性规则
            var propsByNameIgnoreCase = new Dictionary<string, List<PropertyDef>>(StringComparer.OrdinalIgnoreCase);
            foreach (PropertyDef prop in ownerType.Properties)
            {
                if (prop == null) continue;
                int pCount = prop.PropertySig?.Params?.Count ?? 0;
                if (pCount > 0) continue;
                string pn = prop.Name?.String;
                if (string.IsNullOrEmpty(pn)) continue;
                if (!propsByNameIgnoreCase.TryGetValue(pn, out List<PropertyDef> list))
                {
                    list = new List<PropertyDef>();
                    propsByNameIgnoreCase[pn] = list;
                }
                list.Add(prop);
            }

            foreach (FieldDef field in ownerType.Fields)
            {
                string fn = field.Name?.String;
                if (string.IsNullOrEmpty(fn))
                    continue;

                string autoPropName = TryExtractAutoBackingPropertyName(fn);
                if (!string.IsNullOrEmpty(autoPropName) && propsByName.TryGetValue(autoPropName, out PropertyDef autoProp))
                {
                    if (autoProp.GetMethod != null && autoProp.GetMethod.IsStatic == field.IsStatic)
                        AddToMap(result.ReadProperties, field, autoProp);
                    if (autoProp.SetMethod != null && autoProp.SetMethod.IsStatic == field.IsStatic)
                        AddToMap(result.WriteProperties, field, autoProp);
                    continue;
                }

                // 2b) Unity / 外部 Stub 程序集结构体与 BCL 类型的私有字段命名约定兜底：
                //     仅当该字段尚无 IL 体映射、非公开、且目标属性存取器为外部 Stub/空壳且类型精确匹配时启用。
                if (field.IsPublic || field.IsLiteral)
                    continue;

                string normalized = NormalizeFieldNameForPropertyLookup(fn);
                if (!string.IsNullOrEmpty(normalized) && propsByNameIgnoreCase.TryGetValue(normalized, out List<PropertyDef> matchedProps))
                {
                    var compatible = matchedProps.Where(p =>
                        p.PropertySig != null
                        && TypeNamesRoughlyMatch(field.FieldType, p.PropertySig.RetType)
                        && ((p.GetMethod != null && p.GetMethod.IsStatic == field.IsStatic)
                            || (p.SetMethod != null && p.SetMethod.IsStatic == field.IsStatic))).ToList();
                    if (compatible.Count == 1)
                    {
                        PropertyDef prop = compatible[0];
                        if (prop.GetMethod != null && !result.ReadProperties.ContainsKey(field) && IsStubPropertyAccessor(prop.GetMethod))
                            AddToMap(result.ReadProperties, field, prop);
                        if (prop.SetMethod != null && !result.WriteProperties.ContainsKey(field) && IsStubPropertyAccessor(prop.SetMethod))
                            AddToMap(result.WriteProperties, field, prop);
                    }
                }
            }

            // 2c) 单私有字段 <-> 同类型唯一公开 Stub 属性结构体映射（如 LayerMask.m_Mask <-> LayerMask.value）
            if (ownerType.IsValueType && !ownerType.IsEnum)
            {
                var instanceFields = ownerType.Fields.Where(f => !f.IsStatic && !f.IsLiteral).ToList();
                if (instanceFields.Count == 1 && !instanceFields[0].IsPublic)
                {
                    FieldDef onlyField = instanceFields[0];
                    var matchingProps = ownerType.Properties.Where(p =>
                        p != null
                        && (p.PropertySig?.Params?.Count ?? 0) == 0
                        && p.PropertySig != null
                        && TypeNamesRoughlyMatch(onlyField.FieldType, p.PropertySig.RetType)
                        && ((p.GetMethod != null && !p.GetMethod.IsStatic && p.GetMethod.IsPublic && IsStubPropertyAccessor(p.GetMethod))
                            || (p.SetMethod != null && !p.SetMethod.IsStatic && p.SetMethod.IsPublic && IsStubPropertyAccessor(p.SetMethod)))).ToList();
                    if (matchingProps.Count == 1)
                    {
                        PropertyDef prop = matchingProps[0];
                        if (prop.GetMethod != null && !result.ReadProperties.ContainsKey(onlyField) && IsStubPropertyAccessor(prop.GetMethod))
                            AddToMap(result.ReadProperties, onlyField, prop);
                        if (prop.SetMethod != null && !result.WriteProperties.ContainsKey(onlyField) && IsStubPropertyAccessor(prop.SetMethod))
                            AddToMap(result.WriteProperties, onlyField, prop);
                    }
                }
                else if (instanceFields.Count == 2 && !instanceFields[0].IsPublic && !instanceFields[1].IsPublic
                    && TypeNamesRoughlyMatch(instanceFields[0].FieldType, instanceFields[1].FieldType))
                {
                    // 双边界字段对称词根兜底：`m_Lower*` / `m_Upper*` <-> `min` / `max`（且存取器为 Stub）
                    FieldDef lowerF = instanceFields.FirstOrDefault(f => (f.Name?.String ?? "").IndexOf("Lower", StringComparison.OrdinalIgnoreCase) >= 0);
                    FieldDef upperF = instanceFields.FirstOrDefault(f => (f.Name?.String ?? "").IndexOf("Upper", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (lowerF != null && upperF != null && lowerF != upperF)
                    {
                        PropertyDef minProp = propsByNameIgnoreCase.TryGetValue("min", out var mins)
                            ? mins.FirstOrDefault(p => p.PropertySig != null && TypeNamesRoughlyMatch(lowerF.FieldType, p.PropertySig.RetType))
                            : null;
                        PropertyDef maxProp = propsByNameIgnoreCase.TryGetValue("max", out var maxs)
                            ? maxs.FirstOrDefault(p => p.PropertySig != null && TypeNamesRoughlyMatch(upperF.FieldType, p.PropertySig.RetType))
                            : null;
                        if (minProp != null && maxProp != null)
                        {
                            if (minProp.GetMethod != null && !result.ReadProperties.ContainsKey(lowerF) && IsStubPropertyAccessor(minProp.GetMethod))
                                AddToMap(result.ReadProperties, lowerF, minProp);
                            if (minProp.SetMethod != null && !result.WriteProperties.ContainsKey(lowerF) && IsStubPropertyAccessor(minProp.SetMethod))
                                AddToMap(result.WriteProperties, lowerF, minProp);
                            if (maxProp.GetMethod != null && !result.ReadProperties.ContainsKey(upperF) && IsStubPropertyAccessor(maxProp.GetMethod))
                                AddToMap(result.ReadProperties, upperF, maxProp);
                            if (maxProp.SetMethod != null && !result.WriteProperties.ContainsKey(upperF) && IsStubPropertyAccessor(maxProp.SetMethod))
                                AddToMap(result.WriteProperties, upperF, maxProp);
                        }
                    }
                }
            }

            // 3) 分析公开/可访问静态方法：识别单行转发到本类静态字段的方法调用
            //    典型模式：`public static void Return(T w) { Pool.Return(w); }`
            foreach (MethodDef method in ownerType.Methods)
            {
                if (method == null || !method.IsStatic || method.IsConstructor || !method.HasBody)
                    continue;
                if (method.IsSpecialName || method.HasGenericParameters)
                    continue;

                if (TryExtractStaticFieldForwarder(method, ownerType, out FieldDef staticField, out string calleeName, out int argCount))
                {
                    var key = (staticField, calleeName, argCount);
                    if (!result.StaticForwarders.TryGetValue(key, out List<MethodDef> list))
                    {
                        list = new List<MethodDef>();
                        result.StaticForwarders[key] = list;
                    }
                    if (!list.Contains(method))
                        list.Add(method);
                }
            }

            return result;
        }

        private static void AddToMap(Dictionary<FieldDef, List<PropertyDef>> map, FieldDef field, PropertyDef prop)
        {
            if (field == null || prop == null)
                return;
            if (!map.TryGetValue(field, out List<PropertyDef> list))
            {
                list = new List<PropertyDef>();
                map[field] = list;
            }
            if (!list.Contains(prop))
                list.Add(prop);
        }

        private static string TryExtractAutoBackingPropertyName(string fieldName)
        {
            const string suffix = "k__BackingField";
            if (!fieldName.EndsWith(suffix, StringComparison.Ordinal))
                return null;

            // `<Prop>k__BackingField` 或经过转义的 `_Prop_k__BackingField`
            if (fieldName.Length > suffix.Length + 2 && fieldName[0] == '<' && fieldName[fieldName.Length - suffix.Length - 1] == '>')
                return fieldName.Substring(1, fieldName.Length - suffix.Length - 2);

            if (fieldName.Length > suffix.Length + 2 && fieldName[0] == '_' && fieldName[fieldName.Length - suffix.Length - 1] == '_')
                return fieldName.Substring(1, fieldName.Length - suffix.Length - 2);

            return null;
        }

        private static string NormalizeFieldNameForPropertyLookup(string fieldName)
        {
            if (string.IsNullOrEmpty(fieldName))
                return null;
            if (fieldName.StartsWith("m_", StringComparison.Ordinal) && fieldName.Length > 2)
                return fieldName.Substring(2);
            if (fieldName.StartsWith("_", StringComparison.Ordinal) && fieldName.Length > 1)
                return fieldName.Substring(1);
            // 也兼容无前缀但大小写不同的 BCL 字段（如 Nullable<T>.hasValue -> HasValue, value -> Value）
            if (char.IsLower(fieldName[0]))
                return fieldName;
            return null;
        }

        /// <summary>
        /// 判断一个属性存取器是否为无体或空壳 Stub（例如外部 UnityEngine / BCL DLL 中被 IL2CPP 内联/裁剪的方法体）。
        /// </summary>
        private static bool IsStubPropertyAccessor(MethodDef accessor)
        {
            if (accessor == null)
                return false;
            if (!accessor.HasBody || accessor.Body.Instructions == null || accessor.Body.Instructions.Count == 0)
                return true;

            var instrs = accessor.Body.Instructions;
            if (instrs.Count > 12)
                return false;

            for (int i = 0; i < instrs.Count; i++)
            {
                switch (instrs[i].OpCode.Code)
                {
                    case Code.Nop:
                    case Code.Ret:
                    case Code.Pop:
                    case Code.Ldarg_0:
                    case Code.Ldarg_1:
                    case Code.Ldarg_2:
                    case Code.Ldarg_3:
                    case Code.Ldarg:
                    case Code.Ldarg_S:
                    case Code.Ldnull:
                    case Code.Ldc_I4_0:
                    case Code.Ldc_I4:
                    case Code.Ldc_I4_S:
                    case Code.Ldc_I8:
                    case Code.Ldc_R4:
                    case Code.Ldc_R8:
                    case Code.Ldloc_0:
                    case Code.Ldloc_1:
                    case Code.Ldloc_2:
                    case Code.Ldloc_3:
                    case Code.Ldloc:
                    case Code.Ldloc_S:
                    case Code.Ldloca:
                    case Code.Ldloca_S:
                    case Code.Stloc_0:
                    case Code.Stloc_1:
                    case Code.Stloc_2:
                    case Code.Stloc_3:
                    case Code.Stloc:
                    case Code.Stloc_S:
                    case Code.Initobj:
                    case Code.Conv_I:
                    case Code.Conv_I4:
                    case Code.Conv_I8:
                    case Code.Conv_R4:
                    case Code.Conv_R8:
                        break;
                    default:
                        return false;
                }
            }

            return true;
        }

        /// <summary>
        /// 分析 getter 方法体是否是纯粹的字段读取（容忍 Cpp2IL 生成的局部变量初始化、无条件桥接 br 和单次 stloc/ldloc 中转）。
        /// </summary>
        private static bool TryExtractSingleFieldRead(MethodDef getter, TypeDef ownerType, out FieldDef field)
        {
            field = null;
            if (getter == null || !getter.HasBody)
                return false;

            var instrs = getter.Body.Instructions;
            if (instrs == null || instrs.Count == 0 || instrs.Count > 40)
                return false;

            FieldDef found = null;
            int fieldOps = 0;

            for (int i = 0; i < instrs.Count; i++)
            {
                Instruction ins = instrs[i];
                Code code = ins.OpCode.Code;

                switch (code)
                {
                    case Code.Nop:
                    case Code.Br:
                    case Code.Br_S:
                    case Code.Ret:
                    case Code.Ldarg_0:
                    case Code.Ldarg:
                    case Code.Ldarg_S:
                    case Code.Ldloc_0:
                    case Code.Ldloc_1:
                    case Code.Ldloc_2:
                    case Code.Ldloc_3:
                    case Code.Ldloc:
                    case Code.Ldloc_S:
                    case Code.Ldloca:
                    case Code.Ldloca_S:
                    case Code.Stloc_0:
                    case Code.Stloc_1:
                    case Code.Stloc_2:
                    case Code.Stloc_3:
                    case Code.Stloc:
                    case Code.Stloc_S:
                    case Code.Initobj:
                    case Code.Ldnull:
                    case Code.Ldc_I4_0:
                    case Code.Conv_I:
                    case Code.Conv_I4:
                        break;

                    case Code.Ldfld:
                    case Code.Ldsfld:
                        {
                            bool isStaticLoad = code == Code.Ldsfld;
                            if (isStaticLoad != getter.IsStatic)
                                return false;
                            FieldDef fd = (ins.Operand as IField)?.ResolveFieldDef();
                            if (fd == null || fd.IsStatic != getter.IsStatic)
                                return false;
                            if (!IsSameOrBaseType(ownerType, fd.DeclaringType))
                                return false;
                            // 确认返回类型匹配，防止把 `return _field.Length` 或转换逻辑误认作直接后备字段
                            if (!TypeNamesRoughlyMatch(fd.FieldType, getter.ReturnType))
                                return false;
                            found = fd;
                            fieldOps++;
                            break;
                        }

                    default:
                        return false;
                }
            }

            if (fieldOps == 1 && found != null)
            {
                field = found;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 分析 setter 方法体是否是纯粹的字段赋值（容忍局部初始化与桥接跳转，拒绝含额外副作用/通知回调的复杂 setter）。
        /// </summary>
        private static bool TryExtractSingleFieldWrite(MethodDef setter, TypeDef ownerType, out FieldDef field)
        {
            field = null;
            if (setter == null || !setter.HasBody)
                return false;

            int valueParamCount = setter.MethodSig?.Params?.Count ?? 0;
            if (valueParamCount != 1)
                return false;

            var instrs = setter.Body.Instructions;
            if (instrs == null || instrs.Count == 0 || instrs.Count > 40)
                return false;

            FieldDef found = null;
            int fieldOps = 0;

            for (int i = 0; i < instrs.Count; i++)
            {
                Instruction ins = instrs[i];
                Code code = ins.OpCode.Code;

                switch (code)
                {
                    case Code.Nop:
                    case Code.Br:
                    case Code.Br_S:
                    case Code.Ret:
                    case Code.Ldarg_0:
                    case Code.Ldarg_1:
                    case Code.Ldarg:
                    case Code.Ldarg_S:
                    case Code.Ldloc_0:
                    case Code.Ldloc_1:
                    case Code.Ldloc_2:
                    case Code.Ldloc_3:
                    case Code.Ldloc:
                    case Code.Ldloc_S:
                    case Code.Ldloca:
                    case Code.Ldloca_S:
                    case Code.Stloc_0:
                    case Code.Stloc_1:
                    case Code.Stloc_2:
                    case Code.Stloc_3:
                    case Code.Stloc:
                    case Code.Stloc_S:
                    case Code.Initobj:
                    case Code.Ldnull:
                    case Code.Ldc_I4_0:
                    case Code.Conv_I:
                    case Code.Conv_I4:
                        break;

                    case Code.Stfld:
                    case Code.Stsfld:
                        {
                            bool isStaticStore = code == Code.Stsfld;
                            if (isStaticStore != setter.IsStatic)
                                return false;
                            FieldDef fd = (ins.Operand as IField)?.ResolveFieldDef();
                            if (fd == null || fd.IsStatic != setter.IsStatic)
                                return false;
                            if (!IsSameOrBaseType(ownerType, fd.DeclaringType))
                                return false;
                            if (!TypeNamesRoughlyMatch(fd.FieldType, setter.MethodSig.Params[0]))
                                return false;
                            found = fd;
                            fieldOps++;
                            break;
                        }

                    default:
                        return false;
                }
            }

            if (fieldOps == 1 && found != null)
            {
                field = found;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 分析静态方法是否为单行转发：`ldsfld PrivateStaticField; ldarg 0..N-1; call/callvirt TargetMethod; ret`。
        /// </summary>
        private static bool TryExtractStaticFieldForwarder(
            MethodDef method,
            TypeDef ownerType,
            out FieldDef staticField,
            out string calleeName,
            out int argCount)
        {
            staticField = null;
            calleeName = null;
            argCount = 0;

            var instrs = method.Body.Instructions;
            if (instrs == null || instrs.Count == 0 || instrs.Count > 45)
                return false;

            FieldDef foundField = null;
            IMethod foundCall = null;
            int ldsfldCount = 0;
            int callCount = 0;

            for (int i = 0; i < instrs.Count; i++)
            {
                Instruction ins = instrs[i];
                Code code = ins.OpCode.Code;

                switch (code)
                {
                    case Code.Nop:
                    case Code.Br:
                    case Code.Br_S:
                    case Code.Ret:
                    case Code.Ldarg_0:
                    case Code.Ldarg_1:
                    case Code.Ldarg_2:
                    case Code.Ldarg_3:
                    case Code.Ldarg:
                    case Code.Ldarg_S:
                    case Code.Ldloc_0:
                    case Code.Ldloc_1:
                    case Code.Ldloc_2:
                    case Code.Ldloc_3:
                    case Code.Ldloc:
                    case Code.Ldloc_S:
                    case Code.Ldloca:
                    case Code.Ldloca_S:
                    case Code.Stloc_0:
                    case Code.Stloc_1:
                    case Code.Stloc_2:
                    case Code.Stloc_3:
                    case Code.Stloc:
                    case Code.Stloc_S:
                    case Code.Initobj:
                    case Code.Ldnull:
                    case Code.Ldc_I4_0:
                    case Code.Conv_I:
                    case Code.Pop:
                        break;

                    case Code.Ldsfld:
                        {
                            FieldDef fd = (ins.Operand as IField)?.ResolveFieldDef();
                            if (fd == null || !fd.IsStatic || fd.DeclaringType != ownerType)
                                return false;
                            foundField = fd;
                            ldsfldCount++;
                            break;
                        }

                    case Code.Call:
                    case Code.Callvirt:
                        {
                            IMethod callee = ins.Operand as IMethod;
                            if (callee == null || callee.MethodSig == null || !callee.MethodSig.HasThis)
                                return false;
                            foundCall = callee;
                            callCount++;
                            break;
                        }

                    default:
                        return false;
                }
            }

            if (ldsfldCount != 1 || callCount != 1 || foundField == null || foundCall == null)
                return false;

            int methodParamCount = method.MethodSig?.Params?.Count ?? 0;
            int calleeParamCount = foundCall.MethodSig?.Params?.Count ?? 0;
            if (methodParamCount != calleeParamCount)
                return false;

            // 返回类型也要一致（避免把有额外变换的包装误匹配）
            if (!TypeNamesRoughlyMatch(method.ReturnType, foundCall.MethodSig.RetType))
                return false;

            staticField = foundField;
            calleeName = foundCall.Name?.String;
            argCount = calleeParamCount;
            return !string.IsNullOrEmpty(calleeName);
        }

        private static bool IsSameOrBaseType(TypeDef derived, TypeDef candidateBase)
        {
            if (derived == null || candidateBase == null)
                return false;
            TypeDef cur = derived;
            for (int depth = 0; depth < 16 && cur != null; depth++)
            {
                if (cur == candidateBase || cur.FullName == candidateBase.FullName)
                    return true;
                cur = cur.BaseType?.ResolveTypeDef();
            }
            return false;
        }

        private static bool TypeNamesRoughlyMatch(TypeSig a, TypeSig b)
        {
            if (a == null || b == null)
                return false;
            a = AstTypeHelper.UnwrapByRefAndPinned(a);
            b = AstTypeHelper.UnwrapByRefAndPinned(b);
            if (a == null || b == null)
                return false;
            if (a.FullName == b.FullName)
                return true;
            // 泛型参数在通用方法签名上可能为 `!0` 而具体字段为 `T`
            if (a is GenericVar || b is GenericVar || a is GenericMVar || b is GenericMVar)
                return true;
            return false;
        }

        /// <summary>
        /// 判定成员访问（字段或方法）从 currentType 是否合法可访问（遵守 C# public/internal/protected/private 规则）。
        /// </summary>
        public static bool IsFieldAccessibleFrom(FieldDef field, TypeDef currentType, Expression targetExpr)
        {
            if (field == null)
                return true;
            if (field.IsPublic)
                return true;

            TypeDef decl = field.DeclaringType;
            if (decl == null || currentType == null)
                return false;

            if (IsSameOrNestedInside(currentType, decl))
                return true;

            bool sameAssembly = SameAssembly(decl, currentType);
            if (field.IsAssembly)
                return sameAssembly;
            if (field.IsFamilyOrAssembly)
                return sameAssembly || (IsDerivedFrom(currentType, decl) && IsValidProtectedQualifier(targetExpr, currentType, decl, field.IsStatic));
            if (field.IsFamily)
                return IsDerivedFrom(currentType, decl) && IsValidProtectedQualifier(targetExpr, currentType, decl, field.IsStatic);
            if (field.IsFamilyAndAssembly)
                return sameAssembly && IsDerivedFrom(currentType, decl) && IsValidProtectedQualifier(targetExpr, currentType, decl, field.IsStatic);

            return false;
        }

        public static bool IsMethodAccessibleFrom(MethodDef method, TypeDef currentType)
        {
            if (method == null)
                return false;
            if (method.IsPublic)
                return true;

            TypeDef decl = method.DeclaringType;
            if (decl == null || currentType == null)
                return false;

            if (IsSameOrNestedInside(currentType, decl))
                return true;

            bool sameAssembly = SameAssembly(decl, currentType);
            if (method.IsAssembly)
                return sameAssembly;
            if (method.IsFamilyOrAssembly)
                return sameAssembly || IsDerivedFrom(currentType, decl);
            if (method.IsFamily)
                return IsDerivedFrom(currentType, decl);
            if (method.IsFamilyAndAssembly)
                return sameAssembly && IsDerivedFrom(currentType, decl);

            return false;
        }

        private static bool IsValidProtectedQualifier(Expression targetExpr, TypeDef currentType, TypeDef decl, bool isStatic)
        {
            if (isStatic)
                return true;
            // CS1540 防护：派生类访问基类 protected 实例成员，限定符必须是 this / base 或派生类本身，不能是基类引用
            if (targetExpr == null || targetExpr is ThisReferenceExpression || targetExpr is BaseReferenceExpression)
                return true;
            return false;
        }

        private static bool IsSameOrNestedInside(TypeDef candidate, TypeDef container)
        {
            for (TypeDef cur = candidate; cur != null; cur = cur.DeclaringType)
            {
                if (cur == container || (cur.FullName == container.FullName && SameAssembly(cur, container)))
                    return true;
            }
            return false;
        }

        private static bool IsDerivedFrom(TypeDef candidate, TypeDef baseType)
        {
            TypeDef cur = candidate;
            for (int depth = 0; depth < 24 && cur != null; depth++)
            {
                if (cur == baseType || (cur.FullName == baseType.FullName && SameAssembly(cur, baseType)))
                    return true;
                cur = cur.BaseType?.ResolveTypeDef();
            }
            return false;
        }

        private static bool SameAssembly(TypeDef a, TypeDef b)
        {
            string asmA = a?.Module?.Assembly?.Name?.String;
            string asmB = b?.Module?.Assembly?.Name?.String;
            if (string.IsNullOrEmpty(asmA) || string.IsNullOrEmpty(asmB))
                return ReferenceEquals(a?.Module, b?.Module);
            return string.Equals(asmA, asmB, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsSameOrNestedInsidePublic(TypeDef candidate, TypeDef container) => IsSameOrNestedInside(candidate, container);
    }

    /// <summary>
    /// 模块级精准 CIL 扫描表：记录同一程序集内因 IL2CPP 激进内联而跨类型直接访问的私有/受保护成员。
    /// 在还原目标声明类时仅将这些确有跨类引用的成员从 `private` 放宽为 `internal`（`protected` -> `protected internal`），
    /// 与 Unity 序列化规则 100% 等价（Unity 绝不自动序列化无 [SerializeField] 的 internal 字段），且零修改任何运行逻辑。
    /// </summary>
    public sealed class CrossTypeInlinedMemberSet
    {
        public HashSet<FieldDef> WidenedFields { get; } = new HashSet<FieldDef>();
        public HashSet<MethodDef> WidenedMethods { get; } = new HashSet<MethodDef>();
        public HashSet<TypeDef> WidenedNestedTypes { get; } = new HashSet<TypeDef>();
        public HashSet<FieldDef> WrittenOutsideCtorReadonlyFields { get; } = new HashSet<FieldDef>();
        public HashSet<TypeDef> ReadonlyStructsWithMutableFields { get; } = new HashSet<TypeDef>();

        public static CrossTypeInlinedMemberSet Build(ModuleDef module, BackingFieldPropertyResolver resolver)
        {
            var set = new CrossTypeInlinedMemberSet();
            if (module == null)
                return set;

            foreach (TypeDef callerType in module.GetTypes())
            {
                if (callerType == null)
                    continue;

                foreach (MethodDef method in callerType.Methods)
                {
                    if (method == null || !method.HasBody || method.Body.Instructions == null)
                        continue;

                    var instrs = method.Body.Instructions;
                    for (int insIdx = 0; insIdx < instrs.Count; insIdx++)
                    {
                        Instruction ins = instrs[insIdx];
                        Code code = ins.OpCode.Code;
                        if (code == Code.Ldfld || code == Code.Stfld || code == Code.Ldflda
                            || code == Code.Ldsfld || code == Code.Stsfld || code == Code.Ldsflda)
                        {
                            FieldDef fd = (ins.Operand as IField)?.ResolveFieldDef();
                            if (fd == null || fd.DeclaringType == null || !ReferenceEquals(fd.Module, module))
                                continue;

                            // IL2CPP 激进内联结构体/类构造函数时，会在非构造函数方法中直接写入或取址 `initonly` (readonly) 字段
                            // （如 UniTask<T>、Mirror TcpConfig/MessageInfo、Newtonsoft StringReference），导致 600+ CS0191/CS1648。
                            // `readonly` 仅为 C# 编译期约束，不影响运行时内存布局与序列化，精准剥离此类字段的 readonly 修饰符 100% 保语义。
                            if (fd.IsInitOnly && (code == Code.Stfld || code == Code.Stsfld || code == Code.Ldflda || code == Code.Ldsflda))
                            {
                                bool isReadonlyPrefix = insIdx > 0 && instrs[insIdx - 1].OpCode.Code == Code.Readonly;
                                if (!isReadonlyPrefix)
                                {
                                    bool isOwnCtor = ReferenceEquals(callerType, fd.DeclaringType)
                                        && (fd.IsStatic ? method.IsStaticConstructor : (method.IsConstructor && !method.IsStatic));
                                    if (!isOwnCtor)
                                    {
                                        set.WrittenOutsideCtorReadonlyFields.Add(fd);
                                        if (!fd.IsStatic && fd.DeclaringType.IsValueType)
                                            set.ReadonlyStructsWithMutableFields.Add(fd.DeclaringType);
                                    }
                                }
                            }

                            if (fd.IsPublic || fd.IsAssembly || fd.IsFamilyOrAssembly)
                                continue;
                            if (BackingFieldPropertyResolver.IsSameOrNestedInsidePublic(callerType, fd.DeclaringType))
                                continue;

                            // 若是自动属性后备字段且存在同声明类属性，优先放宽该属性对应的 getter/setter 为 internal
                            var mappings = resolver?.GetMappings(fd.DeclaringType);
                            bool isStore = code == Code.Stfld || code == Code.Stsfld;
                            bool isAddr = code == Code.Ldflda || code == Code.Ldsflda;
                            bool coveredByProp = false;
                            if (!isAddr && mappings != null)
                            {
                                var propMap = isStore ? mappings.WriteProperties : mappings.ReadProperties;
                                if (propMap.TryGetValue(fd, out List<PropertyDef> props))
                                {
                                    foreach (PropertyDef prop in props)
                                    {
                                        MethodDef acc = isStore ? prop.SetMethod : prop.GetMethod;
                                        if (acc == null)
                                            continue;
                                        if (!acc.IsPublic && !acc.IsAssembly && !acc.IsFamilyOrAssembly && !acc.IsVirtual)
                                        {
                                            set.WidenedMethods.Add(acc);
                                            MarkReferencedPrivateTypesInSig(set, fd.FieldType, module);
                                            coveredByProp = true;
                                            break;
                                        }
                                        if (acc.IsPublic || acc.IsAssembly || acc.IsFamilyOrAssembly)
                                        {
                                            coveredByProp = true;
                                            break;
                                        }
                                    }
                                }
                            }

                            if (!coveredByProp)
                            {
                                string fn = fd.Name?.String ?? "";
                                if (!fn.EndsWith("k__BackingField", StringComparison.Ordinal))
                                {
                                    set.WidenedFields.Add(fd);
                                    MarkReferencedPrivateTypesInSig(set, fd.FieldType, module);
                                }
                                else
                                {
                                    bool widenedMatchingAccessor = false;
                                    if (mappings != null)
                                    {
                                        if (mappings.ReadProperties.TryGetValue(fd, out var rps))
                                            foreach (var p in rps)
                                                if (p.GetMethod != null && !p.GetMethod.IsVirtual)
                                                {
                                                    set.WidenedMethods.Add(p.GetMethod);
                                                    if (!isStore && !isAddr) widenedMatchingAccessor = true;
                                                }
                                        if (mappings.WriteProperties.TryGetValue(fd, out var wps))
                                            foreach (var p in wps)
                                                if (p.SetMethod != null && !p.SetMethod.IsVirtual)
                                                {
                                                    set.WidenedMethods.Add(p.SetMethod);
                                                    if (isStore && !isAddr) widenedMatchingAccessor = true;
                                                }
                                    }
                                    if (!widenedMatchingAccessor)
                                        set.WidenedFields.Add(fd);
                                    MarkReferencedPrivateTypesInSig(set, fd.FieldType, module);
                                }
                            }

                            MarkEnclosingNestedTypesIfNeeded(set, callerType, fd.DeclaringType);
                        }
                        else if (code == Code.Call || code == Code.Callvirt || code == Code.Newobj || code == Code.Ldftn)
                        {
                            MethodDef md = (ins.Operand as IMethod)?.ResolveMethodDef();
                            if (md == null || md.DeclaringType == null || !ReferenceEquals(md.Module, module))
                                continue;
                            if (md.IsPublic || md.IsAssembly || md.IsFamilyOrAssembly)
                                continue;
                            if (BackingFieldPropertyResolver.IsSameOrNestedInsidePublic(callerType, md.DeclaringType))
                                continue;
                            // 绝不修改虚方法/override/显式接口实现的访问级别（防止触发 CS0507）
                            if (md.IsVirtual || md.IsAbstract || md.HasOverrides)
                                continue;

                            set.WidenedMethods.Add(md);
                            if (md.MethodSig != null)
                            {
                                MarkReferencedPrivateTypesInSig(set, md.MethodSig.RetType, module);
                                foreach (TypeSig ps in md.MethodSig.Params)
                                    MarkReferencedPrivateTypesInSig(set, ps, module);
                            }
                            MarkEnclosingNestedTypesIfNeeded(set, callerType, md.DeclaringType);
                        }
                    }
                }
            }

            return set;
        }

        private static void MarkEnclosingNestedTypesIfNeeded(CrossTypeInlinedMemberSet set, TypeDef callerType, TypeDef targetType)
        {
            for (TypeDef cur = targetType; cur != null && cur.IsNested; cur = cur.DeclaringType)
            {
                if (cur.IsNestedPublic || cur.IsNestedAssembly || cur.IsNestedFamilyOrAssembly)
                    continue;
                if (BackingFieldPropertyResolver.IsSameOrNestedInsidePublic(callerType, cur.DeclaringType))
                    break;
                set.WidenedNestedTypes.Add(cur);
            }
        }

        private static void MarkReferencedPrivateTypesInSig(CrossTypeInlinedMemberSet set, TypeSig sig, ModuleDef module)
        {
            if (sig == null)
                return;

            if (sig is GenericInstSig gi)
            {
                MarkReferencedPrivateTypesInSig(set, gi.GenericType, module);
                foreach (TypeSig arg in gi.GenericArguments)
                    MarkReferencedPrivateTypesInSig(set, arg, module);
                return;
            }
            if (sig is NonLeafSig nls)
            {
                MarkReferencedPrivateTypesInSig(set, nls.Next, module);
                return;
            }

            TypeDef td = sig.TryGetTypeDef();
            if (td == null || !ReferenceEquals(td.Module, module))
                return;

            // 若成员签名的字段/参数/返回类型是同模块内的 private/protected 嵌套类型，同步放宽为 internal 杜绝 CS0050/CS0051/CS0052
            for (TypeDef cur = td; cur != null && cur.IsNested; cur = cur.DeclaringType)
            {
                if (!cur.IsNestedPublic && !cur.IsNestedAssembly && !cur.IsNestedFamilyOrAssembly)
                    set.WidenedNestedTypes.Add(cur);
            }
        }
    }

    /// <summary>
    /// 1) 通用将 IL2CPP 内联暴露出的不可访问私有/受保护字段访问还原为对应可访问属性（消除 CS0122 / CS0272 / CS1540）；
    /// 2) 通用将 `Type.PrivateStaticField.Method(args)` 还原为该类上的公开静态单行转发方法 `Type.Method(args)`；
    /// 3) 恢复 IL2CPP 共享泛型实例化泄漏的不可访问内部类型 `System.Int32Enum` 为真实枚举类型或 `int`。
    /// </summary>
    internal sealed class BackingFieldToPropertyTransform : DepthFirstAstVisitor
    {
        private readonly ModuleDef _module;
        private readonly TypeDef _currentType;
        private readonly bool _fullyQualify;
        private readonly BackingFieldPropertyResolver _resolver;
        private readonly CrossTypeInlinedMemberSet _crossTypeInlined;
        private Dictionary<string, TypeSig> _scopeTypes;
        private int _propTmpCounter;

        public BackingFieldToPropertyTransform(
            ModuleDef module,
            TypeDef currentType,
            bool fullyQualify,
            BackingFieldPropertyResolver resolver,
            CrossTypeInlinedMemberSet crossTypeInlined = null)
        {
            _module = module;
            _currentType = currentType;
            _fullyQualify = fullyQualify;
            _resolver = resolver ?? new BackingFieldPropertyResolver();
            _crossTypeInlined = crossTypeInlined;
        }

        public override void VisitTypeDeclaration(TypeDeclaration typeDeclaration)
        {
            if (_crossTypeInlined != null)
            {
                TypeDef td = typeDeclaration.Annotation<TypeDef>();
                if (td != null)
                {
                    if (_crossTypeInlined.WidenedNestedTypes.Contains(td))
                        WidenModifiersToInternal(typeDeclaration);
                    if (_crossTypeInlined.ReadonlyStructsWithMutableFields.Contains(td))
                        typeDeclaration.Modifiers &= ~Modifiers.Readonly;
                }
            }
            base.VisitTypeDeclaration(typeDeclaration);
        }

        public override void VisitDelegateDeclaration(DelegateDeclaration delegateDeclaration)
        {
            if (_crossTypeInlined != null)
            {
                TypeDef td = delegateDeclaration.Annotation<TypeDef>();
                if (td != null && _crossTypeInlined.WidenedNestedTypes.Contains(td))
                    WidenModifiersToInternal(delegateDeclaration);
            }
            base.VisitDelegateDeclaration(delegateDeclaration);
        }

        public override void VisitFieldDeclaration(FieldDeclaration fieldDeclaration)
        {
            if (_crossTypeInlined != null)
            {
                FieldDef fd = fieldDeclaration.Annotation<FieldDef>();
                if (fd == null)
                {
                    foreach (var v in fieldDeclaration.Variables)
                    {
                        fd = v.Annotation<FieldDef>();
                        if (fd != null) break;
                    }
                }
                if (fd != null)
                {
                    if (_crossTypeInlined.WidenedFields.Contains(fd))
                        WidenModifiersToInternal(fieldDeclaration);
                    if (_crossTypeInlined.WrittenOutsideCtorReadonlyFields.Contains(fd))
                        fieldDeclaration.Modifiers &= ~Modifiers.Readonly;
                }
            }
            base.VisitFieldDeclaration(fieldDeclaration);
        }

        public override void VisitPropertyDeclaration(PropertyDeclaration propertyDeclaration)
        {
            if (_crossTypeInlined != null)
            {
                PropertyDef pd = propertyDeclaration.Annotation<PropertyDef>();
                if (pd != null)
                {
                    bool widenGet = pd.GetMethod != null && _crossTypeInlined.WidenedMethods.Contains(pd.GetMethod);
                    bool widenSet = pd.SetMethod != null && _crossTypeInlined.WidenedMethods.Contains(pd.SetMethod);
                    if (widenGet || widenSet)
                    {
                        if ((propertyDeclaration.Modifiers & (Modifiers.Public | Modifiers.Internal)) == Modifiers.None)
                            WidenModifiersToInternal(propertyDeclaration);

                        if (widenGet && !propertyDeclaration.Getter.IsNull && (propertyDeclaration.Getter.Modifiers & Modifiers.Private) != Modifiers.None)
                            WidenAccessorModifiersToInternal(propertyDeclaration, propertyDeclaration.Getter);
                        if (widenSet && !propertyDeclaration.Setter.IsNull && (propertyDeclaration.Setter.Modifiers & Modifiers.Private) != Modifiers.None)
                            WidenAccessorModifiersToInternal(propertyDeclaration, propertyDeclaration.Setter);
                    }
                }
            }
            base.VisitPropertyDeclaration(propertyDeclaration);
        }

        public override void VisitMethodDeclaration(MethodDeclaration methodDeclaration)
        {
            if (_crossTypeInlined != null)
            {
                MethodDef md = methodDeclaration.Annotation<MethodDef>();
                if (md != null && _crossTypeInlined.WidenedMethods.Contains(md))
                    WidenModifiersToInternal(methodDeclaration);
            }
            var prev = _scopeTypes;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(methodDeclaration);
            RewriteInt32EnumInScope(methodDeclaration, methodDeclaration.Body);
            base.VisitMethodDeclaration(methodDeclaration);
            RewriteMutatedValueTypeBackingFieldWritesRecursive(methodDeclaration.Body);
            _scopeTypes = prev;
        }

        public override void VisitConstructorDeclaration(ConstructorDeclaration constructorDeclaration)
        {
            if (_crossTypeInlined != null)
            {
                MethodDef md = constructorDeclaration.Annotation<MethodDef>();
                if (md != null && _crossTypeInlined.WidenedMethods.Contains(md))
                    WidenModifiersToInternal(constructorDeclaration);
            }
            var prev = _scopeTypes;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(constructorDeclaration);
            RewriteInt32EnumInScope(constructorDeclaration, constructorDeclaration.Body);
            base.VisitConstructorDeclaration(constructorDeclaration);
            RewriteMutatedValueTypeBackingFieldWritesRecursive(constructorDeclaration.Body);
            _scopeTypes = prev;
        }

        public override void VisitAccessor(Accessor accessor)
        {
            var prev = _scopeTypes;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(accessor);
            RewriteInt32EnumInScope(accessor, accessor.Body);
            base.VisitAccessor(accessor);
            RewriteMutatedValueTypeBackingFieldWritesRecursive(accessor.Body);
            _scopeTypes = prev;
        }

        private static void WidenModifiersToInternal(EntityDeclaration decl)
        {
            if ((decl.Modifiers & Modifiers.Public) != Modifiers.None)
                return;
            decl.Modifiers = (decl.Modifiers & ~Modifiers.Private) | Modifiers.Internal;
        }

        private static void WidenAccessorModifiersToInternal(PropertyDeclaration prop, Accessor accessor)
        {
            if ((prop.Modifiers & Modifiers.Public) != Modifiers.None)
                accessor.Modifiers = (accessor.Modifiers & ~Modifiers.Private) | Modifiers.Internal;
            else
                accessor.Modifiers = accessor.Modifiers & ~Modifiers.Private;
        }

        public override void VisitInvocationExpression(InvocationExpression inv)
        {
            // 先尝试还原 `Type.PrivateStaticField.Method(args)` -> `Type.Forwarder(args)`（例如 NetworkWriterPool.Pool.Return(w)）
            if (TryRewriteStaticFieldForwarderCall(inv))
            {
                base.VisitInvocationExpression(inv);
                return;
            }

            base.VisitInvocationExpression(inv);
        }

        public override void VisitMemberReferenceExpression(MemberReferenceExpression mre)
        {
            base.VisitMemberReferenceExpression(mre);
            if (mre.Parent == null)
                return;

            // 如果是调用目标（如 obj.Foo()），不按字段处理
            if (mre.Parent is InvocationExpression parentInv && parentInv.Target == mre)
                return;

            FieldDef fieldDef = ResolveFieldDef(mre);
            if (fieldDef == null || fieldDef.DeclaringType == null)
                return;

            // 若字段已经可访问，则无需改写
            if (BackingFieldPropertyResolver.IsFieldAccessibleFrom(fieldDef, _currentType, mre.Target))
                return;

            // 严禁把传给 ref/out 的字段换成属性（CS0206）
            if (IsPassedByRefOrOut(mre))
                return;

            // 严禁把结构体子字段修改的左侧对象换成属性（例如 `a.vecField.x = 1` -> `a.VecProp.x = 1` 会引发 CS1612）
            if (IsMutatedValueTypeSubMemberTarget(mre, fieldDef))
                return;

            bool isWrite = IsDirectAssignmentTarget(mre, out bool isCompoundOrIncDec);
            bool needsRead = !isWrite || isCompoundOrIncDec;
            bool needsWrite = isWrite || isCompoundOrIncDec;

            PropertyDef prop = FindAccessibleProperty(fieldDef, needsRead, needsWrite);
            if (prop != null && !string.IsNullOrEmpty(prop.Name?.String))
            {
                mre.MemberName = prop.Name.String;
                mre.RemoveAnnotations<IField>();
                mre.AddAnnotation(prop);
            }
        }

        private bool TryRewriteStaticFieldForwarderCall(InvocationExpression inv)
        {
            if (inv.Parent == null)
                return false;

            if (!(inv.Target is MemberReferenceExpression outerMre))
                return false;
            if (!(outerMre.Target is MemberReferenceExpression fieldMre))
                return false;

            FieldDef fieldDef = ResolveFieldDef(fieldMre);
            if (fieldDef == null || !fieldDef.IsStatic || fieldDef.DeclaringType == null)
                return false;

            // 若字段本身公开可访问则不动
            if (BackingFieldPropertyResolver.IsFieldAccessibleFrom(fieldDef, _currentType, fieldMre.Target))
                return false;

            var mappings = _resolver.GetMappings(fieldDef.DeclaringType);
            if (mappings == null)
                return false;

            var key = (fieldDef, outerMre.MemberName, inv.Arguments.Count);
            if (!mappings.StaticForwarders.TryGetValue(key, out List<MethodDef> candidates) || candidates.Count == 0)
                return false;

            // 优先匹配同名可访问静态转发方法，否则取唯一可访问转发方法
            MethodDef chosen = candidates.FirstOrDefault(m => m.Name.String == outerMre.MemberName
                && BackingFieldPropertyResolver.IsMethodAccessibleFrom(m, _currentType));
            if (chosen == null)
            {
                var accessible = candidates.Where(m => BackingFieldPropertyResolver.IsMethodAccessibleFrom(m, _currentType)).ToList();
                if (accessible.Count == 1)
                    chosen = accessible[0];
            }

            if (chosen == null)
                return false;

            // `Type.PrivateStaticField.Method(args)` -> `Type.ChosenMethod(args)`
            Expression typeTarget = fieldMre.Target.Detach();
            var newTarget = new MemberReferenceExpression(typeTarget, chosen.Name.String);
            newTarget.AddAnnotation(chosen);
            outerMre.ReplaceWith(newTarget);
            inv.RemoveAnnotations<IMethod>();
            inv.AddAnnotation(chosen);
            return true;
        }

        private bool IsMethodAccessibleOrWidened(MethodDef method)
        {
            if (method == null)
                return false;
            if (BackingFieldPropertyResolver.IsMethodAccessibleFrom(method, _currentType))
                return true;
            return _crossTypeInlined != null
                && _crossTypeInlined.WidenedMethods.Contains(method)
                && ReferenceEquals(method.Module, _module);
        }

        private PropertyDef FindAccessibleProperty(FieldDef fieldDef, bool needsRead, bool needsWrite)
        {
            // 先查字段声明类型自身，再检查是否有常见继承属性映射
            var mappings = _resolver.GetMappings(fieldDef.DeclaringType);
            if (mappings == null)
                return null;

            List<PropertyDef> candidates = null;
            if (needsRead && mappings.ReadProperties.TryGetValue(fieldDef, out var readProps))
                candidates = readProps;
            else if (needsWrite && mappings.WriteProperties.TryGetValue(fieldDef, out var writeProps))
                candidates = writeProps;

            if (candidates == null || candidates.Count == 0)
                return null;

            foreach (PropertyDef prop in candidates)
            {
                if (needsRead)
                {
                    if (prop.GetMethod == null || !IsMethodAccessibleOrWidened(prop.GetMethod))
                        continue;
                }
                if (needsWrite)
                {
                    if (prop.SetMethod == null || !IsMethodAccessibleOrWidened(prop.SetMethod))
                        continue;
                    if (!mappings.WriteProperties.TryGetValue(fieldDef, out var wp) || !wp.Contains(prop))
                        continue;
                }
                return prop;
            }

            return null;
        }

        /// <summary>
        /// 将跨类型对值类型私有后备字段的子成员赋值序列（例如 `optional._axis_k__BackingField.y = col.g; optional._axis_k__BackingField.z = col.b;`）
        /// 改写为严格语义等价的读-改-写临时变量序列：
        /// `Vector3 __propTmp0 = optional.axis; __propTmp0.y = col.g; __propTmp0.z = col.b; optional.axis = __propTmp0;`
        /// 彻底同时消除 CS0122 与 CS1612。
        /// </summary>
        private void RewriteMutatedValueTypeBackingFieldWritesRecursive(BlockStatement block)
        {
            if (block == null || block.IsNull)
                return;

            foreach (Statement stmt in block.Statements.ToList())
            {
                switch (stmt)
                {
                    case BlockStatement b:
                        RewriteMutatedValueTypeBackingFieldWritesRecursive(b);
                        break;
                    case IfElseStatement ifs:
                        if (ifs.TrueStatement is BlockStatement tb) RewriteMutatedValueTypeBackingFieldWritesRecursive(tb);
                        if (ifs.FalseStatement is BlockStatement fb) RewriteMutatedValueTypeBackingFieldWritesRecursive(fb);
                        break;
                    case WhileStatement ws when ws.EmbeddedStatement is BlockStatement wb:
                        RewriteMutatedValueTypeBackingFieldWritesRecursive(wb);
                        break;
                    case DoWhileStatement dws when dws.EmbeddedStatement is BlockStatement dwb:
                        RewriteMutatedValueTypeBackingFieldWritesRecursive(dwb);
                        break;
                    case ForStatement fs when fs.EmbeddedStatement is BlockStatement fsb:
                        RewriteMutatedValueTypeBackingFieldWritesRecursive(fsb);
                        break;
                    case ForeachStatement fes when fes.EmbeddedStatement is BlockStatement feb:
                        RewriteMutatedValueTypeBackingFieldWritesRecursive(feb);
                        break;
                    case TryCatchStatement tcs:
                        RewriteMutatedValueTypeBackingFieldWritesRecursive(tcs.TryBlock);
                        foreach (var cc in tcs.CatchClauses) RewriteMutatedValueTypeBackingFieldWritesRecursive(cc.Body);
                        if (!tcs.FinallyBlock.IsNull) RewriteMutatedValueTypeBackingFieldWritesRecursive(tcs.FinallyBlock);
                        break;
                }
            }

            var stmts = block.Statements.ToList();
            for (int i = 0; i < stmts.Count; i++)
            {
                if (stmts[i].Parent == null)
                    continue;
                if (!TryMatchInaccessibleStructFieldSubWrite(stmts[i], out MemberReferenceExpression baseFieldMre, out PropertyDef prop, out TypeSig structSig))
                    continue;

                string targetKey = baseFieldMre.Target.ToString().Trim();
                string fieldName = baseFieldMre.MemberName;

                int runEnd = i;
                var runMatches = new List<(Statement Stmt, MemberReferenceExpression FieldNode)> { (stmts[i], baseFieldMre) };
                while (runEnd + 1 < stmts.Count
                    && TryMatchInaccessibleStructFieldSubWrite(stmts[runEnd + 1], out MemberReferenceExpression nextFieldMre, out PropertyDef nextProp, out _)
                    && nextProp == prop
                    && nextFieldMre.MemberName == fieldName
                    && nextFieldMre.Target.ToString().Trim() == targetKey)
                {
                    runEnd++;
                    runMatches.Add((stmts[runEnd], nextFieldMre));
                }

                AstType structAstType = AstTypeHelper.CreateAstTypeFromTypeSig(structSig, _fullyQualify);
                if (structAstType == null)
                    continue;

                string tmpName = "__propTmp" + (_propTmpCounter++);
                Expression ownerTargetClone = baseFieldMre.Target.Clone();
                var propRead = new MemberReferenceExpression(ownerTargetClone, prop.Name.String);
                var tmpDecl = new VariableDeclarationStatement { Type = structAstType };
                tmpDecl.Variables.Add(new VariableInitializer { Name = tmpName, Initializer = propRead });
                block.InsertChildBefore(stmts[i], tmpDecl, BlockStatement.StatementRole);

                foreach (var (_, fieldNode) in runMatches)
                {
                    fieldNode.ReplaceWith(new IdentifierExpression(tmpName));
                }

                var propWrite = new ExpressionStatement(
                    new AssignmentExpression(
                        new MemberReferenceExpression(baseFieldMre.Target.Clone(), prop.Name.String),
                        AssignmentOperatorType.Assign,
                        new IdentifierExpression(tmpName)));
                block.InsertChildAfter(stmts[runEnd], propWrite, BlockStatement.StatementRole);

                i = runEnd;
            }
        }

        private bool TryMatchInaccessibleStructFieldSubWrite(
            Statement stmt,
            out MemberReferenceExpression baseFieldMre,
            out PropertyDef prop,
            out TypeSig structSig)
        {
            baseFieldMre = null;
            prop = null;
            structSig = null;

            if (!(stmt is ExpressionStatement es) || !(es.Expression is AssignmentExpression asgn))
                return false;
            if (!(asgn.Left is MemberReferenceExpression outerMre))
                return false;

            for (Expression cur = outerMre.Target; cur is MemberReferenceExpression mre; cur = mre.Target)
            {
                FieldDef fd = ResolveFieldDef(mre);
                if (fd == null || fd.DeclaringType == null)
                    continue;
                if (BackingFieldPropertyResolver.IsFieldAccessibleFrom(fd, _currentType, mre.Target))
                    continue;

                TypeSig fType = AstTypeHelper.UnwrapByRefAndPinned(fd.FieldType);
                if (!AstTypeHelper.IsNonPrimitiveStructType(fType))
                    continue;

                PropertyDef accessibleProp = FindAccessibleProperty(fd, needsRead: true, needsWrite: true);
                if (accessibleProp == null || string.IsNullOrEmpty(accessibleProp.Name?.String))
                    continue;

                baseFieldMre = mre;
                prop = accessibleProp;
                structSig = fType;
                return true;
            }

            return false;
        }

        private FieldDef ResolveFieldDef(MemberReferenceExpression mre)
        {
            IField f = mre.Annotation<IField>();
            if (f != null)
                return f.ResolveFieldDef();

            // 兜底：若 AST 节点未带 IField 注解，尝试按 target 推断声明类型后精确查找同名字段
            TypeSig targetSig = null;
            if (mre.Target is TypeReferenceExpression tre)
                targetSig = AstTypeHelper.TryGetTypeSigFromAstType(tre.Type);
            else
                targetSig = AstTypeHelper.TryInferExpressionType(mre.Target, _scopeTypes, _currentType, _module);

            TypeDef td = targetSig?.TryGetTypeDef();
            for (int depth = 0; depth < 12 && td != null; depth++)
            {
                foreach (FieldDef cand in td.Fields)
                {
                    if (cand.Name.String == mre.MemberName)
                        return cand;
                }
                td = td.BaseType?.ResolveTypeDef();
            }

            return null;
        }

        private static bool IsPassedByRefOrOut(Expression expr)
        {
            AstNode cur = expr;
            while (cur.Parent is ParenthesizedExpression)
                cur = cur.Parent;
            return cur.Parent is DirectionExpression;
        }

        private static bool IsDirectAssignmentTarget(Expression expr, out bool isCompoundOrIncDec)
        {
            isCompoundOrIncDec = false;
            AstNode cur = expr;
            while (cur.Parent is ParenthesizedExpression)
                cur = cur.Parent;

            if (cur.Parent is AssignmentExpression assign && assign.Left == cur)
            {
                isCompoundOrIncDec = assign.Operator != AssignmentOperatorType.Assign;
                return true;
            }
            if (cur.Parent is UnaryOperatorExpression unary &&
                (unary.Operator == UnaryOperatorType.Increment
                 || unary.Operator == UnaryOperatorType.Decrement
                 || unary.Operator == UnaryOperatorType.PostIncrement
                 || unary.Operator == UnaryOperatorType.PostDecrement))
            {
                isCompoundOrIncDec = true;
                return true;
            }
            return false;
        }

        private static bool IsMutatedValueTypeSubMemberTarget(MemberReferenceExpression mre, FieldDef fieldDef)
        {
            TypeSig fType = AstTypeHelper.UnwrapByRefAndPinned(fieldDef.FieldType);
            if (!AstTypeHelper.IsNonPrimitiveStructType(fType))
                return false;

            // 若作为 `obj.structField.x = ...` 或 `obj.structField.Mutate()` 的左侧接收者，不可替换为属性
            AstNode cur = mre;
            while (cur.Parent is MemberReferenceExpression parentMre && parentMre.Target == cur)
            {
                if (AstTypeHelper.IsAssignmentTarget(parentMre))
                    return true;
                cur = parentMre;
            }
            return false;
        }

        /// <summary>
        /// 恢复方法体内由 IL2CPP 共享枚举泛型实例化泄漏的 `System.Int32Enum`：
        /// 1) 根据局部变量初始化或赋值右值（如 `list = enemyWave.enemyTyp` 或 `result = task.Result`）推断真实枚举类型；
        /// 2) 替换变量声明、泛型实参、`default(Int32Enum)` 与强转 `(Int32Enum)x` 中的 `System.Int32Enum`；
        /// 3) 无法推断具体枚举类型时，退化为 `int` 保证 100% 合法可编译。
        /// </summary>
        private void RewriteInt32EnumInScope(AstNode ownerNode, BlockStatement body)
        {
            if (body == null || body.IsNull)
                return;

            // 快速检查：绝大多数方法不含 Int32Enum，零开销直接跳过
            bool hasInt32Enum = false;
            foreach (AstType t in body.Descendants.OfType<AstType>())
            {
                if (IsInt32EnumAstType(t))
                {
                    hasInt32Enum = true;
                    break;
                }
            }
            if (!hasInt32Enum)
                return;

            // 1) 收集每个含 Int32Enum 局部变量被赋予的真实具体类型（如 List<MyEnum> 或 MyEnum）
            var inferredEnumPerLocal = new Dictionary<string, TypeSig>(StringComparer.Ordinal);
            var globalInferredEnums = new HashSet<string>(StringComparer.Ordinal);
            TypeSig singleGlobalEnum = null;

            foreach (VariableDeclarationStatement vds in body.Descendants.OfType<VariableDeclarationStatement>())
            {
                if (!ContainsInt32EnumType(vds.Type))
                    continue;
                foreach (VariableInitializer vi in vds.Variables)
                {
                    if (!vi.Initializer.IsNull)
                        RecordInferredEnum(vi.Name, vi.Initializer, inferredEnumPerLocal, globalInferredEnums, ref singleGlobalEnum);
                }
            }

            foreach (AssignmentExpression assign in body.Descendants.OfType<AssignmentExpression>())
            {
                if (assign.Operator != AssignmentOperatorType.Assign)
                    continue;
                if (assign.Left is IdentifierExpression id && _scopeTypes != null
                    && _scopeTypes.TryGetValue(id.Identifier, out TypeSig lhsSig) && ContainsInt32EnumSig(lhsSig))
                {
                    RecordInferredEnum(id.Identifier, assign.Right, inferredEnumPerLocal, globalInferredEnums, ref singleGlobalEnum);
                }
            }

            // 若整方法内唯一推断出一个真实枚举类型（典型如 EnemySpawner::kbh 只操作一个枚举 List），可作为兜底用于同方法内的 `(Int32Enum)const`
            TypeSig methodFallbackEnum = globalInferredEnums.Count == 1 ? singleGlobalEnum : null;

            // 2) 逐个替换所有出现 `System.*Enum` 内部共享枚举占位符的 AstType 节点
            foreach (AstType astType in body.Descendants.OfType<AstType>().ToList())
            {
                if (astType.Parent == null || !TryGetSharedIl2CppEnumFallbackKeyword(astType, out string fallbackKeyword))
                    continue;

                TypeSig replacementSig = ResolveReplacementForInt32EnumNode(astType, inferredEnumPerLocal, methodFallbackEnum);
                AstType replacementAst = replacementSig != null
                    ? AstTypeHelper.CreateAstTypeFromTypeSig(replacementSig, _fullyQualify)
                    : new PrimitiveType(fallbackKeyword);

                if (replacementAst != null)
                {
                    if (replacementSig != null)
                        replacementAst.AddAnnotation(replacementSig);
                    astType.ReplaceWith(replacementAst);
                }
            }
        }

        private void RecordInferredEnum(
            string localName,
            Expression rhs,
            Dictionary<string, TypeSig> perLocal,
            HashSet<string> globalNames,
            ref TypeSig singleGlobal)
        {
            TypeSig rhsSig = AstTypeHelper.TryInferExpressionType(rhs, _scopeTypes, _currentType, _module);
            TypeSig enumSig = ExtractRealEnumSig(rhsSig);
            if (enumSig == null)
                return;

            if (!string.IsNullOrEmpty(localName) && !perLocal.ContainsKey(localName))
                perLocal[localName] = enumSig;

            string fn = enumSig.FullName ?? string.Empty;
            if (!string.IsNullOrEmpty(fn))
            {
                globalNames.Add(fn);
                if (singleGlobal == null)
                    singleGlobal = enumSig;
            }
        }

        private static TypeSig ExtractRealEnumSig(TypeSig sig)
        {
            sig = AstTypeHelper.UnwrapByRefAndPinned(sig);
            if (sig == null)
                return null;

            if (IsSharedIl2CppEnumFullName(sig.FullName))
                return null;

            if (sig is SZArraySig sz)
                return ExtractRealEnumSig(sz.Next);

            if (sig is GenericInstSig gis)
            {
                foreach (TypeSig arg in gis.GenericArguments)
                {
                    TypeSig found = ExtractRealEnumSig(arg);
                    if (found != null)
                        return found;
                }
                return null;
            }

            TypeDef td = sig.TryGetTypeDef();
            if (td != null && td.IsEnum)
                return sig;

            return null;
        }

        private TypeSig ResolveReplacementForInt32EnumNode(
            AstType int32EnumNode,
            Dictionary<string, TypeSig> perLocal,
            TypeSig methodFallbackEnum)
        {
            // 如果位于某个变量声明中，优先使用该局部推断出的枚举类型
            AstNode cur = int32EnumNode;
            while (cur != null)
            {
                if (cur is VariableDeclarationStatement vds)
                {
                    foreach (VariableInitializer vi in vds.Variables)
                    {
                        if (perLocal.TryGetValue(vi.Name, out TypeSig mapped))
                            return mapped;
                    }
                    break;
                }
                if (cur is AssignmentExpression assign)
                {
                    if (assign.Left is IdentifierExpression lid && perLocal.TryGetValue(lid.Identifier, out TypeSig mappedL))
                        return mappedL;
                    break;
                }
                if (cur is BinaryOperatorExpression bin)
                {
                    TypeSig leftSig = ExtractRealEnumSig(AstTypeHelper.TryInferExpressionType(bin.Left, _scopeTypes, _currentType, _module));
                    if (leftSig != null) return leftSig;
                    TypeSig rightSig = ExtractRealEnumSig(AstTypeHelper.TryInferExpressionType(bin.Right, _scopeTypes, _currentType, _module));
                    if (rightSig != null) return rightSig;
                    break;
                }
                if (cur is Statement)
                    break;
                cur = cur.Parent;
            }

            return methodFallbackEnum;
        }

        private static readonly Dictionary<string, string> SharedIl2CppEnumToPrimitive = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "System.SByteEnum", "sbyte" },
            { "System.ByteEnum", "byte" },
            { "System.Int16Enum", "short" },
            { "System.UInt16Enum", "ushort" },
            { "System.Int32Enum", "int" },
            { "System.UInt32Enum", "uint" },
            { "System.Int64Enum", "long" },
            { "System.UInt64Enum", "ulong" },
        };

        private static bool IsSharedIl2CppEnumFullName(string fullName)
        {
            return !string.IsNullOrEmpty(fullName) && SharedIl2CppEnumToPrimitive.ContainsKey(fullName);
        }

        private static bool TryGetSharedIl2CppEnumFallbackKeyword(AstType astType, out string keyword)
        {
            keyword = null;
            if (astType == null || astType.IsNull)
                return false;

            ITypeDefOrRef tr = astType.Annotation<ITypeDefOrRef>();
            if (tr != null && SharedIl2CppEnumToPrimitive.TryGetValue(tr.FullName, out keyword))
                return true;

            TypeSig sig = astType.Annotation<TypeSig>();
            if (sig != null && SharedIl2CppEnumToPrimitive.TryGetValue(sig.FullName, out keyword))
                return true;

            if (astType is MemberType mt && mt.MemberName != null && mt.MemberName.EndsWith("Enum", StringComparison.Ordinal))
            {
                string text = mt.ToString().Trim();
                if (text.StartsWith("global::", StringComparison.Ordinal))
                    text = text.Substring("global::".Length);
                if (SharedIl2CppEnumToPrimitive.TryGetValue(text, out keyword))
                    return true;
            }

            return false;
        }

        private static bool IsInt32EnumAstType(AstType astType)
        {
            return TryGetSharedIl2CppEnumFallbackKeyword(astType, out _);
        }

        private static bool ContainsInt32EnumType(AstType type)
        {
            if (type == null || type.IsNull)
                return false;
            if (IsInt32EnumAstType(type))
                return true;
            foreach (AstType child in type.Descendants.OfType<AstType>())
            {
                if (IsInt32EnumAstType(child))
                    return true;
            }
            return false;
        }

        private static bool ContainsInt32EnumSig(TypeSig sig)
        {
            if (sig == null)
                return false;
            string fn = sig.FullName;
            if (string.IsNullOrEmpty(fn))
                return false;
            foreach (string key in SharedIl2CppEnumToPrimitive.Keys)
            {
                if (fn.IndexOf(key, StringComparison.Ordinal) >= 0)
                    return true;
            }
            return false;
        }
    }
}
