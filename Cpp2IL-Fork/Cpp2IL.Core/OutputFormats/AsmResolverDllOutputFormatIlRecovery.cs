using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AssetRipper.CIL;
using Cpp2IL.Core.Extensions;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.OutputFormats;

public class AsmResolverDllOutputFormatIlRecovery : AsmResolverDllOutputFormat
{
    public override string OutputFormatId => "dll_il_recovery";

    public override string OutputFormatName => "DLL files with IL Recovery";

    public override List<AssemblyDefinition> BuildAssemblies(ApplicationAnalysisContext context)
    {
        //We're going to need key function addresses, so grab them. This way the logging is more consistent
        Logger.InfoNewline("Finding key function addresses...");
        var start = DateTime.Now;
        _ = context.GetOrCreateKeyFunctionAddresses();
        Logger.InfoNewline($"Key function addresses found in {DateTime.Now.Subtract(start).TotalMilliseconds}ms");

        IlGenerator.InjectHelpersType(context);

        var assemblies = base.BuildAssemblies(context);
        ReconstructStrippedInternalsVisibleTo(assemblies);
        return assemblies;
    }

    /// <summary>
    /// IL2CPP strips [assembly: InternalsVisibleTo(...)] attributes during compilation, breaking legitimate
    /// cross-assembly internal member accesses across multi-assembly libraries (e.g. Mirror -> Mirror.Components /
    /// Mirror.Transports / Mirror.Examples). Scan recovered CIL across non-system assemblies and restore the exact
    /// stripped InternalsVisibleTo attributes whenever assembly A accesses an internal type/member of assembly B.
    /// </summary>
    private static void ReconstructStrippedInternalsVisibleTo(List<AssemblyDefinition> assemblies)
    {
        if (assemblies.Count < 2)
            return;

        static bool IsSystemOrEngineAssembly(string? name)
        {
            if (string.IsNullOrEmpty(name))
                return true;
            return name!.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
                || name.Equals("System", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("mscorlib", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("UnityEngine", StringComparison.OrdinalIgnoreCase)
                || name.Equals(ApplicationAnalysisContext.SharedInjectedAssemblyName, StringComparison.OrdinalIgnoreCase);
        }

        static bool HasInternalVisibility(TypeDefinition? td)
        {
            for (var cur = td; cur != null; cur = cur.DeclaringType)
            {
                if (cur.IsNested)
                {
                    if (cur.IsNestedAssembly || cur.IsNestedFamilyOrAssembly || cur.IsNestedFamilyAndAssembly)
                        return true;
                }
                else if (cur.IsNotPublic)
                {
                    return true;
                }
            }
            return false;
        }

        var asmByName = new Dictionary<string, AssemblyDefinition>(StringComparer.OrdinalIgnoreCase);
        var typesByAsmAndFullName = new Dictionary<(string Asm, string FullName), TypeDefinition>();
        foreach (var asm in assemblies)
        {
            var n = asm.Name?.Value;
            if (string.IsNullOrEmpty(n) || asmByName.ContainsKey(n!))
                continue;
            asmByName[n!] = asm;
            if (!IsSystemOrEngineAssembly(n) && asm.ManifestModule != null)
            {
                foreach (var td in asm.ManifestModule.GetAllTypes())
                    typesByAsmAndFullName[(n!, td.FullName)] = td;
            }
        }

        var friendships = new Dictionary<AssemblyDefinition, HashSet<string>>();

        TypeDefinition? LookupTargetType(ITypeDescriptor? desc)
        {
            if (desc == null)
                return null;
            if (desc is TypeDefinition tdDirect)
                return tdDirect;
            if (desc is TypeSpecification ts)
                return LookupTargetType(ts.Signature?.GetUnderlyingTypeDefOrRef());
            var scopeName = desc.Scope?.GetAssembly()?.Name?.Value;
            if (string.IsNullOrEmpty(scopeName) || IsSystemOrEngineAssembly(scopeName))
                return null;
            return typesByAsmAndFullName.TryGetValue((scopeName!, desc.FullName), out var resolved) ? resolved : null;
        }

        void RecordIfInternal(AssemblyDefinition callerAsm, string callerName, TypeDefinition? targetType, bool memberIsInternal)
        {
            if (targetType?.DeclaringModule?.Assembly is not { } targetAsm || ReferenceEquals(targetAsm, callerAsm))
                return;
            var targetName = targetAsm.Name?.Value;
            if (IsSystemOrEngineAssembly(targetName) || !asmByName.ContainsKey(targetName!))
                return;
            if (!memberIsInternal && !HasInternalVisibility(targetType))
                return;

            if (!friendships.TryGetValue(targetAsm, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                friendships[targetAsm] = set;
            }
            set.Add(callerName);
        }

        foreach (var callerAsm in assemblies)
        {
            var callerName = callerAsm.Name?.Value;
            if (IsSystemOrEngineAssembly(callerName))
                continue;
            var module = callerAsm.ManifestModule;
            if (module == null)
                continue;

            foreach (var type in module.GetAllTypes())
            {
                foreach (var method in type.Methods)
                {
                    var body = method.CilMethodBody;
                    if (body == null)
                        continue;

                    foreach (var ins in body.Instructions)
                    {
                        switch (ins.Operand)
                        {
                            case IFieldDescriptor fieldDesc:
                            {
                                var targetType = LookupTargetType(fieldDesc.DeclaringType);
                                if (targetType != null)
                                {
                                    var fd = fieldDesc as FieldDefinition
                                        ?? targetType.Fields.FirstOrDefault(f => f.Name == fieldDesc.Name);
                                    if (fd != null)
                                        RecordIfInternal(callerAsm, callerName!, targetType,
                                            fd.IsAssembly || fd.IsFamilyOrAssembly || fd.IsFamilyAndAssembly);
                                }
                                break;
                            }
                            case IMethodDescriptor methodDesc:
                            {
                                var baseMethod = methodDesc is MethodSpecification ms ? ms.Method : methodDesc;
                                var targetType = LookupTargetType(baseMethod?.DeclaringType);
                                if (targetType != null && baseMethod != null)
                                {
                                    var md = baseMethod as MethodDefinition
                                        ?? targetType.Methods.FirstOrDefault(m => m.Name == baseMethod.Name
                                            && (m.Parameters.Count == (baseMethod.Signature?.ParameterTypes.Count ?? -1)));
                                    if (md != null)
                                        RecordIfInternal(callerAsm, callerName!, targetType,
                                            md.IsAssembly || md.IsFamilyOrAssembly || md.IsFamilyAndAssembly);
                                }
                                break;
                            }
                            case ITypeDefOrRef typeRef:
                            {
                                var td = LookupTargetType(typeRef);
                                if (td != null)
                                    RecordIfInternal(callerAsm, callerName!, td, false);
                                break;
                            }
                        }
                    }
                }
            }
        }

        foreach (var kv in friendships)
        {
            var targetAsm = kv.Key;
            var callerNames = kv.Value;
            var module = targetAsm.ManifestModule;
            if (module == null)
                continue;

            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var ci = 0; ci < targetAsm.CustomAttributes.Count; ci++)
            {
                var ca = targetAsm.CustomAttributes[ci];
                if (ca.Constructor?.DeclaringType?.FullName == "System.Runtime.CompilerServices.InternalsVisibleToAttribute"
                    && ca.Signature?.FixedArguments.Count == 1
                    && ca.Signature.FixedArguments[0].Element is AsmResolver.Utf8String s)
                {
                    existing.Add(s.Value);
                }
            }

            var factory = module.CorLibTypeFactory;
            var ivtCtorRef = factory.CorLibScope
                .CreateTypeReference("System.Runtime.CompilerServices", "InternalsVisibleToAttribute")
                .CreateMemberReference(".ctor", MethodSignature.CreateInstance(factory.Void, [factory.String]));
            var importedCtor = (ICustomAttributeType)module.DefaultImporter.ImportMethod(ivtCtorRef);

            var sortedCallers = new List<string>(callerNames);
            sortedCallers.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (var callerName in sortedCallers)
            {
                if (existing.Contains(callerName))
                    continue;
                var sig = new CustomAttributeSignature(new CustomAttributeArgument(factory.String, callerName));
                targetAsm.CustomAttributes.Add(new CustomAttribute(importedCtor, sig));
            }
        }
    }

    public static bool SkipSdkRecovery { get; set; } =
        Environment.GetEnvironmentVariable("CPP2IL_KEEP_SDK_IL") != "1"
        && Environment.GetEnvironmentVariable("ASSETRIPPER_STRIP_SDKS") != "0";

    private static readonly string[] SdkModulePrefixes =
    [
        "MaxSdk", "AppLovin", "GoogleMobileAds", "AdMob", "IronSource", "LevelPlay",
        "Amazon.Scripts", "AmazonAds", "Amazon.APS", "Vungle", "Liftoff", "Chartboost",
        "AdColony", "Tapjoy", "Fyber", "MoPub", "InMobi", "Mintegral", "Pangle",
        "ByteDance.Union", "Yodo1", "BidMachine", "Moloco", "Bigo", "TopOn", "AnyThink",
        "TradPlus", "Smaato", "Ogury", "StartApp", "Meta.AudienceNetwork", "AudienceNetwork",
        "Adjust", "AdjustSdk", "AppsFlyer", "AppsFlyerSDK", "Firebase", "Facebook.Unity", "Facebook.Wit",
        "Google.Ads", "Google.UMP", "Google.Play", "GooglePlayGames", "Google.MiniJson", "Google.VersionHandler",
        "Google.ExternalDependencyManager", "SingularSDK", "SingularSdk", "Singular.Unity", "Tenjin", "GameAnalytics",
        "Kochava", "BranchUnityWrapper", "BranchSdk", "Branch.SDK", "OneSignal", "Amplitude", "Mixpanel", "ThinkingAnalytics",
        "TalkingData", "Umeng", "Flurry", "ByteBrew", "Datadog", "Sentry", "Bugsnag",
        "Backtrace", "Embrace", "CleverTap", "Braze", "Airship", "Leanplum",
        "revenuecat", "Adapty", "Qonversion", "Superwall",
        "HomaGames", "HomaBelly", "Voodoo", "VoodooSauce", "LionStudios", "LionAnalytics",
        "LionCore", "Supersonic", "SupersonicWisdom", "CrazyLabs", "TabTale", "CLIK",
        "SayGames", "SayKit", "Kwalee", "AzurGames", "TapNation", "Rollic", "ElephantSdk", "Elephant.Core",
        "GoodJobGames", "BoomBit", "Gismart", "MondayOFF", "Playgendary", "Ketchapp",
        "ZPLAY", "YsoCorp", "CodaPlatform",
    ];

    private static readonly string[] ExtraSdkModulePrefixes = ParseExtraSdkPrefixes();

    private static string[] ParseExtraSdkPrefixes()
    {
        var env = Environment.GetEnvironmentVariable("ASSETRIPPER_EXTRA_SDK_PREFIXES");
        return string.IsNullOrWhiteSpace(env)
            ? []
            : env.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToArray();
    }

    private static bool IsThirdPartySdkModule(string moduleName)
    {
        var clean = moduleName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? moduleName[..^4]
            : moduleName;
        foreach (var prefix in SdkModulePrefixes)
        {
            if (clean.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && (clean.Length == prefix.Length || clean[prefix.Length] is '.' or '_' or '-'))
                return true;
        }
        foreach (var prefix in ExtraSdkModulePrefixes)
        {
            if (clean.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && (clean.Length == prefix.Length || clean[prefix.Length] is '.' or '_' or '-'))
                return true;
        }
        return false;
    }

    protected override void FillMethodBody(MethodDefinition methodDefinition, MethodAnalysisContext methodContext)
    {
        var module = methodDefinition.DeclaringModule!;
        var moduleName = module.Name!.ToString();
        var shouldSkip = moduleName.StartsWith("UnityEngine.") || moduleName.StartsWith("Unity.") ||
                         moduleName.StartsWith("System.") || moduleName == "System" ||
                         moduleName.StartsWith("mscorlib") ||
                         (SkipSdkRecovery && IsThirdPartySdkModule(moduleName));

        if (!methodDefinition.IsManagedMethodWithBody())
            return;

        methodDefinition.CilMethodBody = new();
        var instructions = methodDefinition.CilMethodBody.Instructions;

        if (shouldSkip)
        {
            FillMethodBodyWithStub(methodDefinition);
            return;
        }

        try
        {
            Interlocked.Increment(ref TotalMethodCount);

            methodContext.Analyze();

            if (methodContext.ConvertedIsil.Count == 0)
                FillMethodBodyWithStub(methodDefinition);
            else
                IlGenerator.GenerateIl(methodContext, methodDefinition);

            //WriteControlFlowGraph(methodContext, Path.Combine(Environment.CurrentDirectory, "Cpp2IL", "bin", "Debug", "net9.0", "cpp2il_out", "cfg"));

            Interlocked.Increment(ref SuccessfulMethodCount);
        }
        catch (Exception e)
        {
            // Known analysis limitations (DecompilerException) get a one-line warning; anything
            // else is an unexpected bug and keeps its (collapsed) stack trace.
            var detail = e is DecompilerException ? e.Message : e.ToCollapsedString();

            if (detail.Length > 1000) // unbounded ldstrs can overflow the 24 bit #US heap offset space
                detail = detail[..1000] + "…";

            if (e is DecompilerException)
                Logger.WarnNewline($"Skipping {methodContext.FullName}: {e.Message}");
            else
                Logger.ErrorNewline($"Decompiling {methodContext.FullName} failed: {detail}");
            
            methodDefinition.CilMethodBody = new();
            instructions = methodDefinition.CilMethodBody.Instructions;

            var factory = module.CorLibTypeFactory;
            var exceptionCtor = factory.CorLibScope
                .CreateTypeReference("System", "Exception")
                .CreateMemberReference(".ctor", MethodSignature.CreateInstance(factory.Void, [factory.String]));

            instructions.Add(CilOpCodes.Ldstr, detail);
            instructions.Add(CilOpCodes.Newobj, exceptionCtor);
            instructions.Add(CilOpCodes.Throw);
        }

        // Aici, si nu in GenerateIl, fiindca un constructor ajunge sa aiba corp pe trei cai, nu pe una:
        // generat din ISIL, ciot atunci cand nu exista cod nativ de tradus, si corpul de exceptie cand
        // analiza a crapat. Ciotul este chiar familia cea mai numeroasa - un `.ctor` ciot este doar `ret`,
        // adica exact cele 207 ThisUninitReturn raportate la offset 0 - deci o reparatie pusa doar pe calea
        // generata ar fi sarit tocmai peste ele.
        Analysis.ConstructorChain.Ensure(methodDefinition);

        methodContext.ReleaseAnalysisData();
    }

    public static void WriteControlFlowGraph(MethodAnalysisContext method, string outputPath)
    {
        var graph = method.ControlFlowGraph;

        var sb = new StringBuilder();
        var edges = new List<(int, int)>();

        sb.AppendLine("digraph ControlFlowGraph {");
        sb.AppendLine("    \"label\"=\"Control flow graph\"");

        // no instructions
        graph ??= new ISILControlFlowGraph([]);

        var methodText = $@"{CsFileUtils.GetKeyWordsForMethod(method)} {method.FullNameWithSignature}
parameter locals: {string.Join(", ", method.ParameterLocals)}
parameter operands: {string.Join(", ", method.ParameterOperands)}";

        foreach (var block in graph.Blocks)
        {
            if (block == graph.EntryBlock || block == graph.ExitBlock)
            {
                var isEntry = block == graph.EntryBlock;
                sb.AppendLine($"""
                               	{block.ID} [
                               		"color"="{(isEntry ? "green" : "red")}"
                               		"label"="{(isEntry ? $"Entry ({block.ID})\n{methodText}" : $"Exit ({block.ID})")}"
                               	]
                               """);
            }
            else
            {
                sb.AppendLine($"""
                               	{block.ID} [
                               		"shape"="box"
                               		"label"="{block.ToString().EscapeString().Replace("\\r", "")}"
                               	]
                               """);
            }

            edges.AddRange(block.Successors.Select(b => (block.ID, b.ID)));
        }

        foreach (var edge in edges)
            sb.AppendLine($"    {edge.Item1} -> {edge.Item2}");

        sb.AppendLine("}");

        var type = method.DeclaringType!;
        var assemblyName = MiscUtils.CleanPathElement(type.DeclaringAssembly.CleanAssemblyName);
        var typePath = Path.Combine(type.FullName.Split('.').Select(MiscUtils.CleanPathElement).ToArray());
        var directoryPath = Path.Combine(outputPath, assemblyName, typePath);

        var methodName = MiscUtils.CleanPathElement(method.Name + "_" + string.Join("_",
            method.Parameters.Select(p => MiscUtils.CleanPathElement(p.ParameterType.Name))));
        var path = Path.Combine(directoryPath, methodName) + ".dot";

        if (path.Length > 260)
        {
            path = path[..250];
            path += ".dot";
        }

        var directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory))
            Directory.CreateDirectory(directory);

        File.WriteAllText(path, sb.ToString());
    }
}
