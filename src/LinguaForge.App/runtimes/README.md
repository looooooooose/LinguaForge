# Unity 运行库包（本地放置，不提交）

安装器需要的 Doorstop/BepInEx/XUnity 是运行时负载：体积较大、与 Unity 版本相关，所以二进制不进入 Git。可通过仓库脚本从已锁定的官方资产重建：

```powershell
powershell -ExecutionPolicy Bypass -File ..\..\..\scripts\fetch-unity-runtime.ps1
# 强制只用官方直连：-NoMirror
# 离线或测试时复用已核验下载缓存：-CacheDirectory <downloads-dir>
```

`scripts/unity-runtime.lock.json` 固定了官方资产的 URL、大小和 GitHub Release API 给出的 SHA-256。脚本先尝试 GitHub 官方直连；失败时仅在使用镜像后仍按官方摘要校验，内容一致才接受。所有归档和两个 pack 的完整清单也写入本地 `RUNTIME_MANIFEST.txt`。

当前已锁定的 Mono 负载：

| 包 | 输入 | 版本 |
| --- | --- | --- |
| `Mono-x64` | BepInEx win x64 + XUnity.AutoTranslator BepInEx + ResourceRedirector BepInEx | 5.4.23.6 / 5.6.4 / 2.1.0 |
| `Mono-x86` | 同上 x86 | 5.4.23.6 / 5.6.4 / 2.1.0 |

Pinned license evidence (at their official release tags): `LICENSE` for BepInEx v5.4.23.6 and XUnity.AutoTranslator v5.6.4 is the MIT license. Copies are tracked in `third_party/UnityRuntime/` and copied to each pack's `LICENSES/` folder.

```text
Unity/Mono-x64|Mono-x86/
  winhttp.dll
  doorstop_config.ini
  .doorstop_version
  BepInEx/core/...
  BepInEx/plugins/XUnity.AutoTranslator/Translators/CustomTranslate.dll
  BepInEx/plugins/XUnity.ResourceRedirector/...
  LICENSES/...
  RUNTIME_MANIFEST.txt
```

`AutoTranslatorConfig.ini` 不在模板中，由安装器按项目、语言、桥端口与随机 token 生成到 `BepInEx/config/AutoTranslatorConfig.ini`。该目录（`runtimes/Unity/`）被 `.gitignore` 忽略；构建时已有文件会复制到输出目录的 `runtimes/Unity/`。应用也可用环境变量 `LINGUAFORGE_RUNTIME_ROOT` 指向其他组装根目录。

**官方 XUnity 5.6.4 的端点差异**：该版本只包含 `CustomTranslate`（`Endpoint=CustomTranslate`，GET，单条，纯文本响应）。因此生成的配置使用 `[Custom] Url=http://127.0.0.1:<port>/api/xunity/<projectId>/translate/v1/<token>`；旧版 `CustomTranslateV2` 不再作为配置目标。需要批量的旧端点 POST 路由仍保留在桥中仅作兼容测试。

**IL2CPP 未包含在此脚本内**：BepInEx 6 的 IL2CPP 负载需匹配目标 Unity 版本/后端 interop，不能像 Mono 一样用一组通用 5.4 资产代替；待取得经过目标游戏验证的版本和有出处的校验值后再加入 lock。
