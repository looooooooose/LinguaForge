# Changelog

## v0.15.0 — 2026-12-22

首个正式打包的增量翻译记忆版。由 v0.12 开发工作树累积并统一编号为 v0.15.0（v0.12.0 未单独发版）：以 RenpyThief（注入交付）和 LunaTranslator（OCR 工作台）为对标，内置 Mono 与实验性 IL2CPP x64/x86 运行库，并新增每游戏可携带翻译档与安全前缀增量翻译。便携包 `LinguaForge-0.15.0-win-x64.zip` 为 framework-dependent，需 .NET 9 Desktop Runtime。

### 新增

- 游戏优先工作台首页：拖放 exe/文件夹、fresh 分析卡、一次点击「一键汉化并启动」、最近游戏卡（再次启动、改名、恢复原状、移除、游玩时长累计）。
- `GameWorkflowService` / `GameLibraryStore`：识别不支持的引擎并引导 OCR，不写其目录；持久化游戏库。
- OCR 结构化行框、原地逐块译文覆盖（字号自适应/换行扩卡/字体与背景透明度）；保留气泡为默认。
- 单次 OCR：自由屏幕框选 → 一次识别翻译 → 原地卡片；再次 OCR 复用上次选区；`Ctrl+Alt+Shift+O`。
- `OcrTextDifferenceThreshold` 文本差去重；空白帧清基线修复；显示设置 UI。
- Unity 安装/更新事务化 staging→校验→替换→失败回滚及崩溃 journal 恢复；卸载保留用户改动，不再被旧备份覆盖。
- Provider 错误统一分类（timeout/network/HTTP/parse/batch limit → 502），HTTP 连接复用，批量回退预算；术语掩码不破坏结构占位符。
- 每游戏可携带增量翻译记忆（`游戏目录\LinguaForge\memory\<from>-to-<to>.jsonl`）：安全句末前缀复用，只把新增片段送翻译；Unit 与派生 View 结构、稳定 `project.json`、原子写/坏行备份、旧 SQLite 记忆迁移、single-flight 与迟到/取消清理。记忆页新增开关（默认只送新增，可选带上句作参考）、文件信息、人工编辑/删除/清自动/术语失效同步；卸载保留翻译档。
- 内置实验性 IL2CPP x64/x86 兼容运行库（BepInEx 6.0.0-dev + XUnity.AutoTranslator 5.6.1 + ResourceRedirector 2.1.0）；Mono 仍为官方 BepInEx 5.4.23.6 + XUnity 5.6.4 + ResourceRedirector 2.1.0。IL2CPP 已在一个 Unity 2019.4.40f1 x86 游戏上实机加载并产出真实翻译缓存，非全部版本保证。

### 调研与验证

- 新增 `docs/ARCHITECTURE-v0.12.md` 与 `docs/research/`（注入对标、OCR 对标、架构审计原始证据）。
- 自动化测试增至 155 项；覆盖每游戏增量记忆/上下文开关/single-flight/旧记忆迁移、安装失败回滚/更新保旧版/崩溃恢复、游戏工作流、OCR 行框布局/文本差/自捕获、提供方错误/资源复用/占位符。

### 仍受限 / 本轮未完成

- 原生 Ren'Py/RPG Maker 注入、通用 H-code 仍不在本轮实现；非 Unity 只识别并引导 OCR。IL2CPP 仅提供实验性兼容运行库，仍可能有 hook 警告或版本不兼容。
- 原地 OCR/单次 OCR 的代码与纯逻辑/运行时探针、UI 冒烟已做，完整真实游戏多轮 GUI 实机尚未覆盖；无旋转 quad、无多区域/历史面板。
- WGC/GPU 独占全屏、真实多屏混合 DPI、Win10、代码签名/MSI 仍未完成。
- `--play`/单实例管道/游戏目录快捷启动器尚未实现；本轮的一键是 LinguaForge 内点击安装并启动。

## v0.11.0 — 2026-12-22

首个公开发布的 LinguaForge Windows x64 便携版本。整合之前 v0.1 基础架构与 v0.2 实机验证增量，并将版本号统一为 0.11.0。

### 新增与验证

- Mono/IL2CPP 检测、BepInEx 5.4.23.6、XUnity.AutoTranslator 5.6.4 与 ResourceRedirector 2.1.0 的官方运行库同步、SHA-256 锁定和离线缓存组装。
- 在隔离的 Unity 2021.3.45f2 Mono 游戏副本上完成注入和真实 Qwen4 35B 翻译（带明确的环境边缘说明）。
- XUnity 5.6.4 `CustomTranslate` GET 单条 UTF-8 纯文本端点；保留批量 POST 兼容接口。
- 本地/OpenAI 兼容提供方、真实 Qwen 服务、游戏菜单歧义提示词约束与人工译文保护。
- Windows OCR 框选、浮层、窗口跟随、最小化暂停、底边翻转、工作区水平夹取、全局热键、托盘常驻及会话重试/旧结果隔离。
- OCR 设置界面；Windows OCR 可用语言状态；英文、清晰日文实测与日文标点空格归一。
- 34 项 xUnit 自动化测试；未签名的框架依赖发布脚本 `scripts/build-release.ps1`。

### 已知限制

- 仅实机验证 Mono；IL2CPP 需按 Unity 版本补充匹配的 BepInEx 6 interop 及实机验证。
- 截屏仍为 GDI BitBlt，WGC/GPU 独占全屏未实现。
- 混合 DPI、多显示器、Windows 10 只有纯几何测试，无硬件实测。
- 发布包未代码签名，没有 MSI 安装器；目标机需 .NET 9 Desktop Runtime。
