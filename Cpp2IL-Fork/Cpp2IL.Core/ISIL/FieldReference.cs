using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.ISIL;

/// <summary>
/// A field access on <see cref="Local"/>. <see cref="InnerPath"/> is non-empty when the offset landed
/// inside a value-type field, i.e. the source was a nested access such as <c>a.b.c</c>: <see cref="Field"/>
/// is then the outermost field and the path holds the remaining ones, in order.
/// </summary>
public class FieldReference(FieldAnalysisContext field, LocalVariable local, int offset, FieldAnalysisContext[]? innerPath = null) : IOperand
{
    public FieldAnalysisContext Field = field;
    public LocalVariable Local = local;
    public int Offset = offset;
    public FieldAnalysisContext[] InnerPath = innerPath ?? [];

    /// <summary>
    /// The type actually produced by the access, which for a nested access is the innermost field's,
    /// with generic type parameters substituted when <see cref="Local"/> is a concrete generic instance.
    /// </summary>
    public TypeAnalysisContext ResultType
    {
        get
        {
            var rawType = InnerPath.Length > 0 ? InnerPath[^1].FieldType : Field.FieldType;
            var ownerType = Local.Type;
            while (ownerType is ByRefTypeAnalysisContext or PointerTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext)
            {
                ownerType = ownerType switch
                {
                    ByRefTypeAnalysisContext br => br.ElementType,
                    PointerTypeAnalysisContext ptr => ptr.ElementType,
                    StaticFieldStorageTypeAnalysisContext sf => sf.OwnerType,
                    _ => null,
                };
            }

            if (ownerType is GenericInstanceTypeAnalysisContext gi && gi.GenericArguments.Count > 0)
                return SubstituteTypeArgs(rawType, gi.GenericArguments, 0);

            return rawType;
        }
    }

    private static TypeAnalysisContext SubstituteTypeArgs(TypeAnalysisContext type, IReadOnlyList<TypeAnalysisContext> args, int depth)
    {
        if (depth > 4)
            return type;

        if (type is GenericParameterTypeAnalysisContext gp && gp.Index >= 0 && gp.Index < args.Count)
            return args[gp.Index];

        if (type is SzArrayTypeAnalysisContext arr)
        {
            var elem = SubstituteTypeArgs(arr.ElementType, args, depth + 1);
            return ReferenceEquals(elem, arr.ElementType) ? type : new SzArrayTypeAnalysisContext(elem);
        }

        if (type is GenericInstanceTypeAnalysisContext gi && gi.GenericArguments.Count > 0)
        {
            var changed = false;
            var mapped = new TypeAnalysisContext[gi.GenericArguments.Count];
            for (var i = 0; i < mapped.Length; i++)
            {
                mapped[i] = SubstituteTypeArgs(gi.GenericArguments[i], args, depth + 1);
                if (!ReferenceEquals(mapped[i], gi.GenericArguments[i]))
                    changed = true;
            }
            return changed ? new GenericInstanceTypeAnalysisContext(gi.GenericType, mapped) : type;
        }

        return type;
    }

    public override string ToString() => InnerPath.Length == 0
        ? $"{Local.Name}.{Field.Name} ({ResultType.FullName})"
        : $"{Local.Name}.{Field.Name}.{string.Join(".", InnerPath.Select(f => f.Name))} ({ResultType.FullName})";
}
