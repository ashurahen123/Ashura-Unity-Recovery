using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AssetRipper.CIL;
using AssetRipper.Import.Structure.Assembly.Managers;

namespace AssetRipper.Processing.Assemblies;

/// <summary>
/// This processor makes (nearly) all types, methods, and fields public in the assembly.
/// It handles edge cases like determing if something should be publicized and
/// adding [NonSerialized] to newly public instance fields.
/// </summary>
public sealed class SafeAssemblyPublicizingProcessor : IAssetProcessor
{
	public void Process(GameData gameData) => Process(gameData.AssemblyManager);
	private static void Process(IAssemblyManager manager)
	{
		ModuleDefinition? mscorlib = manager.Mscorlib?.ManifestModule;
		if (mscorlib is null)
		{
			return;
		}

		if (!mscorlib.TryGetTopLevelType("System", "NonSerializedAttribute", out TypeDefinition? nonSerializedAttributeType))
		{
			return;
		}

		MethodDefinition? nonSerializedAttributeConstructor = nonSerializedAttributeType.Methods.FirstOrDefault(m => m.IsConstructor && m.Parameters.Count == 0);
		if (nonSerializedAttributeConstructor is null)
		{
			return;
		}

		manager.ClearStreamCache();

		// The editor supplies Unity engine assemblies with their original visibility.
		// Capture that visibility before editing the copies used by the decompiler.
		var modules = manager.GetAllModules().ToArray();
		var internalEngineTypes = modules.Where(m => m.Assembly?.Name?.ToString() is string name &&
				(name == "UnityEngine" || name.StartsWith("UnityEngine.", StringComparison.Ordinal) && name.EndsWith("Module", StringComparison.Ordinal)))
			.SelectMany(m => m.GetAllTypes().Where(t => !IsExternallyVisible(t))
				.Select(t => (m.Assembly!.Name!.ToString(), t.FullName))).ToHashSet();

		bool IsInternalEngineType(ITypeDefOrRef type) =>
			type.Scope?.GetAssembly()?.Name?.ToString() is string name && internalEngineTypes.Contains((name, type.FullName));

		bool ContainsInternalEngineType(TypeSignature signature) => signature switch
		{
			TypeDefOrRefSignature named => IsInternalEngineType(named.Type),
			GenericInstanceTypeSignature generic => IsInternalEngineType(generic.GenericType) ||
				generic.TypeArguments.Any(ContainsInternalEngineType),
			TypeSpecificationSignature wrapped => ContainsInternalEngineType(wrapped.BaseType),
			_ => false,
		};

		foreach (ModuleDefinition module in modules)
		{
			ICustomAttributeType importedNonSerializedAttributeConstructor = (ICustomAttributeType)module.DefaultImporter.ImportMethod(nonSerializedAttributeConstructor);

			foreach (TypeDefinition type in module.GetAllTypes())
			{
				if (type.IsModuleType)
				{
					continue;
				}

				SetPublic(type);

				// Properties and events are technically always public. It's only their associated methods that might not be public.

				foreach (MethodDefinition method in type.Methods)
				{
					// C# overrides must keep the access of the virtual slot, including
					// framework methods supplied by Unity rather than exported here.
					if (method.IsStaticConstructor() || (method.IsVirtual && (method.IsFamily || method.IsFamilyOrAssembly)))
					{
						continue;
					}
					if (method.Name == "Finalize" && method.IsVirtual && method.IsFamily && method.DeclaringType!.MethodImplementations.Any(i => i.Body == method))
					{
						// Finalizers should not be modified.
						continue;
					}
					if (method.DeclaringType!.MethodImplementations.Any(i => i.Body == method))
					{
						// Explicit interface implementations should not be modified.
						continue;
					}
					if (!method.IsPublic && method.Signature is { } signature &&
						(ContainsInternalEngineType(signature.ReturnType) || signature.ParameterTypes.Any(ContainsInternalEngineType)))
					{
						continue;
					}
					method.IsPublic = true;
				}

				foreach (FieldDefinition field in type.Fields)
				{
					if (field.IsCompilerGenerated())
					{
						// Backing fields should not be modified.
						continue;
					}
					if (field.IsPublic)
					{
						// Already public.
						continue;
					}

					if (field.Signature != null && ContainsInternalEngineType(field.Signature.FieldType))
					{
						continue;
					}
					field.IsPublic = true;

					if (field.IsStatic)
					{
						// Static fields aren't serializable.
						continue;
					}

					if (!field.CustomAttributes.Any(CustomAttributeExtensions.IsSerializeField) &&
						!field.CustomAttributes.Any(CustomAttributeExtensions.IsNonSerializedAttribute))
					{
						// Need to mark as [NonSerialized] (via ECMA-335 FieldAttributes.NotSerialized pseudo-attribute)
						// to prevent Unity from serializing this field now that it's public.
						// Do NOT also add a NonSerializedAttribute custom attribute entry, or decompilers emit duplicate [NonSerialized] (CS0579).
						field.IsNotSerialized = true;
					}
				}
			}
		}
	}

	private static bool IsExternallyVisible(TypeDefinition type) => type.DeclaringType is { } parent
		? type.IsNestedPublic && IsExternallyVisible(parent)
		: type.IsPublic;

	private static void SetPublic(TypeDefinition type)
	{
		if (type.IsNested)
		{
			type.IsNestedPublic = true;
		}
		else if (type.FullName is not ("<PrivateImplementationDetails>" or "_PrivateImplementationDetails_"
			or "Microsoft.CodeAnalysis.EmbeddedAttribute" or "System.Runtime.CompilerServices.NullableAttribute"
			or "System.Runtime.CompilerServices.NullableContextAttribute" or "System.Runtime.CompilerServices.IsReadOnlyAttribute"
			or "System.Runtime.CompilerServices.IsByRefLikeAttribute" or "System.Runtime.CompilerServices.RefSafetyRulesAttribute"))
		{
			// Each assembly owns its compiler data. Exposing it to other assemblies
			// introduces ambiguous names for otherwise unrelated field initializers.
			type.IsPublic = true;
		}
	}
}
