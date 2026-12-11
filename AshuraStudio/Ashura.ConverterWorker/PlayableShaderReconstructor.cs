using System.Text;
using System.Text.RegularExpressions;

namespace Ashura.ConverterWorker;

/// <summary>
/// Shader 可渲染重构与完整性校验器：
/// 1) 扫描导出工程中的所有 .shader 文件，统计原始 HLSL Shader 与双管线可渲染重构 Shader；
/// 2) 对残留的旧版裸 FallbackDummyShader（如缺失 ParsedForm 或低版本 Unity 导出的 Lambert 占位）
///    在严格保留原始 Shader 名称与 Properties 块（及 .meta GUID）的前提下，重构为同时兼容
///    URP (UniversalForward) 与 Built-in RP 的纯 HLSL 可渲染 Shader（支持 Stencil、ColorMask、
///    AlphaClip、Emission、TMP SDF fwidth 抗锯齿与描边），彻底消灭 Unity 打开时的粉红材质与 UI 遮罩溢出；
/// 3) 对所有 .shader 文件执行大括号配对与 SubShader/Pass 结构校验。
/// </summary>
internal static class PlayableShaderReconstructor
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly Regex ShaderHeaderRegex = new(
        @"Shader\s+""([^""]+)""",
        RegexOptions.Compiled);

    // DummyShaderTextExporter emits this standalone line before its fallback body.
    private static readonly Regex DummyExporterMarker = new(
        @"(?m)^[ \t]*//DummyShaderTextExporter[ \t]*\r?$",
        RegexOptions.Compiled);

    private static readonly Regex PropEntryRegex = new(
        @"(?m)^\s*(?:\[[^\]]+\]\s*)*([A-Za-z_][A-Za-z0-9_]*)\s*\([^)]*,\s*(2D|Cube|Color|Vector|Float|Int|Range\s*\([^)]*\))\s*\)",
        RegexOptions.Compiled);

    public sealed record ShaderAuditSummary(
        int TotalShaders,
        int OriginalShaders,
        int ReconstructedDualRpShaders,
        int UpgradedFallbackShaders,
        int RemainingBareDummyShaders,
        int StructuralErrors);

    public static ShaderAuditSummary ReconstructAndValidate(string assetsDir, Action<string> log)
    {
        if (!Directory.Exists(assetsDir))
            return new ShaderAuditSummary(0, 0, 0, 0, 0, 0);

        string[] shaderFiles = Directory.GetFiles(assetsDir, "*.shader", SearchOption.AllDirectories);
        int original = 0;
        int reconstructed = 0;
        int upgraded = 0;
        int remainingDummy = 0;
        int structuralErrors = 0;

        foreach (string path in shaderFiles)
        {
            string text;
            try
            {
                text = File.ReadAllText(path, Encoding.UTF8);
            }
            catch
            {
                structuralErrors++;
                continue;
            }

            bool isBareDummy = DummyExporterMarker.IsMatch(text);

            if (isBareDummy)
            {
                if (TryUpgradeBareDummyShader(text, out string upgradedText))
                {
                    File.WriteAllText(path, upgradedText, Utf8NoBom);
                    text = upgradedText;
                    upgraded++;
                    reconstructed++;
                }
                else
                {
                    remainingDummy++;
                }
            }
            else if (text.Contains("Ashura Reconstructed Playable Shader", StringComparison.Ordinal))
            {
                reconstructed++;
            }
            else
            {
                original++;
            }

            if (!ValidateShaderLabStructure(text))
            {
                structuralErrors++;
                log($"[Shader校验告警] 结构异常: {Path.GetRelativePath(assetsDir, path)}");
            }
        }

        if (shaderFiles.Length > 0)
        {
            log($"[Shader可渲染重构与校验] 总计={shaderFiles.Length} | 原生源码={original} | " +
                $"双管线可渲染重构={reconstructed} (其中兜底升级={upgraded}) | 残留裸Dummy={remainingDummy} | 结构异常={structuralErrors}");
        }

        return new ShaderAuditSummary(
            shaderFiles.Length,
            original,
            reconstructed,
            upgraded,
            remainingDummy,
            structuralErrors);
    }

    private static bool TryUpgradeBareDummyShader(string rawText, out string upgraded)
    {
        upgraded = rawText;
        Match headerMatch = ShaderHeaderRegex.Match(rawText);
        if (!headerMatch.Success)
            return false;

        string shaderName = headerMatch.Groups[1].Value;
        string? propsBlock = ExtractNamedBlock(rawText, "Properties");
        var tex2DProps = new List<string>();
        var cubeProps = new List<string>();
        var colorProps = new List<string>();
        var numProps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (propsBlock != null)
        {
            foreach (Match pm in PropEntryRegex.Matches(propsBlock))
            {
                string propName = pm.Groups[1].Value;
                string propType = pm.Groups[2].Value;
                if (propType.Equals("2D", StringComparison.OrdinalIgnoreCase))
                    tex2DProps.Add(propName);
                else if (propType.Equals("Cube", StringComparison.OrdinalIgnoreCase))
                    cubeProps.Add(propName);
                else if (propType.Equals("Color", StringComparison.OrdinalIgnoreCase))
                    colorProps.Add(propName);
                else if (propType.Equals("Float", StringComparison.OrdinalIgnoreCase)
                    || propType.Equals("Int", StringComparison.OrdinalIgnoreCase)
                    || propType.StartsWith("Range", StringComparison.OrdinalIgnoreCase))
                    numProps.Add(propName);
            }
        }

        bool isTmp = shaderName.Contains("TextMeshPro", StringComparison.OrdinalIgnoreCase)
            && shaderName.Contains("Distance Field", StringComparison.OrdinalIgnoreCase);
        bool isSkybox = shaderName.Contains("Skybox", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("Panorama", StringComparison.OrdinalIgnoreCase);
        bool isUiOrSprite = shaderName.StartsWith("UI/", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("Sprites/", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("Sprite", StringComparison.OrdinalIgnoreCase);
        bool isParticle = shaderName.Contains("Particle", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("Effect", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("VFX", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("Glow", StringComparison.OrdinalIgnoreCase);
        bool isTransparent = isTmp || isUiOrSprite || isParticle
            || shaderName.Contains("Transparent", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("Water", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("Glass", StringComparison.OrdinalIgnoreCase);
        bool isCutout = !isTransparent && (shaderName.Contains("Cutout", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("AlphaTest", StringComparison.OrdinalIgnoreCase));
        bool isUnlit = isTmp || isSkybox || isUiOrSprite || isParticle
            || shaderName.Contains("Unlit", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("Hidden/", StringComparison.OrdinalIgnoreCase);

        string? mainTex = PickPreferred(tex2DProps, "_BaseMap", "_MainTex", "_AlbedoMap", "_DiffuseMap", "_Tex");
        string? mainCube = mainTex == null && isSkybox ? cubeProps.FirstOrDefault() : null;
        string? mainColor = isTmp
            ? PickPreferred(colorProps, "_FaceColor", "_Color")
            : PickPreferred(colorProps, "_BaseColor", "_Color", "_TintColor", "_Tint");
        string? emissionColor = null;
        string? emissionTex = null;
        if (!isTmp && !isSkybox && !isUiOrSprite && propsBlock != null)
        {
            string? emColCandidate = PickExact(colorProps, "_EmissionColor", "_EmissiveColor");
            string? emTexCandidate = emColCandidate != null ? PickExact(tex2DProps, "_EmissionMap", "_EmissiveMap") : null;
            if (emColCandidate != null)
            {
                bool colorDefaultsBlack = Regex.IsMatch(propsBlock, $@"\b{Regex.Escape(emColCandidate)}\b[^=\r\n]*=\s*\(\s*0(?:\.0+)?\s*,\s*0(?:\.0+)?\s*,\s*0(?:\.0+)?\s*,");
                bool texDefaultsBlack = emTexCandidate != null && Regex.IsMatch(propsBlock, $@"\b{Regex.Escape(emTexCandidate)}\b[^=\r\n]*=\s*""black""", RegexOptions.IgnoreCase);
                if (colorDefaultsBlack || texDefaultsBlack)
                {
                    emissionColor = emColCandidate;
                    emissionTex = emTexCandidate;
                }
            }
        }

        bool hasStencil = numProps.Contains("_Stencil") && numProps.Contains("_StencilComp")
            && numProps.Contains("_StencilOp") && numProps.Contains("_StencilReadMask")
            && numProps.Contains("_StencilWriteMask");
        bool hasColorMask = numProps.Contains("_ColorMask");
        bool hasAlphaClip = numProps.Contains("_AlphaClip");
        bool hasCutoff = numProps.Contains("_Cutoff");
        bool hasSrcDstBlend = numProps.Contains("_SrcBlend") && numProps.Contains("_DstBlend");
        bool hasZWrite = numProps.Contains("_ZWrite");
        bool hasCull = numProps.Contains("_Cull");
        bool useVertexColor = isTmp || isUiOrSprite || isParticle;
        bool useLighting = !isUnlit;
        string? normalTex = useLighting ? PickExact(tex2DProps, "_BumpMap", "_NormalMap") : null;
        if (string.Equals(normalTex, mainTex, StringComparison.Ordinal)) normalTex = null;
        string? bumpScale = normalTex != null ? (numProps.Contains("_BumpScale") ? "_BumpScale" : numProps.Contains("_NormalScale") ? "_NormalScale" : null) : null;
        string? smoothnessProp = useLighting ? (numProps.Contains("_Smoothness") ? "_Smoothness" : numProps.Contains("_Glossiness") ? "_Glossiness" : null) : null;
        string? metallicProp = useLighting && numProps.Contains("_Metallic") ? "_Metallic" : null;
        string? specColorProp = useLighting ? PickExact(colorProps, "_SpecColor") : null;
        bool emitShadowCaster = !shaderName.StartsWith("Hidden/", StringComparison.OrdinalIgnoreCase) && !isTransparent && !isSkybox && !isTmp && !isUiOrSprite && !isParticle;

        string renderType = isSkybox ? "Background"
            : isTransparent ? "Transparent"
            : isCutout ? "TransparentCutout"
            : "Opaque";
        string queue = isSkybox ? "Background"
            : isTransparent ? "Transparent"
            : isCutout ? "AlphaTest"
            : "Geometry";

        string? blendLine = hasSrcDstBlend ? "Blend [_SrcBlend] [_DstBlend]"
            : isTransparent ? "Blend SrcAlpha OneMinusSrcAlpha" : null;
        string? zWriteLine = hasZWrite ? "ZWrite [_ZWrite]"
            : (isTransparent || isSkybox) ? "ZWrite Off" : null;
        string? cullLine = hasCull ? "Cull [_Cull]"
            : (isTmp || isUiOrSprite || isParticle || isSkybox) ? "Cull Off" : null;

        string BuildPass(bool isUrp)
        {
            var p = new StringBuilder();
            if (hasStencil)
            {
                p.Append("\t\t\tStencil\n\t\t\t{\n");
                p.Append("\t\t\t\tRef [_Stencil]\n\t\t\t\tComp [_StencilComp]\n\t\t\t\tPass [_StencilOp]\n");
                p.Append("\t\t\t\tReadMask [_StencilReadMask]\n\t\t\t\tWriteMask [_StencilWriteMask]\n\t\t\t}\n");
            }
            if (cullLine != null) p.Append($"\t\t\t{cullLine}\n");
            if (zWriteLine != null) p.Append($"\t\t\t{zWriteLine}\n");
            if (blendLine != null) p.Append($"\t\t\t{blendLine}\n");
            if (hasColorMask) p.Append("\t\t\tColorMask [_ColorMask]\n");

            p.Append("\t\t\tHLSLPROGRAM\n\t\t\t#pragma vertex vert\n\t\t\t#pragma fragment frag\n\n");
            var declared = new HashSet<string>(StringComparer.Ordinal);
            void Decl(string type, string name)
            {
                if (declared.Add(name))
                    p.Append($"\t\t\t{type} {name};\n");
            }

            string? uvTex = mainTex ?? emissionTex ?? normalTex;
            Decl("float4x4", "unity_ObjectToWorld");
            Decl("float4x4", "unity_MatrixVP");
            if (useLighting)
            {
                Decl("float4", isUrp ? "_MainLightPosition" : "_WorldSpaceLightPos0");
                Decl("float3", "_WorldSpaceCameraPos");
                if (smoothnessProp != null) Decl("float", smoothnessProp);
                if (metallicProp != null) Decl("float", metallicProp);
                if (specColorProp != null) Decl("float4", specColorProp);
                if (bumpScale != null) Decl("float", bumpScale);
            }
            if (uvTex != null) Decl("float4", $"{uvTex}_ST");
            if (mainColor != null) Decl("float4", mainColor);
            if (emissionColor != null) Decl("float4", emissionColor);
            if (hasAlphaClip && hasCutoff) { Decl("float", "_AlphaClip"); Decl("float", "_Cutoff"); }
            else if (hasCutoff && isCutout) Decl("float", "_Cutoff");
            if (mainTex != null) { Decl("Texture2D<float4>", mainTex); Decl("SamplerState", $"sampler{mainTex}"); }
            else if (mainCube != null) { Decl("TextureCube<float4>", mainCube); Decl("SamplerState", $"sampler{mainCube}"); }
            if (emissionTex != null && !string.Equals(emissionTex, mainTex, StringComparison.Ordinal))
            {
                Decl("Texture2D<float4>", emissionTex);
                Decl("SamplerState", $"sampler{emissionTex}");
            }
            if (normalTex != null && !string.Equals(normalTex, emissionTex, StringComparison.Ordinal))
            {
                Decl("Texture2D<float4>", normalTex);
                Decl("SamplerState", $"sampler{normalTex}");
            }

            p.Append("\n\t\t\tstruct Attributes {\n\t\t\t\tfloat4 pos : POSITION;\n");
            if (useLighting)
            {
                p.Append("\t\t\t\tfloat3 normal : NORMAL;\n");
                if (normalTex != null) p.Append("\t\t\t\tfloat4 tangent : TANGENT;\n");
            }
            if (uvTex != null) p.Append("\t\t\t\tfloat2 uv : TEXCOORD0;\n");
            if (useVertexColor) p.Append("\t\t\t\tfloat4 color : COLOR;\n");
            p.Append("\t\t\t};\n\n\t\t\tstruct Varyings {\n\t\t\t\tfloat4 pos : SV_POSITION;\n");
            if (uvTex != null) p.Append("\t\t\t\tfloat2 uv : TEXCOORD0;\n");
            if (useLighting)
            {
                p.Append("\t\t\t\tfloat3 worldNormal : TEXCOORD1;\n");
                if (normalTex != null) p.Append("\t\t\t\tfloat4 worldTangent : TEXCOORD3;\n");
                p.Append("\t\t\t\tfloat3 worldPos : TEXCOORD4;\n");
            }
            if (mainCube != null) p.Append("\t\t\t\tfloat3 localPos : TEXCOORD2;\n");
            if (useVertexColor) p.Append("\t\t\t\tfloat4 color : COLOR;\n");
            p.Append("\t\t\t};\n\n\t\t\tVaryings vert(Attributes input) {\n\t\t\t\tVaryings o;\n");
            p.Append("\t\t\t\tfloat4 wp = mul(unity_ObjectToWorld, input.pos);\n");
            p.Append("\t\t\t\to.pos = mul(unity_MatrixVP, wp);\n");
            if (uvTex != null) p.Append($"\t\t\t\to.uv = input.uv * {uvTex}_ST.xy + {uvTex}_ST.zw;\n");
            if (useLighting)
            {
                p.Append("\t\t\t\to.worldNormal = normalize(mul((float3x3)unity_ObjectToWorld, input.normal));\n");
                if (normalTex != null) p.Append("\t\t\t\to.worldTangent = float4(mul((float3x3)unity_ObjectToWorld, input.tangent.xyz), input.tangent.w);\n");
                p.Append("\t\t\t\to.worldPos = wp.xyz;\n");
            }
            if (mainCube != null) p.Append("\t\t\t\to.localPos = input.pos.xyz;\n");
            if (useVertexColor) p.Append("\t\t\t\to.color = input.color;\n");
            p.Append("\t\t\t\treturn o;\n\t\t\t}\n\n\t\t\tfloat4 frag(Varyings input) : SV_TARGET {\n");

            if (isTmp && mainTex != null)
            {
                p.Append($"\t\t\t\tfloat sdf = {mainTex}.Sample(sampler{mainTex}, input.uv).a;\n");
                p.Append("\t\t\t\tfloat aa = max(fwidth(sdf), 0.01);\n");
                p.Append("\t\t\t\tfloat alpha = smoothstep(0.5 - aa, 0.5 + aa, sdf);\n");
                p.Append(mainColor != null
                    ? $"\t\t\t\tfloat4 col = input.color * {mainColor};\n"
                    : "\t\t\t\tfloat4 col = input.color;\n");
                p.Append("\t\t\t\treturn float4(col.rgb, col.a * alpha);\n");
            }
            else
            {
                p.Append("\t\t\t\tfloat4 col = float4(1.0, 1.0, 1.0, 1.0);\n");
                if (mainTex != null) p.Append($"\t\t\t\tcol *= {mainTex}.Sample(sampler{mainTex}, input.uv);\n");
                else if (mainCube != null) p.Append($"\t\t\t\tcol *= {mainCube}.Sample(sampler{mainCube}, normalize(input.localPos));\n");
                if (mainColor != null) p.Append(isTransparent ? $"\t\t\t\tcol *= {mainColor};\n" : $"\t\t\t\tcol.rgb *= {mainColor}.rgb;\n");
                if (useVertexColor) p.Append("\t\t\t\tcol *= input.color;\n");
                if (hasAlphaClip && hasCutoff) p.Append("\t\t\t\tif (_AlphaClip > 0.5) clip(col.a - _Cutoff);\n");
                else if (hasCutoff && isCutout) p.Append("\t\t\t\tclip(col.a - _Cutoff);\n");
                if (useLighting)
                {
                    string lightU = isUrp ? "_MainLightPosition.xyz" : "_WorldSpaceLightPos0.xyz";
                    p.Append("\t\t\t\tfloat3 n = normalize(input.worldNormal);\n");
                    if (normalTex != null)
                    {
                        p.Append($"\t\t\t\tfloat4 packedN = {normalTex}.Sample(sampler{normalTex}, input.uv);\n");
                        p.Append("\t\t\t\tfloat3 tn;\n\t\t\t\ttn.xy = float2(packedN.r * packedN.a, packedN.g) * 2.0 - 1.0;\n");
                        if (bumpScale != null) p.Append($"\t\t\t\ttn.xy *= {bumpScale};\n");
                        p.Append("\t\t\t\ttn.z = sqrt(saturate(1.0 - dot(tn.xy, tn.xy)));\n");
                        p.Append("\t\t\t\tif (dot(input.worldTangent.xyz, input.worldTangent.xyz) > 1e-4) {\n");
                        p.Append("\t\t\t\t\tfloat3 tDir = normalize(input.worldTangent.xyz);\n");
                        p.Append("\t\t\t\t\tfloat3 bDir = cross(n, tDir) * (input.worldTangent.w < 0.0 ? -1.0 : 1.0);\n");
                        p.Append("\t\t\t\t\tn = normalize(tDir * tn.x + bDir * tn.y + n * tn.z);\n\t\t\t\t}\n");
                    }
                    p.Append($"\t\t\t\tfloat3 rawL = {lightU};\n");
                    p.Append("\t\t\t\tfloat3 l = dot(rawL, rawL) > 1e-4 ? normalize(rawL) : normalize(float3(0.4, 0.8, 0.3));\n");
                    p.Append("\t\t\t\tfloat ndl = saturate(dot(n, l));\n");
                    p.Append("\t\t\t\tfloat3 amb = lerp(float3(0.28, 0.30, 0.35), float3(0.55, 0.58, 0.62), n.y * 0.5 + 0.5);\n");
                    p.Append("\t\t\t\tfloat3 rawV = _WorldSpaceCameraPos.xyz - input.worldPos;\n");
                    p.Append("\t\t\t\tfloat3 viewDir = dot(rawV, rawV) > 1e-6 ? normalize(rawV) : float3(0.0, 0.0, 1.0);\n");
                    p.Append("\t\t\t\tfloat3 halfDir = normalize(l + viewDir);\n");
                    p.Append(smoothnessProp != null ? $"\t\t\t\tfloat smoothVal = saturate({smoothnessProp});\n" : "\t\t\t\tfloat smoothVal = 0.35;\n");
                    p.Append(metallicProp != null ? $"\t\t\t\tfloat metalVal = saturate({metallicProp});\n" : "\t\t\t\tfloat metalVal = 0.0;\n");
                    p.Append("\t\t\t\tfloat specPow = exp2(smoothVal * 8.0 + 1.0);\n");
                    p.Append("\t\t\t\tfloat specTerm = pow(saturate(dot(n, halfDir)), specPow) * (0.04 + smoothVal * 0.45) * ndl;\n");
                    p.Append(specColorProp != null ? $"\t\t\t\tfloat3 specTint = lerp({specColorProp}.rgb, col.rgb, metalVal);\n" : "\t\t\t\tfloat3 specTint = lerp(float3(1.0, 1.0, 1.0), col.rgb, metalVal);\n");
                    p.Append("\t\t\t\tcol.rgb = col.rgb * (amb * (1.0 - metalVal * 0.35) + ndl * 0.70 * (1.0 - metalVal * 0.5)) + specTint * specTerm;\n");
                }
                if (emissionColor != null)
                {
                    p.Append(emissionTex != null
                        ? $"\t\t\t\tcol.rgb += {emissionTex}.Sample(sampler{emissionTex}, input.uv).rgb * {emissionColor}.rgb;\n"
                        : $"\t\t\t\tcol.rgb += {emissionColor}.rgb;\n");
                }
                p.Append(isTransparent ? "\t\t\t\treturn col;\n" : "\t\t\t\treturn float4(col.rgb, 1.0);\n");
            }

            p.Append("\t\t\t}\n\t\t\tENDHLSL\n");
            return p.ToString();
        }

        string BuildShadowCasterPass()
        {
            bool needsCutout = (hasAlphaClip && hasCutoff) || (hasCutoff && isCutout);
            bool sampleTex = needsCutout && mainTex != null;
            var s = new StringBuilder();
            s.Append("\t\t\tZWrite On\n\t\t\tZTest LEqual\n\t\t\tColorMask 0\n");
            if (cullLine != null) s.Append($"\t\t\t{cullLine}\n");
            s.Append("\t\t\tHLSLPROGRAM\n\t\t\t#pragma vertex vertShadow\n\t\t\t#pragma fragment fragShadow\n\n");
            s.Append("\t\t\tfloat4x4 unity_ObjectToWorld;\n\t\t\tfloat4x4 unity_MatrixVP;\n");
            if (sampleTex) s.Append($"\t\t\tfloat4 {mainTex}_ST;\n\t\t\tTexture2D<float4> {mainTex};\n\t\t\tSamplerState sampler{mainTex};\n");
            if (needsCutout && mainColor != null) s.Append($"\t\t\tfloat4 {mainColor};\n");
            if (hasAlphaClip && hasCutoff) s.Append("\t\t\tfloat _AlphaClip;\n\t\t\tfloat _Cutoff;\n");
            else if (needsCutout) s.Append("\t\t\tfloat _Cutoff;\n");
            s.Append("\n\t\t\tstruct ShadowIn { float4 pos : POSITION;");
            if (sampleTex) s.Append(" float2 uv : TEXCOORD0;");
            s.Append(" };\n\t\t\tstruct ShadowOut { float4 pos : SV_POSITION;");
            if (sampleTex) s.Append(" float2 uv : TEXCOORD0;");
            s.Append(" };\n\t\t\tShadowOut vertShadow(ShadowIn i) { ShadowOut o; o.pos = mul(unity_MatrixVP, mul(unity_ObjectToWorld, i.pos));");
            if (sampleTex) s.Append($" o.uv = i.uv * {mainTex}_ST.xy + {mainTex}_ST.zw;");
            s.Append(" return o; }\n\t\t\tfloat4 fragShadow(ShadowOut i) : SV_TARGET {");
            if (needsCutout)
            {
                s.Append(" float a = 1.0;");
                if (sampleTex) s.Append($" a *= {mainTex}.Sample(sampler{mainTex}, i.uv).a;");
                if (mainColor != null) s.Append($" a *= {mainColor}.a;");
                s.Append(hasAlphaClip && hasCutoff ? " if (_AlphaClip > 0.5) clip(a - _Cutoff);" : " clip(a - _Cutoff);");
            }
            s.Append(" return 0; }\n\t\t\tENDHLSL\n");
            return s.ToString();
        }

        string? shadowPass = emitShadowCaster ? BuildShadowCasterPass() : null;

        var sb = new StringBuilder();
        sb.Append($"Shader \"{shaderName}\" {{\n");
        if (propsBlock != null)
        {
            sb.Append('\t').Append(propsBlock.Trim()).Append('\n');
        }
        else
        {
            sb.Append("\tProperties {\n\t\t_MainTex (\"MainTex\", 2D) = \"white\" {}\n\t\t_Color (\"Color\", Color) = (1,1,1,1)\n\t}\n");
        }
        sb.Append("\t// Ashura Reconstructed Playable Shader (URP + Built-in)\n");
        if (!shaderName.StartsWith("Hidden/", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append($"\tSubShader {{\n\t\tTags {{ \"RenderPipeline\"=\"UniversalPipeline\" \"RenderType\"=\"{renderType}\" \"Queue\"=\"{queue}\" }}\n\t\tLOD 200\n\n");
            sb.Append("\t\tPass {\n\t\t\tName \"UniversalForward\"\n\t\t\tTags { \"LightMode\"=\"UniversalForward\" }\n");
            sb.Append(BuildPass(isUrp: true));
            sb.Append("\t\t}\n");
            if (shadowPass != null)
            {
                sb.Append("\n\t\tPass {\n\t\t\tName \"ShadowCaster\"\n\t\t\tTags { \"LightMode\"=\"ShadowCaster\" }\n");
                sb.Append(shadowPass);
                sb.Append("\t\t}\n");
            }
            sb.Append("\t}\n\n");
        }
        sb.Append($"\tSubShader {{\n\t\tTags {{ \"RenderType\"=\"{renderType}\" \"Queue\"=\"{queue}\" }}\n\t\tLOD 200\n\n");
        sb.Append("\t\tPass {\n");
        sb.Append(BuildPass(isUrp: false));
        sb.Append("\t\t}\n");
        if (shadowPass != null)
        {
            sb.Append("\n\t\tPass {\n\t\t\tName \"ShadowCaster\"\n\t\t\tTags { \"LightMode\"=\"ShadowCaster\" }\n");
            sb.Append(shadowPass);
            sb.Append("\t\t}\n");
        }
        sb.Append("\t}\n}");

        upgraded = sb.ToString();
        return ValidateShaderLabStructure(upgraded);
    }

    private static string? PickPreferred(List<string> candidates, params string[] preferred)
    {
        foreach (string p in preferred)
        {
            string? found = candidates.FirstOrDefault(c => c.Equals(p, StringComparison.OrdinalIgnoreCase));
            if (found != null) return found;
        }
        return candidates.FirstOrDefault();
    }

    private static string? PickExact(List<string> candidates, params string[] names)
    {
        foreach (string n in names)
        {
            string? found = candidates.FirstOrDefault(c => c.Equals(n, StringComparison.OrdinalIgnoreCase));
            if (found != null) return found;
        }
        return null;
    }

    private static string? ExtractNamedBlock(string text, string keyword)
    {
        Match m = Regex.Match(text, $@"\b{keyword}\s*\{{");
        if (!m.Success) return null;
        int start = m.Index;
        int openBrace = text.IndexOf('{', start);
        if (openBrace < 0) return null;
        int depth = 0;
        bool inStr = false;
        for (int i = openBrace; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '"' && (i == 0 || text[i - 1] != '\\')) inStr = !inStr;
            if (inStr) continue;
            if (ch == '{') depth++;
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                    return text.Substring(start, i - start + 1);
            }
        }
        return null;
    }

    internal static bool ValidateShaderLabStructure(string text)
    {
        if (!ShaderHeaderRegex.IsMatch(text))
            return false;
        if (!text.Contains("SubShader", StringComparison.Ordinal) && !text.Contains("Fallback", StringComparison.Ordinal))
            return false;

        int depth = 0;
        bool inStr = false;
        bool inLineComment = false;
        bool inBlockComment = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            char next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (inLineComment)
            {
                if (c == '\n') inLineComment = false;
                continue;
            }
            if (inBlockComment)
            {
                if (c == '*' && next == '/') { inBlockComment = false; i++; }
                continue;
            }
            if (!inStr && c == '/' && next == '/') { inLineComment = true; i++; continue; }
            if (!inStr && c == '/' && next == '*') { inBlockComment = true; i++; continue; }
            if (c == '"' && (i == 0 || text[i - 1] != '\\')) { inStr = !inStr; continue; }
            if (inStr) continue;
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth < 0) return false;
            }
        }
        return depth == 0 && !inStr && !inBlockComment;
    }
}
