using AsmResolver.DotNet;
using AssetRipper.Import.Configuration;
using AssetRipper.Import.Logging;
using AssetRipper.Import.Structure.Platforms;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.InstructionSets;
using Cpp2IL.Core.OutputFormats;
using Cpp2IL.Core.ProcessingLayers;
using LibCpp2IL;
using Cpp2IlApi = Cpp2IL.Core.Cpp2IlApi;

namespace AssetRipper.Import.Structure.Assembly.Managers;

public sealed class IL2CppManager : BaseManager
{
	static IL2CppManager()
	{
		InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_32);
		InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_64);
		InstructionSetRegistry.RegisterInstructionSet<WasmInstructionSet>(DefaultInstructionSets.WASM);
		InstructionSetRegistry.RegisterInstructionSet<ArmV7InstructionSet>(DefaultInstructionSets.ARM_V7);
		bool useNewArm64 = Environment.GetEnvironmentVariable("CPP2IL_LEGACY_ARM64") == null;
		if (useNewArm64)
		{
			InstructionSetRegistry.RegisterInstructionSet<NewArmV8InstructionSet>(DefaultInstructionSets.ARM_V8);
		}
		else
		{
			InstructionSetRegistry.RegisterInstructionSet<Arm64InstructionSet>(DefaultInstructionSets.ARM_V8);
		}

		LibCpp2IlBinaryRegistry.RegisterBuiltInBinarySupport();
	}

	public static List<Cpp2IlProcessingLayer> DefaultProcessingLayers { get; } =
	[
		new AttributeAnalysisProcessingLayer(),
		new MethodOverrideNameFixer(),
	];

	public static AsmResolverDllOutputFormatDefault DefaultOutputFormat { get; } = new();

	public static List<Cpp2IlProcessingLayer>? RecoveryProcessingLayers { get; set; } =
	[
		new AttributeInjectorProcessingLayer(),
		new StableRenamingProcessingLayer(),
		new AttributeAnalysisProcessingLayer(),
		new MethodOverrideNameFixer(),
	];

	public static AsmResolverDllOutputFormat? RecoveryOutputFormat { get; set; } = new AsmResolverDllOutputFormatIlRecovery();

	public static void SetSkipSdkRecovery(bool skipSdkRecovery)
	{
		AsmResolverDllOutputFormatIlRecovery.SkipSdkRecovery = skipSdkRecovery
			&& Environment.GetEnvironmentVariable("CPP2IL_KEEP_SDK_IL") != "1";
	}

	public static event Action? ClearStaticState;

	private readonly Dictionary<string, string[]> metadataReferences = new(StringComparer.Ordinal);
	public IReadOnlyList<string> GetMetadataReferences(string assemblyName) =>
		metadataReferences.TryGetValue(assemblyName, out var references) ? references : [];

	public string? GameAssemblyPath { get; private set; }
	public string? UnityPlayerPath { get; private set; }
	public string? GameDataPath { get; private set; }
	public string? MetaDataPath { get; private set; }
	public UnityVersion UnityVersion { get; private set; }
	/// <summary>
	/// For when analysis is reimplimented in Cpp2IL.
	/// </summary>
	private readonly ScriptContentLevel contentLevel;

	public IL2CppManager(Action<string> requestAssemblyCallback, ScriptContentLevel level) : base(requestAssemblyCallback)
	{
		contentLevel = level;
	}

	public override ScriptingBackend ScriptingBackend => ScriptingBackend.IL2Cpp;

	public override void Initialize(PlatformGameStructure gameStructure)
	{
		string? gameDataPath = gameStructure.GameDataPath;
		if (string.IsNullOrWhiteSpace(gameDataPath))
		{
			throw new ArgumentException($"{nameof(gameStructure.GameDataPath)} cannot be null or whitespace.", nameof(gameStructure));
		}

		GameDataPath = gameDataPath;
		GameAssemblyPath = gameStructure.Il2CppGameAssemblyPath;
		UnityPlayerPath = gameStructure.UnityPlayerPath;
		MetaDataPath = gameStructure.Il2CppMetaDataPath;

		UnityVersion = gameStructure.Version ?? Cpp2IlApi.DetermineUnityVersion(UnityPlayerPath, GameDataPath);

		if (UnityVersion == default)
		{
			throw new Exception("Could not determine the unity version");
		}
		else
		{
			Logger.Info(LogCategory.Import, $"During Il2Cpp initialization, found Unity version: {UnityVersion}");
		}

		Logger.SendStatusChange("loading_step_parse_il2cpp_metadata");

		ClearStaticState?.Invoke();

		Cpp2IlApi.InitializeLibCpp2Il(GameAssemblyPath!, MetaDataPath!, UnityVersion, false);

		// When exporting a Unity project to recompile C# scripts across multiple assemblies,
		// avoid injecting duplicate Cpp2ILInjected attribute types (TokenAttribute, AddressAttribute,
		// FieldOffsetAttribute) into every assembly, which otherwise causes CS0433 duplicate type errors.
		if (contentLevel == ScriptContentLevel.Level3 &&
			Environment.GetEnvironmentVariable("CPP2IL_KEEP_INJECTED_ATTRS") != "1")
		{
			Cpp2IlApi.CurrentAppContext.PutExtraData("attr-injector-use-ez-diff", "1");
			Cpp2IlApi.CurrentAppContext.PutExtraData("attr-injector-drop-address", "1");
		}

		Logger.SendStatusChange("loading_step_generate_dummy_dll");

		List<Cpp2IlProcessingLayer> processingLayers = contentLevel == ScriptContentLevel.Level3
			? RecoveryProcessingLayers ?? DefaultProcessingLayers
			: DefaultProcessingLayers;

		foreach (Cpp2IlProcessingLayer cpp2IlProcessingLayer in processingLayers)
		{
			cpp2IlProcessingLayer.PreProcess(Cpp2IlApi.CurrentAppContext, processingLayers);
		}

		foreach (Cpp2IlProcessingLayer cpp2IlProcessingLayer in processingLayers)
		{
			cpp2IlProcessingLayer.Process(Cpp2IlApi.CurrentAppContext);
		}

		AsmResolverDllOutputFormat outputFormat = contentLevel == ScriptContentLevel.Level3
			? RecoveryOutputFormat ?? DefaultOutputFormat
			: DefaultOutputFormat;

		List<AssemblyDefinition> assemblies;
		try
		{
			var context = Cpp2IlApi.CurrentAppContext;
			assemblies = outputFormat.BuildAssemblies(context);
			metadataReferences.Clear();
			var metadata = context.Metadata;
			foreach (var assembly in context.Assemblies)
			{
				if (assembly.Definition is not { ReferencedAssemblyCount: > 0 } definition) continue;
				int start = definition.ReferencedAssemblyStart, count = definition.ReferencedAssemblyCount;
				if (start < 0 || start > metadata.referencedAssemblies.Length - count) continue;
				var names = new List<string>(count);
				foreach (int index in metadata.referencedAssemblies.AsSpan(start, count))
				{
					if ((uint)index < (uint)metadata.AssemblyDefinitions.Length)
						names.Add(metadata.AssemblyDefinitions[index].AssemblyName.Name);
				}
				metadataReferences[assembly.Name] = names.ToArray();
			}
		}
		finally
		{
			// Release Cpp2IL's ApplicationAnalysisContext and LibCpp2IL's raw binary/metadata buffers
			// immediately once AsmResolver AssemblyDefinitions are built, reclaiming hundreds of MB
			// before AssetRipper asset processing and script export run on memory-constrained servers.
			Cpp2IlApi.ResetInternalState();
			LibCpp2IlMain.Reset();
		}

		foreach (AssemblyDefinition assembly in assemblies)
		{
			Add(assembly);
		}

		GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
	}

	~IL2CppManager()
	{
		Dispose(false);
	}
}
