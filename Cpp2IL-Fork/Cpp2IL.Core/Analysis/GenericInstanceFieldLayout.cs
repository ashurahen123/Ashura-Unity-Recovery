using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

//Resolves field offsets on generic types, which are all 0 in the metadata.
public static class GenericInstanceFieldLayout
{
    public static FieldAnalysisContext? FindFieldAtOffset(TypeAnalysisContext definition, long targetOffset)
        => FindFieldAtOffset(definition, targetOffset, null);

    /// <summary>
    /// <paramref name="genericArguments"/> sunt argumentele instantei careia i se calculeaza asezarea.
    /// Cand sunt date, un camp de tipul unui parametru generic este masurat dupa argumentul ADEVARAT, nu
    /// presupus de marimea unui pointer. Cand lipsesc - tipul e deschis - se pastreaza presupunerea veche.
    /// </summary>
    public static FieldAnalysisContext? FindFieldAtOffset(TypeAnalysisContext definition, long targetOffset, IReadOnlyList<TypeAnalysisContext>? genericArguments)
    {
        var path = FindFieldPathAtOffset(definition, targetOffset, genericArguments, allowNestedDescent: false);
        return path is { Path.Length: 0 } ? path.Value.Outer : null;
    }

    /// <summary>
    /// 按给定偏移量在泛型类/结构体（含开放泛型与闭合泛型实例）及其继承链中解析字段或嵌套值类型字段路径。
    /// 若某个嵌套字段本身是闭合泛型实例，自动使用 <see cref="ConcreteGenericFieldAnalysisContext"/> 替换其泛型字段类型。
    /// </summary>
    public static (FieldAnalysisContext Outer, FieldAnalysisContext[] Path)? FindFieldPathAtOffset(
        TypeAnalysisContext definition,
        long targetOffset,
        IReadOnlyList<TypeAnalysisContext>? genericArguments = null,
        bool allowNestedDescent = true,
        int depth = 0)
    {
        if (depth > 6 || targetOffset < 0)
            return null;

        if (definition is GenericInstanceTypeAnalysisContext topGit)
        {
            genericArguments ??= topGit.GenericArguments;
            definition = topGit.GenericType;
        }

        var pointerSize = definition.AppContext.Binary.PointerSizeBytes;
        var allowOpenAsPointer = genericArguments == null
            || genericArguments.Any(a => a is GenericParameterTypeAnalysisContext);

        // Collect the inheritance chain from root-most class down to definition so generic subclasses
        // with base-type fields also resolve accurately.
        var hierarchy = new List<(TypeAnalysisContext Type, IReadOnlyList<TypeAnalysisContext>? Args, GenericInstanceTypeAnalysisContext? ConcreteOwner)>();
        var currentType = definition;
        var currentArgs = genericArguments;

        while (currentType != null && currentType.FullName is not ("System.Object" or "System.ValueType"))
        {
            if (currentType is GenericInstanceTypeAnalysisContext git)
            {
                var mappedArgs = SubstituteArgs(git.GenericArguments, currentArgs);
                var concrete = new GenericInstanceTypeAnalysisContext(git.GenericType, mappedArgs);
                hierarchy.Add((git.GenericType, mappedArgs, concrete));
                currentType = git.GenericType.BaseType;
                currentArgs = mappedArgs;
            }
            else
            {
                GenericInstanceTypeAnalysisContext? concrete = null;
                if (currentArgs != null && currentType.GenericParameters.Count == currentArgs.Count && currentArgs.Count > 0)
                    concrete = new GenericInstanceTypeAnalysisContext(currentType, currentArgs);
                hierarchy.Add((currentType, currentArgs, concrete));
                currentType = currentType.BaseType;
            }

            if (hierarchy.Count > 16)
                return null;
        }

        hierarchy.Reverse();

        var offset = definition.IsValueType ? 0L : 2L * pointerSize;

        foreach (var (ownerType, ownerArgs, concreteOwner) in hierarchy)
        {
            var isNonGenericConcrete = ownerType.GenericParameters.Count == 0;
            foreach (var field in ownerType.Fields)
            {
                if (field.IsStatic || (field.Attributes & FieldAttributes.Literal) != 0)
                    continue;

                if (TypeSizes.GetFieldSizeAndAlignment(field.FieldType, ownerArgs, pointerSize, allowOpenGenericAsPointer: allowOpenAsPointer) is not var (size, alignment))
                    return null;

                offset = (offset + alignment - 1) & ~(alignment - 1);

                // For non-generic base classes (e.g. UnityEngine.Object/MonoBehaviour), respect authoritative metadata offsets when present.
                if (isNonGenericConcrete && !definition.IsValueType && field.BackingData?.FieldOffset is { } metaOff && metaOff > offset)
                    offset = metaOff;

                if (offset == targetOffset)
                {
                    var resolvedOuter = concreteOwner != null
                        ? new ConcreteGenericFieldAnalysisContext(field, concreteOwner)
                        : field;
                    return (resolvedOuter, []);
                }

                if (allowNestedDescent && offset < targetOffset && targetOffset < offset + size)
                {
                    var substitutedFieldType = SubstituteType(field.FieldType, ownerArgs);
                    if (substitutedFieldType is { IsValueType: true, IsEnumType: false })
                    {
                        var relOffset = targetOffset - offset;
                        var inner = FindFieldPathAtOffset(substitutedFieldType, relOffset, null, allowNestedDescent: true, depth + 1);
                        if (inner != null)
                        {
                            var resolvedOuter = concreteOwner != null
                                ? new ConcreteGenericFieldAnalysisContext(field, concreteOwner)
                                : field;
                            var fullPath = new FieldAnalysisContext[1 + inner.Value.Path.Length];
                            fullPath[0] = inner.Value.Outer;
                            if (inner.Value.Path.Length > 0)
                                System.Array.Copy(inner.Value.Path, 0, fullPath, 1, inner.Value.Path.Length);
                            return (resolvedOuter, fullPath);
                        }
                    }
                    return null;
                }

                offset += size;
            }
        }

        return null;
    }

    private static List<TypeAnalysisContext> SubstituteArgs(
        IReadOnlyList<TypeAnalysisContext> args,
        IReadOnlyList<TypeAnalysisContext>? ownerArgs)
    {
        var mapped = new List<TypeAnalysisContext>(args.Count);
        foreach (var arg in args)
            mapped.Add(SubstituteType(arg, ownerArgs));
        return mapped;
    }

    private static TypeAnalysisContext SubstituteType(
        TypeAnalysisContext type,
        IReadOnlyList<TypeAnalysisContext>? ownerArgs)
    {
        if (ownerArgs == null || ownerArgs.Count == 0)
            return type;

        if (type is GenericParameterTypeAnalysisContext { Index: var idx } && idx >= 0 && idx < ownerArgs.Count)
            return ownerArgs[idx];

        if (type is GenericInstanceTypeAnalysisContext git)
            return new GenericInstanceTypeAnalysisContext(git.GenericType, SubstituteArgs(git.GenericArguments, ownerArgs));

        if (type is SzArrayTypeAnalysisContext arr)
            return SubstituteType(arr.ElementType, ownerArgs).MakeSzArrayType();

        return type;
    }
}
