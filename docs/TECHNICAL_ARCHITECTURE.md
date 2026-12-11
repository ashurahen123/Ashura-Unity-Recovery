# Ashura Unity Recovery · 深度技术架构与演进路线白皮书

本文档面向 **编译原理、二进制逆向、ARM64 ABI 与 Unity 引擎工程开发者**，系统拆解 **Ashura Unity Recovery** 从二进制安装包（`.apk` / `.apks` / `.xapk`）到离线可编辑 Unity 工程的六层技术管线、关键反编译难题的底层解法、闭环行为验证方法论以及渐进式全自研技术路线。

---

## 1. 架构设计哲学：为何拒绝“伪编译率”？

在 Unity IL2CPP 逆向工程实践中，许多工具追求单一的“静态编译通过率”，但在实际工程恢复中存在两类致命陷阱：

1. **空壳 / 降级填充（Stub Padding）**：遇到难解基本块或类型冲突时，强行生成 `return default;`、`throw null;` 或裁剪报错分支。项目表面能编译，但运行后玩法、状态机与数值逻辑彻底失真。
2. **静默语义漂移（Silent Semantic Drift）**：生成的代码语法完全合法、零编译错误，但底层指令语义已悄悄出错。典型真实例子（均在实机或商业包体中捕获并修复）：
   - ARM64 标量 `FSQRT` 指令未被提升，导致 `Easing.EaseInCirc(x)` 表面可编译，实际退化为 `1f - (1f - x * x)`（即 `x * x`）；
   - 接口调用返回 `Vector2`（AAPCS64 HFA 浮点结构体）时，返回值通道寄存器 `V0`/`V1` 被前序参数覆盖，导致触控输入坐标恒错；
   - `Matrix4x4` 通过 `X8` 隐式返回缓冲区经成对 128-bit NEON 传输复制，旧版仅复制前 4 个 `float` 并返回 `default(Matrix4x4)`，导致整个游戏 UI 矩阵非法、点击失效；
   - 剥离程序集反编译丢弃 `[StructLayout(LayoutKind.Explicit)]` / `[FieldOffset]`，导致重叠字段按顺序偏移排列并读出错误数值；
   - 序列化 Shader 丢失 Forward/Shadow 独立 `Cull` 状态与 `Queue` 偏移，导致透明绘制错序与双面模型消失。

因此，Ashura 确立了 **行为等价优先（Behavioral Equivalence First）** 的工程准绳：
> **给定有源码的 Unity 工程 → 编译为 ARM64 IL2CPP APK → 仅将 APK 交给转换器黑盒还原 → 用 Unity 重新编译出重建 APK → 在同一 Android 设备或确定性运行时上执行完全一致的输入流与随机种子，逐状态、逐事件、逐画面比对，发现首个差异即下沉至通用 IR/ABI/资产层修复，禁止编写任何游戏专用分支。**

---

## 2. 六层端到端处理管线详解

### Stage 01 · 容器解包与 Split-APK 身份校验配对

对应源码：`AshuraStudio/Ashura.LocalV9/Program.cs`、`AshuraStudio/Ashura.ConverterWorker/AndroidPlayerSettings.cs`、`NativeScriptRecovery.cs`

1. **安全容器解包**：支持 `.apk` 流式直读，以及 `.apks` / `.xapk` / `.zip` 的严格 Zip-Slip 规范路径校验解包，自动识别所有分包 `.apk` 与 `.obb` 资源。
2. **二进制 `AndroidManifest.xml` 独立解析器（零外部依赖）**：
   - 直接解析 Android 二进制 XML 块结构（UTF-8/UTF-16 StringPool、`0x102` StartElement、`0x103` EndElement），提取 `package`、`android:versionCode`、`android:versionCodeMajor`、`minSdkVersion`、`targetSdkVersion` 与 `split` 标记。
   - **Split-APK 安全配对（`NativeScriptRecovery.FindCodePackages`）**：商业 Google Play AAB/XAPK 常将 `global-metadata.dat` 放在 `base.apk` 而将 `lib/arm64-v8a/libil2cpp.so` 放在 `config.arm64_v8a.apk`。配对器严格核对两者 `Package`、`Version`、`VersionMajor` 与分包标志；出现跨应用混包或多候选歧义时主动拒绝恢复，防止错配偏移导致内存错乱。
3. **Android 平台工程配置还原**：将解析得到的 `applicationIdentifier`、`AndroidBundleVersionCode`、`MinSdk`、`TargetSdk`、`AndroidTargetArchitectures`（检测 `armeabi-v7a`/`arm64-v8a`/`x86`/`x86_64`）与 `scriptingBackend = 1 (IL2CPP)` 精准回写至 `ProjectSettings/ProjectSettings.asset`。

---

### Stage 02 · 双轨混合二进制恢复（自研洁净模块 + 深度魔改 SSA 中端）

#### 轨道 A：自研零依赖原生恢复引擎（`AshuraStudio/Ashura.NativeRecovery`）

该模块不依赖任何第三方反汇编、元数据或 ELF 库，采用纯 .NET 10 洁净实现，既可直接参与生产转换，也作为独立 CLI 进行单方法位级验证：

| 核心文件 | 技术机制 |
| :--- | :--- |
| `Metadata31.cs` | 校验 `0xfab11baf` 魔数与 v31 表头，索引 `Images` / `TypeDefinitions` / `Methods` / `Parameters` / `Fields` / `Strings` 表，过滤重载与泛型歧义，建立签名级方法与实例布局索引 |
| `Arm64Image.cs` | 解析小端 ARM64 ELF64 `PT_LOAD` 段与 `SHT_RELA` (`R_AARCH64_RELATIVE = 1027`) 重定位表，定位各模块方法指针表；在读取方法字节前强制查询 `.eh_frame` 确认无异常着陆垫，并沿所有前向分支构建有界方法体，绝不越界读入相邻函数入口 |
| `Arm64Fields.cs` | 在重定位指针表中定位 `Il2CppMetadataRegistration` 邻接的字段偏移表与 `Il2CppType` 描述符表，过滤静态/常量/只读/ByRef/Pinned 标志，解析实例字段与 `<Prop>k__BackingField` 自动属性映射 |
| `Arm64ExceptionMap.cs` | 直读 `PT_GNU_EH_FRAME` 段的 `.eh_frame_hdr` 二分索引表，按需解码 CIE 增强字符串 (`zPLR`)、ULEB128/SLEB128、FDE 范围与 LSDA Call-Site 表，输出所有受保护区间 `[Start, End) → LandingPad` |
| `Arm64Leaf.cs` / `Arm64Branch.cs` | 将 ARM64 标量算术、位运算、条件分支、实例整数字段单次读写与直接调用提升为可读 C# 方法体；对错误偏移、过宽读取、只读字段写回与非对象参数均执行严格反例拒绝 |
| `Arm64BooleanField.cs` | 识别典型游戏状态守卫模式（`LDRB` → `CBZ/CBNZ` → `MOVZ` → `STRB` → `CMP` → `CSET` → `RET`），保留原字节判断与状态切换语义 |
| `Arm64FloatingPoint.cs` | 按 AAPCS64 `S0–S7`/`D0–D7` 约定解析 `FMOV`（立即数 8-bit 编码与寄存器）、`FABS`、`FNEG`、四则运算、`FCMP` 与 `FCSEL`，严格按 ARM64 无序 `NZCV = 0011` 映射 IEEE-754 `NaN` 比较表达式 |

#### 轨道 B：深度定制编译中端（`Cpp2IL-Fork/Cpp2IL.Core`）

针对全量复杂方法（含虚调用、泛型、循环、结构体、闭包、异常处理与协程），执行完整编译器中端流水线（入口见 `MethodAnalysisContext.cs`）：

1. **原生指令提升（Lifter）**：
   - ARM64 (`NewArmV8InstructionSet.cs`) 与 x64 (`X86InstructionSet.cs`) 提升至统一 ISIL 中间表示。
   - 新增与加固指令语义：标量 `FSQRT`（单/双精度映射至 `Math.Sqrt`）、全宽度 64 位只读常量池加载 (`ConstantDataRecovery.cs`)、NEON 2S/4S 向量展开与全操作数移位逻辑运算。
2. **栈帧分析与剪枝最小 SSA**：
   - `StackAnalyzer.cs` 追踪物理栈槽别名与逃逸地址；`SsaForm.cs` 构建剪枝 SSA；`DeadCodeEliminator.cs`、`SsaSimplifier.cs` 与 `CopyCoalescer.cs` 协同保护逃逸栈槽与值类型链式调用前序写入。
3. **AAPCS64 ABI 深度恢复**：
   - **`X8` 隐式结构体返回折叠**（`MetadataResolver.RecoverCopiedArm64Returns`）：保留寄存器对传输宽度，仅在源、目标偏移与传输宽度逐一严格相等且完整覆盖返回缓冲区时折叠，避免部分复制误折叠。
   - **接口与虚调用浮点返回通道**（`Arm64CallingConventionResolver.cs` / `InterfaceDispatchRecovery.cs`）：区分输入参数寄存器与返回值 `V0–V3` 通道，修复接口返回 `Vector2`/`Vector3`/`Vector4` 时被调用前参覆盖的缺陷。
   - **HFA 与打包结构体恢复**（`HfaAndPackedStructRecovery.cs`）：支持单字段包装结构体双向解/回包、相邻 4 字节字段复制、`Nullable<T>` 位掩码与双 64 位标量结构体算术解包。
4. **ELF `.eh_frame` 托管异常区域恢复**：
   - `Arm64ManagedCatch.cs` + `ManagedCatchRegions.cs` 解析 ARM64 异常着陆垫中的托管异常分派与类型筛选，识别同一 `catch` 被 Clang 拆分为多调用区间与多跳转入口的情形，恢复受保护边界、异常边与 `try/catch` 控制流，同时识别栈恢复后的尾调用间接跳转以避免误判为跳入 `try` 的第二入口。
5. **双向类型不动点与高级控制流恢复**：
   - `LocalVariables.cs`：常量基址偏移折叠、单赋值字段加载恢复局部声明子类类型（防止基类参数倒推擦除子类，如 `WaitUntil` 闭包与 `Main.FixedUpdate`）、`Phi` 类层次 LCA 拓宽、`OpCode.Throw` 异常槽类型播种。
   - `PointerPhiRecovery.cs`（多轮不动点与菱形 `CSEL` 链）、`ArrayRecovery.cs`（仿射循环归纳、高达 32x Clang 展开循环、1 字节布尔数组读写与负步长处理）、`DelegateInvokeRecovery.cs`（拆分尾合并 `switch` 委托构造）。
6. **标准 CIL 发射与友元程序集重建**：
   - `IlGenerator.cs` 与 `AsmResolverDllOutputFormatIlRecovery.cs` 发射标准 ECMA-335 CIL DLL，并自动扫描跨程序集 `internal` 访问以重建 `[assembly: InternalsVisibleTo]`。

---

### Stage 03 · C# AST 反编译与语义重写层（`NetSpy` + `NetSpyAdapter`）

将恢复后的 CIL DLL 通过定制 ILSpy / NRefactory 转换为高可读、可编译的现代 C# 源码，执行多轮严格保语义 AST 变换：

- **`UnityAndBclInternalsTransform`**：将 `Quaternion.Internal_*`、`Matrix4x4.Internal_*`、`GeometryUtility.Internal_*`、`RaycastHit`、`Touch`、`ExecuteEvents`、`TimeSpan`、`ArraySegment` 等引擎/BCL 私有布局字段还原为公开标准 API。
- **`BackingFieldToPropertyTransform`**：基于元数据扫描将 `<Prop>k__BackingField` 还原为属性，剥离构造外被写入字段及 `readonly struct` 的非法 `readonly` 修饰（消除 `CS0191`/`CS1648`），还原 8 种 IL2CPP 共享枚举占位符。
- **`CollectionAndFrameworkInliningTransform`**：将 Clang/IL2CPP 深度内联的 `List<T>.Add`（含扩容分支与结构体 `ref` 写入）、`List<T>.Clear`、索引器与 `Array.Empty<T>()` 还原为标准集合调用。
- **显式内存布局与引用返回保真**：
  - 保留 `[StructLayout(LayoutKind.Explicit)]` 与 `[FieldOffset(...)]` 特性（`CompilabilityAndAttributeCleanupTransform`），确保联合体/底层互操作结构体字节偏移精确一致。
  - 在 `AstBuilder` / `AstMethodBodyBuilder` / `ComposedType` / `CSharpOutputVisitor` 中完整保留 `ref` 与 `ref readonly` 返回签名与 `return ref ...` 转发语义。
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

### Stage 05 · 离线纯净清洗与静态诊断（`OfflineUnityProjectSanitizer` + `ScriptAudit`）

1. **Roslyn AST 级无权柄清洗**：使用 Roslyn 语法树精确移除 `Cpp2ILInjected` 引用与特性，将 `NoteDecompilerIssue` 转为标准化块注释 `/* [DecompilerNote] ... */`（位于单语句分支时自动补全 `{ ... }` 代码块，绝不破坏原游戏字符串字面量与 `if/else` 结构）。
2. **离线脱敏**：自动清空 `cloudProjectId`、`organizationId`，关闭崩溃上报，开启 `allowUnsafeCode`；启用 `--strip-sdks` 时进一步剔除在线包源 (`scopedRegistries`) 与广告/分析 SDK。
3. **Roslyn 静态审计（`--audit-code`）**：遍历目标程序集所有 `.cs` 文件，输出 JSON 诊断报告，覆盖 `FilesWithSyntaxErrors`、`Marked`（含逐条文件/行号/标记类型/诊断原文）、`WithoutBody`、`Empty`、`ThrowOnly`、`LiteralOrDefaultReturn`、`Other` 以及 `ByValueReturnInRefMembers`（定位潜在 `CS8150`）。

---

### Stage 06 · 闭环验证方法论与独立复测

本仓库内置三组无需商业包即可独立复现的底层位级验证工程（位于 [`tests/`](../tests/)）：

- [`tests/FloatRecovery`](../tests/FloatRecovery/)：调用 Android NDK Clang 编译 514 组 ARM64 标量浮点公式，由 `Ashura.NativeRecovery` 提升为 C# 后执行 850 项位级/NaN 分类对照。
- [`tests/IndirectVector`](../tests/IndirectVector/)：通过真实 Unity 2022.3 ARM64 IL2CPP 构建验证接口分发返回 `Vector2` 的 8,192 项 IEEE-754 位级结果一致。
- [`tests/ScalarRoots`](../tests/ScalarRoots/)：通过真实 Unity ARM64 IL2CPP 构建验证 `Mathf.Sqrt`、`Math.Sqrt` 与 64 位双精度常量池阈值判断的 36,888 项位级结果一致。

---

## 3. 渐进式自研演进路线（从混合管线到全栈洁净引擎）

我们的长期目标清晰且务实：**除 .NET 运行时与目标 Unity Editor 外，逐步将元数据解析、二进制反汇编、IR/SSA 优化、异常处理与 Unity 资产序列化全部演进为独立自研实现，且绝不靠“改名换皮”充数。**

| 阶段 | 目标范围 | 门禁验收标准 | 当前状态 |
| :--- | :--- | :--- | :--- |
| **Phase 1** | 本地离线端到端管线 + 双管线 Shader + Split-APK + 单文件 EXE | 完整工程离线可开、0 裸 Dummy、0 工具残留 | ✅ 已完成 |
| **Phase 2** | 行为等价核心攻关（`X8` 结构体、`.eh_frame` 异常、协程取消/等待、浮点/向量/`FSQRT`、Shader 队列/剔除、`StructLayout`/`ref`、UI 可见性） | 自有双样本桌面与 Android 真机闭环 0 行为差异；独立位级测试 100% 通过 | ✅ 已完成（v9.1.9） |
| **Phase 3** | 扩展 `Ashura.NativeRecovery` 覆盖范围：嵌套 `finally`、异常对象属性、多 `catch` 分支、Metadata v27–v39、泛型布局、多基本块 CFG/SSA | 每替换一类方法或模块，须在自有双样本 + 反例集通过回归并记录替换清单 | 🔄 持续推进中 |
| **Phase 4** | 自研 Unity `SerializedFile` / TypeTree / YAML 资产导出器、ARM64/ARMv7/x64 统一反汇编中端、复杂 URP/HDRP Shader 语义还原、Win/Linux/macOS 全平台 | 彻底脱离第三方核心组件依赖，全链路开源独立运行 | 📋 架构规划中 |
