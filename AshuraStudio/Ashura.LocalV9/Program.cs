using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Ashura.ConverterWorker;
using Ashura.LocalV9;
using AssetRipper.Export.Configuration;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Import.Configuration;
using AssetRipper.Import.Logging;
using AssetRipper.IO.Files;

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;
try { Console.Title = "Ashura APK 转 Unity · 离线版"; } catch { }

if (args.Length > 0 && args[0] == "--runtime-sources")
{
    if (args.Length != 3 || !Directory.Exists(args[1]) || Directory.Exists(args[2]) || File.Exists(args[2])) return 2;
    return ManagedRuntime.Restore(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Console.WriteLine) > 0 ? 0 : 1;
}

if (args.Length > 0 && args[0].Equals("--motion-project", StringComparison.OrdinalIgnoreCase))
    return MotionProject.Create(args);

if (args.Length > 0 && args[0].Equals("--audit-code", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 2 || !Directory.Exists(args[1]))
    {
        Console.Error.WriteLine("--audit-code 需要一个现有的 C# 源码目录。");
        return 2;
    }
    var audit = ScriptAudit.Read(args[1]);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(audit, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    return 0;
}

bool makeZip = false;
bool keepSdks = true;
bool noPause = false;
bool noOpen = false;
string? explicitOutDir = null;
var inputTargets = new List<string>();

for (int i = 0; i < args.Length; i++)
{
    var a = args[i];
    switch (a.ToLowerInvariant())
    {
        case "--gui":
            break;
        case "--zip":
        case "-z":
            makeZip = true;
            break;
        case "--strip-sdks":
            keepSdks = false;
            break;
        case "--keep-sdks":
            keepSdks = true;
            break;
        case "--no-pause":
            noPause = true;
            break;
        case "--no-open":
            noOpen = true;
            break;
        case "--out":
        case "-o":
            if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith('-'))
            {
                Console.Error.WriteLine("--out 需要指定输出路径。");
                return 2;
            }
            explicitOutDir = args[++i];
            break;
        case "--help":
        case "-h":
            PrintBanner();
            PrintUsage();
            return 0;
        default:
            if (a.StartsWith('-'))
            {
                Console.Error.WriteLine($"未知选项：{a}。使用 --help 查看用法。");
                return 2;
            }
            inputTargets.Add(a);
            break;
    }
}

// 注册全局日志监听器（仅注册一次）
var logger = new LocalConsoleLogger();
Logger.Add(logger);

// Keep redirected stdin and command-line options available for automation.
bool desktop = DesktopWindow.Requested(args);
if (desktop)
{
    if (args.Any(a => a.StartsWith('-') && !a.Equals("--gui", StringComparison.OrdinalIgnoreCase)))
    {
        Console.Error.WriteLine("--gui 可搭配安装包路径使用。请在命令行模式使用其他选项。");
        return 2;
    }
    DesktopWindow.Run(inputTargets, (path, opts, progress, telemetry) =>
    {
        logger.Progress = progress;
        logger.Telemetry = telemetry;
        try { return ConvertSingleTarget(path, opts.OutputParentDirectory, opts.OutputParentDirectory != null, opts.MakeZip, !opts.StripSdks, logger); }
        finally { logger.Progress = null; logger.Telemetry = null; }
    });
    return 0;
}
PrintBanner();

// Double-click opens the Windows picker. A redirected console can supply a path per line.
if (inputTargets.Count == 0)
{
    if (Console.IsInputRedirected)
    {
        string? line;
        while ((line = Console.ReadLine()) != null)
        {
            if (line.Trim().Equals("q", StringComparison.OrdinalIgnoreCase)) break;
            if (!string.IsNullOrWhiteSpace(line)) inputTargets.Add(line.Trim());
        }
    }
    else
    {
        var picker = new Thread(() =>
        {
            using var dialog = new System.Windows.Forms.OpenFileDialog
            {
                Title = "Ashura APK 转 Unity · 选择安装包",
                Filter = "Unity 安装包 (*.apk;*.apks;*.xapk;*.apkm;*.zip)|*.apk;*.apks;*.xapk;*.apkm;*.zip",
                Multiselect = true
            };
            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                inputTargets.AddRange(dialog.FileNames);
        });
        picker.SetApartmentState(ApartmentState.STA);
        picker.Start();
        picker.Join();
    }
    if (inputTargets.Count == 0) return 0;
}

// 拖拽 / 命令行批处理模式
int exitCode = 0;
string? lastSuccessDir = null;

for (int idx = 0; idx < inputTargets.Count; idx++)
{
    var target = inputTargets[idx].Trim().Trim('"', '\'');
    if (inputTargets.Count > 1)
    {
        Console.ForegroundColor = ConsoleColor.Magenta;
        Console.WriteLine($"\n==================== 批处理任务 [{idx + 1}/{inputTargets.Count}] ====================");
        Console.ResetColor();
    }

    try
    {
        lastSuccessDir = ConvertSingleTarget(target, explicitOutDir, inputTargets.Count > 1, makeZip, keepSdks, logger).Directory;
    }
    catch (Exception ex)
    {
        exitCode = 1;
        PrintError($"转换失败 [{target}]：{ex.Message}");
    }
}

if (!noOpen && inputTargets.Count == 1 && lastSuccessDir != null && Directory.Exists(lastSuccessDir))
{
    TryOpenFolder(lastSuccessDir);
}

if (!noPause && !Console.IsInputRedirected)
{
    Console.WriteLine();
    Console.ForegroundColor = ConsoleColor.DarkGray;
    Console.Write("全部处理结束，按回车键退出窗口...");
    Console.ResetColor();
    Console.ReadLine();
}

return exitCode;

static void PrintBanner()
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("======================================================================");
    Console.WriteLine("   Ashura APK 转 Unity · 离线版 " + typeof(AndroidPackageSet).Assembly.GetName().Version?.ToString(3));
    Console.WriteLine("   支持: .apk / .apks / .xapk / .apkm / .zip / 已解包目录  (Unity 2021 / 2022 / 6000)");
    Console.WriteLine("   双击选择安装包，或将安装包拖到 Ashura.exe 上。");
    Console.WriteLine("======================================================================");
    Console.ResetColor();
}

static void PrintUsage()
{
    Console.WriteLine("用法:");
    Console.WriteLine("  1) 直接将 .apk / .apks / .xapk / .apkm / .zip 拖拽到 Ashura.exe 上");
    Console.WriteLine("  2) 命令行: Ashura.exe <安装包路径> [--out <输出目录>] [--zip] [--strip-sdks] [--no-pause] [--no-open]");
    Console.WriteLine();
    Console.WriteLine("  --gui              打开桌面转换界面");
    Console.WriteLine("  --runtime-sources <Scripts> <new-directory>  Export matched managed libraries");
    Console.WriteLine("  --motion-project <工程> <新目录> [角色.prefab]  单独检查动画、状态机和角色骨架");
    Console.WriteLine("  --audit-code <C# 目录>   输出方法体统计和未解析标记位置（JSON）");
    Console.WriteLine("选项:");
    Console.WriteLine("  --out, -o <目录>   单包指定工程路径；多包指定各工程共用的父目录");
    Console.WriteLine("  --zip, -z          除生成工程目录外，额外同级打包一份 .zip 归档");
    Console.WriteLine("  --strip-sdks       启用离线 SDK 剥离（默认保留原程序集与包依赖）");
    Console.WriteLine("  --no-pause         结束后不等待按回车（适合脚本批量调用）");
    Console.WriteLine("  --no-open          结束后不自动弹出资源管理器窗口");
}

static ConversionResult ConvertSingleTarget(
    string inputPath,
    string? explicitOutDir,
    bool batch,
    bool makeZip,
    bool keepSdks,
    LocalConsoleLogger logger)
{
    bool isFile = File.Exists(inputPath);
    bool isDir = Directory.Exists(inputPath);
    if (!isFile && !isDir)
        throw new FileNotFoundException($"找不到指定的安装包或目录：{inputPath}");

    var fullInput = Path.GetFullPath(inputPath);
    var stem = SanitizeFileStem(isFile
        ? Path.GetFileNameWithoutExtension(fullInput)
        : new DirectoryInfo(fullInput).Name);
    var ext = isFile ? Path.GetExtension(fullInput).ToUpperInvariant().TrimStart('.') : "DIR";

    string outputProjectDir;
    bool Occupied(string path) => Path.Exists(path) || (makeZip && Path.Exists(path + ".zip"));
    if (explicitOutDir != null && !batch)
    {
        outputProjectDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(explicitOutDir));
        if (Occupied(outputProjectDir))
            throw new IOException($"输出已存在，请选择新的输出路径：{outputProjectDir}");
    }
    else
    {
        var parentDir = explicitOutDir != null ? Path.GetFullPath(explicitOutDir)
            : Path.GetDirectoryName(fullInput) ?? Environment.CurrentDirectory;
        var baseOut = Path.Combine(parentDir, $"{stem}_UnityProject");
        outputProjectDir = baseOut;
        for (int number = 2; Occupied(outputProjectDir); number++)
            outputProjectDir = $"{baseOut}_{number}";
    }

    // 临时工作区放在输出目录同盘同级的临时文件夹（避免跨盘移动大文件夹，也绝不占用 C 盘）
    var outputParent = Path.GetDirectoryName(outputProjectDir) ?? Environment.CurrentDirectory;
    var tempWorkDir = Path.Combine(outputParent, $".ashura_tmp_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempWorkDir);

    var sw = Stopwatch.StartNew();
    try
    {
        logger.Step("1/5", $"读取输入 ({ext}): {fullInput}");
        logger.Step("1/5", $"输出目标目录: {outputProjectDir}");

        var loadPaths = PrepareInputPaths(fullInput, tempWorkDir, ext);
        var assetPaths = AndroidPackageSet.Prepare(loadPaths, tempWorkDir, msg => logger.Step("1/5", msg));
        LocalFileSystem.Instance.TemporaryDirectory = Path.Combine(tempWorkDir, "import");

        var settings = new FullConfiguration();
        settings.ResetToDefaultValues();
        settings.ImportSettings.ScriptContentLevel = ScriptContentLevel.Level3;
        settings.ProcessingSettings.StripThirdPartySdks = !keepSdks;

        var rawExportDir = Path.Combine(tempWorkDir, "RawExport");
        Directory.CreateDirectory(rawExportDir);

        var handler = new ExportHandler(settings);
        logger.ResetCounters();

        logger.Step("2/5", "加载 Unity 资源与 IL2CPP 脚本还原...");
        var jobs = new Cpp2IL.Core.Analysis.JobReceiverEvidence();
        var gameData = jobs.Capture(() => handler.Load(assetPaths, LocalFileSystem.Instance));

        if (gameData.GameBundle.FetchAssetCollections().FirstOrDefault() == null
            && gameData.AssemblyManager.GetAssemblies().FirstOrDefault() == null)
        {
            throw new InvalidOperationException("未在输入包中检测到有效的 Unity 游戏资源或脚本（请确认是 Unity 引擎构建的 APK/APKS/XAPK）。");
        }

        logger.Step("3/5", "语义重建与场景 / Prefab / 材质 / 动画处理...");
        handler.Process(gameData);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

        logger.Step("4/5", "导出完整 Unity 工程文件（Assets / ProjectSettings / Packages）...");
        var androidData = gameData.PlatformStructure?.GameDataPath;
        handler.Export(gameData, rawExportDir, LocalFileSystem.Instance);
        gameData = null!;
        handler = null!;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

        var exportedSub = Path.Combine(rawExportDir, "ExportedProject");
        var projectRoot = Directory.Exists(exportedSub) ? exportedSub : rawExportDir;

        logger.Step("5/5", "执行离线纯净清洗与双管线（URP + Built-in）HLSL Shader 重构...");
        AndroidPackageSet.RestoreStreaming(androidData, projectRoot, msg => logger.Step("5/5", msg));
        AndroidPlayerSettings.Restore(projectRoot, loadPaths);
        BurstUnsafeLibrary.Package[] verified = [];
        CachedUnityRuntime.Package[] compatible = [];
        NativeScriptRecovery.Restore(projectRoot, loadPaths, msg => { Console.WriteLine(msg); logger.EmitTelemetry(msg); },
            metadata =>
            {
                if (!keepSdks) return;
                verified = BurstUnsafeLibrary.Identify(metadata);
                compatible = CachedUnityRuntime.Identify(metadata);
            });
        foreach (var library in verified) BurstUnsafeLibrary.Restore(projectRoot, library, msg => { Console.WriteLine(msg); logger.EmitTelemetry(msg); });
        if (keepSdks)
            EditorLibraryPackages.Restore(projectRoot, msg => { Console.WriteLine(msg); logger.EmitTelemetry(msg); });
        var summary = OfflineUnityProjectSanitizer.Sanitize(projectRoot, msg => { Console.WriteLine($"    {msg}"); logger.EmitTelemetry(msg); }, !keepSdks);


        int repaired = RecoveredSyntax.Repair(Path.Combine(projectRoot, "Assets", "Scripts"));
        if (repaired != 0) Console.WriteLine($"    [C#] 修正 {repaired} 个文件中的声明或委托语法。");
        string scriptsRoot = Path.Combine(projectRoot, "Assets", "Scripts");
        if (keepSdks) ManagedRuntime.Restore(scriptsRoot, scriptsRoot, Console.WriteLine, phase: 0);
        int bodies = RecoveredSyntax.RepairBodies(scriptsRoot);
        if (bodies > 0) Console.WriteLine($"    [C#] Recovered List.Add or parameter captures in {bodies} files.");
        if (keepSdks) ManagedRuntime.Restore(scriptsRoot, scriptsRoot, Console.WriteLine, phase: 1);
        if (keepSdks) CachedUnityRuntime.Install(scriptsRoot, compatible, Console.WriteLine);
        int split = RegisterReuse.Repair(scriptsRoot);
        if (split > 0) Console.WriteLine($"    [C#] Split reused scalar registers in {split} files.");
        int listFiles = SplitList.Repair(scriptsRoot);
        if (listFiles > 0) Console.WriteLine($"    [C#] Mono List adapter for split operations in {listFiles} files.");
        if (keepSdks) ManagedRuntime.Restore(scriptsRoot, scriptsRoot, Console.WriteLine, phase: 2);
        int valueFiles = NativeValueRepair.Repair(scriptsRoot);
        if (valueFiles > 0) Console.WriteLine($"    [C#] SWIG pointer and struct initialization fixes in {valueFiles} files.");
        int eventCount = DelegateRecovery.Restore(scriptsRoot);
        if (eventCount > 0) Console.WriteLine($"    [C#] Recovered {eventCount} instance event pairs.");
        int unityFields = UnityFieldAccess.Repair(scriptsRoot);
        if (unityFields > 0) Console.WriteLine($"    [C#] Restored public Unity properties in {unityFields} files.");
        int guards = RuntimeTypeGuards.Repair(scriptsRoot);
        if (guards>0) Console.WriteLine($"    [C#] Restored {guards} class hierarchy checks.");
        int forwarding = NativeForwarding.Repair(scriptsRoot);
        if (forwarding>0) Console.WriteLine($"    [C#] Restored {forwarding} container forwarding expressions.");
        int lanes = NativeComponents.Repair(scriptsRoot);
        if (lanes>0) Console.WriteLine($"    [C#] Restored {lanes} first vector components.");
        int receivers = JobReceivers.Repair(scriptsRoot,jobs);
        if (receivers>0) Console.WriteLine($"    [C#] Restored {receivers} verified job receivers.");
        int libraryBodies = LibraryBodies.Repair(scriptsRoot);
        if (libraryBodies > 0) Console.WriteLine($"    [C#] Reconstructed {libraryBodies} library bodies from matched data flow.");
        int inferred = NetSpyAdapter.RecoveredTypes.Repair(scriptsRoot);
        if (inferred>0) Console.WriteLine($"    [C#] Rebound {inferred} expressions using recovered type constraints.");
        var audit = ScriptAudit.Read(Path.Combine(projectRoot, "Assets", "Scripts"));
        string auditSummary = audit.Describe();
        string? outZipPath = makeZip ? outputProjectDir + ".zip" : null;
        var stagedZip = Path.Combine(tempWorkDir, "project.zip");
        if (outZipPath != null)
        {
            logger.Step("ZIP", $"正在打包 ZIP: {outZipPath}");
            ZipFile.CreateFromDirectory(projectRoot, stagedZip, CompressionLevel.Fastest, includeBaseDirectory: false);
        }
        Directory.Move(projectRoot, outputProjectDir);
        if (outZipPath != null)
        {
            try { File.Move(stagedZip, outZipPath); }
            catch (IOException ex)
            {
                throw new IOException($"工程已保存到 {outputProjectDir}，发布 ZIP 失败：{ex.Message}", ex);
            }
        }

        sw.Stop();
        string unityVer = ReadUnityVersion(outputProjectDir);

        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("======================================================================");
        Console.WriteLine($"  转换成功！总耗时：{sw.Elapsed.TotalSeconds:F1} 秒 ({sw.Elapsed.TotalMinutes:F2} 分钟)");
        Console.WriteLine($"  Unity 工程目录：{outputProjectDir}");
        if (outZipPath != null)
            Console.WriteLine($"  Unity 压缩包  ：{outZipPath}");
        Console.WriteLine($"  目标 Unity 版本：{unityVer}");
        Console.WriteLine($"  核心资产统计  ：{summary.TotalScripts} 个 C# 脚本 | {summary.TotalScenes} 个场景 | {summary.TotalPrefabs} 个预制体");
        Console.WriteLine($"  Shader 重构   ：总计 {summary.TotalShaders} 个（原版 {summary.OriginalShaders} / 双管线重构 {summary.ReconstructedDualRpShaders} / 裸 Dummy {summary.RemainingBareDummyShaders} / 结构错 {summary.ShaderStructuralErrors}）");
        Console.WriteLine($"  纯净度校验    ：清洗阶段移除包依赖={summary.CleanedManifest} | 清除云端绑定={summary.CleanedProjectSettings} | 工具残留={summary.RemainingCpp2IlRefs}");
        Console.WriteLine($"  打开工程：在 Unity Hub 添加上方目录，使用 Unity Editor {unityVer} 打开。");
        Console.WriteLine("======================================================================");
        Console.ResetColor();

        Console.WriteLine(auditSummary);
        logger.EmitTelemetry($"[完成] Unity {unityVer} | {summary.TotalScripts} 脚本 / {summary.TotalScenes} 场景 / {summary.TotalPrefabs} 预制体 / {summary.TotalShaders} Shader");
        logger.EmitTelemetry($"[审计] {auditSummary}");
        return new ConversionResult(
            outputProjectDir,
            auditSummary,
            unityVer,
            sw.Elapsed,
            outZipPath,
            summary.TotalScripts,
            summary.TotalScenes,
            summary.TotalPrefabs,
            summary.TotalShaders,
            summary.ReconstructedDualRpShaders,
            summary.RemainingBareDummyShaders,
            audit);
    }
    finally
    {
        try
        {
            if (Directory.Exists(tempWorkDir))
                Directory.Delete(tempWorkDir, recursive: true);
        }
        catch { }
    }
}

static List<string> PrepareInputPaths(string fullInput, string tempWorkDir, string ext)
{
    if (ext == "DIR")
    {
        Console.WriteLine("    输入为目录，直接交由引擎识别加载。");
        return [fullInput];
    }

    if (ext == "APK")
    {
        Console.WriteLine("    标准 APK 安装包，直接交由引擎流式加载。");
        return [fullInput];
    }

    if (ext is "APKS" or "XAPK" or "APKM" or "ZIP")
    {
        var extractDir = Path.Combine(tempWorkDir, "unpacked");
        Directory.CreateDirectory(extractDir);
        var fullRoot = Path.GetFullPath(extractDir) + Path.DirectorySeparatorChar;

        using (var archive = ZipFile.OpenRead(fullInput))
        {
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                    continue;
                var destPath = Path.GetFullPath(Path.Combine(extractDir, entry.FullName));
                if (!destPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("安全拦截：检测到异常压缩包路径（Zip-Slip）。");
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                entry.ExtractToFile(destPath, overwrite: false);
            }
        }

        var apks = Directory.GetFiles(extractDir, "*.apk", SearchOption.AllDirectories).ToList();
        var obbs = Directory.GetFiles(extractDir, "*.obb", SearchOption.AllDirectories).ToList();
        var results = new List<string>();
        results.AddRange(apks);
        results.AddRange(obbs);
        if (results.Count > 0)
        {
            Console.WriteLine($"    已从 {ext} 解包 {apks.Count} 个分包 APK 与 {obbs.Count} 个 OBB 资源文件。");
            return AndroidPackageSet.Select(results, extractDir, Console.WriteLine);
        }
        return [extractDir];
    }

    return [fullInput];
}

static string ReadUnityVersion(string projectDir)
{
    var p = Path.Combine(projectDir, "ProjectSettings", "ProjectVersion.txt");
    if (!File.Exists(p)) return "未知";
    var line = File.ReadLines(p).FirstOrDefault(l => l.StartsWith("m_EditorVersion:", StringComparison.OrdinalIgnoreCase));
    return line != null ? line["m_EditorVersion:".Length..].Trim() : "未知";
}

static string SanitizeFileStem(string raw)
{
    var invalid = Path.GetInvalidFileNameChars();
    var clean = new string(raw.Where(c => !invalid.Contains(c)).ToArray()).Trim();
    return string.IsNullOrWhiteSpace(clean) ? "UnityGame" : clean[..Math.Min(clean.Length, 80)];
}

static void PrintError(string message)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] [错误] {message}");
    Console.ResetColor();
}

static void TryOpenFolder(string path)
{
    try
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{path}\"",
            UseShellExecute = true
        });
    }
    catch { }
}

internal sealed record ConversionResult(
    string Directory,
    string AuditSummary,
    string UnityVersion,
    TimeSpan Elapsed,
    string? ZipPath,
    int TotalScripts,
    int TotalScenes,
    int TotalPrefabs,
    int TotalShaders,
    int ReconstructedShaders,
    int BareDummyShaders,
    ScriptAudit Audit);

sealed class LocalConsoleLogger : AssetRipper.Import.Logging.ILogger
{
    public Action<string>? Progress { get; set; }
    public Action<string>? Telemetry { get; set; }

    public void EmitTelemetry(string message) => Telemetry?.Invoke(message);

    public void Step(string tag, string message)
    {
        Progress?.Invoke($"[{tag}] {message}");
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] [{tag}] {message}");
    }

    private int _asmCount;

    public void ResetCounters() => _asmCount = 0;

    public void Log(LogType type, LogCategory category, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        if (type is LogType.Warning or LogType.Error)
            return;

        string msg = message.Trim();
        if (category == LogCategory.ExportProgress)
        {
            if (msg.StartsWith('(')) Progress?.Invoke(msg);
            return;
        }
        if (category == LogCategory.Cpp2IL)
        {
            if (msg.StartsWith("Using actual IL2CPP Metadata version", StringComparison.OrdinalIgnoreCase)
                || msg.StartsWith("Application model created", StringComparison.OrdinalIgnoreCase)
                || msg.StartsWith("Key function addresses found", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"    [IL2CPP] {msg}");
                Telemetry?.Invoke($"[IL2CPP] {msg}");
            }
        }
        else if (category == LogCategory.Import)
        {
            if (msg.Contains("found Unity version:", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"    [引擎] {msg}");
                Telemetry?.Invoke($"[引擎] {msg}");
            }
        }
        else if (category == LogCategory.Export)
        {
            if (msg.StartsWith("Exporting to Unity version", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"    [导出] {msg}");
                Telemetry?.Invoke($"[导出] {msg}");
            }
            else if (msg.StartsWith("Decompiling ", StringComparison.OrdinalIgnoreCase))
            {
                var asm = msg["Decompiling ".Length..].Trim();
                if (!string.IsNullOrEmpty(asm) && !asm.StartsWith("__"))
                {
                    int n = Interlocked.Increment(ref _asmCount);
                    Console.WriteLine($"    [脚本 #{n}] 正在重建程序集: {asm}");
                    Telemetry?.Invoke($"[脚本 #{n}] 正在重建程序集: {asm}");
                }
            }
            else if (msg.StartsWith("[RoslynSafeFix]", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"    [脚本] {msg}");
                Telemetry?.Invoke($"[脚本] {msg}");
            }
            else if (msg.StartsWith("Finished exporting assets", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("    [导出] 场景、预制体、资源与脚本导出完成");
                Telemetry?.Invoke("[导出] 场景、预制体、资源与脚本导出完成");
            }
        }
    }

    public void BlankLine(int numLines) { }
}
