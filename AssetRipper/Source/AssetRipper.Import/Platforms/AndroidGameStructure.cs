using AssetRipper.Import.Structure.Assembly;
using AssetRipper.Import.Structure.Platforms;
using AssetRipper.IO.Files;

namespace AssetRipper.Import.Platforms;

internal sealed class AndroidGameStructure : PlatformGameStructure
{
	public AndroidGameStructure(string rootPath, FileSystem fileSystem) : this(rootPath, null, fileSystem)
	{
	}

	public AndroidGameStructure(string rootPath, string? obbPath, FileSystem fileSystem) : base(rootPath, fileSystem)
	{
		if (!TryFindAndroidLayout(rootPath, fileSystem, out string? assetsRootPath, out string? apkDataPath, out string? libPath))
		{
			throw new Exception($"Data directory hasn't been found");
		}
		List<string> dataPaths = [apkDataPath];
		m_assetsRootPath = assetsRootPath;

		GameDataPath = apkDataPath;
		string streamingAssetsPath = FileSystem.Path.Join(assetsRootPath, StreamingName);
		StreamingAssetsPath = FileSystem.Directory.Exists(streamingAssetsPath) ? streamingAssetsPath : null;
		ResourcesPath = FileSystem.Path.Join(GameDataPath, ResourcesName);
		ManagedPath = FileSystem.Path.Join(GameDataPath, ManagedName);
		LibPath = libPath ?? FileSystem.Path.Join(RootPath, LibName);
		Il2CppGameAssemblyPath = GetIl2CppGameAssemblyPath(LibPath) ?? FindIl2CppBinaryInProject(RootPath);
		Il2CppMetaDataPath = GetGlobalMetadataPath(ManagedPath, GameDataPath, assetsRootPath);
		UnityPlayerPath = GetAndroidUnityAssemblyPath(LibPath);
		Version = GetUnityVersionFromDataDirectory(GameDataPath);

		if (HasIl2CppFiles())
		{
			Backend = ScriptingBackend.IL2Cpp;
		}
		else if (IsMono(ManagedPath))
		{
			Backend = ScriptingBackend.Mono;
		}
		else
		{
			Backend = ScriptingBackend.Unknown;
		}

		if (!string.IsNullOrEmpty(obbPath))
		{
			m_obbRoot = obbPath;
			if (!FileSystem.Directory.Exists(obbPath))
			{
				throw new Exception($"Obb directory '{obbPath}' doesn't exist");
			}

			string obbDataPath = FileSystem.Path.Join(obbPath, AssetName, BinName, DataFolderName);
			if (!FileSystem.Directory.Exists(obbDataPath))
			{
				throw new Exception($"Obb data directory '{obbDataPath}' wasn't found");
			}
			dataPaths.Add(obbDataPath);
		}
		DataPaths = dataPaths.ToArray();
	}

	public override void CollectFiles(bool skipStreamingAssets)
	{
		base.CollectFiles(skipStreamingAssets);
		CollectApkAssetBundles();
	}

	public static bool IsAndroidStructure(string path, FileSystem fileSystem)
	{
		if (!fileSystem.Directory.Exists(path))
		{
			return false;
		}

		int match = GetRootAndroidDirectoryMatch(path, fileSystem);
		if (match > 8)
		{
			string dataPath = fileSystem.Path.Join(path, AssetName, BinName, DataFolderName);
			if (fileSystem.Directory.Exists(dataPath))
			{
				return true;
			}
		}

		return TryFindAndroidLayout(path, fileSystem, out _, out _, out _);
	}

	public static bool IsAndroidObbStructure(string path, FileSystem fileSystem)
	{
		if (!fileSystem.Directory.Exists(path))
		{
			return false;
		}

		int match = GetRootAndroidDirectoryMatch(path, fileSystem);
		if (match != 8)
		{
			return false;
		}

		string dataPath = fileSystem.Path.Join(path, AssetName, BinName, DataFolderName);

		return fileSystem.Directory.Exists(dataPath);
	}

	private static bool TryFindAndroidLayout(
		string rootPath,
		FileSystem fileSystem,
		[NotNullWhen(true)] out string? assetsRootPath,
		[NotNullWhen(true)] out string? apkDataPath,
		out string? libPath)
	{
		assetsRootPath = null;
		apkDataPath = null;
		libPath = null;

		// 1. Standard APK / AAB (base/assets/bin/Data or assets/bin/Data)
		string[] candidateAssetRoots =
		[
			fileSystem.Path.Join(rootPath, AssetName),
			fileSystem.Path.Join(rootPath, "base", AssetName),
			fileSystem.Path.Join(rootPath, "unityLibrary", "src", "main", AssetName),
			fileSystem.Path.Join(rootPath, "app", "src", "main", AssetName),
			fileSystem.Path.Join(rootPath, "src", "main", AssetName),
			rootPath,
		];

		foreach (string candidateAssets in candidateAssetRoots)
		{
			string candidateData = fileSystem.Path.Join(candidateAssets, BinName, DataFolderName);
			if (fileSystem.Directory.Exists(candidateData))
			{
				assetsRootPath = candidateAssets;
				apkDataPath = candidateData;
				break;
			}
		}

		// 2. Direct bin/Data or Android Studio submodule search (1 level deep)
		if (apkDataPath == null)
		{
			string directBinData = fileSystem.Path.Join(rootPath, BinName, DataFolderName);
			if (fileSystem.Directory.Exists(directBinData))
			{
				assetsRootPath = rootPath;
				apkDataPath = directBinData;
			}
			else
			{
				foreach (string subDir in fileSystem.Directory.EnumerateDirectories(rootPath))
				{
					string moduleAssets = fileSystem.Path.Join(subDir, "src", "main", AssetName);
					string moduleData = fileSystem.Path.Join(moduleAssets, BinName, DataFolderName);
					if (fileSystem.Directory.Exists(moduleData))
					{
						assetsRootPath = moduleAssets;
						apkDataPath = moduleData;
						break;
					}

					string splitApkAssets = fileSystem.Path.Join(subDir, AssetName);
					string splitApkData = fileSystem.Path.Join(splitApkAssets, BinName, DataFolderName);
					if (fileSystem.Directory.Exists(splitApkData))
					{
						assetsRootPath = splitApkAssets;
						apkDataPath = splitApkData;
						break;
					}
				}
			}
		}

		if (apkDataPath == null || assetsRootPath == null)
		{
			return false;
		}

		// Resolve native library directory (lib / jniLibs / build intermediates)
		string? moduleRoot = fileSystem.Path.GetDirectoryName(assetsRootPath);
		if (moduleRoot != null && fileSystem.Path.GetFileName(moduleRoot) == "main")
		{
			string jniLibs = fileSystem.Path.Join(moduleRoot, JniLibsName);
			if (fileSystem.Directory.Exists(jniLibs))
			{
				libPath = jniLibs;
			}
		}

		if (libPath == null)
		{
			string[] candidateLibDirs =
			[
				fileSystem.Path.Join(rootPath, LibName),
				fileSystem.Path.Join(rootPath, JniLibsName),
				fileSystem.Path.Join(rootPath, "base", LibName),
				fileSystem.Path.Join(rootPath, "unityLibrary", "src", "main", JniLibsName),
				fileSystem.Path.Join(rootPath, "unityLibrary", "libs"),
				fileSystem.Path.Join(rootPath, "app", "src", "main", JniLibsName),
				fileSystem.Path.Join(rootPath, "app", "libs"),
				fileSystem.Path.Join(rootPath, "src", "main", JniLibsName),
				fileSystem.Path.Join(rootPath, "libs"),
			];

			foreach (string candidateLib in candidateLibDirs)
			{
				if (fileSystem.Directory.Exists(candidateLib) &&
					fileSystem.Directory.EnumerateFiles(candidateLib, "*.so", SearchOption.AllDirectories).Any())
				{
					libPath = candidateLib;
					break;
				}
			}
		}

		if (libPath == null)
		{
			// Check sibling directories (e.g. split config.arm64_v8a extracted alongside base, or Gradle submodules)
			foreach (string subDir in fileSystem.Directory.EnumerateDirectories(rootPath))
			{
				string subLib = fileSystem.Path.Join(subDir, LibName);
				if (fileSystem.Directory.Exists(subLib) &&
					fileSystem.Directory.EnumerateFiles(subLib, "*.so", SearchOption.AllDirectories).Any())
				{
					libPath = subLib;
					break;
				}

				string subJniLibs = fileSystem.Path.Join(subDir, "src", "main", JniLibsName);
				if (fileSystem.Directory.Exists(subJniLibs) &&
					fileSystem.Directory.EnumerateFiles(subJniLibs, "*.so", SearchOption.AllDirectories).Any())
				{
					libPath = subJniLibs;
					break;
				}
			}
		}

		return libPath != null ||
			fileSystem.Directory.Exists(fileSystem.Path.Join(apkDataPath, ManagedName)) ||
			fileSystem.File.Exists(fileSystem.Path.Join(apkDataPath, GlobalGameManagersName)) ||
			fileSystem.File.Exists(fileSystem.Path.Join(apkDataPath, DataBundleName));
	}

	private static int GetRootAndroidDirectoryMatch(string directory, FileSystem fileSystem)
	{
		int matches = 0;
		foreach (string subDirectory in fileSystem.Directory.EnumerateDirectories(directory))
		{
			switch (fileSystem.Path.GetFileName(subDirectory))
			{
				case AssetName:
					matches |= 8;
					break;

				case MetaName:
					matches |= 4;
					break;

				case LibName:
				case JniLibsName:
					matches |= 2;
					break;
			}
		}
		return matches;
	}

	private void CollectApkAssetBundles()
	{
		string assetPath = m_assetsRootPath ?? FileSystem.Path.Join(RootPath, AssetName);
		if (!FileSystem.Directory.Exists(assetPath))
		{
			return;
		}

		CollectAssetBundles(assetPath);
		foreach (string subDirectory in FileSystem.Directory.EnumerateDirectories(assetPath))
		{
			if (FileSystem.Path.GetFileName(subDirectory) == BinName)
			{
				continue;
			}
			CollectAssetBundlesRecursively(subDirectory);
		}
	}

	public bool TrySupplementIl2CppFiles(string candidateDirectory)
	{
		if (string.IsNullOrEmpty(candidateDirectory) || !FileSystem.Directory.Exists(candidateDirectory))
		{
			return false;
		}

		string? binary = FindIl2CppBinaryInProject(candidateDirectory);
		if (binary == null)
		{
			return false;
		}

		Il2CppGameAssemblyPath = binary;
		LibPath = FileSystem.Path.GetDirectoryName(binary) ?? LibPath;
		UnityPlayerPath ??= GetAndroidUnityAssemblyPath(candidateDirectory);
		if (HasIl2CppFiles())
		{
			Backend = ScriptingBackend.IL2Cpp;
			return true;
		}

		return false;
	}

	private string? GetIl2CppGameAssemblyPath(string libDirectory)
	{
		if (string.IsNullOrEmpty(libDirectory) || !FileSystem.Directory.Exists(libDirectory))
		{
			return null;
		}

		List<string> candidates = FileSystem.Directory.EnumerateFiles(libDirectory, Il2CppGameAssemblyName, SearchOption.AllDirectories).ToList();
		return SelectBestAbiBinary(candidates);
	}

	private string? FindIl2CppBinaryInProject(string? rootDirectory)
	{
		if (string.IsNullOrEmpty(rootDirectory) || !FileSystem.Directory.Exists(rootDirectory))
		{
			return null;
		}

		List<string> candidates = FileSystem.Directory.EnumerateFiles(rootDirectory, Il2CppGameAssemblyName, SearchOption.AllDirectories).ToList();
		return SelectBestAbiBinary(candidates);
	}

	private static string? SelectBestAbiBinary(List<string> candidates)
	{
		if (candidates.Count == 0)
		{
			return null;
		}
		if (candidates.Count == 1)
		{
			return candidates[0];
		}

		// Prefer arm64-v8a first as it has the highest decompilation accuracy and unstripped 64-bit layout,
		// then x86_64, then armeabi-v7a, then x86.
		string[] preferredAbis = ["arm64-v8a", "x86_64", "armeabi-v7a", "x86"];
		foreach (string abi in preferredAbis)
		{
			string? match = candidates.FirstOrDefault(p =>
				p.Contains(abi, StringComparison.OrdinalIgnoreCase));
			if (match != null)
			{
				return match;
			}
		}

		return candidates[0];
	}

	private string GetGlobalMetadataPath(string managedPath, string gameDataPath, string assetsRootPath)
	{
		string defaultPath = FileSystem.Path.Join(managedPath, MetadataName, DefaultGlobalMetadataName);
		if (FileSystem.File.Exists(defaultPath))
		{
			return defaultPath;
		}

		string[] fallbacks =
		[
			FileSystem.Path.Join(gameDataPath, MetadataName, DefaultGlobalMetadataName),
			FileSystem.Path.Join(gameDataPath, "il2cpp_data", MetadataName, DefaultGlobalMetadataName),
			FileSystem.Path.Join(assetsRootPath, MetadataName, DefaultGlobalMetadataName),
		];

		foreach (string fallback in fallbacks)
		{
			if (FileSystem.File.Exists(fallback))
			{
				return fallback;
			}
		}

		return defaultPath;
	}

	private string? GetAndroidUnityAssemblyPath(string libDirectory)
	{
		if (string.IsNullOrEmpty(libDirectory) || !FileSystem.Directory.Exists(libDirectory))
		{
			return null;
		}

		List<string> candidates = FileSystem.Directory.EnumerateFiles(libDirectory, AndroidUnityAssemblyName, SearchOption.AllDirectories).ToList();
		return SelectBestAbiBinary(candidates);
	}

	private bool IsMono(string managedDirectory)
	{
		if (string.IsNullOrEmpty(managedDirectory) || !FileSystem.Directory.Exists(managedDirectory))
		{
			return false;
		}

		return FileSystem.Directory.EnumerateFiles(managedDirectory, "*.dll").Any();
	}

	public string LibPath { get; private set; }

	private const string AssetName = "assets";
	private const string JniLibsName = "jniLibs";
	private const string MetaName = "META-INF";
	private const string BinName = "bin";
	private const string Il2CppGameAssemblyName = "libil2cpp.so";
	private const string AndroidUnityAssemblyName = "libunity.so";

	private readonly string? m_assetsRootPath;
	private readonly string? m_obbRoot;
}
