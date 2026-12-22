# LinguaForge v0.12 架构：游戏优先的双工作台

日期：2026-12-22
基线：`d648b3b`（v0.11.0）
对标输入：[注入翻译调研](research/injection-parity.md)、[OCR 调研](research/ocr-parity.md)、[架构审计](research/architecture-audit-v0.12.md)

## 1. 产品判断

v0.11 的问题不是缺少底层能力，而是**把底层能力暴露成了六个通用工具页**。用户必须知道
提供方、语言代码、运行库、选区、轮询阈值这些内部概念，却看不到最小的一步：“我的游戏在哪里，
点哪里可以开始玩中文版”。

RenpyThief 的强项是**交付路径**：拖入游戏 → 自动识别 → 安装/注入 → 启动 → 在游戏内看到中文；
下一次从快捷方式直接回来。LunaTranslator 的强项是**活的 OCR 工作面**：框完即译、译文覆盖原文、
可选样式、可选引擎、可重看/再次识别/选择文本。

因此 v0.12 不再添加第七个工具页，而是把产品组织成两条完整路线：

1. **游戏汉化工作台**（首页）：拖入 exe / 文件夹，看到一个“能做什么”的检查结论，一次主按钮完成
   安装并启动；近期游戏卡片负责下一次一键复入和恢复原状。
2. **实时 OCR 工作台**：保留 v0.11 的稳定气泡，新增逐行原地覆盖和即时单次 OCR，让 OCR 与译文
   能在游戏画面上长期使用。界面参数是可理解的“显示方式 / 字号 / 字体 / 透明度”，而不是内部实现。

两条路线共享同一个翻译核心（提供方、提示词、术语、翻译记忆、失败重试），但各自有独立的
编排状态机；不再把一个页面的语言、临时路径或控件值泄露给另一个页面。

## 2. 既有底座与不能破坏的约束

- WPF + .NET 9 + SQLite 已能编译、测试、发布；v0.12 不引入新 UI 框架、不新增 NuGet 包。
- `Core` 不引用 WPF；纯几何、文本保护、提供方解析、安装器的事务可以无界面测试。
- XUnity 5.6.4 的 GET v1 协议、旧 POST 批量接口、`settings.json` 与既有 SQLite 数据必须继续工作。
- 只在被用户明确选中的游戏副本上写运行库；对已有加载器/被用户改过的文件不能静默覆盖。
- 模型/API Key 留在本机，不上传源代码或用户数据到本项目服务器。
- 不复制参考工具的 GPL 源码、专有二进制或账号/硬件 ID 设计；只借鉴公开可见的能力与交互。

## 3. 目标分层（方向：App → Core 用例 → 端口/适配器）

```text
                         LinguaForge.App (WPF shell)
        ┌───────────────────────────────┴─────────────────────────────┐
        │ 游戏工作台页                    实时 OCR 工作台                │
        │ 拖放/检查结论/一键汉化并启动     窗口/选区/原地逐块覆盖/单次    │
        │ 最近游戏卡片/恢复原状            样式与结果预览               │
        └───────────────┬─────────────────────────────┬───────────────┘
                        │                             │
             LinguaForge.Core / 用例层        OcrWindowController / 平台适配
      ┌─────────────────┼──────────────────────┬──────────────────────┐
      │ GameWorkflowService                    │ TranslationCoordinator│
      │   Inspect → Install → Launch → Track  │ 术语/占位符/记忆/重试 │
      │ GameLibraryStore (games.json)          │ LocalBridge (Kestrel) │
      └──────┬──────────────┬──────────────────┴──────┬────────────────┘
             │              │                         │
       GameDetector   UnityInstaller             ProviderRouter
       (引擎识别)     (事务化文件安装)       OpenAI兼容 / LibreTranslate
             │              │                         │
        UnityPlayer    BepInEx+XUnity           外部模型服务/本地 Qwen

横切：SettingsStore（持久配置）、TranslationStore+GlossaryStore（SQLite）、
      InstallRegistry（已安装清单）、JsonFile（原子写）、Security（DPAPI/哈希）。
```

### 3.1 游戏路线：把“一键”做成用例，而不是把按钮堆在 code-behind

`GameWorkflowService`（v0.12 新增）拥有流程策略，`MainWindow` 只收集输入、显示状态：

- `Inspect(path)`：接受 exe 或目录；fresh 检测，返回 Unity 版本 / backend / 架构 / runtime pack 是否
  齐全 / 是否已有 loader，以及面向用户的下一条指引。对 Ren'Py、RPG Maker、Electron、未知目录
  给出明确识别和 OCR 兜底建议，**绝不写入这些目录**。
- `InstallAsync(path, source, target, allowExistingLoader, …)`：不信任旧表单的 `_gameInfo`；
  点击时重新 Inspect，pack 不齐不安装；底层 `UnityInstaller` 负责备份、哈希、失败回滚和 registry。
- `LaunchAsync(project)`：以游戏目录为工作目录启动真正的 exe；启动后在后台等待退出并累计游玩时长。
- `UninstallAsync`：复用带校验的卸载/恢复，更新项目卡状态。
- `GameLibraryStore`：用户工作记录（名称、目录、exe、引擎/架构、语言对、安装/启动时间、游玩时长），
  JSON 原子写入；与完整安装清单 `installs.json` 分开，清单是安全事实，库卡是体验视图。

### 3.2 OCR 路线：把一帧 OCR 当成结构化事件

```text
屏幕/窗口区域
   │ GDI BitBlt（当前；接口可替换）
   ▼
CapturedFrame ──► OcrService.RecognizeDetailedAsync
                    ├─ 归一化全文（兼容）
                    └─ 行/块文字 + 边界框（可原地排版）
   ▼
OcrWindowController（会话快照、窗口跟随、变化去抖、取消隔离）
   ├─ bubble   ：选区旁单个译文气泡（v0.11，默认，不回归）
   └─ inplace  ：每个 OCR 行框内画译文卡片，字号适配、可配字体与背景透明度
   ▼
TranslationCoordinator（批量送译、记忆、术语、重试）
   ▼
OcrOverlayWindow（透明置顶、点击穿透、不捕获自身）
```

后续可替换的端口（本轮先不写空接口）：

- `ICaptureSource`：GDI → WGC/DXGI；
- `IOcrRecognizer`：Windows OCR → RapidOCR/Paddle 等；
- `IOverlayPresenter`：气泡/原地卡 → 悬浮主窗、多区域；渲染与 OCR 控制器解耦；
- `OcrSessionOptions` 会话开始时快照，后台不再边读活表单边变行为。

### 3.3 翻译与数据底座（并行加固）

- 对外协议保持：`GET /api/xunity/{projectId}/translate/v1/{token}` 返回纯文本；
  `POST /api/xunity/{projectId}/translate` 返回 `{data:{translations}}`。
- 提供方调用统一异常语义：超时/网络/解析错误包装成可控的提供方错误，桥返回 502 + 可读信息；
  调用方取消不算内部错误。共享 HttpClient/handler，避免每次请求重建连接。
- 文本保护先保护结构占位符，再做术语掩码，防止术语值污染模板槽位。
- 安装/卸载事务：先 staging/备份并记录，失败按日志逆向回滚；用户改过的文件保留，
  不用旧备份覆盖；安装成功才更新 registry。
- 后续数据迁移主线：引入项目作用域（TM/术语的 project_id、稳定 id），先 SQLite `user_version`
  迁移再使用，保留 v0.11 行。

## 4. 本轮落地的“垂直切片”与后续路线

### 本轮已实现（v0.12.0）

- 新 `GameWorkflowService` / `GameLibraryStore` / `AppServices.Workflow` 集成；游戏优先拖放首页、
  分析卡、一键「汉化并启动」、最近游戏卡片（启动/恢复/移除），修 fresh inspect 与覆盖确认。
- `UnityInstaller` 的 F-01/F-02 修复：保留用户改动、失败回滚/原安装不丢。
- OCR：保留默认 bubble，新增结构化行框、原地逐块覆盖与即框即译（单次 OCR/再次 OCR 与
  `Ctrl+Alt+Shift+O`）；增加字体/颜色/透明度/字号适配、文字差阈值与自捕获排除。
- Provider 管线：异常归类、连接复用、术语结构占位符保护。
- 三份对标研究、缺陷/验收清单与测试沉淀到 `docs/research/`；测试从 34 增至 125（随后增量翻译记忆新增 30 条至 155），Release
  构建 0 警告 0 错误；保留 CI 构建+测试。

### 下一阶段（按用户试用反馈）

1. **P0 UI 接入**：首页调用单次 OCR API、全局热键、检查结果空状态/进度/错误恢复。
2. **一键复入闭环**：`--play <id|exe>`、单实例命名管道、游戏目录快捷启动器、桥就绪后启动。
3. **中文可读性**：字体覆盖/TMP 回退/UI resize 配置与随包 OFL 字体；在 Mono 副本实测缺字和溢出。
4. **OCR 交互广度**：拖移/8 向缩放/右键菜单/隐藏边框/多区域；三模式触发与 Levenshtein 文本差；
   可复制历史面板、OCR 引擎抽象 + 第二离线引擎。
5. **引擎广度**：Ren'Py/RPG Maker 专用路径（先明确实验边界或复用公开钩子）；不做通用 H-code 注入器。
6. **工程化**：设置快照、项目表/SQLite 迁移、批量 TM 查询与写入、诊断日志与导出、签名与 MSI。

## 5. 安全与验收边界

- 注入测试只用隔离游戏副本；不在在线服务游戏/反作弊环境测试。参考工具只读，不在原目录写配置。
- 游戏目录无 `UnityPlayer.dll` → 只识别、不写；没有运行库 → 明确提示，不产生半成品。
- 覆盖已有 loader 必须用户明确确认；卸载保留用户改动；失败回滚可验证。
- OCR 原地模式必须保持鼠标穿透、自身不入画面、最小化跟随；bubble 默认不回归。
- 版本升级/推送前：锁定 restore、Release build 0 warning/0 error、测试通过、启动 health 200。

## 6. 本次研究方法与边界

- `docs/research/` 的三份文档来自并行子智能体的只读调研/审计：RenpyThief 来自 `%TEMP%` 副本的
  窗口截图/点击与静态配置；LunaTranslator 来自本机安装的源码/配置阅读（示意图非截图，不复制 GPL 代码）。
- 参考工具由于登录、保护壳、环境限制未覆盖全部行为；具体证据强度见各自文档的“限制/不确定性”。
- 本文件写的是架构方向与本轮实际切片；未在“本轮”列出的功能不要视为已经完成。
