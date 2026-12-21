# Unity 游戏汉化软件 — 软件实现说明文档

- 版本：v0.1（设计基线）
- 日期：2026-12-20
- 状态：设计基线 v0.1；**实现状态、实测证据与边界见根目录 `README.md`**
- 工作名：`LinguaForge`（正式名字待定）
- 配套文档：[可行性文档](./Unity游戏汉化软件-可行性文档.md)、[RenpyThief 只读分析](./REA-游戏一键汉化工具-初步分析.md)

> 实现校正（2026-12-21，后续实测）：官方 XUnity.AutoTranslator **5.6.4** 的 `CustomTranslate.dll` 只有 `CustomTranslateEndpoint`（`CustomTranslate`，GET、单条、响应纯文本），没有旧版 `CustomTranslateV2`。实际安装器已改用 `[Custom] Url=http://127.0.0.1:<port>/api/xunity/<projectId>/translate/v1/<token>`；桥同时保留旧版 POST 批量路由作为兼容/测试接口。Mono-x64/x86 runtime packs 已按官方摘要固定并实测；IL2CPP 尚未锁定。本文以下 5.1/5.3 的 `CustomTranslateV2` 批量合同是旧版兼容设计，不是当前生成的 XUnity 配置。

## 1. 目标与边界

### 1.1 产品目标

做一个 Windows 桌面汉化工具：

1. 用户选中 Unity 游戏目录，自动识别 Mono/IL2CPP 与 x86/x64；在备份后安装开源翻译运行时。
2. 游戏启动后，运行时文本组件里的原文自动送入自研本地桥接服务；译文回填到游戏 UI，尽量像原生中文版。
3. 翻译途径可选、可添加多个配置：本机 OpenAI 兼容模型、远程 OpenAI 兼容 API（DeepSeek/OpenAI 等）、LibreTranslate 等。
4. 翻译记忆持久保存；同游戏下次启动仍能命中，不重复调用模型。人工改译优先级最高。
5. 用户可维护术语表，术语在新翻译请求中生效，不把词条译法交给模型自由发挥。
6. OCR：在游戏运行中选择目标窗口、拖框；当选区画面文字变化时，去抖后 OCR、翻译并显示在选区旁的浮层；浮层随目标窗口移动。

### 1.2 明确不做/暂缓

- 不破解、不绕过 DRM/反作弊/正版验证/付费账户系统。
- 不复刻旧软件的加壳主程序、会员服务、云端账号体系。
- 不把游戏文件或译文上传到自建云；仅在配置为远程提供方时发送待译文本。
- 语音朗读、图片贴图翻译、在线游戏适配、Linux/macOS、多用户服务器均不在一期范围。
- “所有文本”的解释：最大化捕获常见 Unity 运行时文本，不保证图像字、未使用常规文本组件的自绘字等；这些由 OCR 兜底。

### 1.3 环境假设

- Windows 10 1809+/Windows 11，x64 为 MVP 首要平台；Mono x86/IL2CPP 后续覆盖。
- .NET 9 或后续 LTS、WPF；本机可用资源。
- Unity 游戏为目标所有者允许修改的单机/自用副本；测试在副本或可回滚备份上进行。
- 本机 Windows OCR 语言资源至少含 `ja-JP`、`en-US`、`zh-CN`（已核对本机资源目录与 OCR capability）。
- 本地模型服务若通过 `http://127.0.0.1:8080/v1` 等 OpenAI 兼容方式运行，可被选为提供方；服务未运行时应用仍可启动并使用缓存或报错，不阻塞 UI。

## 2. 总体架构

```text
┌───────────────────────── LinguaForge 桌面程序 (WPF / asInvoker) ─────────────────────────┐
│ 配置与项目       翻译记忆编辑器      术语表编辑器      提供方管理（本地/API）       OCR 页  │
│      │                 │                  │                   │                      │    │
│      └──────────── AppServices / SQLite 本地资料库 ──────────┴──────────────────────┘    │
│                                     │                                                    │
│   Unity 安装器 ──备份/复制/卸载──► 游戏目录                                              │
│   OCR 控制器 ──截图/OCR/变化检测──┐             │                                      │
│         │                         └────────► TranslationCoordinator ◄── LocalBridge      │
│         └──────────── 选区浮层（置顶、点击穿透）             ▲                 │         │
└──────────────────────────────────────────────────────────────┼─────────────────┼─────────┘
                                                               │ localhost HTTP  │
                                               ┌───────────────┴────────┐        │
                                               │ Unity 游戏进程          │        ▼
                                               │ game.exe                │   OpenAI 兼容 / LibreTranslate
                                               │  Doorstop(winhttp.dll)  │   本地模型或远程 API
                                               │   └─ BepInEx 5 或 6     │
                                               │       └─ XUnity.AutoTranslator
                                               │            └─ CustomTranslateV2 → 本机桥
                                               └────────────────────────┘
```

### 2.1 为什么用“自研桌面程序 + 开源 Unity 运行时”

- BepInEx/Doorstop 处理注入和托管加载，XUnity 已处理 UGUI/NGUI/TextMeshPro 等常见文本 hook、翻译文件、UI 调整；自己重写这些工作风险大、耗时长。
- 自研部分负责**游戏管理、翻译提供方抽象、翻译记忆、术语保护、人工改译、OCR 选区浮层**，这些是用户最在意的可控能力。
- 本地桥接通过 XUnity 的公开 `CustomTranslateV2` 适配器接入，不需要修改或重新编译 XUnity 本体；配置改动小、可升级。
- Unity 只向 `127.0.0.1` 的本机桥发请求；桥再决定是查缓存、调用本地模型还是调用远端 API。游戏进程不需要知道 API Key，也不会直接访问公网（XUnity 自带遥测/更新等其他行为以所用版本为准，部署时可选择关闭不必要网络项）。

### 2.2 进程和权限

| 进程 | 责任 | 权限 |
| --- | --- | --- |
| `LinguaForge.exe` | UI、SQLite、HTTP 桥、游戏安装器、OCR 控制、浮层 | `asInvoker`；不要求管理员 |
| `game.exe`（由用户或工具启动） | 原有游戏 + Doorstop/BepInEx/XUnity 插件 | 原游戏自身权限；本软件不注入非授权系统进程 |
| 本地模型服务（可选） | 提供 `/v1/chat/completions` | 用户自行启动；例如此前 `Strata`/llama.cpp 兼容服务 |
| OCR/系统服务 | Windows OCR 本地推理 | 本机操作系统自带 |

如果游戏以管理员运行，注入器不主动提权；直接提示用户或放弃注入路线，不使用绕过 UAC 的手段。

## 3. 模块与源码布局（建议）

```text
LinguaForge/
  LinguaForge.App/                 WPF 界面、代码后置或轻量 MVVM
    Views/ (MainWindow, ProvidersView, UnityView, MemoryView, GlossaryView, OcrView)
    ViewModels/
  LinguaForge.Core/                无 UI 业务逻辑，可单独单元测试
    SettingsStore, TranslationStore, GlossaryStore, ProjectStore
    ProviderRouter (OpenAI 兼容 / LibreTranslate / 扩展)
    TranslationCoordinator
    TextProtector, LanguageCodes
    GameDetector, UnityInstaller, InstallRegistry
  LinguaForge.Bridge/              Kestrel 本机 HTTP 端点（可寄宿在桌面进程）
  LinguaForge.Ocr/                 GDI/WGC 捕获、Windows OCR、变化检测、坐标跟踪
  LinguaForge.Overlay/             无边框透明浮层窗口
  runtimes/Unity/                  上游开源运行时包（按版本/架构）
  tests/                           单元、HTTP 合同、安装副本、OCR/窗口集成
  docs/                            本文档、可行性文档、隐私与许可说明
```

建议把业务逻辑放 `.Core`，WPF 只做展示与命令，这样 OCR/Unity 安装和翻译服务可以在无界面测试中验证。本仓库现已按这个方向落地 **基础架构 v0.1**：`src/LinguaForge.Core`、`src/LinguaForge.App`、`tests/LinguaForge.Tests` 可还原、可构建、可启动；本文件仍作为设计与验收基线，实际进度与已知限制见根目录 `README.md`。

## 4. Unity 检测、安装与卸载

### 4.1 检测

输入：用户选择的游戏根目录。

1. `UnityPlayer.dll` 必须存在；读取 PE `Machine` 判断 x64（AMD64）或 x86（I386）。
2. 查找：
   - IL2CPP：`GameAssembly.dll` 存在，或任意 `*_Data\il2cpp_data` 目录存在；
   - Mono：任意 `*_Data\Managed\Assembly-CSharp.dll` 存在，或 `MonoBleedingEdge` 存在。
   - 两者都出现时优先保守提示“可能是混合/已修改游戏，需人工确认”，不要自动猜错。
3. 选择根目录最大的、非 `UnityCrashHandler*.exe` 的 EXE 作为候选入口显示；最好再让用户确认。
4. 生成 `projectId = "g" + SHA-256(规范化绝对路径)[:12]`，用于桥 URL、记忆隔离和备份目录；显示名取游戏标题/目录名。
5. 记录 UnityPlayer 文件版本；若读不到标注“未知”。

**检测不到时**：禁止安装并给出原因（无 UnityPlayer/无托管运行时/无写权限/架构不支持）。不要修改非 Unity 目录。

### 4.2 运行时包

| 检测结果 | 包标识 | 说明 |
| --- | --- | --- |
| Mono + x64 | `Mono-x64` | Doorstop + BepInEx 5.x（Mono） + XUnity.AutoTranslator + ResourceRedirector |
| Mono + x86 | `Mono-x86` | 同上 x86 |
| IL2CPP + x64 | `IL2CPP-x64` | Doorstop + BepInEx 6 IL2CPP（含对应 CoreCLR 运行时）+ XUnity IL2CPP |
| IL2CPP + x86 | `IL2CPP-x86` | 同上 x86，受上游支持范围限制，标记实验性 |

生产实现应从**上游官方 BepInEx/XUnity 发布**获取并固定版本，记录版本、SHA-256、许可证；不能依赖旧汉化工具目录作为唯一来源。不同 BepInEx/IL2CPP 版本对 Unity 的适配范围不同，须在目标 Unity 版本上做启动烟雾测试。对于不确定的游戏，UI 提供“只用 OCR，不安装注入”作为降级路线。

### 4.3 安装步骤（原子性/可回滚）

1. 检查游戏 EXE 没有运行；检查运行库包存在；检查写权限与磁盘空间。
2. 检测已有 `winhttp.dll`、`doorstop_config.ini`、`BepInEx`。默认**拒绝自动覆盖**并提示用户确认“备份后覆盖”。
3. 若本软件之前安装过同一路径，先走卸载/恢复逻辑，再装新版本（升级）。
4. 在 `%LOCALAPPDATA%\LinguaForge\backups\<projectId>\<UTC时间戳>\` 里，对每个将被覆盖的已存在文件做字节备份；记录原文件是否本来存在。
5. 复制 runtime pack 的文件到游戏根目录：至少包括 `winhttp.dll`、`doorstop_config.ini`、`.doorstop_version`、`BepInEx\`（core/plugins/等）。
6. 生成 `BepInEx\config\AutoTranslatorConfig.ini`（见 4.4），并与其它被安装文件一起记入安装记录。
7. `installs` 表保存：游戏路径、projectId、包名、安装时间、每个相对路径的 SHA-256、备份路径。
8. 复制失败/写锁失败：立刻停止并尽量恢复已覆盖文件，状态显示未完成；不能报告成功。

**卸载/恢复**：遍历安装清单，当前哈希等于安装时哈希的文件才删除；被用户改过的文件保留并提示。凡有备份的文件恢复原位；删除 registry 记录。不会删除用户的翻译记忆数据库，除非用户另行选择清理。

### 4.4 生成的 XUnity 配置

路径：`<游戏目录>\BepInEx\config\AutoTranslatorConfig.ini`。核心内容示例（具体键取决于固定版本 XUnity 文档；上线前需用该版本确认）：

```ini
[Service]
Endpoint=CustomTranslateV2
FallbackEndpoint=

[General]
Language=zh-CN
FromLanguage=ja

[Files]
Directory=Translation\{Lang}\Text
OutputFile=Translation\{Lang}\Text\_AutoGeneratedTranslations.txt

[TextFrameworks]
EnableUGUI=True
EnableUIElements=True
EnableNGUI=True
EnableTextMeshPro=True
EnableTextMesh=True
EnableIMGUI=True

[Behaviour]
EnableUIResizing=True
HandleRichText=True
GeneratePartialTranslations=False
TextGetterCompatibilityMode=False

[Texture]
EnableTextureTranslation=False

[CustomV2]
Url=http://127.0.0.1:17635/api/xunity/g1a2b3c4d5e6f/translate
Method=POST
BodyFormat=Json
MaxBatchSize=8
FromField=from
ToField=to
TextsField=texts
ResponsePath=data.translations
StaticFields=token=<随机令牌>
EnableShortDelay=True
DisableSpamChecks=True
```

说明：

- `MaxBatchSize`、`EnableShortDelay`、`DisableSpamChecks` 等按本地桥吞吐和上游默认值调优。默认先不打开成本极高的贴图翻译。
- `OverrideFont`、`FallbackFontTextMeshPro` 等字体设置先留空并使用 XUnity 默认，失败时给出字体替换的可选项，不要一开始强行覆盖所有游戏字体。
- `[CustomV2]` 的 `StaticFields` 会在请求 JSON 中加字段；服务端读取 `token`。也可以改放 `Headers=Authorization=Bearer <token>`（已从 XUnity 5.6.1 的 `CustomTranslateV2` 反编译确认两者是支持的配置路径）。
- **缓存权威性**：XUnity 默认会自动把所有收到译文写进 `_AutoGeneratedTranslations.txt`，下次启动也会优先读它。这样用户手工改译/修改术语后，旧缓存会挡住新结果。因此本软件把自研数据库作为**唯一权威翻译记忆**：`UseStaticTranslations=False`、手动保存译文/修改术语时清理该游戏下 XUnity 自动输出缓存（或将其改为每次启动由本软件管理的空缓存文件）。XUnity 输出仅作诊断/兼容辅助，不当第二份真相。若用户运行中的游戏已有内存缓存，改译后提示重启游戏或使用 XUnity 的重新加载热键验证生效。

### 4.5 安装后自检

- 检查 BepInEx/XUnity 关键 DLL 和配置存在、哈希正确。
- 启动游戏（由用户点击）后读取日志：`BepInEx\LogOutput.log` 或用户 LogOutput；在 UI 显示是否加载 XUnity、是否发出翻译请求、请求数、失败原因。日志只展示诊断摘要，默认不记录完整原文。
- 失败时提供“卸载恢复”按钮，不建议反复裸启动或关闭杀毒。

## 5. 本机翻译桥与 XUnity 合同

### 5.1 HTTP 端点

- 绑定：`Kestrel` 监听 `127.0.0.1:<port>`，默认端口 `17635`；不是对局域网监听。
- `GET /api/health` → `{ok:true, service:"LinguaForge"}`；仅用于 UI/自测。
- `POST /api/xunity/{projectId}/translate`：
  - Headers：`Content-Type: application/json`；可选 `Authorization: Bearer <token>`；
  - Body（XUnity 的 CustomTranslateV2 会给出，字段名可配置）：
    ```json
    {
      "from": "ja",
      "to": "zh-CN",
      "texts": ["元気ですか？", "セーブ"],
      "token": "本机设置生成的随机令牌"
    }
    ```
  - Response 200：
    ```json
    { "data": { "translations": ["你还好吗？", "保存"] } }
    ```
  - 数组长度必须与 `texts` 完全一致、逐项同序；不得返回 null 或偷换条数，否则 XUnity 会判失败并停用翻译。
  - 错误：400 参数/JSON 非法、401 token 不符、413 超量、502 上游出错、499 客户端取消。出错不放部分成功结果进缓存。
- `token` 随机生成并保存在本机设置（不是用户 API Key）；仅用于防同机其它普通进程误调用，不等同于强认证。设置文件不写明文云端 API Key，使用 Windows DPAPI 当前用户加密保存；日志永不打印 token、Authorization 或 Key。

### 5.2 请求处理伪流程

```text
receive(projectId, from, to, texts, token)
  verify token / length (1..200 texts; 默认每条 <= 2500 字符，批总预算另限)
  normalize language tags (ja-JP→ja, zh_CN→zh-CN, …)
  for each text:
      if no letters → return unchanged
      hit = TranslationStore.Find(projectId, from, to, source)
      if hit is manual or locked → return hit.translation
      if hit is auto and stale by glossary/规则版本 → treat as miss
      else use hit.translation
  misses = texts not hit
  for each miss prepare():
      protect URLs, Unity rich-text tags, braces placeholders, printf tokens
      mask glossary terms with unique token ⟦G…⟧
  send in order to current ProviderProfile (batch max configurable)
  validate same count / non-empty
  restore tokens; missing token ⇒ provider error，不写半成品
  persist each auto translation into TranslationStore
  return ordered array
```

### 5.3 Provider 接口

```csharp
interface ITranslationProvider {
    string Kind { get; }
    Task<string[]> TranslateAsync(ProviderProfile profile, string from, string to,
                                  IReadOnlyList<string> texts, CancellationToken ct);
}
```

`ProviderRouter` 至少两种实现：

1. **OpenAI 兼容（本地或远程统一）**：`BaseUrl` 自动补 `/v1/chat/completions`（已包含则不动）；发送 `model`、`messages`、`temperature`、`stream:false`；`Authorization: Bearer` 仅当配置了 Key。适合本机 Strata/Qwen、llama.cpp server、Ollama/LM Studio 兼容网关、DeepSeek 等官方 API。响应解析 `choices[0].message.content`。
2. **LibreTranslate**：`POST {BaseUrl}/translate`，`q` 可传字符串数组，带 `source/target/format` 与可选 `api_key`；解析 `translatedText`。适合本机自托管。

系统提示的核心约束：

- 仅输出**同长度、同顺序的 JSON 字符串数组**，不要 Markdown/解释；
- 按目标语言本地化的语气，保留编号/换行/格式/富文本/⟦…⟧ 占位符；
- UI 文本简洁，对话自然，不擅自增删信息；
- 模型不遵循数组格式时：先带失败原因重试一次，再对多句逐条翻译并解析，避免误对齐。

### 5.4 质量增强（实现时按需开关）

- 项目级源/目标语言和风格（例“简体中文、自然口语、保留角色敬称”）；未来可扩展场景/角色上下文，但 XUnity 的 `CustomV2` 请求不含场景信息，一期先以项目为单位。
- 预保护/后保护：Unity 富文本 `<color>` 等标签、`{0}`/`{name}`、printf `%s`、换行转义、URL。占位符使用统一形式 `⟦N⟧`，送译前替换，回来必须全部还原。
- 术语替换优先最长词条、可选大小写敏感；词条范围 Global 或 Project。还原失败时重试或返回明确错误，不保存坏译文。
- 批量、并发上限（例如默认 2 个 outbound 请求）、请求合并、短时缓存、超时 30–180 秒可调；远程 429 指数退避。OCR 短句优先保证低延迟，游戏大量文本用批量队列。
- “像原生中文”的最后保障：人工改写编辑器、截图/文本预览、术语表。无法自动判断的语境应允许人工锁定。

## 6. 数据模型与持久化

推荐 SQLite（WAL，单一本机用户），通过仓储层访问；可先用结构化 JSON 做 PoC，但上线版应使用数据库事务和索引。建议表：

### 6.1 `projects`

| 字段 | 含义 |
| --- | --- |
| `id` TEXT PK | `g...` 项目 ID |
| `game_path` TEXT UNIQUE | 游戏根目录（规范化） |
| `display_name`, `exe_name` | 显示名/入口 |
| `engine`, `backend`, `architecture`, `unity_version` | Unity/Mono/IL2CPP/x64 等 |
| `source_language`, `target_language` | 默认语言对 |
| `created_at`, `last_used_at` | 时间 |

### 6.2 `translations`（翻译记忆）

| 字段 | 含义 |
| --- | --- |
| `id` INTEGER PK | 内部行号 |
| `project_id` TEXT | 游戏项目；OCR 可为 `ocr-live` |
| `source_lang`, `target_lang` TEXT | 规范化语言代码 |
| `source_hash` BLOB/TEXT | `SHA-256(规范化原文)`；唯一键之一 |
| `source_text`, `translation` TEXT | 原文与译文（保留准确换行） |
| `origin` TEXT | `auto` / `manual` / `imported` |
| `locked` INTEGER | 人工译文锁定，自动结果不能覆盖 |
| `provider_id`, `model` | 最后生成来源；人工保存记录 `manual` |
| `glossary_revision` | 生成时术语表版本；供过期判断 |
| `created_at`, `updated_at` | 时间 |
| `notes` | 用户备注/上下文可选 |

唯一索引：`(project_id, source_lang, target_lang, source_hash)`。保留原文而非只存哈希，才能搜索/编辑。对于人工编辑：直接把 `translation` 更新并设 `origin=manual`、`locked=1`；同一原文后续自动请求立即返回该人工版本。

### 6.3 `glossary`

`id`、`project_id`（NULL=全局）、`source`、`target`、`note`、`enabled`、`case_sensitive`、`updated_at`、`revision`。修改术语后 bump 项目相关 `glossary_revision`；对于新请求，若自动条目的 `glossary_revision` 旧且原文命中受影响词条，则视为 cache miss，重新送译；人工条目永不自动重写。UI 提供“一键清除本游戏自动译文/重新翻译所选”。

### 6.4 其它表

- `provider_profiles`：id、name、kind、base_url、model、api_key_protected(DPAPI Base64)、temperature、timeout、created_at；`settings` 存活动提供方 id、端口、token、OCR 参数。
- `installs` / `installed_files`：投影自第 4.3 的安装清单，卸载和升级用。
- `ocr_sessions`（可选，仅诊断，不默认存截图）：起止时间、窗口标题/进程名、识别文本哈希、耗时统计；不长期保存屏幕截图或原始 OCR 文本，避免隐私积累。
- `schema_migrations`：版本号，保证升级迁移可回滚。

### 6.5 并发、原子性

- 所有写入事务；SQLite busy timeout；WAL。翻译桥的异步请求并发下通过 `(project,from,to,source_hash)` in-flight 合并，避免同一原文被两个请求同时送模型。
- 先成功得到译文再写库；如果进程中途崩溃，不留下“成功但空译文”。
- 应用启动时开启自动备份（按日或以导出为准），提供“导出 TM/术语表为 JSON/CSV”和“导入”供用户备份。
- 保存人工改译/术语变更时发出事件，刷新 UI 和清理 XUnity 自动缓存（见 4.4）。

## 7. 桌面界面设计

### 7.1 主窗口/导航

建议深色中性主题、左侧标识当前游戏/当前提供方/桥状态；Tab 或侧栏：

1. **翻译途径**
   - 档案列表（名称、类型、模型、是否当前）；
   - 字段：名称、类型（OpenAI 兼容 / LibreTranslate）、Base URL、模型名、API Key（密码框，仅写入 DPAPI）、Temperature、超时；
   - 操作：新增、复制、保存、删除、设为当前、测试翻译、显示健康状态。
   - 给出模板：本地 `http://127.0.0.1:8080/v1`（例 `qwen4-35b-a3b-ud-iq4_xs`，无 Key）；远程 DeepSeek/OpenAI 官方兼容地址；LibreTranslate。
2. **Unity 注入**
   - “选择游戏目录”、检测结果（EXE、Unity 版本、Mono/IL2CPP、x86/x64、是否已有加载器）；
   - 源/目标语言；允许覆盖已有加载器的复选框（默认关）；
   - “安装/更新注入”“卸载并恢复”“打开游戏”（用户点击，不由程序静默启动）；
   - 最近日志摘要/错误、备份路径。
3. **翻译记忆**
   - 搜索/筛选（项目、源文、译文、人工/自动）；表格显示原语/目标语、原文、译文、来源、更新时间；
   - 选择行后在下方编辑译文，保存→人工锁定；删除；可一键清除本游戏自动条目；支持导出。
4. **术语表**
   - 列表：原文、译名、启用、大小写、备注、范围；新增/更新/删除；
   - 提示“变更对新翻译生效；已有自动缓存可能重译，人工译文不受影响”。
5. **OCR 实时翻译**
   - 源 OCR 语言（如 ja-JP）、目标语言、OCR 字号、采样/去抖说明；
   - 目标窗口下拉 + 刷新；“框选并开始”（可同时说明全局热键，如 `Ctrl+Alt+O`，可配置）；
   - “停止 OCR”；状态（等待/捕获/识别中/等待译文/完成/错误）和最近耗时/原文摘要；
   - 窗口最小化/隐藏时主程序后台继续，任务栏图标可恢复；热键在游戏前台即可启动，不需要先切回主程序。
6. **概览/帮助**（可合并到各页）
   - 桥运行状态、端口、当前持久化文件路径、快速开始、合法性/备份提示、版本信息。

### 7.2 交互细节

- 打开窗口自动加载上次选中的提供方/游戏；首次运行创建默认提供方模板和一个随机本地 token。
- Key 输入只显示掩码，保存后不再回显明文；日志/错误对话框对 Key/token 做脱敏。
- 错误用非模态状态条 + 可展开详情；避免只在调试输出里写消息。
- 安装/卸载、删除大量缓存等破坏性操作二次确认；按钮执行期间禁用防连点。

## 8. OCR 实时翻译详细设计

### 8.1 窗口选择与全局热键

- `EnumWindows` 枚举可见、有标题、非最小化、非本进程、面积合理（例如 ≥64×64）的顶层窗口；记录 `HWND`、标题、进程名、外框。
- 用户可从下拉列表选，也可以全局热键在目标游戏在前台时直接开始。
- 默认热键 `Ctrl+Alt+O`，可通过 Win32 `RegisterHotKey` 注册；游戏中触发后不切到主窗口，而是显示全屏透明选择层。再次按热键或退出选择=停止当前 OCR。
- 选项持久化；注册失败（被占用）不崩溃，UI 提示换快捷键或使用按钮。

### 8.2 全屏框选层

- WPF 无边框、Topmost、允许透明、覆盖虚拟桌面（支持负坐标/多屏，DPI 由 PerMonitorV2 处理）。
- 全屏半透明暗层显示提示；鼠标左键拖动绘制亮色选区矩形；松开确认，Esc/右键取消。
- 保存为**物理屏幕像素**的选区，与目标窗口外框取交集（或提示在窗口内选择）；过小（<8×8）取消。
- 立即计算相对目标窗口的位置：`relX = selection.Left - windowRect.Left`，`relY = selection.Top - windowRect.Top`，`w/h` 为所选尺寸。持久化到本次会话；下次可记住“上次区域”（可选）。
- 选完后恢复/最小化主窗口让游戏可见；显示置顶边框和译文浮层。

### 8.3 窗口跟随

- 以 `GetWindowRect(hwnd)`（物理像素）实时计算当前 `screenRect = {window.Left+relX, window.Top+relY, w, h}`。
- 跟踪方式：注册 `SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, …)`，按目标进程/窗口过滤；同时用 100–200ms 低开销定时器兜底（WinEvent 可能重复/缺失）。
- 每次重算调用 `SetWindowPos` 移动浮层；最小化（IsIconic）/不可见/窗口销毁时隐藏浮层并暂停 OCR；恢复时重算显示。
- DPI/多屏：进程 manifest 设 PerMonitorV2；屏幕物理坐标与 WPF DIP 通过 HWND DPI 换算；不同显示器 DPI 变化要重新测量。窗口改大小时一期采用**固定偏移/固定大小**（严格跟随移动）；按比例缩放可选扩展。
- 如果用户移动窗口到屏幕外，裁剪/隐藏超出部分，不要异常崩溃。

### 8.4 截屏与 OCR

- 首选 **Windows Graphics Capture（WGC）** 抓取目标 HWND/显示器并裁剪到选区；它对硬件渲染、DirectX 游戏和浮层排除更可靠。MVP 可先用 GDI `BitBlt` 抓屏，再按测试替换为 WGC。
- **避免识别自己**：默认浮层只画在选区边缘和选区外的译文气泡，不遮住选区内部。如果用户开启“译文覆盖框内原文”，OCR 前先隐藏浮层/暂停覆盖，或使用 WGC 直接抓目标窗口（不含本软件 overlay）再 OCR。
- OCR 默认 `Windows.Media.Ocr`（本地离线），按语言标签选择引擎；本机已有 `ja-JP`、`en-US`、`zh-CN` 资源。若目标语言包不存在，提示用户在 Windows 设置添加对应 OCR 语言包；可选后端 RapidOCR/PP-OCR ONNX 作后备。
- 处理前可做 2× 上采样/对比度增强（小字），OCR 结果按行拼接；CJK 字符间多余空格折叠，保留有意义换行。原文为空/纯标点返回不翻译。
- 可配置引擎/语言（例如源 OCR `ja-JP`，目标 `zh-CN`）。

### 8.5 变化检测与去抖状态机

```text
IDLE
  ─ 选区有效且窗口可见 → CAPTURING
CAPTURING (每 ~250–400ms 抓一帧)
  ─ 下采样成 32×16 灰度指纹；与上次已处理指纹平均绝对差 < threshold(默认约0.018) → 继续
  ─ 画面变化：pending = 新指纹，等稳定
DEBOUNCED (需连续/延时 ~300ms 无新大变化)
  ─ 取最新稳定帧 → OCR
  ─ OCR 文本规范化后与 lastOcrText 相同 → 继续
  ─ 文本改变 → 分配递增 requestId → TRANSLATING
TRANSLATING
  ─ 查翻译记忆命中 → 立刻显示（通常 <10ms）
  ─ 否则调当前 provider（可能 0.2–3s）；期间若 screen/sequence 又变，丢弃旧结果
DISPLAYED
  ─ 更新边框旁译文；继续检测；错误时可保留上一次好结果并标注错误
```

- 像素阈值/采样间隔/稳定时间写入设置；根据目标游戏文字动画、字幕打字机效果调整。**禁止每一帧都 OCR**。
- 若画面一直变动（滚动字幕、过场动画），用最大等待/每隔 N 帧强制 OCR 或允许用户点“立即识别”；否则会无限去抖。
- 当前翻译请求用 `CancellationTokenSource` 取消旧请求（但保留服务器端缓存结果，如果已完成则存库）。

### 8.6 OCR 浮层

- 窗口属性：`WindowStyle=None`、`AllowsTransparency=true`、`ShowInTaskbar=false`、`Topmost=true`、`ShowActivated=false`、背景透明。
- 通过 `GetWindowLongPtr(GWL_EXSTYLE)` 加 `WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`，保证鼠标事件穿透游戏、不抢游戏焦点、不出现在 Alt-Tab。
- 内容：紧贴原选区的 1–2px 高亮边框（圆角），下方/上方（空间不足时翻转）圆角深色半透明译文气泡，自动换行、字号可调、最大高度后可滚动?（无交互时用省略/减小字号）。
- 配色/字体：中文界面字体 `Microsoft YaHei UI`（或系统可用 CJK 字体），白色字浅色边框。避免不透明覆盖原始游戏 UI；如果要求覆盖原文模式，作为可选配置并遵守 8.4 的防自识别规则。
- 所有 WPF 访问在 UI Dispatcher；截图/OCR/模型调用在线程池/异步执行；窗口几何更新在 UI Timer。无需用户点击浮层。

### 8.7 OCR 输入走同一翻译记忆

- OCR 文本作为 `projectId="ocr-live"` 或独立 OCR 项目记忆，与 Unity 项目共享同一提供方/术语保护流程；但默认可单独过滤。若源/目标语言相同对，OCR 与游戏文本可共享同一记忆库。
- OCR 文本会先规范化（换行统一、CJK 间多余空白折叠），再查找/写入记忆。它和游戏 hook 的原文 key 可能不完全一致，这属于预期：两者按规范化文本各自缓存，可通过 `projectId` 分栏查看。

## 9. 配置、日志和隐私

- 数据目录：`%LOCALAPPDATA%\LinguaForge\`（允许通过环境变量/命令行改，方便测试）。
  - `linguaforge.db`（SQLite，如选）
  - `backups\<projectId>\<timestamp>\...`
  - `logs\Yyyy-MM-dd.log`（按天，滚动，默认 info）
- 日志默认不记录完整原文/译文、不记录 API key/token；出错诊断可显示截断长度/hash/错误分类。调试开关需用户明确打开，并提示会包含文本。
- API key 使用 DPAPI（当前 Windows 用户）加密存储；界面不显示已保存明文。不写到游戏目录或安装清单。
- 本地桥只绑定 IPv4 loopback，禁止 `0.0.0.0`；每个请求带 token。桥接端口被占用时 UI 显示错误并允许修改端口后重启。
- 安装备份保存原始文件的字节和原路径，备份目录与数据目录同权限；卸载后是否清除备份由用户确认。
- 导出翻译记忆/术语表：JSON/CSV，允许用户备份；截图不持久化（除非用户手动保存）。

## 10. 错误处理与可观测性

| 场景 | 处理 |
| --- | --- |
| 端口被占用 | 应用启动时捕获 bind 异常，显示“端口 17635 被占用”；允许改端口并重试；不得默默换端口导致 XUnity 配置失配（或自动更新所有已安装游戏配置并记录） |
| 本地模型不可达/超时 | 返回 502；UI 状态红色显示；已有缓存仍正常返回；不写失败的“空译文” |
| 远程 API 429/5xx | 指数退避 2 次；仍失败返回 502，不缓存失败；提示检查 Key/额度/网络 |
| 模型输出非 JSON/条数错 | 重试加强指令；多发单条；仍失败不写缓存并报明确错误 |
| XUnity 请求无 token | 401，日志记录来源但绝不输出 token |
| token/JSON 错误/过大请求 | 400/413，不崩溃；服务器限制 body 大小 |
| 占位符丢失 | 判为提供方输出不合格，重试/报错，不能把坏译文写入数据库 |
| 游戏已运行/文件占用 | 安装/卸载前拒绝并提示先退出游戏；不要强杀进程 |
| 安装冲突 | 默认拒绝覆盖已有加载器；允许时备份全部将被覆盖文件，安装失败回滚 |
| 游戏启动黑屏/Mod冲突 | 立即提供“卸载并恢复”；记录诊断事件；支持只用 OCR 模式 |
| 目标窗口销毁/最小化 | OCR 暂停，浮层隐藏；窗口恢复重计时；退出清理 hook/timer |
| OCR 语言包缺失 | 显示所需语言标签和系统安装提示；可切换 OCR 后备或纯文本模式 |

UI 顶部显示桥状态（运行/端口/最近请求时间/最近错误），提供“复制诊断信息”（隐藏路径用户名可选）。

## 11. 测试计划（待实现后执行）

> 本阶段只交付文档；以下是后续实现必须补充通过的测试，不是本次已经通过的测试结果。

### 11.1 单元/无网络

- `TranslationStore`：新增自动、人工锁定、重启加载、同 key 去重、人工不被覆盖、删除、并发写入、损坏文件恢复。
- `GlossaryStore`：增删改、启用停用、大小写、最长词优先、译文还原、未保留占位符的错误路径。
- `TextProtector`：URL、`<color=#...>`、`{0}`、`%s`、`\n` 等不被翻译；原文无字母跳过；空译文拒绝。
- `ProviderRouter`：用注入的假 `HttpMessageHandler` 返回 OpenAI 响应、Markdown 包裹 JSON、条数不匹配后重试、502、429；验证请求 URL/头/JSON 结构但不发外网。
- `GameDetector`：构造带 UnityPlayer/stub 数据的目录或 PE 样本，验证 Mono/IL2CPP、x86/x64、已有加载器提示。
- `UnityInstaller`：临时目录模拟游戏；安装后所有文件/配置哈希符合清单；再次卸载后原文件恢复、原不存在文件删除、被改动文件保留；校验不会写到清单外。

### 11.2 本地集成（无远程网络）

- 启动内嵌 Kestrel 绑定 `127.0.0.1` 动态测试端口；用 HttpClient 发 XUnity 格式请求，验证 `data.translations` 长度/顺序、token、缓存命中（提供方调用次数应不增加）、人工译文返回。
- 用模拟提供方（本地 HTTP stub/`HttpMessageHandler`）返回可预测译文，验证两轮运行：第一轮写库，第二轮重新打开 store 后全部从缓存返回。
- OCR：用 WPF/测试窗显示已知日文文本截图，Windows OCR 识别后比对；模拟文本变化后只触发一次请求；阈值调参；中文/英文文本；隐藏浮层前后不污染图像。
- 浮层/窗口跟随：打开测试窗口在不同位置/大小/最小化恢复/多屏 DPI 场景，验证 `GetWindowRect` 相对矩形与浮层位置在容差内；窗口不可见时隐藏。
- 全局热键注册/注销：不重复注册，退出后释放；热键冲突提示。
- 退出清理：关闭主程序时 OCR timer、WinEvent hook、热键、HTTP 监听、SQLite 连接释放。

### 11.3 Unity 端到端（在游戏副本上，不在原件）

1. 复制一个体积可控的 Unity Mono 测试游戏到临时目录。
2. 安装器检测 Mono-x64，安装前记录文件清单/哈希，备份路径记录。
3. 启动游戏（只在获得许可的测试副本），检查 `BepInEx\LogOutput.log` 中插件加载；通过日志/桥请求计数确认 XUnity 向 `127.0.0.1` 发出请求。
4. 在首个对话或菜单触发已知原文，记下 bridge 请求与响应、截图人工比对文本是否显示中文、字体是否缺字、UI 是否严重溢出。
5. 关闭重启游戏：同原文请求应直接命中 TM；查看 provider 调用次数保持不增。
6. 在界面修改该原文的人工译文并保存，清 XUnity 自动缓存/重启：游戏显示人工版本，自动翻译不覆盖。
7. 添加专用术语→新原文应带有预期译名；停用/重译流程；带颜色标签/变量测试不破坏格式。
8. 卸载：恢复测试副本与安装前一致（对清单/哈希）；不得修改源游戏。
9. 之后再选一个 IL2CPP 游戏副本做支持性评估，确认是否需额外 interop/版本适配而不是承诺首版全覆盖。

### 11.4 验收记录格式

建议每次记录：测试日期、OS、游戏名/Unity 版本/后端/架构、runtime pack 版本+哈希、安装前/后文件哈希、日志路径、请求总数/缓存命中/失败、原图截图、译者模型/提示版本、人工验收集。对无法捕获文本列出原因，不把“没测到”写成“全支持”。

## 12. 里程碑与交付物

| 阶段 | 交付物 | 验收 |
| --- | --- | --- |
| D0（本次） | 可行性文档 + 软件实现说明 | 本文档和可行性文档，不含可运行程序 |
| M1 | 无界面 Core：设置/提供方/翻译记忆/术语/HTTP 桥 + 自动测试 | 上述单测与本地集成通过，缓存命中可证明 |
| M2 | WPF 管理与编辑界面 + 安装器/备份/卸载 | 可人工增删改查；模拟游戏目录安装/卸载可逆 |
| M3 | Unity Mono 端到端 PoC | 在一个复制测试游戏中显示中文；重启继承；手工改译生效 |
| M4 | OCR 框选/跟随/变化触发/浮层 | 合成窗口与真实桌面测试通过，浮层不遮挡捕获 |
| M5 | IL2CPP、更多游戏、字体/UI适配、打包签名/许可说明 | 逐游戏记录支持矩阵；稳定后可交付试用版 |

## 13. 许可与安全实现要求

- 上游 BepInEx、XUnity.AutoTranslator、ResourceRedirector 等必须来自官方发布或经核验的来源；记录版本、许可证、哈希。本次固定的 BepInEx **v5.4.23.6 release tag LICENSE 为 MIT**（与 XUnity v5.6.4 同一 MIT 文本；不是只依据仓库元数据的旧标签），已保存于 `third_party/UnityRuntime/`；字体 OFL、模型许可证另行保留。
- 不直接复制 RenpyThief 的加壳 EXE、账号/付费/会员逻辑、云端地址；复用开源组件也应优先取官方版本，避免版权/供应链风险。
- 注入/修改进程仅用于用户有权且有备份的单机环境；UI 首次安装前显示风险声明并要求确认。检测到反作弊/在线游戏不承诺支持。
- 密钥 DPAPI 加密；本地桥不对外网暴露；日志默认脱敏；OCR 截图仅在内存中处理（不落盘，除非用户显式保存）。
- 所有写操作限制在用户选择的游戏目录（安装/卸载）、应用数据目录（TM/备份/日志）和用户显式导出的路径；不写系统注册表、不改系统字体、不改 PATH。

## 14. 暂待实现的关键细节

1. 各版本 Unity 对 XUnity/AutoTranslator 的兼容性表与官方 runtime pack 选型/版本固定；IL2CPP interop 的首次运行流程。
2. 是否默认清空 XUnity 自动缓存以保持 SQLite 权威（本设计建议清除并在手工保存后失效）。
3. Windows OCR 与直接抓屏在部分独占全屏/DirectX 游戏中的捕获质量；是否更早切到 WGC。
4. 本地模型在 32 GB 机器上与游戏并存的时延/内存阈值；批量大小与并发默认值需压测。
5. 用户界面最终命名、视觉规范和是否需要可执行安装包/签名；这些属于后续软件交付阶段，不影响当前可行性结论。
