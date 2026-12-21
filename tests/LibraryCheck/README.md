# Unity 运行库回归测试

在 Unity 2022.3 的独立验证工程中放入已匹配的 DOTween、UniTask、QRCoder、Google.Protobuf 和 UniRx 运行库及其依赖。UniRx 需要 Unity UI。将 LibraryCheck.cs 放在 Assets/Editor 下，运行以下命令。

    Unity.exe -batchmode -nographics -projectPath <工程目录> -executeMethod LibraryCheck.Run -logFile <日志路径>

测试会进入 Play Mode，验证订阅释放、时间戳序列化往返、异步结果、二维码 PNG 和补间半程值。成功标记为 ASHURA_LIBRARY_PLAY_PASS。由回调退出编辑器，不要加 -quit。运行库检查不验证游戏逻辑、平台插件或场景。
