using AssetRipper.Assets;
using AssetRipper.Assets.Collections;
using AssetRipper.Import.Logging;
using AssetRipper.Import.Structure.Assembly;
using AssetRipper.Processing.Prefabs;
using AssetRipper.SourceGenerated.Classes.ClassID_1;
using AssetRipper.SourceGenerated.Classes.ClassID_114;
using AssetRipper.SourceGenerated.Classes.ClassID_115;
using AssetRipper.SourceGenerated.Extensions;

namespace AssetRipper.Processing.Assemblies;

/// <summary>
/// Removes third-party SDK <see cref="IMonoBehaviour"/> components from scenes/prefabs,
/// removes standalone SDK ScriptableObject assets (e.g. AdjustSettings, AppLovinSettings),
/// and hides SDK <see cref="IMonoScript"/> assets so exported Unity projects have zero
/// "Missing (Mono Script)" references after SDK assemblies are stripped.
/// </summary>
public sealed class SdkAssetCleanupProcessor : IAssetProcessor
{
	public void Process(GameData gameData)
	{
		if (!ThirdPartySdkFilter.IsStrippingEnabledByEnvironment)
		{
			return;
		}

		List<IMonoBehaviour> sdkComponents = [];
		List<IMonoBehaviour> sdkScriptableObjects = [];
		List<IMonoScript> sdkScripts = [];

		foreach (IUnityObjectBase asset in gameData.GameBundle.FetchAssets())
		{
			switch (asset)
			{
				case IMonoBehaviour mb when mb.TryGetScript(out IMonoScript? script)
					&& ThirdPartySdkFilter.IsSdkAssembly(script.GetAssemblyNameFixed()):
					if (mb.IsComponentOnGameObject())
					{
						sdkComponents.Add(mb);
					}
					else
					{
						sdkScriptableObjects.Add(mb);
					}
					break;

				case IMonoScript monoScript when ThirdPartySdkFilter.IsSdkAssembly(monoScript.GetAssemblyNameFixed()):
					sdkScripts.Add(monoScript);
					break;
			}
		}

		if (sdkComponents.Count == 0 && sdkScriptableObjects.Count == 0 && sdkScripts.Count == 0)
		{
			return;
		}

		ProcessedAssetCollection collection = gameData.AddNewProcessedCollection("Stripped SDK Assets");
		DeletedAssetsInformation deletedInfo = collection.CreateAsset(-1, static info => new DeletedAssetsInformation(info));

		foreach (IMonoBehaviour mb in sdkComponents)
		{
			IGameObject? go = mb.GameObjectP;
			if (go is not null)
			{
				for (int i = go.Components.Count - 1; i >= 0; i--)
				{
					if (ReferenceEquals(go.Components[i].Component.TryGetAsset(go.Collection), mb))
					{
						go.Components.RemoveAt(i);
					}
				}

				if (go.MainAsset is GameObjectHierarchyObject hierarchy)
				{
					hierarchy.Components.Remove(mb);
					hierarchy.HiddenAssets.Add(mb);
				}
			}

			mb.MainAsset = deletedInfo;
			deletedInfo.DeletedAssets.Add(mb);
		}

		foreach (IMonoBehaviour so in sdkScriptableObjects)
		{
			so.MainAsset = deletedInfo;
			deletedInfo.DeletedAssets.Add(so);
		}

		foreach (IMonoScript script in sdkScripts)
		{
			script.MainAsset = deletedInfo;
			deletedInfo.DeletedAssets.Add(script);
		}

		Logger.Info(
			LogCategory.Processing,
			$"Cleaned up SDK asset references: {sdkComponents.Count} scene/prefab component(s), {sdkScriptableObjects.Count} ScriptableObject(s), {sdkScripts.Count} MonoScript(s).");
	}
}
