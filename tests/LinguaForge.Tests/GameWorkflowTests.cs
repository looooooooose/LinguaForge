using System.Security.Cryptography;

namespace LinguaForge.Tests;

/// <summary>
/// Regression tests for v0.12 GameWorkflowService / GameLibraryStore and their AppServices wiring.
/// Everything runs on temporary fake game directories; no real game or external process is started.
/// </summary>
public sealed class GameWorkflowTests
{
    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>Creates the same minimal Unity Mono layout used by GameInstallationTests.</summary>
    private static string CreateMonoGame(string root, string exeName = "FakeGame.exe")
    {
        Directory.CreateDirectory(root);
        File.Copy(Path.Combine(Environment.SystemDirectory, "kernel32.dll"), Path.Combine(root, "UnityPlayer.dll"), overwrite: true);
        Write(Path.Combine(root, "FakeGame_Data", "Managed", "Assembly-CSharp.dll"), "fake managed assembly");
        File.WriteAllBytes(Path.Combine(root, exeName), Array.Empty<byte>());
        return root;
    }

    private static void CreateRuntimePack(string runtimeRoot)
    {
        string template = Path.Combine(runtimeRoot, "Mono-x64");
        Write(Path.Combine(template, "winhttp.dll"), "new-loader");
        Write(Path.Combine(template, "doorstop_config.ini"), "[General]\n");
        Write(Path.Combine(template, "BepInEx", "plugins", "XUnity", "fake-plugin.dll"), "new-plugin");
    }

    /// <summary>Content+layout fingerprint used to prove that Inspect/refusals never write into a game directory.</summary>
    private static string TreeFingerprint(string root)
    {
        if (!Directory.Exists(root)) return "<missing>";
        return string.Join("\n", Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => Directory.Exists(p)
                ? "D|" + Path.GetRelativePath(root, p)
                : "F|" + Path.GetRelativePath(root, p) + "|" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))));
    }

    private static string FilesFingerprint(string root, bool excludeLinguaForgeMetadata = false)
    {
        if (!Directory.Exists(root)) return "<missing>";
        return string.Join("\n", Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(p => !excludeLinguaForgeMetadata ||
                        !Path.GetRelativePath(root, p).StartsWith("LinguaForge" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => Path.GetRelativePath(root, p) + "|" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))));
    }

    private static GameProjectRecord NewRecord(string id, string name, string directory, string lastLaunchedAt = "")
        => new()
        {
            ProjectId = id,
            Name = name,
            GameDirectory = directory,
            ExecutablePath = Path.Combine(directory, "Game.exe"),
            Engine = "Unity",
            Backend = "Mono",
            Architecture = "x64",
            RuntimePack = "Mono-x64",
            UnityVersion = "2022.3.10f1",
            SourceLanguage = "ja",
            TargetLanguage = "zh-CN",
            LastStatus = "ready",
            LastMessage = "",
            InstalledAt = "",
            LastLaunchedAt = lastLaunchedAt,
            TotalPlaySeconds = 0
        };

    private sealed class SyncProgress : IProgress<string>
    {
        public List<string> Messages { get; } = new();
        public void Report(string value) => Messages.Add(value);
    }

    // ------------------------------------------------------------------ ResolveDirectory

    [Fact]
    public void ResolveDirectory_AcceptsDirectoryExecutableQuotedAndWhitespaceWrappedSelections()
    {
        using var temp = new TempDir();
        string game = CreateMonoGame(temp.Sub("Game"));
        string exe = Path.Combine(game, "FakeGame.exe");
        string expected = Path.GetFullPath(game);

        Assert.Equal(expected, GameWorkflowService.ResolveDirectory(game));
        Assert.Equal(expected, GameWorkflowService.ResolveDirectory(exe));
        Assert.Equal(expected, GameWorkflowService.ResolveDirectory("  " + game + "  "));
        Assert.Equal(expected, GameWorkflowService.ResolveDirectory("\"" + exe + "\""));
        Assert.Equal(expected, GameWorkflowService.ResolveDirectory("\"" + game + "\""));

        // A directory selection ending in a separator still resolves to the same folder.
        Assert.Equal(expected, Path.TrimEndingDirectorySeparator(GameWorkflowService.ResolveDirectory(game + Path.DirectorySeparatorChar)));
    }

    [Fact]
    public void ResolveDirectory_RejectsEmptyAndMissingSelections_WithoutCreatingAnything()
    {
        using var temp = new TempDir();
        string missing = Path.Combine(temp.Path, "does-not-exist");

        Assert.Throws<ArgumentException>(() => GameWorkflowService.ResolveDirectory(""));
        Assert.Throws<ArgumentException>(() => GameWorkflowService.ResolveDirectory("   "));
        Assert.Throws<ArgumentException>(() => GameWorkflowService.ResolveDirectory(null!));
        Assert.Throws<FileNotFoundException>(() => GameWorkflowService.ResolveDirectory(missing));

        Assert.False(Directory.Exists(missing));
        Assert.False(File.Exists(missing));
    }

    // ------------------------------------------------------------------ Inspect: non-Unity engines

    [Theory]
    [InlineData("RenPyRpa", "Ren'Py", "Big.exe")]
    [InlineData("RenPyRpyc", "Ren'Py", "")]
    [InlineData("RenPyFolder", "Ren'Py", "Big.exe")]
    [InlineData("RpgMakerRgssDll", "RPG Maker", "Big.exe")]
    [InlineData("RpgMakerGameRgss", "RPG Maker", "Big.exe")]
    [InlineData("ElectronAsar", "Electron", "Big.exe")]
    [InlineData("ElectronUnpackedDir", "Electron", "Big.exe")]
    [InlineData("Unknown", "Unknown", "Big.exe")]
    public async Task Inspect_NonUnityEngines_AreRecognizedWithOcrFallback_AndNeverWrite(string fixture, string expectedEngine, string expectedExe)
    {
        using var temp = new TempDir();
        string root = temp.Sub("Fixture");
        switch (fixture)
        {
            case "RenPyRpa":
                Write(Path.Combine(root, "archive.rpa"), "fake rpa archive");
                Write(Path.Combine(root, "Small.exe"), "x");
                Write(Path.Combine(root, "Big.exe"), "fake exe bytes");
                break;
            case "RenPyRpyc":
                Write(Path.Combine(root, "game", "script.rpyc"), "fake compiled script");
                break;
            case "RenPyFolder":
                Directory.CreateDirectory(Path.Combine(root, "renpy"));
                Write(Path.Combine(root, "Big.exe"), "fake exe bytes");
                break;
            case "RpgMakerRgssDll":
                Write(Path.Combine(root, "RGSS300.dll"), "fake rgss runtime");
                Write(Path.Combine(root, "Small.exe"), "x");
                Write(Path.Combine(root, "Big.exe"), "fake exe bytes");
                break;
            case "RpgMakerGameRgss":
                Write(Path.Combine(root, "Game.rgss3a"), "fake rgss archive");
                Write(Path.Combine(root, "Big.exe"), "fake exe bytes");
                break;
            case "ElectronAsar":
                Write(Path.Combine(root, "resources", "app.asar"), "fake asar");
                Write(Path.Combine(root, "Big.exe"), "fake exe bytes");
                break;
            case "ElectronUnpackedDir":
                // Some Electron distributions ship only resources/app.asar.unpacked/ (a directory, no app.asar file).
                Write(Path.Combine(root, "resources", "app.asar.unpacked", "native.dll"), "fake unpacked native module");
                Write(Path.Combine(root, "Big.exe"), "fake exe bytes");
                break;
            case "Unknown":
                Write(Path.Combine(root, "readme.txt"), "nothing to detect here");
                Write(Path.Combine(root, "Small.exe"), "x");
                Write(Path.Combine(root, "Big.exe"), "fake exe bytes");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(fixture));
        }

        string runtimeRoot = temp.Sub("runtime-root"); // intentionally empty: non-Unity never needs a pack
        string fingerprint = TreeFingerprint(root);
        await using var services = AppServices.Create(temp.Sub("data"));

        var inspection = services.Workflow.Inspect(root, runtimeRoot);

        Assert.False(inspection.IsUnity);
        Assert.False(inspection.HasRuntimePack);
        Assert.False(inspection.CanInject);
        Assert.False(inspection.SupportedRoute);
        Assert.Null(inspection.UnityInfo);
        Assert.Equal(expectedEngine, inspection.Engine);
        Assert.Equal(expectedExe, inspection.ExecutableName);
        Assert.Equal(Path.GetFullPath(root), inspection.GameDirectory);
        Assert.Equal("", inspection.Backend);
        Assert.Equal("", inspection.Architecture);
        Assert.Equal("", inspection.RuntimePack);
        Assert.Equal("", inspection.ProjectId);

        if (expectedEngine == "Unknown")
        {
            Assert.Equal("未识别到受支持的 Unity 游戏", inspection.Summary);
            Assert.Contains("UnityPlayer.dll", inspection.Guidance);
            Assert.Contains("OCR", inspection.Guidance);
        }
        else
        {
            Assert.Contains(expectedEngine, inspection.Summary);
            Assert.Contains("暂不支持原生注入", inspection.Summary);
            Assert.Contains("OCR", inspection.Guidance);
            Assert.Contains("不会写入游戏目录", inspection.Guidance);
            Assert.DoesNotContain("可直接注入", inspection.Guidance);
        }

        // Selecting the executable instead of the folder must yield the same classification.
        if (expectedExe.Length > 0)
        {
            var byExe = services.Workflow.Inspect(Path.Combine(root, expectedExe), runtimeRoot);
            Assert.Equal(expectedEngine, byExe.Engine);
            Assert.Equal(expectedExe, byExe.ExecutableName);
            Assert.Equal(Path.GetFullPath(root), byExe.GameDirectory);
            Assert.False(byExe.IsUnity);
        }

        Assert.Equal(fingerprint, TreeFingerprint(root));
    }

    // ------------------------------------------------------------------ Inspect: Unity Mono

    [Fact]
    public async Task Inspect_UnityMono_WithoutRuntimePack_ReportsMissingPackAndGuidanceWithoutWriting()
    {
        using var temp = new TempDir();
        string game = CreateMonoGame(temp.Sub("Game"));
        string runtimeRoot = temp.Sub("runtime-root"); // no Mono-x64 inside
        string exe = Path.Combine(game, "FakeGame.exe");
        string fingerprint = TreeFingerprint(game);

        await using var services = AppServices.Create(temp.Sub("data"));
        var inspection = services.Workflow.Inspect(game, runtimeRoot);

        Assert.True(inspection.IsUnity);
        Assert.Equal("Unity", inspection.Engine);
        Assert.Equal("Mono", inspection.Backend);
        Assert.Equal("x64", inspection.Architecture);
        Assert.Equal("Mono-x64", inspection.RuntimePack);
        Assert.Equal("FakeGame.exe", inspection.ExecutableName);
        Assert.Equal(Path.GetFullPath(game), inspection.GameDirectory);
        Assert.Equal(game, inspection.InputPath);
        Assert.False(inspection.HasRuntimePack);
        Assert.False(inspection.CanInject);
        Assert.False(inspection.SupportedRoute);
        Assert.False(inspection.HasExistingLoader);
        Assert.NotNull(inspection.UnityInfo);
        Assert.Equal("Mono", inspection.UnityInfo!.Backend);
        Assert.Equal("x64", inspection.UnityInfo.Architecture);
        Assert.StartsWith("g", inspection.ProjectId);
        Assert.Equal(13, inspection.ProjectId.Length);
        Assert.False(string.IsNullOrWhiteSpace(inspection.UnityVersion));
        Assert.Contains("Unity", inspection.Summary);
        Assert.Contains("Mono x64", inspection.Summary);
        Assert.Contains("FakeGame.exe", inspection.Summary);
        Assert.Contains("缺少", inspection.Guidance);
        Assert.Contains("Mono-x64", inspection.Guidance);
        Assert.Contains("OCR", inspection.Guidance);
        Assert.Contains("不会向游戏写入半成品", inspection.Guidance);
        Assert.DoesNotContain("可注入", inspection.Guidance);

        // Inspecting an exe selection must produce the same project identity as inspecting its folder.
        var byExe = services.Workflow.Inspect(exe, runtimeRoot);
        Assert.True(byExe.IsUnity);
        Assert.Equal(inspection.ProjectId, byExe.ProjectId);
        Assert.Equal(inspection.GameDirectory, byExe.GameDirectory);
        Assert.Equal(inspection.Engine, byExe.Engine);
        Assert.Equal(inspection.HasRuntimePack, byExe.HasRuntimePack);

        Assert.Equal(fingerprint, TreeFingerprint(game));
    }

    [Fact]
    public async Task Inspect_UnityMono_WithRuntimePack_ReportsReadyGuidance_AndFlagsExistingLoader()
    {
        using var temp = new TempDir();
        string game = CreateMonoGame(temp.Sub("Game"));
        string runtimeRoot = temp.Sub("runtime-root");
        CreateRuntimePack(runtimeRoot);
        string exe = Path.Combine(game, "FakeGame.exe");
        string fingerprint = TreeFingerprint(game);

        await using var services = AppServices.Create(temp.Sub("data"));
        var inspection = services.Workflow.Inspect(game, runtimeRoot);

        Assert.True(inspection.IsUnity);
        Assert.Equal("Unity", inspection.Engine);
        Assert.Equal("Mono", inspection.Backend);
        Assert.Equal("Mono-x64", inspection.RuntimePack);
        Assert.True(inspection.HasRuntimePack);
        Assert.True(inspection.CanInject);
        Assert.True(inspection.SupportedRoute);
        Assert.False(inspection.HasExistingLoader);
        Assert.NotNull(inspection.UnityInfo);
        Assert.Contains("可注入", inspection.Guidance);
        Assert.Contains("Mono-x64", inspection.Guidance);
        Assert.Contains("运行库就绪", inspection.Guidance);
        Assert.Contains("一键汉化并启动", inspection.Guidance);
        Assert.DoesNotContain("缺少", inspection.Guidance);

        var byExe = services.Workflow.Inspect(exe, runtimeRoot);
        Assert.True(byExe.HasRuntimePack);
        Assert.True(byExe.CanInject);
        Assert.Equal(inspection.ProjectId, byExe.ProjectId);
        Assert.Equal(fingerprint, TreeFingerprint(game));

        // Adding any loader marker must flip HasExistingLoader without Inspect writing anything itself.
        Write(Path.Combine(game, "winhttp.dll"), "old-loader");
        string withLoaderFingerprint = TreeFingerprint(game);
        var withLoader = services.Workflow.Inspect(game, runtimeRoot);
        Assert.True(withLoader.IsUnity);
        Assert.True(withLoader.HasExistingLoader);
        Assert.True(withLoader.HasRuntimePack);
        Assert.Equal("Unity", withLoader.Engine);
        Assert.Equal(inspection.ProjectId, withLoader.ProjectId);
        Assert.Equal(withLoaderFingerprint, TreeFingerprint(game));
    }

    [Fact]
    public async Task Inspect_UnityDirectoryWithBrokenLayout_ReportsDetectionFailureWithoutWriting()
    {
        using var temp = new TempDir();
        string runtimeRoot = temp.Sub("runtime-root");
        await using var services = AppServices.Create(temp.Sub("data"));

        // Case 1: UnityPlayer.dll exists but is not a PE image.
        string notPe = temp.Sub("NotPe");
        Write(Path.Combine(notPe, "UnityPlayer.dll"), "this is not a PE file");
        string notPeFingerprint = TreeFingerprint(notPe);
        var first = services.Workflow.Inspect(notPe, runtimeRoot);
        Assert.False(first.IsUnity);
        Assert.False(first.CanInject);
        Assert.Equal("Unity", first.Engine);
        Assert.Equal("Unity 目录检测失败", first.Summary);
        Assert.Contains("PE", first.Guidance);
        Assert.Equal(Path.GetFullPath(notPe), first.GameDirectory);
        Assert.Equal(notPeFingerprint, TreeFingerprint(notPe));

        // Case 2: valid UnityPlayer.dll but no Mono/IL2CPP layout next to it.
        string noLayout = temp.Sub("NoLayout");
        File.Copy(Path.Combine(Environment.SystemDirectory, "kernel32.dll"), Path.Combine(noLayout, "UnityPlayer.dll"));
        File.WriteAllBytes(Path.Combine(noLayout, "Game.exe"), Array.Empty<byte>());
        string noLayoutFingerprint = TreeFingerprint(noLayout);
        var second = services.Workflow.Inspect(noLayout, runtimeRoot);
        Assert.False(second.IsUnity);
        Assert.False(second.CanInject);
        Assert.Equal("Unity", second.Engine);
        Assert.Equal("Unity 目录检测失败", second.Summary);
        Assert.Contains("Mono/IL2CPP", second.Guidance);
        Assert.Equal(noLayoutFingerprint, TreeFingerprint(noLayout));
    }

    // ------------------------------------------------------------------ GameLibraryStore

    [Fact]
    public void GameLibraryStore_Upsert_Find_Snapshot_Remove_AndRestartPersistence()
    {
        using var temp = new TempDir();
        string dataDir = temp.Sub("data");
        string gamesPath = Path.Combine(dataDir, "games.json");
        var store = new GameLibraryStore(dataDir);

        Assert.Equal(gamesPath, store.Path);
        Assert.Empty(store.Snapshot());
        Assert.Null(store.Find("missing-id"));
        Assert.Null(store.Find(""));
        Assert.Null(store.Find("   "));

        string dirA = temp.Sub(Path.Combine("games", "A"));
        string dirB = temp.Sub(Path.Combine("games", "B"));
        string dirC = temp.Sub(Path.Combine("games", "C"));

        var a = NewRecord("p-a", "Alpha", dirA);
        var b = NewRecord("p-b", "Bravo", dirB, lastLaunchedAt: "2026-01-02 09:00:00");
        var c = NewRecord("p-c", "Charlie", dirC, lastLaunchedAt: "2026-01-02 09:00:00");

        var returnedA = store.Upsert(a);
        store.Upsert(b);
        store.Upsert(c);

        Assert.NotSame(a, returnedA);
        Assert.True(File.Exists(gamesPath));

        // Newest LastLaunchedAt first; equal timestamps fall back to DisplayName.
        Assert.Equal(new[] { "p-b", "p-c", "p-a" }, store.Snapshot().Select(g => g.ProjectId));

        // Find by id is case-insensitive, and directory lookup normalizes case.
        var byId = store.Find("P-B");
        Assert.NotNull(byId);
        Assert.Equal("Bravo", byId!.Name);
        var byDir = store.Find(dirB.ToUpperInvariant());
        Assert.NotNull(byDir);
        Assert.Equal("p-b", byDir!.ProjectId);

        // Upsert with the same ProjectId (different casing) replaces instead of duplicating;
        // ordering follows the new LastLaunchedAt.
        var updated = NewRecord("P-A", "Alpha renamed", dirA, lastLaunchedAt: "2026-01-05 08:00:00");
        updated.TotalPlaySeconds = 321.5;
        store.Upsert(updated);
        Assert.Equal(3, store.Snapshot().Count);
        Assert.Equal(new[] { "P-A", "p-b", "p-c" }, store.Snapshot().Select(g => g.ProjectId));
        Assert.Equal("Alpha renamed", store.Find("p-a")!.Name);
        Assert.Equal(321.5, store.Find("p-a")!.TotalPlaySeconds);

        // Reload from disk: records and ordering persisted.
        var reloaded = new GameLibraryStore(dataDir);
        Assert.Equal(new[] { "P-A", "p-b", "p-c" }, reloaded.Snapshot().Select(g => g.ProjectId));
        Assert.Equal("Alpha renamed", reloaded.Find("p-a")!.Name);
        Assert.Equal(dirB, reloaded.Find("p-b")!.GameDirectory);
        string json = File.ReadAllText(gamesPath);
        Assert.Contains("p-b", json);
        Assert.Contains("Bravo", json);

        // Remove is case-insensitive and persists; removing a missing id is a harmless no-op.
        reloaded.Remove("P-B");
        Assert.Null(reloaded.Find("p-b"));
        reloaded.Remove("does-not-exist");
        Assert.Equal(2, reloaded.Snapshot().Count);
        var afterRemove = new GameLibraryStore(dataDir);
        Assert.Null(afterRemove.Find("p-b"));
        Assert.Equal(new[] { "P-A", "p-c" }, afterRemove.Snapshot().Select(g => g.ProjectId));

        // A store pointed at another data directory must not see the first store's records.
        var other = new GameLibraryStore(temp.Sub("other-data"));
        Assert.Empty(other.Snapshot());
        Assert.Null(other.Find("p-a"));
    }

    [Fact]
    public void GameLibraryStore_RoundTripsEveryField_AndReturnsDetachedClones()
    {
        using var temp = new TempDir();
        string dataDir = temp.Sub("data");
        string gameDir = temp.Sub(Path.Combine("games", "MyGame"));
        string exe = Path.Combine(gameDir, "MyGame.exe");
        var store = new GameLibraryStore(dataDir);

        var original = new GameProjectRecord
        {
            ProjectId = "g0123456789ab",
            Name = "我的游戏",
            GameDirectory = gameDir,
            ExecutablePath = exe,
            Engine = "Unity",
            Backend = "IL2CPP",
            Architecture = "x86",
            RuntimePack = "IL2CPP-x86",
            UnityVersion = "2021.3.45f1",
            SourceLanguage = "en",
            TargetLanguage = "zh-TW",
            LastStatus = "launched",
            LastMessage = "上次游玩 90 秒",
            InstalledAt = "2026-02-03 04:05:06",
            LastLaunchedAt = "2026-02-04 05:06:07",
            TotalPlaySeconds = 90.25
        };

        void AssertMatches(GameProjectRecord r)
        {
            Assert.Equal("g0123456789ab", r.ProjectId);
            Assert.Equal("我的游戏", r.Name);
            Assert.Equal(gameDir, r.GameDirectory);
            Assert.Equal(exe, r.ExecutablePath);
            Assert.Equal("Unity", r.Engine);
            Assert.Equal("IL2CPP", r.Backend);
            Assert.Equal("x86", r.Architecture);
            Assert.Equal("IL2CPP-x86", r.RuntimePack);
            Assert.Equal("2021.3.45f1", r.UnityVersion);
            Assert.Equal("en", r.SourceLanguage);
            Assert.Equal("zh-TW", r.TargetLanguage);
            Assert.Equal("launched", r.LastStatus);
            Assert.Equal("上次游玩 90 秒", r.LastMessage);
            Assert.Equal("2026-02-03 04:05:06", r.InstalledAt);
            Assert.Equal("2026-02-04 05:06:07", r.LastLaunchedAt);
            Assert.Equal(90.25, r.TotalPlaySeconds);
            Assert.Equal("我的游戏", r.DisplayName);
            Assert.Equal("IL2CPP x86", r.RuntimeLabel);
            Assert.True(r.HasInstall);
        }

        var returned = store.Upsert(original);
        Assert.NotSame(original, returned);

        // Mutating the caller's object after Upsert must not affect what the store saved.
        original.Name = "mutated-after-upsert";
        original.GameDirectory = @"C:\wrong";
        original.TotalPlaySeconds = 999;
        AssertMatches(returned);

        // Snapshot is a detached copy: mutating it must not leak into the store.
        var snapshot = store.Snapshot();
        var snapshotItem = Assert.Single(snapshot);
        AssertMatches(snapshotItem);
        snapshotItem.Name = "mutated-snapshot";
        snapshot.Clear();

        // Find returns a detached copy too.
        var byId = store.Find("g0123456789ab");
        Assert.NotNull(byId);
        AssertMatches(byId!);
        byId!.Name = "mutated-find";
        byId.TotalPlaySeconds = 12345;
        var byDir = store.Find(gameDir);
        Assert.NotNull(byDir);
        Assert.Equal("我的游戏", byDir!.Name);
        Assert.Equal(90.25, byDir.TotalPlaySeconds);

        // The persisted record is unchanged after all that mutation, including after a fresh load.
        var reloaded = new GameLibraryStore(dataDir);
        AssertMatches(Assert.Single(reloaded.Snapshot()));
        AssertMatches(reloaded.Find("g0123456789ab")!);
        Assert.Equal("g0123456789ab", reloaded.Find(gameDir)!.ProjectId);
        Assert.Contains("我的游戏", File.ReadAllText(store.Path));
    }

    [Fact]
    public void GameProjectRecord_ComputedLabels_FallBackForBlankNameAndMissingInstall()
    {
        var record = new GameProjectRecord
        {
            ExecutablePath = @"C:\Games\Demo\Demo.exe",
            InstalledAt = "",
            LastStatus = "ready",
            TotalPlaySeconds = 0
        };

        Assert.Equal("Demo", record.DisplayName);
        Assert.Equal("Unity", record.RuntimeLabel);
        Assert.Equal("0 秒", record.PlayLabel);
        Assert.False(record.HasInstall);

        record.Name = "Demo 汉化版";
        record.Backend = "Mono";
        record.Architecture = "x64";
        record.InstalledAt = "2026-01-01 00:00:00";
        record.TotalPlaySeconds = 90;

        Assert.Equal("Demo 汉化版", record.DisplayName);
        Assert.Equal("Mono x64", record.RuntimeLabel);
        Assert.True(record.HasInstall);
        Assert.Contains("分钟", record.PlayLabel);
    }

    // ------------------------------------------------------------------ Workflow: InstallAsync

    [Fact]
    public async Task InstallAsync_DeploysRuntimePack_RecordsLibrary_AndSurvivesAppServicesRestart()
    {
        using var temp = new TempDir();
        string game = CreateMonoGame(temp.Sub("Game"));
        string runtimeRoot = temp.Sub("runtime-root");
        CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        string exe = Path.Combine(game, "FakeGame.exe");
        string fingerprintBefore = TreeFingerprint(game);
        string filesBefore = FilesFingerprint(game);

        string projectId;
        string installedAt;

        await using (var services = AppServices.Create(dataDir))
        {
            Assert.Same(services.GameLibrary, services.Workflow.Library);
            Assert.Equal(Path.Combine(dataDir, "games.json"), services.Workflow.Library.Path);
            Assert.Equal(Path.GetFullPath(dataDir), services.DataDir);

            var inspection = services.Workflow.Inspect(game, runtimeRoot);
            Assert.True(inspection.IsUnity);
            Assert.True(inspection.HasRuntimePack);
            Assert.False(inspection.HasExistingLoader);

            var progress = new SyncProgress();
            var result = await services.Workflow.InstallAsync(game, runtimeRoot: runtimeRoot, progress: progress);

            Assert.True(result.Ok, result.Message);
            Assert.Contains("已安装", result.Message);
            var project = Assert.IsType<GameProjectRecord>(result.Project);
            var install = Assert.IsType<InstallRecord>(result.Install);

            Assert.Equal(inspection.ProjectId, project.ProjectId);
            Assert.StartsWith("g", project.ProjectId);
            Assert.Equal(13, project.ProjectId.Length);
            Assert.Equal("FakeGame", project.Name);
            Assert.Equal(inspection.GameDirectory, project.GameDirectory);
            Assert.Equal(exe, project.ExecutablePath);
            Assert.Equal("Unity", project.Engine);
            Assert.Equal("Mono", project.Backend);
            Assert.Equal("x64", project.Architecture);
            Assert.Equal("Mono-x64", project.RuntimePack);
            Assert.Equal(inspection.UnityVersion, project.UnityVersion);
            Assert.Equal("ja", project.SourceLanguage);
            Assert.Equal("zh-CN", project.TargetLanguage);
            Assert.Equal(install.InstalledAt, project.InstalledAt);
            Assert.False(string.IsNullOrWhiteSpace(project.InstalledAt));
            Assert.Equal("installed", project.LastStatus);
            Assert.Contains("可启动", project.LastMessage);
            Assert.Equal("", project.LastLaunchedAt);
            Assert.Equal(0, project.TotalPlaySeconds);
            Assert.True(project.HasInstall);
            Assert.Equal("Mono x64", project.RuntimeLabel);

            Assert.Equal(game, install.GamePath);
            Assert.Equal(project.ProjectId, install.ProjectId);
            Assert.Equal("Mono-x64", install.RuntimePack);
            Assert.Equal("Mono", install.Backend);
            Assert.Equal("x64", install.Architecture);
            Assert.Equal(4, install.Files.Count); // 3 template files + generated AutoTranslatorConfig.ini
            Assert.Contains(install.Files, f => f.RelativePath == "winhttp.dll" && f.BackupPath is null);
            Assert.Contains(install.Files, f => f.RelativePath == Path.Combine("BepInEx", "plugins", "XUnity", "fake-plugin.dll"));

            Assert.Equal("new-loader", File.ReadAllText(Path.Combine(game, "winhttp.dll")));
            Assert.Equal("new-plugin", File.ReadAllText(Path.Combine(game, "BepInEx", "plugins", "XUnity", "fake-plugin.dll")));
            Assert.Contains("[General]", File.ReadAllText(Path.Combine(game, "doorstop_config.ini")));
            string config = File.ReadAllText(Path.Combine(game, "BepInEx", "config", "AutoTranslatorConfig.ini"));
            Assert.Contains("Endpoint=CustomTranslate", config);
            Assert.Contains("Language=zh-CN", config);
            Assert.Contains("FromLanguage=ja", config);
            Assert.Contains($"Url=http://127.0.0.1:{services.Settings.Port}/api/xunity/{project.ProjectId}/translate/v1/{services.Settings.ApiToken}", config);
            Assert.Contains(progress.Messages, m => m.Contains("正在校验并安装汉化运行库"));
            Assert.Contains(progress.Messages, m => m.Contains("已完成"));

            // Both the experience library and the safety install registry see the new project.
            var installs = services.Installs.Snapshot();
            Assert.Single(installs);
            Assert.Equal(project.ProjectId, services.Installs.Find(game)!.ProjectId);
            Assert.Single(services.GameLibrary.Snapshot());
            Assert.Equal("FakeGame", services.GameLibrary.Find(project.ProjectId)!.Name);
            Assert.Equal(project.ProjectId, services.GameLibrary.Find(game)!.ProjectId);

            // A fresh Inspect after the install reports the loader it just wrote.
            var after = services.Workflow.Inspect(game, runtimeRoot);
            Assert.True(after.IsUnity);
            Assert.True(after.HasRuntimePack);
            Assert.True(after.HasExistingLoader);

            Assert.NotEqual(fingerprintBefore, TreeFingerprint(game));
            Assert.NotEqual(filesBefore, FilesFingerprint(game));

            projectId = project.ProjectId;
            installedAt = project.InstalledAt;
        }

        // Re-open AppServices against the same data dir: library card and install registry persist.
        await using (var reopened = AppServices.Create(dataDir))
        {
            var persisted = Assert.Single(reopened.GameLibrary.Snapshot());
            Assert.Equal(projectId, persisted.ProjectId);
            Assert.Equal("installed", persisted.LastStatus);
            Assert.Equal(installedAt, persisted.InstalledAt);
            Assert.Equal("FakeGame", persisted.Name);
            Assert.Equal("Mono", persisted.Backend);
            Assert.Equal("x64", persisted.Architecture);
            Assert.Equal("Mono-x64", persisted.RuntimePack);
            Assert.Equal("ja", persisted.SourceLanguage);
            Assert.Equal("zh-CN", persisted.TargetLanguage);
            Assert.Equal(Path.GetFullPath(game), persisted.GameDirectory);
            Assert.Equal(exe, persisted.ExecutablePath);
            Assert.True(persisted.HasInstall);
            Assert.NotNull(reopened.Workflow.Library.Find(projectId));
            Assert.NotNull(reopened.Workflow.Library.Find(game));
            Assert.NotNull(reopened.Installs.Find(game));
        }
    }

    [Fact]
    public async Task InstallAsync_RefusesExistingLoader_UnlessExplicitlyAllowed_ThenBacksUpAndReplaces()
    {
        using var temp = new TempDir();
        string game = CreateMonoGame(temp.Sub("Game"));
        string runtimeRoot = temp.Sub("runtime-root");
        CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        string oldLoader = Path.Combine(game, "winhttp.dll");
        Write(oldLoader, "old-loader");
        Write(Path.Combine(game, "BepInEx", "plugins", "keep.txt"), "keep-original");
        string fingerprintBefore = TreeFingerprint(game);

        await using var services = AppServices.Create(dataDir);
        var inspection = services.Workflow.Inspect(game, runtimeRoot);
        Assert.True(inspection.IsUnity);
        Assert.True(inspection.HasRuntimePack);
        Assert.True(inspection.HasExistingLoader);

        // Default: existing loader must be refused before any file, library or registry write.
        var refused = await services.Workflow.InstallAsync(game, runtimeRoot: runtimeRoot);
        Assert.False(refused.Ok);
        Assert.Contains("已有加载器", refused.Message);
        Assert.Contains("允许覆盖", refused.Message);
        Assert.Null(refused.Project);
        Assert.Null(refused.Install);
        Assert.Equal(fingerprintBefore, TreeFingerprint(game));
        Assert.Empty(services.GameLibrary.Snapshot());
        Assert.Empty(services.Installs.Snapshot());
        Assert.False(Directory.Exists(Path.Combine(game, "BepInEx", "plugins", "XUnity")));

        // Explicit consent: replace the loader, back up the previous file and remember the project.
        var allowed = await services.Workflow.InstallAsync(game, runtimeRoot: runtimeRoot, allowExistingLoader: true);
        Assert.True(allowed.Ok, allowed.Message);
        var project = Assert.IsType<GameProjectRecord>(allowed.Project);
        var install = Assert.IsType<InstallRecord>(allowed.Install);

        Assert.Equal(inspection.ProjectId, project.ProjectId);
        Assert.Equal("installed", project.LastStatus);
        Assert.True(project.HasInstall);
        Assert.Equal("new-loader", File.ReadAllText(oldLoader));
        Assert.Equal("keep-original", File.ReadAllText(Path.Combine(game, "BepInEx", "plugins", "keep.txt")));

        var loaderFile = Assert.Single(install.Files, f => f.RelativePath == "winhttp.dll");
        Assert.NotNull(loaderFile.BackupPath);
        Assert.True(File.Exists(loaderFile.BackupPath));
        Assert.Equal("old-loader", File.ReadAllText(loaderFile.BackupPath!));
        string expectedBackupRoot = Path.Combine(dataDir, "backups", project.ProjectId);
        Assert.True(loaderFile.BackupPath!.StartsWith(expectedBackupRoot, StringComparison.OrdinalIgnoreCase),
            $"Unexpected backup path: {loaderFile.BackupPath}");

        var stored = Assert.Single(services.GameLibrary.Snapshot());
        Assert.Equal(project.ProjectId, stored.ProjectId);
        Assert.Equal("installed", stored.LastStatus);
        Assert.NotNull(services.Installs.Find(game));
        Assert.NotNull(services.Installs.Find(game)!.Files.Single(f => f.RelativePath == "winhttp.dll").BackupPath);
    }

    [Fact]
    public async Task InstallAsync_WithoutRuntimePack_IsRefused_AndLeavesGameLibraryAndRegistryUntouched()
    {
        using var temp = new TempDir();
        string game = CreateMonoGame(temp.Sub("Game"));
        string runtimeRoot = temp.Sub("runtime-root"); // empty
        string dataDir = temp.Sub("data");
        string fingerprint = TreeFingerprint(game);

        await using var services = AppServices.Create(dataDir);
        var inspection = services.Workflow.Inspect(game, runtimeRoot);
        Assert.False(inspection.HasRuntimePack);

        var progress = new SyncProgress();
        var result = await services.Workflow.InstallAsync(game, runtimeRoot: runtimeRoot, progress: progress);

        Assert.False(result.Ok);
        Assert.Equal(inspection.Guidance, result.Message);
        Assert.Contains("缺少", result.Message);
        Assert.Contains("Mono-x64", result.Message);
        Assert.Contains("不会向游戏写入半成品", result.Message);
        Assert.Null(result.Project);
        Assert.Null(result.Install);
        Assert.Empty(progress.Messages);
        Assert.Equal(fingerprint, TreeFingerprint(game));
        Assert.Empty(services.GameLibrary.Snapshot());
        Assert.Empty(services.Installs.Snapshot());
    }

    [Fact]
    public async Task InstallAsync_NonUnityAndInvalidPaths_AreRefusedWithoutWritingOrRecording()
    {
        using var temp = new TempDir();
        string runtimeRoot = temp.Sub("runtime-root");
        CreateRuntimePack(runtimeRoot); // even a ready pack must not make a non-Unity game installable

        string renpy = temp.Sub("RenPy");
        Write(Path.Combine(renpy, "game", "script.rpyc"), "fake compiled script");
        Write(Path.Combine(renpy, "Game.exe"), "fake exe");
        string renpyFingerprint = TreeFingerprint(renpy);
        string missing = Path.Combine(temp.Path, "missing-dir");

        await using var services = AppServices.Create(temp.Sub("data"));

        var renpyResult = await services.Workflow.InstallAsync(renpy, runtimeRoot: runtimeRoot);
        Assert.False(renpyResult.Ok);
        Assert.Contains("Ren'Py", renpyResult.Message);
        Assert.Contains("OCR", renpyResult.Message);
        Assert.Null(renpyResult.Project);
        Assert.Null(renpyResult.Install);
        Assert.Equal(renpyFingerprint, TreeFingerprint(renpy));
        Assert.Empty(services.GameLibrary.Snapshot());
        Assert.Empty(services.Installs.Snapshot());

        var missingResult = await services.Workflow.InstallAsync(missing, runtimeRoot: runtimeRoot);
        Assert.False(missingResult.Ok);
        Assert.Contains("路径不存在", missingResult.Message);
        Assert.Null(missingResult.Project);
        Assert.Null(missingResult.Install);
        Assert.False(Directory.Exists(missing));
        Assert.Empty(services.GameLibrary.Snapshot());
        Assert.Empty(services.Installs.Snapshot());

        string unknown = temp.Sub("Unknown");
        Write(Path.Combine(unknown, "readme.txt"), "nothing to detect here");
        string unknownFingerprint = TreeFingerprint(unknown);
        var unknownResult = await services.Workflow.InstallAsync(unknown, runtimeRoot: runtimeRoot);
        Assert.False(unknownResult.Ok);
        Assert.Contains("UnityPlayer.dll", unknownResult.Message);
        Assert.Contains("OCR", unknownResult.Message);
        Assert.Null(unknownResult.Project);
        Assert.Equal(unknownFingerprint, TreeFingerprint(unknown));
        Assert.Empty(services.GameLibrary.Snapshot());
        Assert.Empty(services.Installs.Snapshot());
    }

    [Fact]
    public async Task InstallAsync_UsesConfiguredLanguageDefaults_AndExplicitLanguageOverrides()
    {
        using var temp = new TempDir();
        string runtimeRoot = temp.Sub("runtime-root");
        CreateRuntimePack(runtimeRoot);
        string gamesRoot = temp.Sub("games");
        string defaultGame = CreateMonoGame(Path.Combine(gamesRoot, "DefaultLang"), "DefaultLang.exe");
        string overrideGame = CreateMonoGame(Path.Combine(gamesRoot, "OverrideLang"), "OverrideLang.exe");

        await using var services = AppServices.Create(temp.Sub("data"));
        services.Settings.SourceLanguage = "ko";
        services.Settings.TargetLanguage = "en";
        services.SaveSettings();

        var defaultResult = await services.Workflow.InstallAsync(defaultGame, runtimeRoot: runtimeRoot);
        Assert.True(defaultResult.Ok, defaultResult.Message);
        Assert.Equal("ko", defaultResult.Project!.SourceLanguage);
        Assert.Equal("en", defaultResult.Project.TargetLanguage);
        string defaultConfig = File.ReadAllText(Path.Combine(defaultGame, "BepInEx", "config", "AutoTranslatorConfig.ini"));
        Assert.Contains("Language=en", defaultConfig);
        Assert.Contains("FromLanguage=ko", defaultConfig);

        var overrideResult = await services.Workflow.InstallAsync(overrideGame, sourceLang: "ja", targetLang: "zh-TW", runtimeRoot: runtimeRoot);
        Assert.True(overrideResult.Ok, overrideResult.Message);
        Assert.Equal("ja", overrideResult.Project!.SourceLanguage);
        Assert.Equal("zh-TW", overrideResult.Project.TargetLanguage);
        string overrideConfig = File.ReadAllText(Path.Combine(overrideGame, "BepInEx", "config", "AutoTranslatorConfig.ini"));
        Assert.Contains("Language=zh-TW", overrideConfig);
        Assert.Contains("FromLanguage=ja", overrideConfig);

        var records = services.GameLibrary.Snapshot();
        Assert.Equal(2, records.Count);
        Assert.Equal("ko", records.Single(r => r.ProjectId == defaultResult.Project.ProjectId).SourceLanguage);
        Assert.Equal("zh-TW", records.Single(r => r.ProjectId == overrideResult.Project.ProjectId).TargetLanguage);
    }

    // ------------------------------------------------------------------ Workflow: Uninstall / Rename / Launch guards

    [Fact]
    public async Task UninstallAsync_ByDirectory_RestoresLoaderFiles_AndMarksLibraryRecordRestored()
    {
        using var temp = new TempDir();
        string game = CreateMonoGame(temp.Sub("Game"));
        string runtimeRoot = temp.Sub("runtime-root");
        CreateRuntimePack(runtimeRoot);
        string dataDir = temp.Sub("data");
        string filesBefore = FilesFingerprint(game);

        await using var services = AppServices.Create(dataDir);
        var installed = await services.Workflow.InstallAsync(game, runtimeRoot: runtimeRoot);
        Assert.True(installed.Ok, installed.Message);
        string projectId = installed.Project!.ProjectId;
        Assert.True(installed.Project.HasInstall);

        // Uninstall by directory (not just by project id) must find the same library record.
        var uninstalled = await services.Workflow.UninstallAsync(game);
        Assert.True(uninstalled.Ok);
        Assert.Contains("已移除/撤销", uninstalled.Message);
        Assert.NotNull(uninstalled.Project);
        Assert.Equal(projectId, uninstalled.Project!.ProjectId);
        Assert.Equal("restored", uninstalled.Project.LastStatus);
        Assert.Equal("", uninstalled.Project.InstalledAt);
        Assert.False(uninstalled.Project.HasInstall);
        Assert.Contains("已移除/撤销", uninstalled.Project.LastMessage);

        Assert.False(File.Exists(Path.Combine(game, "winhttp.dll")));
        Assert.False(File.Exists(Path.Combine(game, "doorstop_config.ini")));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "plugins", "XUnity", "fake-plugin.dll")));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "config", "AutoTranslatorConfig.ini")));
        Assert.True(File.Exists(Path.Combine(game, "FakeGame.exe")));
        // The portable project metadata under LinguaForge\ is intentionally kept with the game
        // after uninstalling the loader; every original game file must still be byte-identical.
        Assert.True(File.Exists(Path.Combine(game, "LinguaForge", "project.json")));
        Assert.Equal(filesBefore, FilesFingerprint(game, excludeLinguaForgeMetadata: true));
        Assert.Null(services.Installs.Find(game));

        var stored = Assert.Single(services.GameLibrary.Snapshot());
        Assert.Equal(projectId, stored.ProjectId);
        Assert.Equal("restored", stored.LastStatus);
        Assert.Equal("", stored.InstalledAt);
        Assert.False(stored.HasInstall);

        // The restored status is persisted as well.
        var reloaded = new GameLibraryStore(dataDir).Find(projectId);
        Assert.NotNull(reloaded);
        Assert.Equal("restored", reloaded!.LastStatus);
        Assert.False(reloaded.HasInstall);
    }

    [Fact]
    public async Task Rename_UpdatesLibraryAliasWithoutTouchingGameDirectory()
    {
        using var temp = new TempDir();
        string game = CreateMonoGame(temp.Sub("Game"));
        string dataDir = temp.Sub("data");
        string fingerprint = TreeFingerprint(game);

        await using var services = AppServices.Create(dataDir);
        services.GameLibrary.Upsert(new GameProjectRecord
        {
            ProjectId = "p-rename", Name = "Old name", GameDirectory = game,
            ExecutablePath = Path.Combine(game, "FakeGame.exe"), Engine = "Unity"
        });

        var renamed = services.Workflow.Rename("p-rename", "  新名字  ");
        Assert.NotNull(renamed);
        Assert.Equal("新名字", renamed!.Name);
        Assert.Equal("新名字", services.GameLibrary.Find("p-rename")!.Name);
        Assert.Equal("新名字", new GameLibraryStore(dataDir).Find("p-rename")!.Name);

        var fallback = services.Workflow.Rename("p-rename", "   ");
        Assert.NotNull(fallback);
        Assert.Equal("FakeGame", fallback!.Name);
        Assert.Equal("FakeGame", new GameLibraryStore(dataDir).Find("p-rename")!.Name);

        Assert.Null(services.Workflow.Rename("no-such-id", "x"));
        Assert.Equal(fingerprint, TreeFingerprint(game));
    }

    [Fact]
    public async Task LaunchAsync_WithoutLaunchableExecutable_ReturnsFailureWithoutStartingAProcess()
    {
        using var temp = new TempDir();
        string dataDir = temp.Sub("data");
        string missingDir = Path.Combine(temp.Path, "gone");
        string renpy = temp.Sub("RenPy");
        Write(Path.Combine(renpy, "script.rpa"), "fake rpa");
        Write(Path.Combine(renpy, "Game.exe"), "fake exe");

        await using var services = AppServices.Create(dataDir);

        // Unknown directory: refused by Inspect before any launch attempt.
        var invalid = await services.Workflow.LaunchAsync(Path.Combine(temp.Path, "not-here"));
        Assert.False(invalid.Ok);
        Assert.Contains("路径不存在", invalid.Message);
        Assert.Null(invalid.Project);
        Assert.Equal(0, invalid.ProcessId);

        // Known non-Unity folder: refused with OCR guidance, nothing remembered.
        var nonUnity = await services.Workflow.LaunchAsync(renpy);
        Assert.False(nonUnity.Ok);
        Assert.Contains("Ren'Py", nonUnity.Message);
        Assert.Contains("OCR", nonUnity.Message);
        Assert.Null(nonUnity.Project);
        Assert.Equal(0, nonUnity.ProcessId);
        Assert.Empty(services.GameLibrary.Snapshot());

        // Known Unity project whose exe vanished: friendly failure, no Process.Start, record untouched.
        services.GameLibrary.Upsert(new GameProjectRecord
        {
            ProjectId = "p-cannot-launch", Name = "Missing exe",
            GameDirectory = missingDir, ExecutablePath = Path.Combine(missingDir, "Missing.exe"),
            Engine = "Unity", LastStatus = "ready"
        });
        var missingExe = await services.Workflow.LaunchAsync("p-cannot-launch");
        Assert.False(missingExe.Ok);
        Assert.Contains("没有找到游戏启动程序", missingExe.Message);
        Assert.Contains("Missing.exe", missingExe.Message);
        Assert.Equal(0, missingExe.ProcessId);
        // Even this early failure path must hand the caller's project back (UI shows the card from it).
        Assert.NotNull(missingExe.Project);
        Assert.Equal("p-cannot-launch", missingExe.Project!.ProjectId);
        Assert.Equal("Missing exe", missingExe.Project.Name);
        Assert.Equal(Path.Combine(missingDir, "Missing.exe"), missingExe.Project.ExecutablePath);

        var stored = Assert.Single(services.GameLibrary.Snapshot());
        Assert.Equal("", stored.LastLaunchedAt);
        Assert.Equal("ready", stored.LastStatus);
        Assert.Equal(0, stored.TotalPlaySeconds);
    }

    // ------------------------------------------------------------------ trailing-separator normalization regressions

    [Fact]
    public void GameLibraryStore_Find_NormalizesTrailingDirectorySeparator()
    {
        using var temp = new TempDir();
        string dataDir = temp.Sub("data");
        string dir1 = temp.Sub(Path.Combine("games", "One"));
        string dir2 = temp.Sub(Path.Combine("games", "Two"));
        string sep = Path.DirectorySeparatorChar.ToString();
        var store = new GameLibraryStore(dataDir);

        store.Upsert(NewRecord("p-one", "One", dir1));
        store.Upsert(NewRecord("p-two", "Two", dir2 + sep)); // callers may pass a trailing separator

        // A query with a trailing separator must find a normally stored record.
        Assert.Equal("p-one", store.Find(dir1)!.ProjectId);
        Assert.Equal("p-one", store.Find(dir1 + sep)!.ProjectId);

        // A caller-supplied path with a trailing separator is normalized on Upsert too.
        Assert.Equal("p-two", store.Find(dir2)!.ProjectId);
        Assert.Equal("p-two", store.Find(dir2 + sep)!.ProjectId);

        // The normalization also survives reloading games.json from disk.
        var reloaded = new GameLibraryStore(dataDir);
        Assert.Equal("p-one", reloaded.Find(dir1 + sep)!.ProjectId);
        Assert.Equal("p-two", reloaded.Find(dir2)!.ProjectId);
        Assert.Equal("p-two", reloaded.Find(dir2 + sep)!.ProjectId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrailingDirectorySeparator_InstallFindUninstallStayConsistent(bool selectWithTrailingSeparator)
    {
        using var temp = new TempDir();
        string game = CreateMonoGame(temp.Sub("Game"));
        string runtimeRoot = temp.Sub("runtime-root");
        CreateRuntimePack(runtimeRoot);
        string sep = Path.DirectorySeparatorChar.ToString();
        string selectPath = selectWithTrailingSeparator ? game + sep : game;
        string otherPath = selectWithTrailingSeparator ? game : game + sep;

        await using var services = AppServices.Create(temp.Sub("data"));

        // Inspect must yield the same project identity either way and cannot leak a trailing separator.
        var plainInspection = services.Workflow.Inspect(game, runtimeRoot);
        var inspection = services.Workflow.Inspect(selectPath, runtimeRoot);
        Assert.Equal(plainInspection.ProjectId, inspection.ProjectId);
        Assert.Equal(Path.GetFullPath(game), Path.TrimEndingDirectorySeparator(inspection.GameDirectory));

        var installed = await services.Workflow.InstallAsync(selectPath, runtimeRoot: runtimeRoot);
        Assert.True(installed.Ok, installed.Message);
        var project = Assert.IsType<GameProjectRecord>(installed.Project);
        string projectId = project.ProjectId;
        Assert.Equal(plainInspection.ProjectId, projectId);
        Assert.Equal(Path.GetFullPath(game), Path.TrimEndingDirectorySeparator(project.GameDirectory));

        // Library and install-registry lookups must work for both spellings of the same directory.
        Assert.Equal(projectId, services.GameLibrary.Find(projectId)!.ProjectId);
        Assert.Equal(projectId, services.GameLibrary.Find(game)!.ProjectId);
        Assert.Equal(projectId, services.GameLibrary.Find(game + sep)!.ProjectId);
        var registryEntry = services.Installs.Find(game);
        Assert.NotNull(registryEntry);
        Assert.Equal(projectId, registryEntry!.ProjectId);
        Assert.Equal(Path.GetFullPath(game), Path.TrimEndingDirectorySeparator(registryEntry.GamePath));

        // Uninstall via the opposite spelling must update that same library card and remove our files.
        var uninstalled = await services.Workflow.UninstallAsync(otherPath);
        Assert.True(uninstalled.Ok);
        Assert.NotNull(uninstalled.Project);
        Assert.Equal(projectId, uninstalled.Project!.ProjectId);
        Assert.Equal("restored", uninstalled.Project.LastStatus);
        Assert.Equal("", uninstalled.Project.InstalledAt);
        Assert.False(uninstalled.Project.HasInstall);
        Assert.False(File.Exists(Path.Combine(game, "winhttp.dll")));
        Assert.False(File.Exists(Path.Combine(game, "BepInEx", "config", "AutoTranslatorConfig.ini")));
        Assert.Null(services.Installs.Find(game));
        var stored = Assert.Single(services.GameLibrary.Snapshot());
        Assert.Equal(projectId, stored.ProjectId);
        Assert.Equal("restored", stored.LastStatus);
        Assert.Equal("", stored.InstalledAt);
        Assert.False(stored.HasInstall);
    }
}
