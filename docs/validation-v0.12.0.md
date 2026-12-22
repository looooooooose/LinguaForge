# LinguaForge v0.12.0 验证记录

日期：2026-12-22
代码：`6b95711`（`origin/main`），目标版本 0.12.0

## 1. 团队分工与产出

| 分工 | 产出 |
|---|---|
| 注入翻译对标 | `docs/research/injection-parity.md` + 4 张 RenpyThief 窗口裁切参考图；只读原目录/配置，UI 观察用 `%TEMP%` 副本 |
| OCR 对标 | `docs/research/ocr-parity.md` + 2 张依据 LunaTranslator 源码/配置整理的自绘示意图 |
| 架构与缺陷审计 | `docs/research/architecture-audit-v0.12.md`（24 条缺陷/风险、复现、分层与并行写域） |
| 安装事务 | `UnityInstaller.cs`、`GameInstallationTests.cs`：F-01/F-02、journal、回滚、更新保旧版 |
| 翻译管线 | `Providers.cs`、`TranslationCoordinator.cs`、`LocalBridge.cs`、`TextProtection.cs` 及对应测试 |
| OCR 核心 | `OcrService.cs`、`OcrWindowController.cs`、`OcrBlocks.cs`、`NativeMethods.cs`、`OcrParityTests.cs` |
| 工作台 UI | `MainWindow.xaml(.cs)`、`App.xaml`：拖放首页、一键汉化并启动、游戏库、OCR 新设置 |
| 工作流测试 | `GameWorkflow.cs`/`GameWorkflowTests.cs` 27 例：Inspector、Library、Install/Uninstall/Rename/安全失败分支 |

## 2. 已运行验证

- `dotnet build LinguaForge.sln -c Release --no-restore`：**0 警告 0 错误**。
- `dotnet test LinguaForge.sln -c Release --no-build --no-restore`：**125/125 通过，0 跳过**（约 8 秒）；增量翻译记忆加入后全量 **155/155**（新增 ProjectMemoryTests 20 + IncrementalCoordinatorTests 10）。
- GitHub Actions `CI`（windows-latest）：[run 51065989235 成功](https://github.com/looooooooose/LinguaForge/actions/runs/51065989235)。
- 实际启动新构建（独立 `--data-dir _envcheck/v012-smoke`）：窗口标题正常；`/api/health` → `200 {"ok":true,"service":"LinguaForge","version":"0.12.0"}`；`FileVersion=0.12.0.0`。
- 首页 UI：Windows MCP 截图确认工作台游戏优先布局；UI 子智能体实机走通目录选择→分析卡→一键 `InstallAsync→LaunchAsync`（临时假 Unity 目录，真实复制 Mono-x64 运行库并写 games.json/installs.json）、已有加载器确认门、重装、游戏库启动/改名/移除/恢复。
- OCR：`OcrParityTests` 21 条 + 原 `OcrLogicTests` 6 条；WPF/WDA 运行时探针确认透明置顶 overlay/picker 不被 GDI 截到；真实 `OcrOverlayWindow("inplace")` 像素探针确认背景/文字绘制与 resize 清旧块。
- 单次 OCR 接线后的真实应用验证：点按钮后出现全屏 picker；因自动拖选落到 DSH 窗口，OCR 选中其中文段落，真实 Qwen 完成翻译并在 `ocr-live` 落库，`OcrResultPreview` 同时更新。说明按钮→选区→OCR→批量翻译→预览/记忆链路实际通。
- 「再次 OCR」真实应用验证：结果 overlay 保持可见 ≥70 秒（矩形 275,676–780,765），按 `Ctrl+Alt+Shift+O` 后 overlay 关闭、主窗口恢复、状态为「单次 OCR 已关闭。」。
- CI、构建、测试不修改参考工具目录；参考工具截图/文档已检查，没有把随机 API Key、账号口令或本机用户目录绝对路径提交进仓库。

## 3. 本轮仍未完成/待手工确认

1. **日语清晰样本的最终手动原地覆盖截图**：截至本记录最后一次读取，独立 smoke 数据目录的 `ocr-live` 仅 1 条（来自误选 DSH 中文段落），用户手动框选日语测试窗的结果尚未写入。不能把这次中文误选当作日语 OCR 质量验证。
2. **常驻 live inplace 的完整真实循环**：逐行几何/布局有单测，WDA/overlay 有像素探针；未完成真实窗口多次文字变化下的视觉验收。
3. **原生非 Unity 注入**：Ren'Py/RPG Maker/通用 H-code 未实现；本轮只识别并引导 OCR，不写入其目录。
4. **其他路线**：`--play`/单实例管道/游戏目录快捷启动器未实现；WGC/GPU 独占全屏、真实多显示器混合 DPI、Win10、代码签名/MSI 仍未完成。
5. v0.12.0 已提交并推送到 `main`、CI 通过；未自动创建 GitHub `v0.12.0` Release 资产（运行中的手动验证实例占用构建输出）。

## 4. 关键限制

参考工具行为来自只读分析与有限 UI 观察（RenpyThief 登录/付费/实际注入未验证；Luna 未运行，仅源码/配置）；`docs/research/` 中的证据强度和不确定项保留原文。测试中使用的是独立临时数据/游戏副本，未对原始游戏或用户 API Key 执行写操作。
