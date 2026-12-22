# RenpyThief 注入翻译体验对标研究（injection parity）

> task-1 · 调研日期：2026-12-22 · 对象：RenpyThief「游戏一键汉化工具」7.0.5
> 参考目录：`Y:\游戏一键汉化工具\游戏一键汉化工具`（只读）
> 本文件 + 4 张窗口截图（`assets/00`–`03`）是 task-1 的交付物；未改 `src/`、`tests/`、README，也未改参考工具原目录、注册表或配置。

## 0. 结论摘要

1. **用户感觉到的「差距大」，首先不是算法差距，而是「交付路径」差距。** RenpyThief 的主界面只有一个动作：把游戏 exe 拖进来。之后引擎识别、运行库选择、写入、注入、字体处理、启动、翻译全部自动发生。LinguaForge v0.11 是一个诚实的「工作台」：先配模型/API、测试连接，再选目录、分析、确认覆盖、安装，最后还要手动启动游戏——用户在见到第一句中文之前要跨过 6–8 个可能失败的手动步骤。
2. **覆盖面是硬差距。** RenpyThief 同时支持 Ren'Py（原生 Hook）、RPG Maker（原生 Hook）、Unity Mono/IL2CPP（BepInEx + XUnity）、以及基于 Textractor 派生物的「通用注入模式」（hook 搜索、特殊码、按游戏 SHA1 保存方案）。其 `texthook.dll` 内含 KiriKiri、BGI、Artemis、Siglus、YU-RIS、Majiro、Malie、QLiE、WolfRPG、WillPlus、CatSystem、Minori、Nitroplus、RealLive、PONScripter 等 30+ 引擎的 Hook 目录（对应主界面「40 余种引擎支持」）。LinguaForge 目前只做 Unity，且只有 Mono 实机验证。
3. **「一键」的关键不是按钮，而是默认值。** RenpyThief 让用户只做两个决定：拖哪个游戏、选什么语言；翻译由账号云端直接完成（「40 台 4090 服务器实时推理，GPT-5 翻译优化」），并且默认打开字体覆盖、历史记录弹窗、翻译仪表盘、注入后复制快捷启动器；旧版注入配置里也默认打开 `EnableUIResizing` 与 TMP 字体覆盖。
4. **LinguaForge 的差距中，有一批可以在一到三个迭代内补上**，且不需要云服务：游戏库/拖放首页、安装后一键启动与快捷启动器、缺字与排版修复、翻译路线自动预检、可配置热键、统计仪表盘、拖入式卸载模式、非 Unity 引擎识别 + OCR 兜底。这 8 条按投入产出排序见第 7 节。
5. **不要照搬的**：强制登录、云端计费、通用 H-code 注入器、40 台 GPU 集群。LinguaForge 的本地优先、可编辑译文、术语表、可审计备份与恢复是差异化优势，应保留并做成「默认就顺」而不是「专业但费事」。

---

## 1. 调研范围、方法与证据级别

### 1.1 实际调研的文件 / 数据（均只读）

| 对象 | 实际看到的内容 | 证据级别 |
|---|---|---|
| `settings.ini`（当前版，`softwareVersion=6.7.11`） | 70+ 设置键：字体覆盖、TMP 回退、UI 缩放、13 个热键、语音、OCR、弹窗样式、通用注入延迟、GS1 等 | A：直接读取 |
| `userdata/injecthistory.db`（SQLite，副本读） | 表 `inject_history(id, file_name, file_path, last_injected_time, total_play_seconds, custom_name)`；2 条记录（WeakMG.exe 79 秒、Expose.exe 282 秒，自定义名称为空） | A：直接查询 |
| `RenpyThief.exe` | FileVersion 7.0.5，`RenpyThief - 游戏一键汉化工具`；PE 有高熵保护节、字符串基本不可直读（64.8 MB） | A：版本信息；B：功能不能靠静态字符串得出 |
| `trans\x64` / `trans\x86` | BepInEx 6（IL2CPP）+ XUnity.AutoTranslator + ResourceRedirector + `UnityFix.IL2CPP.dll`（「RenpyThief Unity 修复插件（IL2CPP）」，含 `TmpStaleSubMeshFix`、`IsShowingText`、`AnyLetterVisible` 等符号） | A：文件/版本/字符串 |
| `trans\mono_x64` / `trans\mono_x86` | BepInEx 5.4.23.4+ 的 XUnity 运行时（changelog `v5.4.23.4`） | A：文件/changelog |
| `injectors\` | `RenpyHook64.dll` 21.7 MB、`RenpyHook32.dll` 15.6 MB、`RPGMakerHook64.dll` 20.1 MB、`RPGMakerHook32.dll` 15.1 MB，及 `RenpyInject64/32.exe` | A：文件名/大小/版本 |
| `injector\x64\RenpyInjector-x64.exe`（1.1.0.0） | 可读 UI 字符串：「RenpyThief 通用注入模式」「Hook 搜索结果」「关键字搜索」「点击寻找窗口」「请输入自定义特殊码」「导入选项/保存选项」「游戏文件 SHA1（用于保存/导入 Hook 选项）」「文本清洗正则列表（JSON 数组）」「文本回传去抖间隔（毫秒）」「回传文本的 HTTP localhost 端口」 | A：界面/字符串 |
| `injector\x64\injector\injector.json` | 一条按 `gameSHA1` 保存的 Hook：`{gameSHA1, hook:"0:0:FFFF...:控制台:HB0@0"}` | A：直接读取 |
| `texthook.dll`（878 KB） | Textractor 派生：完整引擎/Hook 目录 + 扩展文案（AI API 路径/系统提示词、Regex Replace、使用缓存翻译、原文语言字体、描边、模拟日本区域启动游戏、以管理员权限重启、Admin 提示、点击寻找窗口） | A：字符串；B：推断为通用 Hook 内核 |
| `injectors\RenpyInject64.exe` | 「HTTP translation service port (default: 65212 for renpy, 65211 for others)」「RenpyThief Hook」 | A：字符串 |
| `trans\launcher\RenpyThiefLauncher.exe`（1.0，8.5 MB） | 「RenpyThief 快捷启动器」；命名管道 `\\.\pipe\RenpyThiefCommand`；单实例 Mutex；读 `renpythiefconfig.ini`；文案「检测到 RenpyThief 正在运行，正在发送注入指令…」「正在启动 RenpyThief，启动完毕后游戏会自动开始注入流程，请耐心等待。」 | A：字符串/版本 |
| `trans\updater\RenpyUpdater.exe`、`trans\RenpyVoiceAgent.exe`、`trans\NotoSansSC-*.ttf`、`trans\FontA–D` | 更新器；语音代理；Noto Sans SC 字体及 4 个大型字体资产生成文件（FontA 70.5 MB 等） | A：文件 |
| `models\` + `trans\cmd.txt` | RapidOCR/PaddleOCR ONNX：简体中文 V4/V3、English、繁體中文、日本語、한국어、Русский 共 7 套配置，det/cls/rec + dict | A：文件与命令样例 |
| `trans\x64\BepInEx\plugins\XUnity.AutoTranslator\Translators\` | 官方 XUnity 自带翻译器 DLL 列表 + `CustomTranslate.dll`（含 `CustomTranslateV2`、`MaxConcurrency`、自定义 endpoint 错误文案） | A：文件/字符串 |
| 已注入游戏 A：`Y:\Trash\A880444\A880444\aaa`（Unity，旧版 6.7.8 产物） | `游戏一键汉化工具/` 整套工具被复制进游戏目录；`AutoTranslator/Config.ini`；`AutoTranslator/Translation/zh/Text/_RenpyThiefTranslations.txt`（13,494,487 字节、单行二进制、含 `[RENPYTHIEF]` 标记，未解密）；`ReiPatcher/`；根目录 `NotoSansSC_sdf32_optimized_12k_lz4_2020`（29.2 MB）；`.UnityInitMode`；`启动游戏一键汉化工具.exe`；`renpythiefconfig.ini` | A：直接读取 |
| 已注入游戏 B：`Y:\Trash\C366222\C366222\さよなら魔法少女`（Electron 游戏 `WeakMG.exe`） | `启动游戏一键汉化工具.exe` + `renpythiefconfig.ini`；说明通用注入已经覆盖非标准/非 Unity 游戏 | A：目录清单 |
| 两个旧版 `renpythiefconfig.ini` | `[RenpyThief] exe_path=… / game_exe=…` | A：直接读取 |
| 实际启动的副本 UI | 登录/注册窗、主窗口、设置菜单、选择翻译语言、高级参数调整、点击主区域弹出的「选择游戏主程序」文件对话框 | A：窗口截图 + 观察 |

### 1.2 实际看过的界面（截图在 `assets/`，均为窗口裁切、不含桌面）

| 截图 | 内容 |
|---|---|
| [00-renpythief-main-window.png](assets/00-renpythief-main-window.png) | 主窗口：`RenpyThief 7.0.5`；菜单 用户/设置/工具/信息/帮助；右上「正在等待注入」；中央「将游戏拖动至此」「按住游戏的 exe 文件拖动到这里，然后松开鼠标，尽享丝滑翻译」「也可在这里点击左键选择游戏，点击右键查看注入历史，无需繁琐操作，翻译一步到位」「40 台 4090 服务器实时推理，GPT-5 翻译优化，40 余种引擎支持，您想要的，这全都有」 |
| [01-renpythief-settings-menu.png](assets/01-renpythief-settings-menu.png) | 设置菜单（可滚动）：软件总在最前（已关闭）、热键（已开启）、发音功能（已关闭）、卸载模式（已关闭）、历史记录弹窗（已开启）、翻译仪表盘（已开启）、注入后复制快捷启动器（已开启）、界面音效（已开启）、选择翻译语言、注入模式切换(转区)、自定义热键、高级参数调整（下方还露出「翻译弹窗设置…」） |
| [02-language-dialog.png](assets/02-language-dialog.png) | 「选择翻译语言」：说明「您可以选择翻译语言，词语会自动本地化。日文新字可以解决部分日文 Unity 游戏中的缺字问题」；源语言「自动检测」；目标语言「简体中文 / 香港繁体 / 台湾繁体 / 日文新字」 |
| [03-advanced-params.png](assets/03-advanced-params.png) | 「高级参数调整」：通用注入模式自动注入延迟（秒）=3；通用注入模式文本防抖延迟（毫秒）=0；实时翻译优化（测试版）开关；恢复默认值 / 保存 |

未截图的界面（实际看到）：登录/注册窗（标题「登录或是注册」，文案「准备好开启您的旅程了吗？…您需要注册或是登录一个账号」，用户名/密码/注册/登录/忘记密码；无游客入口）；点击主窗口后弹出的 Windows 文件选择器「选择游戏主程序」（文件名过滤形如 `游戏文件 (*.exe *.qsp *.swf …)`，当前目录为上次位置；用「取消」关闭，未选择任何游戏）。

### 1.3 UI 观察边界（重要）

- 启动的是**整目录副本**（`%TEMP%\rt-ui-copy`），原目录只读；观察后复核：原 `settings.ini`、`injecthistory.db`、`hwid` 的 SHA-256 与观察前完全一致，`settings.ini` 修改时间仍为 2026-12-20；`HKCU/HKLM\Software` 未出现 RenpyThief 键。副本的 `settings.ini` 仅 `openCount` 9→10。
- **没有**注册/登录账号（需要手机号/密码等用户凭据，且可能产生费用），**没有**购买/充值，**没有**拖入真实游戏或执行注入，**没有**触发云端翻译请求。
- 看见的菜单只有「设置」；「用户 / 工具 / 信息 / 帮助」下拉、「自定义热键 / 注入模式切换(转区) / 翻译弹窗设置…」、历史记录、翻译仪表盘、发音、实际注入/覆盖层/TTS 未展开观察。
- `RenpyThief.exe` 有保护壳，无法从静态字符串恢复完整 UI 文案；部分结论来自 `settings.ini` 键名、辅助 exe 字符串、旧版注入产物推断，已在表中标记 A/B。
- 旧版注入产物（6.7.8）与当前 7.0.5 有差异（例如当前有 `trans/x64` BepInEx 6 IL2CPP 包，旧版是 ReiPatcher 路线），只能证明「机制存在」，不代表 7.0.5 的全部默认值。

---

## 2. RenpyThief 的「一键汉化」流程（还原）

### 2.1 冷启动（第一次）

1. 打开 `RenpyThief.exe` → **登录或注册**弹窗（账号是入口；未见游客按钮）。
2. 关闭/登录后进入主窗口，右上角状态「正在等待注入」。
3. 用户把**游戏 exe**（或目录）拖到主窗口；也可以左键点击选择、右键查看注入历史。文件过滤显示它接受多种游戏启动文件（`*.exe *.qsp *.swf …`）。
4. 程序识别引擎并自动装配对应运行库：
   - **Ren'Py**：`RenpyHook{32,64}.dll` + `RenpyInject{32,64}.exe`；本地 HTTP 端口默认 65212（`RenpyInject64` 字符串）。
   - **RPG Maker**：`RPGMakerHook{32,64}.dll`；其余引擎默认 65211。
   - **Unity Mono**：BepInEx 5.4.x + XUnity.AutoTranslator + ResourceRedirector。
   - **Unity IL2CPP**：BepInEx 6（Il2CppInterop + Cpp2IL）+ XUnity IL2CPP 插件 + `UnityFix.IL2CPP.dll`。
   - **其他/通用**：`RenpyInjector-x64.exe` 的「通用注入模式」+ `texthook.dll`（Textractor 派生）；非标准 Electron 游戏（如 `WeakMG.exe`）也走这条路。
5. 注入/启动阶段显示「正在等待注入」；通用模式有「自动注入延迟 3 秒」「文本防抖 0 毫秒」等高级参数；「实时翻译优化（测试版）」默认开启，设置里还有 `gptRealTime=0`、`generatePartialTranslations=false`、`splitText=0`、`debounceTime=0`。
6. 首次写入会在游戏目录留下：整份 `游戏一键汉化工具/`（旧版 Unity 产物）、`AutoTranslator/`、字体文件、`.UnityInitMode`、`renpythiefconfig.ini`、`启动游戏一键汉化工具.exe`（`copySelfToGamePath=1`）。
7. 游戏启动后，译文由注入层替换游戏文本；Unity 的 `AutoTranslator/Config.ini` 同时打开 IMGUI/UGUI/NGUI/TMP/TextMesh/FairyGUI 六套文本框架。

### 2.2 第二次与以后（热路径）

- 游戏目录里的 `启动游戏一键汉化工具.exe` 就是 `RenpyThiefLauncher.exe`，与 `renpythiefconfig.ini`（`exe_path` + `game_exe`）配套。
- 启动器行为（字符串证据）：检测 RenpyThief 是否运行 → 未运行则启动它，启动完成后自动开始注入；已运行则通过命名管道 `\\.\pipe\RenpyThiefCommand` **直接发送注入指令**；单实例互斥 `RenpyThief_SingleInstance_Mutex_V2`；配置缺失会提示「请重新将游戏拖入 RenpyThief 注入一次以重建配置」；可在主界面「重新下载 RenpyThief」。
- 效果：第一次是靠拖，之后**双击游戏目录里的快捷启动器 = 启动汉化工具 + 启动游戏 + 自动注入**。这是「一键汉化」体感能成立的关键闭环。
- 设置中的「**卸载模式**」：开启后拖入游戏即可恢复原状（对应主窗口帮助语「如果注入后的游戏不正常，请点击设置-打开卸载模式，拖入后即可恢复正常」）。
- 主窗口右键可打开「**历史记录弹窗**」；SQLite 里保存 `file_name / file_path / last_injected_time / total_play_seconds / custom_name`，即**游戏库 + 游玩时长 + 自定义别名**。

### 2.3 「通用注入模式」的兜底（其它引擎都能试一试）

`RenpyInjector-x64.exe` 的字符串完整呈现了供用户手动兜底的路径：

- 「点击寻找窗口」→「现在请点击游戏窗口」→「这是您要注入的游戏吗？」；或按可执行文件名自动模式注入；或填 PID 手动注入。
- 「关键字搜索 / Hook 搜索结果」列表；「还没有捕获到文本，进入游戏后会显示在这里」「原文本预览」「游戏显示的文本」。
- 支持「选择文本的语言」「请输入自定义特殊码」「为此结果添加自定 Hook」「导入选项 / 保存选项」；**按游戏文件 SHA1 保存/导入 Hook 选项**（`injector.json` 里就是一条已保存的 Hook）。
- 可配「文本回传去抖间隔（毫秒）」「文本清洗正则列表（JSON 数组）」「回传文本的 HTTP localhost 端口」；还有中文/英文/日文等 UI 提示，说明这是产品内置的正式功能，不是隐藏调试项。
- `texthook.dll` 的 Textractor 扩展字符里还包含：AI API 路径、AI 系统提示词、使用缓存的翻译结果、Regex Replace、原文语言字体、描边、把原文显示在翻译后面、模拟日本区域启动游戏、从资源管理器中选择、以管理员权限重启等。

---

## 3. 功能地图

### 3.1 引擎 / 注入

| 能力 | 证据 | 对用户的含义 |
|---|---|---|
| Ren'Py 原生注入 | `injectors/RenpyHook{32,64}.dll` + `RenpyInject{32,64}.exe`，端口 65212 | 大量视觉小说无需配置即可翻 |
| RPG Maker 原生注入 | `injectors/RPGMakerHook{32,64}.dll`、`rpgMakerFontSize=28` | 同左；含字号设置 |
| Unity Mono | `trans/mono_x64|mono_x86` BepInEx 5 + XUnity + ResourceRedirector | 与 LinguaForge 现有路线相同，但它已经覆盖旧版/新版 Mono |
| Unity IL2CPP | `trans/x64|x86` BepInEx 6 + Il2CppInterop/Cpp2IL + XUnity + `UnityFix.IL2CPP.dll` | LinguaForge 尚无实机验证的 IL2CPP |
| 通用 Hook | `texthook.dll`（Textractor 派生，几十种引擎识别器，Unity IL2CPP TMPro/SP Hook、WolfRPG4–6 等）+ `RenpyInjector` 通用注入 UI | 未列出的游戏也能靠 Hook 搜索/特殊码兜底 |
| 转区 | 设置「注入模式切换(转区)」、`texthook.dll`「模拟日本区域启动游戏」 | 日区游戏乱码/启动问题的入口 |
| 卸载恢复 | 设置「卸载模式」+ 帮助语；LinguaForge 已有「卸载并恢复」 | 可逆性；RenpyThief 做成拖入式 |
| 更新 | `RenpyUpdater.exe` + `3已支持自动更新`，`https://www.renpythief.com/download.html` | 自动更新 |

### 3.2 翻译 / 语言

- 云端推理（主窗口自述：40 台 4090 服务器实时推理、GPT-5 翻译优化）；无需用户配置模型/Key（但需要账号）。
- 源语言「自动检测」；目标语言 简体中文 / 香港繁体 / 台湾繁体 / **日文新字**（专门解决部分日文 Unity 缺字）。
- 「词语会自动本地化」：推测为按目标地区做用词本地化（非直接可验证）。
- `generatePartialTranslations=false`、`splitText=0`、`forcedLineBreak=0`、`debounceTime=0`、`gptRealTime=0`、`translateType=1`、`translateMode=2` 等：翻译显示/流式/拆分相关开关（枚举语义未验证）。
- 自定义词热键 `customWordHotKey=Ctrl+O`、`cheatMode=2`（可能对应“查词/作弊模式”）；未见独立术语表界面证据。

### 3.3 字体与显示（「中文能不能正常显示」）

这是「翻译完成」之后最影响观感的部分，证据非常充分：

- `settings.ini`：`overrideFont=true`、`overrideFontTextMeshPro=false`、`fallbackFontTextMeshPro=true`、`overrideFontSize=`、`fontStrokeSize=6`、`unityFontType=4`、`unityCustomFontName` / `unityCustomFontSha1`、`forceUIResizing=false`、`unitySpeedTextMode=true`、`textGetterCompatibilityMode=false`、`forcedLineBreak=0`。
- 游戏内文本窗口：`unityWindowFontFamily=Microsoft YaHei`、`unityWindowFontSize=18`、`unityWindowOpacity=0.5`、`renpyWindowFontFamily=Microsoft YaHei`、`renpyWindowFontSize=18`、`renpyWindowOpacity=0.5`、`unityWindowToggleTextIsVisible=true`、`windowLocationType=2`、`windowWidth=400`、`alwaysOnTop=false`、下划线/删除线开关。
- 剪贴板/浮动弹窗：`clipBoardWindowFontSize=24`、`clipBoardWindowFontColor`、`clipBoardWindowBackgroundColor`、`clipBoardWindowBackgroundOpacity=100`、`clipBoardWindowFontStrokeColor`、`clipBoardWindowFontFamily=微软雅黑`、`Height=0`。
- 旧版注入产物 `AutoTranslator/Config.ini`：`EnableUIResizing=True`、`OverrideFont=NotoSansSC_sdf32_optimized_12k_lz4_2020`、`OverrideFontTextMeshPro=同`、`MaxCharactersPerTranslation=1000`、`MinDialogueChars=20`、`ForceSplitTextAfterCharacters=0`（当前设置 `forcedLineBreak=0`）、六套 TextFramework 全开。
- 字体资产：`trans/NotoSansSC-Bold.ttf`、`NotoSansSC-UI.ttf`（OFL 许可），`FontA–D` 4 个 29–70 MB 的预生成字体资产，以及注入时写入游戏根目录的 `NotoSansSC_sdf32_optimized_12k_lz4_2020`（29.2 MB，优化过的 12k 字符 TMP SDF 字体）。
- `UnityFix.IL2CPP.dll` 的符号（`TmpStaleSubMeshFix`、`AnyLetterVisible`、`IsShowingText`、`FixSwitches` 等）表明它还在修 TMP 残留子网格/可见性/开关等显示级 bug——不只是换字体。

### 3.4 交互 / 热键 / 语音 / 仪表盘

- **13 个可改热键**（`settings.ini`，并有「自定义热键」菜单）：锁定 `Ctrl+J`、发音 `Ctrl+K`、OCR `Ctrl+L`、自定义词 `Ctrl+O`、首条 `Ctrl+Alt+,`、末条 `Ctrl+Alt+.`、上一条 `Ctrl+,`、下一条 `Ctrl+.`、加速 `Ctrl++`、减速 `Ctrl+-`、OCR 状态 `Ctrl+P`、OCR 识别 `Ctrl+Y`、初始化 `F1`；另有 `enableShortcut=true` 总开关。
- **发音/TTS**：`voiceType=2`、`voice=zh-CN-XiaoxiaoNeural`、`voiceSpeed=+0%`、`voiceFunctionType=1`；`trans/RenpyVoiceAgent.exe`（11.3 MB）；设置里「发音功能」默认关闭、热键 `Ctrl+K`。
- **翻译仪表盘**：`dashboardWindowOpacity=1`、`showDashboardOnDrop=true`，设置里默认开启。
- **历史记录弹窗**：默认开启；对应 `injecthistory.db` 的游玩时长。
- **界面音效**：默认开启。
- **弹窗设置**：设置菜单下方露出「翻译弹窗设置…」；`windowLocationType`、`invisibleType`、`windowWidth`、`alwaysOnTop` 等。
- **菜单**：用户 / 设置 / 工具 / 信息 / 帮助（具体项未观察）。

### 3.5 OCR（详见 `ocr-parity.md`，本节只记注入侧证据）

- 7 套 PaddleOCR/RapidOCR ONNX 配置（简中 V4/V3、英、繁中、日、韩、俄），`models/configs.txt`；`trans/cmd.txt` 给了 `RapidOCR-json.exe --models ... --det ...` 的命令行样例。
- 热键 `Ctrl+L`（OCR 主热键）、`Ctrl+P`（状态）、`Ctrl+Y`（识别）；`ocrLanguage=0`、`ocrScanDelay=1`、`ocrTriggerMode=0`、`ocrShowType=0`。
- 说明 OCR 是本地多语言引擎，不依赖 Windows OCR 语言包；LinguaForge 当前只有 Windows OCR（en-US/ja/zh-Hans-CN）。

### 3.6 安装 / 维护

- 运行库齐全：x64/x86 + Mono/IL2CPP 各自整套；`doorstop_config.ini`、`winhttp.dll`、`BepInEx`、XUnity、ResourceRedirector。
- 自更新 + 从官网重新下载 + 配置文件丢失提示。
- 注入后工具自复制进游戏目录（`copySelfToGamePath=1`）→ 绿色便携、随处可用；“一键”不依赖用户安装。
- 磁盘体积很大（参考目录 710 MB / 782 文件；IL2CPP 包 `dotnet` 与 core 很重）。

---

## 4. UI 观察记录（补充文字）

1. **登录/注册窗**（打开即弹，模态）：深色渐变；「准备好开启您的旅程了吗？」「棒极了！但在那之前，您需要注册或是登录一个账号」；用户名、密码（有眼睛图标）、注册、登录；「忘记密码或是用户名？点我解决 →」。**无跳过/游客入口**。
2. 关闭登录窗（点右上角 X）后即可进入主窗口本地 UI；未登录状态下仍能看到主窗口与设置菜单。点击设置菜单项「选择翻译语言」「高级参数调整」可正常弹出；说明这些设置界面不要求登录。
3. 主窗口的拖放区就是整块欢迎语；左键点击后进入了系统文件对话框（我按了取消）。说明「点击左键选择游戏」实际触发的是系统文件选择器，会记住上次目录。
4. 菜单栏与托盘/窗口控制：右上「正在等待注入」圆点 + 最小化/关闭；无独立侧栏/页签——功能入口都收在 5 个菜单与设置子菜单里，主画面只服务「拖游戏」这一件事。

---

## 5. 差距诊断：为什么用户会觉得 LinguaForge 差距大

### 5.1 「交付结果」差距（最根本）

| 用户想要的结果 | RenpyThief 的机制 | LinguaForge v0.11 实际 |
|---|---|---|
| 把游戏变中文 | 拖 exe → 自动选引擎/运行库 → 注入 → 翻译 → 开始游戏 | 自备模型/远程 API → 测试连接 → 选目录 → 分析 → 设语言 → 勾覆盖 → 安装 → 手动启动游戏。用户必须先成为「配置工程师」 |
| 打开就是中文 | 云端默认翻译，零模型配置（登录后） | 需先启动本地 Qwen/Strata 或填远程 Key；不配就无法获得任何译文，连试玩都不行 |
| 中文能正常显示 | 默认 `overrideFont=true`、TMP 回退、UI Resize、优化 SDF 字体、防截断 | `OverrideFont=` / `OverrideFontTextMeshPro=` / `FallbackFontTextMeshPro=` 全空（`UnityInstaller.cs` 195–201 行）；无字体设置 UI；很多 TMP 游戏会缺字/裁切 |
| 重复玩仍然一键 | 游戏目录里生成 `启动游戏一键汉化工具.exe` + `renpythiefconfig.ini`；运行中应用用命名管道收指令 | 每次都要回到主窗口走流程；无 --play 参数、无快捷启动器、无「启动游戏」按钮（GameDetector 只识别 `UnityPlayer.dll`，无启动逻辑） |
| 游戏有历史、有名字、有时长 | `inject_history` 表 + 历史弹窗 + 自定义名称 + `total_play_seconds` | 仅 SQLite `translations`、`glossary` 两张表；没有 project/game 表、没有游玩时长、没有最近列表（`Stores.cs`） |
| 出问题能一键恢复 | 设置「卸载模式」→ 拖入即恢复 | 有「卸载并恢复」按钮和备份（其实更严谨），但入口藏在 Unity 页签，不能拖入恢复，非技术用户不知道 |
| 游戏其实不是 Unity | Ren'Py / RPG Maker / 通用 Hook / OCR | 选目录后直接报「没有找到 UnityPlayer.dll；这不是标准的 Unity 游戏目录」，没有下一步建议 |

### 5.2 覆盖面差距

- Ren'Py 与 RPG Maker 的「一键」难度远低于 Unity；很多日系视觉小说/同人游戏就是这两类。LinguaForge 完全不能处理，对这类用户差距是 100%。
- 大量 Unity 游戏是 IL2CPP；LinguaForge README 明确说 IL2CPP 包尚未锁定/实测（`README.md` 84–90 行）。RenpyThief 已带 BepInEx 6 + Il2CppInterop + Cpp2IL 包并默认支持。
- 「通用注入」是兜底的长尾覆盖；没有它，任何未支持引擎都会变成「无法使用」。
- 但注意：通用 Hook 词条/特殊码是高风险工程（崩溃、反作弊、原生代码），不建议在短周期复制。

### 5.3 默认值与「操作内反馈」差距

- RenpyThief 把高级选项全部藏进二级菜单且默认合理：`实时翻译优化`、`翻译仪表盘`、`历史记录弹窗`、`注入后复制快捷启动器`、`界面音效` 默认开启。
- LinguaForge 的 OCR 页签让用户编辑 6 个参数（OCR 语言、源/目标语言、浮层字号、轮询间隔、变化阈值、热键固定 Ctrl+Alt+O），Unity 页签还要手填「源语言代码/目标语言代码」；对普通玩家是认知负担。
- RenpyThief 的热键覆盖「上一条/下一条/加速/减速/发音/锁定/OCR」这一套「边玩边用」的操控；LinguaForge 只有一个固定的 OCR 热键，OCR 译文出现后无法在游戏前台操控翻页/字号/显隐。
- 仪表盘和历史把「翻译引擎在工作」变成可见反馈；LinguaForge 概览只有 3 张静态数字卡（桥接/记忆条数/当前途径），没有实时请求、缓存命中、失败与延迟。

### 5.4 显示/弹窗/语音差距

- RenpyThief 有窗口字号/字体/透明度/位置/下划线、剪贴板弹窗字号/颜色/透明度/描边/字体等一整套；LinguaForge OCR 气泡只有固定字号 + 自动翻转（`OcrWindowController`），无字体/颜色/描边/透明度/位置/锁定。
- RenpyThief 有 TTS（XiaoxiaoNeural，可换声/语速/热键）；LinguaForge 无语音。
- RenpyThief 有游戏内覆盖层与历史记录弹窗；LinguaForge 的 OCR 浮层是「选区旁气泡」，不是全屏/连续对话式覆盖层（这是 OCR 另一个 topic，见 `ocr-parity.md`）。

### 5.5 期望管理差距

- 主窗口「40 台 4090 / GPT-5 / 40 余种引擎 / 翻译一步到位」是一句完整承诺；LinguaForge README 的核心句子是「在隔离副本上验证了 Mono + 本地 Qwen」，听起来像实验性工具。
- LinguaForge 的 README 也很诚实（IL2CPP、WGC、Windows 10 等未验证），这没有错；但产品应先让用户拿到一个**成功结果**，再谈边界。

### 5.6 必须保住的差异化（不要为了对标丢掉）

- 本地优先：不强制注册、不把游戏文本发到第三方云；API Key 用 DPAPI；桥只监听回环。
- 可编辑：翻译记忆人工优先、术语表、修改后清 XUnity 自动缓存（RenpyThief 的 `_RenpyThiefTranslations.txt` 是 13.5 MB 不透明单行加密/混淆格式，用户不可编辑）。
- 可审计/可回滚：安装前备份、SHA-256 清单、卸载恢复并保留用户改动；这是 RenpyThief 的「卸载模式」做不到的细度。
- 可换提供方：OpenAI 兼容（本机/远程）、LibreTranslate，无强制计费。
- 这些优势是「底气」，但需要先被「一键可用」的入口带出来。

---

## 6. LinguaForge v0.11 事实基线（用于对表）

- 6 个页签：概览、翻译途径、翻译记忆、术语表、Unity 注入、OCR 实时翻译（`MainWindow.xaml` 32/75/142/188/242/285 行）。
- 翻译途径：OpenAI 兼容 / LibreTranslate 档案、DPAPI Key、测试当前输入；默认 `local-qwen`（127.0.0.1:8080）与远程示例（`Models.cs`）。
- 翻译记忆/术语表：SQLite（表 `translations`、`glossary`）；人工译文优先；术语掩码；清理 XUnity 自动缓存。
- Unity 注入：`GameDetector.Detect` 要求存在 `UnityPlayer.dll`；检测 Mono/IL2CPP、x64/x86、Unity 版本；只生成 `InstallRecord` 到内存/注册表（`GameDetection.cs`、`UnityInstaller.cs`）；`UninstallAsync` 按清单恢复。
- Unity 运行库：Mono-x64/Mono-x86 已验证；IL2CPP 未锁定（README 84–90 行）。
- 安装配置：`OverrideFont=` 等三行为空（`UnityInstaller.cs` 195–201 行）；未设置 `EnableUIResizing` 等 TMP/UI 字段。
- OCR：Windows OCR（en-US/ja/zh-Hans-CN），固定热键 `Ctrl+Alt+O`（`MainWindow.xaml.cs` 24/46 行），`OcrFontSize/OcrPollIntervalMs/OcrChangeThreshold/OcrLanguage` 存 `AppSettings`；无自定义热键、无弹窗样式全集、无多 OCR 引擎。
- 生命周期：主窗口最小化到托盘（双击恢复），`Ctrl+Alt+O` 在游戏前台可开 OCR，但不会启动游戏、无 --play、无单实例管道。
- 统计/历史：没有 game/project 表；`InstalledFile/InstallRecord` 已有，但只做安装恢复用；没有游玩时长、最近注入、自定义别名。

---

## 7. 短周期高价值差距：8 条按 ROI 排序的建议

> 规模估计按本仓库现有 WPF + Core 结构，含基本测试与回归，不含大范围改版。P0 = 建议本迭代做；P1 = 下一迭代做。
> 与 [architecture-audit-v0.12.md](architecture-audit-v0.12.md) 的「项目中心的工作台」方向一致：P0-1/P0-2 应落在其 Project/游戏库契约上；OCR/浮层样式与 P1-5 的重叠部分以 [ocr-parity.md](ocr-parity.md) 的验收条目为准，避免两处各写一套。

### P0-1　把「首页」改成游戏优先：拖放 exe + 游戏库（Project）
- **差距**：RenpyThief 的首页只有一个动作「将游戏拖动至此」；LinguaForge 首页是静态状态卡 + 引导文字，真正操作分散在页签。
- **最小实现**：`MainWindow` 默认页签换成「游戏」：一块拖放区（接受 `.exe`，从 exe 反推目录→`GameDetector.Detect`→展示分析卡），下方是**最近游戏卡**（别名、路径、引擎、上次汉化、游玩时长、状态）。持久化一个新 `projects` 表（`id, alias, game_dir, exe_path, engine, backend, arch, source_lang, target_lang, installed_at, last_injected_at, total_play_seconds, last_result`）；兼容已有 `InstallRecord`。
- **验收**：拖入一个 Unity exe → 1 屏内看到引擎/位数/运行库状态 → 点一次「汉化并开始」→ 游戏以中文启动；重启应用后卡片仍在；等待注入状态（不是立即成功）有明确进度文案；失败时给出「缺少什么/下一步」。
- **规模**：M（1–2 天）。**ROI：最高**（让其余能力的价值被看见）。*（参考：`MainWindow.xaml` 32–73 行现状、`GameDetection.cs` 的 `TryDetect`、`injecthistory.db` 字段）*

### P0-2　一键重复进入：启动游戏 + 快捷启动器 + 单实例命令
- **差距**：RenpyThief 装完会在游戏目录写 `启动游戏一键汉化工具.exe` 和 `renpythiefconfig.ini`，以后双击即自动注入；LinguaForge 无任何启动入口。
- **最小实现**：Core 增 `LaunchGameAsync(projectId)`（`Process.Start` 游戏 exe；先确认桥已起、端口/token 有效；监控进程启动/退出以累计 `total_play_seconds`）；主窗口「汉化并开始」与项目卡片「再次游玩」。新增 CLI `LinguaForge.exe --play <projectId|exe路径>`；用单实例互斥/命名管道（照 `\\.\pipe\RenpyThiefCommand` 的思路）把「play」转给正在运行的实例。安装完成页提供「创建游戏目录快捷启动器」（`.lnk` 或轻量由 `--play` 启动的 launcher）。
- **验收**：装完后，在游戏目录双击快捷方式 → 桥 ready → 游戏启动 → 出现译文，无需要打开主窗口；LinguaForge 已运行时再次双击 → 由管道转发，不产生双实例/双桥冲突；游玩时长在进程退出后 +N 秒。
- **规模**：M（1–2 天）。**ROI：极高**（这是「一键汉化」的命门）。

### P0-3　缺字 / 排版修复：字体覆盖 + TMP 回退 + UI Resize
- **差距**：RenpyThief 默认字体覆盖、优化 SDF 字体、UI Resize 与 TMP 修复；LinguaForge 的 `OverrideFont/OverrideFontTextMeshPro/FallbackFontTextMeshPro` 全空，也无 UI。中文「能译出来但显示 tofu/被裁切」是最直接的体验落差。
- **最小实现**：Unity 页签新增「中文显示（缺字修复）」区块：`启用字体覆盖`、`TMP 字体/回退字体`（默认选随包 Noto Sans SC）、`覆盖字号`、`启用 UI 自适应`（`EnableUIResizing`）、`强制换行/行宽`；把对应键写进 `AutoTranslatorConfig.ini` 并在卸载时清掉；`GameInfo`/安装记录保存所选字体；内置 OFL 的 `NotoSansSC-Bold.ttf`/`NotoSansSC-UI.ttf`（体积 ~20 MB，注意发布包大小）或按需生成的字库资产。若时间紧，至少先把 `OverrideFont`, `OverrideFontTextMeshPro`, `FallbackFontTextMeshPro`, `OverrideFontSize`, `EnableUIResizing` 接到 UI 并默认填好，再补资产优化。
- **验收**：TMP/UGUI 各一个日文样本游戏在默认设置下中文无方块/无溢出；切换「关闭字体覆盖」可复现对照；卸载后配置与字体不残留；现有 34 项测试 + 新配置键测试通过。
- **规模**：M（2–3 天，字体 SDF 资产处理是主要不确定性）。**ROI：高**（把「汉化完成」升级为「可读」）。

### P0-4　零配置预检与语言默认值：让用户只做「选语言」这一个决定
- **差距**：RenpyThief 登录即用默认云端 + 「自动检测」源语言 + 简中/香港繁体/台湾繁体/日文新字；LinguaForge 要用户自己启动模型、填 URL/模型名/Key、测试连接，再填 `ja`/`zh-CN` 代码。
- **最小实现（不引入云服务）**：
  - 「翻译路线体检」卡片：启动时并行探测常见本机 OpenAI 兼容端点（如 8080/11434/1234，以配置为准）→ 可用则一键设为当前；不可用则显示「未启动本地模型 → 用远程 API / 启动说明」；**不要**让用户自己去猜 URL。
  - 源语言默认「自动检测」（能检测的用脚本/字符范围判断，或至少给「日文/英文/中文」三选一的聪明默认）；目标语言提供 简体中文 / 香港繁体 / 台湾繁体 三档（`zh-CN` / `zh-HK` / `zh-TW`），默认简中。避免裸露 BCP-47 代码输入。
  - 首次使用 3 步向导：①选翻译途径（探测结果 + 测试）→②选游戏→③开始；每步只有一个主按钮，失败时给「复制错误/重试/换路线」。
  - 批量/预翻译：在安装完成页可选「先翻译菜单与常见文本」（若当前提供方可批量）——可按需延后。
- **验收**：新机器上用户无需读 README 即可完成：打开 → 向导/首页 → 看到「翻译途径：已就绪」→ 拖游戏 → 中文。任何一步失败都有可操作提示；不会出现无解释的红色异常。
- **规模**：M（1.5–2.5 天）。**ROI：高**（不花云的钱，拿到「默认就行」的感觉）。

### P1-5　自定义热键中心 + 浮层样式/显隐快速控制
- **差距**：RenpyThief 有 13 个可改热键、窗口字体/透明度/位置/描边定制；LinguaForge 只有硬编码 `Ctrl+Alt+O` 与字号。
- **最小实现**：把 `OcrHotkey` 与新增动作（开始/停止 OCR、隐藏/显示浮层、字号 ±、重新识别、锁定当前句）存进 `AppSettings`，做一个小型热键设置列表（录制按钮 + 冲突检测 + 恢复默认）；用现有 `RegisterHotKey` 统管。浮层至少加：字号、字体（默认微软雅黑）、文字颜色、背景色/透明度、描边、固定位置/跟随。可参照 `settings.ini` 的 `clipBoardWindow*`/`unityWindow*` 键名映射到 WPF 属性。
- **验收**：改一个热键 → 重启后仍生效 → 在游戏前台按新键能启停 OCR；隐藏/显示浮层不结束会话；样式更改下一次选区生效并持久化。
- **规模**：S–M（1 天）。**ROI：中高**（「边玩边用」的体感）；与 `ocr-parity.md` 的浮层样式项可合并实施。

### P1-6　翻译仪表盘 + 注入历史/统计
- **差距**：RenpyThief 默认开启「翻译仪表盘」「历史记录弹窗」，SQLite 记游戏/时长/别名；LinguaForge 概览只有静态 3 张卡，无请求统计、无历史列表。
- **最小实现**：在 `LocalBridge`/`TranslationCoordinator` 加只读计数器（请求数、缓存命中、提供方调用、失败数、平均延迟、最近错误、当前会话/累计）；概览页实时显示「本次汉化：已译 N 条，缓存命中 M，失败 K」；游戏库卡片直接复用（P0-1）。若要「仪表盘」窗口：托盘菜单/热键打开一个小型半透明置顶窗，显示最近译文与数字。
- **验收**：运行游戏 1 分钟后数字非零且与 SQLite/日志一致；重启后累计保留；提供方失败时可看到计数与最后错误（不含 Key）。
- **规模**：S–M（1 天）。**ROI：中高**（可见性/信任感，且是后续调优的数据来源）。

### P1-7　卸载模式：拖入即恢复 + 项目卡一键恢复
- **差距**：RenpyThief 把「卸载模式」做成设置项，拖入游戏即可恢复；LinguaForge 已有更严谨的备份/恢复（`UninstallAsync`），但只在 Unity 页签按钮里且要求当前选择目录。
- **最小实现**：复用现有 `InstallRegistry`：首页/设置提供「卸载/恢复模式」拖放区，拖入 exe → 查安装记录 → 展示「将删除 N 个新增文件、将恢复 M 个备份、保留译文/记忆」清单 → 二次确认 → 调用现有 `UninstallAsync`；项目卡上同样给「恢复原状」。拖入未安装记录的游戏给明确提示。
- **验收**：对一个测试 Unity 副本安装→改动→拖入恢复；备份文件回到原哈希、新增文件清除、用户译文仍存在；误拖只弹清单不操作。**（现有备份/恢复逻辑已具备，主要是入口与确认体验；不得弱化哈希校验）**
- **规模**：S（0.5–1 天）。**ROI：中高**（可逆性让用户敢试）。

### P1-8　非 Unity 兜底：明确识别 + 一键转 OCR/剪贴板工作流（不硬做通用注入）
- **差距**：RenpyThief 有 Ren'Py/RPG Maker 原生 Hook 与通用 Hook；LinguaForge 遇到非 Unity 只会报错。
- **最小实现（短周期）**：`GameDetector` 增加轻量引擎嗅探（Ren'Py 的 `renpy/` 或 `*.rpa`；RPG Maker 的 `RGSS*.dll`/`Game.rgss*`；Electron 的 `resources/app.asar` 等）→ 若为非 Unity：**不承诺注入**，显示「检测到 Ren'Py/未知引擎 → 可用 OCR 实时翻译（推荐）／查看支持路线」按钮，一键把该游戏登记为 OCR 项目并进入选窗/框选流程；后续再单独排期 Ren'Py 原生注入 spike。另可加一个「剪贴板翻译」轻量模式（复制即译的置顶小窗，`Ctrl+C` 后显示译文，`clipBoardWindow*` 类设置可复用）作为所有引擎的通用兜底。
- **验收**：选 Ren'Py 目录不再报 Unity 错误，而是给出可点击下一步；OCR 项目可从该引导直接启动；不会误把非 Unity 目录写入 Unity 运行库。
- **规模**：S（识别+引导 0.5 天）；剪贴板小窗另计 S–M。**ROI：中**（守住长尾体验，避免「非 Unity 直接死路」；但不要在本周期承诺通用 H-code）。

### 明确不建议在短周期做

- **自建云端翻译集群 / 强制账号**：不可行，也违背产品定位；用「预检 + 默认可用路线」换取同等体感的 80%。
- **完整通用 H-code 注入器（Textractor 级别）**：投入大、崩溃/反作弊风险高、测试成本不可控；P1-8 的 OCR/剪贴板兜底性价比更高。
- **自研逐字级流式翻译**：RenpyThief 的 `gptRealTime` 是锦上添花；先把启动、字体、默认值、重复进入做顺。
- **照抄 `_RenpyThiefTranslations.txt` 的不透明缓存**：LinguaForge 的 SQLite 可编辑记忆是优势，不要退化成二进制。

---

## 8. 一页式对标矩阵（检查清单）

| 体验要素 | RenpyThief（证据） | LinguaForge v0.11 | 本周期目标 | 建议 |
|---|---|---|---|---|
| 首页主操作 | 拖 exe/点选/右键历史（00） | 静态概览+指引 | 拖放首页+游戏库 | P0-1 |
| 首次配置负担 | 登录→拖→玩（云默认） | 模型/Key→测试→选目录→分析→安装→手动启动 | 3 步向导+预检 | P0-4 |
| 引擎覆盖 | Ren'Py、RPG Maker、Unity Mono/IL2CPP、通用 Hook | Unity（Mono 已验证） | 诚实标注 + 非 Unity 转 OCR | P1-8 |
| 安装后启动 | 自动；快捷启动器+管道（Launcher 字符串） | 无 | `--play` + 快捷启动器 | P0-2 |
| 中文显示 | 字体覆盖/TMP/UI Resize/优化 SDF | 配置键为空，无 UI | 字体与排版区块 | P0-3 |
| 再次进入 | 游戏目录 `启动游戏一键汉化工具.exe` | 手动重走 | 一键复入 | P0-2 |
| 热键 | 13 个可改热键 | 1 个固定 Ctrl+Alt+O | 热键中心 | P1-5 |
| 浮层样式 | 字体/色/透明度/描边/位置 | 字号+翻转 | 核心样式+显隐热键 | P1-5 |
| 历史/时长/别名 | inject_history + 历史弹窗 | 无 | 游戏库字段 | P0-1/P1-6 |
| 仪表盘 | 默认开（设置） | 静态卡片 | 实时计数器 | P1-6 |
| 卸载模式 | 拖入恢复 | 有按钮+备份/哈希清单 | 拖入即恢复 | P1-7 |
| 语音/TTS | Edge 语音 + 热键 + 独立 exe | 无 | 排队 | P1 之后 |
| OCR 语言 | 7 套 PaddleOCR/RapidOCR 本地模型 | Windows OCR 3 语种 | 见 `ocr-parity.md` | 由 OCR 专题排期 |
| 翻译记忆可编辑 | 不透明（13.5 MB 单行二进制） | SQLite 可编辑/术语表 | **保持优势** | — |
| 可审计/回滚 | 卸载模式（细节未知） | 备份+哈希+卸载恢复 | **保持优势** | — |

---

## 9. 限制与不确定性

- **账号与付费是未验证区**：未注册/登录（这是正确的安全边界）；因此没有看到登录后的主界面差异、云翻译的响应/质量/延迟、剩余额度、计费、模型选择、并发限制。主窗口口号「40 台 4090」「GPT-5」来自其 UI，未独立验证。
- **动态流程未实测**：未注入任何游戏；「正在等待注入」、自动延迟 3 秒、字体覆盖实际生效、TTS、OCR 快捷键、历史弹窗、翻译仪表盘、卸载模式均只从设置/字符串/旧版产物推断，没有 7.0.5 的实机行为录屏。旧版产物（6.7.8）的 AutoTranslator Config 与 7.0.5 当前 settings.ini 有差异（例如 `overrideFontTextMeshPro`、`unityInitMode`）；文中已分别注明来源。
- **`RenpyThief.exe` 有保护壳**：无法从静态导出完整文案与菜单；「用户/工具/信息/帮助」「翻译弹窗设置」等菜单项内容未知。`settings.ini` 中 `translateType/translateMode/invisibleType/windowLocationType/voiceType/cheatMode` 的枚举含义未验证，未在结论中使用。
- **部分引擎支持为间接证据**：Ren'Py/RPG Maker 来自 hook DLL 与旧版/文件名；通用 Hook 的「40 余种」来自 `texthook.dll` 里的 Textractor 引擎表；没有逐个引擎的实机结果，不能作为可验收的承诺。
- **`_RenpyThiefTranslations.txt`**：仅确认 13.5 MB 单行、含 `[RENPYTHIEF]` 标记、不可读；未尝试解密。
- **UI 观察有限**：只对副本操作了 4 个界面（主窗、设置菜单、语言、高级参数）与 1 个文件对话框；无 CUA 应用授权（子代理无法获取审批），用 windows MCP 截图 + 坐标点击完成；截图取窗口区域并按窗口裁切，不含桌面其他内容；没有保存登录窗截图（只留文字描述）。截图分辨率来自工具降采样（约 0.75×），但文字可读。
- **调研过程未污染原件**：观察前后的原 `settings.ini`（SHA-256 `F643DC…6C8D`）、`injecthistory.db`（`F76510…80274`）、`hwid`（`CBF934…0D02D6`）哈希一致；`settings.ini` mtime 未变；副本仅 `openCount` 9→10；注册表未新增 RenpyThief 键。临时副本位于 `%TEMP%\rt-ui-copy`，为本任务自建，不属于仓库交付物。
- **规模估计只是排序用**：不是承诺工期；实现前需要和 `architecture-audit-v0.12.md` 的模块边界对齐（尤其是 Game/Project 数据层与 `MainWindow` 的解耦）。

---

### 附：证据速查

- 参考根目录：`Y:\游戏一键汉化工具\游戏一键汉化工具`（`RenpyThief.exe` 7.0.5；`settings.ini`；`userdata\injecthistory.db`；`injector\`；`injectors\`；`texthook.dll`；`trans\`；`models\`；`trans\launcher\`）。
- 旧注入产物：`Y:\Trash\A880444\A880444\aaa`（Unity；`AutoTranslator\Config.ini`、`_RenpyThiefTranslations.txt`、`renpythiefconfig.ini`、`游戏一键汉化工具\settings.ini` 6.7.8）；`Y:\Trash\C366222\C366222\さよなら魔法少女`（Electron；`启动游戏一键汉化工具.exe`、`renpythiefconfig.ini`）。
- LinguaForge 对照：`README.md`、`CHANGELOG.md`、`src/LinguaForge.App/MainWindow.xaml`（32/75/142/188/242/285 行）、`MainWindow.xaml.cs`（24/46/114–116/500/526 行）、`src/LinguaForge.Core/GameDetection.cs`、`UnityInstaller.cs`（195–201 行）、`Models.cs`、`Stores.cs`。
