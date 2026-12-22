# Changelog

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
