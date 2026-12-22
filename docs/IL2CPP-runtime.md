# IL2CPP 运行库（实验性）与缺失处理

日期：2026-12-22
适用：LinguaForge v0.12.0 工作树 / Release 输出（Mono 运行库仍按原 lock 官方下载）

## 1. “IL2CPP-x86 运行库缺失”不是系统缺组件

界面提示的含义是“应用目录 `runtimes\Unity\IL2CPP-x86` 没有这个 runtime pack”，不是 Windows
缺少 .NET/VC++，也不是用户电脑配置错误。v0.11.0 及之前的发布的包只带 Mono-x64/x86，
所以遇到 IL2CPP 游戏（尤其 32 位）时只能提示缺包。这是**我们的分发缺口**，不能归咎用户。

## 2. 本轮补上的两套实验性兼容包

从本机参考工具 RenpyThief 7.0.5 随包 `trans\x86`、`trans\x64` 快照提取的第三方开源运行库包
（提取前后逐文件 SHA-256 比对：x86 262/262、x64 264/264 字节一致，只有 BepInEx 提交不同）：

| 包 | 主要版本 | 文件/大小（含新增元数据） |
|---|---|---|
| `IL2CPP-x86` | BepInEx.Unity.IL2CPP 6.0.0-dev (`6abdba47…`), XUnity.AutoTranslator 5.6.1+c69b79a, ResourceRedirector 2.1.0, Doorstop 4.5.0 | 265 文件，约 89.8 MB |
| `IL2CPP-x64` | BepInEx.Unity.IL2CPP 6.0.0-dev (`4d66c57c…`), XUnity.AutoTranslator 5.6.1+c69b79a, ResourceRedirector 2.1.0, Doorstop 4.5.0 | 267 文件，约 96.0 MB |

每个包新增 `RUNTIME_MANIFEST.txt`、`LICENSES/BepInEx-LICENSE-LGPL-2.1.txt`、
`LICENSES/XUnity.AutoTranslator-LICENSE-MIT.txt`、`LICENSES/Dotnet-LICENSE.txt`；
其余 DLL/config/dotnet 文件为参考工具随包第三方运行库的字节一致副本。

**与 Mono 包不同的证据级别**：Mono 包来自官方 GitHub release 资产并比对官方 SHA-256；
IL2CPP 包来自 RenpyThief 随包的 BepInEx 6 dev 构建，未从上游官方 release/CI 再核对摘要，
因此标记为“实验性”，不宣称适用所有 Unity/IL2CPP 版本，也不把它写成官方认证兼容性。
两套 bin 内的 BepInEx dev commit 不同；LinguaForge 的 XUnity 配置由安装器统一生成
（`Endpoint=CustomTranslate` GET v1、token、语言与翻译目录）。

## 3. 本机实机验证

1. 把两套包放入 `src\LinguaForge.App\runtimes\Unity\`，构建输出(`bin\Release\net9.0-windows10.0.19041.0\runtimes\Unity\`)同时更新；在运行中的 v0.12 界面点「重新分析」→
   `IL2CPP-x86 · 已就绪`，主按钮启用。
2. 在隔离副本上用 Core 的 `GameDetector.Detect`/`UnityInstaller.InstallAsync` 做非破坏安装：
   `runtime=IL2CPP-x86 hasPack=True`，安装记录 266 文件，检测到 `BepInEx\core\BepInEx.Unity.IL2CPP.dll`、
   `dotnet\coreclr.dll`、`winhttp.dll`、生成的 `AutoTranslatorConfig.ini` 含 GET v1 URL 和 `Endpoint=CustomTranslate`。
3. 用户通过 v0.12 首页一键安装并启动原游戏（Unity 2019.4.40f1 IL2CPP x86）：实际生成
   `BepInEx\interop\` 88 个文件约 18.5 MB；`LogOutput.log`：
   - `BepInEx 6.0.0-dev - 测试目标游戏`、`[Message: Preloader]` 启动
   - `Loaded XUnity.AutoTranslator into Unity [2019.4.40f1]`
   - `Chainloader startup complete`（XUnity Resource Redirector 2.1.0 也加载）
   - 日志有若干未使用类型解析警告（TextMesh/UIElements/WWW/GUIText 等）和
     `TMP_Text_SetCharArray_Hook3` 无法 hook 警告；不是所有文本框架都能 hook。
   - 真实 LinguaForge SQLite `translations` 中产生 9 条该游戏译文（provider 本地 Qwen），
     包含真实游戏菜单文本；证明注入、XUnity 发起请求与翻译落库确实发生，不仅是启动无报错。
4. 该局游戏为 32 位 IL2CPP，证明 x86 包可被 Doorstop/BepInEx 6 加载到此 Unity 版本。
   不能由此推断所有 IL2CPP x64/x86 游戏可用；游戏内完整菜单、字体缺字、特定 UGUI/TMP hook
   和长时稳定性仍需逐游戏验收。

## 4. 其他电脑的用户再遇到“缺少运行库”怎么办

1. **首选：新版完整发布包内置全部四套 pack**。`scripts/build-release.ps1` 现在逐项检查
   `IL2CPP-x64/x86` 的 `BepInEx.Unity.IL2CPP.dll` 与 `dotnet\coreclr.dll`；缺任何一套直接打包失败，
   不再发出“界面有按钮但一半机器缺包”的静默不完整包。已安装 v0.11.0 的用户需升级到新版完整 zip，
   不能用旧包里的主程序去读新解压目录之外的 runtime。
2. **旧版/增量修复**：提供单独的可选运行时 zip（`IL2CPP-x64`/`IL2CPP-x86`+LICENSES+MANIFEST），
   解压到 LinguaForge.exe 同目录的 `runtimes\Unity\` 后点「重新分析」；缺 x86 只补 x86 也可。
   在 UI 上显示“缺失的是哪一套、从哪里获取、目标目录是哪里”，不要求用户手填系统环境变量。
3. **后续产品化**：应用内提供“下载缺失运行库”按钮，从 GitHub Release 下载 → 校验锁文件 SHA-256
   → 解压到自己的 runtime 目录 → 重新分析；支持离线目录/手工导入、取消/重试与清晰日志。
   或首次安装时让用户按需选择，不必为纯 Mono 用户增加下载量。该自动下载本轮尚未实现。
4. **兼容性兜底**：提示该包是实验性 BepInEx 6 dev；若日志显示某 Unity 版本不兼容，
   给出版本/错误摘要并建议先用 OCR 实时翻译，不自动向未知版本游戏投放不匹配的 DLL。
5. **完整性**：发布时列出各包版本、key commit 与文件清单；正式稳定分发前，应把 IL2CPP 资产固定到
   上游可核验 digest 或本仓库的签名锁定 manifest，并复核 LGPL/MIT/第三方 notice 的再分发要求。

## 5. 本地包所在位置（git 忽略，随完整发布包分发）

- `src\LinguaForge.App\runtimes\Unity\IL2CPP-x64\`
- `src\LinguaForge.App\runtimes\Unity\IL2CPP-x86\`
- 对应构建输出：`src\LinguaForge.App\bin\Release\net9.0-windows10.0.19041.0\runtimes\Unity\`

运行库二进制与用户游戏存档不提交 Git；源码仓库只提交本说明与构建校验脚本。
