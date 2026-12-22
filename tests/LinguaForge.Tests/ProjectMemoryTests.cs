using System.Text;
using System.Text.Json;

namespace LinguaForge.Tests;

public sealed class ProjectMemoryTests
{
    private const string S1 = "第一句：很久很久以前......";
    private const string T1 = "第一句：从前……";
    private const string Delta1 = "有一个白雪公主。";
    private const string DeltaT1 = "有一位白雪公主。";
    private const string S2 = S1 + Delta1;
    private const string T2 = T1 + DeltaT1;
    private const string Delta2 = "然后……";
    private const string DeltaT2 = "然后，故事继续……";
    private const string S3 = S2 + Delta2;

    private sealed class Fixture : IDisposable
    {
        public TempDir Temp { get; } = new();
        public string DataDir { get; }
        public string GameDir { get; }
        public string ProjectId { get; }
        public InstallRegistry Registry { get; }
        public ProjectMemoryManager Manager { get; }
        public ProjectMemoryBucket Bucket { get; }

        public Fixture(string projectId = "proj-1", string gameName = "DemoGame", string from = "ja", string to = "zh-CN")
        {
            ProjectId = projectId;
            DataDir = Temp.Sub("appdata");
            GameDir = Temp.Sub(Path.Combine("games", gameName));
            Registry = new InstallRegistry(DataDir);
            Registry.AddOrReplace(new InstallRecord { GamePath = GameDir, ProjectId = projectId, InstalledAt = "2026-12-22" });
            Manager = new ProjectMemoryManager(Registry);
            Bucket = Manager.Open(projectId, from, to) ?? throw new InvalidOperationException("Open returned null");
        }

        public ProjectMemoryBucket Reopen(string from = "ja", string to = "zh-CN", string? projectId = null)
        {
            var manager = new ProjectMemoryManager(new InstallRegistry(DataDir));
            return manager.Open(projectId ?? ProjectId, from, to) ?? throw new InvalidOperationException("Reopen returned null");
        }

        public void Dispose() => Temp.Dispose();
    }

    private static ProjectMemoryPlan MustPlan(ProjectMemoryBucket bucket, string source)
        => bucket.Plan(source) ?? throw new Xunit.Sdk.XunitException("Expected a plan for: " + source);

    private static string[] Lines(ProjectMemoryBucket bucket)
        => File.ReadAllLines(bucket.FilePath, Encoding.UTF8);

    // ------------------------------------------------------------------ P0: exact + file format

    [Fact]
    public void CommitExact_ThenExactHit_AndLookup_WithoutDuplicates()
    {
        using var f = new Fixture();

        Assert.True(File.Exists(ProjectMemoryLayout.ProjectFilePath(f.GameDir)));
        Assert.Equal("proj-1", ProjectMemoryLayout.ReadProjectId(f.GameDir));
        Assert.Equal(Path.Combine(f.GameDir, "LinguaForge", "memory"), ProjectMemoryLayout.MemoryDirectory(f.GameDir));
        Assert.Equal(Path.Combine(f.GameDir, "LinguaForge", "memory", "ja-to-zh-CN.jsonl"), f.Bucket.FilePath);

        Assert.Null(f.Bucket.Plan(S1));
        Assert.Null(f.Bucket.Lookup(S1));
        Assert.Equal(0, f.Bucket.UnitCount);
        Assert.Equal(0, f.Bucket.ViewCount);

        Assert.Equal(T1, f.Bucket.CommitExact(S1, T1, "qwen", "m1"));

        var plan = f.Bucket.Plan(S1);
        Assert.NotNull(plan);
        Assert.True(plan!.ExactHit);
        Assert.Equal(T1, plan.CachedTranslation);
        Assert.Equal("v1", plan.ExactViewId);
        Assert.Equal("u1", plan.ExactUnitId);
        Assert.False(plan.HasIncrement);
        Assert.Equal("", plan.Delta);
        Assert.Empty(plan.PrefixUnitIds);
        Assert.Null(plan.PrefixViewId);

        var lookup = f.Bucket.Lookup(S1);
        Assert.NotNull(lookup);
        Assert.Equal("view-exact", lookup!.Kind);
        Assert.Equal(T1, lookup.Translation);
        Assert.Equal("v1", lookup.ViewId);
        Assert.True(lookup.ExactHit);

        // Idempotent: a second full commit must not add a unit/view or overwrite the stored text.
        Assert.Equal(T1, f.Bucket.CommitExact(S1, "另一版：从前……", "qwen", "m2"));
        Assert.Equal(1, f.Bucket.UnitCount);
        Assert.Equal(1, f.Bucket.ViewCount);

        var unit = Assert.Single(f.Bucket.GetUnits());
        Assert.Equal("u1", unit.Id);
        Assert.Equal(S1, unit.Text);
        Assert.Equal(T1, unit.Translation);
        Assert.Equal("auto", unit.Status);
        Assert.False(unit.Manual);
        Assert.Equal("qwen", unit.Provider);
        Assert.Equal("m1", unit.Model);
        Assert.False(string.IsNullOrWhiteSpace(unit.CreatedAt));
        Assert.Equal(unit.CreatedAt, unit.UpdatedAt);

        var view = Assert.Single(f.Bucket.GetViews());
        Assert.Equal("v1", view.Id);
        Assert.Equal(S1, view.Text);
        Assert.Equal(new[] { "u1" }, view.Parts);
        Assert.False(view.Derived);
        Assert.Equal(T1, view.Translation);
        Assert.False(string.IsNullOrWhiteSpace(view.UpdatedAt));

        // JSONL: meta first, Chinese not unicode-escaped, UTF-8 without BOM.
        byte[] bytes = File.ReadAllBytes(f.Bucket.FilePath);
        Assert.Equal((byte)'{', bytes[0]);
        string raw = Encoding.UTF8.GetString(bytes);
        Assert.Contains(S1, raw);
        Assert.Contains(T1, raw);
        Assert.False(raw.Contains("\\u4f60", StringComparison.OrdinalIgnoreCase));
        Assert.False(raw.Contains('\r'));

        var lines = Lines(f.Bucket);
        Assert.Equal(3, lines.Length);
        using (var meta = JsonDocument.Parse(lines[0]))
        {
            Assert.Equal("meta", meta.RootElement.GetProperty("type").GetString());
            Assert.Equal(1, meta.RootElement.GetProperty("version").GetInt32());
            Assert.Equal("proj-1", meta.RootElement.GetProperty("projectId").GetString());
            Assert.Equal("ja", meta.RootElement.GetProperty("from").GetString());
            Assert.Equal("zh-CN", meta.RootElement.GetProperty("to").GetString());
            Assert.False(string.IsNullOrWhiteSpace(meta.RootElement.GetProperty("createdAt").GetString()));
        }
        using (var unitDoc = JsonDocument.Parse(lines[1]))
        {
            Assert.Equal("unit", unitDoc.RootElement.GetProperty("type").GetString());
            Assert.Equal("u1", unitDoc.RootElement.GetProperty("id").GetString());
            Assert.Equal(S1, unitDoc.RootElement.GetProperty("text").GetString());
            Assert.Equal(T1, unitDoc.RootElement.GetProperty("translation").GetString());
            Assert.Equal("auto", unitDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal("qwen", unitDoc.RootElement.GetProperty("provider").GetString());
            Assert.Equal("m1", unitDoc.RootElement.GetProperty("model").GetString());
            Assert.False(string.IsNullOrWhiteSpace(unitDoc.RootElement.GetProperty("createdAt").GetString()));
        }
        using (var viewDoc = JsonDocument.Parse(lines[2]))
        {
            Assert.Equal("view", viewDoc.RootElement.GetProperty("type").GetString());
            Assert.Equal("v1", viewDoc.RootElement.GetProperty("id").GetString());
            Assert.Equal(S1, viewDoc.RootElement.GetProperty("text").GetString());
            Assert.Equal("u1", viewDoc.RootElement.GetProperty("parts")[0].GetString());
            Assert.False(viewDoc.RootElement.GetProperty("derived").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(viewDoc.RootElement.GetProperty("updatedAt").GetString()));
        }
    }

    [Fact]
    public void Append_ThreeSteps_ReusesLongestPrefix_AndComposes()
    {
        using var f = new Fixture();
        f.Bucket.CommitExact(S1, T1, "p", "m");

        var plan2 = f.Bucket.Plan(S2);
        Assert.NotNull(plan2);
        Assert.False(plan2!.ExactHit);
        Assert.True(plan2.HasIncrement);
        Assert.Equal(T1, plan2.PrefixTranslation);
        Assert.Equal("v1", plan2.PrefixViewId);
        Assert.Equal(S1, plan2.PrefixText);
        Assert.Equal(Delta1, plan2.Delta);
        Assert.Equal(new[] { "u1" }, plan2.PrefixUnitIds);
        Assert.Null(plan2.CachedTranslation);
        Assert.Null(plan2.ExactViewId);
        Assert.Equal("prefix", f.Bucket.Lookup(S2)!.Kind);
        Assert.Equal(T1, f.Bucket.Lookup(S2)!.Translation);
        Assert.Equal(Delta1, f.Bucket.Lookup(S2)!.Delta);

        // Only the delta is sent to the provider; the result is the prefix translation + delta translation.
        Assert.Equal(T2, f.Bucket.CommitIncrement(plan2, DeltaT1, "p", "m"));
        var exact2 = f.Bucket.Plan(S2)!;
        Assert.True(exact2.ExactHit);
        Assert.Equal("v2", exact2.ExactViewId);
        Assert.Equal(T2, exact2.CachedTranslation);
        Assert.Equal(2, f.Bucket.UnitCount);
        Assert.Equal(2, f.Bucket.ViewCount);

        var units = f.Bucket.GetUnits();
        Assert.Equal(new[] { "u1", "u2" }, units.Select(u => u.Id).ToArray());
        Assert.Equal(S1, units[0].Text);
        Assert.Equal(Delta1, units[1].Text); // the delta unit stores the normalized delta, not the full text
        Assert.Equal(DeltaT1, units[1].Translation);
        var view2 = f.Bucket.GetViews().Single(v => v.Id == "v2");
        Assert.Equal(S2, view2.Text);
        Assert.Equal(new[] { "u1", "u2" }, view2.Parts);
        Assert.True(view2.Derived);
        Assert.Equal(T2, view2.Translation);

        // Third step uses the previous derived view as the prefix.
        var plan3 = f.Bucket.Plan(S3)!;
        Assert.False(plan3.ExactHit);
        Assert.True(plan3.HasIncrement);
        Assert.Equal("v2", plan3.PrefixViewId);
        Assert.Equal(T2, plan3.PrefixTranslation);
        Assert.Equal(Delta2, plan3.Delta);
        Assert.Equal(new[] { "u1", "u2" }, plan3.PrefixUnitIds);
        Assert.Equal(T2 + DeltaT2, f.Bucket.CommitIncrement(plan3, DeltaT2, "p", "m"));
        Assert.True(f.Bucket.Plan(S3)!.ExactHit);
        Assert.Equal(3, f.Bucket.UnitCount);
        Assert.Equal(3, f.Bucket.ViewCount);
        var view3 = f.Bucket.GetViews().Single(v => v.Id == "v3");
        Assert.Equal(S3, view3.Text);
        Assert.Equal(new[] { "u1", "u2", "u3" }, view3.Parts);
        Assert.True(view3.Derived);
        Assert.Equal(T2 + DeltaT2, view3.Translation);
        Assert.Equal(Delta2, f.Bucket.GetUnits().Single(u => u.Id == "u3").Text);

        // Old exact records are not lost by the later increments.
        Assert.True(f.Bucket.Plan(S1)!.ExactHit);
        Assert.Equal(T1, f.Bucket.Plan(S1)!.CachedTranslation);
        Assert.True(f.Bucket.Plan(S2)!.ExactHit);
        Assert.Equal(T2, f.Bucket.Plan(S2)!.CachedTranslation);
        Assert.Equal(7, Lines(f.Bucket).Length); // meta + 3 units + 3 views
    }

    // ------------------------------------------------------------------ P0: safe prefix boundaries

    [Fact]
    public void UnsafePrefixes_AreNotReused()
    {
        using var f = new Fixture();
        f.Bucket.CommitExact("你好", "Hello", "p", "m");
        // Exact hits work regardless of whether the text ends at a safe boundary.
        var exactNoBoundary = f.Bucket.Plan("你好")!;
        Assert.True(exactNoBoundary.ExactHit);
        Assert.Equal("Hello", exactNoBoundary.CachedTranslation);
        Assert.Equal("view-exact", f.Bucket.Lookup("你好")!.Kind);
        Assert.Equal("Hello", f.Bucket.Lookup("  你好  ")!.Translation);
        Assert.Null(f.Bucket.Plan("你好吗"));
        Assert.Null(f.Bucket.Lookup("你好吗"));

        f.Bucket.CommitExact("你好，", "Hello, ", "p", "m");
        Assert.Null(f.Bucket.Plan("你好，世界"));

        f.Bucket.CommitExact("Hello.", "你好。", "p", "m");
        Assert.Null(f.Bucket.Plan("Hello. World"));

        f.Bucket.CommitExact("（提示）", "(hint)", "p", "m");
        Assert.Null(f.Bucket.Plan("（提示）继续"));

        f.Bucket.CommitExact("word", "词", "p", "m");
        Assert.Null(f.Bucket.Plan("words"));

        f.Bucket.CommitExact("数字 3", "number 3", "p", "m");
        Assert.Null(f.Bucket.Plan("数字 3.14"));

        Assert.False(ProjectMemoryText.IsSafePrefixBoundary("你好"));
        Assert.False(ProjectMemoryText.IsSafePrefixBoundary("你好，"));
        Assert.False(ProjectMemoryText.IsSafePrefixBoundary("Hello."));
        Assert.False(ProjectMemoryText.IsSafePrefixBoundary(""));
    }

    [Fact]
    public void SafeBoundaries_TerminalPunctuation_Closers_EllipsisRuns_AndNewline()
    {
        using var f = new Fixture();

        f.Bucket.CommitExact("「你好！」", "“Hello!”", "p", "m");
        var quoted = f.Bucket.Plan("「你好！」再见")!;
        Assert.True(quoted.HasIncrement);
        Assert.Equal("再见", quoted.Delta);
        Assert.Equal("“Hello!”", quoted.PrefixTranslation);

        f.Bucket.CommitExact("等等...", "Wait...", "p", "m");
        var dots = f.Bucket.Plan("等等...然后")!;
        Assert.True(dots.HasIncrement);
        Assert.Equal("然后", dots.Delta);

        f.Bucket.CommitExact("等等……", "Wait…", "p", "m");
        Assert.Equal("然后", f.Bucket.Plan("等等……然后")!.Delta);

        f.Bucket.CommitExact("本当？", "Really?", "p", "m");
        Assert.Equal("是的", f.Bucket.Plan("本当？是的")!.Delta);

        f.Bucket.CommitExact("Go!", "冲！", "p", "m");
        Assert.Equal("Now", f.Bucket.Plan("Go!Now")!.Delta);

        f.Bucket.CommitExact("好。」", "OK.”", "p", "m");
        Assert.Equal("继续", f.Bucket.Plan("好。」继续")!.Delta);

        Assert.True(ProjectMemoryText.IsSafePrefixBoundary("「你好！」"));
        Assert.True(ProjectMemoryText.IsSafePrefixBoundary("等等..."));
        Assert.True(ProjectMemoryText.IsSafePrefixBoundary("等等……"));
        Assert.True(ProjectMemoryText.IsSafePrefixBoundary("好。」"));
        Assert.True(ProjectMemoryText.IsSafePrefixBoundary("第一行\n"));

        // A newline directly after a confirmed view is a completed dialogue-line boundary. Boundary
        // whitespace from the source is preserved when the pieces are joined.
        f.Bucket.CommitExact("第一行", "First line", "p", "m");
        var newline = f.Bucket.Plan("第一行\n第二行")!;
        Assert.True(newline.HasIncrement);
        Assert.Equal("First line", newline.PrefixTranslation);
        Assert.Equal("\n第二行", newline.Delta);
        Assert.Equal("First line\nSecond line", f.Bucket.CommitIncrement(newline, "Second line", "p", "m"));
        var nlView = f.Bucket.GetViews().Single(v => v.Text == "第一行\n第二行");
        Assert.Equal(2, nlView.Parts.Count);
        Assert.Equal("第二行", f.Bucket.GetUnits().Single(u => u.Id == nlView.Parts[1]).Text);
    }

    [Fact]
    public void Placeholders_And_RichText_ArePreserved_And_NeverSplit()
    {
        using var f = new Fixture();
        const string s1 = "你好，{0}。<color=#ff0000>欢迎</color>。";
        const string t1 = "Hello, {0}.<color=#ff0000>Welcome</color>.";
        const string delta = "再见，{1}！";
        string s2 = s1 + delta;

        f.Bucket.CommitExact(s1, t1, "p", "m");
        var plan = f.Bucket.Plan(s2)!;
        Assert.True(plan.HasIncrement);
        Assert.Equal(delta, plan.Delta);
        Assert.Equal(t1, plan.PrefixTranslation);
        Assert.Equal(t1 + "Goodbye, {1}!", f.Bucket.CommitIncrement(plan, "Goodbye, {1}!", "p", "m"));

        var units = f.Bucket.GetUnits();
        Assert.Equal(2, units.Count);
        Assert.Equal(s1, units[0].Text);
        Assert.Equal(delta, units[1].Text);
        Assert.Contains("{0}", units[0].Text);
        Assert.Contains("<color=#ff0000>", units[0].Text);
        var view = f.Bucket.GetViews().Single(v => v.Text == s2);
        Assert.Equal(new[] { "u1", "u2" }, view.Parts);
        Assert.Equal(2, view.Parts.Count);
        Assert.StartsWith("再见，", units[1].Text);
        Assert.Contains("{1}", units[1].Text);

        // A half placeholder, half tag or half number is never a reusable prefix.
        f.Bucket.CommitExact("前缀{name", "x", "p", "m");
        Assert.Null(f.Bucket.Plan("前缀{name}。"));
        f.Bucket.CommitExact("前缀<col", "x", "p", "m");
        Assert.Null(f.Bucket.Plan("前缀<color=red>。"));
    }

    [Fact]
    public void Normalization_MatchesFormattingVariants_And_WritesReadableUtf8()
    {
        using var f = new Fixture();
        f.Bucket.CommitExact("你好。\r\n\t第二句。", "Hello.\r\nSecond.", "p", "m");

        var unit = Assert.Single(f.Bucket.GetUnits());
        Assert.Equal("你好。\n 第二句。", unit.Text);
        Assert.Equal("Hello.\nSecond.", unit.Translation);

        var plan = f.Bucket.Plan("  你好。\n  第二句。  ");
        Assert.NotNull(plan);
        Assert.True(plan!.ExactHit);
        Assert.Equal("你好。\n 第二句。", plan.Source);
        Assert.Equal("Hello.\nSecond.", plan.CachedTranslation);
        Assert.True(f.Bucket.Plan("你好。\r\n\t第二句。")!.ExactHit);
        Assert.True(f.Bucket.Plan("你好。\n\t 第二句。")!.ExactHit); // tabs/spaces collapse to one space

        string raw = File.ReadAllText(f.Bucket.FilePath, Encoding.UTF8);
        Assert.Contains("你好。", raw);
        Assert.Contains("第二句。", raw);
        Assert.False(raw.Contains("\\u4f60", StringComparison.OrdinalIgnoreCase));
        Assert.False(raw.Contains('\r'));
    }

    // ------------------------------------------------------------------ P0: restart / move / layout

    [Fact]
    public void Restart_And_MovedDirectory_RetainMemory()
    {
        using var f = new Fixture();
        f.Bucket.CommitExact(S1, T1, "p", "m");
        f.Bucket.CommitIncrement(MustPlan(f.Bucket, S2), DeltaT1, "p", "m");

        // App restart: new registry + manager + bucket, same memory file on disk.
        var restarted = new ProjectMemoryManager(new InstallRegistry(f.DataDir));
        var b2 = restarted.Open("proj-1", "ja", "zh-CN");
        Assert.NotNull(b2);
        Assert.Equal(Path.Combine(f.GameDir, "LinguaForge", "memory", "ja-to-zh-CN.jsonl"), b2!.FilePath);
        Assert.Equal(T2, b2.Plan(S2)!.CachedTranslation);
        Assert.True(b2.Plan(S2)!.ExactHit);
        Assert.Equal(T1, b2.Plan(S1)!.CachedTranslation);
        Assert.Equal(2, b2.UnitCount);
        Assert.Equal(2, b2.ViewCount);

        // Move the whole game directory: project.json + memory travel with it.
        string movedRoot = f.Temp.Sub("moved-location");
        string movedGameDir = Path.Combine(movedRoot, "DemoGame");
        Directory.Move(f.GameDir, movedGameDir);
        Assert.False(Directory.Exists(f.GameDir));

        // The old registry record still points at the old path; register the moved directory under a
        // NEW record id to prove the stable project.json identity also works after re-registration.
        var movedRegistry = new InstallRegistry(f.DataDir);
        movedRegistry.AddOrReplace(new InstallRecord { GamePath = movedGameDir, ProjectId = "fresh-record-id", InstalledAt = "2026-12-23" });
        var movedManager = new ProjectMemoryManager(movedRegistry);

        var byNewId = movedManager.Open("fresh-record-id", "ja", "zh-CN");
        Assert.NotNull(byNewId);
        Assert.Equal("proj-1", byNewId!.ProjectId); // existing valid project.json is authoritative
        Assert.Equal("proj-1", ProjectMemoryLayout.ReadProjectId(movedGameDir));
        Assert.Equal(movedGameDir, Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(byNewId.FilePath))));
        Assert.Equal(T2, byNewId.Plan(S2)!.CachedTranslation);
        Assert.Equal(T1, byNewId.Plan(S1)!.CachedTranslation);
        Assert.Equal(2, byNewId.UnitCount);

        var byStableId = movedManager.Open("proj-1", "ja", "zh-CN");
        Assert.NotNull(byStableId);
        Assert.Equal(T2, byStableId!.Plan(S2)!.CachedTranslation);

        var files = movedManager.EnumerateFiles();
        Assert.Single(files);
        Assert.Equal("DemoGame", files[0].GameName);
        Assert.Equal("proj-1", files[0].ProjectId);
        Assert.Equal(T2, new ProjectMemoryManager(new InstallRegistry(f.DataDir)).OpenAll().Single(b => b.ProjectId == "proj-1").Plan(S2)!.CachedTranslation);
    }

    [Fact]
    public void Layout_EnsureProject_WritesOnce_AndProtectsValidIdentity()
    {
        using var temp = new TempDir();
        string game = temp.Sub("game");
        string projectFile = ProjectMemoryLayout.ProjectFilePath(game);
        Assert.Equal(Path.Combine(game, "LinguaForge", "project.json"), projectFile);
        Assert.Null(ProjectMemoryLayout.ReadProjectId(game));
        Assert.False(File.Exists(projectFile));

        Assert.Equal("proj-abc_9", ProjectMemoryLayout.EnsureProject(game, "proj-abc_9", "游戏名"));
        Assert.True(File.Exists(projectFile));
        string first = File.ReadAllText(projectFile, Encoding.UTF8);
        using (var doc = JsonDocument.Parse(first))
        {
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("version").GetInt32());
            Assert.Equal("proj-abc_9", root.GetProperty("projectId").GetString());
            Assert.Equal("游戏名", root.GetProperty("gameName").GetString());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("createdAt").GetString()));
        }
        Assert.Equal("proj-abc_9", ProjectMemoryLayout.ReadProjectId(game));

        // Never overwrite an existing valid project.json, even when a different id is supplied.
        Assert.Equal("proj-abc_9", ProjectMemoryLayout.EnsureProject(game, "other-id", "Other"));
        Assert.Equal(first, File.ReadAllText(projectFile, Encoding.UTF8));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(projectFile)!, "project.json.bad-*"));

        // Invalid existing file: backed up, then replaced by a valid one.
        File.WriteAllText(projectFile, "{not valid json");
        Assert.Null(ProjectMemoryLayout.ReadProjectId(game));
        Assert.Equal("new-id", ProjectMemoryLayout.EnsureProject(game, "new-id", "新名字"));
        Assert.Equal("new-id", ProjectMemoryLayout.ReadProjectId(game));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(projectFile)!, "project.json.bad-*"));

        Assert.True(ProjectMemoryLayout.IsValidProjectId("a"));
        Assert.True(ProjectMemoryLayout.IsValidProjectId("A0_-"));
        Assert.True(ProjectMemoryLayout.IsValidProjectId(new string('a', 80)));
        Assert.False(ProjectMemoryLayout.IsValidProjectId(""));
        Assert.False(ProjectMemoryLayout.IsValidProjectId(null));
        Assert.False(ProjectMemoryLayout.IsValidProjectId(new string('a', 81)));
        Assert.False(ProjectMemoryLayout.IsValidProjectId("bad id"));
        Assert.False(ProjectMemoryLayout.IsValidProjectId("中文"));
        Assert.False(ProjectMemoryLayout.IsValidProjectId("id\n"));
        Assert.False(ProjectMemoryLayout.IsValidProjectId("../x"));
        Assert.Throws<ArgumentException>(() => ProjectMemoryLayout.EnsureProject(game, "../evil", "x"));
    }

    // ------------------------------------------------------------------ P0: corruption recovery

    [Fact]
    public void CorruptLines_AreSkipped_BackedUp_AndCleaned()
    {
        using var f = new Fixture();
        f.Bucket.CommitExact("第一句。", "First.", "p", "m");
        f.Bucket.CommitExact("第二句。", "Second.", "p", "m");
        string path = f.Bucket.FilePath;
        var lines = File.ReadAllLines(path, Encoding.UTF8).ToList();
        Assert.Equal(5, lines.Count); // meta + 2 units + 2 views

        lines.Add("{ this is not json");
        lines.Add("{\"type\":\"view\",\"id\":\"v9\",\"text\":\"幽灵。\",\"parts\":[\"u404\"],\"derived\":true}");
        lines.Add("{\"type\":\"unit\",\"id\":\"u1\",\"text\":\"第一句。\",\"translation\":\"duplicate\",\"status\":\"auto\"}");
        lines.Add("{\"type\":\"alien\",\"id\":\"x\"}");
        lines.Add("{\"type\":\"view\",\"id\":\"v10\",\"text\":\"半截");
        File.WriteAllLines(path, lines, new UTF8Encoding(false));
        File.AppendAllText(path, "{\"type\":\"view\",\"id\":\"v11\",\"text\":\"截断", new UTF8Encoding(false));

        var reopened = new ProjectMemoryManager(new InstallRegistry(f.DataDir)).Open("proj-1", "ja", "zh-CN");
        Assert.NotNull(reopened);
        Assert.Equal(2, reopened!.UnitCount);
        Assert.Equal(2, reopened.ViewCount);
        Assert.Equal(6, reopened.CorruptLineCount);
        Assert.NotNull(reopened.LastBackupPath);
        Assert.True(File.Exists(reopened.LastBackupPath!));
        Assert.StartsWith(path + ".bad-", reopened.LastBackupPath!);
        Assert.Contains("this is not json", File.ReadAllText(reopened.LastBackupPath!, Encoding.UTF8));
        Assert.Equal(path, reopened.FilePath);

        Assert.True(reopened.Plan("第一句。")!.ExactHit);
        Assert.Equal("First.", reopened.Plan("第一句。")!.CachedTranslation);
        Assert.Equal("Second.", reopened.Plan("第二句。")!.CachedTranslation);

        // The cleaned file has a fresh meta header first and only valid records; it reloads cleanly.
        var cleaned = File.ReadAllLines(path, Encoding.UTF8);
        Assert.Equal(5, cleaned.Length);
        foreach (string line in cleaned)
        {
            using var doc = JsonDocument.Parse(line);
        }
        var third = new ProjectMemoryManager(new InstallRegistry(f.DataDir)).Open("proj-1", "ja", "zh-CN")!;
        Assert.Equal(0, third.CorruptLineCount);
        Assert.Equal(2, third.UnitCount);
        Assert.Equal(2, third.ViewCount);
        Assert.Equal("Third.", third.CommitExact("第三句。", "Third.", "p", "m"));
        Assert.Equal(3, third.UnitCount);
    }

    // ------------------------------------------------------------------ manual / delete / clear

    [Fact]
    public void ManualEdit_RecomputesDerivedViews_And_IsNeverOverwritten()
    {
        using var f = new Fixture();
        f.Bucket.CommitExact(S1, T1, "p", "m");
        f.Bucket.CommitIncrement(MustPlan(f.Bucket, S2), DeltaT1, "p", "m");
        Assert.Equal(T2, f.Bucket.Plan(S2)!.CachedTranslation);

        // Raw text (extra spaces) or normalized text both resolve to the same unit.
        Assert.True(f.Bucket.UpdateUnitToManual("  " + S1 + " ", "人工第一句。"));
        var u1 = f.Bucket.GetUnits().Single(u => u.Id == "u1");
        Assert.Equal("manual", u1.Status);
        Assert.True(u1.Manual);
        Assert.Equal("manual", u1.Provider);
        Assert.Equal("", u1.Model);
        Assert.Equal("人工第一句。", u1.Translation);
        Assert.Equal("人工第一句。", f.Bucket.Plan(S1)!.CachedTranslation);
        Assert.Equal("人工第一句。" + DeltaT1, f.Bucket.Plan(S2)!.CachedTranslation);
        Assert.Equal("人工第一句。" + DeltaT1, f.Bucket.GetViews().Single(v => v.Id == "v2").Translation);

        // A manual unit is locked: a later automatic full commit cannot overwrite it.
        Assert.Equal("人工第一句。", f.Bucket.CommitExact(S1, "自动覆盖尝试", "p", "m2"));
        Assert.Equal("人工第一句。", f.Bucket.GetUnits().Single(u => u.Id == "u1").Translation);
        Assert.Equal(2, f.Bucket.UnitCount);
        Assert.Equal(2, f.Bucket.ViewCount);

        // Next increment uses the manual prefix translation.
        var plan3 = f.Bucket.Plan(S3)!;
        Assert.True(plan3.HasIncrement);
        Assert.Equal("人工第一句。" + DeltaT1, plan3.PrefixTranslation);
        Assert.Equal("人工第一句。" + DeltaT1 + DeltaT2, f.Bucket.CommitIncrement(plan3, DeltaT2, "p", "m"));
        Assert.Equal(new[] { "u1", "u2", "u3" }, f.Bucket.GetViews().Single(v => v.Text == S3).Parts);

        // Editing a derived view row (not a unit text) pins it as a manual unit and makes it non-derived.
        Assert.True(f.Bucket.UpdateUnitToManual(S2, "人工整句。"));
        var pinnedView = f.Bucket.GetViews().Single(v => v.Text == S2);
        Assert.False(pinnedView.Derived);
        Assert.Equal("人工整句。", pinnedView.Translation);
        var pinnedUnit = f.Bucket.GetUnits().Single(u => u.Id == pinnedView.Parts[0]);
        Assert.True(pinnedUnit.Manual);
        Assert.Equal(S2, pinnedUnit.Text);
        Assert.Equal("人工整句。", pinnedUnit.Translation);
        Assert.Equal("人工整句。", f.Bucket.Plan(S2)!.CachedTranslation);

        // Future increments now use the pinned manual view as their prefix.
        var plan4 = f.Bucket.Plan(S2 + "又一句。")!;
        Assert.True(plan4.HasIncrement);
        Assert.Equal("人工整句。", plan4.PrefixTranslation);
        Assert.Equal(pinnedView.Id, plan4.PrefixViewId);
        Assert.Equal("人工整句。又一句译。", f.Bucket.CommitIncrement(plan4, "又一句译。", "p", "m"));

        // A live second bucket instance sees the manual edit (same length text) immediately.
        var live = f.Reopen();
        Assert.Equal("人工整句。", live.Plan(S2)!.CachedTranslation);
        Assert.True(f.Bucket.UpdateUnitToManual(S2, "人工改二。"));
        Assert.Equal("人工改二。", live.Plan(S2)!.CachedTranslation);

        Assert.False(f.Bucket.UpdateUnitToManual("不存在的句子。", "无人"));
        Assert.Throws<ArgumentException>(() => f.Bucket.UpdateUnitToManual(S1, "   "));
    }

    [Fact]
    public void DeleteUnit_RemovesUnitAndDependentViews_And_KeepsOtherUnits()
    {
        using var f = new Fixture();
        const string a = "甲。";
        const string ab = "甲。乙。";
        const string c = "丙。";
        const string cd = "丙。丁。";
        f.Bucket.CommitExact(a, "A.", "p", "m");
        f.Bucket.CommitIncrement(MustPlan(f.Bucket, ab), "B.", "p", "m");
        f.Bucket.CommitExact(c, "C.", "p", "m");
        Assert.Equal(3, f.Bucket.UnitCount);
        Assert.Equal(3, f.Bucket.ViewCount);

        Assert.True(f.Bucket.DeleteUnit("  " + a + " "));
        Assert.Equal(2, f.Bucket.UnitCount);
        Assert.Equal(1, f.Bucket.ViewCount);
        Assert.Null(f.Bucket.Plan(a));
        Assert.Null(f.Bucket.Plan(ab));
        Assert.True(f.Bucket.Plan(c)!.ExactHit);
        Assert.Equal(new[] { "乙。", "丙。" }, f.Bucket.GetUnits().Select(u => u.Text).ToArray());
        Assert.Equal("v3", Assert.Single(f.Bucket.GetViews()).Id);
        Assert.False(f.Bucket.DeleteUnit("不存在。"));
        Assert.False(f.Bucket.DeleteUnit(""));

        // "乙。" remains a usable unit (unit-exact hit) even though its derived view was removed.
        var unitOnly = f.Bucket.Plan("乙。")!;
        Assert.True(unitOnly.ExactHit);
        Assert.Null(unitOnly.ExactViewId);
        Assert.Equal("u2", unitOnly.ExactUnitId);
        Assert.Equal("unit-exact", f.Bucket.Lookup("乙。")!.Kind);

        f.Bucket.CommitIncrement(MustPlan(f.Bucket, cd), "D.", "p", "m");
        Assert.Equal(3, f.Bucket.UnitCount);
        Assert.Equal(2, f.Bucket.ViewCount);
        Assert.True(f.Bucket.Plan(cd)!.ExactHit);

        // Deleting a derived view by its text removes just the view; its units stay reusable.
        Assert.True(f.Bucket.DeleteUnit(cd));
        Assert.False(f.Bucket.Plan(cd)!.ExactHit);
        Assert.True(f.Bucket.Plan(cd)!.HasIncrement);
        Assert.True(f.Bucket.Plan("丁。")!.ExactHit);
        Assert.Null(f.Bucket.Plan("丁。")!.ExactViewId);
        Assert.Equal("u4", f.Bucket.Plan("丁。")!.ExactUnitId);
        Assert.Equal(3, f.Bucket.UnitCount);
        Assert.Equal(1, f.Bucket.ViewCount);

        Assert.True(f.Bucket.DeleteView(c));
        Assert.False(f.Bucket.DeleteView(c));
        Assert.Equal(0, f.Bucket.ViewCount);
        Assert.True(f.Bucket.Plan(c)!.ExactHit); // unit c still exists; unit-exact hit
        Assert.Null(f.Bucket.Plan(c)!.ExactViewId);
        Assert.True(f.Bucket.DeleteUnit("丁。"));
        Assert.Null(f.Bucket.Plan("丁。"));
    }

    [Fact]
    public void ClearAuto_KeepsManualUnitsAndManualOnlyViews()
    {
        using var f = new Fixture();
        const string s1 = "甲。";
        const string s2 = "甲。乙。";
        const string s3 = "丙。";
        const string s4 = "甲。续。";
        f.Bucket.CommitExact(s1, "A.", "p", "m");
        f.Bucket.CommitIncrement(MustPlan(f.Bucket, s2), "B.", "p", "m");
        f.Bucket.CommitExact(s3, "C.", "p", "m");
        f.Bucket.CommitIncrement(MustPlan(f.Bucket, s4), "More.", "p", "m");
        Assert.Equal(4, f.Bucket.UnitCount);
        Assert.Equal(4, f.Bucket.ViewCount);

        f.Bucket.UpdateUnitToManual(s1, "人工A。");
        f.Bucket.UpdateUnitToManual(s2, "人工AB。");

        int removed = f.Bucket.ClearAuto();
        Assert.Equal(3, removed); // auto units: "乙。", "丙。", "续。"
        Assert.Equal(2, f.Bucket.UnitCount);
        Assert.Equal(2, f.Bucket.ViewCount);
        Assert.All(f.Bucket.GetUnits(), u => Assert.True(u.Manual));
        Assert.Equal(new[] { s1, s2 }, f.Bucket.GetViews().Select(v => v.Text).ToArray());
        Assert.All(f.Bucket.GetViews(), v => Assert.False(v.Derived));
        Assert.Equal("人工A。", f.Bucket.Plan(s1)!.CachedTranslation);
        Assert.Equal("人工AB。", f.Bucket.Plan(s2)!.CachedTranslation);
        Assert.Null(f.Bucket.Plan(s3));

        // s4 lost its auto "续。" part/view, but the manual s1 view can still seed a fresh increment.
        var after = f.Bucket.Plan(s4);
        Assert.NotNull(after);
        Assert.True(after!.HasIncrement);
        Assert.Equal("人工A。", after.PrefixTranslation);
        Assert.Equal("续。", after.Delta);

        Assert.Equal(0, f.Bucket.ClearAuto());
        Assert.Equal(2, f.Bucket.UnitCount);
        Assert.Equal(2, f.Bucket.ViewCount);
        Assert.Equal("人工A。续译。", f.Bucket.CommitIncrement(after, "续译。", "p", "m"));
        Assert.Equal(3, f.Bucket.UnitCount);
        Assert.Equal(3, f.Bucket.ViewCount);
        Assert.Equal(1, f.Bucket.ClearAuto()); // only the newly committed auto increment is removed
        Assert.Equal(2, f.Bucket.UnitCount);
        Assert.Equal(2, f.Bucket.ViewCount);
        Assert.Equal("人工A。", f.Bucket.Plan(s1)!.CachedTranslation);
        Assert.Equal("人工AB。", f.Bucket.Plan(s2)!.CachedTranslation);
    }

    [Fact]
    public void ExportEntries_ReportsUnitsViewsStatusParts()
    {
        using var f = new Fixture();
        f.Bucket.CommitExact(S1, T1, "qwen", "m1");
        f.Bucket.CommitIncrement(MustPlan(f.Bucket, S2), DeltaT1, "qwen", "m1");
        f.Bucket.UpdateUnitToManual(S1, "人工第一句。");

        var entries = f.Bucket.ExportEntries();
        Assert.Equal(4, entries.Count);

        var units = entries.Where(e => e.Type == "unit").ToList();
        Assert.Equal(2, units.Count);
        Assert.Equal("u1", units[0].Id);
        Assert.Equal("manual", units[0].Status);
        Assert.True(units[0].Manual);
        Assert.Equal("人工第一句。", units[0].Translation);
        Assert.Equal("manual", units[0].Provider);
        Assert.Equal("", units[0].Model);
        Assert.Empty(units[0].Parts);
        Assert.False(units[0].Derived);
        Assert.Equal("auto", units[1].Status);
        Assert.False(units[1].Manual);
        Assert.Equal(DeltaT1, units[1].Translation);
        Assert.Equal("qwen", units[1].Provider);
        Assert.Equal("m1", units[1].Model);

        var views = entries.Where(e => e.Type == "view").ToList();
        Assert.Equal(2, views.Count);
        Assert.Equal("v1", views[0].Id);
        Assert.False(views[0].Derived);
        Assert.Equal("manual", views[0].Status);
        Assert.True(views[0].Manual);
        Assert.Equal("人工第一句。", views[0].Translation);
        Assert.Equal(new[] { "u1" }, views[0].Parts);
        Assert.Equal("v2", views[1].Id);
        Assert.True(views[1].Derived);
        Assert.Equal("derived", views[1].Status);
        Assert.False(views[1].Manual);
        Assert.Equal("人工第一句。" + DeltaT1, views[1].Translation);
        Assert.Equal(new[] { "u1", "u2" }, views[1].Parts);
        Assert.Equal("", views[1].Provider);
        Assert.Equal("", views[1].CreatedAt);
        Assert.NotEmpty(views[1].UpdatedAt);
    }

    // ------------------------------------------------------------------ concurrency + stale responses

    [Fact]
    public async Task ConcurrentBuckets_DoNotLoseWrites()
    {
        using var f = new Fixture();
        const int n = 24;
        var tasks = Enumerable.Range(0, n).Select(i => Task.Run(() =>
        {
            var bucket = new ProjectMemoryManager(new InstallRegistry(f.DataDir)).Open("proj-1", "ja", "zh-CN")!;
            return bucket.CommitExact($"并发句子{i}。", $"T{i}。", "p", "m");
        })).ToArray();
        var results = await Task.WhenAll(tasks);
        Assert.Equal(n, results.Length);

        var reopened = f.Reopen();
        Assert.Equal(n, reopened.UnitCount);
        Assert.Equal(n, reopened.ViewCount);
        var ids = reopened.GetUnits().Select(u => u.Id).ToList();
        Assert.Equal(n, ids.Distinct().Count());
        Assert.Equal(n, reopened.GetViews().Select(v => v.Id).Distinct().Count());
        for (int i = 0; i < n; i++)
        {
            var plan = reopened.Plan($"并发句子{i}。");
            Assert.NotNull(plan);
            Assert.True(plan!.ExactHit);
            Assert.Equal($"T{i}。", plan.CachedTranslation);
        }
        foreach (string line in Lines(reopened))
        {
            using var doc = JsonDocument.Parse(line);
        }

        // Many different increments planned/committed concurrently against the same base view.
        using var g = new Fixture();
        const string head = "共同前缀。";
        const string headTranslation = "共同前缀译。";
        g.Bucket.CommitExact(head, headTranslation, "p", "m");
        var incrementTasks = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            var bucket = new ProjectMemoryManager(new InstallRegistry(g.DataDir)).Open("proj-1", "ja", "zh-CN")!;
            string source = head + $"追加{i}。";
            var plan = bucket.Plan(source);
            Assert.NotNull(plan);
            Assert.True(plan!.HasIncrement);
            return bucket.CommitIncrement(plan, $"追加译{i}。", "p", "m");
        })).ToArray();
        var composed = await Task.WhenAll(incrementTasks);
        Assert.Equal(12, composed.Length);
        var after = g.Reopen();
        Assert.Equal(13, after.UnitCount);
        Assert.Equal(13, after.ViewCount);
        for (int i = 0; i < 12; i++)
        {
            Assert.Equal(headTranslation + $"追加译{i}。", composed[i]);
            var view = after.GetViews().Single(v => v.Text == head + $"追加{i}。");
            Assert.True(view.Derived);
            Assert.Equal(2, view.Parts.Count);
            Assert.Equal("u1", view.Parts[0]);
            Assert.Equal(headTranslation + $"追加译{i}。", view.Translation);
            Assert.True(after.Plan(head + $"追加{i}。")!.ExactHit);
        }

        // Same full source committed concurrently many times: exactly one unit + one view.
        using var h = new Fixture();
        var sameTasks = Enumerable.Range(0, 10).Select(_ => Task.Run(() =>
        {
            var bucket = new ProjectMemoryManager(new InstallRegistry(h.DataDir)).Open("proj-1", "ja", "zh-CN")!;
            return bucket.CommitExact("同一句。", "Same.", "p", "m");
        })).ToArray();
        var sameResults = await Task.WhenAll(sameTasks);
        Assert.All(sameResults, r => Assert.Equal("Same.", r));
        Assert.Equal(1, h.Reopen().UnitCount);
        Assert.Equal(1, h.Reopen().ViewCount);
    }

    [Fact]
    public void StalePlan_And_LateResponses_DoNotOverwrite()
    {
        using var f = new Fixture();
        const string s1 = "第一句。";
        const string s2 = "第一句。第二句。";
        f.Bucket.CommitExact(s1, "First.", "p", "m");
        var plan = MustPlan(f.Bucket, s2);
        Assert.True(plan.HasIncrement);

        // Another path commits the full sentence while the increment is in flight.
        Assert.Equal("人工整句。", f.Bucket.CommitExact(s2, "人工整句。", "p", "m"));
        Assert.Equal("人工整句。", f.Bucket.CommitIncrement(plan, "Second.", "p", "m"));
        Assert.Equal(2, f.Bucket.UnitCount);
        Assert.Equal(2, f.Bucket.ViewCount);
        Assert.Equal(1, f.Bucket.GetViews().Count(v => v.Text == s2));
        Assert.Equal("人工整句。", f.Bucket.Plan(s2)!.CachedTranslation);

        // A manual edit made while the delta is in flight wins in the composed result (manual priority).
        using var m = new Fixture();
        const string m1 = "开始。";
        const string m2 = "开始。继续。";
        m.Bucket.CommitExact(m1, "Start.", "p", "m");
        var inFlight = MustPlan(m.Bucket, m2);
        m.Bucket.UpdateUnitToManual(m1, "人工开始。");
        Assert.Equal("人工开始。Continue.", m.Bucket.CommitIncrement(inFlight, "Continue.", "p", "m"));
        Assert.Equal("人工开始。Continue.", m.Bucket.Plan(m2)!.CachedTranslation);

        // A longer safe-boundary view committed while the old plan was in flight makes that plan stale:
        // using its delta would overlap the new prefix, so the commit must be refused (no partial write).
        using var q = new Fixture();
        q.Bucket.CommitExact("甲。", "A.", "p", "m");
        const string full = "甲。乙。丙。";
        var staleLonger = MustPlan(q.Bucket, full);
        Assert.Equal("乙。丙。", staleLonger.Delta);
        q.Bucket.CommitExact("甲。乙。", "AB.", "p", "m");
        Assert.False(q.Bucket.TryCommitIncrement(staleLonger, "BC.", "p", "m", out string? staleResult));
        Assert.Null(staleResult);
        Assert.Throws<InvalidOperationException>(() => q.Bucket.CommitIncrement(staleLonger, "BC.", "p", "m"));
        Assert.False(q.Bucket.Plan(full)!.ExactHit);
        Assert.Equal(2, q.Bucket.UnitCount);
        Assert.Equal(2, q.Bucket.ViewCount);

        // A late increment for a prefix that was deleted in the meantime is rejected without partial writes.
        using var g = new Fixture();
        g.Bucket.CommitExact(s1, "First.", "p", "m");
        var stale = MustPlan(g.Bucket, s2);
        Assert.True(g.Bucket.DeleteUnit(s1));
        Assert.False(g.Bucket.TryCommitIncrement(stale, "Second.", "p", "m", out string? none));
        Assert.Null(none);
        Assert.Throws<InvalidOperationException>(() => g.Bucket.CommitIncrement(stale, "Second.", "p", "m"));
        Assert.Equal(0, g.Bucket.UnitCount);
        Assert.Equal(0, g.Bucket.ViewCount);
        Assert.Equal("First.Second.", g.Bucket.CommitExact(s2, "First.Second.", "p", "m"));
        Assert.Equal("First.Second.", g.Bucket.Plan(s2)!.CachedTranslation);

        // A late shorter full translation must not overwrite an already committed longer derived view.
        using var h = new Fixture();
        h.Bucket.CommitExact(s1, "First.", "p", "m");
        h.Bucket.CommitIncrement(MustPlan(h.Bucket, s2), "Second.", "p", "m");
        Assert.Equal("First.", h.Bucket.CommitExact(s1, "LateFirst.", "p", "m2"));
        Assert.Equal("First.Second.", h.Bucket.Plan(s2)!.CachedTranslation);
        Assert.Equal("First.", h.Bucket.Plan(s1)!.CachedTranslation);
        Assert.Equal(2, h.Bucket.UnitCount);
        Assert.Equal(2, h.Bucket.ViewCount);
    }

    // ------------------------------------------------------------------ discovery + safety edges

    [Fact]
    public void EnumerateFiles_And_OpenAll_ListInstalledGameMemories()
    {
        using var temp = new TempDir();
        string dataDir = temp.Sub("appdata");
        string gameA = temp.Sub(Path.Combine("games", "Alpha"));
        string gameB = temp.Sub(Path.Combine("games", "Beta"));
        string missing = Path.Combine(temp.Path, "games", "Missing");
        var registry = new InstallRegistry(dataDir);
        registry.AddOrReplace(new InstallRecord { GamePath = gameA, ProjectId = "alpha-1" });
        registry.AddOrReplace(new InstallRecord { GamePath = gameB, ProjectId = "beta_2" });
        registry.AddOrReplace(new InstallRecord { GamePath = missing, ProjectId = "gone-3" });
        var manager = new ProjectMemoryManager(registry);

        var a = manager.Open("alpha-1", "ja", "zh-CN")!;
        a.CommitExact("甲。", "A.", "p", "m");
        var b = manager.Open("beta_2", "zh-CN", "en")!;
        b.CommitExact("乙。", "B.", "p", "m");

        Assert.Null(manager.Open("gone-3", "ja", "zh-CN")); // registered but directory is gone
        Assert.Null(manager.Open("nope", "ja", "zh-CN"));
        Assert.False(manager.TryOpen("nope", "ja", "zh-CN", out var noneBucket, out string? error));
        Assert.Null(noneBucket);
        Assert.False(string.IsNullOrWhiteSpace(error));

        var files = manager.EnumerateFiles();
        Assert.Equal(2, files.Count);
        var fa = files.Single(x => x.ProjectId == "alpha-1");
        Assert.Equal(a.FilePath, fa.FilePath);
        Assert.Equal("Alpha", fa.GameName);
        Assert.Equal("ja", fa.From);
        Assert.Equal("zh-CN", fa.To);
        var fb = files.Single(x => x.ProjectId == "beta_2");
        Assert.Equal(b.FilePath, fb.FilePath);
        Assert.Equal("Beta", fb.GameName);
        Assert.Equal("zh-CN", fb.From);
        Assert.Equal("en", fb.To);
        Assert.EndsWith(Path.Combine("LinguaForge", "memory", "zh-CN-to-en.jsonl"), fb.FilePath);

        var all = manager.OpenAll();
        Assert.Equal(2, all.Count);
        Assert.Equal("A.", all.Single(x => x.ProjectId == "alpha-1").Plan("甲。")!.CachedTranslation);
        Assert.Equal("B.", all.Single(x => x.ProjectId == "beta_2").Plan("乙。")!.CachedTranslation);

        var restarted = new ProjectMemoryManager(new InstallRegistry(dataDir));
        Assert.Equal(2, restarted.EnumerateFiles().Count);
        Assert.Equal(2, restarted.OpenAll().Count);
    }

    [Fact]
    public void UnsafeIdsAndLanguages_AreRejectedOrSanitized()
    {
        using var f = new Fixture();
        Assert.Null(f.Manager.Open("../proj-1", "ja", "zh-CN"));
        Assert.Null(f.Manager.Open("bad id", "ja", "zh-CN"));
        Assert.Null(f.Manager.Open("proj-1\n", "ja", "zh-CN"));
        Assert.Null(f.Manager.Open("proj-1x", "ja", "zh-CN"));
        Assert.Null(f.Manager.Open("", "ja", "zh-CN"));
        Assert.False(f.Manager.TryOpen("..", "ja", "zh-CN", out _, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));

        string memoryDir = Path.GetFullPath(ProjectMemoryLayout.MemoryDirectory(f.GameDir));
        var bucket = f.Manager.Open("proj-1", "..\\..\\evil", "zh/CN");
        Assert.NotNull(bucket);
        Assert.Equal(memoryDir, Path.GetDirectoryName(bucket!.FilePath));
        Assert.DoesNotContain("..", Path.GetFileName(bucket.FilePath));
        Assert.True(File.Exists(bucket.FilePath));

        var autoBucket = f.Manager.Open("proj-1", "", "   ");
        Assert.NotNull(autoBucket);
        Assert.Equal("auto-to-auto.jsonl", Path.GetFileName(autoBucket!.FilePath));
        Assert.Equal("auto", autoBucket.From);
        Assert.Equal("auto", autoBucket.To);

        // Both new buckets still live under the same game's memory directory.
        Assert.Equal(memoryDir, Path.GetDirectoryName(autoBucket.FilePath));
    }

    [Fact]
    public void ExternalFileEdits_And_Deletion_AreReloaded()
    {
        using var f = new Fixture();
        f.Bucket.CommitExact("甲。", "A.", "p", "m");

        string unitLine = "{\"type\":\"unit\",\"id\":\"u2\",\"text\":\"乙。\",\"translation\":\"B.\",\"status\":\"auto\",\"provider\":\"ext\",\"model\":\"m\",\"createdAt\":\"\",\"updatedAt\":\"\"}";
        string viewLine = "{\"type\":\"view\",\"id\":\"v2\",\"text\":\"乙。\",\"parts\":[\"u2\"],\"derived\":false,\"updatedAt\":\"\"}";
        File.AppendAllText(f.Bucket.FilePath, unitLine + "\n" + viewLine + "\n", new UTF8Encoding(false));

        var external = f.Bucket.Plan("乙。");
        Assert.NotNull(external);
        Assert.True(external!.ExactHit);
        Assert.Equal("B.", external.CachedTranslation);
        Assert.Equal("v2", external.ExactViewId);
        Assert.Equal("ext", f.Bucket.GetUnits().Single(u => u.Id == "u2").Provider);
        Assert.Equal(2, f.Bucket.UnitCount);

        // The externally-added delta unit is reused, not duplicated, when a prefix increment is committed.
        var plan = MustPlan(f.Bucket, "甲。乙。");
        Assert.True(plan.HasIncrement);
        Assert.Equal("A.B.", f.Bucket.CommitIncrement(plan, "IGNORED", "p", "m"));
        Assert.Equal(2, f.Bucket.UnitCount);
        Assert.Equal(3, f.Bucket.ViewCount);
        Assert.Equal(new[] { "u1", "u2" }, f.Bucket.GetViews().Single(v => v.Text == "甲。乙。").Parts);

        // Deleting the file externally clears the in-memory index; the next commit recreates it with meta.
        File.Delete(f.Bucket.FilePath);
        Assert.Null(f.Bucket.Plan("甲。"));
        Assert.Equal(0, f.Bucket.UnitCount);
        Assert.Equal("Z.", f.Bucket.CommitExact("新句。", "Z.", "p", "m"));
        Assert.True(File.Exists(f.Bucket.FilePath));
        Assert.Equal("Z.", f.Bucket.Plan("新句。")!.CachedTranslation);
        Assert.Equal("Z.", f.Reopen().Plan("新句。")!.CachedTranslation);
    }

    [Fact]
    public void UnitDedupe_UnitExactHit_And_ExistingAutoUnitReused()
    {
        using var f = new Fixture();
        const string a = "甲。";
        const string ab = "甲。乙。";
        f.Bucket.CommitExact(a, "A.", "p", "m");
        Assert.Equal("A.B.", f.Bucket.CommitIncrement(MustPlan(f.Bucket, ab), "B.", "p", "m"));
        Assert.Equal(2, f.Bucket.UnitCount);

        // "乙。" is an exact unit even though it has no view yet: zero provider work, Kind=unit-exact.
        var unitHit = f.Bucket.Plan("乙。")!;
        Assert.True(unitHit.ExactHit);
        Assert.Null(unitHit.ExactViewId);
        Assert.Equal("u2", unitHit.ExactUnitId);
        Assert.Equal("B.", unitHit.CachedTranslation);
        Assert.Equal("unit-exact", f.Bucket.Lookup("乙。")!.Kind);

        // A late full commit for that text reuses the existing auto unit instead of rewriting it or
        // adding a duplicate; the new view points at u2 and the older derived view is unchanged.
        Assert.Equal("B.", f.Bucket.CommitExact("乙。", "Other.", "p2", "m2"));
        Assert.Equal(2, f.Bucket.UnitCount);
        Assert.Equal(3, f.Bucket.ViewCount);
        Assert.Equal("B.", f.Bucket.GetUnits().Single(u => u.Id == "u2").Translation);
        Assert.Equal("A.B.", f.Bucket.Plan(ab)!.CachedTranslation);
        var v3 = f.Bucket.GetViews().Single(v => v.Text == "乙。");
        Assert.Equal("v3", v3.Id);
        Assert.Equal(new[] { "u2" }, v3.Parts);
        Assert.False(v3.Derived);
        Assert.Equal("view-exact", f.Bucket.Lookup("乙。")!.Kind);
        Assert.Equal("B.", f.Bucket.Lookup("乙。")!.Translation);
    }

    [Fact]
    public void EmptyCommits_And_BlankSources_AreRejected()
    {
        using var f = new Fixture();
        Assert.Null(f.Bucket.Plan(""));
        Assert.Null(f.Bucket.Plan("   \t\r\n"));
        Assert.Throws<ArgumentException>(() => f.Bucket.CommitExact("", "x", "p", "m"));
        Assert.Throws<ArgumentException>(() => f.Bucket.CommitExact("   ", "x", "p", "m"));
        Assert.Throws<ArgumentException>(() => f.Bucket.CommitExact("x", "   ", "p", "m"));
        Assert.Throws<ArgumentNullException>(() => f.Bucket.CommitIncrement(null!, "x", "p", "m"));
        Assert.Throws<ArgumentException>(() => f.Bucket.CommitIncrement(new ProjectMemoryPlan { Source = "新句。" }, "x", "p", "m"));
        Assert.Throws<ArgumentException>(() => f.Bucket.CommitIncrement(new ProjectMemoryPlan { Source = "新句。", Delta = " " }, "x", "p", "m"));
        Assert.Throws<ArgumentException>(() => f.Bucket.CommitIncrement(new ProjectMemoryPlan { Source = "新句。", Delta = "续。" }, "  ", "p", "m"));
        Assert.Equal(0, f.Bucket.UnitCount);
        Assert.Equal(0, f.Bucket.ViewCount);
        Assert.Equal(0, f.Bucket.CorruptLineCount);
        var lines = Lines(f.Bucket);
        Assert.Single(lines);
        using var meta = JsonDocument.Parse(lines[0]);
        Assert.Equal("meta", meta.RootElement.GetProperty("type").GetString());
    }
}
