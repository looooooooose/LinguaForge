using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

[assembly: InternalsVisibleTo("LinguaForge.Tests")]

namespace LinguaForge;

public static class UnityInstaller
{
    private static readonly string ConfigRelativePath = Path.Combine("BepInEx", "config", "AutoTranslatorConfig.ini");
    private static readonly SemaphoreSlim TransactionGate = new(1, 1);
    private const string JournalFolderName = ".linguaforge";
    private const string JournalFilePrefix = "install-journal-";
    private const string PendingIndexFolderName = ".pending";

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
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(registry);
        if (string.IsNullOrWhiteSpace(dataDir)) throw new ArgumentException("数据目录不能为空。", nameof(dataDir));

        await TransactionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string fullDataDir = Path.GetFullPath(dataDir);
            string normalizedGamePath = NormalizePath(game.GamePath);
            Action<string>? report = progress is null ? null : message => progress.Report(message);

            // A previous process may have died in the middle of an install/update. Roll that
            // transaction back to its pre-install state before planning the new one.
            RecoverPendingForGame(normalizedGamePath, registry, report);
            ct.ThrowIfCancellationRequested();

            if (game.HasExistingLoader && !allowExistingLoader)
                throw new InvalidOperationException("游戏目录已有 BepInEx/Doorstop/winhttp 加载器。为避免破坏已有 Mod，请先备份；确认覆盖时勾选“允许覆盖已有加载器（自动备份）”。");
            string template = Path.Combine(runtimeRoot ?? RuntimeRoot, game.RuntimePack);
            if (!Directory.Exists(template)) throw new DirectoryNotFoundException("没有找到运行库模板：" + template);
            string? existingPid = ProcessLock(game);
            if (existingPid != null) throw new InvalidOperationException("游戏进程正在运行，请先退出游戏再安装。" + existingPid);

            return InstallTransaction(game, sourceLang, targetLang, port, token, fullDataDir, registry, progress, ct, template);
        }
        finally
        {
            TransactionGate.Release();
        }
    }

    /// <summary>
    /// Rolls back install/update journals that were left behind by an interrupted process.
    /// Pass a game directory to recover just that game. Otherwise pass dataDir (and leave gamePath null)
    /// to scan the pending-transaction index for every game, including a first install that crashed
    /// before it could write a registry record. Without dataDir, registry-known games are scanned.
    /// </summary>
    public static int RecoverPendingTransactions(InstallRegistry registry, string? gamePath = null, Action<string>? report = null, string? dataDir = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        TransactionGate.Wait();
        try
        {
            if (gamePath != null) return RecoverPendingForGame(NormalizePath(gamePath), registry, report);

            var candidates = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? indexDirectory = string.IsNullOrWhiteSpace(dataDir) ? null : PendingIndexDirectory(Path.GetFullPath(dataDir));
            if (indexDirectory != null && Directory.Exists(indexDirectory))
            {
                foreach (string file in Directory.GetFiles(indexDirectory, "*.json").OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                {
                    PendingIndex? index;
                    try { index = JsonSerializer.Deserialize<PendingIndex>(File.ReadAllText(file, Encoding.UTF8), JsonFile.Options); }
                    catch
                    {
                        try { File.Move(file, file + ".corrupt", true); } catch { }
                        continue;
                    }
                    if (index == null || string.IsNullOrWhiteSpace(index.GamePath)) { TryDeleteFile(file); continue; }
                    string normalized = NormalizePath(index.GamePath);
                    if (seen.Add(normalized)) candidates.Add(normalized);
                }
            }
            foreach (var record in registry.Snapshot())
            {
                string normalized = NormalizePath(record.GamePath);
                if (seen.Add(normalized)) candidates.Add(normalized);
            }

            int recovered = 0;
            var errors = new List<string>();
            foreach (string candidate in candidates)
            {
                try { recovered += RecoverPendingForGame(candidate, registry, report); }
                catch (Exception ex) { errors.Add(ex.Message); }
            }

            // Drop index entries for transactions that are already committed or fully rolled back.
            if (indexDirectory != null && Directory.Exists(indexDirectory))
            {
                foreach (string file in Directory.GetFiles(indexDirectory, "*.json"))
                {
                    PendingIndex? index = null;
                    try { index = JsonSerializer.Deserialize<PendingIndex>(File.ReadAllText(file, Encoding.UTF8), JsonFile.Options); } catch { }
                    if (index == null || string.IsNullOrWhiteSpace(index.GamePath) || !HasPendingJournal(NormalizePath(index.GamePath)))
                        TryDeleteFile(file);
                }
                TryDeleteEmptyDirectory(indexDirectory);
            }

            if (errors.Count > 0) throw new IOException(string.Join("；", errors));
            return recovered;
        }
        finally
        {
            TransactionGate.Release();
        }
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
        ArgumentNullException.ThrowIfNull(registry);
        await TransactionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();

            // Finish (roll back) any install/update that was interrupted before touching this record.
            RecoverPendingForGame(NormalizePath(gamePath), registry, report);
            ct.ThrowIfCancellationRequested();

            var record = FindRecord(registry, gamePath);
            if (record == null) return "本软件没有这个游戏的安装记录。";

            int removed = 0, changed = 0, restored = 0;
            foreach (var file in record.Files)
            {
                ct.ThrowIfCancellationRequested();
                string rel = file.RelativePath;
                string dest = Path.Combine(record.GamePath, rel);
                bool isConfig = IsConfigRelative(rel);
                bool hasBackup = !string.IsNullOrEmpty(file.BackupPath) && File.Exists(file.BackupPath);

                if (Directory.Exists(dest))
                {
                    // Something replaced the installed file with a directory; never delete a directory.
                    changed++;
                    report?.Invoke("保留被改动过的文件，不自动删除：" + rel);
                    continue;
                }

                if (File.Exists(dest))
                {
                    string current = Security.Sha256File(dest);
                    bool ours = string.Equals(current, file.Sha256, StringComparison.OrdinalIgnoreCase);
                    if (ours || isConfig)
                    {
                        // The generated INI is our wiring even when XUnity rewrote/normalized it at runtime.
                        DeleteFileForce(dest);
                        removed++;
                        if (hasBackup)
                        {
                            RestoreBackupFile(file.BackupPath!, dest);
                            restored++;
                        }
                    }
                    else
                    {
                        // F-01: a user-modified file must be kept AND its old backup must not overwrite it.
                        changed++;
                        report?.Invoke("保留被改动过的文件，不自动删除：" + rel);
                    }
                }
                else if (hasBackup)
                {
                    // Installed file disappeared after install: restoring the original is safe and expected.
                    RestoreBackupFile(file.BackupPath!, dest);
                    restored++;
                }
            }

            // Once all installed files are gone, remove only directories that became empty.
            // A directory with any user/mod file left is deliberately preserved (TryDelete is a no-op).
            string uninstallRoot = NormalizePath(record.GamePath);
            var emptiedParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in record.Files)
            {
                string? parent = Path.GetDirectoryName(Path.Combine(uninstallRoot, file.RelativePath));
                while (!string.IsNullOrWhiteSpace(parent) &&
                       !string.Equals(parent, uninstallRoot, StringComparison.OrdinalIgnoreCase) &&
                       parent.StartsWith(uninstallRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    emptiedParents.Add(parent);
                    parent = Path.GetDirectoryName(parent);
                }
            }
            foreach (string directory in emptiedParents.OrderByDescending(directory => directory.Length).ToList())
                TryDeleteEmptyDirectory(directory);
            TryDeleteEmptyDirectory(Path.Combine(uninstallRoot, "BepInEx"));
            TryDeleteEmptyDirectory(Path.Combine(uninstallRoot, JournalFolderName));

            registry.Remove(record.GamePath);
            string summary = $"已移除/撤销 {removed} 个文件，恢复 {restored} 个原文件；{changed} 个文件因安装后被修改而保留。";
            report?.Invoke(summary);
            return summary;
        }
        finally
        {
            TransactionGate.Release();
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Install transaction: plan -> journal -> per-file staged replace -> registry -> remove journal.
    // Any failure before the journal is removed restores every file (and the registry) to its
    // pre-transaction state. The journal is stored in the game's .linguaforge folder so a later
    // install/uninstall (or RecoverPendingTransactions) can finish the rollback after a crash.
    // ---------------------------------------------------------------------------------------------

    private static InstallRecord InstallTransaction(GameInfo game, string sourceLang, string targetLang, int port,
        string token, string dataDir, InstallRegistry registry, IProgress<string>? progress, CancellationToken ct, string template)
    {
        var oldRecord = FindRecord(registry, game.GamePath);

        string txId = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N")[..8];
        string journalDir = Path.Combine(game.GamePath, JournalFolderName);
        string journalPath = PendingJournalPath(game.GamePath, txId);
        string pendingIndexPath = PendingIndexPath(dataDir, txId);
        string txDir = Path.Combine(dataDir, "backups", string.IsNullOrWhiteSpace(game.ProjectId) ? "unknown" : game.ProjectId, txId);
        string rollbackDir = Path.Combine(txDir, ".rollback");

        var journal = new InstallJournal
        {
            Version = 1,
            TransactionId = txId,
            Kind = "install",
            DataDir = dataDir,
            GamePath = game.GamePath,
            ProjectId = game.ProjectId,
            CreatedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            TransactionDirectory = txDir,
            HadPreviousRecord = oldRecord != null,
            PreviousRecord = oldRecord == null ? null : CloneRecord(oldRecord)
        };

        var newFiles = new List<InstalledFile>();
        var steps = new List<WriteStep>();
        var plannedRels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var oldByRel = new Dictionary<string, InstalledFile>(StringComparer.OrdinalIgnoreCase);
        if (oldRecord != null)
            foreach (var file in oldRecord.Files)
                oldByRel[NormalizeRelative(file.RelativePath)] = file;

        void AddWrite(string rel, string? sourcePath, string? textContent, bool isConfig)
        {
            plannedRels.Add(NormalizeRelative(rel));
            string dest = Path.Combine(game.GamePath, rel);
            if (Directory.Exists(dest))
                throw new IOException($"安装失败：{rel} 在游戏目录中是一个文件夹，无法写入文件。请先移走后重试。");

            bool existed = File.Exists(dest);
            string? originalSha = existed ? Security.Sha256File(dest) : null;
            bool originalReadOnly = existed && IsReadOnly(dest);
            oldByRel.TryGetValue(NormalizeRelative(rel), out var oldEntry);

            if (oldEntry != null && existed && !isConfig &&
                !string.Equals(originalSha, oldEntry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                // User changed this installed file after install. An update must not silently overwrite it.
                // Keep the old recorded hash so a later uninstall still recognises it as user-modified
                // and leaves both the file and its original backup alone.
                newFiles.Add(new InstalledFile { RelativePath = oldEntry.RelativePath, Sha256 = oldEntry.Sha256, BackupPath = oldEntry.BackupPath });
                progress?.Report("保留安装后被改动的文件，更新时不覆盖：" + rel);
                return;
            }

            string? recordBackup = oldEntry != null ? oldEntry.BackupPath : existed ? Path.Combine(txDir, rel) : null;
            int index = journal.Entries.Count;
            var entry = new InstallJournalEntry
            {
                RelativePath = rel,
                DestPath = dest,
                Operation = "write",
                OriginalExisted = existed,
                OriginalSha256 = originalSha,
                OriginalReadOnly = originalReadOnly,
                RollbackPath = existed ? Path.Combine(rollbackDir, index.ToString()) : null,
                TempPath = Path.Combine(Path.GetDirectoryName(dest)!, "." + Path.GetFileName(dest) + ".lf-tmp-" + txId + "-" + index),
                PermanentBackupPath = oldEntry == null && existed ? Path.Combine(txDir, rel) : null
            };
            journal.Entries.Add(entry);
            var recordFile = new InstalledFile { RelativePath = rel, Sha256 = "", BackupPath = recordBackup };
            newFiles.Add(recordFile);
            steps.Add(new WriteStep { Entry = entry, SourcePath = sourcePath, TextContent = textContent, IsConfig = isConfig, RecordFile = recordFile });
        }

        var templateItems = new List<(string Source, string Rel)>();
        foreach (string source in Directory.GetFiles(template, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(template, source);
            if (IsConfigRelative(rel)) continue; // the generated INI below is authoritative
            templateItems.Add((source, rel));
        }
        templateItems.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Rel, right.Rel));

        foreach (var item in templateItems) AddWrite(item.Rel, item.Source, null, false);
        AddWrite(ConfigRelativePath, null, BuildAutoTranslatorConfig(game.ProjectId, sourceLang, targetLang, port, token), true);

        // Files that belonged to the previous install but no longer exist in the new pack are retired
        // in the same transaction (remove if untouched/config; restore their original backup).
        if (oldRecord != null)
        {
            foreach (var oldFile in oldRecord.Files)
            {
                string rel = oldFile.RelativePath;
                if (plannedRels.Contains(NormalizeRelative(rel))) continue;
                string dest = Path.Combine(game.GamePath, rel);
                bool isConfig = IsConfigRelative(rel);
                bool hasBackup = !string.IsNullOrEmpty(oldFile.BackupPath) && File.Exists(oldFile.BackupPath);

                if (Directory.Exists(dest))
                {
                    progress?.Report("旧安装文件的位置现在是文件夹，保留不动：" + rel);
                    continue;
                }

                bool existed = File.Exists(dest);
                string? currentSha = existed ? Security.Sha256File(dest) : null;
                if (existed && !isConfig && !string.Equals(currentSha, oldFile.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    progress?.Report("保留被改动过的旧安装文件：" + rel);
                    continue;
                }
                if (!existed && !hasBackup) continue;

                int index = journal.Entries.Count;
                journal.Entries.Add(new InstallJournalEntry
                {
                    RelativePath = rel,
                    DestPath = dest,
                    Operation = "retire",
                    OriginalExisted = existed,
                    OriginalSha256 = currentSha,
                    OriginalReadOnly = existed && IsReadOnly(dest),
                    RollbackPath = existed ? Path.Combine(rollbackDir, index.ToString()) : null,
                    BackupSourcePath = hasBackup ? oldFile.BackupPath : null
                });
            }
        }

        foreach (var entry in journal.Entries)
            CollectMissingDirectories(journal.CreatedDirectories, Path.GetDirectoryName(entry.DestPath));

        var record = new InstallRecord
        {
            GamePath = game.GamePath, ProjectId = game.ProjectId, RuntimePack = game.RuntimePack,
            Backend = game.Backend, Architecture = game.Architecture,
            InstalledAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Files = newFiles
        };

        try
        {
            Directory.CreateDirectory(journalDir);
            JsonFile.Save(journalPath, journal);
            // The index lets a later startup find even a crashed first install (no registry record yet).
            JsonFile.Save(pendingIndexPath, new PendingIndex { TransactionId = txId, GamePath = game.GamePath });
        }
        catch
        {
            try { if (File.Exists(journalPath)) File.Delete(journalPath); } catch { }
            try { if (File.Exists(pendingIndexPath)) File.Delete(pendingIndexPath); } catch { }
            TryDeleteEmptyDirectory(journalDir);
            TryDeleteEmptyDirectory(PendingIndexDirectory(dataDir));
            throw;
        }

        bool registryMayHaveChanged = false;
        try
        {
            int templateTotal = steps.Count(step => !step.IsConfig);
            int templateDone = 0;
            foreach (var step in steps)
            {
                ct.ThrowIfCancellationRequested();
                if (step.IsConfig)
                {
                    progress?.Report("正在生成 XUnity → LinguaForge 的连接配置…");
                }
                else
                {
                    templateDone++;
                    progress?.Report($"正在部署 Unity 运行库：{templateDone}/{templateTotal} 个文件…");
                }
                ct.ThrowIfCancellationRequested();
                ApplyWriteStep(step);
            }

            var retireEntries = journal.Entries.Where(entry => entry.Operation == "retire").ToList();
            if (retireEntries.Count > 0)
            {
                progress?.Report("正在清理更新后不再需要的旧安装文件…");
                foreach (var entry in retireEntries)
                {
                    ct.ThrowIfCancellationRequested();
                    ApplyRetireStep(entry);
                }
            }

            progress?.Report("正在登记安装记录…");
            registryMayHaveChanged = true;
            if (oldRecord != null && !string.Equals(oldRecord.GamePath, record.GamePath, StringComparison.OrdinalIgnoreCase))
                registry.Remove(oldRecord.GamePath);
            registry.AddOrReplace(record);

            // Commit point: once the journal is removed the new install is durable.
            File.Delete(journalPath);
            TryDeleteEmptyDirectory(journalDir);
            TryDeleteFile(pendingIndexPath);
            TryDeleteEmptyDirectory(PendingIndexDirectory(dataDir));
            CleanupCommittedTransaction(txDir);
            CleanupEmptyBackupParents(txDir, dataDir);
            progress?.Report($"已完成：{game.RuntimePack} → {game.GamePath}");
            return record;
        }
        catch (Exception ex)
        {
            var rollbackErrors = RollbackInstall(journal, registry, registryMayHaveChanged, journalPath);
            if (rollbackErrors.Count == 0) throw;
            throw new InvalidOperationException(
                "安装失败，且自动回滚未能完全恢复。请重新运行安装以再次尝试恢复，或从备份目录手动处理。原始错误：" + ex.Message +
                "；回滚问题：" + string.Join("；", rollbackErrors), ex);
        }
    }

    private static void ApplyWriteStep(WriteStep step)
    {
        var entry = step.Entry;
        string? parent = Path.GetDirectoryName(entry.DestPath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        if (entry.OriginalExisted)
        {
            if (string.IsNullOrEmpty(entry.RollbackPath)) throw new InvalidOperationException("回滚日志缺少备份路径：" + entry.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(entry.RollbackPath)!);
            File.Copy(entry.DestPath, entry.RollbackPath, true);
        }
        if (!string.IsNullOrEmpty(entry.PermanentBackupPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(entry.PermanentBackupPath)!);
            File.Copy(entry.DestPath, entry.PermanentBackupPath, true);
        }

        string temp = entry.TempPath ?? throw new InvalidOperationException("回滚日志缺少临时路径：" + entry.RelativePath);
        if (File.Exists(temp)) DeleteFileForce(temp);
        if (step.SourcePath != null) File.Copy(step.SourcePath, temp, false);
        else if (step.TextContent != null) File.WriteAllText(temp, step.TextContent, new UTF8Encoding(false));
        else throw new InvalidOperationException("没有可供安装的内容：" + entry.RelativePath);

        string sha = Security.Sha256File(temp);
        File.Move(temp, entry.DestPath, true);
        if (!string.Equals(Security.Sha256File(entry.DestPath), sha, StringComparison.OrdinalIgnoreCase))
            throw new IOException("安装后校验失败，文件内容与暂存副本不一致：" + entry.RelativePath);
        step.RecordFile.Sha256 = sha;
    }

    private static void ApplyRetireStep(InstallJournalEntry entry)
    {
        if (entry.OriginalExisted)
        {
            if (string.IsNullOrEmpty(entry.RollbackPath)) throw new InvalidOperationException("回滚日志缺少备份路径：" + entry.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(entry.RollbackPath)!);
            File.Copy(entry.DestPath, entry.RollbackPath, true);
            if (File.Exists(entry.DestPath)) DeleteFileForce(entry.DestPath);
        }
        if (!string.IsNullOrEmpty(entry.BackupSourcePath) && File.Exists(entry.BackupSourcePath))
        {
            string? parent = Path.GetDirectoryName(entry.DestPath);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            if (File.Exists(entry.DestPath)) DeleteFileForce(entry.DestPath);
            File.Copy(entry.BackupSourcePath, entry.DestPath, true);
        }
    }

    /// <summary>Undo every entry in reverse order, restore the registry, then discard the journal.</summary>
    private static List<string> RollbackInstall(InstallJournal journal, InstallRegistry registry, bool registryMayHaveChanged, string? journalFilePath)
    {
        var errors = new List<string>();
        for (int i = journal.Entries.Count - 1; i >= 0; i--)
        {
            var entry = journal.Entries[i];
            try
            {
                if (!string.IsNullOrEmpty(entry.TempPath) && File.Exists(entry.TempPath)) DeleteFileForce(entry.TempPath);
                RestoreEntry(entry);
            }
            catch (Exception ex)
            {
                errors.Add(entry.RelativePath + "：" + ex.Message);
            }
        }

        if (registryMayHaveChanged)
        {
            try { RestoreRegistryState(journal, registry); }
            catch (Exception ex) { errors.Add("registry：" + ex.Message); }
        }

        if (errors.Count == 0)
        {
            string path = journalFilePath ?? PendingJournalPath(journal.GamePath, journal.TransactionId);
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex) { errors.Add("回滚日志：" + ex.Message); }

            if (errors.Count == 0)
            {
                CleanupCreatedDirectories(journal.CreatedDirectories);
                TryDeleteEmptyDirectory(Path.Combine(journal.GamePath, JournalFolderName));
                if (!string.IsNullOrWhiteSpace(journal.DataDir))
                {
                    TryDeleteFile(PendingIndexPath(journal.DataDir, journal.TransactionId));
                    TryDeleteEmptyDirectory(PendingIndexDirectory(journal.DataDir));
                }
                DeleteDirectoryForce(journal.TransactionDirectory);
                if (!string.IsNullOrWhiteSpace(journal.DataDir))
                    CleanupEmptyBackupParents(journal.TransactionDirectory, journal.DataDir);
            }
        }
        return errors;
    }

    private static void RestoreEntry(InstallJournalEntry entry)
    {
        if (string.IsNullOrEmpty(entry.DestPath)) throw new IOException("回滚日志缺少目标路径：" + entry.RelativePath);

        if (!entry.OriginalExisted)
        {
            if (Directory.Exists(entry.DestPath)) return; // never delete a directory
            if (File.Exists(entry.DestPath)) DeleteFileForce(entry.DestPath);
            return;
        }

        bool intact = false;
        if (File.Exists(entry.DestPath) && !string.IsNullOrEmpty(entry.OriginalSha256))
        {
            try { intact = string.Equals(Security.Sha256File(entry.DestPath), entry.OriginalSha256, StringComparison.OrdinalIgnoreCase); }
            catch { intact = false; }
        }
        if (intact) return; // e.g. the failed write never touched the original file

        if (string.IsNullOrEmpty(entry.RollbackPath) || !File.Exists(entry.RollbackPath))
            throw new IOException("找不到回滚备份，无法恢复原文件");
        RestoreFile(entry.RollbackPath, entry.DestPath, entry.OriginalReadOnly ? true : (bool?)null);
    }

    private static void RestoreRegistryState(InstallJournal journal, InstallRegistry registry)
    {
        var current = FindRecord(registry, journal.GamePath);
        if (journal.HadPreviousRecord && journal.PreviousRecord != null)
        {
            if (current != null && RecordsEqual(current, journal.PreviousRecord)) return;
            if (current != null && !string.Equals(current.GamePath, journal.PreviousRecord.GamePath, StringComparison.OrdinalIgnoreCase))
                registry.Remove(current.GamePath);
            registry.AddOrReplace(journal.PreviousRecord);
        }
        else if (current != null)
        {
            registry.Remove(current.GamePath);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Crash recovery
    // ---------------------------------------------------------------------------------------------

    /// <summary>Roll back every pending journal found in a game directory. Returns how many were recovered.</summary>
    private static int RecoverPendingForGame(string normalizedGamePath, InstallRegistry registry, Action<string>? report)
    {
        string journalDir = Path.Combine(normalizedGamePath, JournalFolderName);
        if (!Directory.Exists(journalDir)) return 0;

        int recovered = 0;
        var errors = new List<string>();
        foreach (string file in Directory.GetFiles(journalDir, JournalFilePrefix + "*.json").OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            InstallJournal? journal;
            try
            {
                journal = JsonSerializer.Deserialize<InstallJournal>(File.ReadAllText(file, Encoding.UTF8), JsonFile.Options);
            }
            catch (Exception ex)
            {
                // A damaged journal cannot be replayed; move it aside so it does not block every future install.
                try { File.Move(file, file + ".corrupt", true); } catch { }
                report?.Invoke("无法读取未完成的安装日志，已跳过：" + file + "（" + ex.Message + "）");
                continue;
            }
            if (journal == null) continue;
            if (!string.Equals(journal.Kind, "install", StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals(NormalizePath(journal.GamePath), normalizedGamePath, StringComparison.OrdinalIgnoreCase)) continue;

            // Recovery must always reconcile the registry: the crash may have happened right after
            // the registry was updated but before the journal was removed.
            var rollbackErrors = RollbackInstall(journal, registry, registryMayHaveChanged: true, file);
            if (rollbackErrors.Count == 0)
            {
                recovered++;
                report?.Invoke("已回滚上次未完成的安装事务：" + Path.GetFileName(journal.TransactionDirectory));
            }
            else
            {
                errors.AddRange(rollbackErrors.Select(error => journal.TransactionId + "：" + error));
            }
        }

        if (errors.Count > 0)
            throw new IOException("上次未完成的安装事务未能恢复：" + string.Join("；", errors));
        return recovered;
    }

    // ---------------------------------------------------------------------------------------------
    // Small file-system helpers
    // ---------------------------------------------------------------------------------------------

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path ?? "";
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim())); }
        catch { return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
    }

    private static string NormalizeRelative(string path)
        => path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);

    private static bool IsConfigRelative(string relativePath)
        => string.Equals(NormalizeRelative(relativePath), ConfigRelativePath, StringComparison.OrdinalIgnoreCase);

    private static InstallRecord? FindRecord(InstallRegistry registry, string gamePath)
    {
        var record = registry.Find(gamePath);
        if (record != null) return record;
        string normalized = NormalizePath(gamePath);
        return registry.Snapshot().FirstOrDefault(candidate =>
            string.Equals(NormalizePath(candidate.GamePath), normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static InstallRecord CloneRecord(InstallRecord source) => new()
    {
        GamePath = source.GamePath, ProjectId = source.ProjectId, RuntimePack = source.RuntimePack,
        Backend = source.Backend, Architecture = source.Architecture, InstalledAt = source.InstalledAt,
        Files = source.Files.Select(file => new InstalledFile { RelativePath = file.RelativePath, Sha256 = file.Sha256, BackupPath = file.BackupPath }).ToList()
    };

    private static bool RecordsEqual(InstallRecord left, InstallRecord right)
    {
        if (!string.Equals(left.GamePath, right.GamePath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(left.ProjectId, right.ProjectId, StringComparison.Ordinal) ||
            !string.Equals(left.RuntimePack, right.RuntimePack, StringComparison.Ordinal) ||
            !string.Equals(left.Backend, right.Backend, StringComparison.Ordinal) ||
            !string.Equals(left.Architecture, right.Architecture, StringComparison.Ordinal) ||
            !string.Equals(left.InstalledAt, right.InstalledAt, StringComparison.Ordinal) ||
            left.Files.Count != right.Files.Count) return false;
        for (int i = 0; i < left.Files.Count; i++)
        {
            var a = left.Files[i];
            var b = right.Files[i];
            if (!string.Equals(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(a.Sha256, b.Sha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(a.BackupPath, b.BackupPath, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static bool IsReadOnly(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0; }
        catch { return false; }
    }

    private static void MakeWritable(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
    }

    private static void DeleteFileForce(string path)
    {
        if (Directory.Exists(path)) return; // never delete a directory
        if (!File.Exists(path)) return;
        MakeWritable(path);
        File.Delete(path);
    }

    private static void RestoreBackupFile(string backupPath, string dest)
    {
        string? parent = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        if (File.Exists(dest)) MakeWritable(dest);
        File.Copy(backupPath, dest, true);
    }

    /// <summary>Restore dest from a rollback copy; readOnly=null keeps the attributes copied from the backup.</summary>
    private static void RestoreFile(string backupPath, string dest, bool? readOnly)
    {
        RestoreBackupFile(backupPath, dest);
        if (readOnly == true)
        {
            File.SetAttributes(dest, File.GetAttributes(dest) | FileAttributes.ReadOnly);
        }
        else if (readOnly == false)
        {
            var attributes = File.GetAttributes(dest);
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(dest, attributes & ~FileAttributes.ReadOnly);
        }
    }

    private static void CollectMissingDirectories(List<string> created, string? directory)
    {
        var missing = new List<string>();
        string? current = directory;
        while (!string.IsNullOrEmpty(current) && !Directory.Exists(current))
        {
            missing.Add(current);
            string? parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
            current = parent;
        }
        for (int i = missing.Count - 1; i >= 0; i--)
            if (!created.Contains(missing[i], StringComparer.OrdinalIgnoreCase)) created.Add(missing[i]);
    }

    private static void CleanupCreatedDirectories(List<string> created)
    {
        foreach (string directory in created.OrderByDescending(path => path.Length))
        {
            try
            {
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
            catch { /* best effort */ }
        }
    }

    private static void TryDeleteEmptyDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        }
        catch { /* best effort */ }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    private static bool HasPendingJournal(string normalizedGamePath)
    {
        string journalDir = Path.Combine(normalizedGamePath, JournalFolderName);
        return Directory.Exists(journalDir) && Directory.GetFiles(journalDir, JournalFilePrefix + "*.json").Length > 0;
    }

    private static void CleanupCommittedTransaction(string txDir)
    {
        DeleteDirectoryForce(Path.Combine(txDir, ".rollback"));
        try
        {
            if (Directory.Exists(txDir) && !Directory.EnumerateFiles(txDir, "*", SearchOption.AllDirectories).Any()) DeleteDirectoryForce(txDir);
        }
        catch { }
    }

    /// <summary>Recursive delete that first clears ReadOnly attributes (backup copies inherit them).</summary>
    private static void DeleteDirectoryForce(string directory)
    {
        try
        {
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try { MakeWritable(file); } catch { /* best effort */ }
            }
            Directory.Delete(directory, true);
        }
        catch { /* best effort */ }
    }

    /// <summary>Remove now-empty project/backups directories so a failed install leaves no trace in dataDir.</summary>
    private static void CleanupEmptyBackupParents(string txDir, string dataDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(txDir) || string.IsNullOrWhiteSpace(dataDir)) return;
            string backupsRoot = Path.Combine(Path.GetFullPath(dataDir), "backups");
            string? current = Path.GetDirectoryName(txDir);
            while (!string.IsNullOrEmpty(current) &&
                   current.StartsWith(backupsRoot, StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(current, backupsRoot, StringComparison.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).Any()) break;
                Directory.Delete(current);
                current = Path.GetDirectoryName(current);
            }
            if (Directory.Exists(backupsRoot) && !Directory.EnumerateFileSystemEntries(backupsRoot).Any()) Directory.Delete(backupsRoot);
        }
        catch { /* best effort */ }
    }

    internal static string PendingJournalDirectory(string gamePath) => Path.Combine(gamePath, JournalFolderName);

    internal static string PendingJournalPath(string gamePath, string transactionId)
        => Path.Combine(gamePath, JournalFolderName, JournalFilePrefix + transactionId + ".json");

    internal static string PendingIndexDirectory(string dataDir) => Path.Combine(dataDir, "backups", PendingIndexFolderName);

    internal static string PendingIndexPath(string dataDir, string transactionId)
        => Path.Combine(PendingIndexDirectory(dataDir), transactionId + ".json");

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

    // ---------------------------------------------------------------------------------------------
    // Journal model (internal so tests can simulate an interrupted transaction)
    // ---------------------------------------------------------------------------------------------

    internal sealed class InstallJournal
    {
        public int Version { get; set; } = 1;
        public string TransactionId { get; set; } = "";
        public string Kind { get; set; } = "install";
        public string DataDir { get; set; } = "";
        public string GamePath { get; set; } = "";
        public string ProjectId { get; set; } = "";
        public string CreatedAt { get; set; } = "";
        public string TransactionDirectory { get; set; } = "";
        public bool HadPreviousRecord { get; set; }
        public InstallRecord? PreviousRecord { get; set; }
        public List<InstallJournalEntry> Entries { get; set; } = new();
        public List<string> CreatedDirectories { get; set; } = new();
    }

    internal sealed class InstallJournalEntry
    {
        public string RelativePath { get; set; } = "";
        public string DestPath { get; set; } = "";
        /// <summary>"write" (install/update a file) or "retire" (remove an old pack file / restore its backup).</summary>
        public string Operation { get; set; } = "write";
        public bool OriginalExisted { get; set; }
        public string? OriginalSha256 { get; set; }
        public bool OriginalReadOnly { get; set; }
        public string? RollbackPath { get; set; }
        public string? TempPath { get; set; }
        public string? PermanentBackupPath { get; set; }
        public string? BackupSourcePath { get; set; }
    }

    internal sealed class PendingIndex
    {
        public string TransactionId { get; set; } = "";
        public string GamePath { get; set; } = "";
    }

    private sealed class WriteStep
    {
        public InstallJournalEntry Entry { get; set; } = new();
        public string? SourcePath { get; set; }
        public string? TextContent { get; set; }
        public bool IsConfig { get; set; }
        public InstalledFile RecordFile { get; set; } = new();
    }
}
