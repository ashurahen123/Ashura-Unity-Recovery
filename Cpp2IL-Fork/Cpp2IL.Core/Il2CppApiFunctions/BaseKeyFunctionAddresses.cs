using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;
using Iced.Intel;
using LibCpp2IL;
using LibCpp2IL.Reflection;

namespace Cpp2IL.Core.Il2CppApiFunctions;

[SuppressMessage("ReSharper", "InconsistentNaming")]
public abstract class BaseKeyFunctionAddresses
{
    public ulong il2cpp_codegen_initialize_method; //Either this
    public ulong il2cpp_codegen_initialize_runtime_metadata; //Or this, are present, depending on metadata version, but not exported.
    public ulong il2cpp_codegen_initialize_runtime_metadata_inline; //Thunk of the above without the memory barrier, and it hands the value back. Exception handlers use it.
    public ulong il2cpp_vm_metadatacache_initializemethodmetadata; //This is thunked from the above (but only pre-27?)
    public ulong il2cpp_runtime_class_init_export; //Api function (exported)
    public ulong il2cpp_runtime_class_init_actual; //Thunked from above
    public ulong il2cpp_codegen_runtime_class_init; //Thunked TO the above, called by managed method bodies
    public ulong il2cpp_object_new; //Api Function (exported)
    public ulong il2cpp_vm_object_new; //Thunked from above
    public ulong il2cpp_codegen_object_new; //Thunked TO above
    public ulong il2cpp_array_new_specific; //Api function (exported)
    public ulong il2cpp_vm_array_new_specific; //Thunked from above
    public ulong SzArrayNew; //Thunked TO above.
    public ulong il2cpp_type_get_object; //Api function (exported)
    public ulong il2cpp_vm_reflection_get_type_object; //Thunked from above
    public ulong il2cpp_resolve_icall; //Api function (exported)
    public ulong InternalCalls_Resolve; //Thunked from above.

    public ulong il2cpp_string_new; //Api function (exported)
    public ulong il2cpp_vm_string_new; //Thunked from above
    public ulong il2cpp_string_new_wrapper; //Api function
    public ulong il2cpp_vm_string_newWrapper; //Thunked from above
    public ulong il2cpp_codegen_string_new_wrapper; //Not sure if actual name, used in ARM64 attribute gens, thunks TO above.

    public ulong il2cpp_value_box; //Api function (exported)
    public ulong il2cpp_vm_object_box; //Thunked from above

    public ulong il2cpp_object_unbox; //Api function
    public ulong il2cpp_vm_object_unbox; //Thunked from above

    public ulong il2cpp_raise_exception; //Api function (exported)
    public ulong il2cpp_vm_exception_raise; //Thunked from above
    public ulong il2cpp_codegen_raise_exception; //Thunked TO above. don't know real name.

    public ulong il2cpp_vm_object_is_inst; //Not exported, not thunked. Can be located via the Type#IsInstanceOfType icall.

    public ulong il2cpp_codegen_write_barrier; //Not exported, not thunked. Located via corlib methods which store a reference into a field. Zero if the build has write barriers disabled.

    public ulong AddrPInvokeLookup; //TODO Re-find this and fix name

    /// <summary>
    /// Virtual address of the global <c>il2cpp_defaults</c> struct (first field = <c>corlib</c>),
    /// located via exported <c>il2cpp_get_corlib</c>. Used to resolve <c>il2cpp_defaults.*_class</c>
    /// loads emitted by Unity 2021/2022/6000 codegen (e.g. <c>string_class</c>, <c>int32_class</c>).
    /// </summary>
    public ulong Il2CppDefaultsAddress { get; protected set; }

    /// <summary>
    /// Measured byte offset of <c>il2cpp_defaults.string_class</c> from <see cref="Il2CppDefaultsAddress"/>
    /// (typically <c>18 * ptrSize</c> on Unity 2021.2+/2022/6000 with <c>corlib_gen</c>, or <c>17 * ptrSize</c>
    /// on earlier Unity builds without <c>corlib_gen</c>), or 0 if not directly calibrated.
    /// </summary>
    public int Il2CppDefaultsStringClassOffset { get; protected set; }

    private Dictionary<ulong, TypeAnalysisContext>? _il2CppDefaultsClassMap;

    public IEnumerable<KeyValuePair<string, ulong>> Pairs => resolvedAddressMap;

    protected ApplicationAnalysisContext _appContext = null!; //Always initialized before used

    protected LibCpp2IlReflectionCache ReflectionCache =>
        _appContext.LibCpp2IlContext.ReflectionCache;

    private readonly Dictionary<string, ulong> resolvedAddressMap = [];
    private readonly HashSet<ulong> resolvedAddressSet = [];

    // A call site does not always target a key function directly: the compiler frequently emits a jmp
    // thunk and calls that instead. Comparing the raw call target against resolvedAddressSet then misses
    // the function and the call degrades into a "Method not found" marker. Follow one level of thunk and
    // report the destination only when it is itself a resolved key function, so ordinary addresses are
    // returned untouched. Cached because GetThunkTarget re-decodes the binary and analysis runs threaded.
    private readonly ConcurrentDictionary<ulong, ulong> canonicalKeyFunctionCache = new();

    public ulong CanonicalizeKeyFunctionAddress(ulong address)
    {
        if (address == 0 || resolvedAddressSet.Contains(address))
            return address;

        return canonicalKeyFunctionCache.GetOrAdd(address, addr =>
        {
            try
            {
                var thunkTarget = _appContext.InstructionSet.GetThunkTarget(_appContext, addr);
                if (thunkTarget != 0 && resolvedAddressSet.Contains(thunkTarget))
                    return thunkTarget;
            }
            catch
            {
                //Not decodable as a thunk, so treat it as an ordinary address.
            }

            return addr;
        });
    }

    public bool IsKeyFunctionAddress(ulong address)
    {
        return address != 0 && (resolvedAddressSet.Contains(address) || CanonicalizeKeyFunctionAddress(address) != address);
    }

    private void FindExport(string name, out ulong ptr)
    {
        Logger.Verbose($"\tLooking for Exported {name} function...");
        ptr = _appContext.Binary.GetVirtualAddressOfExportedFunctionByName(name);

        Logger.VerboseNewline(ptr == 0 ? "Not found" : $"Found at 0x{ptr:X}");
    }

    public virtual void Find(ApplicationAnalysisContext applicationAnalysisContext)
    {
        _appContext = applicationAnalysisContext;
        Init(applicationAnalysisContext);

        //Try to find System.Exception (should always be there)
        TryGetInitMetadataFromException();

        //New Object
        FindExport("il2cpp_object_new", out il2cpp_object_new);

        //Type => Object
        FindExport("il2cpp_type_get_object", out il2cpp_type_get_object);

        //Resolve ICall
        FindExport("il2cpp_resolve_icall", out il2cpp_resolve_icall);

        //New String
        FindExport("il2cpp_string_new", out il2cpp_string_new);

        //New string wrapper
        FindExport("il2cpp_string_new_wrapper", out il2cpp_string_new_wrapper);

        //Box Value
        FindExport("il2cpp_value_box", out il2cpp_value_box);

        //Unbox Value
        FindExport("il2cpp_object_unbox", out il2cpp_object_unbox);

        //Raise Exception
        FindExport("il2cpp_raise_exception", out il2cpp_raise_exception);

        //Class Init
        FindExport("il2cpp_runtime_class_init", out il2cpp_runtime_class_init_export);

        //New array of fixed size
        FindExport("il2cpp_array_new_specific", out il2cpp_array_new_specific);

        //Object IsInst
        il2cpp_vm_object_is_inst = GetObjectIsInstFromSystemType();

        //GC write barrier
        il2cpp_codegen_write_barrier = GetWriteBarrier();

        AttemptInstructionAnalysisToFillGaps();

        FindThunks();
        InitializeResolvedAddresses();
        FindIl2CppDefaults();
        BuildIl2CppDefaultsClassMap();
    }

    protected void TryGetInitMetadataFromException()
    {
        //Exception.get_Message() - first call is either to codegen_initialize_method (< v27) or codegen_initialize_runtime_metadata
        Logger.VerboseNewline("\tLooking for Type System.Exception, Method get_Message...");

        var type = ReflectionCache.GetType("Exception", "System")!;
        Logger.VerboseNewline("\t\tType Located. Ensuring method exists...");
        var targetMethod = type.Methods!.FirstOrDefault(m => m.Name == "get_Message");
        if (targetMethod != null) //Check struct contains valid data
        {
            Logger.VerboseNewline($"\t\tTarget Method Located at {targetMethod.MethodPointer}. Taking first CALL as the (version-specific) metadata initialization function...");

            var target = FindFirstCallTargetInMethod(targetMethod.MethodPointer);

            if (target == 0)
            {
                Logger.WarnNewline("Couldn't find any call instructions in the method body. This is not expected. Will not have metadata initialization function.");
                return;
            }

            if (_appContext.MetadataVersion < 27)
            {
                il2cpp_codegen_initialize_method = target;
                Logger.VerboseNewline($"\t\til2cpp_codegen_initialize_method => 0x{il2cpp_codegen_initialize_method:X}");
            }
            else
            {
                il2cpp_codegen_initialize_runtime_metadata = target;
                Logger.VerboseNewline($"\t\til2cpp_codegen_initialize_runtime_metadata => 0x{il2cpp_codegen_initialize_runtime_metadata:X}");
            }
        }
    }

    // the address the first call instruction in the method at methodVa targets, or 0 if there is none or this isn't supported
    protected virtual ulong FindFirstCallTargetInMethod(ulong methodVa) => 0;

    protected virtual void AttemptInstructionAnalysisToFillGaps()
    {
    }

    private void FindThunks()
    {
        if (il2cpp_object_new != 0)
        {
            Logger.Verbose("\tMapping il2cpp_object_new to vm::Object::New...");
            il2cpp_vm_object_new = FindFunctionThisIsAThunkOf(il2cpp_object_new, true);
            Logger.VerboseNewline($"Found at 0x{il2cpp_vm_object_new:X}");
        }

        if (il2cpp_vm_object_new != 0)
        {
            Logger.Verbose("\tLooking for il2cpp_codegen_object_new as a thunk of vm::Object::New...");

            var potentialThunks = FindAllThunkFunctions(il2cpp_vm_object_new, 16);

            //Sort by caller count in ascending order
            var list = potentialThunks.Select(ptr => (ptr, count: GetCallerCount(ptr))).ToList();
            list.SortByExtractedKey(pair => pair.count);

            //Sort in descending order - most called first
            list.Reverse();

            //Take first as the target
            il2cpp_codegen_object_new = list.FirstOrDefault().ptr;

            Logger.VerboseNewline($"Found at 0x{il2cpp_codegen_object_new:X}");
        }

        if (il2cpp_type_get_object != 0)
        {
            Logger.Verbose("\tMapping il2cpp_resolve_icall to Reflection::GetTypeObject...");
            il2cpp_vm_reflection_get_type_object = FindFunctionThisIsAThunkOf(il2cpp_type_get_object);
            Logger.VerboseNewline($"Found at 0x{il2cpp_vm_reflection_get_type_object:X}");
        }

        if (il2cpp_resolve_icall != 0)
        {
            Logger.Verbose("\tMapping il2cpp_resolve_icall to InternalCalls::Resolve...");
            InternalCalls_Resolve = FindFunctionThisIsAThunkOf(il2cpp_resolve_icall);
            Logger.VerboseNewline($"Found at 0x{InternalCalls_Resolve:X}");
        }

        if (il2cpp_string_new != 0)
        {
            Logger.Verbose("\tMapping il2cpp_string_new to String::New...");
            il2cpp_vm_string_new = FindFunctionThisIsAThunkOf(il2cpp_string_new);
            Logger.VerboseNewline($"Found at 0x{il2cpp_vm_string_new:X}");
        }

        if (il2cpp_string_new_wrapper != 0)
        {
            Logger.Verbose("\tMapping il2cpp_string_new_wrapper to String::NewWrapper...");
            il2cpp_vm_string_newWrapper = FindFunctionThisIsAThunkOf(il2cpp_string_new_wrapper);
            Logger.VerboseNewline($"Found at 0x{il2cpp_vm_string_newWrapper:X}");
        }

        if (il2cpp_vm_string_newWrapper != 0)
        {
            Logger.Verbose("\tMapping String::NewWrapper to il2cpp_codegen_string_new_wrapper...");
            il2cpp_codegen_string_new_wrapper = FindAllThunkFunctions(il2cpp_vm_string_newWrapper, 0, il2cpp_string_new_wrapper).FirstOrDefault();
            Logger.VerboseNewline($"Found at 0x{il2cpp_codegen_string_new_wrapper:X}");
        }

        if (il2cpp_value_box != 0)
        {
            Logger.Verbose("\tMapping il2cpp_value_box to Object::Box...");
            il2cpp_vm_object_box = FindFunctionThisIsAThunkOf(il2cpp_value_box);
            Logger.VerboseNewline($"Found at 0x{il2cpp_vm_object_box:X}");
        }

        if (il2cpp_object_unbox != 0)
        {
            Logger.Verbose("\tMapping il2cpp_object_unbox to Object::Unbox...");
            il2cpp_vm_object_unbox = FindFunctionThisIsAThunkOf(il2cpp_object_unbox);
            Logger.VerboseNewline($"Found at 0x{il2cpp_vm_object_unbox:X}");
        }

        if (il2cpp_raise_exception != 0)
        {
            Logger.Verbose("\tMapping il2cpp_raise_exception to il2cpp::vm::Exception::Raise...");
            il2cpp_vm_exception_raise = FindFunctionThisIsAThunkOf(il2cpp_raise_exception, true);
            Logger.VerboseNewline($"Found at 0x{il2cpp_vm_exception_raise:X}");
        }

        if (il2cpp_vm_exception_raise != 0)
        {
            Logger.Verbose("\tMapping il2cpp::vm::Exception::Raise to il2cpp_codegen_raise_exception...");
            il2cpp_codegen_raise_exception = FindAllThunkFunctions(il2cpp_vm_exception_raise, 4, il2cpp_raise_exception).FirstOrDefault();
            Logger.VerboseNewline($"Found at 0x{il2cpp_codegen_raise_exception:X}");
        }

        if (il2cpp_codegen_initialize_runtime_metadata != 0 && il2cpp_codegen_initialize_runtime_metadata_inline == 0)
        {
            Logger.Verbose("\tLooking for il2cpp_codegen_initialize_runtime_metadata_inline as a thunk of the metadata init...");
            var inlineThunk = FindAllThunkFunctions(il2cpp_codegen_initialize_runtime_metadata).FirstOrDefault();
            if (inlineThunk != 0)
                il2cpp_codegen_initialize_runtime_metadata_inline = inlineThunk;
            Logger.VerboseNewline($"Found at 0x{il2cpp_codegen_initialize_runtime_metadata_inline:X}");
        }

        if (il2cpp_runtime_class_init_export != 0)
        {
            Logger.Verbose("\tMapping il2cpp_runtime_class_init to il2cpp:vm::Runtime::ClassInit...");
            il2cpp_runtime_class_init_actual = FindFunctionThisIsAThunkOf(il2cpp_runtime_class_init_export);
            Logger.VerboseNewline($"Found at 0x{il2cpp_runtime_class_init_actual:X}");
        }

        if (il2cpp_runtime_class_init_actual != 0)
        {
            Logger.Verbose("\tLooking for il2cpp_codegen_runtime_class_init as a thunk of Runtime::ClassInit...");

            var potentialThunks = FindAllThunkFunctions(il2cpp_runtime_class_init_actual, 16, il2cpp_runtime_class_init_export)
                .Select(ptr => (ptr, count: GetCallerCount(ptr)))
                .ToList();
            potentialThunks.SortByExtractedKey(pair => pair.count);
            potentialThunks.Reverse();

            // don't clobber a value an instruction-set-specific pass already found (wasm finds no thunks here)
            if (potentialThunks.FirstOrDefault().ptr is var thunk && thunk != 0)
                il2cpp_codegen_runtime_class_init = thunk;

            Logger.VerboseNewline($"Found at 0x{il2cpp_codegen_runtime_class_init:X}");
        }

        if (il2cpp_array_new_specific != 0)
        {
            Logger.Verbose("\tMapping il2cpp_array_new_specific to vm::Array::NewSpecific...");
            il2cpp_vm_array_new_specific = FindFunctionThisIsAThunkOf(il2cpp_array_new_specific);
            Logger.VerboseNewline($"Found at 0x{il2cpp_vm_array_new_specific:X}");
        }

        if (il2cpp_vm_array_new_specific != 0)
        {
            Logger.Verbose("\tLooking for SzArrayNew as a thunk function proxying Array::NewSpecific...");
            SzArrayNew = FindAllThunkFunctions(il2cpp_vm_array_new_specific, 4, il2cpp_array_new_specific).FirstOrDefault();
            Logger.VerboseNewline($"Found at 0x{SzArrayNew:X}");
        }
    }

    protected abstract ulong GetObjectIsInstFromSystemType();

    /// <summary>
    /// Locates Il2CppCodeGenWriteBarrier, the GC write barrier emitted after every reference store into a
    /// heap object. Returns 0 where it can't be found, including builds which have write barriers disabled.
    /// </summary>
    protected virtual ulong GetWriteBarrier() => 0;

    /// <summary>
    /// Given a function at addr, find a function which serves no purpose other than to call addr.
    /// </summary>
    /// <param name="addr">The address of the function to call.</param>
    /// <param name="maxBytesBack">The maximum number of bytes to go back from any branching instructions to find the actual start of the thunk function.</param>
    /// <param name="addressesToIgnore">A list of function addresses which this function must not return</param>
    /// <returns>The address of the first function in the file which thunks addr, starts within maxBytesBack bytes of the branch, and is not contained within addressesToIgnore, else 0 if none can be found.</returns>
    protected abstract IEnumerable<ulong> FindAllThunkFunctions(ulong addr, uint maxBytesBack = 0, params ulong[] addressesToIgnore);

    /// <summary>
    /// Given a function at thunkPtr, return the address of the function that said function exists only to call.
    /// That is, given a function which performs no meaningful operations other than to call x, return the address of x.
    /// </summary>
    /// <param name="thunkPtr">The address of the thunk function</param>
    /// <param name="prioritiseCall">True to prioritise "call" statements - conditional flow transfer - over "jump" statements - unconditional flow transfer. False for the inverse.</param>
    /// <returns>The address of the thunked function, if it can be found, else 0</returns>
    protected abstract ulong FindFunctionThisIsAThunkOf(ulong thunkPtr, bool prioritiseCall = false);

    protected abstract int GetCallerCount(ulong toWhere);

    protected virtual void Init(ApplicationAnalysisContext context)
    {
        _appContext = context;
    }

    protected virtual void FindIl2CppDefaults()
    {
    }

    public TypeAnalysisContext? TryResolveIl2CppDefaultsClass(ulong address)
        => _il2CppDefaultsClassMap != null && _il2CppDefaultsClassMap.TryGetValue(address, out var type) ? type : null;

    private void BuildIl2CppDefaultsClassMap()
    {
        _il2CppDefaultsClassMap = null;
        if (Il2CppDefaultsAddress == 0)
            return;

        var ptrSize = (ulong)_appContext.Binary.PointerSizeBytes;
        if (ptrSize == 0)
            return;

        // Unity 2021.2+ (metadata v29+) inserted `corlib_gen` at index 1 right after `corlib`,
        // placing `object_class` at index 2 and `string_class` at index 18 (0x90 on 64-bit).
        // Earlier Unity builds have `object_class` at index 1 and `string_class` at index 17 (0x88).
        bool hasCorlibGen;
        if (Il2CppDefaultsStringClassOffset == (int)(18 * ptrSize))
            hasCorlibGen = true;
        else if (Il2CppDefaultsStringClassOffset == (int)(17 * ptrSize))
            hasCorlibGen = false;
        else
            hasCorlibGen = _appContext.MetadataVersion >= 29;

        var objectClassSlot = hasCorlibGen ? 2UL : 1UL;
        var st = _appContext.SystemTypes;
        var corlib = st.SystemObjectType.DeclaringAssembly;

        TypeAnalysisContext? LookupCorlib(string fullName) => corlib.GetTypeByFullName(fullName);

        var map = new Dictionary<ulong, TypeAnalysisContext>();
        void AddSlot(ulong relSlot, TypeAnalysisContext? type)
        {
            if (type != null)
                map[Il2CppDefaultsAddress + (objectClassSlot + relSlot) * ptrSize] = type;
        }

        // Exact invariant prefix of struct Il2CppDefaults starting from object_class (Unity 2019..6000)
        AddSlot(0, st.SystemObjectType);                                    // object_class
        AddSlot(1, st.SystemByteType);                                      // byte_class
        AddSlot(2, st.SystemVoidType);                                      // void_class
        AddSlot(3, st.SystemBooleanType);                                   // boolean_class
        AddSlot(4, st.SystemSByteType);                                     // sbyte_class
        AddSlot(5, st.SystemInt16Type);                                     // int16_class
        AddSlot(6, st.SystemUInt16Type);                                    // uint16_class
        AddSlot(7, st.SystemInt32Type);                                     // int32_class
        AddSlot(8, st.SystemUInt32Type);                                    // uint32_class
        AddSlot(9, st.SystemIntPtrType);                                    // int_class
        AddSlot(10, st.SystemUIntPtrType);                                  // uint_class
        AddSlot(11, st.SystemInt64Type);                                    // int64_class
        AddSlot(12, st.SystemUInt64Type);                                   // uint64_class
        AddSlot(13, st.SystemSingleType);                                   // single_class
        AddSlot(14, st.SystemDoubleType);                                   // double_class
        AddSlot(15, st.SystemCharType);                                     // char_class
        AddSlot(16, st.SystemStringType);                                   // string_class
        AddSlot(17, st.EnumType);                                           // enum_class
        AddSlot(18, LookupCorlib("System.Array"));                          // array_class
        AddSlot(19, LookupCorlib("System.Delegate"));                       // delegate_class
        AddSlot(20, LookupCorlib("System.MulticastDelegate"));              // multicastdelegate_class
        AddSlot(21, LookupCorlib("System.Runtime.Remoting.Messaging.AsyncResult")); // asyncresult_class
        AddSlot(22, LookupCorlib("System.Threading.ManualResetEvent"));     // manualresetevent_class
        AddSlot(23, LookupCorlib("System.RuntimeTypeHandle"));              // typehandle_class
        AddSlot(24, LookupCorlib("System.RuntimeFieldHandle"));             // fieldhandle_class
        AddSlot(25, LookupCorlib("System.RuntimeMethodHandle"));            // methodhandle_class
        AddSlot(26, st.SystemTypeType);                                     // systemtype_class

        _il2CppDefaultsClassMap = map;
        Logger.VerboseNewline($"\tMapped {map.Count} il2cpp_defaults classes starting at 0x{Il2CppDefaultsAddress:X} (corlib_gen={hasCorlibGen}, stringOff=0x{Il2CppDefaultsStringClassOffset:X})");
    }

    private void InitializeResolvedAddresses()
    {
        resolvedAddressMap.Clear();
        resolvedAddressSet.Clear();

        AddResolved(il2cpp_codegen_initialize_method);
        AddResolved(il2cpp_codegen_initialize_runtime_metadata);
        AddResolved(il2cpp_codegen_initialize_runtime_metadata_inline);
        AddResolved(il2cpp_vm_metadatacache_initializemethodmetadata);
        AddResolved(il2cpp_runtime_class_init_export);
        AddResolved(il2cpp_runtime_class_init_actual);
        AddResolved(il2cpp_codegen_runtime_class_init);
        AddResolved(il2cpp_object_new);
        AddResolved(il2cpp_vm_object_new);
        AddResolved(il2cpp_codegen_object_new);
        AddResolved(il2cpp_array_new_specific);
        AddResolved(il2cpp_vm_array_new_specific);
        AddResolved(SzArrayNew);
        AddResolved(il2cpp_type_get_object);
        AddResolved(il2cpp_vm_reflection_get_type_object);
        AddResolved(il2cpp_resolve_icall);
        AddResolved(InternalCalls_Resolve);

        AddResolved(il2cpp_string_new);
        AddResolved(il2cpp_vm_string_new);
        AddResolved(il2cpp_string_new_wrapper);
        AddResolved(il2cpp_vm_string_newWrapper);
        AddResolved(il2cpp_codegen_string_new_wrapper);

        AddResolved(il2cpp_value_box);
        AddResolved(il2cpp_vm_object_box);

        AddResolved(il2cpp_object_unbox);
        AddResolved(il2cpp_vm_object_unbox);

        AddResolved(il2cpp_raise_exception);
        AddResolved(il2cpp_vm_exception_raise);
        AddResolved(il2cpp_codegen_raise_exception);

        AddResolved(il2cpp_vm_object_is_inst);

        AddResolved(il2cpp_codegen_write_barrier);

        AddResolved(AddrPInvokeLookup);

        void AddResolved(ulong address, [CallerArgumentExpression(nameof(address))] string name = "")
        {
            resolvedAddressSet.Add(address);
            resolvedAddressMap[name] = address;
        }
    }
}
