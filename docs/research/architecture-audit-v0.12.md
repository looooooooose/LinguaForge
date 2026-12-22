# LinguaForge v0.12 架构与 UX 审计

| 项 | 值 |
|---|---|
| 审计对象 | `K:\翻译软件` @ `d648b3b`（`main`，v0.11.0，2026-12-22；审计开始时工作树干净；**本文所有行号与结论以该 commit 为基线**） |
| 审计角色 | arch-audit（共享任务 `task-3`），为 v0.12 升级团队提供架构底座与并行边界 |
| 审查输入 | `src/**`、`tests/**`、`README.md`、`CHANGELOG.md`、`scripts/**`、`.github/workflows/ci.yml`、既有可行性/实现说明文档 |
| 实际执行 | 只读审查；`dotnet build`/`dotnet test` Release 基线；在 `%TEMP%` 建临时验证 harness 复现缺陷（不写仓库） |
| 写入范围 | 仅本文件 `docs/research/architecture-audit-v0.12.md`。未改 `src/`、`tests/`、`README.md`，未运行安装/注入/发布/联网下载等破坏性动作 |
| 待接输入 | 审计开始时 `task-1`（注入 parity）与 `task-2`（OCR parity）尚在进行；成稿时两份报告已落盘（`docs/research/injection-parity.md`、`ocr-parity.md`）。**v0.12 的功能取舍以那两份报告为准，本审计只锁定底座、契约、数据与并行边界** |
| 成稿附注 | 成稿时实现已启动：`git status` 显示 `src/LinguaForge.Core/Models.cs` 由他人新增 8 行 OCR 显示设置字段（`OcrDisplayMode`、`OcrFontFamily`、`OcrTextColor`、`OcrBackgroundColor`、`OcrBackgroundOpacity`、`OcrTextDifferenceThreshold`），非本审计写入；本文未改 `src/tests/README`。这些字段正对应 §4.3/§5.5 的 OCR 浮层扩展点（D4/D5 消费），不影响本文基于 `d648b3b` 的行号与建议 |

---

## 0. 给 lead 的结论（先看这 10 条）

1. **底座是健康的，不需要推翻 WPF/.NET 9/SQLite。** Core 不引用 WPF；34 个测试在 Release 下 3 秒全过；构建 0 警告 0 错误；`OverlayLayout`、`TextProtector`、`ProviderRouter`、`ScreenCapture.BuildSignature` 等已有可测的纯逻辑岛。
2. **产品形态仍是“六个全局工具页”，不是“工作台”。** 左侧导航实际由 `TabControl` 的自定义模板实现（`App.xaml:120-144`），六个页签各自读写同一份全局 `AppSettings`；没有 `Project` 实体、没有项目切换器、没有“下一步做什么”的状态机。TM 虽按 `projectId` 落库，但 UI 展示全部项目；术语表、语言方向、当前提供方都是全局的。
3. **三条必须先修的 P0（前两条已用临时 harness 复现）：**
   - **F-01** 卸载时“已保留用户改动”的文件仍被原始备份覆盖 → **静默数据丢失**（`UnityInstaller.cs:121-137`）。
   - **F-02** 安装/更新非原子：中途失败留下未登记的半成品文件，且更新先卸载旧安装再重装；失败后 `installs.json` 无记录 → 无法卸载恢复（`UnityInstaller.cs:32-87`）。
   - **F-03** 安装使用的是上次“分析”缓存的 `_gameInfo`，不是当前输入框路径；且 `InstallAsync` 永远收到 `allowExistingLoader: true`，旧加载器保护只在 UI 层、可被过期状态绕过（`MainWindow.xaml.cs:526-561`）。
4. **v0.12 的架构主线**：先落一层薄契约（`Contracts`）与不可变设置快照；把“翻译编排 / 存储与项目 / 安装事务 / OCR 会话”从 `MainWindow` 与静态类里抽成可注入的用例；`MainWindow` 退化为工作台 Shell（顶部项目条 + 左导航 + 首页 + 作业中心 + 各功能页）。
5. **项目中心是 UX 与数据的共同主线**：`Project`（稳定 `ProjectId` + 可编辑 `GamePath` + 语言对 + 安装状态）成为 TM、术语、语言、安装、OCR 的作用域；`ocr-live` 变成显式的“实时 OCR”归属；不再用路径哈希隐式充当项目身份。
6. **建议并行方式：1 个串行契约门 G0 + 6 个不重叠写域**（翻译管线/桥、存储与项目/工作区、安装事务、OCR/浮层、WPF 壳与首页、质量与基准）。每个域独占文件集合与测试文件；共享热点文件（`Models.cs`、`AppServices.cs`、`MainWindow.xaml(.cs)`、`App.xaml`、`TestSupport.cs`、`NativeMethods.cs`）先指定唯一 owner。详见 §7。
7. **兼容边界要守住**：XUnity 5.6.4 `CustomTranslate` GET `/api/xunity/{projectId}/translate/v1/{token}`、旧 POST `/api/xunity/{projectId}/translate` 的请求/响应形状，`settings.json` 路径与字段，`linguaforge.db` 的既有行与 `projectId` 取值。先做 SQLite `user_version` 迁移，再谈新表/新列。
8. **不建议新增框架/新项目/新 NuGet**：保持 2 个 src 项目 + 1 个测试项目、手写轻量 ViewModel/RelayCommand、共享单例 `SocketsHttpHandler` 即可；锁文件已固定（`packages.lock.json`），任何新包都要 lead 统一更新三份锁。
9. **验证基线已实测**：SDK 9.0.203；`dotnet build -c Release --no-restore` → 0 warn / 0 error（约 3.1 s）；`dotnet test -c Release --no-build --no-restore` → 34/34 通过（约 3 s）；30 个 `[Fact]` + 1 个 `[Theory]×4`。命令、逐域新测试矩阵与基准建议见 §8。
10. **需要 lead 拍板的 6 件事**见 §9（项目表是否 v0.12 落地、术语作用域、MVVM 深度、HTTP 池化方式、parity 功能范围、`ocr-live` 归属）。

---

## 1. 现状基线

### 1.1 代码地图（行数为 `Get-Content` 精确行数，排除 bin/obj/runtimes）

`src/` 共 **3,756 行**（C# + XAML），`tests/` 共 **884 行**（C#）。规模小，增量重构成本低，是 v0.12 做结构升级的好窗口。

| 模块 | 文件 | 行数 | 当前职责 | 备注 |
|---|---|---|---:|---|---|
| WPF 壳 + 全部页面 | `src/LinguaForge.App/MainWindow.xaml(.cs)` | 353 + 745 | 六页签 UI、事件处理、部分领域规则、窗口状态、热键、托盘、OCR 入口 | 实际上的“应用服务 + 控制器” |
| 应用启动 | `src/LinguaForge.App/App.xaml(.cs)` | 146 + 48 | 资源/样式、`--data-dir`、创建 `AppServices`、异常提示、退出时 `DisposeAsync().GetResult()` | 样式含左侧 TabControl 模板 |
| OCR 会话/选区/浮层 | `OcrWindowController.cs`、`OcrService.cs` | 413 + 167 | 选区窗口、overlay、窗口跟踪、GDI 截屏、变化签名、Windows OCR、OCR 循环 | UI 与识别逻辑混在一起 |
| 数据与设置 | `src/LinguaForge.Core/Stores.cs` | 479 | `JsonFile`、`SettingsStore`、SQLite TM/术语、`InstallRegistry` | 每操作新开连接；无 schema 版本 |
| 提供方 | `src/LinguaForge.Core/Providers.cs` | 307 | `ProviderRouter` 按 Kind 分支 + OpenAI 兼容/LibreTranslate HTTP + 重试 + 提示词 | 无适配器接口/能力模型 |
| 安装与检测 | `UnityInstaller.cs`、`GameDetection.cs` | 212 + 79 | 识别 Mono/IL2CPP/x64/x86、备份/复制/哈希、生成 XUnity INI、卸载、清缓存 | 静态类 + 直接文件系统 |
| 翻译编排/保护 | `TranslationCoordinator.cs`、`TextProtection.cs` | 82 + 72 | 查缓存→缺项批量请求→写回；占位符/术语掩码 | 没有类型化结果/管线阶段 |
| 本地桥 | `LocalBridge.cs` | 154 | Kestrel 回环监听；health、POST 批量、GET 单条；token 校验 | 路由 + 校验 + 错误映射都在内 |
| 模型/组合根/Win32/几何/安全 | `Models.cs`、`AppServices.cs`、`NativeMethods.cs`、`OverlayLayout.cs`、`Security.cs` | 150 + 66 + 182 + 48 + 43 | 可序列化模型、组合根、P/Invoke、纯几何、DPAPI/SHA256 | `OverlayLayout` 可测；`AppServices` 手工组合 |
| 测试 | `tests/LinguaForge.Tests/*.cs` | 884 | 9 个文件，30 Fact + 1 Theory(4) = 34 用例 | 引用 App+Core，Windows/WPF 环境 |
| 脚本/CI | `scripts/*.ps1`、`src/LinguaForge.App/runtimes/**`（本机） | — | 锁版本拉取/校验运行时包、发布 zip；CI restore/build/test | runtimes 被 gitignore；IL2CPP 未固定 |

**结构上的好底子（应保留）**：Core 不引用 WPF；`OverlayLayout` 是纯函数并有 5 个布局测试；`ProviderRouter` 可注入 `HttpMessageHandler`；tests 用真实临时目录 + Kestrel 做桥合同测试；`AppServices` 是单点组合根；`scripts/unity-runtime.lock.json` 固定 4 个官方资产 SHA-256；`app.manifest` 为 PerMonitorV2 + longPathAware。

### 1.2 已落地能力（v0.11.0，按代码/README 核对）

- **Unity 检测**：`UnityPlayer.dll` PE 机器判断 x64/x86；Mono/IL2CPP 布局；最大顶层 exe 作为入口；`projectId = "g" + SHA256(小写全路径)[:12]`；已有 `winhttp.dll`/`doorstop_config.ini`/`BepInEx` 判定为已有加载器（`GameDetection.cs:27-77`）。
- **安装/卸载**：复制 `runtimes/Unity/<pack>` 全量文件到游戏目录；逐文件备份+记录 SHA-256；生成并写入 `BepInEx/config/AutoTranslatorConfig.ini`；卸载按哈希删除并恢复备份；提供“清 `_AutoGeneratedTranslations.txt`”（`UnityInstaller.cs:20-144`）。
- **XUnity 接入**：官方 5.6.4 `CustomTranslate` GET 单条纯文本 `/api/xunity/{projectId}/translate/v1/{token}?from=&to=&text=`；保留旧 POST 批量 `{from,to,texts,token}` → `{data:{translations}}`；health 返回 `{ok,service,version}`；token 来自 `settings.json`（`LocalBridge.cs:33-138`，`UnityInstaller.cs:162-211`）。
- **翻译提供方**：OpenAI 兼容 `/chat/completions`（默认本地 Qwen 档案 + 远程 DeepSeek 档案 + LibreTranslate 档案）；提示词带日语菜单歧义约束；批量 JSON 数组解析 + 2 次重试 + 逐条回退；429/5xx/网络异常重试；DPAPI 加密 API Key（`Providers.cs`，`Models.cs:22-47`，`Security.cs`）。
- **翻译记忆/术语**：SQLite WAL，确定性 ID = SHA256(project+from+to+source 规范换行)；人工条目优先且 `RememberAuto` 不覆盖；术语在送译前掩码、返回后还原，丢失占位符抛 `TranslationProviderException`；改术语/人工改译会清自动记忆并删 XUnity 自动缓存（`Stores.cs`，`TextProtection.cs`，`TranslationCoordinator.cs`）。
- **OCR 实时翻译**：全屏框选并夹到目标窗口内（≥8×8）；选区相对窗口固定并跟随；最小化/不可见时隐藏 overlay 并暂停；GDI `BitBlt(CAPTUREBLT)` 截屏；32×16 亮度均值签名 + 双帧稳定去抖；Windows OCR；文本未变不重复翻译；透明置顶点击穿透 overlay；底边翻转/水平夹取（纯 `OverlayLayout` 有测试）；每轮临时异常重置去抖并 1.5 s 重试；会话 ID 隔离旧结果（`OcrWindowController.cs:34-210`，`OcrService.cs`，`OverlayLayout.cs`）。
- **全局交互**：`Ctrl+Alt+O` 注册（目标在前台时打开框选；OCR 中再按停止并恢复主窗口）；最小化到托盘（双击/右键恢复）；`--data-dir`/`LINGUAFORGE_DATA_DIR`；`Security.NewToken` 48 hex。
- **UI**：左侧 Tab 导航六页：概览、翻译途径、翻译记忆、术语表、Unity 注入、OCR 实时翻译；白色卡片/青色强调的统一视觉；overview 三 KPI + 起步顺序；状态栏每秒刷新。
- **工程**：`global.json` 锁 SDK 9.0.203；`Directory.Build.props` 开 nullable/最新 LangVersion/确定性；三份 `packages.lock.json`；README 记录 34 测试与实机验证（Mono 端到端/OCR 真窗口/Qwen）；CI 只做锁定 restore + Release build + test（不下载 runtime）。

### 1.3 当前数据流（v0.11）

```text
                        ┌────────────────────────────── WPF MainWindow (code-behind) ─────────────────────────────┐
                        │ Providers页        Memory/Glossary页          Unity页                 OCR页                  │
                        └───┬──────────────────────┬───────────────────────┬───────────────────────┬────────────────┘
                            │ 直接改 Settings      │ 直接调 Store；          │ GameDetector→         │ new OcrWindowController
                            │ + ProviderRouter    │ 手动清 XUnity 缓存      │ UnityInstaller        │ → picker/overlay/GDI
                            ▼                     ▼                        ▼                       ▼
  settings.json ◄── SettingsStore ──► linguaforge.db (TM + glossary)   installs.json         ScreenCapture→OcrService
  (全局语言/端口/token/提供方)        ▲            ▲                      │                     │
        ▲              ▲              │            │                      ▼                     ▼
        │              │              │            │              <游戏目录>/BepInEx/...   TranslationCoordinator
        │              │              └────┬───────┴──────────────────────┘                     │
        │              │                   │                                                    ▼
        │              └────────── LocalBridge (Kestrel, 127.0.0.1) ──────────────────────► TranslationCoordinator ──► ProviderRouter ──► HTTP
        └────────────────────────────── XUnity (游戏进程) ──GET /api/xunity/{projectId}/translate/v1/{token}──┘                 （OpenAI 兼容 / LibreTranslate）
```

要点：**两条翻译入口**（XUnity 经桥、OCR 直接调 Coordinator）共用同一 `TranslationCoordinator`；**三个消费者共享同一可变 `AppSettings`**（提供方页、Unity 页、OCR 页）；**项目上下文只存在于 projectId 字符串里**，UI 从不按项目切换。

### 1.4 本次实测的基线

| 命令 | 结果 |
|---|---|
| `dotnet --version` | `9.0.203` |
| `dotnet build LinguaForge.sln -c Release --no-restore` | 成功；**0 warning / 0 error**；约 3.1 s |
| `dotnet test LinguaForge.sln -c Release --no-build --no-restore --verbosity minimal` | **34 通过 / 0 失败 / 0 跳过**，约 3 s；30 Fact + 1 Theory×4 |
| 临时 harness（`%TEMP%\lf-audit-verify`，引用 Release Core DLL） | 复现 F-01、F-02、F-14；验证 F-08 的异常类型（见 §10） |

未执行：GUI 手动走查、真实游戏安装、`scripts/fetch-unity-runtime.ps1`、`scripts/build-release.ps1`、OCR 实机。凡涉及窗口/DPI/焦点/真实模型的结论在文中均标注“代码证据/推断”，不冒充实测。

---

## 2. 关键耦合与债务（为什么现在不能直接把功能往上堆）

### C-01 `MainWindow` 是事实上的 Application Service / 控制器 / 事务状态机

- 745 行 code-behind 中约 60+ 个事件处理器直接调用 Store、Router、Detector、Installer、OcrController；没有 ViewModel，状态字段 `_gameInfo`、`_selectedMemoryEntry`、`_selectedGlossaryEntry`、`_ocrController`、`_installing` 就是 UI 与业务之间的事实状态（`MainWindow.xaml.cs:17-28, 100-131, 183-745`）。
- 安装的事务状态 = `_gameInfo` + `AllowOverwriteBox`；`HasExistingLoader` 不是安装瞬间重新检测的，而是上次分析时的快照（见 F-03）。这是 F-03 的结构性根因。
- **影响**：每个功能页都改同一个文件；并行开发会互相冲突；不能做无 UI 的端到端用例；UI 线程承担数据库、文件复制、哈希、删文件。

### C-02 领域规则写在 UI 里（缓存失效 / 术语影响范围）

- `ClearXUnityGeneratedCaches()`（`MainWindow.xaml.cs:369-375`）遍历 `Installs` 删所有游戏的 `_AutoGeneratedTranslations.txt`；被 `MemorySaveManual_Click`、`MemoryDelete_Click`、`MemoryClearAuto_Click`、`GlossaryAdd/Update/Delete` 直接调用（同文件 `383, 394, 406, 451-452`）。
- `InvalidateAutoForGlossaryChange()` 直接 `Memory.ClearAuto()`（无 project 参数，清全库所有项目的自动译文）再删所有缓存。
- **影响**：任何非 UI 入口（桥、OCR、未来的批量重译/导入）改记忆或术语时**不会**触发缓存失效；失败被 `catch { }` 吞掉、无报告；作用域无法按项目收窄。应抽成 `WorkspaceService` + `IXunityCacheInvalidator` 事件/用例，UI 只展示结果。

### C-03 一份全局可变 `AppSettings` 充当跨功能总线

- `AppSettings` 同时保存端口、token、`SourceLanguage`/`TargetLanguage`、`ActiveProviderId`、`Providers`、OCR 参数（`Models.cs:6-53`）。
- Unity 安装会把页面的源/目标语言写回全局（`MainWindow.xaml.cs:551-557`）；OCR 保存设置也会写回同一对语言（`659-660`）；Provider 测试用同一对语言（`301-302`）；桥的默认 `from/to` 也读它（`LocalBridge.cs:71-72, 118-119`）。
- 桥线程在请求里读 `_settings.Value.ActiveProvider`（`TranslationCoordinator.cs:65`）并枚举 `Providers`；UI 线程同时可以 `Providers.Add/Remove`、改属性、`JsonFile.Save` 序列化整对象（`MainWindow.xaml.cs:259, 269, 282`；`Stores.cs:40-47, 75`）→ **无同步的并发读写**；`JsonFile.Load` 损坏时静默重置 token（F-10）。
- **影响**：语言改一处动三处；已安装的 XUnity INI 不随设置更新（F-09）；设置无快照/版本，无法判断“这次翻译用的是哪套配置”；测试难隔离。

### C-04 没有 Project 实体，项目身份是“路径哈希 + 魔法字符串”

- `GameDetection.cs:62-63` 用路径生成 `projectId`；无 `projects` 表（`Stores.cs` 只有 translations/glossary，`Installs` 存 `ProjectId`）；OCR 固定 `OcrProjectId = "ocr-live"`（`Models.cs:17`）。
- 移动/重命名游戏目录 → `projectId` 变化 → 旧 TM 成为孤儿、`installs.json` 按路径找不到记录、XUnity 配置里的旧 projectId 仍指向旧记忆；OCR 文本跨游戏混在 `ocr-live`。
- 术语 `GlossaryEntry` 无 `ProjectId`（`Models.cs:90-100`；`Stores.cs:344-355` 建表无 project 列）→ 一个游戏的术语影响所有游戏；改术语清全库自动 TM。
- **影响**：“工作台”的核心是“当前项目”；没有这个实体，UI 再多卡片也还是工具堆（见 §4.3）。

### C-05 静态/UI 绑定导致不可注入、不可无界面测试

- `OcrWindowController` 构造拿的是具体 `AppServices`（`OcrWindowController.cs:13, 28-31`），内部直接 `new RegionPickerWindow`、`new OcrOverlayWindow`、`ScreenCapture.Capture`、`OcrService.RecognizeAsync`（静态）、`NativeMethods.*`、`Application.Current.Dispatcher`（`186-194`）。OCR 循环只能靠真实窗口 + 真实计时器测。
- `UnityInstaller` 是静态类；`RuntimeRoot` 读环境变量；`InstallAsync` 直接 `Directory.GetFiles`/`File.Copy`/`Security.Sha256File`；`GameDetector` 也是静态。想测失败回滚/中途取消只能造文件系统故障。
- 全 Core 只有 `ProviderRouter.TranslateAsync` 是 `virtual`（测试里 `FakeRouter` 继承）；其余没有接口。→ v0.12 需在 4 条主线上引入最小接口，而不是继续加 `static`。

### C-06 提供方多态靠 `Kind` 字符串 if/else，能力/语言映射/提示词全在中心

- `Providers.cs:34-37` 是唯一分派点；`BuildSystemPrompt` 硬编码日语菜单规则（`67-72`）；`LanguageCodes.Normalize` 把 `zh-CN` 等原样发所有提供方；LibreTranslate 直接收 `zh-CN`（实际实例常要求 `zh`/`zh-Hans`，属高风险假设）；新提供方必须改这个 307 行文件。
- 提示词模板、批量大小、是否支持上下文、是否使用语言名、重试策略都没有数据化；`ProviderProfile` 无 capabilities。
- 测试用 `FakeRouter` 覆盖整个 `TranslateAsync`，真实 HTTP 解析只在少量 Handler 桩下测。

### C-07 数据访问形状：每操作新连接 + 无批量 + 无分页 + 无迁移

- `SqliteSupport.Open` 每次 new + open + `PRAGMA busy_timeout=5000`；`Pooling=false`（`Stores.cs:78-103`）。
- `TranslationStore.Find`（`167-180`）无锁、每项一条连接；`RememberAuto`（`182-241`）每项独立事务/连接；`TranslationCoordinator` 对 N 个缺失项跑 N 次 Find + N 次 RememberAuto（`TranslationCoordinator.cs:49-79`）。旧 POST 一次最多 200 条 → 最坏约 400 次连接/事务。
- UI 线程：`DispatcherTimer` 每秒 `Memory.Count`（`MainWindow.xaml.cs:34-35, 151-166` → `Stores.cs:315-327`）；每次搜索按键 `Snapshot()` 全表加载 + LINQ 过滤（`MainWindow.xaml.cs:321-347, 362-365` → `Stores.cs:297-313`）。
- 无 `PRAGMA user_version`/迁移、无分页、无导出、无保留策略；schema 只有 `CREATE TABLE IF NOT EXISTS`（`Stores.cs:123-146, 343-355`）。
- **影响**：规模上去后 UI 卡顿、并发请求 `SQLITE_BUSY`/UI 定时器异常；v0.12 要加 projects/术语归属/新字段时无迁移机制，升级可能丢数据。

### C-08 桥与安装/配置渲染互相咬合，版本号多处漂移

- `LocalBridge` 同时做路由、token 校验、JSON 验证、默认语言、错误映射（502/500）、`LastMessage` 状态（`LocalBridge.cs:56-138`）；依赖具体 `SettingsStore`+`TranslationCoordinator`。
- 安装器直接拼出 XUnity URL 与 INI（`UnityInstaller.cs:162-211`），包括端口、token、projectId；改端口/语言后没有“重新生成/应用到已安装游戏”的路径（见 F-09）。
- 版本：`LinguaForge.Core.csproj:7`、`LinguaForge.App.csproj:9`、`LocalBridge.ProductVersion`（`LocalBridge.cs:15`）、`scripts/build-release.ps1:3`、README、`app.manifest` 的 `assemblyIdentity`（1.0.0.0）各自为政；`/api/health` 的 version 只跟常量走（F-20）。

### C-09 没有作业（job）/事件/诊断模型，也没有单实例

- 安装/卸载是同步文件 I/O（`UnityInstaller.cs:49-85, 110-144`）；从 UI 调用即阻塞 UI 线程（`MainWindow.xaml.cs:560-561, 586`）；没有取消、进度条、失败恢复；`_installing` 只防重入安装，不覆盖卸载。
- 没有日志文件、结构化诊断、request id；`LocalBridge.LastMessage`/`LastActivityLocal` 是唯一可观测状态且会被并发请求互相覆盖（`LocalBridge.cs:23-24, 74, 83-89, 121, 135-136`）；错误正文会被截断后原样回给 XUnity/UI。
- 没有 mutex/单实例（grep `Mutex|SingleInstance|NamedPipe` 为空）；第二个实例会共享数据目录并争同一端口。
- 后台 OCR 状态只靠 `StatusChanged` 文本事件；`MainWindow` 每秒重写 `FooterStatusText`，会把启动错误/热键提示冲掉（F-19）。

### C-10 测试形状：纯逻辑/快乐路径强，状态机/失败路径/并发/UI 弱

- 已有 34 用例覆盖：布局几何/DPI、OCR 文本归一、签名稳定性、提供方 HTTP 解析/重试/回退、桥 POST/GET/缓存/人工优先、协调器缓存/占位符、安装器快乐路径 + “无备份的改动文件被保留”、设置/DPAPI、TM 持久化。**没有**：卸载“有备份且被用户改动”、安装中途失败回滚、并发桥请求、设置损坏/并发、超时归类、迁移、OCR 会话循环、UI。
- 测试工程引用 App（WPF），因此全部测试依赖 Windows 桌面；其中 `WorkAreaForScreenPoint_ReturnsUsableMonitorBounds` 依赖真实显示器（`OcrLogicTests.cs:38-45`），在无桌面 CI 上可能抖（当前 windows-latest 通过）。

---

## 3. 缺陷与风险清单

### 3.1 总表（按优先级）

> 状态：**已复现**＝临时 harness 实际跑出；**代码证据**＝静态路径确定；**推断**＝并发/环境相关。行号对 `K:\翻译软件` @ `d648b3b`。

| ID | 等级 | 问题（状态） | 关键证据 | 修复方向（归属域） |
|---|---|---|---|---|
| F-01 | P0 | 卸载时“保留”的用户改动被原备份覆盖（已复现） | `UnityInstaller.cs:121-137` | 保留改动就不恢复备份；按文件状态机处理（D3） |
| F-02 | P0 | 安装/更新非原子：失败留半成品且无 registry；更新先卸后装（已复现） | `UnityInstaller.cs:32-37, 49-87`；`110-144` | InstallJournal/plan/staging/rollback；更新单计划（D3） |
| F-03 | P0 | 安装目标用过期 `_gameInfo`；`allowExistingLoader: true` 绕过重检（代码证据） | `MainWindow.xaml.cs:489-533, 560-561`；`UnityInstaller.cs:24-25` | 点击时 fresh Detect + 路径一致性 + 传真实 checkbox（D3+D5） |
| F-04 | P1 | `AppSettings` 无快照/锁，桥读时 UI 可改 List；表单校验失败前已改活对象（推断+代码） | `TranslationCoordinator.cs:65`；`LocalBridge.cs:71-72, 118-119`；`MainWindow.xaml.cs:208-244, 259, 269, 282` | 不可变 `SettingsSnapshot` + 单写者 `Update`；表单用草稿对象（D2+D1） |
| F-05 | P1 | 退出时 sync-over-async：桥有活动连接时可能挂死（推断） | `App.xaml.cs:43-47`；`AppServices.cs:62-65`；`LocalBridge.cs:142-151` | `Task.Run` 包装 + 超时；或 async Closing；不阻塞 Dispatcher（D5+D1） |
| F-06 | P1 | N+1 SQLite + 每项事务；UI 1 秒/按键查库 | `TranslationCoordinator.cs:49-79`；`Stores.cs:95-103, 167-180, 182-241, 297-327`；`MainWindow.xaml.cs:34-35, 151-166, 362-365` | 批量 FindMany/RememberAutoMany 单事务；分页查询；timer 去 DB（D2+D1） |
| F-07 | P1 | 每次调用新建 `HttpClient`；批量失败逐个串行回退；无 token/条数预算 | `Providers.cs:39-44, 74-78, 105, 146-154, 159-161` | 共享 handler/Client 工厂；批量预算；有界并发；适配器（D1） |
| F-08 | P1 | 超时/单条解析异常不是 `TranslationProviderException` → 桥 500 而非 502（已复现异常类型） | `Providers.cs:267-291, 179-191`；`LocalBridge.cs:86-90, 133-137` | 统一 ProviderError 分类/包装；区分可重试（D1） |
| F-09 | P1 | 全局单一语言对；已安装 XUnity 配置不随设置更新；改 OCR 也会改 Unity 语言 | `Models.cs:10-11`；`MainWindow.xaml.cs:551-560, 659-660`；`LocalBridge.cs:116-119`；`UnityInstaller.cs:162-210` | 语言对归项目；提供“应用到已安装游戏”；桥默认读项目（D2+D3） |
| F-10 | P1 | 设置损坏→静默重置 token/配置→已安装 XUnity 401；端口冲突无 UI 恢复；无单实例 | `Stores.cs:17-38, 55-73`；`AppServices.cs:52-58`；`MainWindow.xaml.cs:123-130`；`LocalBridge.cs:33-54` | 备份/提示/重生成 token 并同步安装配置；端口重试 UI；命名 mutex（D2+D5+D1） |
| F-11 | P1 | 安装/卸载在 UI 线程同步执行；无取消/作业状态；进度几乎看不到 | `UnityInstaller.cs:49-68, 110-144`；`MainWindow.xaml.cs:548-573, 583-594` | 异步执行 + IProgress + CTS + Journal；job 卡片/取消（D3+D5） |
| F-12 | P1 | 术语/自动记忆全局：改术语 `ClearAuto()` 清全库；记忆页不刷新；清空消息被覆盖 | `Stores.cs:279-295, 344-355`；`MainWindow.xaml.cs:449-455, 457-483` | 术语加 project 作用域；按项目/受影响条目的失效；UI 事件刷新（D2） |
| F-13 | P1 | 无 projects 表；路径哈希即身份；`ocr-live` 魔法值；移动目录=新项目 | `GameDetection.cs:62-63`；`Models.cs:17`；`Stores.cs:446-479` | `projects` 表 + 稳定 id + 路径可编辑/重新关联；ocr 归属（D2+D0） |
| F-14 | P2 | 术语掩码在结构占位符之后执行，可破坏 `⟦N⟧`（已复现） | `TextProtection.cs:46-68`；`Restore` `10-21` | 不透明占位符 + 术语掩码不扫描占位符；或先术语后结构（D1） |
| F-15 | P2 | OCR `Stop()` 不等待循环、提前 Dispose CTS、跨会话共享 `_targetHwnd`/`_lastOcrText`；`_loop` 从未被 await | `OcrWindowController.cs:16-22, 51-56, 70-75, 196-210` | 每会话不可变上下文 + 单循环 owner + 可等待 Stop（D4） |
| F-16 | P2 | OCR 设置后台实时读取与“下次会话生效”文案不符；overlay 首次定位用旧显示器 DPI；picker 用 WPF DIP 虚屏 | `OcrWindowController.cs:117, 129, 140, 153-155, 232-235`；`386-410`；`MainWindow.xaml.cs:665` | 会话开始时快照 options；DPI 由目标显示器计算；明确热更新字段（D4） |
| F-17 | P2 | 变化签名 = 32×16 全局亮度均值，小文本变化可能低于阈值；测试只测“半屏变亮” | `OcrService.cs:84-85, 126-166`；`OcrLogicTests.cs:16-35`；默认阈值 `Models.cs:19` | 区域内局部差异/max/边缘特征；真实截图回归样本（D4） |
| F-18 | P2 | Provider 表单：切列表丢未保存编辑；新建即存空档案；测试固定日语、用全局语言；DPAPI 解失败保存会清 key | `MainWindow.xaml.cs:192-203, 266-274, 291-305, 237` | 草稿 + 脏检查/确认；延迟持久化；测试用所选语言（D1） |
| F-19 | P2 | 状态栏/提示被 1 秒 timer 覆盖；Glossary 清空消息被刷新覆盖；文案/死代码漂移 | `MainWindow.xaml.cs:151-166, 449-483, 702`；`MainWindow.xaml:64` vs `131`；`RestartBridgeAsync`、`ProviderKindsDisplay` 未用 | 状态分通道（通知中心/状态栏/持久错误）；清理死代码与文案（D5） |
| F-20 | P2 | 版本 6 处各写；安装不校验运行库清单/无安装后自检；`HasPack` 只看目录存在 | `LocalBridge.cs:15`；两个 csproj；`build-release.ps1:3`；`app.manifest`；`UnityInstaller.cs:18` | `Directory.Build.props` 单一版本 + BuildInfo；manifest 校验 + post-install self-check（G0+D3+D6） |
| F-21 | P2 | 安装/卸载安全边界：卸载不查进程；`ProcessLock` 按“最大 exe 名”匹配；POST 无单条长度上限；token 在 URL path 且无轮换；错误正文回显 | `UnityInstaller.cs:146-160`；`LocalBridge.cs:67-68, 113-115`；`UnityInstaller.cs:207` | 进程按路径/句柄校验；输入上限；错误 code+脱敏；token 重置流程（D3/D1） |
| F-22 | P2 | 无 schema 迁移、无分页/导出/保留；自动 TM 无限增长；`UpdatedAt` 为本地秒级字符串 | `Stores.cs:112, 123-146, 297-313, 343-355` | `user_version` 迁移 + 索引 + 分页/导出；UTC ISO 时间（D2） |
| F-23 | P2 | 没有结构化诊断/日志/导出；并发请求覆盖 `LastMessage`；`Find` 读数未锁 | `LocalBridge.cs:23-24, 74, 83-89`；`Stores.cs:167-180` | `IDiagnosticsSink`（脱敏、requestId）；读也走连接/锁策略；诊断包（D6+D1/D2） |
| F-24 | P2 | 既有语义缺口：`ocr-live` 跨游戏混记忆；`TextProtector` 每术语每次 `new Regex(Compiled)`；`RefreshOcrAvailability` 每次建引擎 | `Models.cs:17`；`TextProtection.cs:56-62`；`MainWindow.xaml.cs:612-625` | 项目归属；缓存/合并 Regex；OCR 引擎复用/缓存（D2/D1/D4） |

### 3.2 P0 详述与复现

#### F-01 — 卸载：被用户改动的文件先“保留”再被原始备份覆盖（数据丢失）

- **代码路径**：`UnityInstaller.UninstallAsync` 的循环先判断 `current == file.Sha256` → 删除；`AutoTranslatorConfig.ini` → 强制删除；否则 `changed++` + 报告“保留被改动过的文件，不自动删除”（`UnityInstaller.cs:121-130`）。随后**无条件**执行 `if (BackupPath 存在) File.Copy(backup, dest, overwrite: true)`（`132-137`）。当该文件安装前原本存在（因此有备份）且安装后被用户修改时，报告“保留”，实际内容被旧备份覆盖。
- **临时 harness 输出（Case A）**：
  - 游戏目录预置 `winhttp.dll = old-loader`；安装 pack 后把 `winhttp.dll` 改成 `USER EDIT AFTER INSTALL`；调用 `UninstallAsync`。
  - 返回摘要：`已移除/撤销 3 个文件，恢复 3 个原文件；1 个文件因安装后被修改而保留。`
  - 实际 `winhttp.dll` 内容：`old-loader`（**不是**用户改动）。→ `BUG_CONFIRMED=True`
- **为什么现有测试没抓住**：`Uninstall_PreservesFilesModifiedByUser` 只在没有备份的干净安装上改 `doorstop_config.ini`（`GameInstallationTests.cs:150-171`）；`ExistingLoader_...` 测试改的是无备份或未在卸载前修改（`99-147`）。两个条件没有交叉。
- **修复**：给循环引入 `keptUserModified` 标记；仅当文件被我们删除（哈希一致或配置）或已缺失时才恢复备份；`keptUserModified` 时保留改动、不动备份，摘要单列“保留 N、恢复 M”。补测试：已有加载器 → 安装 → 改文件 → 卸载 → 断言改动仍在、摘要一致、其余恢复。
- **验收**：上述回归测试；再跑现有 `GameInstallationTests` 全绿。

#### F-02 — 安装/更新非原子，失败后半成品无记录

- **代码路径**：`InstallAsync` 若有旧记录，**先** `await UninstallAsync(...)`（`UnityInstaller.cs:32-37`），再逐文件 `File.Copy(source, dest, true)`（`49-68`），全部结束才 `registry.AddOrReplace(record)`（`84`）。无 journal、无 staging、无 rollback；循环内只有 `ct.ThrowIfCancellationRequested`，而 UI 调用不传 token。`UninstallAsync` 同样边删边恢复，最后才 `registry.Remove`（`115-140`）。
- **临时 harness 输出（Case B）**：pack 含 `a.txt/b.txt/c.txt/winhttp.dll`；游戏目录 `b.txt` 预置为只读。安装在第 2 个文件失败：`UnauthorizedAccessException: Access to the path ...\b.txt is denied.`；随后：`registry record after failure = null`；`leftover a.txt exists=True content=new-a`；`winhttp.dll/c.txt` 不存在。→ 半成品 `a.txt` 留在游戏目录，且无记录可卸载。
- **影响**：磁盘满、权限、杀软占用、`registry.AddOrReplace` 失败、进程被杀都会留下“装了但没人知道”的文件；更新场景更糟——旧安装已先被撤销，失败后游戏既没有旧注入也没新注入。
- **修复（D3）**：`InstallPlan` + `InstallJournal` 持久化（每文件阶段、备份位置、原状态）→ 在同一卷 staging 目录写临时副本并校验 → 逐文件原子替换（`File.Replace`/同卷 Move）→ 全部成功写 registry → 失败按反向日志回滚（恢复备份/删新建）→ 启动/打开项目时 `RecoverPendingAsync`。更新改为单计划（不先卸载）：基于旧记录做“替换/保留用户改动”决策。`UninstallAsync` 同样按文件记录进度，可重入。
- **验收**：故障注入每个文件位置（只读/占位目录/取消）→ 原目录与 registry 恢复到安装前；更新失败 → 旧安装可用；模拟崩溃遗留 journal → 下次启动可恢复。

#### F-03 — 安装目标可能不是当前路径；已有加载器保护只在 UI 且使用过期快照

- **代码路径**：`_gameInfo` 只在 `AnalyzeGame()` 设置（`MainWindow.xaml.cs:502-524`）；`UnityInstall_Click` 在 `_gameInfo == null` 时才分析，否则直接用旧对象（`529-533`）；`GamePathBox` 没有 `TextChanged` 联动（XAML `MainWindow.xaml:254` 无事件）。安装调用**硬编码** `allowExistingLoader: true`（`560-561`）。Core 的校验只信传入 `game.HasExistingLoader`（`UnityInstaller.cs:24-25`），而该字段来自分析时快照。
- **失败场景**：先分析 A（无 loader）→ 手动在路径框改为 B → 点击“安装 / 更新注入”：确认框显示 A 的路径（细心用户可发现），但程序仍向 A 写入；若 B 有加载器，A 的 `HasExistingLoader=false` 使复选框校验不触发，`true` 又直接传到 Core。反过来 A 安装后 `_gameInfo.HasExistingLoader` 仍为 false，直到重新分析；更新时“已有加载器”提示与真实状态脱节。
- **修复**：点击安装时以 `GamePathBox.Text` 重新 `Detect`，若与 `_gameInfo` 不同则更新/要求确认；`allowExistingLoader` 传 `AllowOverwriteBox.IsChecked == true`（绝不能常量 `true`），Core 内部再 fresh check；显示 fresh 路径；安装后刷新 `_gameInfo`；卸载按规范化路径匹配（当前 `Installs.Find(GamePathBox.Text)` 对尾斜杠/大小写敏感，见 `UnityUninstall_Click` `576-581`）。
- **验收**：单测（VM 层）+ 手动：改路径后点安装不会写旧目录；未勾选时带 loader 的目标被拒；空 loader 误报为零。

### 3.3 P1 重点说明（补充总表）

**并发与状态（F-04/F-05/F-10）**
- 把 `AppSettings` 当“快照”读的只有代码自觉，没有同步：`SettingsStore.Value` 是公开可变对象（`Stores.cs:50-76`）；`JsonSerializer.Serialize` 与桥线程 `ActiveProvider` 枚举可能同时发生。v0.12 用不可变 `SettingsSnapshot` + 原子 `Update(Func<...>)`（深拷贝 provider 列表），桥与管线只拿快照；表单编辑 `ProviderProfile` 的副本，校验通过后一次提交（顺带修 F-18 的“校验失败前已改活对象”，`MainWindow.xaml.cs:231-242`）。
- 退出：`App.OnExit` 在 UI 线程 `.GetAwaiter().GetResult()`（`App.xaml.cs:43-47`）等 `Bridge.StopAsync` → 若 Kestrel 有活动连接而 await 捕获了 `DispatcherSynchronizationContext`，续体排队等 UI 线程、UI 线程等续体 → 卡死。用 `Task.Run(...).Wait(TimeSpan.FromSeconds(5))` 或改为窗口 `Closing` 的异步取消流程；这属于“潜在”，本次未做 GUI 复现，但路径确定。
- 恢复：`JsonFile.Load` 损坏 → 备份 `.bad-<秒>` → 删文件用默认设置（新 token）；已安装游戏的 `AutoTranslatorConfig.ini` 仍带旧 token → XUnity 401。建议保留并提示用户“设置已损坏已备份”，提供“重置桥令牌并同步所有已安装配置”动作；端口冲突在启动失败后提供重试/换端口 UI（`RestartBridgeAsync` 已存在却未接 UI，`AppServices.cs:52-58`）；加每 data-dir 一个命名 mutex。

**性能与错误（F-06/F-07/F-08）**
- `TranslationCoordinator` 的批量路径可用新仓储 API 变成：一次 `FindManyAsync` → 内存里判重/去重 → 一次 `RememberAutoManyAsync` 事务（跳过 manual，同事务写入）；UI 的 timer 不应查库（由 `WorkspaceService.Changed` 事件推送计数），列表用 `QueryAsync(page)` 而不是 `Snapshot()`。
- `ProviderRouter` 每次 `MakeClient` 新建 `HttpClient`（默认 handler 不复用连接），批量回退对每条再建一个 client、串行 N 次往返；建议 `ProviderRegistry` 持有一个长生命周期 `SocketsHttpHandler`，测试仍可注入 handler；`BatchPlanner` 按 `ProviderCapabilities` 限额；批量失败回退要有上限/并发而不是无限串行。
- 超时：`HttpClient.Timeout` 抛 `TaskCanceledException`（harness 验证：`caught type = System.Threading.Tasks.TaskCanceledException`，`is TranslationProviderException = False`）；`SendWithRetryAsync` 只 catch `HttpRequestException`（`Providers.cs:278`）；`LocalBridge` 的 `OperationCanceledException when (ctx.RequestAborted.IsCancellationRequested)` 不匹配客户端超时 → 落到 `catch Exception` → 500 “内部错误”。`OpenAiSingleAsync` 的 `JsonException/KeyNotFoundException` 也未包装。统一改为 `ProviderError { Code, UserMessage, Retryable }`，桥映射为 502 + 稳定错误码；取消（调用方中止）保持 499/不记错误。

**领域范围（F-09/F-12/F-13）**
- 语言：目标设计是 `Project.Languages`；UI 保存当前项目语言；安装器用项目语言生成配置，并提供“应用到已安装游戏（重写 INI）”动作；`LocalBridge` 不应长期以 XUnity 查询参数覆盖项目配置（或至少把 query 与 project 的一致性强校验并记录）。
- 术语：`glossary` 加 `project_id TEXT NULL`（NULL=全局，迁移保留旧行为）；`GlossaryMutation` 显式 scope；改术语后的失效先计算影响（至少 `ClearAuto(projectId)`，理想是按受影响 source），返回 `InvalidationReport`，UI 显示“清除 N 条自动记忆、M 个缓存文件、K 个失败”；记忆页应响应事件刷新。`ClearAuto()` 无参全清只保留为“清理全部自动记忆”的显式危险操作。
- 项目：见 §4.4。现有 `projectId` 值必须保留，避免孤儿；旧数据按 `installs.json` 的 `ProjectId` + `translations` 的 distinct `project_id` + `ocr-live` 回填 `projects` 表；新增项目用同名算法或 GUID（建议新项目 `p_<guid>`，旧值兼容读取）。路径变为可编辑字段；允许“重新关联目录”（保留 `Id`，更新 `GamePath`/`InstallRecord` 键）。

**安装体验（F-11）**
- 把复制/哈希/卸载放到后台线程，`IProgress<InstallProgress>` 节流上报（阶段/已完成/总数/消息）；提供取消（`CancellationToken` 从 UI 传到 Core）；UI 用“作业卡”显示进度、成功/失败/回滚结果与日志路径；安装期间锁定该项目操作，卸载同样受保护（当前 `_installing` 只挡安装）。

### 3.4 P2 / UX / 安全与一致性（补充）

- **F-14 已复现**：`TextProtector.Prepare("{0}", [术语 "0"→"零"])` → `prepared.Text = ⟦⟦1⟧⟧`，`Tokens = {⟦0⟧→{0}, ⟦1⟧→零}`；`Restore("译 " + prepared.Text)` 抛 `TranslationProviderException: 翻译未保留受保护占位符 ⟦0⟧`。原因：结构占位符先插入（`TextProtection.cs:46-54`），术语正则再扫描整个文本（`56-68`），命中占位符内的数字。修复：占位符改成不含可匹配字符/带哨兵或把术语替换放到结构保护之前并对结果做不动点处理；加该回归测试。另：每个术语每次调用都 `new Regex(..., Compiled)`（`59-61`），应缓存或复用。
- **F-15/F-16/F-17 OCR**：`Stop()` 只是 cancel + dispose + 关 overlay（`OcrWindowController.cs:196-210`），不等待 `_loop`（字段 `17` 从未 await）；旧循环可能在新的 `SelectAndStartAsync` 已覆盖 `_targetHwnd/_relativeX/_width/_height/_lastOcrText` 后仍读共享字段；`_cts.Dispose()` 与仍在用 token 的 `Task.Delay` 竞态。建议 `OcrSessionContext` 不可变、循环只读它；Stop 返回/等待 `loop` 完成（带超时）；`_lastOcrText` 归会话。设置：`LoopAsync` 每轮读 `_services.Settings.*`（`117, 129, 140, 153-155`），而 UI 文案说“对下一次 OCR 会话生效”（`MainWindow.xaml.cs:665`）；实际除字号外都会在下一轮生效，且保存六个字段不是原子的 → 可能出现半新半旧。会话开始时快照 `OcrOptions`；明确“立即生效”的字段单独处理。DPI：`ApplyGeometry` 用 `GetDpiForWindow(overlay 自己的 hwnd)`（`390-391`），overlay 初始在 `(-10000,-10000)`，跨 DPI 显示器首次定位用的是旧缩放；应由目标区域/目标显示器取 DPI，再算 DIP。
- **F-17 去抖**：`GridWidth=32, GridHeight=16` 的全局平均（`OcrService.cs:84-85, 126-166`）；变化阈值默认 `0.018`（`Models.cs:19`）。大面积改字能过，小区域改一个字/光标变化可能被 512 格平均稀释；阈值对选区大小敏感。建议改为每格差值统计（变化格占比 + max）或行级差值，并用录制的真实 OCR 帧做 golden 回归；至少加入“小字变更”的合成测试（现有只测 64×32 半屏变亮，`OcrLogicTests.cs:16-35`）。
- **F-18 Provider 表单**：切换列表项用新对象覆盖输入框（`MainWindow.xaml.cs:192-203`）且无脏检查；`ProviderNew_Click` 直接 `Settings.Providers.Add` + `SaveSettings`（`266-274`）把空 BaseUrl/Model 档案持久化；`ProviderTest_Click` 固定输入 `こんにちは、世界！` 且用全局 Source/Target（`291-305`）；`PopulateProfileFromFields` 第 237 行在 DPAPI 解不出旧 key（跨用户/损坏）时会把空字符串写回保存。修复：表单草稿 + 保存前校验，切换时确认；不自动保存新建直到首次保存；测试用表单所选语言；key 用“未修改则保留原 `ApiKeyProtected`”哨兵。
- **F-19 状态/文案**：`UpdateRuntimeStatus` 每秒重写 `FooterStatusText`（`151-166`），覆盖启动错误（`123-130`）、热键提示（`702`）、最小化提示（`88`）等；`GlossaryAdd_Click` 里 `InvalidateAutoForGlossaryChange()` 设置清空摘要后立刻被 `RefreshGlossary` 的计数覆盖（`449-463`）；`GlossaryUpdate` 同。概览文案“点击「测试当前途径」”（`MainWindow.xaml:64`）与按钮“测试当前输入”（`131`）不一致。`RestartBridgeAsync`、`ProviderKindsDisplay`、`Changed` 事件、`useCache=false` 路径当前没有任何调用方（grep 证据）。处理：常驻消息与瞬时 toast 分通道；清理/接线死代码。
- **F-20 版本/运行库**：版本值见 `LinguaForge.Core.csproj:7`、`LinguaForge.App.csproj:9`、`LocalBridge.cs:15`、`scripts/build-release.ps1:3`、README、`app.manifest`（`assemblyIdentity version="1.0.0.0"`）；升级 0.12 要同步 6 处。建议 `Directory.Build.props` 的 `VersionPrefix` 单一来源 + `BuildInfo.Version` 注入；`/api/health` 与 AssemblyInformationalVersion 用测试对齐。`HasPack` 仅 `Directory.Exists`（`UnityInstaller.cs:18`）；安装不校验 `RUNTIME_MANIFEST.txt`/关键 DLL 哈希，也没有安装后自检（设计文档 §4.5 未实现）。建议发布物/运行库 catalog 带 SHA-256+版本；安装前校验关键文件，安装后重算并上报。
- **F-21 安全/输入边界**：GET 限制 text≤8000（`LocalBridge.cs:113-115`）但 POST 只限 200 条、单条无上限（`67-68`）；`TokenOk` 在 expected 为空时直接 `return true`（`96`）；token 是全局长期值、写在游戏目录 INI 的 URL path（`UnityInstaller.cs:207`），没有重置入口；`error: <provider message>` 会把上游响应片段回给 XUnity（`131`）。建议 POST 单条 ≤8000、总字符/总时长预算；空 token 视为未初始化拒绝；`/api/xunity` 错误返回稳定 code 而不是上游正文；增加 token 重置并重写安装配置。风险等级因仅回环而低，但 v0.12 联网/远程 API 场景应收紧。
- **F-21b 进程锁**：`ProcessLock` 只查安装前、按 `ExecutableName`（最大 exe 名）匹配同名进程（`UnityInstaller.cs:29-30, 146-160`；`GameDetection.cs:53-57`），可能误伤同名无关进程或漏掉真实游戏；`UninstallAsync` 完全不查进程。建议 `IProcessProbe`：按可执行完整路径/开始时间匹配，安装和卸载都检查；UI 显示具体 PID/路径。
- **F-22 数据生命周期**：无迁移、无分页、无导出/导入、无保留；`UpdatedAt` 是 `DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss")`（本地时间秒级，`Stores.cs:112`），排序尚可行但不适合跨时区/审计；`RememberAuto` 每次写 `Changed` 事件但无订阅者。建议 `UpdatedAt` 迁为 UTC ISO-8601（迁移读旧值），`QueryAsync` 分页，v0.12 提供 CSV/JSON 导出（记忆/术语/项目）作为工作台能力。

### 3.5 测试盲区（按优先级）

1. 卸载：有备份 + 用户改动（F-01）——**当前必现 bug 无用例**。
2. 安装：每个文件失败/取消后的回滚与 journal 恢复（F-02）；更新失败保留旧安装。
3. 路径/状态：改路径后安装、未勾选已有 loader、卸载尾斜杠（F-03）。
4. 提供方：超时异常类型/桥 502（F-08）；共享 handler；LibreTranslate 真实语言码；单条解析异常。
5. 并发：两个请求同时 miss 同一 key（去重/单飞）；桥请求与 UI 改设置并发；`Find` 与写并发。
6. 存储：10k 行分页/批量查询；v0.11 → v0.12 迁移保行；设置损坏/部分字段缺失恢复。
7. OCR：去抖状态机序列（首帧/两帧稳定/连续变化/失败重置/文本回归）；小字变化样本；跨 DPI 首帧；Stop→立即重启 竞态。
8. 桥 wire 合同 golden：POST 400/401/200、GET 401/200 text/plain、502 映射、health 字段与 version。
9. 设备/环境：`WorkAreaForScreenPoint` 依赖真实显示器（`OcrLogicTests.cs:38-45`），CI 无桌面时应跳过而非硬失败。
10. UI：无任何 ViewModel/命令测试；v0.12 引入的 Shell/项目切换/表单脏检查至少要有纯 VM 测试。

---

## 4. v0.12 目标架构：项目中心的工作台

### 4.1 硬约束（不推翻 WPF 项目）

- **保留**：`.NET 9` + WPF（`net9.0-windows10.0.19041.0`）、`LinguaForge.Core`（无 WPF）+ `LinguaForge.App` + `LinguaForge.Tests` 三项目；`AppServices` 手工组合根；现有页面视觉语言（`App.xaml` 的色板/Button/DataGrid/左栏模板）与中文文案；托盘/热键/OCR overlay 的现有交互；现有 XUnity、settings.json、SQLite 数据。
- **不新增**：第三个 src 项目、DI 容器、MVVM 框架、MediatR/事件总线库、新 NuGet（`packages.lock.json` 已锁；如确需，由 lead 一次更新三份锁并说明）。轻量 `ObservableObject`/`RelayCommand` 可手写（<80 行）。
- **兼容优先**：旧公有方法保留为门面（`TranslationCoordinator.TranslateAsync`、`ProviderRouter.TranslateAsync(...handler)`、`GameDetector.Detect` 等），旧测试保持可编译通过；桥 wire 形状不变；旧 `projectId` 值不改写；`settings.json` 只做加字段/缺省，不换文件名。
- **线程规则**：UI 线程不碰 SQLite/文件复制/HTTP；长操作统一 `async Task<T>` + `IProgress<T>` + `CancellationToken`；后台循环只读会话/设置快照，不读 UI 的可变对象。
- **增量落地**：每个域合入时 `dotnet build` 0 警告、`dotnet test` 全绿、旧 UI 可用；旧页面一页页换成新 View，而不是一次性重写 MainWindow。
- **不破坏安全边界**：桥只绑 `127.0.0.1`；API Key 只走 DPAPI；诊断默认不落原文/密钥/token。

### 4.2 分层与依赖方向

```text
┌──────────────────── Presentation（LinguaForge.App，WPF）─────────────────────────────────────────┐
│ Shell（左导航 + 顶部 ProjectBar + 状态条 + 作业/通知中心）                                          │
│ HomeView · Projects/InjectView · ProvidersView · MemoryView · GlossaryView · OcrView · SettingsView │
│ ViewModels（唯一调用 AppServices 用例的地方；不写 SQL/HTTP/文件）   Platform（WPF Dispatcher、GDI）  │
└───────────────────────────────────────────┬──────────────────────────────────────────────────────┘
                                            │ 只调用用例 / 订阅事件
┌──────────────────── Application（LinguaForge.Core，无 WPF）──────────────────────────────────────┐
│ TranslationPipeline · BatchPlanner · WorkspaceService · InstallPlanner / InstallExecutor           │
│ ProviderRegistry · OcrDebounceState · CacheInvalidation · Job/通知模型 · Diagnostics                │
└───────────────────────────────────────────┬──────────────────────────────────────────────────────┘
                                            │ 只依赖契约
┌──────────────────── Contracts（LinguaForge.Core/Contracts）──────────────────────────────────────┐
│ ProjectInfo · LanguagePair · TranslationRequest/Result · ProviderCapabilities/Error                │
│ MemoryQuery/Page · InstallPlan/Journal · OcrSession/OcrOptions · I* 接口（见 §5）                    │
└───────────────────────────────────────────┬──────────────────────────────────────────────────────┘
                                            │ 由适配器实现
┌──────────────────── Adapters（Core 子目录 + App/Platform）──────────────────────────────────────┐
│ Storage：Sqlite 仓储 + 迁移 + SettingsStore 快照    Providers：OpenAI 兼容 / LibreTranslate + HTTP  │
│ Install：RuntimeCatalog / 文件系统事务 / XUnity INI / 缓存失效     Bridge：Kestrel 端点（薄）        │
│ App/Platform：GDI 截屏 · Windows OCR · Win32 窗口/热键/托盘 · WPF overlay presenter · DPAPI        │
└──────────────────────────────────────────────────────────────────────────────────────────────────┘
```

| 层 | 目录（建议） | 可以做 | 禁止 |
|---|---|---|---|
| Presentation | `App/Shell/**`、`App/Views/**`、`App/ViewModels/**`、`App/Platform/**` | 绑定、命令、导航、对话框、把 `AppServices` 注入 VM；把异常映射成 toast/错误条 | 直接 `new SqliteConnection`、直接 `HttpClient`、直接决定失效范围/安装流程 |
| Application | `Core/Translation/**`、`Core/Workspace/**`、`Core/Install/**`、`Core/Ocr/**`、`Core/Bridge/**` | 编排阶段、批次、事务边界、事件、返回结果/报告 | 引用 `System.Windows`、`Microsoft.Data.Sqlite` 具体类、Kestrel 类型（bridge 端点除外） |
| Contracts | `Core/Contracts/**` | 不可变 record、枚举、接口（数据 + 用例） | 任何 IO、任何静态环境访问 |
| Adapters | `Core/Storage/**`、`Core/Providers/**`、`Core/Install/**`（FS 部分）、`Core/Bridge/**`、`App/Platform/**`、`OcrService.cs` 等 | 实现接口；SQL/HTTP/文件系统/Windows API；错误翻译 | 泄漏到 UI 的 DTO 之外的实现类型 |
| Composition | `AppServices.cs`、`App.xaml.cs` | 手工创建并连接实现；给 VM 提供已装配的服务 | 写业务规则 |

**检查方式（D6）**：加一个轻量"分层守卫"测试/脚本：`src/LinguaForge.Core/**` 不出现 `System.Windows`；`App/Views|ViewModels/**` 不出现 `Microsoft.Data.Sqlite`/`System.Net.Http`/`File.Copy`（`App/Platform` 与对话框除外）；`Core/Contracts/**` 不出现 `System.IO`/`System.Net.Http`/`Microsoft.Data.Sqlite`。不做到 100% 形式主义，但能防回退。

### 4.3 “工作台式而非工具堆”：信息架构

**现状诊断**：六个页签都以“工具”命名（翻译途径 / 翻译记忆 / 术语表 / Unity 注入 / OCR 实时翻译），用户必须先学会工具顺序；概览只是静态说明 + 三张 KPI，不会告诉用户“当前项目现在缺什么、下一步点哪里”。语言、记忆、安装、OCR 看起来互不相干，实际共享同一份 `AppSettings` 和项目哈希。改动一处会影响别处（语言对、自动记忆、XUnity 缓存），UI 不解释。

**目标原则（每条都可验收）**

1. **每个画面都回答“我在哪个项目？”** 顶部常驻项目条：`[项目切换 ▾ 名称]`、`[ja → zh-CN]`、`[桥 ●]`、`[提供方 ●]`、`[注入 ● 已安装/未安装/需更新]`、`[OCR ● 会话中]`、`[作业 n]`。切换项目 → 记忆/术语/语言/安装/OCR 归属全部重定作用域；全局页明确标“全局”。
2. **首页 = 下一步行动，不是说明书。** 当前项目卡：状态行 + 1 个主按钮 + 至多 3 个阻塞项（如“还没有测试当前提供方”“缺少 Mono-x64 运行库”“Windows OCR 未安装 ja-JP”“已安装配置与当前语言不一致 → 重写配置”）。阻塞项修复后自动消失，无需读教程。
3. **全局与项目边界可见。** 提供方/端口/token/OCR 引擎参数=全局；语言对/安装/TM/术语归属=项目；术语可选“本项目的术语 / 全局术语”。破坏性动作（清自动记忆、改术语、卸载、重建配置）先显示影响数量并返回报告，不静默。
4. **长操作都是作业。** 安装、更新/回滚、卸载、清缓存、批量重译、导入/导出 → 后台执行、进度、可取消、结果卡 + “查看日志”；完成后首页/项目状态刷新。UI 线程不再被复制 56 个文件或哈希卡住。
5. **状态分层。** 常驻状态（桥/项目/提供方）放顶栏；页内即时反馈（保存成功、清除了 N 条）放页内；可追溯错误进“通知/作业中心”，不写在一个每秒被覆盖的 Footer 上。
6. **高级项渐进展开。** OCR 的高级参数（轮询、阈值、字号、识别语言）折叠在“高级设置”；主区只留：目标窗口、语言、开始/停止框选、当前会话状态/预览。
7. **一个动作一个用例。** “一键汉化/开始工作流”如果 v0.12 要上（取决于 task-1 parity），它应是 Application 层的 `WorkflowService` 顺序调用 ValidateProvider → Detect → Install → (start game 提示) → OCR，并带步骤状态/可恢复，而不是再往 `MainWindow` 里堆一个 200 行 `async void`。

**建议的导航与页面映射（保持现有六项能力，不丢功能）**

| 现有 | v0.12 页面 | 关键变化 |
|---|---|---|
| 概览 | **首页** | 当前项目卡 + 下一步阻塞项/主操作 + 最近作业/活动 + 最近项目（可打开）；不再只是静态文案 |
| 翻译途径 | **模型与提供方** | 档案列表 + 草稿编辑/保存/测试（用表单语言与 `Direct` 模式）+ 连通状态；当前提供方独立于项目（默认） |
| 翻译记忆 | **翻译工作台**（TM） | 默认按当前项目；来源/人工筛选 + 搜索 + 分页；行内查看/改译/删除/重译；人工保存后报告缓存失效；导出/导入 |
| 术语表 | **术语表** | 作用域切换：当前项目 / 全局；改术语前显示“将影响 N 条自动记忆、M 个缓存”；改后报告刷新；不扫空当前选择 |
| Unity 注入 | **项目与注入** | 项目头（路径/引擎/版本）、fresh 分析、安装计划预览、进度/取消/回滚、已安装文件/配置健康、语言与“应用到已安装游戏”、卸载、打开目录；更新不再让用户自己猜勾选框 |
| OCR 实时翻译 | **实时 OCR** | 目标窗口 + 开始/停止主按钮；当前会话状态、预览/历史；高级设置折叠；热键提示与全局状态；字号/浮层样式预设；方向来自当前项目 |
| — | **设置与诊断**（新） | 数据目录、桥端口/token 重置（并同步已安装配置）、单实例/启动行为、日志/诊断包导出、版本/关于、危险区（清全库自动记忆带预览） |

**首页的推荐状态机（纯函数，可测试）**：`ProjectReadiness { hasProvider, providerTested, hasGamePath, runtimePackPresent, installed, configCurrent, ocrLanguagesReady } → NextAction[]`。首页只渲染 `NextAction`（标题、原因、按钮命令、跳转页），不自己判断业务。这样“下一步做什么”有唯一真相，也能被 VM 测试。

**本轮 v0.12 的 UX 范围建议**：先做壳 + 项目条 + 首页 next actions + 作业中心 + 六页抽取/项目作用域；具体 OCR 增强（多行/更多覆盖样式/引擎选择等）和“一键汉化”由 `task-1`/`task-2` 报告挑选，写在各自页面域里，不阻塞底层。

### 4.4 项目与作用域模型

**`Project` 是新的聚合根**（存 SQLite `projects` 表；`GameInfo` 仍可作为检测结果 DTO）：

```text
projects
  id TEXT PRIMARY KEY            -- 新项目 p_<guid>；旧 projectId（g<12hex> / ocr-live）原样保留
  name TEXT NOT NULL             -- 默认目录名/EXE 名，可改
  game_path TEXT NULL            -- 可空（仅 OCR/仅记忆项目）；可编辑、可重新关联
  executable_name, backend, architecture, runtime_pack, unity_version TEXT
  from_lang, to_lang TEXT        -- 语言对归项目
  active_install_id TEXT NULL    -- 指向 install 记录/日志
  created_at, last_opened_at TEXT -- UTC ISO-8601
```

- **兼容旧数据**：新表 `projects` 由 `installs.json` 的 `ProjectId/GamePath`、`translations` 的 distinct `project_id`、`glossary` 旧行（NULL=全局）、`ocr-live` 回填；旧 `projectId` 不改写 → 已安装 XUnity 配置里的 URL 仍指向同一记忆；`InstallRecord` 仍按路径，但增加 `ProjectId` 关联。
- **路径不再等于身份**：`GamePath` 只是项目字段。移动/重命名后可“重新关联目录”（改 `game_path` 并更新 install 记录键；`Id` 不变 → TM/配置 URL 不断）。`GameDetector` 首次注册时仍按旧算法生成 `g...`（或新 `p_`），已存在同路径则复用。
- **`ocr-live`**：保留为内置项目（名称“实时 OCR”），或让 OCR 会话归属“当前项目”（根据目标窗口进程路径匹配；匹配不到落到 `ocr-live`）。首次运行迁移时自动建行。UI 在 OCR 页显示归属项目；不再让不同游戏的 OCR 文本无声混存。
- **术语作用域**：`glossary` 增 `project_id TEXT NULL`（NULL=全局；旧行迁为 NULL，行为不变）。查询 `project_id = @p OR project_id IS NULL`（项目题覆盖/并存策略：同 source 项目条目优先于全局）。改术语后的失效范围：若改项目术语 → 只该项目；若改全局术语 → 所有项目（UI 显示受限数量与影响）。最小实现可先 `ClearAuto(projectId)`；v0.12 若时间够，按“source 包含该术语（且大小写规则匹配）”精确清受影响自动条目，避免全库重译。
- **设置分层**：`SettingsSnapshot` 中保留全局（Port、ApiToken、ActiveProviderId、Providers、OCR 默认值）；语言对从全局移到 `Project.Languages`，旧值作为“默认语言对”仅用于新建项目。所有页面（提供方测试/Unity 安装/OCR）用当前项目语言，不再互相覆盖。
- **迁移节奏（D2）**：启动或首次打开数据目录时：`PRAGMA user_version`（现状 0）→ 备份 `linguaforge.db` 到 `dataDir/backups/db-v0.11-<timestamp>.db` → 单事务：建表/加列/回填/索引 → `PRAGMA user_version = 2` → 提交。失败回滚保留旧库；迁移后旧仓储接口（同步 `TranslationStore` 等）可临时保留为兼容包装，待 UI/管线迁完再删。

### 4.5 翻译管线（唯一翻译入口）

```text
LocalBridge(POST/GET) ─┐
OcrSessionRunner ───────┼─► ITranslationPipeline.TranslateAsync(TranslationRequest)
批量重译 / Provider 测试 ┘         │
                                  1. LanguageCodes.Normalize + 上限校验（条数/单条字符/总字符）
                                  2. NeedsTranslation → Passthrough
                                  3. 一次 FindManyAsync 查 TM（manual 优先）
                                  4. 去重（同请求重复 source）+ single-flight（跨请求在途同 key 共享 Task）
                                  5. 取术语快照（项目 + 全局）→ TextProtector.Prepare（不透明占位符）
                                  6. BatchPlanner 按 ProviderCapabilities 切片（条数 + 字符预算 + 可选 context）
                                  7. ITranslationProvider.TranslateAsync（共享 HTTP、重试/超时分类、解析、单条回退）
                                  8. 校验：条数/非空/占位符都在 → Restore
                                  9. RememberAutoManyAsync（单事务；manual 不覆盖）→ WorkspaceChanged
                                 10. 组装 TranslationResult（typed origin、每项错误、统计、requestId）
```

- **入口统一**：桥、OCR、未来的“重译选中项”、提供方测试全部走管线；`ProviderRouter` 只剩适配器注册/兼容门面。`TranslationCoordinator.TranslateAsync` 保留为委托门面（旧测试/旧调用不动）。
- **模式**：`UseCache`（默认）· `Refresh`（跳过读，成功后覆盖自动条目；替代 `useCache:false`）· `Direct`（不读不写，用于“测试提供方”，避免测试污染 TM）。
- **错误语义（兼容 v0.11）**：XUnity POST 批量失败整体 `502 {error}`；GET 单条失败 `502 text/plain "error: ..."`；校验失败 `400`；token 失败 `401`；取消（`RequestAborted`）`499`；未知 `500`。**新增**：内部 typed 错误（code/retryable）；wire 只返回稳定 code + 短消息，不把上游响应正文回显给游戏。单条 GET 的 cache/人工语义保持不变。
- **缓存失效**：`WorkspaceService.SaveManualAsync` / `UpsertGlossaryAsync` 成功后调用 `IXunityCacheInvalidator`（按项目安装记录找 `_AutoGeneratedTranslations.txt`）；返回 `InvalidationReport`，UI/事件消费；失败进作业/通知，不吞。`ClearAutoAsync(projectId)` 后同样失效对应项目。人工条目永不自动清。
- **single-flight**：key = `project|from|to|normalizedSource`（字典序/大小写按缓存规则）；正在进行的相同请求共享一个 Task；完成后移除；失败也移除；防止桥/OCR 并发重复打模型。
- **XUnity 语言与项目**：`GET ?from=&to=` 保留读取，但与项目语言不一致时：记录诊断并可选择“以项目为准/以请求为准”（默认保持 v0.11 行为避免破坏已安装配置）；UI 提供应用项目语言到已装配置的动作。v0.12 至少让安装/重写配置使用同一 `Project.Languages`。
- **性能目标**：200 条全缓存命中 → 1 次 DB 往返；200 条全 miss → 1 次 provider 批调用 + 2 次 DB 往返；`Get` 单条 → 1 Find（或批量）+ 1 写；锁外无逐条连接。

### 4.6 横切：作业、事件、诊断、版本、退出

- **作业（Job）**：Core 长操作 = `Task<T>` + `IProgress<InstallProgress/JobProgress>` + `CancellationToken`；App 侧 `JobCenter` 包成 `JobViewModel`（标题、阶段、进度、可取消、结果、错误码、更新时间）。作业可并存但同一项目/资源互斥（安装/卸载/重建配置）；启动时可从 journal 恢复未完成作业。最小实现不需要后台队列框架：`Task.Run` + UI 集合即可。
- **事件**：`IWorkspaceService.Changed` / `ISettingsStore.Changed` 通知 VM 刷新（Dispatcher 上合并节流）；替代 1 秒 `DispatcherTimer` 查 DB。事件只带变化类型/ID，不带 UI 类型。
- **诊断**：`IDiagnosticsSink`（ring buffer + 可选文件）记录：`bridge.request`、`translation.completed`（requestId、条数、cacheHits、providerCalls、耗时、错误码）、`provider.failed`、`install.stage`、`ocr.session.started/stopped`；**永不**记录 ApiKey/ApiToken、完整原文（默认只记长度/哈希）、完整译文；脱敏规则集中一处。UI “导出诊断包”打包最近日志 + 版本 + 环境（不含用户密钥/游戏原文）。保留 `LastMessage` 只为兼容/概览，但状态由事件驱动。
- **错误模型**：`AppError { Code, UserMessage, Detail(仅诊断), Retryable }`；UI 按 code 给可操作建议；不要裸露 `ex.Message` 给最终用户（当前多处直接显示，信息不足/英文异常）。
- **版本/单实例/退出**：见 F-20/F-10/F-05：`BuildInfo.Version` 单一来源；命名 mutex（按数据目录）并激活/提示已有实例；退出用 `Task.Run(DisposeAsync).Wait(timeout)` 或 async Closing，避免 UI 线程同步等异步；`Window_Closed` 后由 `App.OnExit` 兜底。

---

## 5. 可落地契约（建议直接作为 G0 的 `src/LinguaForge.Core/Contracts/` 初稿）

> 这些是**约束形状**，不是要求一次写全。G0 只放本版真正会被两个以上域引用的接口/记录；某域内部细节（如 `BatchPlanner` 的内部结构）不必进 Contracts。命名可微调，但依赖方向与"不泄漏实现类型"要守。

### 5.1 翻译请求/结果/管线（`Contracts/TranslationContracts.cs`）

```csharp
namespace LinguaForge.Contracts;

public sealed record LanguagePair(string From, string To);

public sealed record TranslationItem(string Id, string Text, string? Context = null);

public enum TranslationMode { UseCache, Refresh, Direct }

public enum TranslationOrigin { Manual, AutoCache, Provider, Passthrough, Failed }

public sealed record TranslationRequest(
    string ProjectId, string From, string To,
    IReadOnlyList<TranslationItem> Items,
    TranslationMode Mode = TranslationMode.UseCache,
    string? ProviderId = null,
    string Purpose = "xunity",              // xunity | ocr | provider-test | retranslate
    string? RequestId = null);

public sealed record TranslationItemResult(
    string Id, string Source, string? Translation, TranslationOrigin Origin,
    string? ProviderId = null, string? ProviderName = null, string? Model = null,
    string? ErrorCode = null, string? ErrorMessage = null, bool Retryable = false);

public sealed record TranslationResult(
    string RequestId,
    IReadOnlyList<TranslationItemResult> Items,
    int CacheHits, int ProviderCalls, int ProviderItems,
    TimeSpan Elapsed,
    IReadOnlyList<string> Warnings);

public interface ITranslationPipeline
{
    Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default);
}
```

- 旧 `TranslationCoordinator.TranslateAsync(projectId, from, to, texts, ct, useCache)` 保留为**门面**：构造 `TranslationRequest`（`useCache=false` → `Refresh`）、取 `Items[i].Translation ?? Items[i].Source` 返回 `string[]`；`LocalBridge` 仍按旧语义返回/抛 `TranslationProviderException`。这样 `TranslationCoordinatorTests`、`LocalBridgeTests`、`FakeRouter` 的路径不动，内部逐步切换。
- 内部阶段（不一定要接口）：`ITextProtector`（可保留静态，另行缓存）、`IBatchPlanner`、`ITranslationMemoryRepository`（§5.3）、`ITranslationProvider`（§5.2）、`IDiagnosticsSink`。

### 5.2 提供方适配器（`Contracts/ProviderContracts.cs`）

```csharp
public enum ProviderErrorKind { Configuration, Auth, RateLimited, Timeout, Upstream, BadResponse, Cancelled }

public sealed record ProviderError(
    ProviderErrorKind Kind, string Code, string UserMessage,
    bool Retryable, TimeSpan? RetryAfter = null);

public sealed record ProviderCapabilities(
    int MaxBatchItems, int MaxCharsPerRequest,
    bool SupportsBatch, bool SupportsContext);

public sealed record ProviderCall(
    ProviderProfile Profile, string From, string To,
    IReadOnlyList<string> Texts, string? Context, string? RequestId);

public sealed record ProviderReply(
    IReadOnlyList<string> Translations, string? Model, int Attempts);

public interface ITranslationProvider
{
    string Kind { get; }                                 // openai | libre | ...
    ProviderCapabilities Capabilities { get; }
    string MapLanguage(string normalizedTag, bool isTarget); // zh-CN → zh（Libre）等
    Task<ProviderReply> TranslateAsync(ProviderCall call, CancellationToken ct);
}

public interface IProviderRegistry
{
    ITranslationProvider For(ProviderProfile profile);
}
```

- `OpenAiCompatibleProvider`：提示词模板（可配置 profile/风格）、JSON 数组解析、错误包装、失败后单条回退（有界、非无限串行）。`LibreTranslateProvider`：自有语言映射（如 `zh-CN→zh`，需真实实例验证）、单/批响应解析。`ProviderRouter` 保留原公有签名（接受 `HttpMessageHandler` 的可测试入口）委托 `IProviderRegistry`。
- 公共 `ProviderHttpExecutor`：一个长生命周期 `SocketsHttpHandler`/`HttpClient`（不随每次调用 new；测试可换 handler）；重试分类：网络/429/5xx 重试（尊重 `Retry-After`，固定上限），`TaskCanceledException`（超时）→ `Timeout`，`OperationCanceledException` 且 caller ct → 原样抛出；解析失败 → `BadResponse`；**任何错误消息不得包含 ApiKey 或完整上游 body**。桥把 `ProviderError` 映射为 502/稳定 code。
- 新提供方 = 新 `ITranslationProvider` 实现 + 在 registry 注册；不改 `TranslationPipeline`/`LocalBridge`。

### 5.3 存储 / 项目 / 工作区（`Contracts/StorageContracts.cs`）

```csharp
public sealed record ProjectInfo(
    string Id, string Name, string GamePath, string? ExecutableName,
    string Backend, string Architecture, string RuntimePack, string UnityVersion,
    LanguagePair Languages, string? ActiveInstallId,
    DateTimeOffset CreatedAt, DateTimeOffset LastOpenedAt);

public sealed record MemoryQuery(
    string? ProjectId = null, string? TextQuery = null,
    bool? ManualOnly = null, int Offset = 0, int Limit = 200);

public sealed record MemoryPage(IReadOnlyList<TranslationEntry> Items, int Total);

public sealed record AutoTranslationWrite(
    string ProjectId, string From, string To, string Source,
    string Translation, string Provider, string Model);

public sealed record GlossaryMutation(
    string? Id, string? ProjectId, string Source, string Target,
    string Note, bool Enabled, bool CaseSensitive);

public sealed record InvalidationReport(
    int RemovedAutoEntries, int ClearedCacheFiles, IReadOnlyList<string> Failures);

public interface ITranslationMemoryRepository
{
    Task<IReadOnlyList<TranslationEntry>> FindManyAsync(
        string projectId, string from, string to,
        IReadOnlyCollection<string> sources, CancellationToken ct = default);
    Task<int> RememberAutoManyAsync(IReadOnlyList<AutoTranslationWrite> writes, CancellationToken ct = default);
    Task<bool> SaveManualAsync(string id, string translation, CancellationToken ct = default);
    Task<MemoryPage> QueryAsync(MemoryQuery query, CancellationToken ct = default);
    Task<int> ClearAutoAsync(string? projectId, CancellationToken ct = default);
}

public interface IProjectRepository
{
    Task<IReadOnlyList<ProjectInfo>> ListAsync(CancellationToken ct = default);
    Task<ProjectInfo?> GetAsync(string projectId, CancellationToken ct = default);
    Task UpsertAsync(ProjectInfo project, CancellationToken ct = default);
}

public sealed record WorkspaceChanged(string Kind, string? ProjectId, string? EntityId);

public interface IWorkspaceService
{
    Task<ProjectInfo> EnsureProjectAsync(GameInfo detected, CancellationToken ct = default);
    Task<ProjectInfo> RelinkProjectPathAsync(string projectId, string newPath, CancellationToken ct = default);
    Task<bool> SaveManualAsync(string entryId, string translation, CancellationToken ct = default);
    Task<GlossaryEntry> UpsertGlossaryAsync(GlossaryMutation mutation, CancellationToken ct = default);
    Task<InvalidationReport> InvalidateAutomaticAsync(string? projectId, CancellationToken ct = default);
    event EventHandler<WorkspaceChanged>? Changed;
}
```

- **设置快照**（可与 `SettingsStore` 放同一文件但分离形状）：

```csharp
public sealed record OcrDefaults(string RecognizerLanguage, int PollIntervalMs, double ChangeThreshold, double FontSize);

public sealed record SettingsSnapshot(
    int Port, string ApiToken, string ActiveProviderId,
    IReadOnlyList<ProviderProfile> Providers,
    OcrDefaults Ocr, LanguagePair DefaultLanguages);

public interface ISettingsStore
{
    SettingsSnapshot Current { get; }           // 不可变快照；读不需要锁
    Task UpdateAsync(Func<SettingsSnapshot, SettingsSnapshot> mutate, CancellationToken ct = default); // 校验→原子写盘→原子换快照→Changed
    event EventHandler? Changed;
}
```

- `TranslationStore`/`GlossaryStore`/`SettingsStore` 保留旧同步 API 作为过渡（同文件或有 `Legacy` 包装），新管线/VM 走新接口；D2 在迁移后决定是否删除旧 API（先保留到所有调用点切换）。
- 迁移：`Storage/SchemaMigrations.cs`，`PRAGMA user_version`，v0.11 数据（无版本=0）→ v2：`projects`、`glossary.project_id`、可选 `translations(updated_at)` 索引；迁移前备份 db 文件。详细列见 §4.4。测试用旧 schema 建库 → 迁移 → 断言行数/人工标志/项目回填。
- `IXunityCacheInvalidator` 由 D3 实现（`CacheClearReport ClearGenerated(string gamePath)`），`WorkspaceService` 组合调用；文件删除失败写进 `InvalidationReport.Failures`。

### 5.4 安装事务（`Contracts/InstallContracts.cs`）

```csharp
public sealed record InstallOptions(
    string From, string To, int Port, string ApiToken,
    bool AllowExistingLoader, string RuntimeRoot, string DataDir);

public enum PlannedFileAction { Create, Overwrite, Delete, RestoreBackup }

public sealed record PlannedFile(
    string RelativePath, PlannedFileAction Action, string? SourcePath,
    string? BackupPath, string? ExpectedSha256, bool OriginalExisted);

public sealed record InstallPlan(
    string PlanId, GameInfo Game, string RuntimePack, string RuntimeVersion,
    IReadOnlyList<PlannedFile> Files, IReadOnlyList<string> Warnings);

public sealed record InstallProgress(string Stage, int Completed, int Total, string Message);

public sealed record UninstallResult(string Summary, int Removed, int Restored, int KeptModified,
    IReadOnlyList<string> Failures);

public interface IInstallPlanner
{
    Task<InstallPlan> PlanAsync(string gamePath, InstallOptions options, CancellationToken ct = default);
    // planner 内 fresh Detect + process probe + manifest 校验 + 旧记录/旧安装分析；不写文件
}

public interface IInstallExecutor
{
    Task<InstallRecord> InstallAsync(InstallPlan plan, IProgress<InstallProgress>? progress, CancellationToken ct = default);
    Task<UninstallResult> UninstallAsync(string gamePath, IProgress<InstallProgress>? progress, CancellationToken ct = default);
    Task<RecoveryReport> RecoverPendingAsync(CancellationToken ct = default);
}

public interface IXunityConfigRenderer
{
    string Render(string projectId, string from, string to, int port, string token);
}

public interface IXunityCacheInvalidator
{
    CacheClearReport ClearGenerated(string gamePath); // { ClearedFiles, Failures }
}
```

- **Journal**：在 `dataDir/install-journal/<planId>.json`（或 `installs.json` 的 `Pending` 段）记录每个 `PlannedFile` 的阶段（`Pending/BackedUp/Written/Removed/Restored/Failed`）与来源哈希；**任何写入前**先落 journal；成功后写 `InstallRecord` 并把 journal 标 `Committed`；失败走 `RollbackAsync`（按逆序恢复备份/删除新建）并标 `RolledBack`；异常退出后 `RecoverPendingAsync` 在打开项目/启动时提示“上次安装未完成，恢复/继续/放弃”。更新 = 新计划覆盖旧记录（不先 uninstall）；plan 里明确“保留用户修改的文件”。
- **Uninstall**：先 fresh Detect + 进程锁；按 F-01 规则：keptModified → 不恢复备份、不删除；只有“确认为本软件安装且未被改 / 已缺失”才恢复备份；未登记文件绝不碰；每步记录，可重入；摘要 = removed/restored/keptModified/failures。
- **Config**：`XunityConfigRenderer` 纯函数（从 `UnityInstaller.BuildAutoTranslatorConfig` 抽出，测试直接对字符串断言）；安装/重写配置/“应用语言”都用它；项目语言是唯一输入。
- **RuntimeCatalog**：`RuntimePackInfo { Name, Version, RootPath, Files[], ManifestSha256, IsValid }`；`HasPack` 改为 `Resolve` + 关键文件/清单校验；缺包/破坏时给明确阻塞原因。环境变量 `LINGUAFORGE_RUNTIME_ROOT` 仅作为覆盖入口保留。

### 5.5 OCR 会话（`Contracts/OcrContracts.cs` + `App/Platform` 适配器）

```csharp
public sealed record FramePixels(int Width, int Height, int Stride, byte[] Bgra);

public sealed record FrameSignature(double[] Cells); // 可保留 32x16 或新版局部统计

public sealed record OcrOptions(
    string RecognizerLanguage, string From, string To,
    int PollIntervalMs, double ChangeThreshold, double FontSize);

public sealed record OcrSession(
    int SessionId, IntPtr TargetHwnd, IntRect Region, OcrOptions Options);

public enum OcrDecision { Wait, Recognize, StopSession }

public sealed class OcrDebounceState
{
    public OcrDebounceState(OcrOptions options);
    public OcrDecision Observe(FrameSignature current, bool targetAvailable);
    public void OnStableFrameRecognized(string text);  // 返回/记录是否需要翻译
    public bool ShouldTranslate(string normalizedText);
    public void OnTransientFailure();
}

public interface IScreenSource { FramePixels Capture(IntRect region); }
public interface IOcrRecognizer { Task<string> RecognizeAsync(FramePixels frame, OcrOptions options, CancellationToken ct); }
public interface IOcrOverlayPresenter
{
    void Show(OcrSession session);
    void UpdateGeometry(IntRect region);
    void SetStatus(string text);
    void SetTranslation(string text);
    void Hide();
}
```

- `OcrDebounceState` 放 Core，纯状态机、无计时器/无 WPF：`Wait → pending → Recognize → (text 去重) → OnStableFrameRecognized`；`OnTransientFailure` 重置稳定态；可用虚拟帧序列单测（不 sleep）。
- `OcrSessionRunner`（替换 `OcrWindowController` 的循环）：每会话构造不可变 `OcrSession` + `OcrOptions` 快照；`IScreenSource`=GDI 适配器，`IOcrRecognizer`=Windows OCR 适配器（`OcrService` 挪到 `App/Platform/WindowsOcrRecognizer.cs`），`IOcrOverlayPresenter`=WPF overlay；窗口跟踪用 `IWindowTracker { WindowSnapshot? TryGet(IntPtr hwnd); }`。`StopAsync` 取消并等待循环（带超时）后关 overlay；`_lastOcrText` 归会话。
- 设置：会话启动时快照 `OcrOptions`（默认“下一次会话生效”，与文案一致）；若要热更新，显式列出白名单字段并原子替换。
- 坐标：`IntRect` 继续用物理像素；DPI 从**目标显示器**取（`GetDpiForWindow(targetHwnd)` 或 `GetDpiForMonitor`），不要从 `-10000` 处的 overlay 取；picker 的 virtual-screen DIP→物理换算在 `App/Platform` 统一封装（混合 DPI 仍需实机验收）。

### 5.6 诊断 / 版本（`Contracts/DiagnosticsContracts.cs`、`BuildInfo`）

```csharp
public interface IDiagnosticsSink
{
    void Write(string eventName, IReadOnlyDictionary<string, object?> fields);
    Task<string> ExportAsync(string targetZipPath, CancellationToken ct = default);
}

public static class BuildInfo
{
    public static string Version => typeof(BuildInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    // G0 改为读 AssemblyInformationalVersion，由 Directory.Build.props VersionPrefix 生成
}
```

- 事件名/字段约定写进 G0 文档（`bridge.request`, `translation.completed`, `provider.failed`, `install.stage`, `ocr.session`, `ui.error`）；`requestId` 贯穿桥→管线→provider→诊断；导出包只含最近 N 条脱敏事件 + 环境/版本/配置摘要（不含 key/token/原文/译文）。
- 版本：`Directory.Build.props` → `<VersionPrefix>0.12.0</VersionPrefix>`（或 `Version`），Core/App 都继承；`LocalBridge` health 用 `BuildInfo.Version`；`build-release.ps1` 默认从 props 读取或要求显式 `-Version`；`docs/README` 发布时更新。

### 5.7 兼容清单（不可破坏）

| 合同 | 必须保持 | 验证 |
|---|---|---|
| `GET /api/health` | 200 JSON `{ok:true, service:"LinguaForge", version:"0.12.0"}` | golden 测试 + Release 手动 curl |
| `POST /api/xunity/{projectId}/translate` | `{from,to,texts,token}` → `{data:{translations:[...]}}`；错误 400/401/502/500 JSON | 现有 `LocalBridgeTests` + 新 golden |
| `GET /api/xunity/{projectId}/translate/v1/{token}` | query `from,to,text`；200 `text/plain; charset=utf-8` 纯文本；401/400/413/502 文本 | 现有 `LocalBridgeTests` + 新 golden |
| XUnity INI | `[Service] Endpoint=CustomTranslate`、`[Custom] Url=http://127.0.0.1:{port}/api/xunity/{projectId}/translate/v1/{token}`、`[General] Language/FromLanguage` | `GameInstallationTests` 断言 + 手动游戏副本 |
| `settings.json` | 现有键名/DPAPI 前缀/默认值；新增字段可选；损坏可恢复 | `SecurityAndSettingsTests` + 损坏测试 |
| `linguaforge.db` | 旧 `translations` 行/ID/manual 标志/`glossary` 行保留；旧 `projectId` 仍可寻址；`PRAGMA user_version` 迁移 | 迁移测试 |
| `--data-dir` / `LINGUAFORGE_DATA_DIR` | 行为不变；默认 `%LOCALAPPDATA%\LinguaForge` | 启动 smoke / 测试 |

---

## 6. 目标目录布局（增量，不新项目）

```text
src/LinguaForge.Core/
  Contracts/            # §5 record/接口（G0）
  Translation/          # TranslationPipeline, BatchPlanner, SingleFlight, LanguageCodes, TextProtector, PromptBuilder（D1）
  Providers/            # ITranslationProvider 实现、ProviderRegistry、ProviderHttpExecutor、OpenAi/Libre（D1）
  Bridge/               # LocalBridge 拆分：XUnityEndpoint, HealthEndpoint, BridgeHost, error mapping（D1）
  Storage/              # SqliteDatabase, SchemaMigrations, 各 Repository, SettingsStore 快照（D2）
  Workspace/            # WorkspaceService, ProjectService, CacheInvalidation 编排（D2）
  Install/              # GameDetector, RuntimeCatalog, InstallPlanner, InstallExecutor, InstallJournal, XunityConfigRenderer, XunityCacheInvalidator（D3）
  Ocr/                  # OcrDebounceState, FrameSignatureBuilder, OverlayLayout（D4）
  Diagnostics/          # DiagnosticsSink, redaction, export（D6）
  AppServices.cs        # 组合根（G0 冻结）
  Models.cs             # 既有可序列化模型（G0 冻结）
src/LinguaForge.App/
  Shell/                # MainWindow.xaml(.cs) → Shell, ShellViewModel, ProjectBar, StatusChips, ActivityCenter, GlobalHotkey, Tray（D5）
  Views/                # HomeView(D5), ProjectsView/MemoryView/GlossaryView(D2), ProvidersView(D1), InjectView(D3), OcrView(D4), SettingsView(D5)
  ViewModels/           # 对应页面 VM（各页面域）
  Platform/             # WpfDispatcher, GdiScreenSource, WindowsOcrRecognizer, WindowTracker, OverlayPresenter, ShellNativeMethods（D4/D5）
  Ocr/                  # 选区窗口/overlay 等窗口类（D4；可保留 OcrOverlayWindow 文件名）
tools/LinguaForge.Bench/ # 新增基准控制台或 tests 内 Benchmarks（D6，可选）
tests/LinguaForge.Tests/{Translation,Providers,Storage,Install,Ocr,Bridge,Shell}/*.cs
```

**旧→新映射（必须先保留 facade，再删旧）**

| v0.11 文件 | 去向 | 归属 |
|---|---|---|
| `Providers.cs` | `Providers/` 适配器 + registry；`ProviderRouter` 留兼容门面 | D1 |
| `TranslationCoordinator.cs`、`TextProtection.cs` | `Translation/TranslationPipeline.cs`、`TextProtector.cs`；Coordinator 留门面 | D1 |
| `LocalBridge.cs` | `Bridge/BridgeHost.cs` + endpoints；`LocalBridge` 类保留包装 | D1 |
| `Stores.cs` | `Storage/*` 拆分；旧类保留过渡包装（D2 决定何时删） | D2 |
| `UnityInstaller.cs`、`GameDetection.cs` | `Install/*`；旧静态类保留 wrapper 供旧测试/调用 | D3 |
| `OcrWindowController.cs`、`OcrService.cs` | `OcrSessionRunner` + `App/Platform` 适配器；选区/overlay 窗口保留为 WPF 视图类 | D4 |
| `OverlayLayout.cs` | `Core/Ocr/OverlayLayout.cs`（namespace 不变/可加子命名空间） | D4 |
| `MainWindow.xaml(.cs)`、`App.xaml(.cs)` | `Shell/*` + `Views/*`；`MainWindow` 保留类名/XAML 入口 | D5 |
| `NativeMethods.cs` | 归 D4；D5 新增 `App/Platform/ShellNativeMethods.cs`，不要加进同一文件 | D4/D5 |
| `Models.cs`、`AppServices.cs`、`TestSupport.cs`、`Directory.Build.props` | 只由 G0 改；之后冻结 | G0 |

---

## 7. 可并行写域（文件级所有权，避免冲突）

### 7.0 先行的串行门 G0 —— 契约 + 组合根 + 版本（1 个 owner，建议 lead 本人）

**为什么串行**：D1–D4 都要在签名上对齐；`Models.cs`、`AppServices.cs`、`TestSupport.cs` 一旦多域同时动就会冲突。G0 用 1 个短 PR 把"合同"钉死，之后其余 6 个域才并行。

- **写范围（仅 G0）**：`src/LinguaForge.Core/Contracts/**`（新增，§5 的 records/接口）；`Models.cs`（仅加 >1 域共用的字段，如 `GlossaryEntry.ProjectId`；旧字段不动）；`AppServices.cs`（必要时 `partial`，先保留全部旧属性；新服务接线由 lead 在合入时做 1-2 行）；`Directory.Build.props`（`VersionPrefix` 单一来源）；`tests/LinguaForge.Tests/TestSupport.cs`（共享 fake 的基础设施，之后冻结）。
- **交付**：`Contracts/` 编译通过；旧入口/旧测试仍绿；`dotnet build` 0 warn；`/api/health` 仍 200；一份 `docs/research/v0.12-contracts.md`（可选：最终签名索引 + 谁实现哪个接口）。
- **为了 D1 不被 D2 阻塞**：G0 先在旧 `TranslationStore` 上补一个最小的 `ITranslationMemoryRepository` 适配实现（委托现有同步方法，之后 D2 重写内部）；`SettingsStore` 也可先提供只读 `SettingsSnapshot` 适配。这样 D1 立即有可运行的仓储，D2 再去优化/迁移。
- **G0 退出标准**：34 个旧测试全绿；接口冻结（之后任何字段增改由 lead 一次做，不在域内顺手改）；每个域知道自己的文件边界。
- G0 不需要等 parity 报告；parity 功能只在页面域消费。

### 7.1 六个不重叠写域（G0 合入后并行）

> 每个域 = 1 个子智能体（可连续提交多个小 PR，但只碰自己的路径）；专属测试写在各自测试文件/目录；**不得**改其他域的文件或测试。`AppServices.cs`/`Models.cs` 的接线变更由 lead 代改（域只提“需要加的一行”）。

#### D1 — 翻译管线 + Provider 适配器 + 桥接 + 提供方页

- **独占写范围（现有可改/可拆）**：`src/LinguaForge.Core/Providers.cs`、`TranslationCoordinator.cs`、`TextProtection.cs`、`LocalBridge.cs`。
- **新增**：`Core/Translation/**`、`Core/Providers/**`、`Core/Bridge/**`、`src/LinguaForge.App/Views/ProvidersView.xaml(.cs)`、`ViewModels/ProvidersViewModel.cs`。
- **专属测试**：`ProviderRouterTests.cs`、`TranslationCoordinatorTests.cs`、`TextProtectionTests.cs`、`LocalBridgeTests.cs`，新增 `tests/.../{Translation,Providers,Bridge}/**`。
- **交付**：§4.5 管线 + §5.1/5.2 接口；批次规划、去重、single-flight、共享 `SocketsHttpHandler`、超时/解析归一到 `ProviderError`、每 provider 语言映射、占位符修复；`TranslationCoordinator`/`ProviderRouter` 门面保旧签名；桥 wire 不变 + 输入上限/错误脱敏；Provider 页（草稿编辑、保存/测试、用 `Direct` 模式 + 项目语言）。
- **验收**：F-06/F-07/F-08/F-14/F-18 的回归测试；旧 `LocalBridgeTests` 全绿；200 条全缓存 ≤1 DB 往返；超时→502；错误消息无 ApiKey；新提供方只加一个类+注册。
- **不碰**：`Stores.cs`（只用 G0 接口；D2 实现后可切换）、`Models.cs`、`UnityInstaller.cs`、`Ocr*`、`MainWindow.*`、`App.xaml`。

#### D2 — 存储 / 项目 / 设置快照 / 工作区服务 + 记忆/术语/项目页

- **独占写范围**：`src/LinguaForge.Core/Stores.cs`（拆到 `Core/Storage/**`）、新增 `Core/Workspace/**`、`src/LinguaForge.App/Views/{MemoryView,GlossaryView,ProjectsView}.xaml(.cs)`、`ViewModels/{MemoryViewModel,GlossaryViewModel,ProjectsViewModel}.cs`。
- **专属测试**：`TranslationMemoryTests.cs`、`SecurityAndSettingsTests.cs`，新增 `tests/.../{Storage,Workspace}/**`。
- **交付**：§4.4/§5.3：`user_version` 迁移 v2（备份、`projects`、`glossary.project_id`、索引、回填）；`ITranslationMemoryRepository` 批量/分页/`ClearAutoAsync(projectId)`；`IProjectRepository`；`IWorkspaceService`（保存人工、术语变更、失效编排、事件）；不可变 `SettingsSnapshot` + `UpdateAsync`；设置损坏提示/token 保留；记忆/术语/项目页（草稿/脏检查、筛选/分页、影响预览与报告、项目新建/重命名/重新关联、按 active project 作用域）。
- **验收**：旧库（v0.11 schema）→ v2 迁移测试（行数、人工标志、旧 projectId、`ocr-live`、回填）；并发 `UpdateAsync` 不抛 `Collection was modified`；10k 行 `QueryAsync` 分页；`ClearAutoAsync(project)` 只清该项目；F-04/F-09/F-10/F-12/F-13/F-22 对应修复。
- **不碰**：`Providers.cs`/`TranslationCoordinator.cs`/`LocalBridge.cs`/`UnityInstaller.cs`/`Ocr*`/`MainWindow.*`/`App.xaml`。`IXunityCacheInvalidator` 调用 D3 实现（G0 接口）；D2 先对接口编程，测试用 fake。

#### D3 — Unity 检测 / 安装事务 / XUnity 配置 / 缓存失效 + 注入页

- **独占写范围**：`src/LinguaForge.Core/UnityInstaller.cs`、`GameDetection.cs`、新增 `Core/Install/**`、`src/LinguaForge.App/Views/InjectView.xaml(.cs)`、`ViewModels/InjectViewModel.cs`。
- **专属测试**：`GameInstallationTests.cs`，新增 `tests/.../Install/**`。
- **交付**：§4.5/§5.4：修 F-01/F-02/F-03（Core 层 fresh detect/plan、`allowExistingLoader` 真实值、路径一致；UI 侧 coordinator 负责在点击时重新检测并把结果给 VM）；`InstallPlanner`/`InstallExecutor`/journal/rollback/`RecoverPendingAsync`；更新单计划；卸载遵守 keptModified 规则 + 进程锁；`RuntimeCatalog` 清单/关键文件校验 + 安装后自检；`XunityConfigRenderer` 纯函数 + “应用语言到已安装配置”；`IXunityCacheInvalidator` 实现（按项目返回失败）；异步进度/取消；F-11/F-21b 修复；注入页（计划预览、进度、结果/回滚、已安装健康、卸载、打开目录）。
- **验收**：F-01/F-02 复现脚本变回归测试并通过；更新失败/取消回滚；只读/占位目录故障注入；卸载保留有备份的用户修改；配置纯函数断言；卸载不误删用户文件；`GameDetector` 旧测试不改语义。
- **不碰**：`MainWindow.xaml`（D5 注册页面）、`Stores.cs`、`Providers.cs`、`Ocr*`、`App.xaml`、记忆/术语页。

#### D4 — OCR 会话状态机 / 截屏 / 浮层 / Windows OCR 适配 + OCR 页

- **独占写范围**：`src/LinguaForge.App/OcrWindowController.cs`、`OcrService.cs`、`src/LinguaForge.Core/OverlayLayout.cs`、`Core/NativeMethods.cs`；新增 `Core/Ocr/**`、`App/Ocr/**`、`App/Platform/{GdiScreenSource,WindowsOcrRecognizer,WindowTracker,OcrOverlayPresenter}.cs`、`Views/OcrView.xaml(.cs)`、`ViewModels/OcrViewModel.cs`。
- **专属测试**：`OcrLogicTests.cs`，新增 `tests/.../Ocr/**`。
- **交付**：§5.5：`OcrDebounceState` 纯状态机 + 单测（首帧/两帧稳定/变化/失败重置/文本去重）；`OcrSession` 不可变快照 + 可等待 StopAsync；注入 `IScreenSource`/`IOcrRecognizer`/`IOcrOverlayPresenter`/`IWindowTracker`；DPI 从目标显示器取；F-15/F-16/F-17 修复；OCR 页（会话卡、目标窗口、开始/停止、预览/历史、高级设置折叠、字号/样式预设（按 task-2 报告取舍））；保持真实 overlay 交互（穿透/置顶/翻转/夹取/最小化隐藏）不退化。
- **验收**：状态机虚拟时钟测试无需 sleep；Stop→立即重启无旧结果；小字变化合成样本能触发；既有 5 个布局/归一/签名测试全绿；`WorkAreaForScreenPoint` 在无桌面 provider 时 `Skip` 而非硬失败；手动真窗口 smoke（复用 README 已有验证步骤，仅在隔离窗口/副本）。
- **不碰**：`MainWindow.*`（D5 注册）、`App.xaml`、`Stores.cs`、`Providers.cs`、`UnityInstaller.cs`。翻译经 `ITranslationPipeline`（D1）或旧 Coordinator（过渡）。

#### D5 — WPF 工作台壳 / 导航 / 项目条 / 首页 / 设置与诊断页 / 共享样式

- **独占写范围**：`src/LinguaForge.App/MainWindow.xaml(.cs)`、`App.xaml(.cs)`、新增 `App/Shell/**`、`App/Views/HomeView.xaml(.cs)`、`App/Views/SettingsView.xaml(.cs)`、`App/ViewModels/{ShellViewModel,HomeViewModel,SettingsViewModel}.cs`、`App/Platform/ShellNativeMethods.cs`。
- **专属测试**：新增 `tests/.../Shell/*`（纯 VM：NextAction 状态机、项目切换、脏检查、状态合并）；如需 `TestSupport` 扩展找 G0。
- **交付**：§4.3：左导航（保留现有视觉语言/资源键）+ 顶部 `ProjectBar`/状态 chips + 作业/通知中心 + 首页 `NextActions`（依赖 `ProjectReadiness` 纯函数）+ 设置/诊断页；把原六个 TabItem 内容迁为独立 UserControl 的宿主；全局热键/托盘迁到 `Shell/GlobalHotkeyService`（`ShellNativeMethods` 新类，避免动 D4 的 `NativeMethods.cs`）；启动桥/关闭的异步安全（F-05）；`AppServices` 到 VM 的注入约定（`ShellContext`：当前项目、导航、状态通知）；按域交付情况注册 D1–D4 的页面，最后接 `ActivityCenter`/toast。
- **验收**：切项目会改变记忆/术语/语言/安装页视图（用 fake VM 数据）；首页 NextAction 单测覆盖全部状态组合；旧功能逐页可用；无 VM 直接 DB 访问；`MainWindow.xaml.cs` 行数显著下降且不再承载业务规则；F-19 状态覆盖修复；无新 NuGet。
- **不碰**：各功能页面内部（页面归 D1–D4）；`Contracts/`/`Models.cs`/`AppServices.cs`（接线请求给 lead）；`Core/**`。D5 可在 D1–D4 页面未到位时保留旧 Tab 作 fallback，最后统一移除。

#### D6 — 质量门 / 基准 / 诊断基础设施 / 发布一致性

- **独占写范围**：新增 `src/LinguaForge.Core/Diagnostics/**`；新增 `tests/.../{Architecture,Benchmarks}/**` 或 `tools/LinguaForge.Bench/**`；`scripts/verify.ps1`、`scripts/bench.ps1`、`scripts/build-release.ps1`（版本默认值/发布校验）、`.github/workflows/ci.yml`；`docs/verification-v0.12.md`（发布说明/README/CHANGELOG 由 lead 汇总）。
- **交付**：§8：`IDiagnosticsSink`（ring buffer、脱敏、导出 zip；如果 G0 未定接口，先以最小接口提案给 lead）；版本一致性测试；桥 wire golden 测试；分层守卫；基准 harness（下节场景）；CI 增加 `dotnet build -p:TreatWarningsAsErrors=true`（或保持 0 warning 断言）、benchmark 手动 workflow/脚本、测试隔离（skip 无显示器依赖）；发布脚本版本单一来源 + 发布包 sanity；基线 JSON 入库 `artifacts/bench/`（或 `docs/research/bench-v0.12.json`，避免大文件进 git）。
- **不碰**：任何功能源码/现有测试文件（只新增自己的目录）；不改 `Contracts/`/`Models.cs`/`AppServices.cs`；`scripts/fetch-unity-runtime.ps1` 与 lock 不动（除非另开任务）。
- **可立即开始**：先对 v0.11 写基准 harness（只读、不改功能），产出 baseline；D1–D4 合入后再跑对比。

### 7.2 共享热点文件的唯一 owner 表

| 文件/目录 | 唯一 owner | 规则 |
|---|---|---|
| `Core/Contracts/**`、`Models.cs`、`AppServices.cs`、`Directory.Build.props`、`tests/.../TestSupport.cs` | **G0/lead**（之后冻结） | 其他域只读；新增字段/接口变更由 lead 一次做；需要 `AppServices` 多一行属性 → 在完成消息里写清楚，由 lead 合 |
| `App/MainWindow.xaml(.cs)`、`App.xaml(.cs)`、`App/Shell/**`、`App/Platform/ShellNativeMethods.cs` | **D5** | 唯一可改壳/样式/导航的人；页面域不改这些文件，D5 负责注册 |
| `App/Views/<Feature>View.xaml(.cs)`、`ViewModels/<Feature>ViewModel.cs` | 对应域（D1/D2/D3/D4） | D5 只在最后接线；未到位时 D5 用旧 Tab 占位 |
| `Core/NativeMethods.cs`、`Core/OverlayLayout.cs`、`App/OcrWindowController.cs`、`App/OcrService.cs` | **D4** | 其他域不要加 P/Invoke；D5 的托盘/热键进 `ShellNativeMethods.cs` |
| `Core/Translation/**`、`Core/Providers/**`、`Core/Bridge/**`、`Providers.cs`、`TranslationCoordinator.cs`、`TextProtection.cs`、`LocalBridge.cs` | **D1** | `AppServices` 由 lead 接线；D2 的存储接口由 D1 消费 |
| `Core/Storage/**`、`Core/Workspace/**`、`Stores.cs`、`Views/{Memory,Glossary,Projects}View*`、对应 VM | **D2** | 所有 DB/迁移/设置快照只在这里 |
| `Core/Install/**`、`UnityInstaller.cs`、`GameDetection.cs`、`Views/InjectView*`、`InjectViewModel.cs` | **D3** | 安装事务资源唯一 owner；`IXunityCacheInvalidator` 实现放这里 |
| `Core/Diagnostics/**`、`tests/.../{Architecture,Benchmarks}/**`、`tools/LinguaForge.Bench/**`、`scripts/{verify,bench,build-release}.ps1`、`.github/workflows/ci.yml`、`docs/verification-v0.12.md` | **D6** | 只新增自己的测试；不改 D1–D4 的测试 |
| `README.md`、`CHANGELOG.md`、`docs/research/*.md`（本文件除外） | **lead**（各研究者写自己的 research 文件） | 版本/验收数字由 lead 汇总，避免各域改 README 冲突 |
| `LinguaForge.sln`、`*.csproj`、`packages.lock.json` | lead/G0 | 不新增项目/包；若 D6 新增 bench 项目，须 lead 批准并改 sln |

### 7.3 依赖、集成顺序与里程碑

```text
G0 (契约/版本/TestSupport，串行，1 owner)
   │
   ├─ D1 翻译管线/Provider/桥 + ProvidersView     ─┐
   ├─ D2 Storage/项目/设置 + Memory/Glossary/ProjectView │  并行（测试用 fake 互不阻塞）
   ├─ D3 Install 事务 + InjectView                  │
   ├─ D4 OCR 会话 + OcrView                          │
   ├─ D5 Shell/Home/Settings（先用旧页 fallback）     │
   └─ D6 诊断/基准/CI/发布（可先对 v0.11 建基线）      ─┘
   │
   ▼
lead 集成接线（AppServices 1-2 行/域）→ D5 注册页面 → D6 跑 gates
   ▼
M2：从 task-1/task-2 报告拉取的 parity 功能（页面/浮层/一键流程）→ M3 发布
```

- **M0（立刻，可与 G0 并行或先合）**：F-01/F-02/F-03 + F-08 的最小修复与回归测试（若先做，仅动 `UnityInstaller.cs`/`Providers.cs` + 对应测试；之后 D3/D1 在此基础上继续）。版本号顺手统一（G0）或 M0 单独。
- **M1（结构）**：G0 → D1–D4/D6 并行 → D5 壳与页面 → 旧 UI 全部改为新壳中的页面；旧测试 + 新回归全绿。
- **M2（工作台 UX + parity）**：D5 首页/作业/通知/设置与诊断 + 各域页面打磨 + task-1/2 选中的功能；一键流程如需要，加 `Core/Workflow/**`（新建、只读调用 D1–D3 用例）。
- **M3（发布）**：版本 0.12.0 全处同步、README/CHANGELOG、CI、benchmark 基线、实机验收（游戏副本 + OCR 真窗口）、zip 构建验证。

**每个域的 Definition of Done**：①只改自己范围；②`dotnet build -c Release --no-restore` 0 warning；③`dotnet test ...` 全绿（34 旧 + 自己新增）；④新增行为有单测/回归（修 bug 必带“红→绿”用例）；⑤接口/事件/错误码写进完成消息；⑥不引入新依赖；⑦必要时更新自己测试帮助文件（非共享）。

---

## 8. 测试与基准

### 8.1 现有可复现命令（本次实测）

```powershell
Set-Location 'K:\翻译软件'
dotnet --version                                              # 9.0.203
dotnet restore LinguaForge.sln --locked-mode                  # 锁文件
dotnet build LinguaForge.sln -c Release --no-restore
dotnet test LinguaForge.sln -c Release --no-build --no-restore --verbosity minimal
```

实测（2026-12-22，本机）：`build` 成功 0 warning / 0 error（约 3.1 s）；`test` **34 passed, 0 failed, 0 skipped**（约 3 s）。按类过滤（用于各域迭代）：

```powershell
dotnet test LinguaForge.sln -c Release --no-build --no-restore `
  --filter "FullyQualifiedName~ProviderRouterTests|FullyQualifiedName~TranslationCoordinatorTests|FullyQualifiedName~LocalBridgeTests|FullyQualifiedName~TextProtectionTests"
dotnet test LinguaForge.sln -c Release --no-build --no-restore --filter "FullyQualifiedName~GameInstallationTests"
dotnet test LinguaForge.sln -c Release --no-build --no-restore --filter "FullyQualifiedName~OcrLogicTests"
dotnet test LinguaForge.sln -c Release --no-build --no-restore --filter "FullyQualifiedName~TranslationMemoryTests|FullyQualifiedName~SecurityAndSettingsTests"
```

覆盖率（coverlet.collector 已引用；本次未跑）：

```powershell
dotnet test LinguaForge.sln -c Release --no-build --no-restore `
  --collect:"XPlat Code Coverage" --results-directory artifacts\TestResults
```

构建/测试的 PR 门（建议 D6 加到 CI，`TreatWarningsAsErrors` 先试验再启用）：

```powershell
dotnet build LinguaForge.sln -c Release --no-restore -p:TreatWarningsAsErrors=true
dotnet test LinguaForge.sln -c Release --no-build --no-restore --verbosity minimal
```

手动（本次未执行；需要桌面会话，勿指向真实游戏）：

```powershell
dotnet run --project src\LinguaForge.App -c Debug -- --data-dir .\App_Data
Invoke-RestMethod http://127.0.0.1:17635/api/health
powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1 -Version 0.12.0
```

### 8.2 各域必须新增的测试（对照 §3.5）

| 域 | 回归/新增测试（最低集合） |
|---|---|
| D3 | 卸载有备份+用户改动：改动仍在（F-01）；安装每个文件位置故障注入→回滚、registry 一致（F-02）；更新失败→旧安装可用；journal 崩溃恢复；`allowExistingLoader=false` 拒绝/`true` 备份；改路径→ fresh detect；卸载不看旧 `_gameInfo`；配置渲染纯函数断言；`ClearGenerated` 只删 `_AutoGeneratedTranslations.txt`；卸载保留用户新增文件 |
| D1 | 超时→`ProviderError.Timeout`→桥 502（F-08）；单条解析异常→`BadResponse`；共享 handler（构造计数）；200 条去重/single-flight（并发两次只 1 次 provider）；`TranslationMode.Direct` 不读写 TM；批大小/字符预算；占位符 `⟦N⟧` 与术语 "0"（F-14）；Libre 语言映射与真实格式；wire golden 400/401/413/502/200；错误不含 key/上游全文；`useCache=false` 门面语义 |
| D2 | v0.11 schema 夹具→迁移→行数/manual/方向/`projectId` 保留；`projects` 回填含 `ocr-live`；迁移失败回滚/备份；术语 project 作用域；`ClearAutoAsync(project)` 只清该项目；`QueryAsync` 分页/搜索；`SettingsSnapshot` 并发读写不抛；设置损坏→保留旧文件提示/不静默丢 token；`WorkspaceService` 失效报告（含失败） |
| D4 | `OcrDebounceState` 帧序列（首帧、稳定、连续变化、空文本、重复文本、失败重置）；小字变化样本触发（F-17）；Stop 等待/立即重启无旧结果（F-15）；会话选项快照与设置更新隔离（F-16）；DPI 首帧目标显示器（纯计算）；保留现有 5 个布局/归一/签名测试；`WorkArea` 无显示器时 Skip |
| D5 | 首页 `NextActions` 全状态表；项目切换后作用域；未保存草稿/脏检查；状态优先级（错误 > 提示）；Shell 不在 VM/代码后置里直接开 DB/复制文件；导航/页面注册 smoke（能手工走） |
| D6 | 版本一致性：health version == 程序集 informational version == 期望；wire golden（独立于 D1 的旧 test）；分层守卫；基准回归（相对 baseline 退化阈值）；CI 配置检查 |

**每项修复/特性至少一个会在旧实现上失败、在新实现上通过的测试**（P0 尤其：F-01/F-02 用 §10 的场景）。

### 8.3 性能 / 基准计划（D6 建 harness，先记录再设阈值）

新增一个 runnable harness（建议 `tools/LinguaForge.Bench` 控制台，不进默认测试；或 `tests/.../Benchmarks` 用 `[Trait("Category","Benchmark")]` 单独跑）。统一命令：

```powershell
dotnet run -c Release --project tools\LinguaForge.Bench -- --scenario all --out artifacts\bench\baseline-v0.12.json
# 或
powershell -ExecutionPolicy Bypass -File scripts\bench.ps1 -Warmup 2 -Runs 7
```

场景（同时埋点“SQLite 往返/连接次数”“provider 调用次数”“GC/耗时”）：

| 场景 | 负载 | 关键指标（目标/门） |
|---|---|---|
| `tm.batch_hit_200` | 10,000 行 TM；200 个全命中查询 | DB 往返 ≤1；p95 < 50 ms（本机） |
| `tm.query_page` | 10,000 行；`QueryAsync(page=200)` 搜索 | p95 < 100 ms；内存不随总行数线性分配（对比现 `Snapshot()`） |
| `pipeline.miss_200_fake` | 200 条全 miss + fake provider | provider 调用 1 次；DB 往返 ≤2；p95 < 100 ms（不含假延迟） |
| `provider.openai_fallback` | 强制批量解析失败 → 单条回退 8 条（假 handler） | 记录调用数/耗时；不得创建 O(N) 个 HttpClient（验证共享 handler） |
| `screen.signature_450x120` | 该尺寸 BGRA 帧 ×1,000 | p95 < 5 ms/帧；签名差异 < 1 ms；可加局部差值算法对比 |
| `ocr.debounce_100k` | 状态机 100k 次 `Observe`（虚拟帧） | < 200 ms；不随帧数分配大对象 |
| `install.60_files` / `install.rollback` | 临时目录 60 文件 + 每步/中途故障注入 | 安装 p95 < 3 s（本机 SSD）；故障注入回滚 100% 恢复、无残留 |
| `bridge.request_200` | Kestrel 回环 200 并发 GET（fake provider/缓存） | 无 500/locked；p95 记录；验证 single-flight/连接池 |

阈值原则：先记录 `baseline-v0.12.json`（同机/同 OS），后续 PR 用相对阈值（如正则化后中位数退化 >20% 报警）；绝对阈值仅作“异常回归”参考，不写死到不同机器。CI 可只跑“不设阈值的 smoke”或仅在 label/manual 跑 benchmark；常规 CI 保持快（<1 分钟）。

### 8.4 手动/发布验收（不改真实安装）

1. `--data-dir` 临时目录启动；`/api/health` 200 且版本 0.12.0；首页显示项目/阻塞项；重启后 token/项目/TM 仍在。
2. 用隔离的 Unity Mono 游戏**副本**：分析 → 计划/预览 → 安装 → 查看 BepInEx `LogOutput.log` 加载；再“更新/应用语言”不重装丢数据；卸载保留手动修改的文件（F-01 场景）。
3. 桥：模拟 GET/POST、人工改译后缓存失效、术语变更后自动记忆/自动缓存清理报告；XUnity 自动缓存只删生成文件。
4. OCR：真实窗口（或测试窗口）框选→浮动译文→移动/缩放/最小化/恢复→底边翻转→热键启停→Stop 再立即开始；验证文字变化重识别与无重复请求。
5. 失败/异常：提供方离线/超时（502 稳定 code）、端口占用（明确提示/恢复入口）、设置损坏（备份/提示）、重复启动（单实例提示）。
6. 发布：`scripts/build-release.ps1 -Version 0.12.0` 产出 zip；检查 `runtimes` 必需文件、文件版本、health 版本、README/CHANGELOG 数字一致。仅发布 owner 执行。

---

## 9. 需要 lead 拍板的 6 件事

| # | 决策 | 推荐（默认） | 影响 |
|---|---|---|---|
| 1 | v0.12 是否落 SQLite `projects` 表（含 `glossary.project_id`）？ | **落**（D2 M1）。项目上下文是工作台前提；旧 projectId 保留、只增字段 + user_version 迁移 | 不做则“项目作用域”只能 UI 假装，TM/术语仍全局，改变游戏时仍混数据 |
| 2 | 术语作用域方案 | `project_id TEXT NULL`（NULL=全局；旧行 NULL），项目条目优先；改术语失效按项目/受影响 source | 需要 D2 迁移 + 失效语义；若时间紧可先全局+显式标注，但需提醒跨游戏串术语 |
| 3 | UI/MVVM 深度与新依赖 | 轻量手写 VM（Shell/Home/新页面），旧页面抽为 UserControl；**不加新 NuGet**；保留 code-behind 的对话框/控件胶水 | 决定 D5 工作量；不加包避免锁文件/审批；不要为了 MVVM 重写 XAML 样式 |
| 4 | HTTP 池化方式 | `ProviderRegistry`/`ProviderHttpExecutor` 持有一个长生命周期 `SocketsHttpHandler`（+ 可注入 handler 测试）；不引入 `Microsoft.Extensions.Http` | F-07；若用 IHttpClientFactory 需加包+锁文件更新 |
| 5 | v0.12 的功能范围（一键汉化、OCR 多行/样式/引擎等） | 等 `task-1`/`task-2` 报告按 Must/Should/Won't 选；底层接口已预留（`WorkflowService`/`IOcrOverlayPresenter`/`IScreenSource`），不阻塞 M1 | 决定 M2 长度；不要把 parity 功能塞进 G0/D1–D4 的核心重构 |
| 6 | `ocr-live` 归属 | OCR 会话默认归属当前项目（能按目标窗口进程匹配更好）；匹配不到落内置“实时 OCR”项目；保留 `ocr-live` 旧数据迁移 | 不做则 OCR 译文继续跨游戏混存；做了只需一个归属 ID 字段/映射 |

（可选附议：单实例 mutex、端口冲突恢复、关闭挂起修复建议都并入 v0.12 的 P1 小修——成本低、用户可感知。）

---

## 10. 附录：本次临时验证记录

验证 harness 建在 `%TEMP%\lf-audit-verify`（非仓库），`net9.0-windows` 控制台引用 Release `LinguaForge.Core.dll`，Case A/B 用真实临时游戏目录与 pack；未使用仓库 `src/tests` 写入。输出原文（节选，已按 UTF-8 核对）：

```text
[A] HasExistingLoader=True ProjectId=g99901c937595
[A] installed files=4
[A] summary: 已移除/撤销 3 个文件，恢复 3 个原文件；1 个文件因安装后被修改而保留。
[A] winhttp after uninstall = 'old-loader'
[A] BUG_CONFIRMED=True

[B] install failed: UnauthorizedAccessException: Access to the path '...\GameB\b.txt' is denied.
[B] registry record after failure = null
[B] leftover a.txt exists=True content=new-a
[B] leftover winhttp exists=False
[B] leftover c.txt exists=False

[C] prepared.Text = ⟦⟦1⟧⟧ ; tokens = ⟦0⟧=>{0}, ⟦1⟧=>零
[C] restore failed: TranslationProviderException: 翻译未保留受保护占位符 ⟦0⟧。可以换用更遵守指令的模型，或缩短原文。

[D] caught type = System.Threading.Tasks.TaskCanceledException msg=simulated HttpClient timeout inner=
[D] is TranslationProviderException = False
```

| Case | 对应发现 | 结论 |
|---|---|---|
| A：已有 loader 安装 → 修改 `winhttp.dll` → 卸载 | F-01 | 摘要声称保留 1 个改动文件，实际被 `old-loader` 备份覆盖；**确认为 bug** |
| B：pack 的 `b.txt` 为只读 → 安装失败 | F-02 | `a.txt` 已复制到游戏、registry 为 null；**确认为 bug** |
| C：`{0}` + 术语 `0→零` | F-14 | 结构占位符被术语掩码破坏，`Restore` 抛 `TranslationProviderException`；**确认为 bug** |
| D：Handler 抛 `TaskCanceledException`（模拟 HttpClient.Timeout） | F-08 | 异常直接逃出 `ProviderRouter`，非 `TranslationProviderException`；桥会走 500 分支；**已确认类型** |

未复现（仅静态证据/推断，供评审）：F-03（需 GUI 交互；路径与调用链确定）、F-04/F-05/F-06 并发与退出挂起（需压力/UI 环境）、F-16/F-17 需真实显示器/OCR 帧。建议在 M0/M1 补对应自动化或手动脚本。

---

### 变更记录

- v1（2026-12-22）：初版落盘（§0–§3），随后补 §4–§10；未修改任何源码/测试/README。
