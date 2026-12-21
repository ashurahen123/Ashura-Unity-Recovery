using AssetRipper.Assets.Bundles;
using AssetRipper.Assets.IO;
using AssetRipper.Import.Structure.Platforms;
using AssetRipper.IO.Files;

namespace AssetRipper.Import.Structure;

internal sealed partial record class GameInitializer : DefaultGameInitializer
{
	public UnityVersion TargetVersion { get; }
	private UnityVersion EngineResourceVersion { get; }

	public GameInitializer(PlatformGameStructure? platformStructure, PlatformGameStructure? mixedStructure, FileSystem fileSystem, UnityVersion defaultVersion, UnityVersion targetVersion, UnityVersion playerVersion)
		: base(new StructureDependencyProvider(platformStructure, mixedStructure, fileSystem), new CustomResourceProvider(platformStructure, mixedStructure, fileSystem), defaultVersion)
	{
		TargetVersion = targetVersion;
		EngineResourceVersion = targetVersion == default ? playerVersion : targetVersion;
	}

	public override void OnPathsLoaded(GameBundle gameBundle, AssetFactoryBase assetFactory)
	{
		EngineResourceInjector.InjectEngineFilesIfNecessary(gameBundle, EngineResourceVersion);
	}

	public override void OnDependenciesInitialized(GameBundle gameBundle, AssetFactoryBase assetFactory)
	{
		if (TargetVersion != default)
		{
			VersionChanger.ChangeVersions(gameBundle.FetchAssetCollections(), TargetVersion);
		}
	}
}
