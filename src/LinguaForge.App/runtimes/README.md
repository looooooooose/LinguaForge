# Unity 运行库包（本地放置，不提交）

安装器需要的 Doorstop/BepInEx/XUnity 负载体积大、与 Unity 版本相关，而且本次未能从 GitHub release 下载资产，所以仓库中不包含这些二进制。请从官方项目获取并保留各自的 LICENSE。

建议来源与已验证过的上游版本线（供后续固定版本时参考，**不是自动下载或兼容性承诺**）：

- BepInEx 5：官方 release `v5.4.23.6` 的 `BepInEx_win_x64_5.4.23.6.zip` / `BepInEx_win_x86_5.4.23.6.zip`，对应 Mono 包。
- XUnity.AutoTranslator：官方 release `v5.6.4` 的 `XUnity.AutoTranslator-BepInEx-5.6.4.zip`、`XUnity.AutoTranslator-BepInEx-IL2CPP-5.6.4.zip`。
- XUnity.ResourceRedirector：官方 2.1.0 的 BepInEx / BepInEx-IL2CPP 包。
- IL2CPP：需要与目标 Unity 版本匹配的 BepInEx 6 IL2CPP（Doorstop 4/6 + 对应 CoreCLR 运行时）。不能任意拿一个版本套所有游戏。

将合并后的负载放在本目录的 `Unity/<包名>/`：

```text
Unity/Mono-x64/
  winhttp.dll
  doorstop_config.ini
  BepInEx/core/...
  BepInEx/plugins/XUnity.AutoTranslator/...
  BepInEx/plugins/XUnity.ResourceRedirector/...
Unity/Mono-x86/
Unity/IL2CPP-x64/
Unity/IL2CPP-x86/
```

`AutoTranslatorConfig.ini` 不放入模板，由安装器按游戏项目、语言、桥接端口和随机 token 生成到 `BepInEx/config/AutoTranslatorConfig.ini`。本目录下的 `Unity/` 被 `.gitignore` 忽略；构建时已有文件会复制到输出目录的 `runtimes/Unity/`。也可以用环境变量 `LINGUAFORGE_RUNTIME_ROOT` 指向其他已组装的根目录。

如果复用第三方工具随包的开源组件做实验，应单独记录来源、版本和哈希，并保留许可；不要把它当作已核验的官方上游负载。
