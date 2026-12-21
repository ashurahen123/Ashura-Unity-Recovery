<p align="center">
  <img src="docs/assets/banner.svg" alt="Ashura Unity Recovery Banner" width="100%"/>
</p>

<p align="center">
  <strong>简体中文</strong> &nbsp;|&nbsp; <a href="README.en.md">English</a> &nbsp;|&nbsp; <a href="docs/TECHNICAL_ARCHITECTURE.md">深度技术架构与演进路线白皮书</a> &nbsp;|&nbsp; <a href="SECURITY.md">安全策略与合规声明</a>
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
  <a href="#技术演进路线图">技术路线</a> •
  <a href="#快速开始与命令行">快速使用</a> •
  <a href="#安全声明与技术共享原则">安全声明</a>
</p>

---

## 9.11.0 反编译后的类型推断

- 在 NetSpyAdapter 增加按程序集分析的 Roslyn 推断步骤，放在依赖库和脚本还原之后。检查局部变量全部写入来源、装箱整数、顺序结构体的高低位、列表容量判断、原生数组地址和运行时类型句柄。对存在歧义的类型和指针继续保留原始诊断。
- 每批改动重新绑定，按方法比较诊断。只有错误数下降且没有新增错误消息的候选才写回。依赖缺失时静态分析可能漏报，最终仍需 Unity 验证。优先使用 UNITY_EDITOR_PATH，其次按 ProjectVersion.txt 在 Unity Hub 中查找同版本的编辑器。
- 同一 ARM64 安装包用 9.10.0 导出 38 个场景及 6,140 个脚本，在同一工程上分阶段运行新版推断器，并回退了一处推断错误的可空参数。Unity 2022.3.62f3c1 对照中，CS0019 从 900 降至 790，CS0029 从 585 降至 519。可见脚本错误从 2,301 降至 2,054。按文件、编号、消息统计，减少 247 条，新增 0 条。重复执行最终推断逻辑未再修改文件。未用最终单文件程序从头重复整包转换。
- 仍有未恢复的原生地址计算、跨寄存器赋值和参数类型。Unity 脚本编译未通过，未进入加载场景，不能据此判断与原游戏的运行一致性。

## 9.10.0 多维数组和复合索引

- 在合并局部变量之前，从同一个数组的维度表、行主序乘加和元素步长恢复多维下标。增加中间指令 RectGet 和 RectSet，直接生成数组 Get 和 Set 调用。当前支持部分 64 位布局下的二至八维 Single、Int32 和 UInt32 数组。
- NativeArray 现在能追踪部分寄存器常量、移位加法和复合整数下标。按访问宽度向下解析嵌套值类型的首字段，使四元数和矩阵的首分量也能按字段读写。无法确认步长或元素类型时保留原处理路径。
- 同一 ARM64 安装包的 Obi 和 EasyRoads3Dv3 中间代码对照中，NativeArray 取值从 1,021 次增至 1,246 次，写回从 257 次增至 322 次。12 个方法内识别出 31 次多维数组读取和 38 次写入。这些计数只衡量生成的指令，不代表游戏行为已经一致。
- 批量识别部分被反编译成空指针比较的类层次检查，以及把容器参数误传成内部缓冲区的转发调用。对照 29 个方法中可直接匹配的 177 处地址和元素访问，索引、步长与向量分量均吻合。这是静态检查，未验证物理模拟结果。
- 用本版底层转换器重新导出完整工程，在该输出上补跑最终的库匹配、类型检查及参数转发步骤。Google.Protobuf、DOTween 和 Zenject 补录了本次导出的源码指纹。相同库版本的其他导出仍可能因指纹不同而跳过。
- Unity 2022.3.62f3c1 三次批处理导入。最终 6,140 个脚本，71,907 个成员，其中 3,942 个含未解析标记。主程序集、Obi 和 EasyRoads3Dv3 的未解析内存读取合计从 6,564 降至 6,165。与 9.9.0 相比，当前可见的 Unity 脚本编译错误从 2,491 降至 2,301。仍有 900 条运算符类型错误和 585 条隐式转换错误，完整工程未进入加载场景，未进行整局对照。

## 9.9.0 原生数组与浮点实例方法

- 在 SSA 合并变量前追踪从 NativeArray 字段取出的缓冲区。按 ARM64 访问宽度、索引步长、元素类型和字段偏移恢复索引读写。结构体分量写入通过读取、修改、写回保留其他分量。暂不处理无法判定的指针别名、任意非对齐访问或宽向量复制。
- 对只使用标量浮点参数的实例方法，支持部分字段读写、常量、浮点比较标志、条件选择和有界前向分支。显式单精度舍入用于保留 ARM64 S 寄存器计算的结果。
- 追踪任务内部同类型方法调用的接收者。仅在调用点都可追溯到当前实例且签名不冲突时，修正错误的默认结构体调用。对具有相同地址诊断和无符号范围检查的特定分派模式恢复选择值。
- 在同一份 ARM64 安装包上，用 Unity 2022.3 的独立 Play Mode 测试运行 45 个方法，每个 96 组输入。9,504 项数值与原生指令模拟一致。另有 244 组交通动作分派和计时器测试，验证了八种目标调用，未执行后续车辆运动。
- 同包复测先用 9.9.0 开发构建导出，再对该输出执行最终版本的浮点、任务接收者与首分量修复。与 9.8.0 相比，Assembly-CSharp 和 Obi 的未解析内存读取合计由 7,227 降至 6,090。Unity 完整工程脚本编译错误由 2,566 降至 2,491，仍未进入场景。按文件、错误编号及信息计数，旧诊断减少 117 条，新增 42 条，部分 NativeArray 和偏移仍混用。

## 9.8.0 ARM64 实例方法与序列化

- 用元数据、方法指令和字段偏移核对值类型及嵌套类型。Obi 的惯性力、平滑位置、各向异性主轴计算仅适用于已验证的指令序列。遇到同参数数量的重载、未知布局或不同指令时跳过匹配。
- 新增 EasyRoads 结构体初始化与车道复制、EasySave3 读写深度及标志位恢复。另按导出代码的读写关系修复二进制数组写入和粒子模块属性读取。扩充了三个托管库的导出清单匹配。
- 一份 ARM64 安装包实测命中 21 个原生方法和 17 个数据流修复。Unity 2022.3 隔离验证中，三个 Obi 任务各 48 组数值与 ARM64 模拟结果一致。惯性力对照从索引加载后开始。EasyRoads 边、车道和数组读回以及 EasySave3 深度计数通过。
- 同一份 9.7.0 导出应用新版恢复步骤后，完整工程的 Unity 编译错误从 4,420 条降至 2,566 条。三个目标库合计减少 95 条，其余 1,759 条来自重新匹配托管库。完整工程仍无法进入 Play Mode。该测试未覆盖全部库行为、完整存档和游戏流程。


## 9.7.0 IL2CPP 方法体和 Unity 运行库

- 修正内联 List.Add 的语句移动。旧转换器清理原语句时也删掉了移动后的表达式，导致列表元素计算丢失。无法直接还原为 Add 的分量写入会在 Unity Mono 下使用程序集内的 AshuraMonoList 辅助类，保留旧写入下标。它使用反射访问 List 的内部字段，有额外开销，未验证裁剪后的 IL2CPP 重打包。
- 根据字段类型和编译器生成标记恢复实例事件的原子订阅与取消订阅，保留原有回调字段。修复 Bounds 分量写回和部分 Unity 值类型字段访问。恢复部分编译器生成属性、构造器赋值、值类型初始化和 SWIG 包装器的空指针分支。保留无法解析的调用和内存读写标记。通过编译不代表恢复了原始行为。
- 默认保留 SDK 模式下，按源码指纹匹配 [DOTween 和 DOTween46 1.1.595](https://github.com/Demigiant/dotween/tree/v1.1.595)、[UniTask 和 Addressables 扩展 2.5.10](https://github.com/Cysharp/UniTask/tree/2.5.10)、[QRCoder 1.4.3](https://github.com/codebude/QRCoder/tree/v1.4.3) 的 PNG 相关源码及 [UnityDebugSheet 1.5.4](https://github.com/haruma-k/UnityDebugSheet/tree/1.5.4) 核心运行库，以及 [Zenject 9.2.0](https://github.com/modesttree/Zenject/tree/9.2.0) 的运行库源码。归档包含许可文件，DOTween 保留上游源码和说明，UniTask.Addressables 与 QRCoder 添加对应的编译条件。兼容版本不保证与打包前完全相同。
- 对特定导出清单，核对 APK 元数据、脚本路径和本机缓存源码的 SHA-256 后恢复 Burst、Collections、Input System、UGUI、TextMeshPro 和 Barracuda 核心及 BurstBLAS。UGUI 从环境变量 `UNITY_EDITOR_PATH` 指定的 Unity.exe 或 Unity Hub 登记的 2022.3 编辑器读取。缓存缺失、校验不符或组件无法匹配会跳过。保留同名唯一脚本的 GUID，文件合并、同名或改名仍需检查场景引用。
- [Unity 独立运行库验证](tests/LibraryCheck/README.md)。完整工程仍有未解析的原生调用和 C# 编译错误。

## 9.6.0 方法体与第三方运行库

- 默认保留 SDK 的转换对 UniRx 和 Google.Protobuf 按相对路径和规范化内容计算 SHA-256。仅已验证的整组指纹启用兼容源码。兼容版本不代表原应用使用的确切版本。
- 来源为 [UniRx 7.1.0](https://github.com/neuecc/UniRx/tree/66205df49631860dd8f7c3314cb518b54c944d30/Assets/Plugins/UniRx/Scripts) 和 [Google.Protobuf 3.12.4](https://github.com/protocolbuffers/protobuf/tree/v3.12.4/csharp/src/Google.Protobuf)。源码归档附带许可证，导出时写入各库 Runtime/LICENSE.txt。保留程序集定义和文件名唯一对应的脚本 GUID。合并文件及同名脚本无法保证原 GUID 一致。
- 可单独执行 `Ashura.exe --runtime-sources <Assets/Scripts目录> <新目录>`。该命令仅导出匹配的库，不改输入。退出码 0 表示至少一个库匹配，1 表示没有匹配，2 表示参数无效。使用 UniRx 的独立工程需要 UnityEngine.UI。
- 修复带额外寄存器清零操作的 List.Add 分支和部分只读闭包形参。对最多 256 个脚本的小型程序集，使用 Roslyn 核对字段类型后拆分重用的浮点局部变量，跳过无法排除外部读取的复制链。
- 在 Unity 2022.3.62f3c1 独立工程中验证了事件订阅、Protobuf 往返、列表扩容与闭包读取，DelaunayER 通过编译。未验证整款游戏的运行或行为一致性。

## 9.5.0 大型工程与角色动画验证

- 恢复部分 AnimatorStateInfo 的完整值传递，避免状态回调读取私有字段或递归调用自身。修正同一文件内可确认的自动属性初始化，移除未使用或立即被 out 赋值覆盖的无效临时地址计算。
- 脚本导出保留受保护的虚方法访问级别和编译器内部属性，区分同名不同泛型参数数量的嵌套类型。修正显式接口中的泛型参数、析构函数的重复基类调用、部分重复闭包字段及内联列表写入。日志显示每个程序集的编译修正次数和剩余诊断数。
- 识别 Burst 1.8.21、1.8.24 和 Collections 1.4.0 的特定底层程序集。只有包版本、导出文件清单、源码指纹和本机缓存 DLL 的 SHA-256 满足条件时才使用已验证的库。未匹配时保留导出的脚本。
- 增加类型查找缓存。检查 Unity 序列化引用时分块读取，降低大型场景与网格文件的内存占用。
- 运行 `Ashura.exe --motion-project <已导出的工程> <新目录> [角色.prefab]`，可独立加载动画、状态机和 Avatar。指定角色时，工具从 YAML 预制体提取变换层级和 Animator，保留局部引用。见[运动检查说明](tests/MotionCheck/README.md)。

一次 ARM64 大型游戏实测中，Unity 2022.3.62f3c1 识别 159 个控制器、1,119 个动画片段和 288 个有效 Avatar。对一个人形骨架独立播放时观察到待机、移动和停止。完整工程仍有脚本编译错误。独立测试未覆盖渲染、物理、脚本驱动的状态行为或整局玩法，不能据此推断其他游戏的还原率。

## 9.4.0 游戏逻辑与动画

- ARM64 标量方法新增立即数减法、乘法、条件递增，以及带无符号上界检查的只读整数表。只处理可确认地址和索引的有限模式，最多 256 项。成功替换方法体后清除对应的旧分析提示。
- 密集采样的位置和缩放曲线按相邻样本分别计算左右切线，减少帧间重复缓入缓出。旋转和离散通道沿用原处理方式。构建时已丢失的作者切线无法由这些样本唯一确定。
- [连击回归样例](tests/ComboRecovery/README.md)覆盖动画事件、能量阈值、命中加分和默认分支。用 Unity 2022.3.62f3c1 在双场景测试工程比较，旧版末次累计 76 分，升级后与原工程同为 295 分。此结果仅适用于该测试条件。

## 9.3.0 分包与资源恢复

APK、APKS、XAPK、APKM 和 ZIP 可用同一入口导入。含多个 APK 的应用请提供整套归档。跨包的 Unity 分片在本次任务中合并，同路径不同内容、可识别的版本不匹配或分片编号中断会触发提示。直接放在 Android assets 下的资源会补入 StreamingAssets。多选文件仍表示多个独立任务。

使用自有 Garden 样本运行 `python -B tests/AndroidPackageSet.py local-release/Ashura.exe 路径/Garden.apk`。测试覆盖普通包、分包、OBB、重复资源、缺片与冲突。项目中未附安装包。导出结果受原始包所含内容限制，脚本静态审计不能替代编译、游戏运行和原工程对照。

## 项目定位与核心突破

**Ashura Unity Recovery** 是一套 **100% 本地离线、开源交付** 的 **Unity IL2CPP 二进制语义恢复与完整工程重建工具链**。输入 `.apk` / `.apks` / `.xapk`（含 Split-APK 分包）或已解包目录，工具直接在本机完成元数据解析、原生机器码语义提升、C# AST 重构、资产/场景/材质装配、双管线 Shader 重建、官方运行库还原与离线纯净清洗，输出可由匹配版本 Unity Editor 直接打开的完整工程。

与仅停留在“导出 Dummy DLL”或“用空壳/抛异常粉饰表面结果”的常规解包工具不同，Ashura 坚持三条工程准则：

1. **真实语义还原而非空壳填充**：严禁以 `return default;`、`throw null;` 或裁剪难解分支来掩盖语义缺失，坚持从底层原生指令、ABI 约定、展开表与元数据出发还原真实逻辑。
2. **双轨混合恢复与渐进式洁净自研**：在深度定制的 `Cpp2IL-Fork` + `NetSpy` + `AssetRipper` 流水线之上，引入零外部依赖的自研原生恢复模块 [`Ashura.NativeRecovery`](AshuraStudio/Ashura.NativeRecovery/)（直读 ELF64、`.eh_frame` 与 IL2CPP Metadata v31 并直接提升 ARM64 指令为 C#），按模块逐步替换上游第三方组件。
3. **100% 本地离线开源与透明诊断**：全程本机离线运行，零网络上传与遥测行为，自带 .NET 10 运行时单文件交付，并内置 `--audit-code` Roslyn AST 级静态审计报告，透明呈现未解析标记、空体、语法错误与 `ref` 返回缺陷。

---

## 桌面工作台预览

<p align="center">
  <img src="docs/assets/gui-preview.png" alt="Ashura Unity Recovery Desktop Studio UI" width="92%"/>
</p>

- **极暗工程工作台**：原生 Win32 DWM 暗色标题栏 + 自绘高 DPI 矢量界面，零 WebView2 / 浏览器依赖，毫秒级冷启动。
- **5 阶段实时管线遥测**：直观展示 `解包校验 → IL2CPP 还原 → 语义与场景 → 工程导出 → Shader 与清洗` 五阶段进度、资源组计数、耗时与可折叠实时引擎终端日志。
- **单包 / 批量拖拽与内置审计**：支持多包拖拽队列、自定义输出目录、一键同时打包 ZIP、可选剥离外围第三方 SDK，以及完成后弹窗查看完整 `ScriptAudit` JSON 诊断报告。

---

## 端到端技术架构

<p align="center">
  <img src="docs/assets/architecture.svg" alt="Ashura End-to-End Technical Architecture" width="100%"/>
</p>

> 📘 面向编译原理、逆向工程与 Unity 引擎开发者的逐层算法细节（含 IR Pass 顺序、AAPCS64 ABI 规则、ELF `.eh_frame`/LSDA 展开结构、SSA 类型不动点与 ShaderLab 序列化还原机制），请参阅 **[深度技术架构与演进路线白皮书（docs/TECHNICAL_ARCHITECTURE.md）](docs/TECHNICAL_ARCHITECTURE.md)**。

### 代码仓库模块映射

| 模块路径 | 技术定位 | 核心职责与关键实现 |
| :--- | :--- | :--- |
| [`AshuraStudio/Ashura.NativeRecovery`](AshuraStudio/Ashura.NativeRecovery/) | **自研洁净原生恢复引擎** | 零第三方依赖：直读 `global-metadata.dat` v31 (`Metadata31`)、ELF64 `SHT_RELA` 重定位与字段偏移注册表 (`Arm64Image` / `Arm64Fields`)、`PT_GNU_EH_FRAME` / CIE / FDE / LSDA 展开表 (`Arm64ExceptionMap`)，直接将 ARM64 标量/实例字段/布尔状态机/IEEE-754 浮点指令提升为 C# |
| [`Cpp2IL-Fork/Cpp2IL.Core`](Cpp2IL-Fork/Cpp2IL.Core/) | **深度魔改原生指令提升与 SSA 中端** | ARM64 (Disarm) / x64 (Iced) → ISIL → `StackAnalyzer` → 剪枝 SSA → AAPCS64 HFA & `X8` 隐式结构体返回折叠、接口浮点返回通道、ARM64 `FSQRT` 与 64 位常量池、`.eh_frame` 托管异常 `catch` 恢复 (`Arm64ManagedCatch`)、子类接收者传播、`PointerPhi` / `ArrayRecovery` → ECMA-335 CIL 发射 |
| [`Cpp2IL-Fork/helpers/NetSpyAdapter`](Cpp2IL-Fork/helpers/NetSpyAdapter/) | **C# AST 语义重写管线** | 基于 ILSpy / NRefactory AST：Unity/BCL 内部 API 还原、自动属性与嵌套状态机后备字段保护、`List<T>` 深度内联还原、显式 `StructLayout`/`FieldOffset`、`unsafe fixed` 缓冲区、`where T : unmanaged` 约束、`ref`/`ref readonly` 返回转发、`IEnumerator` 清理方法保留、DIM 下沉与控制流清洗 |
| [`AssetRipper/Source`](AssetRipper/Source/) | **资产导出与 Shader 序列化重构** | `ScriptContentLevel.Level3` 完整场景/Prefab/材质/动画/音频/贴图导出与原 GUID 绑定；`DummyShaderTextExporter` 保留序列化 `Queue`、`RenderType` 及 Forward/Shadow 独立 `Cull` 状态；`SafeAssemblyPublicizingProcessor` 保留 Unity 引擎内部类型可见性；Android 默认画质恢复 |
| [`AshuraStudio/Ashura.ConverterWorker`](AshuraStudio/Ashura.ConverterWorker/) | **工程装配、官方库还原与离线清洗层** | 二进制 `AndroidManifest.xml` 解析与 `AndroidPlayerSettings` 还原、Split-APK 跨包身份配对 (`NativeScriptRecovery`)、官方 SDK/UPM/Burst/CoreRP 还原 (`EditorLibraryPackages` / `BurstUnsafeLibrary` / `ReferenceContainerSources`)、双管线 HLSL 重构校验 (`PlayableShaderReconstructor`)、Roslyn AST 级无权柄清洗 (`OfflineUnityProjectSanitizer`) |
| [`AshuraStudio/Ashura.LocalV9`](AshuraStudio/Ashura.LocalV9/) | **本地桌面与 CLI 入口 + 静态审计** | 单文件 Windows x64 桌面工作台 (`DesktopWindow` / `DesktopTheme`)、嵌入式第三方运行时源 (`ThirdParty/`)、批处理 CLI 与 Roslyn 语法树审计工具 (`ScriptAudit` / `--audit-code`) |
| [`tests/`](tests/) | **独立编译器/ABI 单元测试集** | `FloatRecovery`（ARM64 标量浮点与 NaN 语义测试）、`IndirectVector`（接口向量返回通道测试）、`ScalarRoots`（`FSQRT` 与 64 位常量池测试） |

---

## 核心编译器与底层还原亮点

针对原生机器码经 Clang/LLVM AOT 优化后丢失高层语义的关键难题，当前版本在以下底层环节实现了通用级修复：

- **AAPCS64 复合返回值与浮点寄存器通道完整还原**
  - **隐式 `X8` 返回缓冲区折叠**（`MetadataResolver.RecoverCopiedArm64Returns`）：针对 `Matrix4x4` 等 >16B 值类型通过 `X8` 传入返回缓冲区、经成对 128-bit NEON 向量拷贝回写的原生模式，严格校验源/目标偏移与传输宽度完全覆盖后折叠为真实结构体返回值，根治大结构体返回值退化为 `default` 的问题。
  - **接口/虚调用浮点返回通道保留**（`Arm64CallingConventionResolver` / `InterfaceDispatchRecovery`）：修复经由接口分发返回 `Vector2`/`Vector3` 等 HFA 结构体时，返回通道寄存器（`V0`–`V3`）被前序浮点参数污染的问题。
  - **ARM64 标量 `FSQRT`、64 位常量池与 IEEE-754 NaN 语义**：补齐单/双精度标量平方根指令提升与 64 位只读常量池全宽加载，避免数学函数在静默状态下丢失开方运算；自研浮点提升器严格按 ARM64 `FCMP` 的 NZCV 无序标志位映射 C# `NaN` 比较语义。
- **ELF64 `.eh_frame` 异常表解析与托管 `try / catch` 重建**
  - 独立解析 Android ELF64 `PT_GNU_EH_FRAME` 索引、CIE/FDE 与 LSDA Call-Site 表，将常规控制流图之外的受保护调用区间与异常着陆垫（Landing Pad）接入分析图，通过 `Arm64ManagedCatch` 识别托管异常分派类型，安全合并相邻受保护区间、恢复 `try/catch` 块并辨识栈恢复后的尾调用委托跳转。
- **协程状态机、内存布局与现代 C# 语法精确还原**
  - **`IEnumerator` 生命周期完整性**：完整保留编译器生成的 `Reset`/`Dispose`/双 `Current` 与取消清理逻辑，并从 SSA 单定义字段加载中恢复 `WaitUntil` 闭包捕获接收者的具体子类类型。
  - **显式 `StructLayout` / `FieldOffset`、`unsafe fixed`、`unmanaged` 与 `ref` 返回**：反编译剥离程序集时保留显式内存布局与重叠字段偏移；自动将 `[FixedBuffer]` 存储结构还原为标准 C# `unsafe fixed T field[N];`（消除 `CS1716`）；识别 `IsUnmanagedAttribute` / `modreq(UnmanagedType)` 并在静态泛型辅助方法中自动升级 `where T : unmanaged`（消除 `CS8377`）；保留嵌套状态机直接读写外层 `<Prop>k__BackingField` 的访问器结构，修复引用返回调用按值降级引发的 `CS8150`。
- **渲染管线、官方库还原与 Unity 工程保真度**
  - **URP + Built-in 双管线可渲染 Shader**：在保留原始 Shader 名称、`Properties` 与 `.meta` GUID 的基础上，直接从序列化渲染状态恢复 SubShader `Queue` 偏移、`RenderType` 标签，以及 Forward Pass 与 ShadowCaster Pass 各自独立的正面/背面/双面及材质属性（`[_Cull]`）剔除状态，支持实时阴影、切线空间法线、UI Stencil 遮罩与 TMP SDF 抗锯齿描边。
  - **官方包与 SDK 运行时高保真还原（v9.2.0）**：在保留全部组件脚本路径与 Unity GUID 的前提下，内嵌并自动还原 `Adjust SDK 5.0.5`、`Google.Play.Common 1.9.2`、`Google.Play.Core 1.8.6` 官方运行时源码（详见 [`ThirdParty/SOURCES.md`](AshuraStudio/Ashura.LocalV9/ThirdParty/SOURCES.md)）；对 Unity 2022.3 工程自动将 `Unity.Mathematics`、`Unity.Timeline`、`Newtonsoft.Json` 映射至标准 UPM 依赖，并支持基于 SHA-256 严格校验从本机 Unity 缓存还原 `Unity.Burst.Unsafe.dll` 及 `CoreRP 14.0.12`（`DynamicArray` / `ListBuffer` / `RenderGraph`）。
  - **Split-APK 自动配对与 Android 平台配置恢复**：解析二进制 `AndroidManifest.xml` 校验包名、`versionCode`、`versionCodeMajor` 与分包标志，自动配对 `base.apk` 元数据与 `config.arm64_v8a.apk` 原生映像，并完整恢复 `ProjectSettings.asset`（包名、版本号、Min/Target SDK、ARM64 ABI、IL2CPP 后端）及 `QualitySettings.asset` 激活画质档。
  - **`UnityEngine.UI` 内部类型可见性保护**：`SafeAssemblyPublicizingProcessor` 主动识别 Unity 引擎内部类型（如 `BaseRuntimePanel`），避免盲目公有化触发 `CS0051`/`CS0052` 阻断 Unity Editor 编译。

---

## 技术演进路线图

<p align="center">
  <img src="docs/assets/roadmap.svg" alt="Ashura Engineering Roadmap" width="100%"/>
</p>

Ashura 的中长期技术路线并非简单封装现有开源工具，而是**在保持端到端工程可用性的同时，逐层将关键模块演进为洁净自研实现**：

- **Phase 1（已完成 · v9.0.0）— 本地全栈工程恢复基座**
  - 完成全流程本地离线化、防 Zip-Slip 容器解包、Split-APK 跨包配对、双管线 HLSL Shader 重构与 Windows x64 单文件零依赖交付。
- **Phase 2（已完成 · v9.1.0–v9.2.0）— 底层语义精度攻坚与官方运行库还原**
  - 攻克 ARM64 `X8` 结构体返回、接口向量返回通道、标量 `FSQRT` 与 64 位常量池、ELF `.eh_frame` 分类异常恢复、协程 `Reset`/`Dispose` 生命周期、显式 `StructLayout`、`unsafe fixed`、`where T : unmanaged`、`ref` 返回、Shader 队列/分通道剔除、`UnityEngine.UI` 内部可见性与官方 SDK/UPM/Burst/CoreRP 还原，完成暗黑桌面工作台重构与 `--audit-code` 静态审计。
- **Phase 3（进行中）— `Ashura.NativeRecovery` 能力扩张与模块化替换**
  - **异常处理深化**：覆盖嵌套 `finally` 执行顺序、多 `catch` 分支与读取异常实例属性的路径。
  - **自研中端扩展**：将 `Ashura.NativeRecovery` 从当前 Metadata v31 标量/实例字段/布尔/浮点单块提升，扩展至 Metadata v27–v39、开放泛型实例布局与多基本块 CFG/SSA 恢复。
- **Phase 4（规划中）— 全栈洁净独立引擎与跨平台交付**
  - 逐步自研 Unity `SerializedFile` / TypeTree / YAML 资产序列化器、ARM64/ARMv7/x64 统一反汇编中端、复杂 URP/HDRP Shader 语义还原，以及 Windows / Linux / macOS 跨平台桌面与 CLI 工具链。

---

## 快速开始与命令行

### 方式一：直接下载桌面成品（推荐，零环境配置）

1. 前往 **[GitHub Releases 最新版本](https://github.com/ashurahen123/Ashura-Unity-Recovery/releases/latest)** 下载单文件绿色版 **[`Ashura.exe`（Windows x64）](https://github.com/ashurahen123/Ashura-Unity-Recovery/releases/latest/download/Ashura.exe)**，并建议对照同版本 [`SHA256SUMS.txt`](https://github.com/ashurahen123/Ashura-Unity-Recovery/releases/latest/download/SHA256SUMS.txt) 校验文件哈希。
2. 双击运行 `Ashura.exe`，将 `.apk` / `.apks` / `.xapk` 或已解包目录拖入主窗口（或点击「选择安装包」）。
3. 转换完成后点击「打开工程目录」，查看 `ProjectSettings/ProjectVersion.txt` 中标注的目标 Unity 版本，使用 **Unity Hub → Add project from disk** 打开工程。

### 方式二：命令行与批量自动化

```powershell
# 单包转换，指定新输出路径并额外生成 .zip 归档
.\Ashura.exe "D:\Projects\input.xapk" --out "D:\Projects\restored" --zip --no-open --no-pause

# 批量转换多个安装包（--out 指定公共父目录，自动规避重名覆盖）
.\Ashura.exe "D:\Projects\a.apk" "D:\Projects\b.xapk" --out "D:\Projects\out" --strip-sdks --no-pause

# 对导出脚本目录执行 Roslyn AST 静态恢复审计（输出结构化 JSON）
.\Ashura.exe --audit-code "D:\Projects\restored\Assets\Scripts\Assembly-CSharp"
```

| 参数 | 说明 |
| :--- | :--- |
| `--gui` | 启动图形桌面工作台（可同时附带待转换安装包路径） |
| `--out`, `-o <目录>` | 单包时指定新工程路径；多包时指定所有工程的公共父目录 |
| `--zip`, `-z` | 除输出工程目录外，额外在同级打包一份 `.zip` 归档 |
| `--strip-sdks` | 启用外围第三方 SDK 剥离与离线 `manifest.json` 清洗（默认保留原程序集依赖） |
| `--audit-code <C# 目录>` | 输出方法体分类统计、语法错误计数、逐条未解析诊断位置及 `ref` 按值返回缺陷位置（JSON） |
| `--no-open` / `--no-pause` | 转换结束后不自动打开资源管理器 / 不等待按回车，便于脚本批量调用 |

### 方式三：从源代码本地编译

环境要求：**Windows x64** + **.NET 10 SDK**（首次构建需可还原 NuGet 依赖）：

```powershell
git clone https://github.com/ashurahen123/Ashura-Unity-Recovery.git
cd Ashura-Unity-Recovery

dotnet publish AshuraStudio/Ashura.LocalV9/Ashura.LocalV9.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeAllContentForSelfExtract=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -o ./local-release
```

更多命令行与 `--audit-code` 字段说明请参见 [`AshuraStudio/README.md`](AshuraStudio/README.md)。

---

## 安全声明与技术共享原则

> [!CAUTION]
> **请在下载、编译或使用本项目前阅读以下声明。本项目定位为纯粹的开源技术研究与工程实践分享；下载、运行或使用本软件即视为您已理解并同意遵守以下条款，否则请立即停止使用。**

### 1. 纯技术分享定位与合规使用范围
- **纯技术研究属性**：本项目仅聚焦于 Unity IL2CPP 编译产物解析、ARM64/x64 二进制语义提升、C# AST 重构与资产序列化结构等底层工程技术分享。本仓库及发布的二进制可执行文件本身**不包含、不托管、不分发、也不指向**任何第三方安装包、受版权保护的资源资产或第三方专有源码。
- **适用与合规场景**：本工具仅适用于：
  1. 开发者或团队对其**自有 Unity 工程**执行源码丢失抢救、历史构建归档核验与版本排查；
  2. 对**自有或已获权利人明确书面授权**的构建产物进行安全审计、兼容性诊断与编译产物分析；
  3. 严格遵守适用法律法规的编译原理、ARM64 ABI、IL2CPP 运行时与引擎序列化机制的学术研究与技术交流。
- **合规红线**：严禁将本项目用于任何未经权利人授权的第三方作品解析、未授权资产提取或二次分发、规避软件保护机制，以及任何违反所在国家/地区法律法规、著作权法或相关许可协议的行为。

> [!IMPORTANT]
> **免责声明与使用者责任**  
> 本软件按“现状（AS IS）”开源提供，不附带任何明示或暗示的适用性、完整性或无错误担保。**使用者须自行确认对所有输入文件拥有合法权利或已获明确授权；因输入文件选择、使用场景及对输出结果的保存、修改或后续使用所产生的一切法律与合规责任，均由使用者独立承担**，与本项目作者及贡献者无关。

### 2. 本地运行安全、隐私保护与完整性校验
- **100% 本地离线执行，零数据回传**：`Ashura.exe` 所有解析、反编译与工程导出均在本机完成，**不上传用户文件、不采集硬件/隐私信息、不含遥测上报或远程控制模块**。（当导出工程启用 UPM 官方包映射且本机无缓存时，首次在 Unity Editor 中打开工程由 Unity 官方编辑器按需拉取标准包。）
- **内置输入安全防护**：容器解包强制拦截 **Zip-Slip 路径穿越**；ELF64 / Metadata / 二进制 `AndroidManifest.xml` 解析均执行严格边界与长度限制；Split-APK 跨包配对严格校验应用包名与版本号；导出工程默认清除原包云端工程 ID、组织 ID 与崩溃上报配置。
- **官方下载与 SHA-256 校验**：请**仅从本仓库官方 GitHub Releases** 下载成品并对照随附 `SHA256SUMS.txt` 校验哈希，切勿运行来源不明的第三方二次打包版本。开源项目未附带代码签名证书，Windows SmartScreen 首次提示属正常现象，您亦可直接审计本仓库全部源码并在本地自行编译。
- **安全与合规反馈**：安全漏洞披露流程与合规反馈渠道请参见 **[安全策略与合规声明（SECURITY.md）](SECURITY.md)**。

### 3. 技术边界与开源许可
- **技术边界说明**：工程导出成功并不等同于任意复杂或经混淆处理的构建产物均能零报错编译；受符号混淆、底层指针、嵌套 `finally`、异常对象属性读取及复杂自定义 URP/HDRP Shader 等因素影响，部分脚本与着色器仍需人工复核（可借助 `--audit-code` 精确定位诊断位置）。
- **开源协议与第三方声明**：Ashura 自有代码（`AshuraStudio/` 及自研模块）采用 **[GPL-3.0](LICENSE)** 开源协议；随附的定制第三方组件（`AssetRipper`、`Cpp2IL-Fork`、`NetSpy`）与内嵌官方运行时源码完整保留其各自版权与上游许可，详见 **[THIRD-PARTY-NOTICES.md](AshuraStudio/THIRD-PARTY-NOTICES.md)** 与 **[ThirdParty/SOURCES.md](AshuraStudio/Ashura.LocalV9/ThirdParty/SOURCES.md)**。
