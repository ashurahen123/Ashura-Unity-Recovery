using AsmResolver;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Builder;
using AssetRipper.Export.Scripts;
using AssetRipper.Import.Configuration;
using AssetRipper.Import.Logging;
using AssetRipper.Import.Structure.Assembly;
using AssetRipper.Import.Structure.Assembly.Managers;
using ICSharpCode.Decompiler.CSharp;

namespace AssetRipper.Export.UnityProjects.Scripts;

internal class ScriptDecompiler
{
	private readonly IAssemblyManager assemblyManager;
	private readonly ILSpyAssemblyResolver assemblyResolver;
	private Dictionary<string, byte[]>? cachedReferenceBytesByName;
	private static readonly bool EnableRoslynSafeFix = Environment.GetEnvironmentVariable("ASHURA_ROSLYN_SAFE_FIX") != "0";
	public LanguageVersion LanguageVersion { get; set; } = LanguageVersion.CSharp7_3;
	public ScriptContentLevel ScriptContentLevel { get; set; } = ScriptContentLevel.Level2;
	public ScriptingBackend ScriptingBackend { get; set; } = ScriptingBackend.Unknown;
	public bool FullyQualifiedTypeNames { get; set; } = false;
	public bool StripThirdPartySdks { get; set; } = true;

	public ScriptDecompiler(IAssemblyManager assemblyManager) : this(assemblyManager, new ILSpyAssemblyResolver(assemblyManager), assemblyManager.ScriptingBackend) { }
	private ScriptDecompiler(IAssemblyManager assemblyManager, ILSpyAssemblyResolver assemblyResolver, ScriptingBackend scriptingBackend)
	{
		this.assemblyManager = assemblyManager;
		this.assemblyResolver = assemblyResolver;
		ScriptingBackend = scriptingBackend;
	}

	private Dictionary<string, byte[]> GetReferenceAssemblyMap()
	{
		if (cachedReferenceBytesByName != null)
		{
			return cachedReferenceBytesByName;
		}

		cachedReferenceBytesByName = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
		foreach (AssemblyDefinition asm in assemblyManager.GetAssemblies())
		{
			if (asm.ManifestModule == null)
			{
				continue;
			}
			if (StripThirdPartySdks && ThirdPartySdkFilter.IsSdkAssembly(asm.Name))
			{
				continue;
			}
			try
			{
				string key = asm.Name?.ToString() ?? Guid.NewGuid().ToString("N");
				cachedReferenceBytesByName[key] = WriteModuleBytesSafely(asm.ManifestModule);
			}
			catch
			{
			}
		}
		return cachedReferenceBytesByName;
	}

	private static byte[] WriteModuleBytesSafely(ModuleDefinition module)
	{
		try
		{
			using MemoryStream ms = new();
			module.Write(ms);
			return ms.ToArray();
		}
		catch
		{
			foreach (TypeDefinition type in module.GetAllTypes())
			{
				foreach (MethodDefinition method in type.Methods)
				{
					if (method.CilMethodBody is { } body)
					{
						body.ComputeMaxStackOnBuild = false;
						body.VerifyLabelsOnBuild = false;
					}
				}
			}
			using MemoryStream ms = new();
			module.Write(ms, new ManagedPEImageBuilder(EmptyErrorListener.Instance));
			return ms.ToArray();
		}
	}

	private static string SanitizeRelativeScriptPath(string relativePath)
	{
		if (string.IsNullOrWhiteSpace(relativePath))
		{
			return "Generated.cs";
		}

		string[] parts = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
		for (int i = 0; i < parts.Length; i++)
		{
			string seg = parts[i];
			char[] chars = seg.ToCharArray();
			bool changed = false;
			for (int j = 0; j < chars.Length; j++)
			{
				char c = chars[j];
				if (c is '<' or '>' or ':' or '"' or '|' or '?' or '*' || c < 32)
				{
					chars[j] = '_';
					changed = true;
				}
			}
			if (changed)
			{
				parts[i] = new string(chars);
			}
		}
		return string.Join(Path.DirectorySeparatorChar, parts);
	}

	private List<byte[]> GetReferenceAssemblyBytes(string? excludeAssemblyName = null)
	{
		var map = GetReferenceAssemblyMap();
		if (string.IsNullOrEmpty(excludeAssemblyName))
		{
			return [.. map.Values];
		}

		var result = new List<byte[]>(map.Count);
		foreach (var kv in map)
		{
			if (!string.Equals(kv.Key, excludeAssemblyName, StringComparison.OrdinalIgnoreCase))
			{
				result.Add(kv.Value);
			}
		}
		return result;
	}

	public void DecompileWholeProject(AssemblyDefinition assembly, string outputFolder, FileSystem fileSystem)
	{
		// Serialize the (Cpp2IL-produced) AsmResolver assembly to bytes, then decompile it
		// with our NetSpy engine instead of ILSpy. NetSpy is isolated in NetSpyAdapter so its
		// ICSharpCode.Decompiler namespace does not clash with AssetRipper's modern ILSpy.
		byte[] bytes = WriteModuleBytesSafely(assembly.ManifestModule!);

		try
		{
			string asmName = assembly.Name?.ToString() ?? "DecompiledAssembly";
			var collectedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

			NetSpyAdapter.NetSpyDecompiler.DecompileAssembly(bytes, (relativePath, code) =>
			{
				if (relativePath.EndsWith("UnitySourceGeneratedAssemblyMonoScriptTypes_v1.cs", StringComparison.Ordinal))
				{
					return;
				}
				collectedFiles[relativePath] = code;
			}, null, GetReferenceAssemblyBytes());

			// 还原重建的 [assembly: InternalsVisibleTo(...)]，使多程序集玩法库（如 Mirror <-> Mirror.Components / Mirror.Transports）
			// 在 Unity 工程与 Roslyn 全工程编译下均能合法访问跨程序集 internal 成员。
			var ivtFriends = new List<string>();
			foreach (var ca in assembly.CustomAttributes)
			{
				if (ca.Constructor?.DeclaringType?.FullName == "System.Runtime.CompilerServices.InternalsVisibleToAttribute"
					&& ca.Signature?.FixedArguments.Count == 1
					&& ca.Signature.FixedArguments[0].Element?.ToString() is string friend
					&& !string.IsNullOrWhiteSpace(friend)
					&& !ivtFriends.Contains(friend, StringComparer.OrdinalIgnoreCase))
				{
					ivtFriends.Add(friend);
				}
			}
			if (ivtFriends.Count > 0)
			{
				var sb = new System.Text.StringBuilder();
				sb.AppendLine("using System.Runtime.CompilerServices;");
				sb.AppendLine();
				foreach (string friend in ivtFriends)
				{
					sb.Append("[assembly: InternalsVisibleTo(\"").Append(friend.Replace("\\", "\\\\").Replace("\"", "\\\"")).AppendLine("\")]");
				}
				collectedFiles["Properties/AssemblyInfo.cs"] = sb.ToString();
			}

			// 严格保语义 Roslyn 安全编译修正：针对当前程序集全量源码联合编译（排除自身 DLL 避免同名阴影冲突），
			// 仅执行 100% 语义等价的合法化修正（合法显式强转、override 可见性对齐、CS0206 属性 ref 提升、未初始化变量等），绝不降还原度。
			if (EnableRoslynSafeFix && collectedFiles.Count > 0)
			{
				try
				{
					var otherRefs = GetReferenceAssemblyBytes(excludeAssemblyName: asmName);
					var report = NetSpyAdapter.RoslynSafeCompileFixer.FixFilesWithAssemblyBytes(
						collectedFiles, otherRefs, maxRounds: 4, assemblyName: asmName);
					if (report.TotalFixesApplied > 0)
					{
						Logger.Info(LogCategory.Export,
							$"[RoslynSafeFix] {asmName}: applied {report.TotalFixesApplied} semantics-preserving fixes across {report.RoundsRun} round(s) (errors {report.ErrorsBefore} -> {report.ErrorsAfter})");
					}
				}
				catch (Exception fixEx)
				{
					Logger.Warning(LogCategory.Export, $"[RoslynSafeFix] Skipped for {asmName}: {fixEx.Message}");
				}
			}

			foreach (var kv in collectedFiles)
			{
				string safeRel = SanitizeRelativeScriptPath(kv.Key);
				string fullPath = fileSystem.Path.Join(outputFolder, safeRel);
				string? dir = fileSystem.Path.GetDirectoryName(fullPath);
				if (!string.IsNullOrEmpty(dir))
				{
					fileSystem.Directory.Create(dir);
				}
				fileSystem.File.WriteAllText(fullPath, kv.Value);
			}
		}
		catch (Exception exception)
		{
			Logger.Error(exception);
		}
	}
}
