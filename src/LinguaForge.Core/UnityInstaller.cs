using System.Text;

namespace LinguaForge;

public static class UnityInstaller
{
    public static string RuntimeRoot
    {
        get
        {
            string? configured = Environment.GetEnvironmentVariable("LINGUAFORGE_RUNTIME_ROOT");
            return string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(AppContext.BaseDirectory, "runtimes", "Unity")
                : configured;
        }
    }

    public static bool HasPack(GameInfo game, string? runtimeRoot = null) => Directory.Exists(Path.Combine(runtimeRoot ?? RuntimeRoot, game.RuntimePack));

    public static async Task<InstallRecord> InstallAsync(GameInfo game, string sourceLang, string targetLang, int port,
        string token, string dataDir, InstallRegistry registry, bool allowExistingLoader, IProgress<string>? progress = null,
        CancellationToken ct = default, string? runtimeRoot = null)
    {
        if (game.HasExistingLoader && !allowExistingLoader)
            throw new InvalidOperationException("游戏目录已有 BepInEx/Doorstop/winhttp 加载器。为避免破坏已有 Mod，请先备份；确认覆盖时勾选“允许覆盖已有加载器（自动备份）”。");
        ct.ThrowIfCancellationRequested();
        string template = Path.Combine(runtimeRoot ?? RuntimeRoot, game.RuntimePack);
        if (!Directory.Exists(template)) throw new DirectoryNotFoundException("没有找到运行库模板：" + template);
        string? existingPid = ProcessLock(game);
        if (existingPid != null) throw new InvalidOperationException("游戏进程正在运行，请先退出游戏再安装。"+existingPid);

        var oldRecord = registry.Find(game.GamePath);
        if (oldRecord != null)
        {
            progress?.Report("检测到先前由本软件安装的记录，先撤销旧安装…");
            await UninstallAsync(game.GamePath, registry, report => progress?.Report(report), ct);
        }

        string timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        string backupDir = Path.Combine(dataDir, "backups", game.ProjectId, timestamp);
        var record = new InstallRecord
        {
            GamePath = game.GamePath, ProjectId = game.ProjectId, RuntimePack = game.RuntimePack,
            Backend = game.Backend, Architecture = game.Architecture,
            InstalledAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss")
        };

        // Copy the loader, BepInEx and the open-source XUnity plugin as one unit.
        var templateFiles = Directory.GetFiles(template, "*", SearchOption.AllDirectories);
        int copied = 0;
        foreach (string source in templateFiles)
        {
            ct.ThrowIfCancellationRequested();
            string rel = Path.GetRelativePath(template, source);
            string dest = Path.Combine(game.GamePath, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            string? backup = null;
            if (File.Exists(dest))
            {
                backup = Path.Combine(backupDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(dest, backup, true);
            }
            File.Copy(source, dest, true);
            record.Files.Add(new InstalledFile { RelativePath = rel, Sha256 = Security.Sha256File(dest), BackupPath = backup });
            copied++;
            if (copied % 40 == 0) progress?.Report($"正在部署 Unity 运行库：{copied}/{templateFiles.Length} 个文件…");
        }
        progress?.Report("正在生成 XUnity → LinguaForge 的连接配置…");

        string configRel = Path.Combine("BepInEx", "config", "AutoTranslatorConfig.ini");
        string configDest = Path.Combine(game.GamePath, configRel);
        Directory.CreateDirectory(Path.GetDirectoryName(configDest)!);
        string? configBackup = null;
        if (File.Exists(configDest))
        {
            configBackup = Path.Combine(backupDir, configRel);
            Directory.CreateDirectory(Path.GetDirectoryName(configBackup)!);
            File.Copy(configDest, configBackup, true);
        }
        string config = BuildAutoTranslatorConfig(game.ProjectId, sourceLang, targetLang, port, token);
        await File.WriteAllTextAsync(configDest, config, new UTF8Encoding(false), ct);
        record.Files.Add(new InstalledFile { RelativePath = configRel, Sha256 = Security.Sha256File(configDest), BackupPath = configBackup });
        registry.AddOrReplace(record);
        progress?.Report($"已完成：{game.RuntimePack} → {game.GamePath}");
        return record;
    }

    /// <summary>
    /// XUnity's generated translation file is only a secondary cache. LinguaForge's database is authoritative,
    /// so after a manual edit or glossary change the generated file is removed and XUnity asks the bridge again.
    /// Static/user-authored translation files are not touched.
    /// </summary>
    public static int ClearGeneratedXunityCache(string gamePath)
    {
        int removed = 0;
        try
        {
            string translationRoot = Path.Combine(gamePath, "BepInEx", "Translation");
            if (!Directory.Exists(translationRoot)) return 0;
            foreach (string file in Directory.GetFiles(translationRoot, "_AutoGeneratedTranslations.txt", SearchOption.AllDirectories))
            {
                try { File.Delete(file); removed++; } catch { }
            }
        }
        catch { }
        return removed;
    }

    public static async Task<string> UninstallAsync(string gamePath, InstallRegistry registry, Action<string>? report = null, CancellationToken ct = default)
    {
        var record = registry.Find(gamePath);
        if (record == null) return "本软件没有这个游戏的安装记录。";
        int removed = 0, changed = 0, restored = 0;
        foreach (var file in record.Files)
        {
            ct.ThrowIfCancellationRequested();
            string dest = Path.Combine(record.GamePath, file.RelativePath);
            if (File.Exists(dest))
            {
                string current = Security.Sha256File(dest);
                if (current == file.Sha256) { File.Delete(dest); removed++; }
                else if (string.Equals(file.RelativePath, Path.Combine("BepInEx", "config", "AutoTranslatorConfig.ini"), StringComparison.OrdinalIgnoreCase))
                {
                    // XUnity may rewrite/normalize its generated INI while running. It is our generated
                    // wiring, not a user document, so it must not survive an uninstall pointing at a dead bridge.
                    File.Delete(dest);
                    removed++;
                }
                else { changed++; report?.Invoke("保留被改动过的文件，不自动删除：" + file.RelativePath); }
            }
            if (!string.IsNullOrEmpty(file.BackupPath) && File.Exists(file.BackupPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file.BackupPath, dest, true);
                restored++;
            }
        }
        registry.Remove(record.GamePath);
        string summary = $"已移除/撤销 {removed} 个文件，恢复 {restored} 个原文件；{changed} 个文件因安装后被修改而保留。";
        report?.Invoke(summary);
        await Task.CompletedTask;
        return summary;
    }

    private static string? ProcessLock(GameInfo game)
    {
        string proc = Path.GetFileNameWithoutExtension(game.ExecutableName);
        try
        {
            var running = System.Diagnostics.Process.GetProcessesByName(proc);
            if (running.Length > 0)
            {
                try { return $"检测到进程：{proc} (PID {string.Join(",", running.Select(p => p.Id))})"; }
                finally { foreach (var p in running) p.Dispose(); }
            }
        }
        catch { }
        return null;
    }

    private static string BuildAutoTranslatorConfig(string projectId, string from, string to, int port, string token)
    {
        from = LanguageCodes.Normalize(from);
        to = LanguageCodes.Normalize(to);
        // XUnity.AutoTranslator 5.6.4 ships CustomTranslate (GET, one text, plain-text body). The token is
        // embedded in the localhost path because this upstream endpoint has no header/static-field option.
        // Keys not set here use XUnity's own defaults.
        return $$"""
[Service]
Endpoint=CustomTranslate
FallbackEndpoint=

[General]
Language={{to}}
FromLanguage={{from}}

[Files]
Directory=Translation\{Lang}\Text
OutputFile=Translation\{Lang}\Text\_AutoGeneratedTranslations.txt
SubstitutionFile=Translation\{Lang}\Text\_Substitutions.txt
PreprocessorsFile=Translation\{Lang}\Text\_Preprocessors.txt
PostprocessorsFile=Translation\{Lang}\Text\_Postprocessors.txt

[TextFrameworks]
EnableUGUI=True
EnableUIElements=True
EnableNGUI=True
EnableTextMeshPro=True
EnableTextMesh=True
EnableIMGUI=True

[Behaviour]
EnableBatching=True
EnableUIResizing=True
HandleRichText=True
GeneratePartialTranslations=False
TextGetterCompatibilityMode=False
OverrideFont=
OverrideFontTextMeshPro=
FallbackFontTextMeshPro=

[Texture]
EnableTextureTranslation=False

[Custom]
Url=http://127.0.0.1:{{port}}/api/xunity/{{projectId}}/translate/v1/{{token}}
EnableShortDelay=True
DisableSpamChecks=True
""";
    }
}
