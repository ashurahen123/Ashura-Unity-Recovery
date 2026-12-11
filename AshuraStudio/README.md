# Ashura APK 转 Unity

新版在 Windows x64 本地将 Unity 安装包导出为可编辑工程。发布成品自带运行时。打开还原工程需要对应版本的 Unity Editor。

## 使用新版

1. 从 [发布页下载 Windows x64 成品](https://github.com/ashurahen123/Ashura-Unity-Recovery/releases/latest/download/Ashura.exe)，双击 `Ashura.exe`，选择 APK、APKS 或 XAPK。也可以把一个或多个文件直接拖到程序图标。
2. 窗口会显示当前文件、执行阶段和耗时。导出资源时显示当前资源组和总数。点「打开工程目录」即可查看成功记录对应的结果。默认在安装包旁生成 `包名_UnityProject`；目标 Unity 版本可在 ProjectSettings/ProjectVersion.txt 查看。
3. 在 Unity Hub 中选择从磁盘添加工程，选中包含 Assets、Packages 和 ProjectSettings 的目录。

需要压缩包或指定输出位置时，可以使用命令行。

```powershell
.\Ashura.exe "D:\Projects\sample.apk" --out "D:\Projects\sample" --zip --no-open --no-pause
```

单包使用 --out 时请指定新路径。多包使用 --out 时，各工程写入指定的父目录。自动命名遇到已有工程或同名 ZIP 时，会依次使用 _2、_3 等后缀。逻辑、场景与材质的恢复效果取决于原包保留的数据。

## 从源码构建

在 Windows x64 安装 .NET 10 SDK，首次构建需要还原 NuGet 依赖。从源码根目录执行：

```powershell
dotnet publish AshuraStudio/Ashura.LocalV9/Ashura.LocalV9.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true -o ./local-release
```

本地转换项目位于 Ashura.LocalV9，自研 ARM64 方法恢复位于 Ashura.NativeRecovery。外部组件的来源见 [第三方组件说明](THIRD-PARTY-NOTICES.md)。

## 核对脚本恢复情况

转换记录显示默认主程序集 Assembly-CSharp 的静态统计。自定义程序集可单独指定目录：

```powershell
.\Ashura.exe --audit-code ".\Demo_UnityProject\Assets\Scripts\Assembly-CSharp"
```

输出 JSON 按声明统计方法、构造函数、运算符和访问器。带导出器诊断注释的成员优先归入 Marked，并列出文件和行号。其他成员分别计入无方法体、空方法体、仅返回字面量或 default、仅抛异常、其余成员。自动属性的分号访问器计入无方法体。合法的空实现也可能来自原工程。没有标记只能说明没找到这些注释，判断行为是否等价还需要原包或源码对照。FilesWithSyntaxErrors 单独统计有语法错误的文件。

Diagnostics 逐条列出导出器诊断的文件、行号、标记类型和原文。同一方法可含多条诊断。ThrowOnly 可包含有意抛出的异常，需结合原包判断。空体包含只执行 return; 的成员。Other 仅表示剩余声明，行为验证需另行执行。

ByValueReturnInRefMembers 单独列出签名要求返回引用、方法体却按值返回的成员位置，可用于排查 CS8150。这一项可与上述分类重叠。
