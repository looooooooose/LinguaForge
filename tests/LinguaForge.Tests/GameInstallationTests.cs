namespace LinguaForge.Tests;

public sealed class GameInstallationTests
{
    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string CreateGame(string root, bool x64 = true)
    {
        Directory.CreateDirectory(root);
        string unityPlayer = Path.Combine(root, "UnityPlayer.dll");
        string source = x64
            ? Path.Combine(Environment.SystemDirectory, "kernel32.dll")
            : typeof(GameDetector).Assembly.Location;
        File.Copy(source, unityPlayer, true);
        Write(Path.Combine(root, "FakeGame_Data", "Managed", "Assembly-CSharp.dll"), "fake managed assembly");
        File.WriteAllBytes(Path.Combine(root, "FakeGame.exe"), Array.Empty<byte>());
        return root;
    }

    private static string CreateRuntimePack(string runtimeRoot)
    {
        string template = Path.Combine(runtimeRoot, "Mono-x64");
        Write(Path.Combine(template, "winhttp.dll"), "new-loader");
        Write(Path.Combine(template, "doorstop_config.ini"), "[General]\n");
        Write(Path.Combine(template, "BepInEx", "plugins", "XUnity", "fake-plugin.dll"), "new-plugin");
        return template;
    }

    [Fact]
    public void Detector_Identifies_MonoX64_And_Il2CppX86()
    {
        using var temp = new TempDir();
        string mono = CreateGame(temp.Sub("MonoGame"), x64: true);
        var monoInfo = GameDetector.Detect(mono);
        Assert.Equal("Mono", monoInfo.Backend);
        Assert.Equal("x64", monoInfo.Architecture);
        Assert.Equal("Mono-x64", monoInfo.RuntimePack);
        Assert.Equal("FakeGame.exe", monoInfo.ExecutableName);
        Assert.False(monoInfo.HasExistingLoader);
        Assert.StartsWith("g", monoInfo.ProjectId);
        Assert.Equal(13, monoInfo.ProjectId.Length);
        Assert.Equal(monoInfo.ProjectId, GameDetector.Detect(mono + Path.DirectorySeparatorChar).ProjectId);
        Directory.CreateDirectory(Path.Combine(mono, "BepInEx"));
        Assert.True(GameDetector.Detect(mono).HasExistingLoader);

        string il2cpp = CreateGame(temp.Sub("IlGame"), x64: false);
        Write(Path.Combine(il2cpp, "GameAssembly.dll"), "fake il2cpp");
        var ilInfo = GameDetector.Detect(il2cpp);
        Assert.Equal("IL2CPP", ilInfo.Backend);
        Assert.Equal("x86", ilInfo.Architecture);
        Assert.Equal("IL2CPP-x86", ilInfo.RuntimePack);

        Assert.Throws<InvalidOperationException>(() => GameDetector.Detect(temp.Sub("Empty")));
    }

    [Fact]
    public async Task Installer_CopiesPack_WritesXunityConfig_AndUninstallRemovesItsFiles()
    {
        using var temp = new TempDir();
        string game = CreateGame(temp.Sub("Game"), x64: true);
        string runtimeRoot = temp.Sub("runtime-packs");
        string template = CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);
        var info = GameDetector.Detect(game);
        Assert.True(UnityInstaller.HasPack(info, runtimeRoot));

        var record = await UnityInstaller.InstallAsync(info, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
            allowExistingLoader: false, runtimeRoot: runtimeRoot);

        Assert.Equal(templateFiles(template) + 1, record.Files.Count);
        Assert.Equal("new-loader", File.ReadAllText(Path.Combine(game, "winhttp.dll")));
        Assert.Equal("new-plugin", File.ReadAllText(Path.Combine(game, "BepInEx", "plugins", "XUnity", "fake-plugin.dll")));
        string config = File.ReadAllText(Path.Combine(game, "BepInEx", "config", "AutoTranslatorConfig.ini"));
        Assert.Contains("Endpoint=CustomTranslate", config);
        Assert.DoesNotContain("CustomTranslateV2", config);
        Assert.Contains($"[Custom]\nUrl=http://127.0.0.1:17635/api/xunity/{info.ProjectId}/translate/v1/test-token", config.Replace("\r\n", "\n"));
        Assert.Contains("Language=zh-CN", config);
        Assert.Contains("FromLanguage=ja", config);
        Assert.Contains(@"Directory=Translation\{Lang}\Text", config);
        Assert.Contains("EnableShortDelay=True", config);
        Assert.Contains("EnableTextureTranslation=False", config);
        Assert.NotNull(registry.Find(game));

        string summary = await UnityInstaller.UninstallAsync(game, registry);
        Assert.Contains("已移除/撤销", summary);
        Assert.False(File.Exists(Path.Combine(game, "winhttp.dll")));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "config", "AutoTranslatorConfig.ini")));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "plugins", "XUnity", "fake-plugin.dll")));
        Assert.True(File.Exists(Path.Combine(game, "FakeGame.exe")));
        Assert.Null(registry.Find(game));
    }

    [Fact]
    public async Task ExistingLoader_IsRefusedByDefault_ThenBackedUpRestored_AndOnlyGeneratedCacheIsCleared()
    {
        using var temp = new TempDir();
        string game = CreateGame(temp.Sub("Game"), x64: true);
        Write(Path.Combine(game, "winhttp.dll"), "old-loader");
        Write(Path.Combine(game, "BepInEx", "plugins", "keep.txt"), "keep-original");
        string configPath = Path.Combine(game, "BepInEx", "config", "AutoTranslatorConfig.ini");
        Write(configPath, "old-config");
        string runtimeRoot = temp.Sub("runtime-packs");
        CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);
        var info = GameDetector.Detect(game);
        Assert.True(info.HasExistingLoader);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UnityInstaller.InstallAsync(info, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
                allowExistingLoader: false, runtimeRoot: runtimeRoot));
        Assert.Equal("old-loader", File.ReadAllText(Path.Combine(game, "winhttp.dll")));
        Assert.Null(registry.Find(game));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "plugins", "XUnity", "fake-plugin.dll")));

        var record = await UnityInstaller.InstallAsync(info, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
            allowExistingLoader: true, runtimeRoot: runtimeRoot);
        Assert.Equal("new-loader", File.ReadAllText(Path.Combine(game, "winhttp.dll")));
        Assert.StartsWith("[Service]", File.ReadAllText(configPath));
        var winhttpRecord = Assert.Single(record.Files, f => f.RelativePath == "winhttp.dll");
        Assert.NotNull(winhttpRecord.BackupPath);
        Assert.Equal("old-loader", File.ReadAllText(winhttpRecord.BackupPath!));
        var configRecord = Assert.Single(record.Files, f => f.RelativePath == Path.Combine("BepInEx", "config", "AutoTranslatorConfig.ini"));
        Assert.Equal("old-config", File.ReadAllText(configRecord.BackupPath!));

        string cacheDir = Path.Combine(game, "BepInEx", "Translation", "zh-CN", "Text");
        string generated = Path.Combine(cacheDir, "_AutoGeneratedTranslations.txt");
        string userFile = Path.Combine(cacheDir, "_UserTranslations.txt");
        Write(generated, "original=自动缓存");
        Write(userFile, "keep=用户文件");
        Assert.Equal(1, UnityInstaller.ClearGeneratedXunityCache(game));
        Assert.False(File.Exists(generated));
        Assert.True(File.Exists(userFile));

        await UnityInstaller.UninstallAsync(game, registry);
        Assert.Equal("old-loader", File.ReadAllText(Path.Combine(game, "winhttp.dll")));
        Assert.Equal("old-config", File.ReadAllText(configPath));
        Assert.Equal("keep-original", File.ReadAllText(Path.Combine(game, "BepInEx", "plugins", "keep.txt")));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "plugins", "XUnity", "fake-plugin.dll")));
        Assert.True(File.Exists(userFile));
        Assert.Null(registry.Find(game));
    }

    [Fact]
    public async Task Uninstall_PreservesFilesModifiedByUser()
    {
        using var temp = new TempDir();
        string game = CreateGame(temp.Sub("Game"), x64: true);
        string runtimeRoot = temp.Sub("runtime-packs");
        CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);
        var info = GameDetector.Detect(game);
        await UnityInstaller.InstallAsync(info, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
            allowExistingLoader: false, runtimeRoot: runtimeRoot);
        Write(Path.Combine(game, "doorstop_config.ini"), "user changed");
        string configPath = Path.Combine(game, "BepInEx", "config", "AutoTranslatorConfig.ini");
        Write(configPath, "XUnity rewrote this generated config at runtime");
        string summary = await UnityInstaller.UninstallAsync(game, registry);
        Assert.Contains("保留", summary);
        Assert.Equal("user changed", File.ReadAllText(Path.Combine(game, "doorstop_config.ini")));
        // The generated config is our wiring even if XUnity rewrote it, so uninstall must not leave it pointing to a dead port.
        Assert.False(File.Exists(configPath));
        Assert.False(File.Exists(Path.Combine(game, "winhttp.dll")));
        Assert.Null(registry.Find(game));
    }

    [Fact]
    public async Task Uninstall_KeepsUserModifiedFileThatHadBackup_AndRestoresTheRest()
    {
        // F-01 regression: a user edit to a file that originally had a backup must survive uninstall;
        // the old backup must not be copied over it.
        using var temp = new TempDir();
        string game = CreateGame(temp.Sub("Game"), x64: true);
        Write(Path.Combine(game, "winhttp.dll"), "old-loader");
        string configPath = Path.Combine(game, "BepInEx", "config", "AutoTranslatorConfig.ini");
        Write(configPath, "old-config");
        Write(Path.Combine(game, "BepInEx", "plugins", "keep.txt"), "keep-original");
        string runtimeRoot = temp.Sub("runtime-packs");
        CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);
        var info = GameDetector.Detect(game);

        var record = await UnityInstaller.InstallAsync(info, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
            allowExistingLoader: true, runtimeRoot: runtimeRoot);
        var winhttpRecord = Assert.Single(record.Files, f => f.RelativePath == "winhttp.dll");
        string winhttpBackup = winhttpRecord.BackupPath!;
        Assert.Equal("old-loader", File.ReadAllText(winhttpBackup));

        // User edits both an installed file and the generated config after installation.
        Write(Path.Combine(game, "winhttp.dll"), "USER EDIT AFTER INSTALL");
        Write(configPath, "XUnity rewrote this config at runtime");

        string summary = await UnityInstaller.UninstallAsync(game, registry);

        Assert.Equal("已移除/撤销 3 个文件，恢复 1 个原文件；1 个文件因安装后被修改而保留。", summary);
        Assert.Equal("USER EDIT AFTER INSTALL", File.ReadAllText(Path.Combine(game, "winhttp.dll")));
        Assert.Equal("old-loader", File.ReadAllText(winhttpBackup)); // kept untouched for manual recovery
        Assert.Equal("old-config", File.ReadAllText(configPath));     // generated wiring is still restored
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "plugins", "XUnity", "fake-plugin.dll")));
        Assert.False(File.Exists(Path.Combine(game, "doorstop_config.ini")));
        Assert.Equal("keep-original", File.ReadAllText(Path.Combine(game, "BepInEx", "plugins", "keep.txt")));
        Assert.Null(registry.Find(game));
    }

    [Fact]
    public async Task Uninstall_RestoresBackup_WhenInstalledFileWentMissing()
    {
        using var temp = new TempDir();
        string game = CreateGame(temp.Sub("Game"), x64: true);
        Write(Path.Combine(game, "winhttp.dll"), "old-loader");
        string runtimeRoot = temp.Sub("runtime-packs");
        CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);
        var info = GameDetector.Detect(game);
        await UnityInstaller.InstallAsync(info, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
            allowExistingLoader: true, runtimeRoot: runtimeRoot);

        File.Delete(Path.Combine(game, "winhttp.dll"));

        string summary = await UnityInstaller.UninstallAsync(game, registry);

        Assert.Equal("old-loader", File.ReadAllText(Path.Combine(game, "winhttp.dll")));
        Assert.Contains("恢复 1 个原文件", summary);
        Assert.Null(registry.Find(game));
    }

    [Fact]
    public async Task Install_MidwayFailure_RollsBackAllChanges_AndCanRetry()
    {
        // F-02 regression: a read-only destination file fails the copy half-way through; everything
        // installed before it must be undone and pre-existing files must be byte-identical again.
        using var temp = new TempDir();
        string game = CreateGame(temp.Sub("Game"), x64: true);
        Write(Path.Combine(game, "a.txt"), "old-a");
        string bPath = Path.Combine(game, "b.txt");
        Write(bPath, "old-b");
        File.SetAttributes(bPath, FileAttributes.ReadOnly);
        string runtimeRoot = temp.Sub("runtime-packs");
        string template = CreateRuntimePack(runtimeRoot);
        Write(Path.Combine(template, "a.txt"), "new-a");
        Write(Path.Combine(template, "b.txt"), "new-b");
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);
        var info = GameDetector.Detect(game);
        var before = SnapshotTree(game);

        Exception? failure = await Record.ExceptionAsync(() =>
            UnityInstaller.InstallAsync(info, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
                allowExistingLoader: false, runtimeRoot: runtimeRoot));
        Assert.NotNull(failure);
        Assert.True(failure is UnauthorizedAccessException or IOException, failure!.ToString());

        Assert.True((File.GetAttributes(bPath) & FileAttributes.ReadOnly) != 0);
        AssertTreeEqual(before, SnapshotTree(game));
        Assert.Equal("old-a", File.ReadAllText(Path.Combine(game, "a.txt")));
        Assert.Equal("old-b", File.ReadAllText(bPath));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "plugins", "XUnity", "fake-plugin.dll")));
        Assert.False(File.Exists(Path.Combine(game, "doorstop_config.ini")));
        Assert.False(File.Exists(Path.Combine(game, "winhttp.dll")));
        Assert.Null(registry.Find(game));
        Assert.False(Directory.Exists(UnityInstaller.PendingJournalDirectory(game)));
        string backupsDir = Path.Combine(dataDir, "backups");
        Assert.False(Directory.Exists(backupsDir), Directory.Exists(backupsDir)
            ? string.Join(" | ", Directory.GetFileSystemEntries(backupsDir, "*", SearchOption.AllDirectories))
            : "");
        Assert.DoesNotContain(Directory.GetFiles(game, "*", SearchOption.AllDirectories), f => f.Contains(".lf-tmp-", StringComparison.Ordinal));

        // The same install succeeds after the fault is cleared, restoring the pre-existing files
        // as backups and deploying the new pack.
        File.SetAttributes(bPath, FileAttributes.Normal);
        var record = await UnityInstaller.InstallAsync(GameDetector.Detect(game), "ja", "zh-CN", 17635, "test-token",
            dataDir, registry, allowExistingLoader: false, runtimeRoot: runtimeRoot);
        Assert.Equal(6, record.Files.Count); // 5 template files + generated config
        Assert.Equal("new-a", File.ReadAllText(Path.Combine(game, "a.txt")));
        Assert.Equal("new-b", File.ReadAllText(bPath));
        Assert.Equal("new-loader", File.ReadAllText(Path.Combine(game, "winhttp.dll")));
        Assert.NotNull(registry.Find(game));

        await UnityInstaller.UninstallAsync(game, registry);
        Assert.Equal("old-a", File.ReadAllText(Path.Combine(game, "a.txt")));
        Assert.Equal("old-b", File.ReadAllText(bPath));
        Assert.Null(registry.Find(game));
    }

    [Fact]
    public async Task Install_CancelledMidway_RollsBackAndLeavesRegistryUntouched()
    {
        using var temp = new TempDir();
        string game = CreateGame(temp.Sub("Game"), x64: true);
        Write(Path.Combine(game, "winhttp.dll"), "old-loader");
        string runtimeRoot = temp.Sub("runtime-packs");
        CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);
        var info = GameDetector.Detect(game);
        var before = SnapshotTree(game);

        using var cts = new CancellationTokenSource();
        var progress = new CancellingProgress(cts, "2/3 个文件");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            UnityInstaller.InstallAsync(info, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
                allowExistingLoader: true, progress: progress, ct: cts.Token, runtimeRoot: runtimeRoot));

        AssertTreeEqual(before, SnapshotTree(game));
        Assert.Equal("old-loader", File.ReadAllText(Path.Combine(game, "winhttp.dll")));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "plugins", "XUnity", "fake-plugin.dll")));
        Assert.False(Directory.Exists(UnityInstaller.PendingJournalDirectory(game)));
        Assert.Null(registry.Find(game));

        var record = await UnityInstaller.InstallAsync(GameDetector.Detect(game), "ja", "zh-CN", 17635, "test-token",
            dataDir, registry, allowExistingLoader: true, runtimeRoot: runtimeRoot);
        Assert.Equal("new-loader", File.ReadAllText(Path.Combine(game, "winhttp.dll")));
        Assert.Equal(4, record.Files.Count);
    }

    [Fact]
    public async Task Uninstall_AfterMidwayFailure_KeepsRegistryAndIsRetryable()
    {
        using var temp = new TempDir();
        string game = CreateGame(temp.Sub("Game"), x64: true);
        string winhttp = Path.Combine(game, "winhttp.dll");
        Write(winhttp, "old-loader");
        string runtimeRoot = temp.Sub("runtime-packs");
        CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);
        await UnityInstaller.InstallAsync(GameDetector.Detect(game), "ja", "zh-CN", 17635, "test-token", dataDir, registry,
            allowExistingLoader: true, runtimeRoot: runtimeRoot);

        // Hold winhttp.dll open without delete sharing: files earlier in the record are removed, then
        // the uninstall fails. The registry record must survive so the user can simply retry.
        using (var hold = new FileStream(winhttp, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Exception? failure = await Record.ExceptionAsync(() => UnityInstaller.UninstallAsync(game, registry));
            Assert.NotNull(failure);
            Assert.True(failure is IOException or UnauthorizedAccessException, failure!.ToString());
        }

        Assert.NotNull(registry.Find(game));
        Assert.Equal("new-loader", File.ReadAllText(winhttp));

        string summary = await UnityInstaller.UninstallAsync(game, registry);

        Assert.Contains("已移除/撤销 2 个文件，恢复 1 个原文件", summary);
        Assert.Equal("old-loader", File.ReadAllText(winhttp));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "plugins", "XUnity", "fake-plugin.dll")));
        Assert.False(File.Exists(Path.Combine(game, "doorstop_config.ini")));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "config", "AutoTranslatorConfig.ini")));
        Assert.Null(registry.Find(game));
    }

    [Fact]
    public async Task Update_Failure_RestoresPreviousInstallAndRegistry()
    {
        // F-02 regression: an update is a single transaction; a mid-update failure must leave the
        // previous version fully usable (files + installs.json) instead of uninstalling it first.
        using var temp = new TempDir();
        string game = CreateGame(temp.Sub("Game"), x64: true);
        Write(Path.Combine(game, "winhttp.dll"), "old-loader");
        string runtimeRoot = temp.Sub("runtime-packs");
        string template = CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);
        var beforeInstall = SnapshotTree(game);

        var record1 = await UnityInstaller.InstallAsync(GameDetector.Detect(game), "ja", "zh-CN", 17635, "test-token",
            dataDir, registry, allowExistingLoader: true, runtimeRoot: runtimeRoot);
        var beforeUpdate = SnapshotTree(game);

        // v2 pack: change a file, add a file, then make one existing v1 file read-only to fail the update.
        Write(Path.Combine(template, "winhttp.dll"), "v2-loader");
        Write(Path.Combine(template, "BepInEx", "plugins", "XUnity", "fake-plugin.dll"), "v2-plugin");
        Write(Path.Combine(template, "BepInEx", "plugins", "new.dll"), "v2-new");
        string doorstop = Path.Combine(game, "doorstop_config.ini");
        File.SetAttributes(doorstop, File.GetAttributes(doorstop) | FileAttributes.ReadOnly);

        var info = GameDetector.Detect(game);
        Assert.True(info.HasExistingLoader);
        Exception? failure = await Record.ExceptionAsync(() =>
            UnityInstaller.InstallAsync(info, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
                allowExistingLoader: true, runtimeRoot: runtimeRoot));
        Assert.NotNull(failure);
        Assert.True(failure is UnauthorizedAccessException or IOException, failure!.ToString());

        Assert.True((File.GetAttributes(doorstop) & FileAttributes.ReadOnly) != 0);
        File.SetAttributes(doorstop, FileAttributes.Normal);
        AssertTreeEqual(beforeUpdate, SnapshotTree(game));
        AssertSameRecord(record1, registry.Find(game));
        var winhttp1 = Assert.Single(record1.Files, f => f.RelativePath == "winhttp.dll");
        Assert.NotNull(winhttp1.BackupPath);
        Assert.Equal("old-loader", File.ReadAllText(winhttp1.BackupPath!)); // old-install backup untouched
        Assert.False(Directory.Exists(UnityInstaller.PendingJournalDirectory(game)));
        Assert.DoesNotContain(Directory.GetFiles(game, "*", SearchOption.AllDirectories), f => f.Contains(".lf-tmp-", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "plugins", "new.dll")));

        // After clearing the fault the update can be retried and completes as v2.
        var record2 = await UnityInstaller.InstallAsync(GameDetector.Detect(game), "ja", "zh-CN", 17635, "test-token",
            dataDir, registry, allowExistingLoader: true, runtimeRoot: runtimeRoot);
        Assert.Equal(5, record2.Files.Count); // v1's 4 files + new.dll
        Assert.Equal("v2-loader", File.ReadAllText(Path.Combine(game, "winhttp.dll")));
        Assert.Equal("v2-plugin", File.ReadAllText(Path.Combine(game, "BepInEx", "plugins", "XUnity", "fake-plugin.dll")));
        Assert.Equal("v2-new", File.ReadAllText(Path.Combine(game, "BepInEx", "plugins", "new.dll")));
        AssertSameRecord(record2, registry.Find(game));

        await UnityInstaller.UninstallAsync(game, registry);
        AssertTreeEqual(beforeInstall, SnapshotTree(game));
        Assert.Null(registry.Find(game));
    }

    [Fact]
    public async Task Update_Succeeds_KeepingOriginalBackups_UserEdits_AndRetiringOldFiles()
    {
        using var temp = new TempDir();
        string game = CreateGame(temp.Sub("Game"), x64: true);
        Write(Path.Combine(game, "winhttp.dll"), "old-loader");
        string configPath = Path.Combine(game, "BepInEx", "config", "AutoTranslatorConfig.ini");
        Write(configPath, "old-config");
        string runtimeRoot = temp.Sub("runtime-packs");
        string template = CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);
        var info = GameDetector.Detect(game);

        var record1 = await UnityInstaller.InstallAsync(info, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
            allowExistingLoader: true, runtimeRoot: runtimeRoot);
        var winhttp1 = Assert.Single(record1.Files, f => f.RelativePath == "winhttp.dll");
        var config1 = Assert.Single(record1.Files, f => f.RelativePath == Path.Combine("BepInEx", "config", "AutoTranslatorConfig.ini"));

        // A user edit made after v1 must survive an update to v2 (and a later uninstall).
        Write(Path.Combine(game, "doorstop_config.ini"), "user-doorstop-edit");

        // v2: update winhttp + plugin, drop the old fake-plugin, add new.dll, change doorstop in the pack.
        Write(Path.Combine(template, "winhttp.dll"), "v2-loader");
        Write(Path.Combine(template, "doorstop_config.ini"), "v2-doorstop");
        Write(Path.Combine(template, "BepInEx", "plugins", "new.dll"), "v2-new");
        File.Delete(Path.Combine(template, "BepInEx", "plugins", "XUnity", "fake-plugin.dll"));

        var record2 = await UnityInstaller.InstallAsync(GameDetector.Detect(game), "ja", "zh-CN", 17635, "test-token",
            dataDir, registry, allowExistingLoader: true, runtimeRoot: runtimeRoot);

        Assert.Equal("v2-loader", File.ReadAllText(Path.Combine(game, "winhttp.dll")));
        Assert.Equal("v2-new", File.ReadAllText(Path.Combine(game, "BepInEx", "plugins", "new.dll")));
        Assert.Equal("user-doorstop-edit", File.ReadAllText(Path.Combine(game, "doorstop_config.ini")));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "plugins", "XUnity", "fake-plugin.dll"))); // retired
        Assert.True(File.Exists(Path.Combine(game, "BepInEx", "config", "AutoTranslatorConfig.ini")));

        // Original backups are inherited from the first install, not replaced with v1's installed binaries.
        var winhttp2 = Assert.Single(record2.Files, f => f.RelativePath == "winhttp.dll");
        var config2 = Assert.Single(record2.Files, f => f.RelativePath == Path.Combine("BepInEx", "config", "AutoTranslatorConfig.ini"));
        Assert.Equal(winhttp1.BackupPath, winhttp2.BackupPath);
        Assert.Equal(config1.BackupPath, config2.BackupPath);
        Assert.Equal("old-loader", File.ReadAllText(winhttp2.BackupPath!));
        Assert.Equal("old-config", File.ReadAllText(config2.BackupPath!));
        var door2 = Assert.Single(record2.Files, f => f.RelativePath == "doorstop_config.ini");
        var door1 = Assert.Single(record1.Files, f => f.RelativePath == "doorstop_config.ini");
        Assert.Equal(door1.Sha256, door2.Sha256); // old hash means uninstall still sees the user edit
        Assert.Null(door2.BackupPath);

        string summary = await UnityInstaller.UninstallAsync(game, registry);
        Assert.Equal("已移除/撤销 3 个文件，恢复 2 个原文件；1 个文件因安装后被修改而保留。", summary);
        Assert.Equal("old-loader", File.ReadAllText(Path.Combine(game, "winhttp.dll")));
        Assert.Equal("old-config", File.ReadAllText(configPath));
        Assert.Equal("user-doorstop-edit", File.ReadAllText(Path.Combine(game, "doorstop_config.ini")));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "plugins", "new.dll")));
        Assert.Null(registry.Find(game));
    }

    [Fact]
    public async Task PendingCrashJournal_IsRolledBack_AndRegistryRestored()
    {
        using var temp = new TempDir();
        string game = CreateGame(temp.Sub("Game"), x64: true);
        string runtimeRoot = temp.Sub("runtime-packs");
        CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);
        var info = GameDetector.Detect(game);
        var record = await UnityInstaller.InstallAsync(info, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
            allowExistingLoader: false, runtimeRoot: runtimeRoot);

        // Simulate a process that died after overwriting winhttp.dll, adding a new file and even
        // updating installs.json, but before deleting the journal (the transaction's commit point).
        string winhttp = Path.Combine(game, "winhttp.dll");
        string v1Content = File.ReadAllText(winhttp);
        string crashTxDir = Path.Combine(dataDir, "backups", info.ProjectId, "crash-tx");
        Directory.CreateDirectory(crashTxDir);
        string rollbackCopy = Path.Combine(crashTxDir, "winhttp.rollback");
        File.WriteAllText(rollbackCopy, v1Content);
        Write(winhttp, "half-updated-loader");
        string newFile = Path.Combine(game, "BepInEx", "plugins", "new-from-crash.dll");
        Write(newFile, "half-written-new");
        string leftoverTemp = Path.Combine(game, "BepInEx", "plugins", "new-from-crash.dll.lf-tmp-crash-1");
        Write(leftoverTemp, "partial-temp");

        var uncommitted = new InstallRecord
        {
            GamePath = info.GamePath, ProjectId = info.ProjectId, RuntimePack = info.RuntimePack,
            Backend = info.Backend, Architecture = info.Architecture, InstalledAt = "2099-01-01 00:00:00",
            Files = new List<InstalledFile> { new() { RelativePath = "winhttp.dll", Sha256 = Security.Sha256Text("half-updated-loader") } }
        };
        registry.AddOrReplace(uncommitted);

        var journal = new UnityInstaller.InstallJournal
        {
            Version = 1, TransactionId = "crash-tx", Kind = "install", DataDir = dataDir,
            GamePath = info.GamePath, ProjectId = info.ProjectId, TransactionDirectory = crashTxDir,
            HadPreviousRecord = true, PreviousRecord = record,
            Entries = new List<UnityInstaller.InstallJournalEntry>
            {
                new()
                {
                    RelativePath = "winhttp.dll", DestPath = winhttp, Operation = "write",
                    OriginalExisted = true, OriginalSha256 = Security.Sha256Text(v1Content), RollbackPath = rollbackCopy
                },
                new()
                {
                    RelativePath = Path.Combine("BepInEx", "plugins", "new-from-crash.dll"), DestPath = newFile,
                    Operation = "write", OriginalExisted = false, TempPath = leftoverTemp
                }
            }
        };
        string journalPath = UnityInstaller.PendingJournalPath(info.GamePath, "crash-tx");
        JsonFile.Save(journalPath, journal);

        int recovered = UnityInstaller.RecoverPendingTransactions(registry, info.GamePath);

        Assert.Equal(1, recovered);
        Assert.Equal(v1Content, File.ReadAllText(winhttp));
        Assert.False(File.Exists(newFile));
        Assert.False(File.Exists(leftoverTemp));
        Assert.False(File.Exists(journalPath));
        Assert.False(Directory.Exists(crashTxDir));
        Assert.False(Directory.Exists(UnityInstaller.PendingJournalDirectory(info.GamePath)));
        AssertSameRecord(record, registry.Find(game));
    }

    [Fact]
    public async Task PendingCrashJournal_IsRecoveredBeforeUninstall_SoTheOldInstallIsRemovedCleanly()
    {
        using var temp = new TempDir();
        string game = CreateGame(temp.Sub("Game"), x64: true);
        Write(Path.Combine(game, "winhttp.dll"), "old-loader");
        string runtimeRoot = temp.Sub("runtime-packs");
        CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);
        var info = GameDetector.Detect(game);
        var record = await UnityInstaller.InstallAsync(info, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
            allowExistingLoader: true, runtimeRoot: runtimeRoot);

        // Crash during an update: winhttp.dll is half-updated, an unrecorded file exists, installs.json
        // still holds v1. Uninstall must first roll this back, then remove v1 and restore old-loader.
        string winhttp = Path.Combine(game, "winhttp.dll");
        string v1Content = "new-loader";
        string crashTxDir = Path.Combine(dataDir, "backups", info.ProjectId, "crash-uninstall");
        Directory.CreateDirectory(crashTxDir);
        string rollbackCopy = Path.Combine(crashTxDir, "winhttp.rollback");
        File.WriteAllText(rollbackCopy, v1Content);
        Write(winhttp, "half-updated-loader");
        string newFile = Path.Combine(game, "BepInEx", "plugins", "crash-new.dll");
        Write(newFile, "crash-new");

        var journal = new UnityInstaller.InstallJournal
        {
            Version = 1, TransactionId = "crash-uninstall", Kind = "install", DataDir = dataDir,
            GamePath = info.GamePath, ProjectId = info.ProjectId, TransactionDirectory = crashTxDir,
            HadPreviousRecord = true, PreviousRecord = record,
            Entries = new List<UnityInstaller.InstallJournalEntry>
            {
                new()
                {
                    RelativePath = "winhttp.dll", DestPath = winhttp, Operation = "write",
                    OriginalExisted = true, OriginalSha256 = Security.Sha256Text(v1Content), RollbackPath = rollbackCopy
                },
                new()
                {
                    RelativePath = Path.Combine("BepInEx", "plugins", "crash-new.dll"), DestPath = newFile,
                    Operation = "write", OriginalExisted = false
                }
            }
        };
        JsonFile.Save(UnityInstaller.PendingJournalPath(info.GamePath, "crash-uninstall"), journal);

        string summary = await UnityInstaller.UninstallAsync(game, registry);

        Assert.Equal("old-loader", File.ReadAllText(winhttp));
        Assert.False(File.Exists(newFile));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "plugins", "XUnity", "fake-plugin.dll")));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "config", "AutoTranslatorConfig.ini")));
        Assert.False(Directory.Exists(UnityInstaller.PendingJournalDirectory(game)));
        Assert.Null(registry.Find(game));
        Assert.Contains("已移除/撤销 4 个文件，恢复 1 个原文件", summary);
    }

    [Fact]
    public void PendingCrashJournal_FirstInstall_IsRecoveredByGlobalStartupScan()
    {
        using var temp = new TempDir();
        string game = CreateGame(temp.Sub("Game"), x64: true);
        Write(Path.Combine(game, "winhttp.dll"), "old-loader");
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);
        var info = GameDetector.Detect(game);

        // Simulate a process that died during its first install (no registry record was written):
        // winhttp.dll was overwritten and the pack's other files were already deployed.
        string txId = "crash-first-install";
        string crashTxDir = Path.Combine(dataDir, "backups", info.ProjectId, txId);
        Directory.CreateDirectory(crashTxDir);
        string rollbackCopy = Path.Combine(crashTxDir, "winhttp.rollback");
        File.WriteAllText(rollbackCopy, "old-loader");
        string winhttp = Path.Combine(game, "winhttp.dll");
        Write(winhttp, "new-loader");
        string plugin = Path.Combine(game, "BepInEx", "plugins", "XUnity", "fake-plugin.dll");
        string doorstop = Path.Combine(game, "doorstop_config.ini");
        string config = Path.Combine(game, "BepInEx", "config", "AutoTranslatorConfig.ini");
        Write(plugin, "new-plugin");
        Write(doorstop, "[General]\n");
        Write(config, "new-config");

        var journal = new UnityInstaller.InstallJournal
        {
            Version = 1, TransactionId = txId, Kind = "install", DataDir = dataDir,
            GamePath = info.GamePath, ProjectId = info.ProjectId, TransactionDirectory = crashTxDir,
            HadPreviousRecord = false, PreviousRecord = null,
            Entries = new List<UnityInstaller.InstallJournalEntry>
            {
                new() { RelativePath = "winhttp.dll", DestPath = winhttp, Operation = "write", OriginalExisted = true, OriginalSha256 = Security.Sha256Text("old-loader"), RollbackPath = rollbackCopy },
                new() { RelativePath = Path.Combine("BepInEx", "plugins", "XUnity", "fake-plugin.dll"), DestPath = plugin, Operation = "write", OriginalExisted = false },
                new() { RelativePath = "doorstop_config.ini", DestPath = doorstop, Operation = "write", OriginalExisted = false },
                new() { RelativePath = Path.Combine("BepInEx", "config", "AutoTranslatorConfig.ini"), DestPath = config, Operation = "write", OriginalExisted = false }
            },
            CreatedDirectories = new List<string>
            {
                Path.Combine(game, "BepInEx"),
                Path.Combine(game, "BepInEx", "config"),
                Path.Combine(game, "BepInEx", "plugins"),
                Path.Combine(game, "BepInEx", "plugins", "XUnity")
            }
        };
        JsonFile.Save(UnityInstaller.PendingJournalPath(info.GamePath, txId), journal);
        JsonFile.Save(UnityInstaller.PendingIndexPath(dataDir, txId), new UnityInstaller.PendingIndex { TransactionId = txId, GamePath = info.GamePath });

        int recovered = UnityInstaller.RecoverPendingTransactions(registry, dataDir: dataDir);

        Assert.Equal(1, recovered);
        Assert.Equal("old-loader", File.ReadAllText(winhttp));
        Assert.False(File.Exists(plugin));
        Assert.False(File.Exists(doorstop));
        Assert.False(File.Exists(config));
        Assert.False(Directory.Exists(Path.Combine(game, "BepInEx")));
        Assert.False(Directory.Exists(UnityInstaller.PendingJournalDirectory(info.GamePath)));
        Assert.False(Directory.Exists(UnityInstaller.PendingIndexDirectory(dataDir)));
        Assert.False(Directory.Exists(Path.Combine(dataDir, "backups")));
        Assert.False(Directory.Exists(crashTxDir));
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public async Task PendingCrashJournal_WithMissingBackup_IsKeptForRetry()
    {
        using var temp = new TempDir();
        string game = CreateGame(temp.Sub("Game"), x64: true);
        string runtimeRoot = temp.Sub("runtime-packs");
        CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);
        var info = GameDetector.Detect(game);
        var record = await UnityInstaller.InstallAsync(info, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
            allowExistingLoader: false, runtimeRoot: runtimeRoot);

        // A crash journal whose rollback copy is temporarily missing: recovery must refuse to lose
        // the journal and keep it for a later retry instead of silently discarding evidence.
        string winhttp = Path.Combine(game, "winhttp.dll");
        string v1Content = File.ReadAllText(winhttp);
        string txId = "crash-retry";
        string txDir = Path.Combine(dataDir, "backups", info.ProjectId, txId);
        Directory.CreateDirectory(txDir);
        string rollbackCopy = Path.Combine(txDir, "winhttp.rollback");
        Write(winhttp, "half-updated-loader");

        var journal = new UnityInstaller.InstallJournal
        {
            Version = 1, TransactionId = txId, Kind = "install", DataDir = dataDir,
            GamePath = info.GamePath, ProjectId = info.ProjectId, TransactionDirectory = txDir,
            HadPreviousRecord = true, PreviousRecord = record,
            Entries = new List<UnityInstaller.InstallJournalEntry>
            {
                new()
                {
                    RelativePath = "winhttp.dll", DestPath = winhttp, Operation = "write",
                    OriginalExisted = true, OriginalSha256 = Security.Sha256Text(v1Content), RollbackPath = rollbackCopy
                }
            }
        };
        string journalPath = UnityInstaller.PendingJournalPath(info.GamePath, txId);
        JsonFile.Save(journalPath, journal);
        JsonFile.Save(UnityInstaller.PendingIndexPath(dataDir, txId), new UnityInstaller.PendingIndex { TransactionId = txId, GamePath = info.GamePath });

        var failure = Assert.Throws<IOException>(() => UnityInstaller.RecoverPendingTransactions(registry, info.GamePath));
        Assert.Contains("未能恢复", failure.Message);
        Assert.True(File.Exists(journalPath)); // kept for a retry
        Assert.Equal("half-updated-loader", File.ReadAllText(winhttp));
        AssertSameRecord(record, registry.Find(game));

        // Once the backup is available again the same journal recovers cleanly.
        File.WriteAllText(rollbackCopy, v1Content);
        Assert.Equal(1, UnityInstaller.RecoverPendingTransactions(registry, info.GamePath));
        Assert.Equal(v1Content, File.ReadAllText(winhttp));
        Assert.False(File.Exists(journalPath));
        Assert.False(Directory.Exists(txDir));
        Assert.False(Directory.Exists(UnityInstaller.PendingIndexDirectory(dataDir)));
        AssertSameRecord(record, registry.Find(game));
    }

    [Fact]
    public async Task Uninstall_PrunesEmptyLoaderDirectories_ButKeepsDirectoriesWithUserFiles()
    {
        using var temp = new TempDir();
        string runtimeRoot = temp.Sub("runtime-packs");
        CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        var registry = new InstallRegistry(dataDir);

        string game = CreateGame(temp.Sub("Game"), x64: true);
        var info = GameDetector.Detect(game);
        await UnityInstaller.InstallAsync(info, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
            allowExistingLoader: false, runtimeRoot: runtimeRoot);
        Assert.True(Directory.Exists(Path.Combine(game, "BepInEx")));

        await UnityInstaller.UninstallAsync(game, registry);

        Assert.False(Directory.Exists(Path.Combine(game, "BepInEx")), "Empty loader tree must not leave a false 'existing loader' marker");
        Assert.False(Directory.Exists(UnityInstaller.PendingJournalDirectory(info.GamePath)));
        Assert.Null(registry.Find(game));

        // A non-empty user directory is never pruned.
        string game2 = CreateGame(temp.Sub("GameWithUserFile"), x64: true);
        var info2 = GameDetector.Detect(game2);
        await UnityInstaller.InstallAsync(info2, "ja", "zh-CN", 17635, "test-token", dataDir, registry,
            allowExistingLoader: false, runtimeRoot: runtimeRoot);
        string userFile = Path.Combine(game2, "BepInEx", "plugins", "user-keep.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(userFile)!);
        File.WriteAllText(userFile, "keep-me");

        await UnityInstaller.UninstallAsync(game2, registry);

        Assert.True(File.Exists(userFile));
        Assert.Equal("keep-me", File.ReadAllText(userFile));
        Assert.True(Directory.Exists(Path.Combine(game2, "BepInEx")));
        Assert.Null(registry.Find(game2));
    }

    private sealed class CancellingProgress : IProgress<string>
    {
        private readonly CancellationTokenSource _cts;
        private readonly string _marker;

        public CancellingProgress(CancellationTokenSource cts, string marker)
        {
            _cts = cts;
            _marker = marker;
        }

        public void Report(string value)
        {
            if (value.Contains(_marker, StringComparison.Ordinal)) _cts.Cancel();
        }
    }

    private static Dictionary<string, string> SnapshotTree(string root)
    {
        return Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(
            path => Path.GetRelativePath(root, path),
            path => Security.Sha256File(path),
            StringComparer.OrdinalIgnoreCase);
    }

    private static void AssertTreeEqual(Dictionary<string, string> expected, Dictionary<string, string> actual)
    {
        Assert.Equal(
            expected.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase),
            actual.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase));
        foreach (var pair in expected) Assert.Equal(pair.Value, actual[pair.Key]);
    }

    private static void AssertSameRecord(InstallRecord expected, InstallRecord? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.GamePath, actual!.GamePath);
        Assert.Equal(expected.ProjectId, actual.ProjectId);
        Assert.Equal(expected.RuntimePack, actual.RuntimePack);
        Assert.Equal(expected.Backend, actual.Backend);
        Assert.Equal(expected.Architecture, actual.Architecture);
        Assert.Equal(expected.InstalledAt, actual.InstalledAt);
        Assert.Equal(expected.Files.Count, actual.Files.Count);
        for (int i = 0; i < expected.Files.Count; i++)
        {
            Assert.Equal(expected.Files[i].RelativePath, actual.Files[i].RelativePath);
            Assert.Equal(expected.Files[i].Sha256, actual.Files[i].Sha256);
            Assert.Equal(expected.Files[i].BackupPath, actual.Files[i].BackupPath);
        }
    }

    private static int templateFiles(string template) => Directory.GetFiles(template, "*", SearchOption.AllDirectories).Length;
}
