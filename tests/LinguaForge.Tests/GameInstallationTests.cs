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

    private static int templateFiles(string template) => Directory.GetFiles(template, "*", SearchOption.AllDirectories).Length;
}
