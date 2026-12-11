# Ashura Unity Recovery · 深度技术架构与演进路线白皮书

本文档面向 **编译原理、二进制逆向、ARM64 ABI 与 Unity 引擎工程开发者**，系统拆解 **Ashura Unity Recovery** 从二进制安装包（`.apk` / `.apks` / `.xapk`）到离线可编辑 Unity 工程的端到端技术管线、关键反编译难题的底层解法、安全防护设计以及渐进式全自研技术路线。

---

## 1. 架构设计哲学：为何拒绝“空壳填充”与“静默语义漂移”？

在 Unity IL2CPP 逆向与工程恢复实践中，单纯追求表面编译通过率往往会落入两类陷阱：

1. **空壳 / 降级填充（Stub Padding）**：遇到难解基本块或类型冲突时，强行生成 `return default;`、`throw null;` 或裁剪报错分支。项目表面能编译，但底层状态机与业务逻辑已彻底失真。
2. **静默语义漂移（Silent Semantic Drift）**：生成的代码语法完全合法、无编译错误，但底层指令语义已悄悄出错。典型代表包括：
   - ARM64 标量 `FSQRT` 指令未被提升，导致数学缓动或几何函数表面可编译，实际丢失开方步骤；
   - 接口调用返回 `Vector2`/`Vector3`（AAPCS64 HFA 浮点结构体）时，返回值通道寄存器 `V0`/`V1` 被前序浮点参数污染；
   - `Matrix4x4` 等 >16B 值类型通过 `X8` 隐式返回缓冲区经成对 128-bit NEON 传输复制，若未完整折叠则退化为 `default(Matrix4x4)`；
   - 剥离程序集反编译丢弃 `[StructLayout(LayoutKind.Explicit)]` / `[FieldOffset]`，导致重叠字段按顺序错位；
   - 序列化 Shader 丢失 Forward/Shadow 独立 `Cull` 状态与 `Queue` 偏移，导致透明绘制错序与背面穿帮。

因此，Ashura 坚持 **通用底层语义还原优先**：遇到每一类 ABI、IR、AST 或资产序列化失真，均下沉至通用解析器、SSA Pass 或导出器层修复，绝不针对特定样本编写硬编码分支，并通过 `ScriptAudit`（`--audit-code`）将所有残留诊断透明暴露。

---

## 2. 六层端到端处理管线详解

### Stage 01 · 安全容器解包与 Split-APK 身份校验配对

对应源码：`AshuraStudio/Ashura.LocalV9/Program.cs`、`AshuraStudio/Ashura.ConverterWorker/AndroidPlayerSettings.cs`、`NativeScriptRecovery.cs`

1. **防 Zip-Slip 安全解包**：支持 `.apk` 流式直读，以及 `.apks` / `.xapk` / `.zip` 规范路径边界校验解包（拦截任何 `../` 目录穿越条目），自动发现分包 `.apk` 与 `.obb` 资源。
2. **零依赖二进制 `AndroidManifest.xml` 解析器**：
   - 直接解析 Android 二进制 XML 块结构（UTF-8/UTF-16 StringPool、`0x102` StartElement、`0x103` EndElement），提取 `package`、`android:versionCode`、`android:versionCodeMajor`、`minSdkVersion`、`targetSdkVersion` 与 `split` 标记。
   - **Split-APK 安全配对（`NativeScriptRecovery.FindCodePackages`）**：Google Play AAB/XAPK 常将 `global-metadata.dat` 放在 `base.apk` 而将 `lib/arm64-v8a/libil2cpp.so` 放在 `config.arm64_v8a.apk`。配对器严格核对两者 `Package`、`Version`、`VersionMajor` 与分包标志；出现跨应用混包或多候选歧义时主动拒绝恢复，防止错配偏移。
3. **Android 平台工程配置还原**：将解析得到的 `applicationIdentifier`、`AndroidBundleVersionCode`、`MinSdk`、`TargetSdk`、`AndroidTargetArchitectures`（检测 `armeabi-v7a`/`arm64-v8a`/`x86`/`x86_64`）与 `scriptingBackend = 1 (IL2CPP)` 回写至 `ProjectSettings/ProjectSettings.asset`。

---

### Stage 02 · 双轨混合二进制恢复（自研洁净模块 + 深度魔改 SSA 中端）

#### 轨道 A：自研零依赖原生恢复引擎（`AshuraStudio/Ashura.NativeRecovery`）

该模块不依赖任何第三方反汇编、元数据或 ELF 库，采用纯 .NET 10 洁净实现，既参与生产转换流水线，也可作为独立 CLI 运行：

| 核心文件 | 技术机制 |
| :--- | :--- |
| `Metadata31.cs` | 校验 `0xfab11baf` 魔数与 v31 表头，索引 `Images` / `TypeDefinitions` / `Methods` / `Parameters` / `Fields` / `Strings` 表，过滤重载与泛型歧义，建立签名级方法与实例布局索引 |
| `Arm64Image.cs` | 解析小端 ARM64 ELF64 `PT_LOAD` 段与 `SHT_RELA` (`R_AARCH64_RELATIVE = 1027`) 重定位表，定位各模块方法指针表；读取方法字节前强制查询 `.eh_frame` 确认无异常着陆垫，并沿所有前向分支构建有界方法体，绝不越界读入相邻函数入口 |
| `Arm64Fields.cs` | 在重定位指针表中定位 `Il2CppMetadataRegistration` 邻接的字段偏移表与 `Il2CppType` 描述符表，过滤静态/常量/只读/ByRef/Pinned 标志，解析实例字段与 `<Prop>k__BackingField` 自动属性映射 |
| `Arm64ExceptionMap.cs` | 直读 `PT_GNU_EH_FRAME` 段的 `.eh_frame_hdr` 二分索引表，按需解码 CIE 增强字符串 (`zPLR`)、ULEB128/SLEB128、FDE 范围与 LSDA Call-Site 表，输出所有受保护区间 `[Start, End) → LandingPad` |
| `Arm64Leaf.cs` / `Arm64Branch.cs` | 将 ARM64 标量算术、位运算、条件分支、实例整数字段单次读写与直接调用提升为可读 C# 方法体；对错误偏移、过宽读取、只读字段写回与非对象参数执行严格反例拒绝 |
| `Arm64BooleanField.cs` | 识别典型布尔状态守卫模式（`LDRB` → `CBZ/CBNZ` → `MOVZ` → `STRB` → `CMP` → `CSET` → `RET`），完整保留原字节判断与状态切换语义 |
| `Arm64FloatingPoint.cs` | 按 AAPCS64 `S0–S7`/`D0–D7` 约定解析 `FMOV`（立即数 8-bit 编码与寄存器）、`FABS`、`FNEG`、四则运算、`FCMP` 与 `FCSEL`，严格按 ARM64 无序 `NZCV = 0011` 映射 IEEE-754 `NaN` 比较表达式 |

#### 轨道 B：深度定制编译中端（`Cpp2IL-Fork/Cpp2IL.Core`）

针对全量复杂方法（含虚调用、泛型、循环、结构体、闭包、异常处理与协程），执行完整编译器中端流水线（入口见 `MethodAnalysisContext.cs`）：

1. **原生指令提升（Lifter）**：
   - ARM64 (`NewArmV8InstructionSet.cs`) 与 x64 (`X86InstructionSet.cs`) 提升至统一 ISIL 中间表示。
   - 支持标量 `FSQRT`（单/双精度映射至 `Math.Sqrt`）、全宽度 64 位只读常量池加载 (`ConstantDataRecovery.cs`)、NEON 2S/4S 向量展开与全操作数移位逻辑运算。
2. **栈帧分析与剪枝最小 SSA**：
   - `StackAnalyzer.cs` 追踪物理栈槽别名与逃逸地址；`SsaForm.cs` 构建剪枝 SSA；`DeadCodeEliminator.cs`、`SsaSimplifier.cs` 与 `CopyCoalescer.cs` 协同保护逃逸栈槽与值类型链式调用前序写入。
3. **AAPCS64 ABI 深度恢复**：
   - **`X8` 隐式结构体返回折叠**（`MetadataResolver.RecoverCopiedArm64Returns`）：保留寄存器对传输宽度，仅在源、目标偏移与传输宽度逐一严格相等且完整覆盖返回缓冲区时折叠，避免部分复制误折叠。
   - **接口与虚调用浮点返回通道**（`Arm64CallingConventionResolver.cs` / `InterfaceDispatchRecovery.cs`）：区分输入参数寄存器与返回值 `V0–V3` 通道，修复接口返回 `Vector2`/`Vector3`/`Vector4` 时被调用前参覆盖的问题。
   - **HFA 与打包结构体恢复**（`HfaAndPackedStructRecovery.cs`）：支持单字段包装结构体双向解/回包、相邻 4 字节字段复制、`Nullable<T>` 位掩码与双 64 位标量结构体算术解包。
4. **ELF `.eh_frame` 托管异常区域恢复**：
   - `Arm64ManagedCatch.cs` + `ManagedCatchRegions.cs` 解析 ARM64 异常着陆垫中的托管异常分派与类型筛选，识别同一 `catch` 被 Clang 拆分为多调用区间与多跳转入口的情形，恢复受保护边界、异常边与 `try/catch` 控制流，并识别栈恢复后的尾调用间接跳转以避免误判。
5. **双向类型不动点与高级控制流恢复**：
   - `LocalVariables.cs`：常量基址偏移折叠、单赋值字段加载恢复局部声明子类类型（防止基类参数倒推擦除子类）、`Phi` 类层次 LCA 拓宽、`OpCode.Throw` 异常槽类型播种。
   - `PointerPhiRecovery.cs`（多轮不动点与菱形 `CSEL` 链）、`ArrayRecovery.cs`（仿射循环归纳、高达 32x Clang 展开循环、1 字节布尔数组读写与负步长处理）、`DelegateInvokeRecovery.cs`（拆分尾合并 `switch` 委托构造）。
6. **标准 CIL 发射与友元程序集重建**：
   - `IlGenerator.cs` 与 `AsmResolverDllOutputFormatIlRecovery.cs` 发射标准 ECMA-335 CIL DLL，并自动扫描跨程序集 `internal` 访问以重建 `[assembly: InternalsVisibleTo]`。

---

### Stage 03 · C# AST 反编译与语义重写层（`NetSpy` + `NetSpyAdapter`）

将恢复后的 CIL DLL 通过定制 ILSpy / NRefactory 转换为高可读、可编译的现代 C# 源码，执行多轮严格保语义 AST 变换：

- **`UnityAndBclInternalsTransform`**：将 `Quaternion.Internal_*`、`Matrix4x4.Internal_*`、`GeometryUtility.Internal_*`、`RaycastHit`、`Touch`、`ExecuteEvents`、`TimeSpan`、`ArraySegment` 等引擎/BCL 私有布局字段还原为公开标准 API。
- **`BackingFieldToPropertyTransform` & 嵌套状态机保护**：基于元数据扫描将 `<Prop>k__BackingField` 还原为属性，剥离构造外被写入字段及 `readonly struct` 的非法 `readonly` 修饰（消除 `CS0191`/`CS1648`）；并在 `NetSpyDecompiler.UsesEnclosingBackingField` 检测到嵌套状态机直接读写外层后备字段时保留原字段与访问器，防止破坏协程/闭包引用。
- **`CollectionAndFrameworkInliningTransform`**：将 Clang/IL2CPP 深度内联的 `List<T>.Add`（含扩容分支与结构体 `ref` 写入）、`List<T>.Clear`、索引器与 `Array.Empty<T>()` 还原为标准集合调用。
- **内存布局、泛型约束、固定缓冲区与引用返回保真**：
  - 保留 `[StructLayout(LayoutKind.Explicit)]` 与 `[FieldOffset(...)]` 特性（`CompilabilityAndAttributeCleanupTransform`）。
  - 在 `AstBuilder` 与 `RoslynSafeCompileFixer` 中识别 `IsUnmanagedAttribute` / `modreq(UnmanagedType)`，输出 `where T : unmanaged` 并自动修正 `CS8377`；将 `[FixedBuffer(typeof(T), N)]` 存储结构还原为标准 C# `unsafe fixed T field[N];`（消除 `CS1716`）。
  - 完整保留 `ref` 与 `ref readonly` 返回签名与 `return ref ...` 转发语义。
- **迭代器/协程与接口兼容**：优先保留编译器生成的 `IEnumerator.Reset`/`Dispose`/双 `Current` 与清理辅助方法；将 C# 8 默认接口实现（DIM）无损下沉以兼容 Unity mscorlib；通过 `GotoAndControlFlowCleanupTransform` 清理跨作用域悬空 `goto`。

---

### Stage 04 · Unity 工程装配、双管线 Shader 重构与引擎兼容性

对应源码：`AssetRipper/Source/`、`PlayableShaderReconstructor.cs`

1. **全资产导出与 GUID 对齐**：导出 Scene、Prefab、ScriptableObject、Material、AnimatorController、AudioClip、Texture2D、Mesh 与 `.meta` GUID；自动导出重建的 `Properties/AssemblyInfo.cs`。
2. **URP + Built-in 双管线 HLSL Shader 重构**：
   - `DummyShaderTextExporter.cs` 直接读取资产序列化的 `ParsedForm` / SubShader Tags 与 Pass 渲染状态，精确保留原始 `Queue` 偏移（如 `Transparent+10`）、`RenderType` 标签，以及 **Forward Pass 与 ShadowCaster Pass 各自独立的 `Cull` 状态**（`Off` / `Front` / `Back` 或材质属性 `[_Cull]` 绑定）。
   - 同时生成兼容 URP (`UniversalForward`) 与 Built-in RP 的纯 HLSL 双 SubShader，支持实时投影 `ShadowCaster`、切线空间法线贴图（含零切线安全回退）、Blinn-Phong 高光/金属度近似、Unity UI `Stencil` / `ColorMask` 遮罩及 TextMeshPro SDF `fwidth` 抗锯齿描边。
   - `PlayableShaderReconstructor.cs` 仅精确匹配导出器的整行标记（避免误伤名称含 `DummyShader` 的正常着色器），兜底升级残留占位并执行全量 ShaderLab 大括号与 Pass 结构校验。
3. **引擎内部类型可见性与 Android 画质恢复**：
   - `SafeAssemblyPublicizingProcessor.cs` 先索引 Unity 引擎内部类型（如 `UnityEngine.UIElements.BaseRuntimePanel`），对其出现在签名中的字段/方法保留原访问级别，消除 `UnityEngine.UI` 的 `CS0051`/`CS0052` 编译阻断。
   - `QualitySettingsExtensions.cs` 从玩家包激活画质索引恢复 Android 平台默认画质档。

---

### Stage 05 · 官方运行库还原、离线纯净清洗与静态诊断

对应源码：`EditorLibraryPackages.cs`、`BurstUnsafeLibrary.cs`、`ReferenceContainerSources.cs`、`OfflineUnityProjectSanitizer.cs`、`ScriptAudit.cs`

1. **官方 SDK 与标准库高保真还原（保留原 GUID）**：
   - 内嵌开源许可兼容的官方 C# 运行时归档（`Adjust SDK 5.0.5` MIT、`Google.Play.Common 1.9.2` Apache 2.0、`Google.Play.Core 1.8.6` Apache 2.0），按类型清单严格校验后原地替换，完整保留脚本路径与 Unity `.meta` GUID。
   - 对 Unity 2022.3 工程检查无 YAML/GUID 外部引用的纯代码标准库（`Unity.Mathematics`、`Unity.Timeline`、`Newtonsoft.Json`），自动映射至 `Packages/manifest.json` 标准 UPM 包依赖。
   - 支持基于 SHA-256 严格核验，从本机 Unity 包缓存或 Unity Hub 内置包还原 `Unity.Burst.Unsafe.dll`（`com.unity.burst@1.8.24`）及 `com.unity.render-pipelines.core@14.0.12`（`DynamicArray`、`ListBuffer`、`RenderGraph.CompilePassImmediatly` / `CompiledPassInfo.Reset`）；本机无匹配缓存时安全保留导出源码。
2. **Roslyn AST 级无权柄清洗**：使用 Roslyn 语法树精确移除 `Cpp2ILInjected` 引用与特性，将 `NoteDecompilerIssue` 转为标准化块注释 `/* [DecompilerNote] ... */`（位于单语句分支时自动补全 `{ ... }` 代码块），并清空 `cloudProjectId`、`organizationId` 与崩溃上报开关。
3. **Roslyn 静态审计（`--audit-code`）**：遍历目标程序集所有 `.cs` 文件，输出 JSON 诊断报告，覆盖 `FilesWithSyntaxErrors`、`Marked`（含逐条文件/行号/标记类型/诊断原文）、`WithoutBody`、`Empty`、`ThrowOnly`、`LiteralOrDefaultReturn`、`Other` 以及 `ByValueReturnInRefMembers`（定位潜在 `CS8150`）。

---

### Stage 06 · 独立工程级单元测试集（`tests/`）

本仓库随附三组完全自包含的底层编译器/ABI 单元测试工程（无需任何外部安装包）：

- [`tests/FloatRecovery`](../tests/FloatRecovery/)：验证 `Ashura.NativeRecovery` 对 ARM64 标量浮点立即数、寄存器传输、绝对值与 NaN 比较条件的直接提升。
- [`tests/IndirectVector`](../tests/IndirectVector/)：验证经由接口分发返回 `Vector2` 等 HFA 结构体时浮点返回寄存器通道的保持能力。
- [`tests/ScalarRoots`](../tests/ScalarRoots/)：验证 ARM64 单/双精度标量平方根指令与 64 位只读常量池加载的还原正确性。

---

## 3. 渐进式自研演进路线（从混合管线到全栈洁净引擎）

我们的长期目标清晰且务实：**除 .NET 运行时与目标 Unity Editor 外，逐步将元数据解析、二进制反汇编、IR/SSA 优化、异常处理与 Unity 资产序列化全部演进为独立自研实现，按模块扎实地完成底层替换。**

| 阶段 | 目标范围 | 当前状态 |
| :--- | :--- | :---: |
| **Phase 1** | 本地离线端到端管线 + 双管线 Shader + Split-APK + 单文件 EXE | ✅ 已完成（v9.0.0） |
| **Phase 2** | 底层语义精度攻坚（`X8` 结构体、`.eh_frame` 异常、协程、浮点/向量/`FSQRT`、Shader 队列/剔除、`StructLayout`/`fixed`/`unmanaged`/`ref`、UI 可见性）+ 官方 SDK/UPM/Burst/CoreRP 还原 + 暗黑桌面工作台 | ✅ 已完成（v9.2.0） |
| **Phase 3** | 扩展 `Ashura.NativeRecovery` 覆盖范围：嵌套 `finally`、异常对象属性、多 `catch` 分支、Metadata v27–v39、开放泛型布局、多基本块 CFG/SSA，按模块逐步替换上游反编译依赖 | 🔄 持续推进中 |
| **Phase 4** | 自研 Unity `SerializedFile` / TypeTree / YAML 资产导出器、ARM64/ARMv7/x64 统一反汇编中端、复杂 URP/HDRP Shader 语义还原、Win/Linux/macOS 全平台 | 📋 架构规划中 |
