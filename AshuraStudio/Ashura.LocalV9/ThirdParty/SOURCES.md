# 随工具提供的 SDK 运行时代码

| 组件 | 来源 | 打包的文件 | 许可证 |
| --- | --- | --- | --- |
| Adjust Unity SDK 5.0.5 | [官方源码，提交 6d0ef2a](https://github.com/adjust/unity_sdk/tree/6d0ef2abe4c16145624af2bfa6ee5d64733e97f9/Assets/Adjust/Scripts) | Scripts 下的 22 个非 Editor C# 文件 | [MIT](Adjust/LICENSE.txt) |
| Google Play Common 1.9.2 | [OpenUPM 版本包](https://package.openupm.com/com.google.play.common/-/com.google.play.common-1.9.2.tgz) | Runtime 下的 8 个 C# 文件 | [Apache 2.0](GooglePlay/LICENSE.txt) |
| Google Play Core 1.8.6 | [OpenUPM 版本包](https://package.openupm.com/com.google.play.core/-/com.google.play.core-1.8.6.tgz) | Runtime 下的 9 个 C# 文件 | [Apache 2.0](GooglePlay/LICENSE.txt) |

工具把这些运行时源码及许可嵌入 EXE，导出时保留适用组件的脚本路径和 GUID。Adjust 按 SDK 版本标记识别。Google Play 按导出的类型文件清单匹配，采用表中的兼容版本。上述归档仅覆盖 C# 运行时，恢复 Android 发布构建所需的原生插件和 SDK 配置需要另外验证。

Unity.Mathematics、Timeline 与 Newtonsoft.Json 通过 Unity Package Manager 安装。首次导入且本机没有包缓存时，需要联网下载。

对于元数据明确记录 Burst 1.8.24 的输入，工具可从本机 Unity 包缓存恢复 Unity.Burst.Unsafe.dll。原始导出脚本须匹配已验证的版本，DLL 须与 Unity 官方发布包中的文件逐字节一致（SHA-256 为 `9d9c1ff52411decbee5d9f0d1cd61ebeaa222077aa77a52101ea3debafae98e2`）。导出使用官方托管插件，并附上包内许可。缓存没有匹配文件时保留导出源码。[Unity Burst 1.8.24 官方包](https://download.packages.unity.com/com.unity.burst/-/com.unity.burst-1.8.24.tgz)
