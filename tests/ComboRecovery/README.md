# 连击与动画事件回归

1. 用 Unity 2022.3 创建空工程，将 ComboProbe.cs 放入 Assets，ComboBuild.cs 放入 Assets/Editor。在一次性场景生成脚本中调用一次 ComboBuild.Add()，保存场景并设置为首场景。Runner.cs 只用于外部校验。
2. 构建 Android ARM64 IL2CPP APK，用 Ashura 导出并在同版本 Unity 中运行。原工程与导出工程都应记录 RULES 7707。使用固定 60 FPS 时间步时，六次 COMBO 的累计分数依次为 36、78、150、202、287、295，剩余能量为 2。可变步长可能改变事件触发时读取的动画值。
3. 检查实际导出的方法。运行以下命令，将路径替换为本机实际位置。

```powershell
dotnet build Verify.csproj "-p:UnityManaged=D:\Unity\Editor\Data\Managed\UnityEngine" "-p:ProbeSource=D:\Export\Assets\Scripts\Assembly-CSharp\ComboProbe.cs"
dotnet bin\Debug\net10.0\Verify.dll
```

程序逐项检查 288 组计分输入和 3 个越界类别。不同编译器版本可能选择不同指令序列。此测试只覆盖一类整数查表，不能代表任意游戏脚本的恢复率。
