using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Metadata.Tables;
using AssetRipper.CIL;
using AssetRipper.Import.Structure.Assembly;
using AssetRipper.Import.Structure.Assembly.Managers;

namespace AssetRipper.Processing.Assemblies;

/// <summary>
/// Recover unmanaged constraints for generic parameters in Il2Cpp games. This prevents compile errors when using pointers to generic parameters.
/// </summary>
public sealed class UnmanagedConstraintRecoveryProcessor : IAssetProcessor
{
	public void Process(GameData gameData) => Process(gameData.AssemblyManager);

	private static void Process(IAssemblyManager manager)
	{
		if (manager.ScriptingBackend != ScriptingBackend.IL2Cpp)
		{
			return;
		}

		ModuleDefinition? mscorlib = manager.Mscorlib?.ManifestModule;
		if (mscorlib is null)
		{
			return;
		}

		if (!mscorlib.TryGetTopLevelType("System.Runtime.CompilerServices", "IsUnmanagedAttribute", out TypeDefinition? unmanagedAttributeType))
		{
			return;
		}

		MethodDefinition? unmanagedAttributeConstructor = unmanagedAttributeType.Methods.FirstOrDefault(m => m.IsConstructor && m.Parameters.Count == 0);
		if (unmanagedAttributeConstructor is null)
		{
			return;
		}

		if (!mscorlib.TryGetTopLevelType("System", "ValueType", out TypeDefinition? valueType))
		{
			return;
		}

		if (!mscorlib.TryGetTopLevelType("System.Runtime.InteropServices", "UnmanagedType", out TypeDefinition? unmanagedType))
		{
			return;
		}

		manager.ClearStreamCache();

		foreach (MethodDefinition method in manager.GetAllMethods())
		{
			foreach (TypeSignature? parameterSignature in method.Parameters.Select(p => p.ParameterType).Append(method.Signature?.ReturnType))
			{
				if (!IsPointerToGenericParameter(parameterSignature, out GenericParameterSignature? genericParameterSignature))
				{
				}
				else if (genericParameterSignature.ParameterType is GenericParameterType.Method)
				{
					GenericParameter genericParameter = method.GenericParameters[genericParameterSignature.Index];
					MakeUnmanaged(genericParameter, unmanagedAttributeConstructor, valueType, unmanagedType);
				}
				else
				{
					TypeDefinition? declaringType = method.DeclaringType;
					while (declaringType is not null && declaringType.GenericParameters.Count > genericParameterSignature.Index)
					{
						GenericParameter genericParameter = declaringType.GenericParameters[genericParameterSignature.Index];
						MakeUnmanaged(genericParameter, unmanagedAttributeConstructor, valueType, unmanagedType);

						declaringType = declaringType.DeclaringType;
					}
				}
			}
		}
	}

	static bool IsPointerToGenericParameter(TypeSignature? type, [NotNullWhen(true)] out GenericParameterSignature? genericParameter)
	{
		genericParameter = (type as PointerTypeSignature)?.BaseType as GenericParameterSignature;
		return genericParameter != null;
	}

	static void MakeUnmanaged(GenericParameter genericParameter, MethodDefinition constructor, TypeDefinition valueType, TypeDefinition unmanagedType)
	{
		if ((genericParameter.Attributes & GenericParameterAttributes.NotNullableValueTypeConstraint) == 0)
		{
			return;
		}

		if ((genericParameter.Attributes & GenericParameterAttributes.ReferenceTypeConstraint) != 0)
		{
			return;
		}

		ModuleDefinition module = genericParameter.DeclaringModule!;

		if (!HasUnmanagedConstraint(genericParameter))
		{
			for (int i = genericParameter.Constraints.Count - 1; i >= 0; i--)
			{
				if (IsPlainValueType(genericParameter.Constraints[i].Constraint))
				{
					genericParameter.Constraints.RemoveAt(i);
				}
			}

			TypeSignature constraintSignature = new CustomModifierTypeSignature(
				module.DefaultImporter.ImportType(unmanagedType),
				true,
				module.DefaultImporter.ImportType(valueType).ToTypeSignature(false));

			genericParameter.Constraints.Add(new GenericParameterConstraint(constraintSignature.ToTypeDefOrRef()));
		}

		if (!genericParameter.HasCustomAttribute("System.Runtime.CompilerServices", "IsUnmanagedAttribute"))
		{
			genericParameter.AddCustomAttribute(module.DefaultImporter.ImportMethod(constructor));
		}
	}

	static bool HasUnmanagedConstraint(GenericParameter genericParameter)
	{
		foreach (GenericParameterConstraint constraint in genericParameter.Constraints)
		{
			if (constraint.Constraint is TypeSpecification { Signature: CustomModifierTypeSignature { IsRequired: true, ModifierType: { } modifierType } }
				&& modifierType.IsTypeOf("System.Runtime.InteropServices", "UnmanagedType"))
			{
				return true;
			}
		}

		return false;
	}

	static bool IsPlainValueType(ITypeDefOrRef? constraint)
	{
		return constraint is not null
			&& constraint is not TypeSpecification
			&& constraint.IsTypeOf("System", "ValueType");
	}
}
