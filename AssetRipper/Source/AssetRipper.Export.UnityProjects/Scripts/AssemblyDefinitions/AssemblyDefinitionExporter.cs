using AsmResolver.DotNet;
using AssetRipper.Import.Structure.Assembly;
using System.Text.Json;

namespace AssetRipper.Export.UnityProjects.Scripts.AssemblyDefinitions;

public static class AssemblyDefinitionExporter
{
	public static void Export(AssemblyDefinitionDetails details, FileSystem fileSystem, Dictionary<string, UnityGuid> referenceAssemblies, bool stripThirdPartySdks = false, IEnumerable<string>? metadataReferences = null)
	{
		string assetPath = fileSystem.Path.Join(details.OutputFolder, $"{details.AssemblyName}.asmdef");

		AssemblyDefinitionAsset asset = new AssemblyDefinitionAsset(details.AssemblyName);
		ModuleDefinition? module = details.Assembly?.ManifestModule;
		if (module is not null)
		{
			foreach (AssemblyReference reference in module.AssemblyReferences)
			{
				if (reference.Name is null || referenceAssemblies.ContainsKey(reference.Name))
				{
					continue;
				}
				if (stripThirdPartySdks && ThirdPartySdkFilter.IsSdkAssembly(reference.Name))
				{
					continue;
				}

				asset.References.Add(reference.Name);
			}
		}

		if (metadataReferences is not null)
		{
			foreach (string name in metadataReferences)
			{
				if (!asset.References.Contains(name, StringComparer.Ordinal))
					asset.References.Add(name);
			}
		}

		string assetData = JsonSerializer.Serialize(asset, AssemblyDefinitionSerializerContext.Default.AssemblyDefinitionAsset);
		fileSystem.File.WriteAllText(assetPath, assetData);
	}
}
