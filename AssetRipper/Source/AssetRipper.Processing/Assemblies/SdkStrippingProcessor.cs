using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;
using AssetRipper.Import.Logging;
using AssetRipper.Import.Structure.Assembly;
using AssetRipper.Import.Structure.Assembly.Managers;

namespace AssetRipper.Processing.Assemblies;

/// <summary>
/// Severs all metadata and CIL links from game assemblies to third-party SDK assemblies
/// (matched by <see cref="ThirdPartySdkFilter"/>) before C# decompilation, so SDK assemblies
/// can be excluded completely without leaving broken references or unresolved types in game code.
/// </summary>
public sealed class SdkStrippingProcessor : IAssetProcessor
{
	private sealed class SdkTypeIndex(RuntimeContext? runtimeContext)
	{
		public RuntimeContext? RuntimeContext { get; } = runtimeContext;
		public HashSet<string> SdkAssemblyNames { get; } = new(StringComparer.OrdinalIgnoreCase);
		public Dictionary<(string Assembly, string FullName), ElementType> EnumUnderlyingTypes { get; } = new();
		public HashSet<(string Assembly, string FullName)> MonoBehaviourDerived { get; } = new();
		public HashSet<(string Assembly, string FullName)> ScriptableObjectDerived { get; } = new();
	}

	public void Process(GameData gameData) => Process(gameData.AssemblyManager);

	private static void Process(IAssemblyManager manager)
	{
		if (!manager.IsSet || !ThirdPartySdkFilter.IsStrippingEnabledByEnvironment)
		{
			return;
		}

		List<AssemblyDefinition> allAssemblies = manager.GetAssemblies().ToList();
		SdkTypeIndex index = BuildSdkIndex(allAssemblies, manager.RuntimeContext);
		if (index.SdkAssemblyNames.Count == 0)
		{
			return;
		}

		Logger.Info(LogCategory.Processing, $"Stripping links to {index.SdkAssemblyNames.Count} third-party SDK assemblies...");

		int modulesTouched = 0;
		int membersRewritten = 0;
		int instructionsRewritten = 0;

		foreach (AssemblyDefinition assembly in allAssemblies)
		{
			string asmName = ThirdPartySdkFilter.CleanAssemblyName(assembly.Name?.ToString());
			if (index.SdkAssemblyNames.Contains(asmName))
			{
				continue;
			}

			foreach (ModuleDefinition module in assembly.Modules)
			{
				(int mCount, int iCount) = RewriteModule(module, index);
				if (mCount > 0 || iCount > 0 || RemoveSdkAssemblyReferences(module, index))
				{
					modulesTouched++;
					membersRewritten += mCount;
					instructionsRewritten += iCount;
				}
			}
		}

		manager.ClearStreamCache();
		Logger.Info(LogCategory.Processing, $"SDK link stripping complete: updated {modulesTouched} game module(s), {membersRewritten} member/type signatures, and {instructionsRewritten} IL instructions.");
	}

	private static SdkTypeIndex BuildSdkIndex(List<AssemblyDefinition> assemblies, RuntimeContext? runtimeContext)
	{
		SdkTypeIndex index = new(runtimeContext);
		foreach (AssemblyDefinition assembly in assemblies)
		{
			string asmName = ThirdPartySdkFilter.CleanAssemblyName(assembly.Name?.ToString());
			if (!ThirdPartySdkFilter.IsSdkAssembly(asmName))
			{
				continue;
			}

			index.SdkAssemblyNames.Add(asmName);

			foreach (ModuleDefinition module in assembly.Modules)
			{
				foreach (TypeDefinition type in module.GetAllTypes())
				{
					if (type.IsModuleType)
					{
						continue;
					}

					var key = (asmName, type.FullName);
					if (type.IsEnum)
					{
						ElementType underlying = ElementType.I4;
						FieldDefinition? valueField = type.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "value__");
						if (valueField?.Signature?.FieldType is CorLibTypeSignature corlib)
						{
							underlying = corlib.ElementType;
						}
						index.EnumUnderlyingTypes[key] = underlying;
					}
					else if (DerivesFromUnityBase(type, "UnityEngine.MonoBehaviour", runtimeContext))
					{
						index.MonoBehaviourDerived.Add(key);
					}
					else if (DerivesFromUnityBase(type, "UnityEngine.ScriptableObject", runtimeContext))
					{
						index.ScriptableObjectDerived.Add(key);
					}
				}
			}
		}
		return index;
	}

	private static bool DerivesFromUnityBase(TypeDefinition type, string targetFullName, RuntimeContext? runtimeContext)
	{
		ITypeDefOrRef? current = type.BaseType;
		int depth = 0;
		while (current != null && depth++ < 16)
		{
			if (current.FullName == targetFullName)
			{
				return true;
			}
			current = current.Resolve(runtimeContext)?.BaseType;
		}
		return false;
	}

	private static bool ModuleReferencesAnySdk(ModuleDefinition module, SdkTypeIndex index)
	{
		foreach (AssemblyReference asmRef in module.AssemblyReferences)
		{
			string name = ThirdPartySdkFilter.CleanAssemblyName(asmRef.Name?.ToString());
			if (index.SdkAssemblyNames.Contains(name))
			{
				return true;
			}
		}
		return false;
	}

	private static bool RemoveSdkAssemblyReferences(ModuleDefinition module, SdkTypeIndex index)
	{
		bool removed = false;
		for (int i = module.AssemblyReferences.Count - 1; i >= 0; i--)
		{
			string name = ThirdPartySdkFilter.CleanAssemblyName(module.AssemblyReferences[i].Name?.ToString());
			if (index.SdkAssemblyNames.Contains(name))
			{
				module.AssemblyReferences.RemoveAt(i);
				removed = true;
			}
		}
		return removed;
	}

	private static (int MembersRewritten, int InstructionsRewritten) RewriteModule(ModuleDefinition module, SdkTypeIndex index)
	{
		int membersRewritten = 0;
		int instructionsRewritten = 0;

		StripSdkAttributes(module, index);
		if (module.Assembly != null)
		{
			StripSdkAttributes(module.Assembly, index);
		}

		// Track reparented base types so constructors calling SDK base..ctor() are redirected cleanly.
		Dictionary<TypeDefinition, (ITypeDefOrRef OldBase, ITypeDefOrRef NewBase)> reparentedBases = new();

		foreach (TypeDefinition type in module.GetAllTypes())
		{
			if (type.IsModuleType)
			{
				continue;
			}

			StripSdkAttributes(type, index);

			// 1. Reparent SDK BaseType
			if (type.BaseType != null && ContainsSdkType(type.BaseType, index))
			{
				ITypeDefOrRef oldBase = type.BaseType;
				ITypeDefOrRef newBase = ResolveReplacementBaseType(oldBase, module, index);
				type.BaseType = newBase;
				reparentedBases[type] = (oldBase, newBase);
				membersRewritten++;
			}

			// 2. Remove SDK interfaces
			for (int i = type.Interfaces.Count - 1; i >= 0; i--)
			{
				if (type.Interfaces[i].Interface != null && ContainsSdkType(type.Interfaces[i].Interface!, index))
				{
					type.Interfaces.RemoveAt(i);
					membersRewritten++;
				}
			}

			// 3. Remove explicit MethodImplementations targeting SDK interfaces/types
			for (int i = type.MethodImplementations.Count - 1; i >= 0; i--)
			{
				IMethodDefOrRef? decl = type.MethodImplementations[i].Declaration;
				if (decl != null && (IsSdkType(decl.DeclaringType, index) || MethodDescriptorContainsSdk(decl, index)))
				{
					type.MethodImplementations.RemoveAt(i);
					membersRewritten++;
				}
			}

			// 4. Generic parameter constraints & attributes
			foreach (GenericParameter gp in type.GenericParameters)
			{
				StripSdkAttributes(gp, index);
				for (int i = gp.Constraints.Count - 1; i >= 0; i--)
				{
					if (gp.Constraints[i].Constraint != null && ContainsSdkType(gp.Constraints[i].Constraint!, index))
					{
						gp.Constraints.RemoveAt(i);
						membersRewritten++;
					}
				}
			}

			// 5. Fields
			foreach (FieldDefinition field in type.Fields)
			{
				StripSdkAttributes(field, index);
				if (field.Signature != null && TypeSignatureContainsSdk(field.Signature.FieldType, index))
				{
					field.Signature.FieldType = RewriteTypeSignature(field.Signature.FieldType, module, index);
					membersRewritten++;
				}
			}

			// 6. Properties
			foreach (PropertyDefinition prop in type.Properties)
			{
				StripSdkAttributes(prop, index);
				if (prop.Signature != null)
				{
					if (TypeSignatureContainsSdk(prop.Signature.ReturnType, index))
					{
						prop.Signature.ReturnType = RewriteTypeSignature(prop.Signature.ReturnType, module, index);
						membersRewritten++;
					}
					for (int i = 0; i < prop.Signature.ParameterTypes.Count; i++)
					{
						if (TypeSignatureContainsSdk(prop.Signature.ParameterTypes[i], index))
						{
							prop.Signature.ParameterTypes[i] = RewriteTypeSignature(prop.Signature.ParameterTypes[i], module, index);
							membersRewritten++;
						}
					}
				}
			}

			// 7. Events
			foreach (EventDefinition evt in type.Events)
			{
				StripSdkAttributes(evt, index);
				if (evt.EventType != null && ContainsSdkType(evt.EventType, index))
				{
					evt.EventType = RewriteTypeDefOrRef(evt.EventType, module, index);
					membersRewritten++;
				}
			}

			// 8. Methods (signatures + attributes + constraints)
			HashSet<string> seenMethodSigs = new(StringComparer.Ordinal);
			foreach (MethodDefinition method in type.Methods)
			{
				StripSdkAttributes(method, index);
				foreach (ParameterDefinition paramDef in method.ParameterDefinitions)
				{
					StripSdkAttributes(paramDef, index);
				}
				foreach (GenericParameter gp in method.GenericParameters)
				{
					StripSdkAttributes(gp, index);
					for (int i = gp.Constraints.Count - 1; i >= 0; i--)
					{
						if (gp.Constraints[i].Constraint != null && ContainsSdkType(gp.Constraints[i].Constraint!, index))
						{
							gp.Constraints.RemoveAt(i);
							membersRewritten++;
						}
					}
				}

				bool sigChanged = false;
				if (method.Signature != null)
				{
					if (TypeSignatureContainsSdk(method.Signature.ReturnType, index))
					{
						method.Signature.ReturnType = RewriteTypeSignature(method.Signature.ReturnType, module, index);
						sigChanged = true;
					}
					for (int i = 0; i < method.Signature.ParameterTypes.Count; i++)
					{
						if (TypeSignatureContainsSdk(method.Signature.ParameterTypes[i], index))
						{
							method.Signature.ParameterTypes[i] = RewriteTypeSignature(method.Signature.ParameterTypes[i], module, index);
							sigChanged = true;
						}
					}
				}

				if (sigChanged)
				{
					membersRewritten++;
					// Avoid overload signature collisions after two distinct SDK types map to System.Object.
					if (!method.IsConstructor && !method.IsSpecialName)
					{
						string key = BuildMethodSignatureKey(method);
						if (!seenMethodSigs.Add(key))
						{
							int suffix = 2;
							while (true)
							{
								string candidate = $"{method.Name}_{suffix}";
								string candidateKey = BuildMethodSignatureKey(method, candidate);
								if (seenMethodSigs.Add(candidateKey))
								{
									method.Name = candidate;
									break;
								}
								suffix++;
							}
						}
					}
				}
				else
				{
					seenMethodSigs.Add(BuildMethodSignatureKey(method));
				}
			}
		}

		// Second pass: rewrite CIL method bodies after all same-module member signatures are updated.
		foreach (TypeDefinition type in module.GetAllTypes())
		{
			if (type.IsModuleType)
			{
				continue;
			}

			reparentedBases.TryGetValue(type, out (ITypeDefOrRef OldBase, ITypeDefOrRef NewBase) reparented);

			foreach (MethodDefinition method in type.Methods)
			{
				if (method.CilMethodBody is null)
				{
					continue;
				}

				instructionsRewritten += RewriteMethodBody(method, module, index, reparented.OldBase, reparented.NewBase);
			}
		}

		RemoveSdkAssemblyReferences(module, index);
		return (membersRewritten, instructionsRewritten);
	}

	private static int RewriteMethodBody(
		MethodDefinition method,
		ModuleDefinition module,
		SdkTypeIndex index,
		ITypeDefOrRef? reparentedOldBase,
		ITypeDefOrRef? reparentedNewBase)
	{
		CilMethodBody body = method.CilMethodBody!;
		int count = 0;

		foreach (CilLocalVariable local in body.LocalVariables)
		{
			if (TypeSignatureContainsSdk(local.VariableType, index))
			{
				local.VariableType = RewriteTypeSignature(local.VariableType, module, index);
				count++;
			}
		}

		foreach (CilExceptionHandler eh in body.ExceptionHandlers)
		{
			if (eh.ExceptionType != null && ContainsSdkType(eh.ExceptionType, index))
			{
				eh.ExceptionType = module.CorLibTypeFactory.CorLibScope.CreateTypeReference("System", "Exception");
				count++;
			}
		}

		bool bodyContainsSdk = false;
		foreach (CilInstruction ins in body.Instructions)
		{
			if (InstructionReferencesSdk(ins, index))
			{
				bodyContainsSdk = true;
				break;
			}
		}

		if (!bodyContainsSdk)
		{
			return count;
		}

		body.Instructions.ExpandMacros();

		CilInstructionCollection instructions = body.Instructions;
		for (int i = 0; i < instructions.Count; i++)
		{
			CilInstruction ins = instructions[i];
			CilCode code = ins.OpCode.Code;

			// 1. Call / Callvirt / Newobj / Jmp
			if (code is CilCode.Call or CilCode.Callvirt or CilCode.Newobj or CilCode.Jmp
				&& ins.Operand is IMethodDescriptor targetMethod)
			{
				ITypeDescriptor? declaring = targetMethod.DeclaringType;
				if (declaring != null && IsSdkType(declaring, index))
				{
					// Special case: chained base..ctor(...) call inside a reparented type's constructor.
					if (code == CilCode.Call && method.IsConstructor && !method.IsStatic
						&& reparentedOldBase != null && reparentedNewBase != null
						&& targetMethod.Name == ".ctor"
						&& declaring.FullName == reparentedOldBase.FullName)
					{
						int argCount = targetMethod.Signature?.ParameterTypes.Count ?? 0;
						List<CilInstruction> replacement = new(argCount + 1);
						for (int p = 0; p < argCount; p++)
						{
							replacement.Add(new CilInstruction(CilOpCodes.Pop));
						}
						MemberReference baseCtor = reparentedNewBase.CreateMemberReference(
							".ctor",
							MethodSignature.CreateInstance(module.CorLibTypeFactory.Void));
						replacement.Add(new CilInstruction(CilOpCodes.Call, baseCtor));
						ReplaceInstructionInPlace(instructions, ref i, replacement);
						count++;
						continue;
					}

					MethodSignature? sig = targetMethod.Signature;
					int popCount = sig?.ParameterTypes.Count ?? 0;
					if (code != CilCode.Newobj && sig is { HasThis: true })
					{
						popCount++;
					}

					TypeSignature? pushType = null;
					if (code == CilCode.Newobj)
					{
						pushType = MapSdkTypeToCorLib(declaring, module, index);
					}
					else if (sig != null && sig.ReturnsValue)
					{
						TypeSignature retSig = sig.ReturnType;
						try
						{
							retSig = retSig.InstantiateGenericTypes(GenericContext.FromMethod(targetMethod));
						}
						catch
						{
							// keep raw signature if generic instantiation is incomplete
						}
						pushType = RewriteTypeSignature(retSig, module, index);
					}

					List<CilInstruction> seq = BuildPopAndPushDefault(popCount, pushType, body);
					ReplaceInstructionInPlace(instructions, ref i, seq);
					count++;
					continue;
				}

				if (MethodDescriptorContainsSdk(targetMethod, index))
				{
					ins.Operand = RewriteMethodDescriptor(targetMethod, module, index);
					count++;
					continue;
				}
			}

			// 2. Field access opcodes
			if (code is CilCode.Ldfld or CilCode.Ldflda or CilCode.Stfld or CilCode.Ldsfld or CilCode.Ldsflda or CilCode.Stsfld
				&& ins.Operand is IFieldDescriptor field)
			{
				ITypeDescriptor? declaring = field.DeclaringType;
				if (declaring != null && IsSdkType(declaring, index))
				{
					bool isInstance = code is CilCode.Ldfld or CilCode.Ldflda or CilCode.Stfld;
					bool isStore = code is CilCode.Stfld or CilCode.Stsfld;
					bool isAddr = code is CilCode.Ldflda or CilCode.Ldsflda;

					TypeSignature fieldType = field.Signature != null
						? RewriteTypeSignature(field.Signature.FieldType, module, index)
						: module.CorLibTypeFactory.Object;

					List<CilInstruction> seq;
					if (isStore)
					{
						seq = BuildPopAndPushDefault(isInstance ? 2 : 1, null, body);
					}
					else if (isAddr)
					{
						seq = new();
						if (isInstance)
						{
							seq.Add(new CilInstruction(CilOpCodes.Pop));
						}
						CilLocalVariable temp = new(fieldType);
						body.LocalVariables.Add(temp);
						seq.Add(new CilInstruction(CilOpCodes.Ldloca, temp));
					}
					else
					{
						seq = BuildPopAndPushDefault(isInstance ? 1 : 0, fieldType, body);
					}

					ReplaceInstructionInPlace(instructions, ref i, seq);
					count++;
					continue;
				}

				if (FieldDescriptorContainsSdk(field, index))
				{
					ins.Operand = RewriteFieldDescriptor(field, module, index);
					count++;
					continue;
				}
			}

			// 3. Ldftn / Ldvirtftn (delegate creation targeting an SDK method)
			if (code is CilCode.Ldftn or CilCode.Ldvirtftn && ins.Operand is IMethodDescriptor fnMethod)
			{
				if (fnMethod.DeclaringType != null && IsSdkType(fnMethod.DeclaringType, index))
				{
					// If paired directly with `newobj Delegate..ctor(object, IntPtr)`, fold both cleanly into `null`.
					if (i + 1 < instructions.Count
						&& instructions[i + 1].OpCode.Code == CilCode.Newobj
						&& instructions[i + 1].Operand is IMethodDescriptor nextCtor
						&& nextCtor.Name == ".ctor"
						&& nextCtor.Signature?.ParameterTypes.Count == 2)
					{
						if (code == CilCode.Ldvirtftn)
						{
							ins.OpCode = CilOpCodes.Pop;
							ins.Operand = null;
						}
						else
						{
							ins.OpCode = CilOpCodes.Nop;
							ins.Operand = null;
						}
						List<CilInstruction> ctorSeq =
						[
							new CilInstruction(CilOpCodes.Pop),
							new CilInstruction(CilOpCodes.Ldnull),
						];
						int nextIdx = i + 1;
						ReplaceInstructionInPlace(instructions, ref nextIdx, ctorSeq);
						i = nextIdx;
						count += 2;
						continue;
					}

					List<CilInstruction> seq = new();
					if (code == CilCode.Ldvirtftn)
					{
						seq.Add(new CilInstruction(CilOpCodes.Pop));
					}
					seq.Add(new CilInstruction(CilOpCodes.Ldc_I4_0));
					seq.Add(new CilInstruction(CilOpCodes.Conv_I));
					ReplaceInstructionInPlace(instructions, ref i, seq);
					count++;
					continue;
				}

				if (MethodDescriptorContainsSdk(fnMethod, index))
				{
					ins.Operand = RewriteMethodDescriptor(fnMethod, module, index);
					count++;
					continue;
				}
			}

			// 4. Type-operand & Ldtoken instructions
			if (ins.Operand is ITypeDefOrRef typeOp && ContainsSdkType(typeOp, index))
			{
				TypeSignature rewrittenSig = RewriteTypeDefOrRefToSignature(typeOp, module, index);
				ITypeDefOrRef rewrittenType = rewrittenSig.ToTypeDefOrRef();

				if (code == CilCode.Box && !rewrittenSig.IsValueType)
				{
					ins.OpCode = CilOpCodes.Nop;
					ins.Operand = null;
				}
				else if (code == CilCode.Unbox_Any && !rewrittenSig.IsValueType)
				{
					ins.OpCode = CilOpCodes.Castclass;
					ins.Operand = rewrittenType;
				}
				else if (code == CilCode.Unbox && !rewrittenSig.IsValueType)
				{
					CilLocalVariable temp = new(rewrittenSig);
					body.LocalVariables.Add(temp);
					List<CilInstruction> seq =
					[
						new CilInstruction(CilOpCodes.Pop),
						new CilInstruction(CilOpCodes.Ldloca, temp),
					];
					ReplaceInstructionInPlace(instructions, ref i, seq);
				}
				else if (code == CilCode.Ldobj && !rewrittenSig.IsValueType)
				{
					ins.OpCode = CilOpCodes.Ldind_Ref;
					ins.Operand = null;
				}
				else if (code == CilCode.Stobj && !rewrittenSig.IsValueType)
				{
					ins.OpCode = CilOpCodes.Stind_Ref;
					ins.Operand = null;
				}
				else
				{
					ins.Operand = rewrittenType;
				}
				count++;
				continue;
			}

			if (code == CilCode.Ldtoken)
			{
				if (ins.Operand is IMethodDescriptor tokMethod && MethodDescriptorContainsSdk(tokMethod, index))
				{
					ins.Operand = module.CorLibTypeFactory.Object.Type;
					count++;
				}
				else if (ins.Operand is IFieldDescriptor tokField && FieldDescriptorContainsSdk(tokField, index))
				{
					ins.Operand = module.CorLibTypeFactory.Object.Type;
					count++;
				}
			}
		}

		body.ComputeMaxStackOnBuild = true;
		instructions.CalculateOffsets();
		return count;
	}

	private static List<CilInstruction> BuildPopAndPushDefault(
		int popCount,
		TypeSignature? pushType,
		CilMethodBody body)
	{
		List<CilInstruction> list = new(popCount + 3);
		for (int p = 0; p < popCount; p++)
		{
			list.Add(new CilInstruction(CilOpCodes.Pop));
		}

		if (pushType != null && pushType.ElementType != ElementType.Void)
		{
			if (!pushType.IsValueType && pushType is not GenericParameterSignature)
			{
				list.Add(new CilInstruction(CilOpCodes.Ldnull));
			}
			else
			{
				switch (pushType.ElementType)
				{
					case ElementType.Boolean:
					case ElementType.Char:
					case ElementType.I1:
					case ElementType.U1:
					case ElementType.I2:
					case ElementType.U2:
					case ElementType.I4:
					case ElementType.U4:
						list.Add(new CilInstruction(CilOpCodes.Ldc_I4_0));
						break;
					case ElementType.I8:
					case ElementType.U8:
						list.Add(new CilInstruction(CilOpCodes.Ldc_I8, 0L));
						break;
					case ElementType.R4:
						list.Add(new CilInstruction(CilOpCodes.Ldc_R4, 0f));
						break;
					case ElementType.R8:
						list.Add(new CilInstruction(CilOpCodes.Ldc_R8, 0d));
						break;
					case ElementType.I:
					case ElementType.U:
						list.Add(new CilInstruction(CilOpCodes.Ldc_I4_0));
						list.Add(new CilInstruction(CilOpCodes.Conv_I));
						break;
					default:
						CilLocalVariable temp = new(pushType);
						body.LocalVariables.Add(temp);
						list.Add(new CilInstruction(CilOpCodes.Ldloca, temp));
						list.Add(new CilInstruction(CilOpCodes.Initobj, pushType.ToTypeDefOrRef()));
						list.Add(new CilInstruction(CilOpCodes.Ldloc, temp));
						break;
				}
			}
		}

		if (list.Count == 0)
		{
			list.Add(new CilInstruction(CilOpCodes.Nop));
		}

		return list;
	}

	private static void ReplaceInstructionInPlace(CilInstructionCollection instructions, ref int index, List<CilInstruction> replacement)
	{
		// Mutate the existing instruction in place so any branch / switch / exception-handler label pointing to it stays valid.
		CilInstruction first = instructions[index];
		first.OpCode = replacement[0].OpCode;
		first.Operand = replacement[0].Operand;

		for (int k = 1; k < replacement.Count; k++)
		{
			instructions.Insert(index + k, replacement[k]);
		}

		index += replacement.Count - 1;
	}

	private static ITypeDefOrRef ResolveReplacementBaseType(ITypeDefOrRef oldBase, ModuleDefinition module, SdkTypeIndex index)
	{
		string asmName = GetRootAssemblyName(oldBase);
		string fullName = oldBase.FullName;

		if (index.MonoBehaviourDerived.Contains((asmName, fullName)))
		{
			AssemblyReference? coreModule = module.AssemblyReferences.FirstOrDefault(r =>
				string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase)
				|| string.Equals(r.Name, "UnityEngine", StringComparison.OrdinalIgnoreCase));
			if (coreModule != null)
			{
				return coreModule.CreateTypeReference("UnityEngine", "MonoBehaviour");
			}
		}
		else if (index.ScriptableObjectDerived.Contains((asmName, fullName)))
		{
			AssemblyReference? coreModule = module.AssemblyReferences.FirstOrDefault(r =>
				string.Equals(r.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase)
				|| string.Equals(r.Name, "UnityEngine", StringComparison.OrdinalIgnoreCase));
			if (coreModule != null)
			{
				return coreModule.CreateTypeReference("UnityEngine", "ScriptableObject");
			}
		}

		return module.CorLibTypeFactory.Object.Type;
	}

	private static void StripSdkAttributes(IHasCustomAttribute provider, SdkTypeIndex index)
	{
		for (int i = provider.CustomAttributes.Count - 1; i >= 0; i--)
		{
			CustomAttribute attr = provider.CustomAttributes[i];
			if (attr.Constructor != null && (IsSdkType(attr.Constructor.DeclaringType, index) || MethodDescriptorContainsSdk(attr.Constructor, index)))
			{
				provider.CustomAttributes.RemoveAt(i);
				continue;
			}

			if (attr.Signature != null && CustomAttributeSignatureContainsSdk(attr.Signature, index))
			{
				provider.CustomAttributes.RemoveAt(i);
			}
		}
	}

	private static bool CustomAttributeSignatureContainsSdk(CustomAttributeSignature sig, SdkTypeIndex index)
	{
		foreach (CustomAttributeArgument arg in sig.FixedArguments)
		{
			if (CustomAttributeArgContainsSdk(arg, index))
			{
				return true;
			}
		}
		foreach (CustomAttributeNamedArgument named in sig.NamedArguments)
		{
			if (TypeSignatureContainsSdk(named.ArgumentType, index) || CustomAttributeArgContainsSdk(named.Argument, index))
			{
				return true;
			}
		}
		return false;
	}

	private static bool CustomAttributeArgContainsSdk(CustomAttributeArgument arg, SdkTypeIndex index)
	{
		if (TypeSignatureContainsSdk(arg.ArgumentType, index))
		{
			return true;
		}
		foreach (object? elem in arg.Elements)
		{
			if (elem is TypeSignature ts && TypeSignatureContainsSdk(ts, index))
			{
				return true;
			}
		}
		return false;
	}

	private static bool InstructionReferencesSdk(CilInstruction ins, SdkTypeIndex index)
	{
		return ins.Operand switch
		{
			IMethodDescriptor m => IsSdkType(m.DeclaringType, index) || MethodDescriptorContainsSdk(m, index),
			IFieldDescriptor f => IsSdkType(f.DeclaringType, index) || FieldDescriptorContainsSdk(f, index),
			ITypeDefOrRef t => ContainsSdkType(t, index),
			_ => false,
		};
	}

	private static bool MethodDescriptorContainsSdk(IMethodDescriptor method, SdkTypeIndex index)
	{
		if (method is MethodSpecification spec)
		{
			if (spec.Signature != null && spec.Signature.TypeArguments.Any(a => TypeSignatureContainsSdk(a, index)))
			{
				return true;
			}
			return spec.Method != null && MethodDescriptorContainsSdk(spec.Method, index);
		}

		if (method.DeclaringType != null && ContainsSdkType(method.DeclaringType, index))
		{
			return true;
		}

		if (method.Signature != null)
		{
			if (TypeSignatureContainsSdk(method.Signature.ReturnType, index))
			{
				return true;
			}
			foreach (TypeSignature p in method.Signature.ParameterTypes)
			{
				if (TypeSignatureContainsSdk(p, index))
				{
					return true;
				}
			}
		}

		return false;
	}

	private static bool FieldDescriptorContainsSdk(IFieldDescriptor field, SdkTypeIndex index)
	{
		if (field.DeclaringType != null && ContainsSdkType(field.DeclaringType, index))
		{
			return true;
		}
		return field.Signature != null && TypeSignatureContainsSdk(field.Signature.FieldType, index);
	}

	private static IMethodDescriptor RewriteMethodDescriptor(IMethodDescriptor method, ModuleDefinition module, SdkTypeIndex index)
	{
		if (method is MethodSpecification spec && spec.Method != null)
		{
			IMethodDefOrRef newBase = (IMethodDefOrRef)RewriteMethodDescriptor(spec.Method, module, index);
			TypeSignature[] newArgs = spec.Signature!.TypeArguments
				.Select(a => RewriteTypeSignature(a, module, index))
				.ToArray();
			return new MethodSpecification(newBase, new GenericInstanceMethodSignature(newArgs));
		}

		// MethodDefinition in the same module already had its signature updated in place.
		if (method is MethodDefinition def && def.DeclaringModule == module)
		{
			return def;
		}

		IMemberRefParent? newParent = method.DeclaringType != null
			? RewriteTypeDescriptorToParent(method.DeclaringType, module, index)
			: null;

		MethodSignature? oldSig = method.Signature;
		MethodSignature? newSig = oldSig != null ? RewriteMethodSignature(oldSig, module, index) : null;
		return new MemberReference(newParent, method.Name, newSig);
	}

	private static IFieldDescriptor RewriteFieldDescriptor(IFieldDescriptor field, ModuleDefinition module, SdkTypeIndex index)
	{
		if (field is FieldDefinition def && def.DeclaringModule == module)
		{
			return def;
		}

		IMemberRefParent? newParent = field.DeclaringType != null
			? RewriteTypeDescriptorToParent(field.DeclaringType, module, index)
			: null;

		FieldSignature? newSig = field.Signature != null
			? new FieldSignature(RewriteTypeSignature(field.Signature.FieldType, module, index))
			: null;

		return new MemberReference(newParent, field.Name, newSig);
	}

	private static MethodSignature RewriteMethodSignature(MethodSignature sig, ModuleDefinition module, SdkTypeIndex index)
	{
		TypeSignature ret = RewriteTypeSignature(sig.ReturnType, module, index);
		TypeSignature[] parms = sig.ParameterTypes.Select(p => RewriteTypeSignature(p, module, index)).ToArray();
		return new MethodSignature(sig.Attributes, ret, parms)
		{
			GenericParameterCount = sig.GenericParameterCount,
		};
	}

	private static ITypeDefOrRef RewriteTypeDescriptorToParent(ITypeDescriptor type, ModuleDefinition module, SdkTypeIndex index)
	{
		if (type is TypeSignature sig)
		{
			return RewriteTypeSignature(sig, module, index).ToTypeDefOrRef();
		}
		if (type is ITypeDefOrRef tdor)
		{
			return RewriteTypeDefOrRef(tdor, module, index);
		}
		return type.ToTypeDefOrRef();
	}

	private static TypeSignature RewriteTypeDefOrRefToSignature(ITypeDefOrRef type, ModuleDefinition module, SdkTypeIndex index)
	{
		if (type is TypeSpecification spec && spec.Signature != null)
		{
			return RewriteTypeSignature(spec.Signature, module, index);
		}
		if (IsSdkType(type, index))
		{
			return MapSdkTypeToCorLib(type, module, index);
		}
		return type.ToTypeSignature(index.RuntimeContext);
	}

	private static ITypeDefOrRef RewriteTypeDefOrRef(ITypeDefOrRef type, ModuleDefinition module, SdkTypeIndex index)
	{
		if (type is TypeSpecification spec && spec.Signature != null)
		{
			return RewriteTypeSignature(spec.Signature, module, index).ToTypeDefOrRef();
		}

		if (IsSdkType(type, index))
		{
			return MapSdkTypeToCorLib(type, module, index).Type;
		}

		return type;
	}

	private static TypeSignature RewriteTypeSignature(TypeSignature sig, ModuleDefinition module, SdkTypeIndex index)
	{
		switch (sig)
		{
			case TypeDefOrRefSignature tdor:
				return IsSdkType(tdor.Type, index)
					? MapSdkTypeToCorLib(tdor.Type, module, index)
					: tdor;

			case GenericInstanceTypeSignature git:
				if (IsSdkType(git.GenericType, index))
				{
					return module.CorLibTypeFactory.Object;
				}
				TypeSignature[] args = git.TypeArguments.Select(a => RewriteTypeSignature(a, module, index)).ToArray();
				return new GenericInstanceTypeSignature(git.GenericType, git.IsValueType, args);

			case SzArrayTypeSignature sz:
				return new SzArrayTypeSignature(RewriteTypeSignature(sz.BaseType, module, index));

			case ArrayTypeSignature arr:
				return new ArrayTypeSignature(RewriteTypeSignature(arr.BaseType, module, index), arr.Dimensions.ToArray());

			case ByReferenceTypeSignature byRef:
				return new ByReferenceTypeSignature(RewriteTypeSignature(byRef.BaseType, module, index));

			case PointerTypeSignature ptr:
				return new PointerTypeSignature(RewriteTypeSignature(ptr.BaseType, module, index));

			case PinnedTypeSignature pinned:
				return new PinnedTypeSignature(RewriteTypeSignature(pinned.BaseType, module, index));

			case CustomModifierTypeSignature mod:
				TypeSignature inner = RewriteTypeSignature(mod.BaseType, module, index);
				return ContainsSdkType(mod.ModifierType, index)
					? inner
					: new CustomModifierTypeSignature(mod.ModifierType, mod.IsRequired, inner);

			case FunctionPointerTypeSignature fp:
				return new FunctionPointerTypeSignature(RewriteMethodSignature(fp.Signature, module, index));

			default:
				return sig;
		}
	}

	private static CorLibTypeSignature MapSdkTypeToCorLib(ITypeDescriptor sdkType, ModuleDefinition module, SdkTypeIndex index)
	{
		string asmName = GetRootAssemblyName(sdkType);
		if (index.EnumUnderlyingTypes.TryGetValue((asmName, sdkType.FullName), out ElementType elemType))
		{
			return module.CorLibTypeFactory.FromElementType(elemType) ?? module.CorLibTypeFactory.Int32;
		}
		return module.CorLibTypeFactory.Object;
	}

	private static bool ContainsSdkType(ITypeDescriptor? type, SdkTypeIndex index)
	{
		if (type == null)
		{
			return false;
		}
		if (type is TypeSignature sig)
		{
			return TypeSignatureContainsSdk(sig, index);
		}
		if (type is TypeSpecification spec)
		{
			return spec.Signature != null && TypeSignatureContainsSdk(spec.Signature, index);
		}
		return IsSdkType(type, index);
	}

	private static bool TypeSignatureContainsSdk(TypeSignature? sig, SdkTypeIndex index)
	{
		return sig switch
		{
			null => false,
			TypeDefOrRefSignature tdor => IsSdkType(tdor.Type, index),
			GenericInstanceTypeSignature git => IsSdkType(git.GenericType, index)
				|| git.TypeArguments.Any(a => TypeSignatureContainsSdk(a, index)),
			TypeSpecificationSignature spec => TypeSignatureContainsSdk(spec.BaseType, index),
			FunctionPointerTypeSignature fp => TypeSignatureContainsSdk(fp.Signature.ReturnType, index)
				|| fp.Signature.ParameterTypes.Any(p => TypeSignatureContainsSdk(p, index)),
			_ => false,
		};
	}

	private static bool IsSdkType(ITypeDescriptor? type, SdkTypeIndex index)
	{
		if (type == null)
		{
			return false;
		}
		if (type is TypeSpecification spec)
		{
			return spec.Signature is GenericInstanceTypeSignature git && IsSdkType(git.GenericType, index);
		}
		if (type is GenericInstanceTypeSignature gitSig)
		{
			return IsSdkType(gitSig.GenericType, index);
		}
		if (type is TypeDefOrRefSignature tdorSig)
		{
			return IsSdkType(tdorSig.Type, index);
		}

		string asmName = GetRootAssemblyName(type);
		return asmName.Length > 0 && index.SdkAssemblyNames.Contains(asmName);
	}

	private static string GetRootAssemblyName(ITypeDescriptor type)
	{
		ITypeDescriptor current = type;
		int guard = 0;
		while (current.DeclaringType != null && guard++ < 16)
		{
			current = current.DeclaringType;
		}

		IResolutionScope? scope = current.Scope;
		guard = 0;
		while (scope is ITypeDescriptor declaring && guard++ < 16)
		{
			scope = declaring.Scope;
		}
		if (scope is ModuleDefinition mod)
		{
			return ThirdPartySdkFilter.CleanAssemblyName(mod.Assembly?.Name?.ToString() ?? mod.Name?.ToString());
		}
		return ThirdPartySdkFilter.CleanAssemblyName(scope?.Name?.ToString());
	}

	private static string BuildMethodSignatureKey(MethodDefinition method, string? overrideName = null)
	{
		string name = overrideName ?? method.Name?.ToString() ?? "";
		string parms = method.Signature != null
			? string.Join(",", method.Signature.ParameterTypes.Select(p => p.FullName))
			: "";
		return $"{name}`{method.GenericParameters.Count}({parms})";
	}
}
