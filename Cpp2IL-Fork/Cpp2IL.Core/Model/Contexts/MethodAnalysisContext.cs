using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Utils;
using LibCpp2IL;
using LibCpp2IL.Metadata;
using StableNameDotNet.Providers;

namespace Cpp2IL.Core.Model.Contexts;

/// <summary>
/// Represents one method within the application. Can be analyzed to attempt to reconstruct the function body.
/// </summary>
public class MethodAnalysisContext : HasGenericParameters, IMethodInfoProvider, ISIL.IOperand
{
    /// <summary>
    /// The underlying metadata for the method.
    ///
    /// Nullable iff this is a subclass.
    /// </summary>
    public readonly Il2CppMethodDefinition? Definition;

    /// <summary>
    /// The analysis context for the declaring type of this method.
    /// </summary>
    public readonly TypeAnalysisContext? DeclaringType;

    /// <summary>
    /// The address of this method as defined in the underlying metadata.
    /// </summary>
    public virtual ulong UnderlyingPointer => Definition?.MethodPointer ?? throw new("Subclasses of MethodAnalysisContext should override UnderlyingPointer");

    public ulong Rva => UnderlyingPointer == 0 ? 0 : AppContext.Binary.GetRva(UnderlyingPointer);

    /// <summary>
    /// The raw method body as machine code in the active instruction set.
    /// </summary>
    public BinarySlice RawBytes = BinarySlice.Empty;

    /// <summary>
    /// The first-stage-analyzed Instruction-Set-Independent Language Instructions.
    /// </summary>
    public List<Instruction>? ConvertedIsil;

    /// <summary>
    /// All ISIL local variables.
    /// </summary>
    public List<LocalVariable> Locals = [];

    /// <summary>
    /// Operands used as parameters.
    /// </summary>
    public List<ISIL.IOperand> ParameterOperands = [];

    /// <summary>
    /// The control flow graph for this method, if one is built.
    /// </summary>
    public ISILControlFlowGraph? ControlFlowGraph;
    internal Ashura.NativeRecovery.Arm64ExceptionMap.Site[] NativeExceptionSites = [];
    internal TypeAnalysisContext? NativeCatchType;

    /// <summary>
    /// Dominance info for the control flow graph.
    /// </summary>
    public DominatorInfo? DominatorInfo;

    public List<string> AnalysisWarnings = [];

    public static int MaxMethodSizeBytes = 30000; // 30KB

    public List<ParameterAnalysisContext> Parameters = [];

    public List<LocalVariable> ParameterLocals = [];

    /// <summary>
    /// Does this method return void?
    /// </summary>
    public bool IsVoid => ReturnType == AppContext.SystemTypes.SystemVoidType;

    public bool IsStatic => (Attributes & MethodAttributes.Static) != 0;

    public bool IsVirtual => (Attributes & MethodAttributes.Virtual) != 0;

    public bool IsAbstract => (Attributes & MethodAttributes.Abstract) != 0;

    public bool IsNewSlot => (Attributes & MethodAttributes.NewSlot) != 0;

    public bool IsFinal => (Attributes & MethodAttributes.Final) != 0;

    protected override int CustomAttributeIndex => Definition?.customAttributeIndex ?? throw new("Subclasses of MethodAnalysisContext should override CustomAttributeIndex if they have custom attributes");

    public override AssemblyAnalysisContext CustomAttributeAssembly => DeclaringType?.DeclaringAssembly ?? throw new("Subclasses of MethodAnalysisContext should override CustomAttributeAssembly if they have custom attributes");

    public override string DefaultName => Definition?.Name ?? throw new("Subclasses of MethodAnalysisContext should override DefaultName");

    public string FullName => DeclaringType == null ? Name : $"{DeclaringType.FullName}::{Name}";

    public string FullNameWithSignature => $"{ReturnType.FullName} {FullName}({string.Join(", ", Parameters.Select(p => p.HumanReadableSignature))})";

    public virtual MethodAttributes DefaultAttributes => Definition?.Attributes ?? throw new($"Subclasses of MethodAnalysisContext should override {nameof(DefaultAttributes)}");

    public virtual MethodAttributes? OverrideAttributes { get; set; }

    public MethodAttributes Attributes
    {
        get => OverrideAttributes ?? DefaultAttributes;
        set => OverrideAttributes = value;
    }

    public virtual MethodImplAttributes DefaultImplAttributes => Definition?.MethodImplAttributes ?? throw new($"Subclasses of MethodAnalysisContext should override {nameof(DefaultImplAttributes)}");

    public virtual MethodImplAttributes? OverrideImplAttributes { get; set; }

    public MethodImplAttributes ImplAttributes
    {
        get => OverrideImplAttributes ?? DefaultImplAttributes;
        set => OverrideImplAttributes = value;
    }

    public MethodAttributes Visibility
    {
        get
        {
            return Attributes & MethodAttributes.MemberAccessMask;
        }
        set
        {
            Attributes = (Attributes & ~MethodAttributes.MemberAccessMask) | (value & MethodAttributes.MemberAccessMask);
        }
    }

    private List<GenericParameterTypeAnalysisContext>? _genericParameters;
    public override List<GenericParameterTypeAnalysisContext> GenericParameters
    {
        get
        {
            // Lazy load the generic parameters
            _genericParameters ??= Definition?.GenericContainer?.GenericParameters.Select(p => new GenericParameterTypeAnalysisContext(p, this)).ToList() ?? [];
            return _genericParameters;
        }
    }

    private ushort Slot => Definition?.slot ?? ushort.MaxValue;

    public virtual TypeAnalysisContext DefaultReturnType => AppContext.ResolveIl2CppType(Definition?.RawReturnType) ?? throw new($"Subclasses of MethodAnalysisContext should override {nameof(DefaultReturnType)}");

    public TypeAnalysisContext? OverrideReturnType { get; set; }

    //TODO Support custom attributes on return types (v31 feature)
    public TypeAnalysisContext ReturnType
    {
        get => OverrideReturnType ?? DefaultReturnType;
        set => OverrideReturnType = value;
    }

    public MethodAnalysisContext? BaseMethod
    {
        get
        {
            if (Definition == null)
                return null;

            var vtable = DeclaringType?.Definition?.VTable;
            if (vtable == null)
                return null;

            for (var i = 0; i < vtable.Length; ++i)
            {
                var vtableEntry = vtable[i];
                if (vtableEntry is null or { Type: not MetadataUsageType.MethodDef } || vtableEntry.AsMethod() != Definition)
                    continue;

                if (IsInterfaceSlot(this, i))
                {
                    continue;
                }

                var baseType = DeclaringType?.DefaultBaseType;
                while (baseType is not null)
                {
                    if (TryGetMethodForSlot(baseType, i, out var method))
                    {
                        return method;
                    }
                    baseType = baseType.DefaultBaseType;
                }
            }
            return null;
        }
    }

    private List<MethodAnalysisContext>? _overrides;

    /// <summary>
    /// The set of interface methods which this method explicitly overrides.
    /// </summary>
    public List<MethodAnalysisContext> Overrides
    {
        get
        {
            // Lazy load the overrides
            return _overrides ??= GetOverrides().ToList();
        }
    }

    private IEnumerable<MethodAnalysisContext> GetOverrides()
    {
        if (Definition == null)
            return [];

        var declaringTypeDefinition = DeclaringType?.Definition;
        if (declaringTypeDefinition == null)
            return [];

        var vtable = declaringTypeDefinition.VTable;
        if (vtable == null)
            return [];

        return GetOverriddenMethods(declaringTypeDefinition, vtable);

        IEnumerable<MethodAnalysisContext> GetOverriddenMethods(Il2CppTypeDefinition declaringTypeDefinition, MetadataUsage?[] vtable)
        {
            for (var i = 0; i < vtable.Length; ++i)
            {
                var vtableEntry = vtable[i];
                if (vtableEntry is null or { Type: not MetadataUsageType.MethodDef })
                    continue;

                if (vtableEntry.AsMethod() != Definition)
                    continue;

                // Interface inheritance
                foreach (var interfaceOffset in declaringTypeDefinition.InterfaceOffsets)
                {
                    if (i >= interfaceOffset.offset)
                    {
                        var interfaceTypeContext = AppContext.ResolveIl2CppType(interfaceOffset.Type);
                        var slot = i - interfaceOffset.offset;
                        if (TryGetMethodForSlot(interfaceTypeContext, slot, out var method) && !IsInterfaceSlot(method, slot))
                        {
                            yield return method;
                        }
                    }
                }
            }
        }
    }

    private static bool IsInterfaceSlot(MethodAnalysisContext method, int slot)
    {
        var declaringTypeDefinition = method.DeclaringType?.Definition;
        if (declaringTypeDefinition == null)
            return false;

        foreach (var interfaceOffset in declaringTypeDefinition.InterfaceOffsets)
        {
            if (slot >= interfaceOffset.offset)
            {
                var interfaceTypeContext = method.AppContext.ResolveIl2CppType(interfaceOffset.Type);
                if (HasMethodForSlot(interfaceTypeContext, slot - interfaceOffset.offset))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool HasMethodForSlot(TypeAnalysisContext declaringType, int slot)
    {
        if (declaringType is GenericInstanceTypeAnalysisContext genericInstanceType)
        {
            return genericInstanceType.GenericType.Methods.Any(m => m.Slot == slot);
        }
        else
        {
            return declaringType.Methods.Any(m => m.Slot == slot);
        }
    }

    private static bool TryGetMethodForSlot(TypeAnalysisContext declaringType, int slot, [NotNullWhen(true)] out MethodAnalysisContext? method)
    {
        if (declaringType is GenericInstanceTypeAnalysisContext genericInstanceType)
        {
            var genericMethod = genericInstanceType.GenericType.Methods.FirstOrDefault(m => m.Slot == slot);
            if (genericMethod is not null)
            {
                method = new ConcreteGenericMethodAnalysisContext(genericMethod, genericInstanceType.GenericArguments, []);
                return true;
            }
        }
        else
        {
            var baseMethod = declaringType.Methods.FirstOrDefault(m => m.Slot == slot);
            if (baseMethod is not null)
            {
                method = baseMethod;
                return true;
            }
        }

        method = null;
        return false;
    }

    public MethodAnalysisContext(Il2CppMethodDefinition? definition, TypeAnalysisContext parent) : base(definition?.token ?? 0, parent.AppContext)
    {
        DeclaringType = parent;
        Definition = definition;

        if (Definition != null)
        {
            InitCustomAttributeData();

            for (var i = 0; i < Definition.InternalParameterData!.Length; i++)
            {
                var parameterDefinition = Definition.InternalParameterData![i];
                Parameters.Add(new(parameterDefinition, i, this));
            }
        }
    }

    public void EnsureRawBytes()
    {
        //Some abstract methods (on interfaces, no less) apparently have a body? Unity doesn't support default interface methods so idk what's going on here.
        //E.g. UnityEngine.Purchasing.AppleCore.dll: UnityEngine.Purchasing.INativeAppleStore::SetUnityPurchasingCallback on among us (itch.io build)
        if (UnderlyingPointer != 0 && !DefaultAttributes.HasFlag(MethodAttributes.Abstract))
        {
            RawBytes = AppContext.InstructionSet.GetRawBytesForMethod(this, this is AttributeGeneratorMethodAnalysisContext);

            if (RawBytes.Length == 0)
            {
                Logger.VerboseNewline("\t\t\tUnexpectedly got 0-byte method body for " + this + $". Pointer was 0x{UnderlyingPointer:X}", "MAC");
            }
        }
    }

    protected MethodAnalysisContext(ApplicationAnalysisContext context) : base(0, context)
    { }

    internal static event System.Action<MethodAnalysisContext>? JobCalls;

    [MemberNotNull(nameof(ConvertedIsil))]
    public void Analyze()
    {
        if (MaxMethodSizeBytes != -1 && RawBytes.Length > MaxMethodSizeBytes)
        {
            Logger.WarnNewline($"Method {FullName} is too big ({RawBytes.Length} bytes), skipping analysis.");
            ConvertedIsil = [];
            return;
        }

        if (ConvertedIsil != null)
            return;

        if (UnderlyingPointer == 0)
        {
            ConvertedIsil = [];
            return;
        }

        ConvertedIsil = AppContext.InstructionSet.GetIsilFromMethod(this);
        ParameterOperands = AppContext.InstructionSet.GetParameterOperandsFromMethod(this);

        if (ConvertedIsil.Count == 0)
            return; //Nothing to do, empty function

        ControlFlowGraph = new ISILControlFlowGraph(ConvertedIsil);

        // Indirect jumps/calls should probably be resolved here before stack analysis

        StackAnalyzer.Analyze(this);

        // Dominator info must be computed after stack analysis, which removes unreachable/empty
        // blocks and would otherwise leave the dominator tree out of sync with the graph SSA sees.
        DominatorInfo = new DominatorInfo(ControlFlowGraph);

        // Create locals
        SsaForm.Build(this);
        LocalVariables.CreateAll(this);

        // Capture AAPCS64 X8 indirect-return stack slots BEFORE DeadCodeEliminator drops dead `Move X8, &slot`
        // instructions whose consumer call hasn't been resolved yet (e.g. List<T>.GetEnumerator).
        MetadataResolver.CaptureArm64HiddenReturnSlots(this);

        // Fold the explicit per-comparison flag arithmetic back into single relational comparisons,
        // then eliminate the now-dead flag computations. Both run in SSA form, where each
        // flag/temporary has a single, version-stable definition. Preserve writes to stack sub-slots
        // inside address-taken stack structs until LocalVariables resolves struct types and binds them.
        FlagConditionRecovery.Run(this);
        DeadCodeEliminator.Run(this, preserveAddressedStackSubSlots: true);

        // Resolve call targets, strings and getters, then run the combined type-propagation and
        // field-resolution fixpoint - all while still in SSA form, so every local is
        // single-assignment and a type, once known, is stable for that value.
        MetadataResolver.ResolveAll(this);
        MetadataResolver.RecoverCopiedArm64Returns(this);

        // Resolve KeyFunctionAddress calls, then collect what removing the write barriers left dead.
        KeyFunctionRecovery.Run(this);
        DeadCodeEliminator.Run(this, preserveAddressedStackSubSlots: true);

        // Delete any il2cpp_codegen_initialize_runtime_metadata/il2cpp_codegen_initialize_method
        // Keep preserveAddressedStackSubSlots=true on all pre-typing cleanup passes so sibling stack
        // struct sub-slot writes (e.g. Vector3 .y/.z via STP/STR D) survive until LocalVariables binds them.
        MetadataInitGuardRemover.Run(this, preserveAddressedStackSubSlots: true);

        // Delete inlined GC write barriers
        WriteBarrierRecovery.Run(this, preserveAddressedStackSubSlots: true);

        InjectedCheckRemover.Run(this, preserveAddressedStackSubSlots: true);

        InterfaceDispatchRecovery.Run(this, preserveAddressedStackSubSlots: true);

        // Turn leftover metadata-init calls into moves BEFORE the typing fixpoint. The value they
        // return is the initialized Il2CppClass*/MethodInfo* that the surrounding code then reads
        // through ([klass + staticFields], [klass + initFlag], the vtable, ...), so the move has to
        // exist while types are being seeded - SeedRuntimeClassTypes turns "Move dest, typeUsage"
        // into a RuntimeClass-typed local. Running this after the fixpoint, as it used to, left every
        // one of those bases untyped and so every read through them unresolved.
        MetadataInitGuardRemover.RewriteUnguardedInits(this);

        LocalVariables.ResolveTypesAndFields(this);

        // Key-function rewrites that need resolved argument types (box, array allocation, as/is cast)
        // plus typed ARM64 runtime helpers (UnboxChecked, UnboxGeneric, ArrayGet/Set helpers).
        // Runs after the fixpoint but before SSA is destroyed, so class-pointer args are typed and a
        // void call's return is still carried by ImplicitDefinition.
        var postTypingChanged = KeyFunctionRecovery.RunPostTyping(this);
        postTypingChanged |= MetadataResolver.ResolveArm64PostTypingHelpers(this);
        if (postTypingChanged)
            LocalVariables.ResolveTypesAndFields(this);

        // 再次清理经过类型解析与异常辅助识别后新暴露出的 IL2CPP 注入空检查/越界检查块
        InjectedCheckRemover.Run(this);

        // Needs the MethodInfo* receivers typed, so runs after resolution unlike the class-init guards
        MetadataInitGuardRemover.RunRgctx(this);

        // Anything the fixpoint newly exposed (a call resolved late can leave another init behind).
        MetadataInitGuardRemover.RewriteUnguardedInits(this);

        // Re-run post-typing key-function rewrites after RGCTX resolution (recovers generic `box T` / `isinst T`
        // whose class pointers came from RGCTX tables), then refresh types/checks if anything resolved.
        if (KeyFunctionRecovery.RunPostTyping(this))
        {
            LocalVariables.ResolveTypesAndFields(this);
            InjectedCheckRemover.Run(this);
        }

        // Re-run interface dispatch recovery now that RGCTX/RuntimeClass types and unguarded inits are resolved.
        InterfaceDispatchRecovery.Run(this);

        // Needs type resolved for delegate locals
        DelegateInvokeRecovery.Run(this);
        HfaAndPackedStructRecovery.RecoverAdjacentIntCopies(this);
        BooleanFlagSimplifier.Run(this);
        DeadCodeEliminator.Run(this);

        // Citirile din bazinul de constante al compilatorului devin constante aici: dupa ce rezolvarea
        // metadatelor si-a luat partea din adresele absolute (un literal sau un Il2CppClass* nu trebuie
        // furat si facut intreg), si inainte de propagarea de mai jos, ca sa ajunga la locul in care sunt
        // folosite - iar FloatLiteralRecovery, si mai tarziu, sa le poata citi ca float dupa tipul acelui loc.
        ConstantDataRecovery.Run(this);
        JobCalls?.Invoke(this);
        RectangularAccess.Run(this);
        NativeBufferRecovery.Run(this);

        // Copy/constant propagation belongs in SSA, where one definition dominates all uses and phis
        // make joins explicit, so forwarding a value is an unconditional global substitution.
        SsaSimplifier.Run(this);

        // Folding a constant exposes more to propagate
        for (var i = 0; i < 8 && ConstantFolder.Run(this); i++)
            SsaSimplifier.Run(this);

        // 恢复跨分支指针 Phi 的只读托管成员加载（消除 Clang 尾部合并与多分量 CSEL 产生的 T[] + int / Class + int 与 Unmanaged memory load）
        var pointerPhiChanged = false;
        for (var phiIter = 0; phiIter < 3 && PointerPhiRecovery.Run(this); phiIter++)
        {
            pointerPhiChanged = true;
            SsaSimplifier.Run(this);
            DeadCodeEliminator.Run(this);
        }
        if (pointerPhiChanged)
        {
            // Newly materialized reference-type Phi values (e.g. LCA `MaskableGraphic` from `Image` / `RawImage`)
            // can unlock downstream virtual/interface/delegate dispatch while still in SSA form.
            LocalVariables.ResolveTypesAndFields(this);
            InterfaceDispatchRecovery.Run(this);
            DelegateInvokeRecovery.Run(this);
            SsaSimplifier.Run(this);
            DeadCodeEliminator.Run(this);
        }

        // 折叠同源 HFA Pack 并恢复 8 字节打包结构体（RefreshRate/Vector2 等）的 >> 32 及首字段标量算术
        HfaAndPackedStructRecovery.Run(this);
        if (ArrayRecovery.RecoverAccesses(this))
            HfaAndPackedStructRecovery.Run(this);
        SsaSimplifier.Run(this);
        DeadCodeEliminator.Run(this);

        // Drop the inlined castclass checks. Runs here, at the end of the SSA phase, for two reasons:
        // copy propagation has already collapsed the class-pointer reads into the direct
        // [klass + offset] operands the match is written against, and single assignment means the walk
        // back from each comparison to those reads has exactly one definition to follow at every step.
        CastRecovery.Run(this);

        InternalCallGuardRemover.Run(this);
        KeyFunctionRecovery.Run(this);

        SsaForm.Remove(this);

        // Phi removal leaves a copy per merged version, most of which can share one local
        CopyCoalescer.Run(this);

        // Now out of SSA: clean up the per-edge copies that phi removal introduced (a local can have
        // several definitions merging at a join here, so this pass propagates conservatively), then
        // drop dead locals.
        Simplifier.Simplify(this);

        // 拆分 Clang 尾部合并的共享委托构造函数调用，使每个 switch 分支的 Newobj 与具体 methodof(...) 融合为合法 ldftn + newobj
        DelegateInvokeRecovery.SplitSharedDelegateConstructors(this);

        // Copy propagation can expose a typed object + offset directly inside arithmetic operands.
        MetadataResolver.ResolveFieldOffsets(this);

        // Simplifier 可能将结构体字段加载（偏移 +0，例如 this.m_EndOffset）内联进标量浮点算术或 Pack，
        // 再次运行 HFA 解包与折叠确保首分量（.x / .r）和同源 Pack 被彻底还原。
        HfaAndPackedStructRecovery.Run(this);

        // A constant written at the start of a struct field wrote the primitive that begins it, not the
        // struct. Needs the folding above, which is what turns the zeroed register into the constant,
        // and has to come before the float literals so the type that decides the bit pattern is the
        // primitive's.
        ScalarFieldStore.Run(this);

        // Fix float literals
        FloatLiteralRecovery.Run(this);

        // Runs late so the array type and length reach the allocation call as operands after copy propagation has inlined them
        ArrayRecovery.Run(this);

        // 将同一基本块内对结构体全部分量的连续逐字段拷贝（例如 arr[i].m_LowerAngle = s.m_LowerAngle; arr[i].m_UpperAngle = s.m_UpperAngle;）
        // 折叠回完整的整结构体赋值（arr[i] = s），并再次折叠 ArrayRecovery 暴露出的同源元素 Pack（如 Pack(arr[i].r/g/b/a) -> arr[i]）
        HfaAndPackedStructRecovery.CollapseWholeStructFieldCopies(this);
        HfaAndPackedStructRecovery.Run(this);

        LocalVariables.TypeAddressedLocals(this);

        // Every consumer of a runtime handle has now had its chance at the read: CastRecovery matched
        // against it, and both rounds of copy propagation have had the option of forwarding it into the
        // uses that can lower it (an [obj + 0] reaching a System.Type argument becomes obj.GetType()).
        // What is left is a store of an il2cpp pointer into a slot that has no managed value, which the
        // generator can only get wrong, so it goes.
        RuntimeHandleReadRemover.Run(this);

        ConstantBranchFolder.Run(this);

        // Near-last, as it depends on the final block layout
        EqualityBranchInverter.Run(this);

        // Every call that was going to resolve now has. Any argument registers it ended up
        // not using are just keeping their definitions alive, so drop them.
        CallArgumentTrimmer.Run(this);
        DeadCodeEliminator.Run(this);

        LocalVariables.RemoveUnused(this);
    }

    public void AddWarning(string warning) => AnalysisWarnings.Add(warning);

    public void ReleaseAnalysisData()
    {
        ConvertedIsil = null;
        ControlFlowGraph = null;
        DominatorInfo = null;
    }

    public ConcreteGenericMethodAnalysisContext MakeGenericInstanceMethod(params IEnumerable<TypeAnalysisContext> methodGenericParameters)
    {
        if (this is ConcreteGenericMethodAnalysisContext methodOnGenericInstanceType)
        {
            return new ConcreteGenericMethodAnalysisContext(methodOnGenericInstanceType.BaseMethodContext, methodOnGenericInstanceType.TypeGenericParameters, methodGenericParameters);
        }
        else
        {
            return new ConcreteGenericMethodAnalysisContext(this, [], methodGenericParameters);
        }
    }

    public ConcreteGenericMethodAnalysisContext MakeConcreteGenericMethod(IEnumerable<TypeAnalysisContext> typeGenericParameters, IEnumerable<TypeAnalysisContext> methodGenericParameters)
    {
        if (this is ConcreteGenericMethodAnalysisContext)
        {
            throw new InvalidOperationException($"Attempted to make a {nameof(ConcreteGenericMethodAnalysisContext)} concrete: {this}");
        }
        else
        {
            return new ConcreteGenericMethodAnalysisContext(this, typeGenericParameters, methodGenericParameters);
        }
    }

    public override string ToString() => $"Method: {FullName}";

    #region StableNameDot implementation

    ITypeInfoProvider IMethodInfoProvider.ReturnType =>
        Definition!.RawReturnType!.ThisOrElementIsGenericParam()
            ? new GenericParameterTypeInfoProviderWrapper(Definition.RawReturnType!.GetGenericParamName())
            : TypeAnalysisContext.GetSndnProviderForType(AppContext, Definition!.RawReturnType);

    IEnumerable<IParameterInfoProvider> IMethodInfoProvider.ParameterInfoProviders => Parameters;

    string IMethodInfoProvider.MethodName => Name;

    MethodAttributes IMethodInfoProvider.MethodAttributes => Attributes;

    MethodSemantics IMethodInfoProvider.MethodSemantics
    {
        get
        {
            if (DeclaringType != null)
            {
                //This one is a bit trickier, as il2cpp doesn't use semantics.
                foreach (var prop in DeclaringType.Properties)
                {
                    if (prop.Getter == this)
                        return MethodSemantics.Getter;
                    if (prop.Setter == this)
                        return MethodSemantics.Setter;
                }

                foreach (var evt in DeclaringType.Events)
                {
                    if (evt.Adder == this)
                        return MethodSemantics.AddOn;
                    if (evt.Remover == this)
                        return MethodSemantics.RemoveOn;
                    if (evt.Invoker == this)
                        return MethodSemantics.Fire;
                }
            }

            return 0;
        }
    }

    #endregion
}
