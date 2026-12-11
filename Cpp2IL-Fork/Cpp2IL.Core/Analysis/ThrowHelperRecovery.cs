using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Finds exception throw helper functions. These eventually look up the type they throw by name
/// (via <c>Class::FromName(corlib, "System", "NullReferenceException")</c>), so the type name appears
/// as a plain C string in the helper's body.
/// </summary>
public static class ThrowHelperRecovery
{
    private const int MaxDepth = 5;
    private const int MaxRaiserDepth = 5;
    private const int MaxStringLength = 64;

    private static readonly HashSet<string> NoReturnPltSymbols =
    [
        "__stack_chk_fail",
        "abort",
        "__cxa_throw",
        "__cxa_rethrow",
        "_ZSt9terminatev",
    ];

    public static TypeAnalysisContext? GetThrownException(ApplicationAnalysisContext appContext, ulong address)
    {
        var name = ResolveName(appContext, address, 0, []);

        if (name == null)
            return null;

        var type = appContext.LibCpp2IlContext.ReflectionCache.GetType(name);

        return type == null ? null : appContext.ResolveContextForType(type);
    }

    public static bool IsNoReturnPltSymbol(string? pltName) =>
        pltName != null && NoReturnPltSymbols.Contains(pltName);

    /// <summary>
    /// 严格判断目标地址是否是永不返回（[[noreturn]]）的异常抛出器或运行时中止桩：
    /// 涵盖 il2cpp_codegen_raise_* / vm::Exception::Raise* 包装链以及 __stack_chk_fail / abort / __cxa_throw。
    /// 仅当整条调用链不含 RET、未被扫描窗口截断且尾调用无条件通向已知抛出入口时返回 true，绝不误伤普通函数。
    /// </summary>
    public static bool IsNoReturnThrowHelper(ApplicationAnalysisContext appContext, ulong address)
    {
        if (address == 0)
            return false;

        if (appContext.NoReturnHelpersByAddress.TryGetValue(address, out var cached))
            return cached;

        var kfa = appContext.GetOrCreateKeyFunctionAddresses();
        if (IsDirectRaiseKeyFunction(kfa, address))
        {
            appContext.NoReturnHelpersByAddress[address] = true;
            return true;
        }

        if (appContext.MethodsByAddress.ContainsKey(address))
        {
            appContext.NoReturnHelpersByAddress[address] = false;
            return false;
        }

        if (IsNoReturnPltSymbol(appContext.Binary.GetPltSymbolName(address)))
        {
            appContext.NoReturnHelpersByAddress[address] = true;
            return true;
        }

        var raise = kfa.il2cpp_vm_exception_raise;
        var nativeThrow = raise != 0
            ? appContext.InstructionSet.InspectThrowHelperDetailed(appContext, raise).CallTargets.LastOrDefault()
            : 0UL;

        var result = CheckNoReturnChain(appContext, address, kfa, raise, nativeThrow, 0, []);
        appContext.NoReturnHelpersByAddress[address] = result;
        return result;
    }

    private static bool IsDirectRaiseKeyFunction(Il2CppApiFunctions.BaseKeyFunctionAddresses kfa, ulong address) =>
        address != 0 && (address == kfa.il2cpp_raise_exception
                         || address == kfa.il2cpp_vm_exception_raise
                         || address == kfa.il2cpp_codegen_raise_exception);

    private static bool CheckNoReturnChain(
        ApplicationAnalysisContext appContext,
        ulong address,
        Il2CppApiFunctions.BaseKeyFunctionAddresses kfa,
        ulong raise,
        ulong nativeThrow,
        int depth,
        HashSet<ulong> visiting)
    {
        if (address == 0)
            return false;

        if (IsDirectRaiseKeyFunction(kfa, address) || (raise != 0 && address == raise) || (nativeThrow != 0 && address == nativeThrow))
            return true;

        if (IsNoReturnPltSymbol(appContext.Binary.GetPltSymbolName(address)))
            return true;

        if (appContext.NoReturnHelpersByAddress.TryGetValue(address, out var cached))
            return cached;

        if (appContext.MethodsByAddress.ContainsKey(address) || depth >= MaxRaiserDepth || !visiting.Add(address))
            return false;

        try
        {
            var (_, _, unconditionalEntryCalls) = appContext.InstructionSet.InspectThrowHelperDetailed(appContext, address);
            if (unconditionalEntryCalls.Count == 0)
                return false;

            // 在首个条件分支/RET 之前的无条件直线代码中，只要任意一条调用必然永不返回，本函数在数学上即必永不返回
            foreach (var target in unconditionalEntryCalls)
            {
                if (CheckNoReturnChain(appContext, target, kfa, raise, nativeThrow, depth + 1, visiting))
                {
                    appContext.NoReturnHelpersByAddress[address] = true;
                    return true;
                }
            }

            return false;
        }
        finally
        {
            visiting.Remove(address);
        }
    }

    // Whether the provided method raises whatever exception it is handed
    // e.g. il2cpp_codegen_raise_exception, il2cpp_codegen_rethrow_exception, vm::Exception::Raise
    public static bool IsExceptionRaiser(ApplicationAnalysisContext appContext, ulong address)
    {
        if (address == 0)
            return false;

        if (appContext.ExceptionRaisersByAddress.TryGetValue(address, out var cached))
            return cached;

        var raise = appContext.GetOrCreateKeyFunctionAddresses().il2cpp_vm_exception_raise;

        if (raise == 0)
            return false;

        // grab the c++ exception raise method from the end of il2cpp::vm::Exception::Raise
        var nativeThrow = appContext.InstructionSet.InspectPotentialThrowHelper(appContext, raise).CallTargets.LastOrDefault();

        // and then check if we're calling it
        var result = nativeThrow != 0 && ReachesCall(appContext, address, nativeThrow, 0, []);

        appContext.ExceptionRaisersByAddress[address] = result;
        return result;
    }

    private static bool ReachesCall(ApplicationAnalysisContext appContext, ulong address, ulong wanted, int depth, HashSet<ulong> visited)
    {
        if (address == wanted)
            return true;

        if (depth >= MaxRaiserDepth || !visited.Add(address))
            return false;

        var (_, callTargets) = appContext.InstructionSet.InspectPotentialThrowHelper(appContext, address);

        return callTargets.Any(target => ReachesCall(appContext, target, wanted, depth + 1, visited));
    }

    private static string? ResolveName(ApplicationAnalysisContext appContext, ulong address, int depth, HashSet<ulong> visiting)
    {
        if (appContext.ThrowHelperNamesByAddress.TryGetValue(address, out var cached))
            return cached;

        if (address == 0 || depth >= MaxDepth || !visiting.Add(address))
            return null;

        try
        {
            var (dataReferences, callTargets) = appContext.InstructionSet.InspectPotentialThrowHelper(appContext, address);

            var name = FindExceptionName(appContext, dataReferences);

            if (name == null)
            {
                foreach (var target in callTargets)
                {
                    name = ResolveName(appContext, target, depth + 1, visiting);

                    if (name != null)
                        break;

                    // 若当前 BL 目标本身为永不返回函数（如 vm::Exception::Raise），其后紧邻的指令属于下一个无关函数，立刻终止扫描
                    if (IsNoReturnThrowHelper(appContext, target))
                        break;
                }
            }

            // 仅在真正得到非空结果或处于顶层无环完成时写入全局共享缓存，严禁在递归途中写临时 null 占位导致多线程竞态毒化！
            if (name != null || depth == 0)
                appContext.ThrowHelperNamesByAddress[address] = name;

            return name;
        }
        finally
        {
            visiting.Remove(address);
        }
    }

    private static string? FindExceptionName(ApplicationAnalysisContext appContext, IReadOnlyList<ulong> dataReferences)
    {
        foreach (var address in dataReferences)
            if (ReadCStringAtVirtualAddress(appContext, address) is { } text && text.EndsWith("Exception", StringComparison.Ordinal))
                return text;

        return null;
    }

    //TODO didn't we have a helper for this somewhere? Can't find it. Maybe got deleted. Maybe it's just too late
    internal static string? ReadCStringAtVirtualAddress(ApplicationAnalysisContext appContext, ulong address, int maxLength = MaxStringLength)
    {
        long offset;

        try
        {
            offset = appContext.Binary.MapVirtualAddressToRaw(address, false);
        }
        catch
        {
            return null;
        }

        if (offset <= 0)
            return null;

        var content = appContext.Binary.GetRawBinaryContent();
        var end = offset;

        while (end < content.Length && end - offset < maxLength && content[(int)end] != 0)
        {
            var c = content[(int)end];

            if (c < 32 || c >= 127)
                return null;

            end++;
        }

        if (end == offset || end >= content.Length || content[(int)end] != 0)
            return null;

        var characters = new char[end - offset];

        for (var i = 0; i < characters.Length; i++)
            characters[i] = (char)content[(int)offset + i];

        return new string(characters);
    }
}
