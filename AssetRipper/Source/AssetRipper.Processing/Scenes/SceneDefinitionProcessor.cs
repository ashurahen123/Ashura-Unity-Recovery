using AssetRipper.Assets;
using AssetRipper.Assets.Bundles;
using AssetRipper.Assets.Collections;
using AssetRipper.Assets.Generics;
using AssetRipper.Import.Logging;
using AssetRipper.Import.AssetCreation;
using AssetRipper.IO.Endian;
using AssetRipper.SourceGenerated;
using System.Buffers.Binary;
using System.Text;
using AssetRipper.IO.Files;
using AssetRipper.SourceGenerated.Classes.ClassID_1045;
using AssetRipper.SourceGenerated.Classes.ClassID_141;
using AssetRipper.SourceGenerated.Classes.ClassID_142;
using AssetRipper.SourceGenerated.Classes.ClassID_29;
using AssetRipper.SourceGenerated.Classes.ClassID_3;
using AssetRipper.SourceGenerated.Extensions;
using AssetRipper.SourceGenerated.Subclasses.AssetInfo;
using AssetRipper.SourceGenerated.Subclasses.Scene;
using System.Diagnostics;

namespace AssetRipper.Processing.Scenes;

public sealed class SceneDefinitionProcessor : IAssetProcessor
{
	public void Process(GameData gameData)
	{
		Logger.Info(LogCategory.Processing, "Creating Scene Definitions");
		IBuildSettings? buildSettings = null;
		UnreadableObject? unreadableSettings = null;
		HashSet<AssetCollection> sceneCollections = new();
		Dictionary<AssetCollection, string> scenePaths = new();
		Dictionary<AssetCollection, UnityGuid> sceneGuids = new();
		List<IAssetBundle> sceneAssetBundles = new();

		//Find the relevant assets in this single pass over all the assets.
		foreach (AssetCollection collection in gameData.GameBundle.FetchAssetCollections())
		{
			foreach (IUnityObjectBase asset in collection)
			{
				if (asset is ILevelGameManager)
				{
					sceneCollections.Add(collection);
					if (asset is IOcclusionCullingSettings sceneSettings && sceneSettings.Has_SceneGUID())
					{
						sceneGuids[collection] = sceneSettings.SceneGUID;
					}
				}
				else if (asset is IBuildSettings buildSettings1)
				{
					buildSettings = buildSettings1;
				}
				else if (asset is UnreadableObject raw && raw.ClassID == (int)ClassIDType.BuildSettings)
				{
					unreadableSettings = raw;
				}
				else if (asset is IAssetBundle assetBundle && assetBundle.IsStreamedSceneAssetBundle)
				{
					sceneAssetBundles.Add(assetBundle);
				}
			}
		}

		// Some player versions append vendor-specific settings after the scene list.
		// Use only the validated list for scene processing. Preserve the original raw asset.
		if (buildSettings is null && unreadableSettings is not null)
		{
			buildSettings = ReadSceneList(unreadableSettings);
		}

		//Currently, these paths are treated as lower precedent than paths defined in asset bundles, but they should never conflict.
		foreach (AssetCollection sceneCollection in sceneCollections)
		{
			if (SceneHelpers.TryGetScenePath(sceneCollection, buildSettings, out string? scenePath))
			{
				scenePaths[sceneCollection] = scenePath;
			}
		}

		//Extract scene paths from asset bundles.
		foreach (IAssetBundle assetBundleAsset in sceneAssetBundles)
		{
			Bundle bundle = assetBundleAsset.Collection.Bundle;
			if (bundle is not SerializedBundle)
			{
				Logger.Log(LogType.Warning, LogCategory.Processing, $"Scene name recovery is not supported for bundles of type {bundle.GetType().Name}");
			}
			else if (assetBundleAsset.Has_SceneHashes() && assetBundleAsset.SceneHashes.Count > 0)
			{
				foreach ((Utf8String scenePath, Utf8String collectionName) in assetBundleAsset.SceneHashes)
				{
					string path = Path.ChangeExtension(scenePath, null);
					path = OriginalPathHelper.EnsurePathNotRooted(path);
					path = OriginalPathHelper.EnsureStartsWithAssets(path);

					string name = SpecialFileNames.FixFileIdentifier(collectionName);

					AssetCollection sceneCollection = bundle.Collections.First(collection => collection.Name == name);
					sceneCollections.Add(sceneCollection);//Just to be safe
					scenePaths[sceneCollection] = path;
				}
			}
			else
			{
				int startingIndex = 0;
				foreach (AccessPairBase<Utf8String, IAssetInfo> pair in assetBundleAsset.Container)
				{
					Debug.Assert(pair.Value.Asset.IsNull(), "Scene pointer is not null");

					string path = Path.ChangeExtension(pair.Key.String, null);
					path = OriginalPathHelper.EnsurePathNotRooted(path);
					path = OriginalPathHelper.EnsureStartsWithAssets(path);
					int index = IndexOf(bundle.Collections, sceneCollections, startingIndex);
					if (index < 0)
					{
						throw new Exception($"Scene collection not found in {bundle.Name} at or after index {startingIndex}");
					}

					AssetCollection sceneCollection = bundle.Collections[index];
					sceneCollections.Add(sceneCollection);//Just to be safe
					scenePaths[sceneCollection] = path;
					startingIndex = index + 1;
				}
			}
		}

		//Make the scene definitions
		List<SceneDefinition> sceneDefinitions = new();
		foreach (AssetCollection sceneCollection in sceneCollections)
		{
			SceneDefinition sceneDefinition;
			UnityGuid guid = sceneGuids.TryGetValue(sceneCollection, out UnityGuid sceneGuid) ? sceneGuid : default;
			if (scenePaths.TryGetValue(sceneCollection, out string? path))
			{
				sceneDefinition = SceneDefinition.FromPath(path, guid);
			}
			else
			{
				sceneDefinition = SceneDefinition.FromName(sceneCollection.Name, guid);
			}
			sceneDefinition.AddCollection(sceneCollection);
			sceneDefinitions.Add(sceneDefinition);
		}

		//Generate settings for the project
		{
			ProcessedAssetCollection processedCollection = gameData.AddNewProcessedCollection("Generated Settings");

			if (buildSettings is not null)
			{
				IEditorBuildSettings editorBuildSettings = processedCollection.CreateEditorBuildSettings();
				{
					int numScenes = buildSettings.Scenes.Count;
					editorBuildSettings.Scenes.Capacity = numScenes;
					for (int i = 0; i < numScenes; i++)
					{
						IScene scene = editorBuildSettings.Scenes.AddNew();
						scene.Enabled = true;
						scene.Path = buildSettings.Scenes[i];
						//Guid gets handled later.
					}
				}
			}

			//EditorSettings
			//Is this the best place to create this? It doesn't have anything to do with scenes.
			processedCollection.CreateEditorSettings()
				.SetToDefaults();
		}
	}

	private static IBuildSettings? ReadSceneList(UnreadableObject raw)
	{
		if (raw.Collection.Version.Major != 2022 || raw.RawData.Length < 4 ||
			AssetFactory.CreateSerialized(raw.AssetInfo, raw.Collection.Version) is not IBuildSettings settings)
		{
			return null;
		}

		bool little = raw.Collection.EndianType == EndianType.LittleEndian;
		int ReadInt(int offset) => little
			? BinaryPrimitives.ReadInt32LittleEndian(raw.RawData.AsSpan(offset))
			: BinaryPrimitives.ReadInt32BigEndian(raw.RawData.AsSpan(offset));
		int count = ReadInt(0);
		if (count <= 0 || count > (raw.RawData.Length - 4) / 8)
		{
			return null;
		}
		int position = 4;
		UTF8Encoding utf8 = new(false, true);
		for (int i = 0; i < count; i++)
		{
			if (position > raw.RawData.Length - 4) return null;
			int length = ReadInt(position);
			position += 4;
			if (length <= 0 || length > raw.RawData.Length - position) return null;
			string path;
			try { path = utf8.GetString(raw.RawData, position, length); }
			catch (DecoderFallbackException) { return null; }
			if (!path.StartsWith("Assets/", StringComparison.Ordinal) ||
				!path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ||
				path.Any(char.IsControl) || path.Contains('\\') || path.Split('/').Any(part => part is "" or "." or ".."))
			{
				return null;
			}
			settings.Scenes.Add(path);
			position += length;
			int padding = (-position) & 3;
			if (padding > raw.RawData.Length - position) return null;
			position += padding;
		}
		Logger.Info(LogCategory.Processing, $"Recovered {count} build scene paths from {raw.Collection.Name}.");
		return settings;
	}

	private static int IndexOf(IReadOnlyList<AssetCollection> list, HashSet<AssetCollection> containingSet, int startingIndex)
	{
		for (int i = startingIndex; i < list.Count; i++)
		{
			if (containingSet.Contains(list[i]))
			{
				return i;
			}
		}
		return -1;
	}
}
