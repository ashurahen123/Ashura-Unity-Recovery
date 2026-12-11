# Ashura APK 转 Unity · 第三方组件

Ashura 的转换流程、ARM64 方法恢复和工程修复与以下第三方组件共同工作。

| 转换环节 | 仓库中的实现 | 上游许可文本 |
| --- | --- | --- |
| Unity 资源读取、场景和工程导出 | [AssetRipper 定制版本](../AssetRipper/) | [AssetRipper LICENSE](../AssetRipper/LICENSE.md) |
| IL2CPP 元数据分析与代码恢复 | [Cpp2IL 定制版本](../Cpp2IL-Fork/) | [Cpp2IL LICENSE](../Cpp2IL-Fork/LICENSE) |
| C# 反编译与语法树处理 | [NetSpy](../Cpp2IL-Fork/helpers/NetSpy/) 与 [NetSpyAdapter](../Cpp2IL-Fork/helpers/NetSpyAdapter/) | [NetSpy LICENSE](../Cpp2IL-Fork/helpers/NetSpy/LICENSE.txt) |
| 随工具嵌入的 SDK 官方运行时源码 | [Adjust SDK 5.0.5 / Google Play Common 1.9.2 / Core 1.8.6](Ashura.LocalV9/ThirdParty/SOURCES.md) | [Adjust MIT](Ashura.LocalV9/ThirdParty/Adjust/LICENSE.txt) / [Google Play Apache 2.0](Ashura.LocalV9/ThirdParty/GooglePlay/LICENSE.txt) |

各源码目录和依赖包内保留其版权声明、许可证和组件附带的第三方说明。
