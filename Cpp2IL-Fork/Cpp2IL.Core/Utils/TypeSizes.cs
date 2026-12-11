using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Utils;

public static class TypeSizes
{
    // Unboxed size of a value type, so the metadata's boxed size - the two pointer fields in the header. 0 if we
    // don't know (no definition, e.g. an open generic).
    public static long UnboxedSize(TypeAnalysisContext type, int pointerSize)
        => UnboxedSize(type, pointerSize, 0);

    private static long UnboxedSize(TypeAnalysisContext type, int pointerSize, int depth)
    {
        if (depth > 8)
            return 0;

        var header = 2L * pointerSize;

        if (type.Definition?.RawSizes is { instance_size: var boxed } && boxed > header)
            return boxed - header;

        // If RawSizes is unavailable or 0 (e.g. generic struct instance like KeyValuePair<K, V>, Nullable<T>,
        // ValueTuple<...>, or Unity types whose size wasn't recorded in TypeDefinitionSizes), compute from fields.
        if (GetStructSizeAndAlignment(type, pointerSize, depth) is var (size, _) && size > 0)
            return size;

        return 0;
    }

    public static (long Size, long Alignment)? GetStructSizeAndAlignment(TypeAnalysisContext type, int pointerSize, int depth = 0, bool allowOpenGenericAsPointer = false)
    {
        if (depth > 8 || !type.IsValueType)
            return null;

        if (type.IsEnumType)
        {
            var underlying = type.Fields.FirstOrDefault(f => !f.IsStatic);
            return underlying != null ? GetFieldSizeAndAlignment(underlying.FieldType, null, pointerSize, depth + 1, allowOpenGenericAsPointer) : (4, 4);
        }

        return type.FullName switch
        {
            "System.Boolean" or "System.Byte" or "System.SByte" => (1, 1),
            "System.Int16" or "System.UInt16" or "System.Char" => (2, 2),
            "System.Int32" or "System.UInt32" or "System.Single" => (4, 4),
            "System.Int64" or "System.UInt64" or "System.Double" => (8, 8),
            "System.IntPtr" or "System.UIntPtr" => (pointerSize, pointerSize),
            "System.Decimal" or "System.Guid" => (16, 8),
            _ => ComputeCustomStructLayout(type, pointerSize, depth, allowOpenGenericAsPointer)
        };
    }

    private static (long Size, long Alignment)? ComputeCustomStructLayout(TypeAnalysisContext type, int pointerSize, int depth, bool allowOpenGenericAsPointer)
    {
        IReadOnlyList<TypeAnalysisContext>? genericArgs = null;
        var definition = type;

        if (type is GenericInstanceTypeAnalysisContext genericInstance)
        {
            definition = genericInstance.GenericType;
            genericArgs = genericInstance.GenericArguments;
        }
        else if (type.GenericParameters.Count > 0 && !allowOpenGenericAsPointer)
        {
            return null; // open generic struct with unknown type args
        }

        long maxAlign = 1;
        long currentOffset = 0;
        var isExplicit = (definition.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout;
        var hasInstanceFields = false;

        foreach (var field in definition.Fields)
        {
            if (field.IsStatic || (field.Attributes & FieldAttributes.Literal) != 0)
                continue;

            hasInstanceFields = true;
            if (GetFieldSizeAndAlignment(field.FieldType, genericArgs, pointerSize, depth + 1, allowOpenGenericAsPointer) is not var (fSize, fAlign))
                return null;

            if (fAlign > maxAlign)
                maxAlign = fAlign;

            if (isExplicit && field.BackingData != null)
            {
                var fOff = field.Offset;
                currentOffset = Math.Max(currentOffset, fOff + fSize);
            }
            else
            {
                currentOffset = (currentOffset + fAlign - 1) & ~(fAlign - 1);
                currentOffset += fSize;
            }
        }

        if (!hasInstanceFields)
        {
            var header = 2L * pointerSize;
            if (definition.Definition?.RawSizes is { instance_size: var boxed } && boxed > header)
                return (boxed - header, Math.Min(boxed - header, pointerSize));
            return (1, 1); // empty C# struct is 1 byte
        }

        var totalSize = (currentOffset + maxAlign - 1) & ~(maxAlign - 1);

        // If non-generic metadata has an explicit RawSizes, prefer its size while keeping computed alignment
        if (genericArgs == null && definition.GenericParameters.Count == 0
            && definition.Definition?.RawSizes is { instance_size: var rawBoxed } && rawBoxed > 2L * pointerSize)
            totalSize = rawBoxed - 2L * pointerSize;

        return (totalSize, maxAlign);
    }

    public static (long Size, long Alignment)? GetFieldSizeAndAlignment(
        TypeAnalysisContext fieldType,
        IReadOnlyList<TypeAnalysisContext>? genericArguments,
        int pointerSize,
        int depth = 0,
        bool allowOpenGenericAsPointer = false)
    {
        if (depth > 8)
            return null;

        if (genericArguments != null
            && fieldType is GenericParameterTypeAnalysisContext { Index: var index }
            && index >= 0 && index < genericArguments.Count)
        {
            fieldType = genericArguments[index];
        }

        if (fieldType is GenericParameterTypeAnalysisContext or PointerTypeAnalysisContext or ByRefTypeAnalysisContext || !fieldType.IsValueType)
            return (pointerSize, pointerSize);

        if (fieldType is GenericInstanceTypeAnalysisContext genericFieldType && genericArguments != null && genericArguments.Count > 0)
        {
            var substitutedArgs = new List<TypeAnalysisContext>(genericFieldType.GenericArguments.Count);
            foreach (var arg in genericFieldType.GenericArguments)
            {
                if (arg is GenericParameterTypeAnalysisContext { Index: var idx } && idx >= 0 && idx < genericArguments.Count)
                    substitutedArgs.Add(genericArguments[idx]);
                else
                    substitutedArgs.Add(arg);
            }
            fieldType = new GenericInstanceTypeAnalysisContext(genericFieldType.GenericType, substitutedArgs);
        }

        return GetStructSizeAndAlignment(fieldType, pointerSize, depth + 1, allowOpenGenericAsPointer);
    }
}
