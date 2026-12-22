# LinguaForge v0.15.0 验证与封装记录

日期：2026-12-22（Asia/Shanghai）

## 发布内容

- 发布版本：**v0.15.0**（由 v0.12 未发布开发树累积，并包含每游戏增量翻译记忆与实验性 IL2CPP x64/x86 运行库）。
- 发布提交：`5a50cebec5146bc67dfc53c68882d59c6d6ffad8`（`chore(release): v0.15.0`）。
- 便携包：`artifacts\LinguaForge-0.15.0-win-x64.zip`
- 大小：**105,932,049 字节（101.02 MiB）**，711 个 zip 条目。
- SHA-256：`2b7974a66fde2ee95d7509b153af5b6e28bda8f53899eec7f220b23959a09ee7`
  （同时写入 `artifacts\SHA256SUMS-v0.15.0.txt`）。
- 形态：framework-dependent 未签名便携包；目标机需要 .NET 9 Desktop Runtime。
  完整包内含四套 Unity 运行库：Mono x64/x86（官方 5.4.23.6 + XUnity 5.6.4）与实验性
  IL2CPP x64/x86（BepInEx 6.0.0-dev + XUnity 5.6.1），含 `RUNTIME_MANIFEST.txt` 与许可文件。

## 封装流程结果

- `powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1`：
  restore 锁模式 → Release 构建 → 全量测试 → `dotnet publish` → 必需运行库检查 → zip。
- `dotnet build LinguaForge.sln -c Release`：**0 warning / 0 error**。
- `dotnet test LinguaForge.sln -c Release --no-build --no-restore`：**155/155 通过，0 失败，0 跳过**（约 8 秒）。
- 发布版 `LinguaForge.exe`：FileVersion `0.15.0.0`；ProductVersion `0.15.0+5a50ceb…`
  （由 SDK 附加源码提交元数据）。`/api/health`：HTTP 200，
  `{"ok":true,"service":"LinguaForge","version":"0.15.0"}`。
- 实际从 `artifacts\LinguaForge-0.15.0-win-x64\LinguaForge.exe` 启动：窗口标题正常、核心进程运行、
  桥健康检查 200；该打包实例保留为当前运行实例。打包后的 zip 711 个条目全部可读取解压，
  解压总量 253,729,351 字节，坏条目 0。
- 四套运行库文件数：Mono-x64 56、Mono-x86 56、IL2CPP-x64 268、IL2CPP-x86 266；
  `RUNTIME_MANIFEST.txt` 4 份；运行库许可相关文件 12 份。
- 包内无用户数据（无 `linguaforge.db` / `installs.json` / `games.json` / `settings.json` /
  游戏存档 / API Key）；运行库目录被 Git 忽略、仅随包提供。

## 集成与增量翻译记忆回归

- 全量 155 条测试包含 `ProjectMemoryTests` 20 条与 `IncrementalCoordinatorTests` 10 条：
  安全前缀只送新增、三次连续追加、精确缓存/重启、非安全边界整段回退、带上下文开关、
  single-flight、取消后故障清理、复用 delta unit 的 SQLite 镜像一致性、旧 SQLite 迁移等。
- 真实本地 Qwen 经 HTTP 桥的冒烟（合成游戏目录）：首句 → 追加句第二次只产生新增 Unit；
  重复完整句约 0ms 命中；重启后约 95ms 从 `LinguaForge\memory` JSONL 命中；
  SQLite 只镜像 2 条 Unit 源，不写派生完整长句。
- 实机既有记忆迁移：启动 v0.15.0 后，从原有 SQLite 中迁移出 42 个 Unit / 42 个 View 到
  `游戏目录\LinguaForge\memory\ja-to-zh-CN.jsonl`（另有 `project.json`）；JSONL 解析坏行 0，
  UI 显示「每游戏翻译档 1 个文件 / 42 个 Unit / 42 个 View」，默认开关为启用、带上下文关闭。

## CI 与 GitHub Release

- 发布提交 CI：<https://github.com/looooooooose/LinguaForge/actions/runs/51086031061>
  （`windows-latest`：restore → Release 构建 → 155 项测试；completed / success）。
- GitHub Release：<https://github.com/looooooooose/LinguaForge/releases/tag/v0.15.0>，
  附件 `LinguaForge-0.15.0-win-x64.zip`（SHA-256 同上）。
- 说明：本版没有代码签名/MSI；v0.12.0 只作为开发工作树编号，从未单独发布。
