using AssetRipper.Assets;
using AssetRipper.SourceGenerated.Classes.ClassID_48;
using AssetRipper.SourceGenerated.Extensions;
using AssetRipper.SourceGenerated.Extensions.Enums.Shader.SerializedShader;
using AssetRipper.SourceGenerated.Subclasses.SerializedPass;
using AssetRipper.SourceGenerated.Subclasses.SerializedProperties;
using AssetRipper.SourceGenerated.Subclasses.SerializedProperty;
using AssetRipper.SourceGenerated.Subclasses.SerializedShader;
using AssetRipper.SourceGenerated.Subclasses.SerializedSubShader;
using AssetRipper.SourceGenerated.Subclasses.SerializedTagMap;
using System.Text;

namespace AssetRipper.Export.UnityProjects.Shaders;

public sealed class DummyShaderTextExporter : ShaderExporterBase
{
	private enum ShaderCategory
	{
		StandardLit,
		UnlitOpaque,
		Cutout,
		Transparent,
		UiOrSprite,
		Particle,
		TextMeshProSdf,
		Skybox,
	}

	private static readonly string[] PreferredMainTextures =
	[
		"_BaseMap",
		"_MainTex",
		"_BaseTexture",
		"_ColorTexture",
		"Base_Map",
		"_AlbedoMap",
		"_Albedo",
		"_AlbedoTex",
		"_DiffuseMap",
		"_Diffuse",
		"_BaseTex",
		"_MainTexture",
		"_Pano",
		"_Tex",
		"_Texture",
	];

	private static readonly string[] AuxiliaryTextureKeywords =
	[
		"normal", "bump", "metallic", "rough", "smooth", "gloss",
		"occl", "orm", "emiss", "detail", "shadow", "spec",
		"mask", "ramp", "lut", "cel", "step", "curve",
		"noise", "flow", "lightmap", "reflection", "height", "parallax",
		"cutout", "alpha", "texcoord", "unity_", "bluenoise", "dither",
		"outline", "gradient", "underlay", "heatmap", "topnormal", "basenormal",
	];

	private static readonly string[] PreferredMainColors =
	[
		"_BaseColor",
		"_Color",
		"_BaseTint",
		"_BaseTextureTint",
		"_TintColor",
		"_Tint",
		"_MainColor",
		"_AlbedoColor",
		"_ColorShallow",
		"_FaceColor",
		"_Color1",
	];

	private static readonly string[] AuxiliaryColorKeywords =
	[
		"shadow", "spec", "emiss", "rim", "outline", "edge",
		"dim", "foam", "underlay", "fog", "cutout", "fresnel",
		"lightmap", "addsubdiff", "secondary", "deep", "gradient",
	];

	// This uses CGPROGRAM instead of HLSLPROGRAM because the latter was supposedly introduced in Unity 5.6.
	// https://github.com/UnityCommunity/UnityReleaseNotes/blob/7b417b8ff64415e1e509d8c345b829c7cc11b650/5.6-Beta/5.6.0b1.txt#L143
	private static string FallbackDummyShader { get; } = """

			SubShader{
				Tags { "RenderType" = "Opaque" }
				LOD 200
				CGPROGRAM
		#pragma surface surf Lambert
		#pragma target 3.0
				sampler2D _MainTex;
				struct Input
				{
					float2 uv_MainTex;
				};
				void surf(Input IN, inout SurfaceOutput o)
				{
					float4 c = tex2D(_MainTex, IN.uv_MainTex);
					o.Albedo = c.rgb;
				}
				ENDCG
			}

		""".Replace("\r", "");

	public override bool Export(IExportContainer container, IUnityObjectBase asset, string path, FileSystem fileSystem)
	{
		return ExportShader((IShader)asset, path, fileSystem);
	}

	public static bool ExportShader(IShader shader, string path, FileSystem fileSystem)
	{
		using Stream fileStream = fileSystem.File.Create(path);
		using InvariantStreamWriter writer = new(fileStream);
		return ExportShader(shader, writer);
	}

	public static bool ExportShader(IShader shader, TextWriter writer)
	{
		if (shader.Has_ParsedForm())
		{
			writer.Write($"Shader \"{shader.ParsedForm.Name}\" {{\n");
			Export(shader.ParsedForm.PropInfo, writer);

			if (shader.Collection.Version.LessThan(5, 6))
			{
				writer.Write("\t//DummyShaderTextExporter\n");
				writer.WriteIndent(1);
				writer.Write(FallbackDummyShader);
			}
			else
			{
				writer.Write("\t// Ashura Reconstructed Playable Shader (URP + Built-in)\n");
				writer.Write(BuildDynamicHlslSubShaders(shader.ParsedForm));
			}
			writer.Write('\n');

			if (shader.ParsedForm.FallbackName != string.Empty)
			{
				writer.WriteIndent(1);
				writer.Write($"Fallback \"{shader.ParsedForm.FallbackName}\"\n");
			}
			if (shader.ParsedForm.CustomEditorName != string.Empty)
			{
				writer.WriteIndent(1);
				writer.Write($"//CustomEditor \"{shader.ParsedForm.CustomEditorName}\"\n");
			}
			writer.Write('}');
		}
		else
		{
			string header = shader.Script.String;
			int subshaderIndex = header.IndexOf("SubShader");
			if (subshaderIndex < 0)
			{
				return false;
			}
			writer.WriteString(header, 0, subshaderIndex);

			writer.Write("\t//DummyShaderTextExporter\n");
			writer.WriteIndent(1);
			writer.Write(FallbackDummyShader);

			writer.Write('}');
		}
		return true;
	}

	private static string BuildDynamicHlslSubShaders(ISerializedShader parsedForm)
	{
		string shaderName = parsedForm.Name.String;
		IReadOnlyList<ISerializedProperty> props = parsedForm.PropInfo.Props;

		// Read render tags and blend/cull/zwrite hints from serialized SubShader metadata when available.
		string? tagRenderType = null;
		string? tagQueue = null;
		bool serializedTransparentBlend = false;
		bool serializedAdditiveBlend = false;
		bool serializedZWriteOff = false;

		if (parsedForm.SubShaders.Count > 0)
		{
			ISerializedSubShader firstSub = parsedForm.SubShaders[0];
			foreach (KeyValuePair<Utf8String, Utf8String> kv in firstSub.Tags.Tags)
			{
				if (kv.Key.String.Equals("RenderType", StringComparison.OrdinalIgnoreCase))
				{
					tagRenderType = kv.Value.String;
				}
				else if (kv.Key.String.Equals("Queue", StringComparison.OrdinalIgnoreCase))
				{
					tagQueue = kv.Value.String;
				}
			}

			if (FindPass(firstSub, false) is { } firstPass)
			{
				foreach (KeyValuePair<Utf8String, Utf8String> kv in firstPass.Tags.Tags)
				{
					if (tagRenderType == null && kv.Key.String.Equals("RenderType", StringComparison.OrdinalIgnoreCase))
					{
						tagRenderType = kv.Value.String;
					}
					else if (tagQueue == null && kv.Key.String.Equals("Queue", StringComparison.OrdinalIgnoreCase))
					{
						tagQueue = kv.Value.String;
					}
				}

				if (string.IsNullOrEmpty(firstPass.State.ZWriteName.String) && firstPass.State.ZWriteValue == ZWrite.Off)
				{
					serializedZWriteOff = true;
				}

				if (string.IsNullOrEmpty(firstPass.State.RtBlend0.SrcBlendName.String)
					&& string.IsNullOrEmpty(firstPass.State.RtBlend0.DestBlendName.String))
				{
					BlendMode src = firstPass.State.RtBlend0.SrcBlendValue;
					BlendMode dst = firstPass.State.RtBlend0.DestBlendValue;
					if (dst == BlendMode.One && src is BlendMode.SrcAlpha or BlendMode.One)
					{
						serializedAdditiveBlend = true;
					}
					else if (dst == BlendMode.OneMinusSrcAlpha && src is BlendMode.SrcAlpha or BlendMode.One)
					{
						serializedTransparentBlend = true;
					}
				}
			}
		}

		ShaderCategory category = ClassifyShader(shaderName, tagRenderType, tagQueue, serializedTransparentBlend || serializedAdditiveBlend);

		string? mainTex2D = SelectPrimaryTexture2D(props, category);
		string? mainTexCube = mainTex2D == null && category == ShaderCategory.Skybox ? SelectPrimaryCubeTexture(props) : null;
		string? mainColor = SelectPrimaryColor(props, category);
		string? dimColor = shaderName.Contains("FlatKit", StringComparison.OrdinalIgnoreCase)
			? FindColorProperty(props, "_ColorDim")
			: null;
		string? skyColor1 = category == ShaderCategory.Skybox ? FindColorProperty(props, "_Color1") : null;
		string? skyColor2 = category == ShaderCategory.Skybox ? FindColorProperty(props, "_Color2") : null;

		bool hasSrcDstBlend = HasNumericProperty(props, "_SrcBlend") && HasNumericProperty(props, "_DstBlend");
		bool hasZWriteProp = HasNumericProperty(props, "_ZWrite");
		bool hasCullProp = HasNumericProperty(props, "_Cull");
		bool hasAlphaClipProp = HasNumericProperty(props, "_AlphaClip");
		bool hasCutoffProp = HasNumericProperty(props, "_Cutoff");

		// UI Mask / ScrollRect / TMP Stencil & ColorMask support (prevents UI overflow outside Mask/RectMask2D).
		bool hasStencilProps = HasNumericProperty(props, "_Stencil")
			&& HasNumericProperty(props, "_StencilComp")
			&& HasNumericProperty(props, "_StencilOp")
			&& HasNumericProperty(props, "_StencilReadMask")
			&& HasNumericProperty(props, "_StencilWriteMask");
		bool hasColorMaskProp = HasNumericProperty(props, "_ColorMask");

		// TextMeshPro SDF face dilate & outline properties.
		bool hasFaceDilate = category == ShaderCategory.TextMeshProSdf && HasNumericProperty(props, "_FaceDilate");
		string? outlineColor = category == ShaderCategory.TextMeshProSdf ? FindColorProperty(props, "_OutlineColor") : null;
		bool hasOutlineWidth = category == ShaderCategory.TextMeshProSdf && HasNumericProperty(props, "_OutlineWidth");
		bool hasOutlineSoftness = category == ShaderCategory.TextMeshProSdf && HasNumericProperty(props, "_OutlineSoftness");

		// Emission support for Standard/URP Lit, Cutout, Transparent, and Unlit shaders.
		// Safety guard: only emit unconditional emission when the shader defaults to NO emission
		// (black _EmissionColor default or "black" _EmissionMap default, as in URP/Lit and Standard).
		// Third-party shaders like FlatKit default _EmissionColor to (1,1,1,1) + "white" and gate it
		// behind a shader keyword; adding it unconditionally would wash out non-emissive surfaces to white.
		string? emissionColor = null;
		string? emissionTex = null;
		if (category is ShaderCategory.StandardLit or ShaderCategory.Cutout or ShaderCategory.Transparent or ShaderCategory.UnlitOpaque)
		{
			ISerializedProperty? emColProp = FindColorPropertyObj(props, "_EmissionColor") ?? FindColorPropertyObj(props, "_EmissiveColor");
			ISerializedProperty? emTexProp = emColProp != null
				? (FindTexture2DPropertyObj(props, "_EmissionMap") ?? FindTexture2DPropertyObj(props, "_EmissiveMap"))
				: null;
			if (emColProp != null)
			{
				bool colorDefaultsBlack = emColProp.DefValue_0_ <= 0.001f
					&& emColProp.DefValue_1_ <= 0.001f
					&& emColProp.DefValue_2_ <= 0.001f;
				bool texDefaultsBlack = emTexProp != null
					&& emTexProp.DefTexture.DefaultName.String.Equals("black", StringComparison.OrdinalIgnoreCase);
				if (colorDefaultsBlack || texDefaultsBlack)
				{
					emissionColor = emColProp.Name.String;
					emissionTex = emTexProp?.Name.String;
				}
			}
		}

		// Normal Map & PBR Specular/Metallic/Smoothness property detection for lit 3D shaders.
		string? normalTex = null;
		string? bumpScaleProp = null;
		string? smoothnessProp = null;
		string? metallicProp = null;
		string? specColorProp = null;
		if (category is ShaderCategory.StandardLit or ShaderCategory.Cutout or ShaderCategory.Transparent)
		{
			string? normCand = FindTexture2DProperty(props, "_BumpMap")
				?? FindTexture2DProperty(props, "_NormalMap")
				?? FindFirstNormalMapProperty(props);
			if (normCand != null && !string.Equals(normCand, mainTex2D, StringComparison.Ordinal))
			{
				normalTex = normCand;
				bumpScaleProp = FindNumericProperty(props, "_BumpScale") ?? FindNumericProperty(props, "_NormalScale");
			}
			smoothnessProp = FindNumericProperty(props, "_Smoothness") ?? FindNumericProperty(props, "_Glossiness");
			metallicProp = FindNumericProperty(props, "_Metallic");
			specColorProp = FindColorProperty(props, "_SpecColor");
		}

		// UI / Sprite specific tint & legacy font alpha channel handling.
		string? rendererColor = category == ShaderCategory.UiOrSprite
			? FindColorProperty(props, "_RendererColor")
			: null;
		bool isUiShader = category == ShaderCategory.UiOrSprite
			&& shaderName.StartsWith("UI/", StringComparison.OrdinalIgnoreCase);

		string renderTypeTag;
		string queueTag;
		string? extraTags = null;
		string? blendLine = null;
		string? zWriteLine = null;
		string? cullLine = null;
		bool useVertexColor = false;
		bool useLighting = false;
		bool forceOpaqueAlpha = false;

		switch (category)
		{
			case ShaderCategory.TextMeshProSdf:
				renderTypeTag = "Transparent";
				queueTag = "Transparent";
				extraTags = "\"IgnoreProjector\"=\"True\"";
				blendLine = "Blend SrcAlpha OneMinusSrcAlpha";
				zWriteLine = "ZWrite Off";
				cullLine = "Cull Off";
				useVertexColor = true;
				break;

			case ShaderCategory.Skybox:
				renderTypeTag = "Background";
				queueTag = "Background";
				extraTags = "\"PreviewType\"=\"Skybox\"";
				zWriteLine = "ZWrite Off";
				cullLine = "Cull Off";
				forceOpaqueAlpha = true;
				break;

			case ShaderCategory.UiOrSprite:
				renderTypeTag = "Transparent";
				queueTag = "Transparent";
				extraTags = "\"IgnoreProjector\"=\"True\" \"CanUseSpriteAtlas\"=\"True\"";
				blendLine = hasSrcDstBlend ? "Blend [_SrcBlend] [_DstBlend]" : "Blend SrcAlpha OneMinusSrcAlpha";
				zWriteLine = "ZWrite Off";
				cullLine = "Cull Off";
				useVertexColor = true;
				break;

			case ShaderCategory.Particle:
				renderTypeTag = "Transparent";
				queueTag = "Transparent";
				extraTags = "\"IgnoreProjector\"=\"True\"";
				bool isAdditive = serializedAdditiveBlend
					|| (shaderName.Contains("Add", StringComparison.OrdinalIgnoreCase) && !shaderName.Contains("Blend", StringComparison.OrdinalIgnoreCase));
				blendLine = hasSrcDstBlend
					? "Blend [_SrcBlend] [_DstBlend]"
					: (isAdditive ? "Blend SrcAlpha One" : "Blend SrcAlpha OneMinusSrcAlpha");
				zWriteLine = hasZWriteProp ? "ZWrite [_ZWrite]" : "ZWrite Off";
				cullLine = hasCullProp ? "Cull [_Cull]" : "Cull Off";
				useVertexColor = true;
				break;

			case ShaderCategory.Transparent:
				renderTypeTag = "Transparent";
				queueTag = "Transparent";
				blendLine = hasSrcDstBlend
					? "Blend [_SrcBlend] [_DstBlend]"
					: (serializedAdditiveBlend ? "Blend SrcAlpha One" : "Blend SrcAlpha OneMinusSrcAlpha");
				zWriteLine = hasZWriteProp ? "ZWrite [_ZWrite]" : "ZWrite Off";
				cullLine = hasCullProp ? "Cull [_Cull]" : null;
				useLighting = shaderName.Contains("Water", StringComparison.OrdinalIgnoreCase)
					|| shaderName.Contains("Glass", StringComparison.OrdinalIgnoreCase);
				break;

			case ShaderCategory.Cutout:
				renderTypeTag = "TransparentCutout";
				queueTag = "AlphaTest";
				blendLine = hasSrcDstBlend ? "Blend [_SrcBlend] [_DstBlend]" : null;
				zWriteLine = hasZWriteProp ? "ZWrite [_ZWrite]" : null;
				cullLine = hasCullProp ? "Cull [_Cull]" : null;
				useLighting = !shaderName.Contains("Unlit", StringComparison.OrdinalIgnoreCase);
				break;

			case ShaderCategory.UnlitOpaque:
				renderTypeTag = "Opaque";
				queueTag = "Geometry";
				blendLine = hasSrcDstBlend ? "Blend [_SrcBlend] [_DstBlend]" : null;
				zWriteLine = hasZWriteProp ? "ZWrite [_ZWrite]" : (serializedZWriteOff ? "ZWrite Off" : null);
				cullLine = hasCullProp ? "Cull [_Cull]" : null;
				forceOpaqueAlpha = !hasSrcDstBlend;
				break;

			default: // StandardLit
				renderTypeTag = "Opaque";
				queueTag = "Geometry";
				blendLine = hasSrcDstBlend ? "Blend [_SrcBlend] [_DstBlend]" : null;
				zWriteLine = hasZWriteProp ? "ZWrite [_ZWrite]" : (serializedZWriteOff ? "ZWrite Off" : null);
				cullLine = hasCullProp ? "Cull [_Cull]" : null;
				useLighting = true;
				forceOpaqueAlpha = !hasSrcDstBlend;
				break;
		}

		bool emitShadowCaster = !shaderName.StartsWith("Hidden/", StringComparison.OrdinalIgnoreCase)
			&& category is ShaderCategory.StandardLit or ShaderCategory.UnlitOpaque or ShaderCategory.Cutout;

		var urpSource = SourceSubShader(true);
		var builtinSource = SourceSubShader(false);
		string? urpCull = CullState(FindPass(urpSource, false)) ?? cullLine;
		string? builtinCull = CullState(FindPass(builtinSource, false)) ?? cullLine;

		string urpPassBody = BuildHlslPassBody(
			category,
			isUrp: true,
			mainTex2D,
			mainTexCube,
			mainColor,
			dimColor,
			skyColor1,
			skyColor2,
			emissionColor,
			emissionTex,
			normalTex,
			bumpScaleProp,
			smoothnessProp,
			metallicProp,
			specColorProp,
			rendererColor,
			isUiShader,
			hasFaceDilate,
			outlineColor,
			hasOutlineWidth,
			hasOutlineSoftness,
			hasAlphaClipProp,
			hasCutoffProp,
			hasStencilProps,
			hasColorMaskProp,
			useVertexColor,
			useLighting,
			forceOpaqueAlpha,
			blendLine,
			zWriteLine,
			urpCull);

		string builtinPassBody = BuildHlslPassBody(
			category,
			isUrp: false,
			mainTex2D,
			mainTexCube,
			mainColor,
			dimColor,
			skyColor1,
			skyColor2,
			emissionColor,
			emissionTex,
			normalTex,
			bumpScaleProp,
			smoothnessProp,
			metallicProp,
			specColorProp,
			rendererColor,
			isUiShader,
			hasFaceDilate,
			outlineColor,
			hasOutlineWidth,
			hasOutlineSoftness,
			hasAlphaClipProp,
			hasCutoffProp,
			hasStencilProps,
			hasColorMaskProp,
			useVertexColor,
			useLighting,
			forceOpaqueAlpha,
			blendLine,
			zWriteLine,
			builtinCull);

		string? ShadowBody(ISerializedSubShader? sub, string? forwardCull) => emitShadowCaster
			? BuildShadowCasterPassBody(category, mainTex2D, mainColor, hasAlphaClipProp, hasCutoffProp,
				CullState(FindPass(sub, true)) ?? forwardCull)
			: null;

		// A queue offset controls draw order even when the blend equations are identical.
		// Use the matching serialized SubShader when the source has pipeline-specific tags.
		ISerializedSubShader? SourceSubShader(bool universal)
		{
			return parsedForm.SubShaders.FirstOrDefault(sub =>
			{
				string? pipeline = ReadTag(sub.Tags, "RenderPipeline");
				return universal ? pipeline == "UniversalPipeline" : string.IsNullOrEmpty(pipeline);
			}) ?? parsedForm.SubShaders.FirstOrDefault();
		}

		(string RenderType, string Queue) RenderTags(ISerializedSubShader? source) =>
			(ReadTag(source?.Tags, "RenderType") ?? renderTypeTag, ReadTag(source?.Tags, "Queue") ?? queueTag);


		StringBuilder sb = new();

		// SubShader 1: Universal Render Pipeline (uses LightMode=UniversalForward so URP materials with
		// disabledShaderPasses: [SRPDEFAULTUNLIT] render with full textures, colors, normal maps, specular, and shadows).
		if (!shaderName.StartsWith("Hidden/", StringComparison.OrdinalIgnoreCase))
		{
			sb.Append("\tSubShader {\n");
			var tags = RenderTags(urpSource);
			sb.Append($"\t\tTags {{ \"RenderPipeline\"=\"UniversalPipeline\" \"RenderType\"=\"{tags.RenderType}\" \"Queue\"=\"{tags.Queue}\"");
			if (!string.IsNullOrEmpty(extraTags))
			{
				sb.Append(' ').Append(extraTags);
			}
			sb.Append(" }\n");
			sb.Append("\t\tLOD 200\n\n");
			sb.Append("\t\tPass {\n");
			sb.Append("\t\t\tName \"UniversalForward\"\n");
			sb.Append("\t\t\tTags { \"LightMode\"=\"UniversalForward\" }\n");
			sb.Append(urpPassBody);
			sb.Append("\t\t}\n");
			if (ShadowBody(urpSource, urpCull) is { } urpShadow)
			{
				sb.Append("\n\t\tPass {\n");
				sb.Append("\t\t\tName \"ShadowCaster\"\n");
				sb.Append("\t\t\tTags { \"LightMode\"=\"ShadowCaster\" }\n");
				sb.Append(urpShadow);
				sb.Append("\t\t}\n");
			}
			sb.Append("\t}\n\n");
		}

		// SubShader 2: Built-in Render Pipeline & generic fallback (renders identically without URP installed).
		sb.Append("\tSubShader {\n");
		var builtinTags = RenderTags(builtinSource);
		sb.Append($"\t\tTags {{ \"RenderType\"=\"{builtinTags.RenderType}\" \"Queue\"=\"{builtinTags.Queue}\"");
		if (!string.IsNullOrEmpty(extraTags))
		{
			sb.Append(' ').Append(extraTags);
		}
		sb.Append(" }\n");
		sb.Append("\t\tLOD 200\n\n");
		sb.Append("\t\tPass {\n");
		sb.Append(builtinPassBody);
		sb.Append("\t\t}\n");
		if (ShadowBody(builtinSource, builtinCull) is { } builtinShadow)
		{
			sb.Append("\n\t\tPass {\n");
			sb.Append("\t\t\tName \"ShadowCaster\"\n");
			sb.Append("\t\t\tTags { \"LightMode\"=\"ShadowCaster\" }\n");
			sb.Append(builtinShadow);
			sb.Append("\t\t}\n");
		}
		sb.Append("\t}");

		return sb.ToString();
	}

	private static string? ReadTag(ISerializedTagMap? map, string name)
	{
		if (map == null) return null;
		foreach (var tag in map.Tags)
		{
			if (!tag.Key.String.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
			string value = tag.Value.String;
			if (value.Length > 0 && !value.Any(char.IsControl) && !value.Contains('"') && !value.Contains('\\'))
				return value;
		}
		return null;
	}

	private static ISerializedPass? FindPass(ISerializedSubShader? sub, bool shadow)
	{
		if (sub == null) return null;
		ISerializedPass? unlit = null;
		foreach (var pass in sub.Passes)
		{
			if (pass.Type != 0) continue; // UsePass and GrabPass have no local render state.
			string? mode = (ReadTag(pass.State.Tags, "LightMode") ?? ReadTag(pass.Tags, "LightMode"))?.ToUpperInvariant();
			if (shadow)
			{
				if (mode == "SHADOWCASTER") return pass;
			}
			else if (mode is "FORWARDBASE" or "UNIVERSALFORWARD" or "UNIVERSALFORWARDONLY" or "UNIVERSAL2D")
				return pass;
			else if (mode is null or "" or "ALWAYS" or "SRPDEFAULTUNLIT")
				unlit ??= pass;
		}
		return unlit;
	}

	private static string? CullState(ISerializedPass? pass)
	{
		if (pass == null) return null;
		string name = pass.State.CullingName.String;
		if (name.Length > 0 && name != "<noninit>")
		{
			bool valid = (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
				name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
			return valid ? $"Cull [{name}]" : null;
		}
		return pass.State.CullingValue switch
		{
			CullMode.Off => "Cull Off",
			CullMode.Front => "Cull Front",
			CullMode.Back => "Cull Back",
			_ => null,
		};
	}

	private static string BuildShadowCasterPassBody(
		ShaderCategory category,
		string? mainTex2D,
		string? mainColor,
		bool hasAlphaClipProp,
		bool hasCutoffProp,
		string? cullLine)
	{
		bool needsCutout = (hasAlphaClipProp && hasCutoffProp) || (hasCutoffProp && category == ShaderCategory.Cutout);
		bool sampleTex = needsCutout && mainTex2D != null;

		StringBuilder sb = new();
		sb.Append("\t\t\tZWrite On\n");
		sb.Append("\t\t\tZTest LEqual\n");
		sb.Append("\t\t\tColorMask 0\n");
		if (cullLine != null)
		{
			sb.Append($"\t\t\t{cullLine}\n");
		}
		sb.Append("\t\t\tHLSLPROGRAM\n");
		sb.Append("\t\t\t#pragma vertex vertShadow\n");
		sb.Append("\t\t\t#pragma fragment fragShadow\n\n");
		sb.Append("\t\t\tfloat4x4 unity_ObjectToWorld;\n");
		sb.Append("\t\t\tfloat4x4 unity_MatrixVP;\n");
		if (sampleTex)
		{
			sb.Append($"\t\t\tfloat4 {mainTex2D}_ST;\n");
			sb.Append($"\t\t\tTexture2D<float4> {mainTex2D};\n");
			sb.Append($"\t\t\tSamplerState sampler{mainTex2D};\n");
		}
		if (needsCutout && mainColor != null)
		{
			sb.Append($"\t\t\tfloat4 {mainColor};\n");
		}
		if (hasAlphaClipProp && hasCutoffProp)
		{
			sb.Append("\t\t\tfloat _AlphaClip;\n");
			sb.Append("\t\t\tfloat _Cutoff;\n");
		}
		else if (needsCutout)
		{
			sb.Append("\t\t\tfloat _Cutoff;\n");
		}
		sb.Append("\n\t\t\tstruct ShadowInput {\n");
		sb.Append("\t\t\t\tfloat4 pos : POSITION;\n");
		if (sampleTex)
		{
			sb.Append("\t\t\t\tfloat2 uv : TEXCOORD0;\n");
		}
		sb.Append("\t\t\t};\n\n");
		sb.Append("\t\t\tstruct ShadowOutput {\n");
		sb.Append("\t\t\t\tfloat4 pos : SV_POSITION;\n");
		if (sampleTex)
		{
			sb.Append("\t\t\t\tfloat2 uv : TEXCOORD0;\n");
		}
		sb.Append("\t\t\t};\n\n");
		sb.Append("\t\t\tShadowOutput vertShadow(ShadowInput input) {\n");
		sb.Append("\t\t\t\tShadowOutput o;\n");
		sb.Append("\t\t\t\to.pos = mul(unity_MatrixVP, mul(unity_ObjectToWorld, input.pos));\n");
		if (sampleTex)
		{
			sb.Append($"\t\t\t\to.uv = (input.uv.xy * {mainTex2D}_ST.xy) + {mainTex2D}_ST.zw;\n");
		}
		sb.Append("\t\t\t\treturn o;\n");
		sb.Append("\t\t\t}\n\n");
		sb.Append("\t\t\tfloat4 fragShadow(ShadowOutput input) : SV_TARGET {\n");
		if (needsCutout)
		{
			sb.Append("\t\t\t\tfloat a = 1.0;\n");
			if (sampleTex)
			{
				sb.Append($"\t\t\t\ta *= {mainTex2D}.Sample(sampler{mainTex2D}, input.uv).a;\n");
			}
			if (mainColor != null)
			{
				sb.Append($"\t\t\t\ta *= {mainColor}.a;\n");
			}
			sb.Append(hasAlphaClipProp && hasCutoffProp
				? "\t\t\t\tif (_AlphaClip > 0.5) clip(a - _Cutoff);\n"
				: "\t\t\t\tclip(a - _Cutoff);\n");
		}
		sb.Append("\t\t\t\treturn 0;\n");
		sb.Append("\t\t\t}\n");
		sb.Append("\t\t\tENDHLSL\n");
		return sb.ToString();
	}

	private static string BuildHlslPassBody(
		ShaderCategory category,
		bool isUrp,
		string? mainTex2D,
		string? mainTexCube,
		string? mainColor,
		string? dimColor,
		string? skyColor1,
		string? skyColor2,
		string? emissionColor,
		string? emissionTex,
		string? normalTex,
		string? bumpScaleProp,
		string? smoothnessProp,
		string? metallicProp,
		string? specColorProp,
		string? rendererColor,
		bool isUiShader,
		bool hasFaceDilate,
		string? outlineColor,
		bool hasOutlineWidth,
		bool hasOutlineSoftness,
		bool hasAlphaClipProp,
		bool hasCutoffProp,
		bool hasStencilProps,
		bool hasColorMaskProp,
		bool useVertexColor,
		bool useLighting,
		bool forceOpaqueAlpha,
		string? blendLine,
		string? zWriteLine,
		string? cullLine)
	{
		bool isGradientSkybox = category == ShaderCategory.Skybox && skyColor1 != null && skyColor2 != null && mainTex2D == null && mainTexCube == null;
		bool needsLocalPos = category == ShaderCategory.Skybox && (mainTexCube != null || isGradientSkybox);
		bool useNormalMap = useLighting && normalTex != null;
		bool useSpecular = useLighting && dimColor == null;
		string? uvSourceTex = mainTex2D ?? emissionTex ?? (useNormalMap ? normalTex : null);
		bool needsUv = uvSourceTex != null;
		bool separateEmissionTex = emissionTex != null && !string.Equals(emissionTex, mainTex2D, StringComparison.Ordinal);
		bool separateNormalTex = useNormalMap && !string.Equals(normalTex, mainTex2D, StringComparison.Ordinal) && !string.Equals(normalTex, emissionTex, StringComparison.Ordinal);

		StringBuilder sb = new();
		if (hasStencilProps)
		{
			sb.Append("\t\t\tStencil\n");
			sb.Append("\t\t\t{\n");
			sb.Append("\t\t\t\tRef [_Stencil]\n");
			sb.Append("\t\t\t\tComp [_StencilComp]\n");
			sb.Append("\t\t\t\tPass [_StencilOp]\n");
			sb.Append("\t\t\t\tReadMask [_StencilReadMask]\n");
			sb.Append("\t\t\t\tWriteMask [_StencilWriteMask]\n");
			sb.Append("\t\t\t}\n");
		}
		if (cullLine != null)
		{
			sb.Append($"\t\t\t{cullLine}\n");
		}
		if (zWriteLine != null)
		{
			sb.Append($"\t\t\t{zWriteLine}\n");
		}
		if (blendLine != null)
		{
			sb.Append($"\t\t\t{blendLine}\n");
		}
		if (hasColorMaskProp)
		{
			sb.Append("\t\t\tColorMask [_ColorMask]\n");
		}

		sb.Append("\t\t\tHLSLPROGRAM\n");
		sb.Append("\t\t\t#pragma vertex vert\n");
		sb.Append("\t\t\t#pragma fragment frag\n\n");

		HashSet<string> declared = new(StringComparer.Ordinal);
		void DeclareVar(string type, string name)
		{
			if (declared.Add(name))
			{
				sb.Append($"\t\t\t{type} {name};\n");
			}
		}

		DeclareVar("float4x4", "unity_ObjectToWorld");
		DeclareVar("float4x4", "unity_MatrixVP");
		if (useLighting)
		{
			DeclareVar("float4", isUrp ? "_MainLightPosition" : "_WorldSpaceLightPos0");
			if (useSpecular)
			{
				DeclareVar("float3", "_WorldSpaceCameraPos");
				if (smoothnessProp != null) DeclareVar("float", smoothnessProp);
				if (metallicProp != null) DeclareVar("float", metallicProp);
				if (specColorProp != null) DeclareVar("float4", specColorProp);
			}
			if (useNormalMap && bumpScaleProp != null)
			{
				DeclareVar("float", bumpScaleProp);
			}
		}
		if (needsUv)
		{
			DeclareVar("float4", $"{uvSourceTex}_ST");
		}
		if (mainColor != null)
		{
			DeclareVar("float4", mainColor);
		}
		if (rendererColor != null)
		{
			DeclareVar("float4", rendererColor);
		}
		if (isUiShader)
		{
			DeclareVar("float4", "_TextureSampleAdd");
		}
		if (dimColor != null)
		{
			DeclareVar("float4", dimColor);
		}
		if (emissionColor != null)
		{
			DeclareVar("float4", emissionColor);
		}
		if (isGradientSkybox)
		{
			DeclareVar("float4", skyColor1!);
			DeclareVar("float4", skyColor2!);
		}
		if (category == ShaderCategory.TextMeshProSdf)
		{
			if (hasFaceDilate)
			{
				DeclareVar("float", "_FaceDilate");
			}
			if (outlineColor != null && hasOutlineWidth)
			{
				DeclareVar("float4", outlineColor);
				DeclareVar("float", "_OutlineWidth");
				if (hasOutlineSoftness)
				{
					DeclareVar("float", "_OutlineSoftness");
				}
			}
		}
		if (hasAlphaClipProp && hasCutoffProp)
		{
			DeclareVar("float", "_AlphaClip");
			DeclareVar("float", "_Cutoff");
		}
		else if (hasCutoffProp && category == ShaderCategory.Cutout)
		{
			DeclareVar("float", "_Cutoff");
		}

		if (mainTex2D != null)
		{
			DeclareVar("Texture2D<float4>", mainTex2D);
			DeclareVar("SamplerState", $"sampler{mainTex2D}");
		}
		else if (mainTexCube != null)
		{
			DeclareVar("TextureCube<float4>", mainTexCube);
			DeclareVar("SamplerState", $"sampler{mainTexCube}");
		}
		if (separateEmissionTex)
		{
			DeclareVar("Texture2D<float4>", emissionTex!);
			DeclareVar("SamplerState", $"sampler{emissionTex}");
		}
		if (separateNormalTex)
		{
			DeclareVar("Texture2D<float4>", normalTex!);
			DeclareVar("SamplerState", $"sampler{normalTex}");
		}

		sb.Append("\n\t\t\tstruct Vertex_Stage_Input {\n");
		sb.Append("\t\t\t\tfloat4 pos : POSITION;\n");
		if (useLighting)
		{
			sb.Append("\t\t\t\tfloat3 normal : NORMAL;\n");
			if (useNormalMap)
			{
				sb.Append("\t\t\t\tfloat4 tangent : TANGENT;\n");
			}
		}
		if (needsUv)
		{
			sb.Append("\t\t\t\tfloat2 uv : TEXCOORD0;\n");
		}
		if (useVertexColor)
		{
			sb.Append("\t\t\t\tfloat4 color : COLOR;\n");
		}
		sb.Append("\t\t\t};\n\n");

		sb.Append("\t\t\tstruct Vertex_Stage_Output {\n");
		sb.Append("\t\t\t\tfloat4 pos : SV_POSITION;\n");
		if (needsUv)
		{
			sb.Append("\t\t\t\tfloat2 uv : TEXCOORD0;\n");
		}
		if (useLighting)
		{
			sb.Append("\t\t\t\tfloat3 worldNormal : TEXCOORD1;\n");
			if (useNormalMap)
			{
				sb.Append("\t\t\t\tfloat4 worldTangent : TEXCOORD3;\n");
			}
			if (useSpecular)
			{
				sb.Append("\t\t\t\tfloat3 worldPos : TEXCOORD4;\n");
			}
		}
		if (needsLocalPos)
		{
			sb.Append("\t\t\t\tfloat3 localPos : TEXCOORD2;\n");
		}
		if (useVertexColor)
		{
			sb.Append("\t\t\t\tfloat4 color : COLOR;\n");
		}
		sb.Append("\t\t\t};\n\n");

		sb.Append("\t\t\tVertex_Stage_Output vert(Vertex_Stage_Input input) {\n");
		sb.Append("\t\t\t\tVertex_Stage_Output output;\n");
		sb.Append("\t\t\t\tfloat4 worldPos4 = mul(unity_ObjectToWorld, input.pos);\n");
		sb.Append("\t\t\t\toutput.pos = mul(unity_MatrixVP, worldPos4);\n");
		if (needsUv)
		{
			sb.Append($"\t\t\t\toutput.uv = (input.uv.xy * {uvSourceTex}_ST.xy) + {uvSourceTex}_ST.zw;\n");
		}
		if (useLighting)
		{
			sb.Append("\t\t\t\toutput.worldNormal = normalize(mul((float3x3)unity_ObjectToWorld, input.normal));\n");
			if (useNormalMap)
			{
				sb.Append("\t\t\t\toutput.worldTangent = float4(mul((float3x3)unity_ObjectToWorld, input.tangent.xyz), input.tangent.w);\n");
			}
			if (useSpecular)
			{
				sb.Append("\t\t\t\toutput.worldPos = worldPos4.xyz;\n");
			}
		}
		if (needsLocalPos)
		{
			sb.Append("\t\t\t\toutput.localPos = input.pos.xyz;\n");
		}
		if (useVertexColor)
		{
			sb.Append("\t\t\t\toutput.color = input.color;\n");
		}
		sb.Append("\t\t\t\treturn output;\n");
		sb.Append("\t\t\t}\n\n");

		sb.Append("\t\t\tfloat4 frag(Vertex_Stage_Output input) : SV_TARGET {\n");
		if (category == ShaderCategory.TextMeshProSdf && mainTex2D != null)
		{
			sb.Append($"\t\t\t\tfloat sdf = {mainTex2D}.Sample(sampler{mainTex2D}, input.uv).a;\n");
			sb.Append("\t\t\t\tfloat aa = max(fwidth(sdf), 0.01);\n");
			sb.Append(hasFaceDilate
				? "\t\t\t\tfloat faceEdge = 0.5 - (_FaceDilate * 0.5);\n"
				: "\t\t\t\tfloat faceEdge = 0.5;\n");
			if (mainColor != null)
			{
				sb.Append($"\t\t\t\tfloat4 faceCol = input.color * {mainColor};\n");
			}
			else
			{
				sb.Append("\t\t\t\tfloat4 faceCol = input.color;\n");
			}
			if (outlineColor != null && hasOutlineWidth)
			{
				sb.Append("\t\t\t\tfloat outlineHalf = saturate(_OutlineWidth) * 0.5;\n");
				sb.Append(hasOutlineSoftness
					? "\t\t\t\tfloat soft = max(aa, _OutlineSoftness * 0.5);\n"
					: "\t\t\t\tfloat soft = aa;\n");
				sb.Append("\t\t\t\tfloat faceAlpha = smoothstep(faceEdge - soft, faceEdge + soft, sdf);\n");
				sb.Append("\t\t\t\tfloat outlineAlpha = smoothstep(faceEdge - outlineHalf - soft, faceEdge - outlineHalf + soft, sdf);\n");
				sb.Append($"\t\t\t\tfloat4 outCol = float4({outlineColor}.rgb, {outlineColor}.a * input.color.a);\n");
				sb.Append("\t\t\t\tfloat3 finalRgb = lerp(outCol.rgb, faceCol.rgb, faceAlpha);\n");
				sb.Append("\t\t\t\tfloat finalA = max(faceAlpha * faceCol.a, outlineAlpha * outCol.a);\n");
				sb.Append("\t\t\t\treturn float4(finalRgb, finalA);\n");
			}
			else
			{
				sb.Append("\t\t\t\tfloat alpha = smoothstep(faceEdge - aa, faceEdge + aa, sdf);\n");
				sb.Append("\t\t\t\treturn float4(faceCol.rgb, faceCol.a * alpha);\n");
			}
		}
		else if (isGradientSkybox)
		{
			sb.Append("\t\t\t\tfloat t = saturate(normalize(input.localPos).y * 0.5 + 0.5);\n");
			sb.Append($"\t\t\t\treturn float4(lerp({skyColor2}.rgb, {skyColor1}.rgb, t), 1.0);\n");
		}
		else
		{
			sb.Append("\t\t\t\tfloat4 col = float4(1.0, 1.0, 1.0, 1.0);\n");
			if (mainTex2D != null)
			{
				sb.Append(isUiShader
					? $"\t\t\t\tcol *= ({mainTex2D}.Sample(sampler{mainTex2D}, input.uv) + _TextureSampleAdd);\n"
					: $"\t\t\t\tcol *= {mainTex2D}.Sample(sampler{mainTex2D}, input.uv);\n");
			}
			else if (mainTexCube != null)
			{
				sb.Append($"\t\t\t\tcol *= {mainTexCube}.Sample(sampler{mainTexCube}, normalize(input.localPos));\n");
			}
			if (mainColor != null)
			{
				if (forceOpaqueAlpha)
				{
					sb.Append($"\t\t\t\tcol.rgb *= {mainColor}.rgb;\n");
				}
				else
				{
					sb.Append($"\t\t\t\tcol *= {mainColor};\n");
				}
			}
			if (rendererColor != null && !string.Equals(rendererColor, mainColor, StringComparison.Ordinal))
			{
				sb.Append($"\t\t\t\tcol *= {rendererColor};\n");
			}
			if (useVertexColor)
			{
				sb.Append("\t\t\t\tcol *= input.color;\n");
			}
			if (hasAlphaClipProp && hasCutoffProp)
			{
				sb.Append("\t\t\t\tif (_AlphaClip > 0.5) clip(col.a - _Cutoff);\n");
			}
			else if (hasCutoffProp && category == ShaderCategory.Cutout)
			{
				sb.Append("\t\t\t\tclip(col.a - _Cutoff);\n");
			}

			string? emissionExpr = null;
			if (emissionColor != null)
			{
				if (emissionTex != null)
				{
					emissionExpr = $"({emissionTex}.Sample(sampler{emissionTex}, input.uv).rgb * {emissionColor}.rgb)";
				}
				else
				{
					emissionExpr = $"{emissionColor}.rgb";
				}
			}

			if (useLighting)
			{
				string lightUniform = isUrp ? "_MainLightPosition.xyz" : "_WorldSpaceLightPos0.xyz";
				sb.Append("\t\t\t\tfloat3 n = normalize(input.worldNormal);\n");
				if (useNormalMap)
				{
					sb.Append($"\t\t\t\tfloat4 packedN = {normalTex}.Sample(sampler{normalTex}, input.uv);\n");
					sb.Append("\t\t\t\tfloat3 tn;\n");
					sb.Append("\t\t\t\ttn.xy = float2(packedN.r * packedN.a, packedN.g) * 2.0 - 1.0;\n");
					if (bumpScaleProp != null)
					{
						sb.Append($"\t\t\t\ttn.xy *= {bumpScaleProp};\n");
					}
					sb.Append("\t\t\t\ttn.z = sqrt(saturate(1.0 - dot(tn.xy, tn.xy)));\n");
					sb.Append("\t\t\t\tif (dot(input.worldTangent.xyz, input.worldTangent.xyz) > 1e-4) {\n");
					sb.Append("\t\t\t\t\tfloat3 tDir = normalize(input.worldTangent.xyz);\n");
					sb.Append("\t\t\t\t\tfloat3 bDir = cross(n, tDir) * (input.worldTangent.w < 0.0 ? -1.0 : 1.0);\n");
					sb.Append("\t\t\t\t\tn = normalize(tDir * tn.x + bDir * tn.y + n * tn.z);\n");
					sb.Append("\t\t\t\t}\n");
				}
				sb.Append($"\t\t\t\tfloat3 rawLight = {lightUniform};\n");
				sb.Append("\t\t\t\tfloat3 lightDir = dot(rawLight, rawLight) > 1e-4 ? normalize(rawLight) : normalize(float3(0.4, 0.8, 0.3));\n");
				sb.Append("\t\t\t\tfloat ndl = saturate(dot(n, lightDir));\n");
				if (dimColor != null)
				{
					sb.Append($"\t\t\t\tfloat3 lit = lerp(col.rgb * {dimColor}.rgb, col.rgb, smoothstep(0.15, 0.55, ndl));\n");
					sb.Append("\t\t\t\tlit = max(lit, col.rgb * 0.25);\n");
				}
				else
				{
					sb.Append("\t\t\t\tfloat hemi = n.y * 0.5 + 0.5;\n");
					sb.Append("\t\t\t\tfloat3 ambient = lerp(float3(0.28, 0.30, 0.35), float3(0.55, 0.58, 0.62), hemi);\n");
					sb.Append("\t\t\t\tfloat3 rawV = _WorldSpaceCameraPos.xyz - input.worldPos;\n");
					sb.Append("\t\t\t\tfloat3 viewDir = dot(rawV, rawV) > 1e-6 ? normalize(rawV) : float3(0.0, 0.0, 1.0);\n");
					sb.Append("\t\t\t\tfloat3 halfDir = normalize(lightDir + viewDir);\n");
					sb.Append(smoothnessProp != null
						? $"\t\t\t\tfloat smoothVal = saturate({smoothnessProp});\n"
						: "\t\t\t\tfloat smoothVal = 0.35;\n");
					sb.Append(metallicProp != null
						? $"\t\t\t\tfloat metalVal = saturate({metallicProp});\n"
						: "\t\t\t\tfloat metalVal = 0.0;\n");
					sb.Append("\t\t\t\tfloat specPow = exp2(smoothVal * 8.0 + 1.0);\n");
					sb.Append("\t\t\t\tfloat specTerm = pow(saturate(dot(n, halfDir)), specPow) * (0.04 + smoothVal * 0.45) * ndl;\n");
					sb.Append(specColorProp != null
						? $"\t\t\t\tfloat3 specTint = lerp({specColorProp}.rgb, col.rgb, metalVal);\n"
						: "\t\t\t\tfloat3 specTint = lerp(float3(1.0, 1.0, 1.0), col.rgb, metalVal);\n");
					sb.Append("\t\t\t\tfloat3 lit = col.rgb * (ambient * (1.0 - metalVal * 0.35) + ndl * 0.70 * (1.0 - metalVal * 0.5)) + specTint * specTerm;\n");
				}
				if (emissionExpr != null)
				{
					sb.Append($"\t\t\t\tlit += {emissionExpr};\n");
				}
				sb.Append(forceOpaqueAlpha
					? "\t\t\t\treturn float4(lit, 1.0);\n"
					: "\t\t\t\treturn float4(lit, col.a);\n");
			}
			else
			{
				if (emissionExpr != null)
				{
					sb.Append($"\t\t\t\tcol.rgb += {emissionExpr};\n");
				}
				sb.Append(forceOpaqueAlpha
					? "\t\t\t\treturn float4(col.rgb, 1.0);\n"
					: "\t\t\t\treturn col;\n");
			}
		}
		sb.Append("\t\t\t}\n");
		sb.Append("\t\t\tENDHLSL\n");

		return sb.ToString();
	}

	private static ShaderCategory ClassifyShader(string shaderName, string? tagRenderType, string? tagQueue, bool hasSerializedAlphaBlend)
	{
		if (shaderName.Contains("TextMeshPro", StringComparison.OrdinalIgnoreCase)
			&& shaderName.Contains("Distance Field", StringComparison.OrdinalIgnoreCase))
		{
			return ShaderCategory.TextMeshProSdf;
		}

		if (shaderName.Contains("Skybox", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("Panorama", StringComparison.OrdinalIgnoreCase)
			|| shaderName.EndsWith("/Sky", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(tagQueue, "Background", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(tagRenderType, "Background", StringComparison.OrdinalIgnoreCase))
		{
			return ShaderCategory.Skybox;
		}

		if (shaderName.StartsWith("UI/", StringComparison.OrdinalIgnoreCase)
			|| shaderName.StartsWith("Sprites/", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("Sprite", StringComparison.OrdinalIgnoreCase))
		{
			return ShaderCategory.UiOrSprite;
		}

		if (shaderName.Contains("Particle", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("Effect", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("Glow", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("VFX", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("Trail", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("Beam", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("Fx", StringComparison.OrdinalIgnoreCase))
		{
			return ShaderCategory.Particle;
		}

		if (string.Equals(tagRenderType, "TransparentCutout", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("Cutout", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("AlphaTest", StringComparison.OrdinalIgnoreCase))
		{
			return ShaderCategory.Cutout;
		}

		if (hasSerializedAlphaBlend
			|| (tagQueue != null && tagQueue.Contains("Transparent", StringComparison.OrdinalIgnoreCase))
			|| string.Equals(tagRenderType, "Transparent", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("Transparent", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("Water", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("Decal", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("Glass", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("Holo", StringComparison.OrdinalIgnoreCase)
			|| shaderName.Contains("ForceField", StringComparison.OrdinalIgnoreCase))
		{
			return ShaderCategory.Transparent;
		}

		if (shaderName.Contains("Unlit", StringComparison.OrdinalIgnoreCase)
			|| shaderName.StartsWith("Hidden/", StringComparison.OrdinalIgnoreCase))
		{
			return ShaderCategory.UnlitOpaque;
		}

		return ShaderCategory.StandardLit;
	}

	private static string? SelectPrimaryTexture2D(IReadOnlyList<ISerializedProperty> props, ShaderCategory category)
	{
		if (category == ShaderCategory.TextMeshProSdf)
		{
			string? sdfTex = FindTexture2DProperty(props, "_MainTex");
			if (sdfTex != null)
			{
				return sdfTex;
			}
		}

		// Priority 1: Explicit [MainTexture] attribute (non-hidden preferred).
		string? hiddenMainAttr = null;
		foreach (ISerializedProperty prop in props)
		{
			if (!IsUsableTexture2D(prop))
			{
				continue;
			}
			if (HasAttribute(prop, "MainTexture"))
			{
				if (!IsHideInInspector(prop))
				{
					return prop.Name.String;
				}
				hiddenMainAttr ??= prop.Name.String;
			}
		}

		// Priority 2: Preferred standard albedo/base texture names (non-hidden first).
		foreach (string preferred in PreferredMainTextures)
		{
			foreach (ISerializedProperty prop in props)
			{
				if (IsUsableTexture2D(prop) && !IsHideInInspector(prop)
					&& prop.Name.String.Equals(preferred, StringComparison.OrdinalIgnoreCase))
				{
					return prop.Name.String;
				}
			}
		}

		if (hiddenMainAttr != null)
		{
			return hiddenMainAttr;
		}

		// Priority 3: Shader Graph auto-generated Texture2D_* or albedo-like visible textures.
		foreach (ISerializedProperty prop in props)
		{
			if (!IsUsableTexture2D(prop) || IsHideInInspector(prop) || IsNormalMap(prop))
			{
				continue;
			}
			string name = prop.Name.String;
			if (name.StartsWith("Texture2D_", StringComparison.OrdinalIgnoreCase)
				|| (ContainsAny(name, "albedo", "base", "color", "diffuse", "main") && !IsAuxiliaryTextureName(name)))
			{
				return name;
			}
		}

		// Priority 4: First visible non-auxiliary 2D texture.
		foreach (ISerializedProperty prop in props)
		{
			if (!IsUsableTexture2D(prop) || IsHideInInspector(prop) || IsNormalMap(prop))
			{
				continue;
			}
			if (!IsAuxiliaryTextureName(prop.Name.String))
			{
				return prop.Name.String;
			}
		}

		// Priority 5: Hidden fallback of preferred names.
		foreach (string preferred in PreferredMainTextures)
		{
			foreach (ISerializedProperty prop in props)
			{
				if (IsUsableTexture2D(prop) && prop.Name.String.Equals(preferred, StringComparison.OrdinalIgnoreCase))
				{
					return prop.Name.String;
				}
			}
		}

		return null;
	}

	private static string? SelectPrimaryCubeTexture(IReadOnlyList<ISerializedProperty> props)
	{
		foreach (ISerializedProperty prop in props)
		{
			if (prop.GetType_() == SerializedPropertyType.Texture
				&& prop.DefTexture.TexDim == 4
				&& IsValidHlslIdentifier(prop.Name.String))
			{
				return prop.Name.String;
			}
		}
		return null;
	}

	private static string? SelectPrimaryColor(IReadOnlyList<ISerializedProperty> props, ShaderCategory category)
	{
		if (category == ShaderCategory.TextMeshProSdf)
		{
			string? face = FindColorProperty(props, "_FaceColor") ?? FindColorProperty(props, "_Color");
			if (face != null)
			{
				return face;
			}
		}

		// Priority 1: Explicit [MainColor] attribute (non-hidden preferred).
		string? hiddenMainColor = null;
		foreach (ISerializedProperty prop in props)
		{
			if (!IsUsableColor(prop))
			{
				continue;
			}
			if (HasAttribute(prop, "MainColor"))
			{
				if (!IsHideInInspector(prop))
				{
					return prop.Name.String;
				}
				hiddenMainColor ??= prop.Name.String;
			}
		}

		// Priority 2: Preferred standard color names (non-hidden first).
		foreach (string preferred in PreferredMainColors)
		{
			foreach (ISerializedProperty prop in props)
			{
				if (IsUsableColor(prop) && !IsHideInInspector(prop)
					&& prop.Name.String.Equals(preferred, StringComparison.OrdinalIgnoreCase))
				{
					return prop.Name.String;
				}
			}
		}

		if (hiddenMainColor != null)
		{
			return hiddenMainColor;
		}

		// Priority 3: Shader Graph Color_* or visible non-auxiliary color properties.
		foreach (ISerializedProperty prop in props)
		{
			if (!IsUsableColor(prop) || IsHideInInspector(prop))
			{
				continue;
			}
			string name = prop.Name.String;
			if (name.StartsWith("Color_", StringComparison.OrdinalIgnoreCase)
				|| !IsAuxiliaryColorName(name))
			{
				return name;
			}
		}

		// Priority 4: Hidden fallback of preferred names.
		foreach (string preferred in PreferredMainColors)
		{
			foreach (ISerializedProperty prop in props)
			{
				if (IsUsableColor(prop) && prop.Name.String.Equals(preferred, StringComparison.OrdinalIgnoreCase))
				{
					return prop.Name.String;
				}
			}
		}

		return null;
	}

	private static string? FindTexture2DProperty(IReadOnlyList<ISerializedProperty> props, string name)
		=> FindTexture2DPropertyObj(props, name)?.Name.String;

	private static ISerializedProperty? FindTexture2DPropertyObj(IReadOnlyList<ISerializedProperty> props, string name)
	{
		foreach (ISerializedProperty prop in props)
		{
			if (IsUsableTexture2D(prop) && prop.Name.String.Equals(name, StringComparison.OrdinalIgnoreCase))
			{
				return prop;
			}
		}
		return null;
	}

	private static string? FindColorProperty(IReadOnlyList<ISerializedProperty> props, string name)
		=> FindColorPropertyObj(props, name)?.Name.String;

	private static ISerializedProperty? FindColorPropertyObj(IReadOnlyList<ISerializedProperty> props, string name)
	{
		foreach (ISerializedProperty prop in props)
		{
			if (IsUsableColor(prop) && prop.Name.String.Equals(name, StringComparison.OrdinalIgnoreCase))
			{
				return prop;
			}
		}
		return null;
	}

	private static bool HasNumericProperty(IReadOnlyList<ISerializedProperty> props, string name)
		=> FindNumericProperty(props, name) != null;

	private static string? FindNumericProperty(IReadOnlyList<ISerializedProperty> props, string name)
	{
		foreach (ISerializedProperty prop in props)
		{
			if (prop.GetType_() is SerializedPropertyType.Float or SerializedPropertyType.Range or SerializedPropertyType.Int
				&& prop.Name.String.Equals(name, StringComparison.OrdinalIgnoreCase)
				&& IsValidHlslIdentifier(prop.Name.String))
			{
				return prop.Name.String;
			}
		}
		return null;
	}

	private static string? FindFirstNormalMapProperty(IReadOnlyList<ISerializedProperty> props)
	{
		foreach (ISerializedProperty prop in props)
		{
			if (IsUsableTexture2D(prop) && !IsHideInInspector(prop) && IsNormalMap(prop))
			{
				return prop.Name.String;
			}
		}
		return null;
	}

	private static bool IsUsableTexture2D(ISerializedProperty prop)
		=> prop.GetType_() == SerializedPropertyType.Texture
		&& prop.DefTexture.TexDim == 2
		&& IsValidHlslIdentifier(prop.Name.String);

	private static bool IsUsableColor(ISerializedProperty prop)
		=> prop.GetType_() == SerializedPropertyType.Color
		&& IsValidHlslIdentifier(prop.Name.String);

	private static bool IsHideInInspector(ISerializedProperty prop)
		=> ((SerializedPropertyFlag)prop.Flags).IsHideInInspector() || HasAttribute(prop, "HideInInspector");

	private static bool IsNormalMap(ISerializedProperty prop)
		=> ((SerializedPropertyFlag)prop.Flags).IsNormal() || HasAttribute(prop, "Normal");

	private static bool HasAttribute(ISerializedProperty prop, string attributeName)
	{
		foreach (Utf8String attr in prop.Attributes)
		{
			if (attr.String.Equals(attributeName, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		return false;
	}

	private static bool IsAuxiliaryTextureName(string name)
	{
		foreach (string keyword in AuxiliaryTextureKeywords)
		{
			if (name.Contains(keyword, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		return false;
	}

	private static bool IsAuxiliaryColorName(string name)
	{
		foreach (string keyword in AuxiliaryColorKeywords)
		{
			if (name.Contains(keyword, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		return false;
	}

	private static bool ContainsAny(string text, params string[] keywords)
	{
		foreach (string k in keywords)
		{
			if (text.Contains(k, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		return false;
	}

	private static bool IsValidHlslIdentifier(string name)
	{
		if (string.IsNullOrEmpty(name))
		{
			return false;
		}
		if (!(char.IsAsciiLetter(name[0]) || name[0] == '_'))
		{
			return false;
		}
		for (int i = 1; i < name.Length; i++)
		{
			if (!(char.IsAsciiLetterOrDigit(name[i]) || name[i] == '_'))
			{
				return false;
			}
		}
		return true;
	}

	private static void Export(ISerializedProperties _this, TextWriter writer)
	{
		writer.WriteIndent(1);
		writer.Write("Properties {\n");
		foreach (ISerializedProperty prop in _this.Props)
		{
			Export(prop, writer);
		}
		writer.WriteIndent(1);
		writer.Write("}\n");
	}

	private static void Export(ISerializedProperty _this, TextWriter writer)
	{
		writer.WriteIndent(2);
		foreach (Utf8String attribute in _this.Attributes)
		{
			writer.Write($"[{attribute}] ");
		}
		SerializedPropertyFlag flags = (SerializedPropertyFlag)_this.Flags;
		if (flags.IsHideInInspector())
		{
			writer.Write("[HideInInspector] ");
		}
		if (flags.IsPerRendererData())
		{
			writer.Write("[PerRendererData] ");
		}
		if (flags.IsNoScaleOffset())
		{
			writer.Write("[NoScaleOffset] ");
		}
		if (flags.IsNormal())
		{
			writer.Write("[Normal] ");
		}
		if (flags.IsHDR())
		{
			writer.Write("[HDR] ");
		}
		if (flags.IsGamma())
		{
			writer.Write("[Gamma] ");
		}

		writer.Write($"{_this.Name} (\"{_this.Description}\", ");

		switch (_this.GetType_())
		{
			case SerializedPropertyType.Color:
				writer.Write("Color");
				break;

			case SerializedPropertyType.Vector:
				writer.Write("Vector");
				break;

			case SerializedPropertyType.Float:
				writer.Write("Float");
				break;

			case SerializedPropertyType.Range:
				writer.Write($"Range({_this.DefValue_1_.ToStringInvariant()}, {_this.DefValue_2_.ToStringInvariant()})");
				break;

			case SerializedPropertyType.Texture:
				switch (_this.DefTexture.TexDim)
				{
					case 1:
						writer.Write("any");
						break;
					case 2:
						writer.Write("2D");
						break;
					case 3:
						writer.Write("3D");
						break;
					case 4:
						writer.Write("Cube");
						break;
					case 5:
						writer.Write("2DArray");
						break;
					case 6:
						writer.Write("CubeArray");
						break;
					default:
						throw new NotSupportedException("Texture dimension isn't supported");

				}
				break;

			case SerializedPropertyType.Int:
				writer.Write("Int");
				break;

			default:
				throw new NotSupportedException($"Serialized property type {_this.Type} isn't supported");
		}
		writer.Write(") = ");

		switch (_this.GetType_())
		{
			case SerializedPropertyType.Color:
			case SerializedPropertyType.Vector:
				writer.Write($"({_this.DefValue_0_.ToStringInvariant()},{_this.DefValue_1_.ToStringInvariant()},{_this.DefValue_2_.ToStringInvariant()},{_this.DefValue_3_.ToStringInvariant()})");
				break;

			case SerializedPropertyType.Float:
			case SerializedPropertyType.Range:
			case SerializedPropertyType.Int:
				writer.Write(_this.DefValue_0_.ToStringInvariant());
				break;

			case SerializedPropertyType.Texture:
				writer.Write($"\"{_this.DefTexture.DefaultName}\" {{}}");
				break;

			default:
				throw new NotSupportedException($"Serialized property type {_this.Type} isn't supported");
		}
		writer.Write('\n');
	}
}
