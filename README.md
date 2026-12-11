<p align="center">
  <img src="docs/assets/banner.svg" alt="Ashura Unity Recovery Banner" width="100%"/>
</p>

<p align="center">
  <strong>简体中文</strong> &nbsp;|&nbsp; <a href="README.en.md">English</a> &nbsp;|&nbsp; <a href="docs/TECHNICAL_ARCHITECTURE.md">深度技术架构与算法白皮书</a>
</p>

<p align="center">
  <a href="https://github.com/ashurahen123/Ashura-Unity-Recovery/releases/latest"><img src="https://img.shields.io/github/v/release/ashurahen123/Ashura-Unity-Recovery?style=for-the-badge&color=38e8ff&labelColor=0b1224&label=Release" alt="Latest Release"/></a>
  <img src="https://img.shields.io/badge/Platform-Windows%20x64%20(Offline)-34d399?style=for-the-badge&labelColor=0b1224" alt="Windows x64 Offline"/>
  <img src="https://img.shields.io/badge/Unity-2021%20%7C%202022%20%7C%206000-818cf8?style=for-the-badge&labelColor=0b1224" alt="Unity Support"/>
  <img src="https://img.shields.io/badge/IL2CPP-ARM64%20%7C%20x64%20(v27--v39)-a78bfa?style=for-the-badge&labelColor=0b1224" alt="IL2CPP Support"/>
  <img src="https://img.shields.io/badge/.NET-10.0-0ea5e9?style=for-the-badge&labelColor=0b1224" alt=".NET 10"/>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-GPL--3.0-fbbf24?style=for-the-badge&labelColor=0b1224" alt="GPL-3.0"/></a>
</p>

<p align="center">
  <a href="#项目定位与核心突破">项目定位</a> •
  <a href="#桌面工作台预览">界面预览</a> •
  <a href="#端到端技术架构">技术架构</a> •
  <a href="#核心编译器与底层还原亮点">底层亮点</a> •
  <a href="#闭环实机验证与定量基准">实测基准</a> •
  <a href="#技术演进路线图">技术路线</a> •
  <a href="#快速开始与命令行">快速使用</a> •
  <a href="#已知边界与诚实声明">边界与许可</a>
</p>

---

## 项目定位与核心突破

**Ashura Unity Recovery** 是一套 **100% 本地离线、开源交付** 的 **Unity IL2CPP 二进制语义恢复与完整工程重建工具链**。输入 `.apk` / `.apks` / `.xapk`（含 Split-APK 分包）或已解包目录，工具直接在本机完成元数据解析、原生机器码语义提升、C# AST 重构、资产/场景/材质装配、双管线 Shader 重建与离线纯净清洗，输出可由匹配版本 Unity Editor 直接离线打开的完整工程。

与仅停留在“导出 Dummy DLL”或“用空壳/抛异常粉饰静态编译率”的常规解包工具不同，Ashura 遵循三条硬核工程准则：

1. **行为等价优先于表面编译率**：以 **“有源码工程 → 编译 ARM64 IL2CPP APK → 黑盒转换 → Unity 重新打包 APK → 同设备同输入流逐帧/逐事件/逐状态对照”** 作为最高验收标准，严禁为特定游戏编写专用分支或以 `return default;` 掩盖语义丢失。
2. **双轨混合恢复与渐进式洁净自研**：在深度定制的 `Cpp2IL-Fork` + `NetSpy` + `AssetRipper` 流水线之上，引入零外部依赖的自研原生恢复模块 [`Ashura.NativeRecovery`](AshuraStudio/Ashura.NativeRecovery/)（直读 ELF64、`.eh_frame` 与 IL2CPP Metadata v31 并直接提升 ARM64 指令为 C#），按模块经闭环行为验证后逐步替换上游组件。
3. **100% 本地离线开源、内置可复现静态审计**：无云端服务器、无账号体系、无授权卡密，自带 .NET 10 运行时单文件交付，并提供 `--audit-code` Roslyn AST 级静态诊断报告，将未解析标记、空体、语法错误与 `ref` 返回缺陷完全透明暴露。

---

## 桌面工作台预览

<p align="center">
  <img src="docs/assets/gui-preview.png" alt="Ashura Unity Recovery Desktop Studio UI" width="92%"/>
</p>

- **极暗工程工作台**：原生 Win32 DWM 暗色标题栏 + 自绘高 DPI 矢量界面，零 WebView2 / 浏览器依赖，毫秒级冷启动。
- **5 阶段实时管线遥测**：直观展示 `解包校验 → IL2CPP 还原 → 语义与场景 → 工程导出 → Shader 与清洗` 五阶段进度、资源组计数、耗时与可折叠实时引擎终端日志。
- **单包 / 批量拖拽与内置审计**：支持多包拖拽队列、自定义输出目录、一键同时打包 ZIP、可选剥离第三方广告/统计 SDK，以及完成后弹窗查看完整 `ScriptAudit` JSON 诊断报告。

---

## 端到端技术架构

<p align="center">
  <img src="docs/assets/architecture.svg" alt="Ashura End-to-End Technical Architecture" width="100%"/>
</p>

> 📘 面向编译原理、逆向工程与 Unity 引擎开发者的逐层算法细节（含 IR Pass 顺序、AAPCS64 ABI 规则、ELF `.eh_frame`/LSDA 展开结构、SSA 类型不动点与 ShaderLab 序列化还原机制），请参阅 **[深度技术架构白皮书（docs/TECHNICAL_ARCHITECTURE.md）](docs/TECHNICAL_ARCHITECTURE.md)**。

### 代码仓库模块映射

| 模块路径 | 技术定位 | 核心职责与关键实现 |
| :--- | :--- | :--- |
| [`AshuraStudio/Ashura.NativeRecovery`](AshuraStudio/Ashura.NativeRecovery/) | **自研洁净原生恢复引擎** | 零第三方依赖：直读 `global-metadata.dat` v31 (`Metadata31`)、ELF64 `SHT_RELA` 重定位与字段偏移注册表 (`Arm64Image` / `Arm64Fields`)、`PT_GNU_EH_FRAME` / CIE / FDE / LSDA 展开表 (`Arm64ExceptionMap`)，直接将 ARM64 标量/实例字段/布尔状态机/IEEE-754 浮点指令提升为 C# |
| [`Cpp2IL-Fork/Cpp2IL.Core`](Cpp2IL-Fork/Cpp2IL.Core/) | **深度魔改原生指令提升与 SSA 中端** | ARM64 (Disarm) / x64 (Iced) → ISIL → `StackAnalyzer` → 剪枝 SSA → AAPCS64 HFA & `X8` 隐式结构体返回折叠、接口浮点返回通道、ARM64 `FSQRT` 与 64 位常量池、`.eh_frame` 托管异常 `catch` 恢复 (`Arm64ManagedCatch`)、子类接收者传播、`PointerPhi` / `ArrayRecovery` → ECMA-335 CIL 发射 |
| [`Cpp2IL-Fork/helpers/NetSpyAdapter`](Cpp2IL-Fork/helpers/NetSpyAdapter/) | **C# AST 语义重写管线** | 基于 ILSpy / NRefactory AST：Unity/BCL 内部 API 还原、自动属性与 `readonly` 外写修正、`List<T>` 深度内联还原、显式 `StructLayout`/`FieldOffset` 与 `ref`/`ref readonly` 返回转发、`IEnumerator` 状态机清理方法保留、DIM 下沉与控制流清洗 |
| [`AssetRipper/Source`](AssetRipper/Source/) | **资产导出与 Shader 序列化重构** | `ScriptContentLevel.Level3` 完整场景/Prefab/材质/动画/音频/贴图导出与原 GUID 绑定；`DummyShaderTextExporter` 保留序列化 `Queue`、`RenderType` 及 Forward/Shadow 独立 `Cull` 状态；`SafeAssemblyPublicizingProcessor` 保留 Unity 引擎内部类型可见性；Android 默认画质恢复 |
| [`AshuraStudio/Ashura.ConverterWorker`](AshuraStudio/Ashura.ConverterWorker/) | **工程装配与离线清洗层** | 二进制 `AndroidManifest.xml` 解析与 `AndroidPlayerSettings` 还原、Split-APK 跨包身份配对 (`NativeScriptRecovery`)、URP + Built-in 双管线 HLSL 兜底重构与大括号结构校验 (`PlayableShaderReconstructor`)、Roslyn AST 级无权柄清洗 (`OfflineUnityProjectSanitizer`) |
| [`AshuraStudio/Ashura.LocalV9`](AshuraStudio/Ashura.LocalV9/) | **本地桌面与 CLI 入口 + 静态审计** | 单文件 Windows x64 桌面工作台 (`DesktopWindow` / `DesktopTheme`)、批处理 CLI 与 Roslyn 语法树审计工具 (`ScriptAudit` / `--audit-code`) |
| [`tests/`](tests/) | **独立可复现位级行为测试集** | `FloatRecovery`（NDK Clang ARM64 标量浮点对照）、`IndirectVector`（8,192 项接口向量返回通道校验）、`ScalarRoots`（36,888 项 `FSQRT` 与 64 位常量池校验） |

---

## 核心编译器与底层还原亮点

懂行的逆向与引擎工程师最关心的并非“能否导出 `.cs` 文件”，而是**机器码经过 Clang/LLVM AOT 优化后丢失的高层语义能否被严格还原而不引入静默逻辑错误**。以下为本版本已实装并经位级/实机验证的核心底层攻关：

- **AAPCS64 复合返回值与浮点寄存器通道完整还原**
  - **隐式 `X8` 返回缓冲区折叠**（`MetadataResolver.RecoverCopiedArm64Returns`）：针对 `Matrix4x4` 等 >16B 值类型通过 `X8` 传入返回缓冲区、经成对 128-bit NEON 向量拷贝回写的原生模式，严格校验源/目标偏移与传输宽度完全覆盖后折叠为真实结构体返回值，根治 UI 矩阵退化为 `default(Matrix4x4)` 导致的画面偏移与点击失效。
  - **接口/虚调用浮点返回通道保留**（`Arm64CallingConventionResolver` / `InterfaceDispatchRecovery`）：修复经由接口分发返回 `Vector2`/`Vector3` 等 HFA 结构体时，返回通道寄存器（`V0`–`V3`）被前序浮点参数污染的问题（测试集从 `0/8,192` 提升至 `8,192/8,192`）。
  - **ARM64 标量 `FSQRT`、64 位常量池与 IEEE-754 NaN 语义**：修复 `FSQRT` 在旧版被静默丢弃（导致如 `EaseInCirc` 表面可编译却退化为 `x * x`）以及 64 位只读常量池加载截断的问题；自研浮点提升器严格按 ARM64 `FCMP` 的 NZCV 无序标志位映射 C# `NaN` 比较语义。
- **ELF64 `.eh_frame` 异常表解析与托管 `try / catch` 重建**
  - 独立解析 Android ELF64 `PT_GNU_EH_FRAME` 索引、CIE/FDE 与 LSDA Call-Site 表，将未出现在常规 CFG 中的受保护调用区间与异常着陆垫（Landing Pad）接入分析图，通过 `Arm64ManagedCatch` 识别托管异常分派类型（如分别区分 `InvalidOperationException` 与 `ArgumentException`），并安全合并相邻受保护区间、恢复 `try/catch` 块及尾部委托调用辨识。
- **协程状态机、闭包接收者与结构体内存布局精确还原**
  - **`IEnumerator` 生命周期完整性**：不再将编译器生成的 `Reset`/`Dispose` 替换为裸空实现，完整保留 `NotSupportedException` 语义、取消清理逻辑以及 `WaitUntil` 闭包捕获接收者的 SSA 单定义子类类型。
  - **显式 `StructLayout` / `FieldOffset`、`unsafe fixed` 缓冲区、`unmanaged` 约束与 `ref` 返回**：反编译剥离程序集时保留显式内存布局与重叠字段偏移；自动将 `[FixedBuffer]` 存储结构还原为标准 C# `unsafe fixed T field[N];`（消除 `CS1716`）；识别 `IsUnmanagedAttribute` / `modreq(UnmanagedType)` 并在静态泛型辅助方法中自动升级 `where T : unmanaged`（消除 `CS8377`）；保留嵌套状态机直接读写外层 `<Prop>k__BackingField` 的访问器结构，修复引用返回调用按值降级引发的 `CS8150`。
- **渲染管线、标准库/SDK 官方运行时还原与 Unity 工程保真度**
  - **URP + Built-in 双管线可渲染 Shader**：在保留原始 Shader 名称、`Properties` 与 `.meta` GUID 的基础上，直接从序列化渲染状态恢复 SubShader `Queue` 偏移、`RenderType` 标签，以及 Forward Pass 与 ShadowCaster Pass 各自独立的正面/背面/双面及材质属性（`[_Cull]`）剔除状态，彻底消除粉红材质、透明遮挡错序与背面穿帮。
  - **官方包与 SDK 运行时高保真还原（v9.2.0 新增）**：在保留全部组件脚本路径与 Unity GUID 的前提下，内嵌并自动还原 `Adjust SDK 5.0.5`、`Google.Play.Common 1.9.2`、`Google.Play.Core 1.8.6` 官方运行时源码（详见 [`ThirdParty/SOURCES.md`](AshuraStudio/Ashura.LocalV9/ThirdParty/SOURCES.md)）；对 Unity 2022.3 工程自动将 `Unity.Mathematics`、`Unity.Timeline`、`Newtonsoft.Json` 映射至标准 UPM 依赖，并支持基于 SHA-256 严格校验从本机 Unity 缓存还原 `Unity.Burst.Unsafe.dll` 及 `CoreRP 14.0.12`（`DynamicArray` / `ListBuffer` / `RenderGraph`）。
  - **Split-APK 自动配对与 Android 平台配置恢复**：解析二进制 `AndroidManifest.xml` 校验包名、`versionCode`、`versionCodeMajor` 与分包标志，自动配对 `base.apk` 元数据与 `config.arm64_v8a.apk` 原生映像，并完整恢复 `ProjectSettings.asset`（包名、版本号、Min/Target SDK、ARM64 ABI、IL2CPP 后端）及 `QualitySettings.asset` 激活画质档。
  - **`UnityEngine.UI` 内部类型可见性保护**：`SafeAssemblyPublicizingProcessor` 主动识别 Unity 引擎内部类型（如 `BaseRuntimePanel`），防止盲目公有化触发 `CS0051`/`CS0052` 阻断 Unity Editor 编译进入 PlayMode。

---

## 闭环实机验证与定量基准

### 1. 源码闭环行为等价验证（原 APK vs 黑盒还原重打包）

> 验证原则：**原源码仅作为对照基线，转换器只接收编译后的 `.apk`**；原包与还原重打包在同一台 Android 模拟器（720×1280）或桌面 CLR 上接收完全相同的输入序列与随机种子。

| 验证样本与测试项 | 旧版 v9 基线 | **新版 v9.2.0（当前开源版）** | 验证口径与说明 |
| :--- | :--- | :--- | :--- |
| **Garden · 核心棋盘与整局回放** | ❌ **无法编译**（13 个编译错：`CS0019` / `CS1061` `List._items` / `CS0159`） | ✅ **0 编译错 · `0 / 729` 行差异** | 含 36,864 连通组、2,816 合并机会、256 刺猬棋盘、960 复活撤销、128 快照全 0 差异 |
| **Garden · Android 真机 324 步整局画面** | ❌ Matrix4x4 退化导致棋盘偏移且首格点击无响应 | ✅ **63 组画面最大单通道差 ≤ 2/255** | 与原 APK 自身重复回放的渲染抖动同量级，0 玩法差异 |
| **Garden · 广告时钟与浮点委托** | ❌ **无法编译**（`CS0191` 只读字段外写） | ✅ **`78 / 78` 行一致** | 覆盖双精度立即数、64 位向量存储与 `V0` 浮点委托返回值 |
| **Garden · 激励/插屏异常回调** | ❌ **无法编译**（3 个 `CS0191` 且无 `catch`） | ✅ **`22 / 22` 行一致（桌面 & Android）** | 覆盖同步/异步回调前后抛异常、重试与防状态卡死 |
| **Garden · 自研 ARM64 原生方法替换** | —（无自研原生提升器） | ✅ **66,048 次 RNG + 4,096 次布尔状态迁移 0 差异** | `Ashura.NativeRecovery` 独立生成 3 个核心方法并拒绝全部越界/只读反例 |
| **SceneReward · 分类异常 `catch`** | ❌ 第一次 `InvalidOperationException` 逃逸崩溃 | ✅ **`6 / 6` 全部一致（`21` / `11` / `13`）** | 准确区分 `InvalidOperationException` 与 `ArgumentException` |
| **SceneReward · 协程/取消/跨场景卸载** | ❌ **无法编译**（`RewardGate` 2 个 `CS0019`） | ✅ **34 基础事件 + 4 生命周期 + 4 跨场景奖励全通过** | 含 2,048 步四实例交错取消 0 差异、跨包覆盖安装存档延续（`0→2→7→重启7→9`） |
| **ARM64 `FSQRT` 与 64 位常量池** | 仅通过 `7,836 / 36,888`（21.2%） | ✅ **`36,888 / 36,888`（100% 位级等价）** | 见 [`tests/ScalarRoots`](tests/ScalarRoots/) |
| **ARM64 接口返回向量通道** | `0 / 8,192`（0.0%） | ✅ **`8,192 / 8,192`（100% 位级等价）** | 见 [`tests/IndirectVector`](tests/IndirectVector/) |
| **ARM64 标量浮点自研恢复** | 实包仅恢复 `5 / 37` 标量浮点签名 | ✅ **`514` 方法 `850 / 850` 位级等价** | 实包覆盖提升至 `7 / 37`，见 [`tests/FloatRecovery`](tests/FloatRecovery/) |
| **Shader 分通道剔除渲染像素验证** | 6 / 8 视角错误（每视角 256 px 差异） | ✅ **`8 / 8` 视角 `0` 像素差异** | 精确还原 Forward / Shadow 独立 `Cull` 与材质属性绑定 |
| **显式结构体布局 `StructLayout`** | 偏移错位 `0,4,8` → 读出错误值 `0` | ✅ **精确保留 `0,0,8` → 读出正确值 `1`** | 消除反编译剥离 `[FieldOffset]` 引发的内存布局破坏 |

### 2. 商业真实 XAPK 端到端实测对照（`Ragdoll+Shooting 0.51` · Unity 2022.3.67f2 · Split-APK）

| 评估维度 | 旧版 v9 基线 | **新版 v9.2.0（当前开源版）** | 改进幅度 |
| :--- | :---: | :---: | :--- |
| **`Assembly-CSharp` 还原成员数 / 实质非空成员** | 2,313 / 1,717 | **2,374 / 1,850** | 找回 **+61** 丢失成员，实质非空体 **+133** |
| **`Assembly-CSharp` 空体数量 / 未解析标记** | 263 空体 / 99 标记 | **198 空体 / 92 标记** | 空体减少 **-65（-24.7%）**，标记减少 **-7** |
| **`Newtonsoft.Json` 未解析标记** | 340 | **328** | 标记减少 **-12** |
| **自研 ARM64 原生恢复 + Split-APK 自动配对** | 0（不支持跨 APK 配对） | **自动配对并直接写入 69 个方法体** | 含 18 个实例方法（如 `MoneySystem.Clamp`） |
| **`UnityEngine.UI` 引擎内部类型编译阻断** | 3 个致命错误（`CS0051`/`CS0052`） | **0 错误**（3 处精确保留 `private`） | 解除 `UnityEngine.UI` 编译阻断 |
| **Android `ProjectSettings.asset` 还原** | 包名/版本号/SDK/ABI/后端全为空或 `0` | **完整还原**（`v512` / SDK 22–36 / ARM64 / IL2CPP） | 重打包无需手工补配工程身份 |
| **Shader 渲染重构与分通道剔除状态** | 38 Shader / 20 条 Cull | **38 Shader / 54 条 Cull / 0 裸 Dummy / 0 结构错** | 完整还原双面/正面/背面与 `[_Cull]` 控制 |
| **物理组件与序列化字段对齐** | — | **8,722 物理组件 · 423,475 字段值 0 偏差** | 覆盖 `Rigidbody` 与 4 类 `Joint` 组件 |
| **典型静默语义错例（`Easing.EaseInCirc`）** | 丢失 `FSQRT` 退化为 `1f - (1f - x*x)` | **完整还原 `1f - (float)Math.Sqrt(1f - x*x)`** | 消除“能编译但数学公式错误”的静默 bug |

---

## 技术演进路线图

<p align="center">
  <img src="docs/assets/roadmap.svg" alt="Ashura Engineering Roadmap" width="100%"/>
</p>

Ashura 的中长期技术路线并非简单封装现有开源工具，而是**在保持端到端工业可用性的同时，以“真实 APK 闭环行为验收”为门禁，逐层将关键能力演进为洁净自研实现**：

- **Phase 1（已完成 · v9.0.0）— 脱离云端依赖的本地全栈工程恢复基座**
  - 完成全流程本地离线化、防 Zip-Slip 容器解包、Split-APK 跨包配对、双管线 HLSL Shader 兜底重构与 Windows x64 单文件零依赖交付。
- **Phase 2（已完成 · v9.1.0–v9.1.9）— 实机行为等价驱动的底层精度攻坚**
  - 建立源码→APK→黑盒还原→重打包→真机逐帧/逐事件闭环回归体系；逐项攻克 ARM64 `X8` 结构体返回、接口向量返回通道、标量 `FSQRT` 与 64 位常量池、ELF `.eh_frame` 分类异常恢复、协程 `Reset`/`Dispose`/取消与跨场景等待生命周期、显式 `StructLayout`、`ref` 返回、Shader 队列/分通道剔除与 `UnityEngine.UI` 内部可见性，完成桌面端工作台视觉重构与 `--audit-code` 静态审计。
- **Phase 3（进行中）— `Ashura.NativeRecovery` 能力扩张与模块化替换**
  - **异常处理深化**：覆盖嵌套 `finally` 执行顺序、多 `catch` 分支与读取异常实例属性（如 `ex.Message` / 自定义字段）的玩法路径。
  - **自研中端扩展**：将 `Ashura.NativeRecovery` 从当前 Metadata v31 标量/实例字段/布尔/浮点单块提升，扩展至 Metadata v27–v39、开放泛型实例布局与多基本块 CFG/SSA 恢复。
  - **自动化回归门禁**：每替换一项上游能力，均须在自有闭环样本与独立位级测试集中实现零回退并通过反例拒绝测试。
- **Phase 4（规划中）— 全栈洁净独立引擎与跨平台交付**
  - 逐步自研 Unity `SerializedFile` / TypeTree / YAML 资产序列化器、ARM64/ARMv7/x64 统一反汇编中端、复杂 URP/HDRP Shader 语义还原，以及 Windows / Linux / macOS 跨平台桌面与 CLI 工具链。

---

## 快速开始与命令行

### 方式一：直接下载桌面成品（推荐，零环境配置）

1. 前往 **[GitHub Releases 最新版本](https://github.com/ashurahen123/Ashura-Unity-Recovery/releases/latest)** 下载单文件绿色版 **[`Ashura.exe`（Windows x64）](https://github.com/ashurahen123/Ashura-Unity-Recovery/releases/latest/download/Ashura.exe)**（已内置 .NET 10 运行时与全部转换组件，免安装）。
2. 双击运行 `Ashura.exe`，将 `.apk` / `.apks` / `.xapk` 或已解包目录拖入主窗口（或点击「选择安装包」）。
3. 转换完成后点击「打开工程目录」，查看 `ProjectSettings/ProjectVersion.txt` 中标注的目标 Unity 版本，使用 **Unity Hub → Add project from disk** 即可离线打开。

### 方式二：命令行与批量自动化

```powershell
# 单包转换，指定新输出路径并额外生成 .zip 归档
.\Ashura.exe "D:\Games\sample.xapk" --out "D:\Projects\sample" --zip --no-open --no-pause

# 批量转换多个安装包（--out 指定公共父目录，自动规避重名覆盖）
.\Ashura.exe "D:\Games\a.apk" "D:\Games\b.xapk" --out "D:\Projects" --strip-sdks --no-pause

# 对任意导出脚本目录执行 Roslyn AST 静态恢复审计（输出结构化 JSON）
.\Ashura.exe --audit-code "D:\Projects\sample\Assets\Scripts\Assembly-CSharp"
```

| 参数 | 说明 |
| :--- | :--- |
| `--gui` | 强制启动图形桌面工作台（可同时附带待转换安装包路径） |
| `--out`, `-o <目录>` | 单包时指定新工程路径；多包时指定所有工程的公共父目录 |
| `--zip`, `-z` | 除输出工程目录外，额外在同级打包一份 `.zip` 归档 |
| `--strip-sdks` | 启用第三方广告/统计/归因 SDK 剥离与离线 `manifest.json` 清洗（默认保留原程序集依赖） |
| `--audit-code <C# 目录>` | 输出方法体分类统计、语法错误计数、逐条未解析诊断位置及 `ref` 按值返回缺陷位置（JSON） |
| `--no-open` / `--no-pause` | 转换结束后不自动打开资源管理器 / 不等待按回车，便于 CI 与批处理调用 |

### 方式三：从源代码本地编译

环境要求：**Windows x64** + **.NET 10 SDK**（首次构建需可还原 NuGet 依赖）：

```powershell
git clone https://github.com/ashurahen123/Ashura-Unity-Recovery.git
cd Ashura-Unity-Recovery

dotnet publish AshuraStudio/Ashura.LocalV9/Ashura.LocalV9.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeAllContentForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -o ./local-release
```

更多命令行与 `--audit-code` 字段说明请参见 [`AshuraStudio/README.md`](AshuraStudio/README.md)。

---

## 已知边界与诚实声明

本仓库坚持工程透明，明确列出当前版本的能力边界，不以单一静态百分比掩盖真实问题：

1. **导出成功 ≠ 任意商业游戏可直接零报错全编运行**：复杂商业包体在经过混淆、手写 Burst/Unsafe 指针、复杂嵌套 `finally` 或读取异常对象属性时，仍可能残留少量局部未解析标记或编译错误（可通过 `--audit-code` 精准定位到文件与行号）。
2. **Shader 还原定位**：双管线重构器能精准保留原属性、GUID、渲染队列、透明标签与分通道剔除状态，解决常规渲染与粉屏问题；但复杂自定义 URP/HDRP 后处理或专有光照模型 Shader 仍需结合原包编译字节码做进一步还原。
3. **上游第三方组件**：当前完整流水线仍与定制化 `AssetRipper`、`Cpp2IL-Fork` 及 `NetSpy` 协同工作，详见 **[第三方组件与许可声明（AshuraStudio/THIRD-PARTY-NOTICES.md）](AshuraStudio/THIRD-PARTY-NOTICES.md)**。

### 许可证与工具中立声明

- **开源许可**：Ashura 自有代码（`AshuraStudio/` 及自研模块）采用 **[GPL-3.0](LICENSE)** 协议开源；随附第三方组件完整保留其各自版权与上游许可证文本。
- **工具中立与合规使用**：本项目仅作为面向 Unity IL2CPP 构建产物的中立二进制分析、自有工程源码抢救、历史归档验证与合法安全研究工具。使用前请确认您对目标文件拥有合法权利或已获明确授权，并遵守所在地区法律法规及软件著作权规定，所有使用责任由使用者自行承担。
