# Ashura APK 转 Unity

新版在 Windows x64 本地将 Unity 安装包导出为可编辑工程。发布成品自带运行时。打开还原工程需要对应版本的 Unity Editor。

## 使用新版

1. 打开「新版-本地转换」，双击 `Ashura.exe`，选择 APK、APKS 或 XAPK。也可以把一个或多个文件直接拖到程序图标。
2. 等待转换结束。程序会在安装包旁生成 `包名_UnityProject`，并显示工程目录和 Unity 版本。
3. 在 Unity Hub 中选择从磁盘添加工程，选中包含 Assets、Packages 和 ProjectSettings 的目录。

需要压缩包或指定输出位置时，可以使用命令行。

```powershell
.\Ashura.exe "D:\Games\sample.apk" --out "D:\Projects\sample" --zip --no-open --no-pause
```

单包使用 --out 时请指定新路径。多包使用 --out 时，各工程写入指定的父目录。自动命名遇到已有工程或同名 ZIP 时，会依次使用 _2、_3 等后缀。逻辑、场景与材质的恢复效果取决于原包保留的数据。

## 从源码构建

在 Windows x64 安装 .NET 10 SDK，首次构建需要还原 NuGet 依赖。从源码根目录执行：

```powershell
dotnet publish AshuraStudio/Ashura.LocalV9/Ashura.LocalV9.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true -o ./local-release
```

本地转换项目位于 Ashura.LocalV9，自研 ARM64 方法恢复位于 Ashura.NativeRecovery。外部组件的来源见 [第三方组件说明](THIRD-PARTY-NOTICES.md)。
