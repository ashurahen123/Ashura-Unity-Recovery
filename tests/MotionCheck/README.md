# 使用真实导出工程检查角色动作

在包含已导出 Unity 工程的机器上，用 PowerShell 设置以下路径。选择**实际包含 Animator 的独立 YAML 预制体**。将示例参数换成该控制器中真实的 bool 和 float 参数。不指定角色或参数时可以只核对资源，修改命令时去掉相应选项。

```powershell
$game = 'D:\Projects\Export'
$rig = 'D:\Projects\Export\Assets\Characters\Player.prefab'
$check = 'D:\Projects\MotionQA'
$unity = 'D:\Unity\Editor\Unity.exe'
& .\local-release\Ashura.exe --motion-project $game $check $rig
if ($LASTEXITCODE) { throw 'Motion export failed' }
New-Item -ItemType Directory -Path "$check\Assets\Editor" -Force | Out-Null
Copy-Item .\tests\MotionCheck\MotionCheck.cs "$check\Assets\Editor"
$p = Start-Process -FilePath $unity -ArgumentList "-batchmode -nographics -noUpm -projectPath `"$check`" -executeMethod MotionCheck.Run -motionBool IsMoving -motionFloat Z -logFile `"$check\play.log`"" -PassThru -Wait
Select-String -Path "$check\play.log" -Pattern '^QA_|error CS|Exception:'
$p.ExitCode
```

使用匹配版本的 Unity。此命令只适用于独立检查工程，不要将测试脚本加到生产工程。检查工程保留原资源 GUID，不带原游戏脚本、插件、蒙皮渲染器或材质。Unity 可能提示脚本行为缺失。嵌套预制体、外部模型和由脚本动态绑定的控制器可能需要完整工程。

- `QA_TOTAL` 统计加载的控制器、动画、有效 Avatar、人形 Avatar 和缺少动作引用的混合树子节点。检查所有缺失项，空状态本身可能是有意的设计。
- `QA_RIG`、`QA_STATE` 和 `QA_MOTION` 记录绑定状态、第一层状态哈希、片段权重和骨骼旋转。Play Mode 中手动推进 300 步，每步 1/60 秒。第 60 步打开开关并将浮点参数改为 1，第 210 步关闭开关并归零。
- `QA_BONE` 单位为度。运动计数使用第 60 到 209 步相对于初始局部旋转的最大角差，阈值 0.1 度。它不验证朝向、位移和动画时序是否与原包完全一致。
- 缺少控制器、指定参数无效、骨架绑定失败或混合树缺少子动作时检查会返回非零值。退出码 0 不能作为完整游戏验收依据。
