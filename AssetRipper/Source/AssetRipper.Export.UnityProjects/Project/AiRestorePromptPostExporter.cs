using AsmResolver.DotNet;
using AssetRipper.Export.Configuration;
using AssetRipper.Import.Logging;
using AssetRipper.Import.Structure.Assembly;
using AssetRipper.Processing;
using System.Text;
using System.Text.RegularExpressions;

namespace AssetRipper.Export.UnityProjects.Project;

/// <summary>
/// Generates a tailored, ready-to-use <c>AI_RESTORE_PROMPT.md</c> in the exported Unity project root
/// so another coding AI can finish restoring remaining decompilation gaps, fix all compile/visual/audio/runtime issues,
/// faithfully reproduce and verify 100% of the original gameplay features, and produce a verified playable build.
/// </summary>
public sealed class AiRestorePromptPostExporter : IPostExporter
{
	private static readonly (string Prefix, string UpmPackage)[] KnownUpmMappings =
	[
		("Unity.RenderPipelines.Universal", "com.unity.render-pipelines.universal"),
		("Unity.RenderPipeline.Universal", "com.unity.render-pipelines.universal"),
		("Unity.RenderPipelines.HighDefinition", "com.unity.render-pipelines.high-definition"),
		("Unity.RenderPipelines.Core", "com.unity.render-pipelines.core"),
		("Unity.Postprocessing", "com.unity.postprocessing"),
		("UnityEngine.UI", "com.unity.ugui"),
		("Unity.TextMeshPro", "com.unity.textmeshpro"),
		("Cinemachine", "com.unity.cinemachine"),
		("Unity.Cinemachine", "com.unity.cinemachine"),
		("Unity.InputSystem", "com.unity.inputsystem"),
		("Unity.Timeline", "com.unity.timeline"),
		("Unity.Animation.Rigging", "com.unity.animation.rigging"),
		("Unity.Splines", "com.unity.splines"),
		("Unity.Burst", "com.unity.burst"),
		("Unity.Mathematics", "com.unity.mathematics"),
		("Unity.Collections", "com.unity.collections"),
		("Unity.Addressables", "com.unity.addressables"),
		("Unity.ResourceManager", "com.unity.addressables"),
		("Unity.AI.Navigation", "com.unity.ai.navigation"),
		("Unity.ProBuilder", "com.unity.probuilder"),
		("Unity.VisualEffectGraph", "com.unity.visualeffectgraph"),
		("Unity.2D.", "com.unity.feature.2d"),
		("Newtonsoft.Json", "com.unity.nuget.newtonsoft-json"),
	];

	private static readonly (string Pattern, string Label)[] KnownRuntimeFrameworks =
	[
		("YooAsset", "YooAsset（动态资源加载框架，需适配本地索引与真机 AssetBundle）"),
		("Addressables", "Addressables（动态寻址资源框架，需适配本地与真机打包）"),
		("spine-unity", "Spine（注意核查 PMA 预乘贴图 alphaIsTransparency 与 Shader）"),
		("spine-csharp", "Spine Runtime"),
		("AudioForge", "AudioForge（注意加载主配置 + runtime_activation_manifest 全部增量音频模块）"),
		("FMOD", "FMOD（音频中间件，需核验银行加载或本地替换）"),
		("Wwise", "Wwise（音频中间件，需核验音频事件映射）"),
		("EasySave", "EasySave3（存档框架，需核验 persistentDataPath 读写与删档重置）"),
		("MemoryPack", "MemoryPack（二进制序列化，IL2CPP 下需 link.xml 保护与 Formatter 注册）"),
		("Luban", "Luban（二进制/JSON 配置表，需核验 StreamingAssets 配置完整加载）"),
		("Coffee.UIParticle", "Coffee.UIParticle（UI 粒子特效，依赖真实特效 Shader 与 UI 裁剪）"),
		("DOTween", "DOTween（补间动画，需确认热更/IL2CPP 兼容）"),
		("UniTask", "UniTask（异步任务框架）"),
		("HybridCLR", "HybridCLR / 热更架构（单机化后直接本地程序集加载）"),
		("LeanTouch", "LeanTouch（触屏/鼠标手势输入，需核验 Editor 与真机输入均生效）"),
	];

	private static readonly Regex CoroutineStubRegex = new(@"public\s+abstract\s+class\s+_\w+_d__\d+", RegexOptions.Compiled);
	private static readonly Regex BoolNullRegex = new(@"\(\(!\w+\)\s*\?\s*1\s*:\s*0\)\s*==\s*null", RegexOptions.Compiled);
	private static readonly Regex PointerOffsetRegex = new(@"\bthis\s*\+\s*\d+", RegexOptions.Compiled);
	private static readonly Regex BaseCtorRegex = new(@"\bbase\._ctor\(", RegexOptions.Compiled);
	private static readonly Regex AnimScriptGuidRegex = new(@"script:\s*\{fileID:\s*11500000,\s*guid:\s*([0-9a-fA-F]{32})", RegexOptions.Compiled);

	public void DoPostExport(GameData gameData, FullConfiguration settings, FileSystem fileSystem)
	{
		try
		{
			Logger.Info(LogCategory.Export, "Generating AI_RESTORE_PROMPT.md...");
			string promptContent = BuildPrompt(gameData, settings, fileSystem);
			string outputPath = fileSystem.Path.Join(settings.ProjectRootPath, "AI_RESTORE_PROMPT.md");
			fileSystem.Directory.Create(settings.ProjectRootPath);
			using Stream stream = fileSystem.File.Create(outputPath);
			using StreamWriter writer = new(stream, new UTF8Encoding(false));
			writer.Write(promptContent);
		}
		catch (Exception ex)
		{
			Logger.Warning(LogCategory.Export, $"Failed to generate AI_RESTORE_PROMPT.md: {ex.Message}");
		}
	}

	private static string BuildPrompt(GameData gameData, FullConfiguration settings, FileSystem fileSystem)
	{
		bool stripSdks = settings.ProcessingSettings.StripThirdPartySdks && ThirdPartySdkFilter.IsStrippingEnabledByEnvironment;
		string scriptsRoot = fileSystem.Path.Join(settings.AssetsPath, "Scripts");

		List<string> strippedSdks = [];
		if (stripSdks && gameData.AssemblyManager.IsSet)
		{
			foreach (AssemblyDefinition asm in gameData.AssemblyManager.GetAssemblies())
			{
				string clean = ThirdPartySdkFilter.CleanAssemblyName(asm.Name?.ToString());
				if (clean.Length > 0 && ThirdPartySdkFilter.IsSdkAssembly(clean))
				{
					strippedSdks.Add(clean);
				}
			}
			strippedSdks.Sort(StringComparer.OrdinalIgnoreCase);
		}

		List<string> exportedScriptAssemblies = [];
		List<string> gameAssemblies = [];
		Dictionary<string, List<string>> detectedUpmPackages = new(StringComparer.OrdinalIgnoreCase);
		HashSet<string> detectedFrameworks = new(StringComparer.OrdinalIgnoreCase);

		if (fileSystem.Directory.Exists(scriptsRoot))
		{
			foreach (string dir in fileSystem.Directory.EnumerateDirectories(scriptsRoot))
			{
				string name = fileSystem.Path.GetFileName(dir);
				exportedScriptAssemblies.Add(name);
				foreach ((string pattern, string label) in KnownRuntimeFrameworks)
				{
					if (name.Contains(pattern, StringComparison.OrdinalIgnoreCase))
					{
						detectedFrameworks.Add(label);
					}
				}
				if (TryMapToUpmPackage(name, out string upmPkg))
				{
					if (!detectedUpmPackages.TryGetValue(upmPkg, out List<string>? dirs))
					{
						dirs = [];
						detectedUpmPackages[upmPkg] = dirs;
					}
					dirs.Add(name);
				}
				else if (!IsEngineOrRuntimeHelper(name))
				{
					gameAssemblies.Add(name);
				}
			}
			exportedScriptAssemblies.Sort(StringComparer.OrdinalIgnoreCase);
			gameAssemblies.Sort(StringComparer.OrdinalIgnoreCase);
		}

		// Scan scenes
		List<string> scenePaths = [];
		if (fileSystem.Directory.Exists(settings.AssetsPath))
		{
			foreach (string file in EnumerateFilesSafe(fileSystem, settings.AssetsPath, "*.unity"))
			{
				scenePaths.Add(ToRelativeForwardPath(settings.ProjectRootPath, file));
			}
			scenePaths.Sort(StringComparer.OrdinalIgnoreCase);
		}

		// Scan shaders (including DummyShaderTextExporter placeholder detection)
		List<string> customShaders = [];
		List<string> dummyCustomShaders = [];
		int builtinOrUrpShaderCount = 0;
		int totalDummyShaderCount = 0;
		string shaderRoot = fileSystem.Path.Join(settings.AssetsPath, "Shader");
		if (fileSystem.Directory.Exists(shaderRoot))
		{
			foreach (string file in EnumerateFilesSafe(fileSystem, shaderRoot, "*.shader"))
			{
				string name = fileSystem.Path.GetFileName(file);
				string shaderText = fileSystem.File.ReadAllText(file);
				bool isDummy = shaderText.Contains("DummyShaderTextExporter", StringComparison.Ordinal);
				if (isDummy)
				{
					totalDummyShaderCount++;
				}

				if (name.StartsWith("Hidden_", StringComparison.OrdinalIgnoreCase)
					|| name.StartsWith("Universal Render Pipeline_", StringComparison.OrdinalIgnoreCase)
					|| name.StartsWith("Sprites_", StringComparison.OrdinalIgnoreCase)
					|| name.StartsWith("UI_Default", StringComparison.OrdinalIgnoreCase)
					|| name.StartsWith("Standard", StringComparison.OrdinalIgnoreCase))
				{
					builtinOrUrpShaderCount++;
				}
				else
				{
					customShaders.Add(name);
					if (isDummy)
					{
						dummyCustomShaders.Add(name);
					}
				}
			}
			customShaders.Sort(StringComparer.OrdinalIgnoreCase);
			dummyCustomShaders.Sort(StringComparer.OrdinalIgnoreCase);
		}

		// Scan AnimationClips for MonoBehaviour script curve GUIDs (AssetRipper often exports synthetic UGUI/TMP GUIDs)
		int totalAnimFiles = 0;
		int animFilesWithScriptCurves = 0;
		HashSet<string> animScriptGuids = new(StringComparer.OrdinalIgnoreCase);
		if (fileSystem.Directory.Exists(settings.AssetsPath))
		{
			foreach (string animFile in EnumerateFilesSafe(fileSystem, settings.AssetsPath, "*.anim"))
			{
				totalAnimFiles++;
				string animText = fileSystem.File.ReadAllText(animFile);
				MatchCollection matches = AnimScriptGuidRegex.Matches(animText);
				if (matches.Count > 0)
				{
					animFilesWithScriptCurves++;
					foreach (Match m in matches)
					{
						animScriptGuids.Add(m.Groups[1].Value);
					}
				}
			}
		}

		// Scan StreamingAssets for configs / raw files / extensionless "meta" trap on Android
		List<string> streamingAssetFiles = [];
		bool hasAndroidMetaFilenameTrap = false;
		string streamingAssetsRoot = fileSystem.Path.Join(settings.AssetsPath, "StreamingAssets");
		if (fileSystem.Directory.Exists(streamingAssetsRoot))
		{
			foreach (string saFile in EnumerateFilesSafe(fileSystem, streamingAssetsRoot, "*"))
			{
				if (saFile.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				string rel = ToRelativeForwardPath(settings.ProjectRootPath, saFile);
				streamingAssetFiles.Add(rel);
				if (fileSystem.Path.GetFileName(saFile).Equals("meta", StringComparison.OrdinalIgnoreCase))
				{
					hasAndroidMetaFilenameTrap = true;
				}
			}
			streamingAssetFiles.Sort(StringComparer.OrdinalIgnoreCase);
		}

		// Scan game assembly .cs files for decompilation gaps
		int gameCsFileCount = 0;
		int totalUnmanaged = 0;
		int totalMethodNotFound = 0;
		int totalIndirectCall = 0;
		int totalIndirectJump = 0;
		int totalStoreUnknown = 0;
		int totalAnalysisWarnings = 0;
		int totalCoroutineStubs = 0;
		int totalBaseCtor = 0;
		int totalBoolNull = 0;
		int totalPtrOffset = 0;
		List<ScriptIssueSummary> hotspots = [];

		foreach (string asmDirName in gameAssemblies)
		{
			string asmDir = fileSystem.Path.Join(scriptsRoot, asmDirName);
			if (!fileSystem.Directory.Exists(asmDir))
			{
				continue;
			}

			foreach (string csFile in EnumerateFilesSafe(fileSystem, asmDir, "*.cs"))
			{
				gameCsFileCount++;
				string content = fileSystem.File.ReadAllText(csFile);
				int unmanaged = CountSubstring(content, "Console.WriteLine(\"Unmanaged memory")
					+ CountSubstring(content, "[AnalysisError] Unmanaged memory");
				int notFound = CountSubstring(content, "Console.WriteLine(\"Method not found")
					+ CountSubstring(content, "[AnalysisError] Method not found");
				int indirectCall = CountSubstring(content, "Console.WriteLine(\"Indirect call:")
					+ CountSubstring(content, "[AnalysisError] Indirect call:");
				int indirect = CountSubstring(content, "Console.WriteLine(\"Indirect jump")
					+ CountSubstring(content, "[AnalysisError] Indirect jump");
				int storeUnknown = CountSubstring(content, "Console.WriteLine(\"Store into unknown")
					+ CountSubstring(content, "[AnalysisError] Store into unknown");
				int analysisWarnings = CountSubstring(content, "Console.WriteLine(\"Warning: ")
					+ CountSubstring(content, "[AnalysisWarning] ");
				int coroutines = CoroutineStubRegex.Count(content);
				int baseCtor = BaseCtorRegex.Count(content);
				int boolNull = BoolNullRegex.Count(content);
				int ptrOffset = PointerOffsetRegex.Count(content);

				totalUnmanaged += unmanaged;
				totalMethodNotFound += notFound;
				totalIndirectCall += indirectCall;
				totalIndirectJump += indirect;
				totalStoreUnknown += storeUnknown;
				totalAnalysisWarnings += analysisWarnings;
				totalCoroutineStubs += coroutines;
				totalBaseCtor += baseCtor;
				totalBoolNull += boolNull;
				totalPtrOffset += ptrOffset;

				int score = (notFound * 4) + (indirect * 4) + (indirectCall * 3) + (coroutines * 4) + (storeUnknown * 3) + (ptrOffset * 2) + unmanaged + analysisWarnings + baseCtor + boolNull;
				if (score > 0)
				{
					hotspots.Add(new ScriptIssueSummary(
						ToRelativeForwardPath(settings.ProjectRootPath, csFile),
						score,
						unmanaged,
						notFound,
						indirect,
						storeUnknown,
						coroutines,
						baseCtor,
						boolNull,
						ptrOffset));
				}
			}
		}

		hotspots.Sort((a, b) => b.Score.CompareTo(a.Score));

		// Count missing script references across scenes/prefabs/assets
		int nullScriptCount = 0;
		if (fileSystem.Directory.Exists(settings.AssetsPath))
		{
			foreach (string ext in (string[])["*.unity", "*.prefab", "*.asset"])
			{
				foreach (string assetFile in EnumerateFilesSafe(fileSystem, settings.AssetsPath, ext))
				{
					string content = fileSystem.File.ReadAllText(assetFile);
					nullScriptCount += CountSubstring(content, "m_Script: {fileID: 0}");
				}
			}
		}

		StringBuilder sb = new(16384);
		sb.AppendLine("# Unity 逆向工程全功能 100% 复现、深度验证与可玩出包提示词（可直接发送给编程 AI）");
		sb.AppendLine();
		sb.AppendLine("> 本文件由 AssetRipper + Cpp2IL 增强还原工具在导出完成后自动生成，包含**当前工程实时体检数据**与**端到端全功能复现及验收指令**。请将本工程目录作为工作区交给具备代码编辑、终端执行与视觉读图能力的编程 AI，并要求其**严格按阶段执行并完成实机 PlayMode 验证**，绝不允许只修到“能编译”或“仅能进主界面”就草草收工。");
		sb.AppendLine();
		sb.AppendLine("---");
		sb.AppendLine();
		sb.AppendLine("## 一、终极交付标准与不可妥协的红线");
		sb.AppendLine();
		sb.AppendLine("你是一名资深 Unity 引擎、渲染管线与移动端游戏全栈开发工程师。当前工作区是从移动端成品包（IL2CPP/Mono）还原出的 Unity 工程：场景、模型、贴图、音频、预制体、动画、配置表和大部分 C# 代码结构已恢复，但往往仍存在反编译残缺、占位假 Shader、失效动画脚本 GUID、贴图预乘导入异常、缺失离线配置表/功能开关、音频模块未加载或真机资源加载未打通等问题。");
		sb.AppendLine();
		sb.AppendLine("**你的最终交付必须同时满足以下 6 条硬性标准（缺一不可）：**");
		sb.AppendLine("1. **100% 忠实复现原版全部游戏功能与可玩体验**：不仅主玩法必须完整流畅可玩，原版的所有外围系统也必须逐项补齐并验证生效——包括但不限于：开屏加载页与进度条动画、新手引导与教学、完整关卡与难度机制、全部道具解锁与赠送/飞行动画、阶段宝箱与无限循环奖励、每日首胜/签到/拼图/任务活动、排行榜/积分/段位/评价系统、商店/皮肤/设置（音乐/音效/震动开关）、存档读写与清档重开，**绝不允许任何原版功能因配置缺失、实验开关默认关闭或代码空实现而“消失”或无法游玩**。");
		sb.AppendLine("2. **零编译错误、零运行报错、零卡死**：在目标 Unity 版本中 **0 条 C# 编译错误**、**0 条 Shader 编译错误**；进入 PlayMode 走完从开屏 → 主界面 → 进关游玩 → 道具使用 → 胜利/失败结算 → 领取奖励 → 重开/清档重进 → 切后台失焦恢复全流程，Console **0 条运行时 Error / Exception**，无反复进出或删档后卡死/掉帧问题。");
		sb.AppendLine("3. **视觉与动画像素级还原原版**：严禁残留 `DummyShaderTextExporter` 占位特效 Shader、紫粉/纯蓝错乱材质、方形光晕/白块特效、UI 遮罩未裁剪溢出、Spine/预乘贴图背面发亮像素噪点、黑线闪烁，以及动画脚本 GUID 失效导致的界面淡出失败/黑罩残留发灰问题。");
		sb.AppendLine("4. **音频与反馈完整无报错**：背景音乐（主界面/局内切换）、UI 点击音、局内操作与连击反馈、活动/拼图/奖励/困难关等全部音效事件均可正常加载并按正确音量播放，静音开关实时生效，**0 条音频资源加载失败报错**。");
		sb.AppendLine("5. **纯净单机离线化**：彻底剥离第三方广告、归因、埋点、隐私阻塞门闩、云端依赖和真实内购阻塞；激励广告离线即时发放奖励，插屏/横幅/开屏广告静默跳过不卡流程。");
		sb.AppendLine("6. **实机验证 + 可安装出包闭环**：必须在真实 Unity PlayMode 中跑通端到端可玩性流程并**截图像素级人工目检全部关键界面**；若需出包（Android APK / Windows Standalone），必须打通非编辑器环境的资源与配置加载（AssetBundle + StreamingAssets 解包 + IL2CPP `link.xml`），并对产出包体做签名、ABI、内部文件完整度校验，确保装到真机上可直接顺畅游玩。");
		sb.AppendLine();
		sb.AppendLine("**绝对禁止事项（红线）：**");
		sb.AppendLine("- **严禁敷衍、阉割或假装完成**：绝不允许为了过编译而把核心逻辑改成空实现、直接 `return`、注释掉活动/奖励系统或删掉关卡/弹窗。凡是缺失的游戏逻辑，必须通读上下文代码、场景层级、Prefab 挂载组件、Animation/Animator、配置表和资源命名，完整推理并还原。");
		sb.AppendLine("- **严禁“只编译不实测”**：绝不允许仅靠 `-batchmode` 编过 C# 就宣称“可以正常游玩”。必须真实进入 PlayMode 触发并验证核心玩法、胜负结算、道具解锁、宝箱/活动领奖、存档持久化与画面渲染效果。");
		sb.AppendLine("- **严禁破坏 Unity 序列化**：严禁随意重命名或删除已被 `.unity` / `.prefab` / `.asset` 序列化的字段名与类名（除非同步重映射全部资产引用），避免关卡、组件绑定与数值丢失。");
		sb.AppendLine("- **严禁保留临时测试代码**：所有临时验收脚本、截图和测试存档备份在交付前必须清理干净，不污染 `Assets/` 目录。");
		sb.AppendLine();
		sb.AppendLine("---");
		sb.AppendLine();
		sb.AppendLine("## 二、本工程自动体检摘要");
		sb.AppendLine();
		sb.AppendLine($"- **目标 Unity 版本**：`{settings.Version}`（见 `ProjectSettings/ProjectVersion.txt`）");
		sb.AppendLine($"- **原始脚本后端**：`{gameData.AssemblyManager.ScriptingBackend}`");
		sb.AppendLine($"- **核心游戏业务程序集（重点还原对象）**：{(gameAssemblies.Count > 0 ? string.Join(", ", gameAssemblies.Select(a => $"`{a}`")) : "（未检测到）")}（共 `{gameCsFileCount}` 个 `.cs` 文件）");
		sb.AppendLine($"- **导出场景列表（{scenePaths.Count} 个）**：{(scenePaths.Count > 0 ? string.Join(", ", scenePaths.Select(s => $"`{s}`")) : "（无）")}");
		sb.AppendLine($"- **导出 Shader 统计**：内置/URP 假 Shader `{builtinOrUrpShaderCount}` 个，自定义 Shader `{customShaders.Count}` 个；其中 **`DummyShaderTextExporter` 占位空壳 Shader 共 `{totalDummyShaderCount}` 个**（自定义占位 `{dummyCustomShaders.Count}` 个" + (dummyCustomShaders.Count > 0 ? $"：{string.Join(", ", dummyCustomShaders.Take(12).Select(s => $"`{s}`"))}{(dummyCustomShaders.Count > 12 ? " ..." : "")}" : "") + "）");
		sb.AppendLine($"- **动画文件统计**：共 `{totalAnimFiles}` 个 `.anim`，其中 `{animFilesWithScriptCurves}` 个包含 MonoBehaviour 脚本曲线（涉及 `{animScriptGuids.Count}` 个脚本 GUID，**必须核查是否存在 AssetRipper 生成的失效 UGUI `Image` / `TextMeshProUGUI` GUID**）");
		sb.AppendLine($"- **StreamingAssets 文件数**：`{streamingAssetFiles.Count}` 个" + (hasAndroidMetaFilenameTrap ? "（⚠️ **检测到名为 `meta` 的无后缀文件！Unity Android 打包会自动跳过 `meta`，出 APK 前务必镜像为 `meta.bin` 并在运行时兼容映射**）" : ""));
		sb.AppendLine($"- **场景/预制体/资产中 `m_Script: {{fileID: 0}}` 计数**：`{nullScriptCount}` 处（需核查是否为原包残留或编辑器脚本，剔除无效 Missing Script）");
		sb.AppendLine();

		if (detectedFrameworks.Count > 0)
		{
			sb.AppendLine("### 检测到工程使用的核心框架与中间件（需重点适配）");
			foreach (string fw in detectedFrameworks.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
			{
				sb.AppendLine($"- {fw}");
			}
			sb.AppendLine();
		}

		if (detectedUpmPackages.Count > 0)
		{
			sb.AppendLine("### 检测到可迁移为官方 UPM 包的导出脚本目录");
			foreach (KeyValuePair<string, List<string>> kv in detectedUpmPackages.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
			{
				sb.AppendLine($"- `{kv.Key}` ← 对应导出目录：{string.Join(", ", kv.Value.Select(v => $"`Assets/Scripts/{v}`"))}");
			}
			sb.AppendLine();
		}

		if (strippedSdks.Count > 0)
		{
			sb.AppendLine($"### 已自动剔除并解耦的第三方 SDK（共 {strippedSdks.Count} 个，不要重装）");
			sb.AppendLine(string.Join(", ", strippedSdks.Select(s => $"`{s}`")));
			sb.AppendLine();
		}

		sb.AppendLine("### 游戏业务脚本残缺标记自动统计");
		sb.AppendLine("> **工具已自动完成的语义恢复**：导出管线已内置 Pruned SSA 寄存器活跃性分析、ARM64 条件标志/浮点字面量/偏置数组循环/虚尾调用/运行时函数/外联接口分派恢复，以及 C# AST 语义反写层（Unity/BCL 公开 API 映射、构造函数链 `: base(...)` 提升、布尔/零值合法化、缺失特性与重名消歧、结构化 `// [AnalysisError]` 与 `// [AnalysisSummary]` 诊断注释）。请重点聚焦下方仍残留 `[AnalysisError]` 的热点脚本。");
		sb.AppendLine();
		sb.AppendLine($"- `Unmanaged memory load`：`{totalUnmanaged}` 处（多为静态初始化守卫死分支或静态只读表读取）");
		sb.AppendLine($"- `Method not found`：`{totalMethodNotFound}` 处（未解析的底层/泛型/接口调用，需结合语义补全）");
		sb.AppendLine($"- `Indirect call`：`{totalIndirectCall}` 处（未解析的间接/委托/虚方法调用）");
		sb.AppendLine($"- `Indirect jump`：`{totalIndirectJump}` 处（`switch` 跳转表或尾调用未还原，需结合 `enum`/变量补全分支）");
		sb.AppendLine($"- `Store into unknown operand`：`{totalStoreUnknown}` 处（结构体构造/`Nullable<T>`/栈对象写入未还原）");
		sb.AppendLine($"- `Analysis warning`：`{totalAnalysisWarnings}` 处（堆栈不平衡等静态分析告警）");
		sb.AppendLine($"- 残缺协程状态机（`abstract class _*_d__`）：`{totalCoroutineStubs}` 个（需重写回标准 `IEnumerator` + `yield return`）");
		sb.AppendLine($"- `base._ctor(...)` 非法语法：`{totalBaseCtor}` 处（需改为 `: base(...)`）");
		sb.AppendLine($"- 畸形布尔判空 `((!flag) ? 1 : 0) == null`：`{totalBoolNull}` 处（需按真值表还原）");
		sb.AppendLine($"- 对象指针加偏移 `this + N`：`{totalPtrOffset}` 处（需按字段顺序映射回真实字段）");
		sb.AppendLine();

		if (hotspots.Count > 0)
		{
			sb.AppendLine("### 待优先修复的热点脚本（Top 20，按残缺权重排序）");
			sb.AppendLine("| 脚本路径 | MethodNotFound | IndirectJump | 残缺协程 | StoreUnknown | Unmanaged | PtrOffset | BoolNull | base._ctor |");
			sb.AppendLine("| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |");
			foreach (ScriptIssueSummary item in hotspots.Take(20))
			{
				sb.AppendLine($"| {FormatInlineCode(item.RelativePath)} | {item.MethodNotFound} | {item.IndirectJump} | {item.CoroutineStubs} | {item.StoreUnknown} | {item.Unmanaged} | {item.PointerOffset} | {item.BoolNull} | {item.BaseCtor} |");
			}
			sb.AppendLine();
		}

		sb.AppendLine("---");
		sb.AppendLine();
		sb.AppendLine("## 三、分阶段执行流程（严格按顺序推进，直至全部功能实机验收通过）");
		sb.AppendLine();
		sb.AppendLine("### 阶段 1：工程全局测绘与《原版全功能复现清单》建档");
		sb.AppendLine("1. 完整盘点启动场景（`ProjectSettings/EditorBuildSettings.asset` 及所有 `.unity` 场景）、入口引导脚本、所有 UI Controller / Prefab、配置表 Schema（Luban / JSON / ScriptableObject / 文本多语言表）、关卡资源与音频清单。");
		sb.AppendLine("2. **在动工前必须输出一份《原版全功能复现清单（Feature Matrix）》**，逐条列出原游戏的每一个系统，作为最终验收的唯一准绳：");
		sb.AppendLine("   - 开屏加载页（Logo、背景、进度条、加载动画与平滑淡出）；");
		sb.AppendLine("   - 核心局内玩法（操控手感、物理/碰撞/消除/战斗/AI、障碍与特殊机制、连击/表情/反馈、胜负与重开）；");
		sb.AppendLine("   - 全关卡数据与难度体系（主线关卡、困难关提示/进关特效、存档断点续玩）；");
		sb.AppendLine("   - 道具与新手引导体系（全部道具解锁关卡、免费赠送与飞行入槽动画、使用引导与实际效果）；");
		sb.AppendLine("   - 成长、宝箱与长线活动体系（全部阶段宝箱及无限循环奖励、每日首胜/签到/拼图、排行榜/积分/段位、结算评价/成就、皮肤/主题/商店）；");
		sb.AppendLine("   - 设置、本地化与存档体系（音乐/音效/震动开关默认值与即时生效、中英文文案无 Key 裸露、本地存档持久化与清空存档重开）。");
		sb.AppendLine();
		sb.AppendLine("### 阶段 2：Unity 依赖包（UPM）整理、编译环境与资源框架打通");
		sb.AppendLine("1. 检查 `Packages/manifest.json`，补齐实际用到的官方 UPM 包（URP、uGUI、TextMeshPro、Burst、Mathematics、Collections、Serialization、Newtonsoft.Json 等，与目标 Unity 版本严格匹配）。");
		sb.AppendLine("2. **安全去重（防止 Missing Script）**：删除与官方 UPM 包重复的反编译脚本目录前，必须先扫描全部 `.unity`/`.prefab`/`.asset` 中的 `m_Script` GUID，并批量重映射到官方 UPM 包真实脚本 GUID，再删重名目录；清理 `__Generated`、`Unsafe` 等编译器冲突文件，补齐各 `.asmdef` 引用。");
		sb.AppendLine("3. **打通资源加载、配置读取与存档底座**：");
		sb.AppendLine("   - 若工程依赖热更资源框架（如 YooAsset / Addressables / 自定义 ResManager），先在 Editor 下建立高效本地索引（带磁盘缓存并过滤海量非入口子资产，避免每次进 PlayMode 或删档卡顿/卡死），确保所有 Prefab / Sprite / AudioClip / TextAsset / 关卡 / 字体可秒级解析加载；");
		sb.AppendLine("   - 若原始二进制配置表或远程实验/功能开关表（如 `TbExptFunction`、`TbStageReward`、`TbDailyFirstWin*`、`TbRank*`、`TbTextConfig` 等）在包内缺失或默认关闭，**必须对照配置 Schema 与代码读取逻辑完整重建离线配置包并做反序列化往返校验**，让全部原版玩法、宝箱循环、新道具解锁动画、活动入口、排行榜、默认音画开关与本地化文案 100% 启用；");
		sb.AppendLine("   - 确保删档重进、重启 PlayMode 时清理所有静态缓存（`static` 单例/配置缓存/运行状态），且切后台失焦事件（`OnApplicationFocus` / `OnApplicationPause` / 数据上报回调）无任何空指针异常。");
		sb.AppendLine();
		sb.AppendLine("### 阶段 3：反编译残缺精确修复（C# 编译错误 100% 归零）");
		sb.AppendLine("按以下确定性规则逐一修复全部游戏脚本，严禁留存任何 `// [AnalysisError]` / `Console.WriteLine(\"...\")` 反编译占位语句：");
		sb.AppendLine("1. **布尔畸形表达式（务必核对真值方向，切勿写反）**：`((!flag) ? 1 : 0) == null`（或 `== 0`）等价于 `if (flag)`；`!= null`（或 `!= 0`）等价于 `if (!flag)`；将 `~obj`、位运算条件还原为标准 `&&`/`||`/`!`。");
		sb.AppendLine("2. **构造函数链**：将方法体内的 `base._ctor(args);` 提升到 `: base(args)`。");
		sb.AppendLine("3. **残缺协程与异步状态机**：凡出现 `public abstract class _<Name>_d__<N>` 的残缺协程，结合调用方与状态机字段完整重写为标准 `IEnumerator` + `yield return`（或 `UniTask`）并删除残缺类。");
		sb.AppendLine("4. **指针偏移与未折叠常量**：将 `this + N` 按类字段顺序映射回真实字段；将大整数强转浮点/结构体参数按 IEEE-754 与语义还原。");
		sb.AppendLine("5. **反编译标记清零**：删除确认无副作用的 `Unmanaged memory load` 静态守卫死分支；完整还原 `Indirect jump` 对应 `enum` 全部分支；结合调用上下文补全 `Method not found` / `Indirect call` / `Store into unknown operand`。");
		sb.AppendLine("6. **泛型/接口/序列化修正**：补齐 `override`/`new`/`virtual`/`ref`/`in`/`out`、`using` 和 `MemoryPack` / JSON 序列化 Formatter 注册。");
		sb.AppendLine();
		sb.AppendLine("### 阶段 4：第三方 SDK 彻底单机化（零广告阻塞、零联网依赖）");
		sb.AppendLine("- 找到所有广告、归因、统计、崩溃上报、内购、隐私门闩、评分与远程配置包装类，统一改造为**纯净本地离线实现**：");
		sb.AppendLine("  - **激励视频广告**：调用即立刻回调发放奖励（如 `onRewarded?.Invoke()` / `LastRewardedReceived = true`），保障复活、双倍奖励、免费道具等玩法顺畅；");
		sb.AppendLine("  - **插屏/开屏/横幅广告**：永久禁用并直接安全完成回调，绝不卡死结算协程或弹出假广告遮挡操作；");
		sb.AppendLine("  - **隐私弹窗/实名/登录/云端热更检查**：离线默认自动放行，不阻塞首屏进入；");
		sb.AppendLine("  - **统计/归因/内购/评价**：保留全部方法签名防止调用报错，内部无网络请求、无空引用。");
		sb.AppendLine();
		sb.AppendLine("### 阶段 5：视觉、Shader、贴图、动画与音频全链路精细还原（消灭隐形瑕疵）");
		sb.AppendLine("这一步专门解决“代码不报错但画面/声音不像原版”的典型逆向顽疾，**必须全量核查而非抽查**：");
		sb.AppendLine("1. **全量替换 `DummyShaderTextExporter` 占位 Shader**：");
		sb.AppendLine("   - 属于 URP / Built-in 的标准材质无缝切回官方真实 Shader（绝不能错切导致模型/物体发蓝、发黑或紫粉）；");
		sb.AppendLine("   - 对所有被特效/UI/粒子/角色材质引用的自定义占位 Shader（如万能 VFX、UI 叠加/混合/灰度、粒子发光等），对照其 `Properties` 与材质序列化参数重写为真实 URP/Built-in HLSL：完整支持动态混合模式（Additive / AlphaBlend）、`Cull`/`ZWrite`/`ZTest`、透明通道切换（R/A）、UV 流动与极坐标、扭曲/Remap、`_Mask_Tex` 遮罩、溶解、`_Diffuse` 采样、以及 **UI `Stencil` 与 `_ClipRect` 裁剪**（防止光效变方框、进度填充/大脑液面溢出容器）；");
		sb.AppendLine("   - 优先使用轻量运行期分支控制开关，避免 `#pragma shader_feature` 引发变体爆炸卡死导入；验收确保工程全部 Shader `isSupported == true` 且 **0 编译错误**。");
		sb.AppendLine("2. **全量修正预乘透明（PMA）贴图导入设置**：");
		sb.AppendLine("   - 扫描全部 Spine / PMA 材质（如 `_StraightAlphaInput: 0` 或 `Blend One OneMinusSrcAlpha`），将其引用的图集 `.png.meta` 统一设为 `alphaIsTransparency: 0`（仅真正直通透明贴图保留 `1`），彻底根除角色、Logo、活动图标背后发亮的像素块光晕。");
		sb.AppendLine("3. **全量修复 `.anim` 动画文件中的失效脚本 GUID**：");
		sb.AppendLine("   - 扫描全部 `.anim` 文件中的 `script: {fileID: 11500000, guid: ...}`，对比 `Assets/` 与 `Library/PackageCache/` 中的真实 GUID；将 AssetRipper 生成的失效 UGUI `Image` / `RawImage` / `TextMeshProUGUI` 等 GUID 批量替换为目标 Unity 包内真实 GUID（`fe87c0e1cc204ed48ad3b37840f39efc` / `f4688fdb7df04437aeb418b961361dc5` 等），防止全屏黑遮罩（`imageMask`/`bgMask`）激活后淡出曲线失效导致领奖/弹窗后整个界面发灰卡死，同时恢复所有文字与 UI 元素的原始淡入淡出。");
		sb.AppendLine("4. **全量打通音频引擎与增量活动音效**：");
		sb.AppendLine("   - 若工程包含模块化音频清单（如 AudioForge 的 `AudioData.json` + `runtime_activation_manifest.json` + 各 `Module_*.json`），必须完整实现主清单与全部增量模块的加载、合并、`ActivateExperiment`/`DeactivateExperiment` 与按需回退解析，支持 `Random`（权重/防连播）与 `Sequence` 顺序递增，并核对 `dB` 与线性音量换算（避免传入 `0 dB` 被误当静音 `0.0`）；");
		sb.AppendLine("   - 遍历工程全部 `AudioKey` 做一次全量播放自检，确保 **0 条音频缺失报错**。");
		sb.AppendLine("5. **检查 UI 嵌套 Canvas 与编辑器干扰**：清理多余嵌套 Canvas/线框导致的闪烁白线/黑线，确保 UI 分辨率适配、安全区（SafeArea）与竖/横屏比例与原版一致。");
		sb.AppendLine();
		sb.AppendLine("### 阶段 6：全功能实机 PlayMode 端到端验证与像素级截图验收（强制！）");
		sb.AppendLine("1. **先做命令行静默编译清零**：定位本机目标 Unity 编辑器（如 `C:\\Program Files\\Unity\\Hub\\Editor\\*\\Editor\\Unity.exe`），循环修复至 **0 条 `error CS`、0 条 Shader 编译错误**。");
		sb.AppendLine("2. **在真实图形模式 Unity PlayMode 中跑通全流程自动化验收**（编写临时脚本 `Assets/Editor/_VerifyFullGameTemp.cs`，验收后务必删除并恢复原始存档）：");
		sb.AppendLine("   - **全资产静态体检**：验证所有场景与 Prefab **0 无效 Missing Script**、全部 Shader `isSupported == true`、全部 `AudioKey` 可正常加载播放且有正常音量；");
		sb.AppendLine("   - **清档新用户完整链路实测**：模拟新存档启动 → 验证开屏加载动画与进度条完整展示并淡出 → 验证首关新手引导/可真实交互操作 → 验证通关结算 → 验证进入下一关；");
		sb.AppendLine("   - **全外围功能逐项触发实测**：对照阶段 1 的《原版全功能复现清单》，在 PlayMode 中逐一触发并验证：**阶段宝箱领奖（含首轮及后续循环阶段）**、**全部新道具解锁弹窗 + 免费赠送与飞行动画 + 局内实际生效**、**每日首胜/签到/拼图解锁领取全流程（含领取后遮罩淡出不发灰）**、**排行榜/积分/段位界面**、**设置开关与失焦切后台**、**退出重进存档持久化**，全程监控 `Application.logMessageReceived`，要求 **Console 运行时 Error / Exception = 0**；");
		sb.AppendLine("   - **关键界面真实截图像素级人工目检（必须使用读图能力亲自逐张查看！）**：分别截取开屏加载页、主界面、核心局内画面、道具解锁页、关卡胜利/失败结算页、宝箱开奖页、每日活动/拼图领取前后页面，逐张检查并确认无方框白块、无背面发亮噪点、无黑线闪烁、无遮罩未裁剪、无界面发灰、无错乱材质、无文字乱码。发现任何瑕疵必须追查根因彻底修复后重截复验，直到全部界面与原版一致！");
		sb.AppendLine();
		sb.AppendLine("### 阶段 7：目标平台真机可安装出包与包体硬核校验");
		sb.AppendLine("在所有功能于 PlayMode 100% 验证通过后，构建真正可安装到目标设备游玩的安装包（以 Android APK 为例，其他平台同理）：");
		sb.AppendLine("1. **真机非编辑器资源加载改造**：不得依赖 `AssetDatabase`！将动态加载目录按模块与关卡分批打包为 LZ4 `.unity3d` AssetBundle 输出至 `Assets/StreamingAssets/AssetBundles/`（独立共享 `core_shaders.unity3d` 避免重复，根清单也命名为 `manifest.unity3d` 确保 APK 内无压缩直读 `mmap`），配合 `bundle_index.txt` 在真机按需加载资源与多图集 `Sprite` 子资源。");
		sb.AppendLine("2. **Android `StreamingAssets` 原始文件读取适配**：Android 端不可对 `jar:file://` 直接 `FileStream`，需通过读取 APK ZIP（及 `UnityWebRequest` 回退）在启动时将 `StreamingAssets/Config/*` 同步解包缓存到 `Application.persistentDataPath`；且注意 Unity Android 打包会自动跳过名为 `meta` 的文件，必须在构建前自动镜像为 `meta.bin` 并在运行时映射回 `meta`。");
		sb.AppendLine("3. **IL2CPP 防裁剪与打包配置**：生成 `Assets/link.xml` 保护全部游戏业务与序列化程序集；将所有运行时 `Shader.Find(...)` 使用的着色器写入 `Always Included Shaders`；正确配置应用名、独立包名、图标、竖/横屏锁定、MinSDK、ARM64 IL2CPP 与图形 API（OpenGLES3 + Vulkan），并提供一键菜单与命令行打包脚本。");
		sb.AppendLine("4. **包体硬核核验与收尾清理**：确认 `BuildResult.Succeeded` 且 APK 真实生成后，使用 `apksigner verify` 校验签名、`aapt2 dump badging` 校验包名/ABI/权限/横竖屏，并检查 APK 内 `lib/arm64-v8a/libil2cpp.so`、`assets/Config/*`（含 `meta.bin`）和全部 `assets/AssetBundles/*.unity3d`（确认 `Stored` 无压缩、零漏包）。最后删除临时验证脚本与临时日志，按《原版全功能复现清单》逐项汇报修复明细、PlayMode 实机截图验收结论与最终安装包路径。");

		return sb.ToString();
	}

	private static bool TryMapToUpmPackage(string assemblyDirName, out string upmPackage)
	{
		foreach ((string prefix, string pkg) in KnownUpmMappings)
		{
			if (assemblyDirName.Equals(prefix, StringComparison.OrdinalIgnoreCase)
				|| assemblyDirName.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)
				|| (prefix.EndsWith('.') && assemblyDirName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
			{
				upmPackage = pkg;
				return true;
			}
		}

		upmPackage = string.Empty;
		return false;
	}

	private static bool IsEngineOrRuntimeHelper(string assemblyDirName)
	{
		return assemblyDirName.Equals("__Generated", StringComparison.OrdinalIgnoreCase)
			|| assemblyDirName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
			|| assemblyDirName.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
			|| assemblyDirName.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
			|| assemblyDirName.StartsWith("Mono.", StringComparison.OrdinalIgnoreCase)
			|| assemblyDirName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
			|| assemblyDirName.StartsWith("UnityEngine.", StringComparison.OrdinalIgnoreCase)
			|| assemblyDirName.StartsWith("Unity.", StringComparison.OrdinalIgnoreCase);
	}

	private static IEnumerable<string> EnumerateFilesSafe(FileSystem fileSystem, string rootDirectory, string searchPattern)
	{
		Stack<string> stack = new();
		stack.Push(rootDirectory);
		while (stack.Count > 0)
		{
			string current = stack.Pop();
			foreach (string file in fileSystem.Directory.EnumerateFiles(current, searchPattern))
			{
				yield return file;
			}
			foreach (string subDir in fileSystem.Directory.EnumerateDirectories(current))
			{
				stack.Push(subDir);
			}
		}
	}

	private static string ToRelativeForwardPath(string rootPath, string fullPath)
	{
		string normalizedRoot = rootPath.Replace('\\', '/').TrimEnd('/');
		string normalizedFull = fullPath.Replace('\\', '/');
		if (normalizedFull.StartsWith(normalizedRoot + "/", StringComparison.OrdinalIgnoreCase))
		{
			return normalizedFull[(normalizedRoot.Length + 1)..];
		}
		return normalizedFull;
	}

	private static string FormatInlineCode(string text)
	{
		return text.Contains('`') ? $"`` {text} ``" : $"`{text}`";
	}

	private static int CountSubstring(string text, string value)
	{
		int count = 0;
		int index = 0;
		while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
		{
			count++;
			index += value.Length;
		}
		return count;
	}

	private readonly record struct ScriptIssueSummary(
		string RelativePath,
		int Score,
		int Unmanaged,
		int MethodNotFound,
		int IndirectJump,
		int StoreUnknown,
		int CoroutineStubs,
		int BaseCtor,
		int BoolNull,
		int PointerOffset);
}
