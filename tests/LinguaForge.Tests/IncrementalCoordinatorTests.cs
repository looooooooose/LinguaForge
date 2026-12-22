using System.Reflection;
using System.Text.Json;

namespace LinguaForge.Tests;

/// <summary>
/// End-to-end regressions for the per-game incremental translation memory wired through
/// <see cref="TranslationCoordinator"/> and <see cref="ProjectMemoryManager"/>.
/// Provider traffic goes through an in-memory recording <see cref="ProviderRouter"/> subclass only:
/// no network, no model and no real game installation are involved.
/// </summary>
public sealed class IncrementalCoordinatorTests
{
    private const string ProjectId = "p-incremental";
    private const string From = "zh-CN";
    private const string To = "en";

    private const string S1 = "很久很久以前。";
    private const string S2 = "有一个白雪公主。";
    private const string S3 = "她住在大森林里。";
    private const string T1 = "Once upon a time.";
    private const string T2 = "There was Snow White.";
    private const string T3 = "She lived in a great forest.";
    private static readonly string Full2 = S1 + S2;
    private static readonly string Full3 = Full2 + S3;

    [Fact]
    public async Task FirstSentence_ThenExtension_SendsOnlyDelta_AndRestartHitsPortableMemory()
    {
        using var h = CreateHarness();
        UseTranslations(h.Router, (S1, T1), (S2, T2));

        string[] first = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { S1 });

        Assert.Equal(new[] { T1 }, first);
        Assert.Equal(1, h.Router.Calls);
        Assert.Equal(new[] { S1 }, h.Router.Log[0].Texts);
        Assert.False(h.Router.Log[0].WithContext);
        Assert.Equal(From, h.Router.Log[0].From);
        Assert.Equal(To, h.Router.Log[0].To);

        string[] extended = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { Full2 });

        Assert.Equal(new[] { T1 + T2 }, extended);
        Assert.Equal(2, h.Router.Calls);
        Assert.Single(h.Router.Log[1].Texts);
        Assert.Equal(S2, ProjectMemoryText.NormalizeSource(h.Router.Log[1].Texts[0]));
        Assert.False(h.Router.Log[1].WithContext);

        // The complete derived sentence is now an exact (derived) view hit: zero provider calls.
        string[] cached = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { Full2 });
        Assert.Equal(new[] { T1 + T2 }, cached);
        Assert.Equal(2, h.Router.Calls);

        // Brand-new stores, manager and coordinator over the same dataDir + installs.json read the JSONL.
        var restartRouter = new RecordingRouter();
        TranslationCoordinator restarted = RecreateCoordinator(h.DataDir, restartRouter);
        string[] afterRestart = await restarted.TranslateAsync(ProjectId, From, To, new[] { Full2 });

        Assert.Equal(new[] { T1 + T2 }, afterRestart);
        Assert.Equal(0, restartRouter.Calls);
        Assert.Equal(2, h.Router.Calls);
    }

    [Fact]
    public async Task PortableMemory_JsonlStoresUnitsAndDerivedViews_AndSqliteSnapshotContainsOnlyUnits()
    {
        using var h = CreateHarness();
        UseTranslations(h.Router, (S1, T1), (S2, T2));

        await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { S1 });
        await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { Full2 });

        string memoryDir = ProjectMemoryLayout.MemoryDirectory(h.GameDir);
        string expectedFile = MemoryFilePath(h.GameDir);
        Assert.True(Directory.Exists(memoryDir), $"Expected memory directory {memoryDir}.");
        string actualFile = Assert.Single(Directory.GetFiles(memoryDir, "*.jsonl"));
        Assert.True(string.Equals(expectedFile, actualFile, StringComparison.OrdinalIgnoreCase),
            $"Expected {expectedFile}, got {actualFile}.");
        Assert.True(File.Exists(ProjectMemoryLayout.ProjectFilePath(h.GameDir)));
        Assert.Equal(ProjectId, ProjectMemoryLayout.ReadProjectId(h.GameDir));

        var lines = ReadMemoryLines(expectedFile);
        Assert.NotEmpty(lines);
        Assert.Equal("meta", Str(lines[0], "type"));
        Assert.Equal(1, lines[0].GetProperty("version").GetInt32());
        Assert.Equal(ProjectId, Str(lines[0], "projectId"));
        Assert.Equal(From, Str(lines[0], "from"));
        Assert.Equal(To, Str(lines[0], "to"));

        var units = lines.Where(l => Str(l, "type") == "unit").ToList();
        var views = lines.Where(l => Str(l, "type") == "view").ToList();

        Assert.Equal(2, units.Count);
        var unit1 = Assert.Single(units, u => Str(u, "text") == S1);
        var unit2 = Assert.Single(units, u => Str(u, "text") == S2);
        Assert.Equal("u1", Str(unit1, "id"));
        Assert.Equal(T1, Str(unit1, "translation"));
        Assert.Equal("u2", Str(unit2, "id"));
        Assert.Equal(T2, Str(unit2, "translation"));
        Assert.All(units, u =>
        {
            Assert.Equal("auto", Str(u, "status"));
            Assert.False(string.IsNullOrWhiteSpace(Str(u, "provider")));
            Assert.False(string.IsNullOrWhiteSpace(Str(u, "model")));
        });
        // The complete derived sentence is a view, never another translated unit.
        Assert.DoesNotContain(units, u => Str(u, "text") == Full2);

        Assert.Equal(2, views.Count);
        var view1 = Assert.Single(views, v => Str(v, "text") == S1);
        Assert.Equal(new[] { "u1" }, Parts(view1));
        Assert.False(view1.GetProperty("derived").GetBoolean());
        var view2 = Assert.Single(views, v => Str(v, "text") == Full2);
        Assert.Equal(new[] { "u1", "u2" }, Parts(view2));
        Assert.True(view2.GetProperty("derived").GetBoolean());
        // View translations are derived from units, not separately stored translations.
        Assert.All(views, v => Assert.False(v.TryGetProperty("translation", out _)));

        var bucket = h.Manager.Open(ProjectId, From, To);
        Assert.NotNull(bucket);
        var bucketUnits = bucket!.GetUnits();
        var bucketViews = bucket.GetViews();
        Assert.Equal(new[] { S1, S2 }, bucketUnits.Select(u => u.Text).ToArray());
        Assert.Equal(2, bucketViews.Count);
        var derivedView = Assert.Single(bucketViews, v => v.Derived);
        Assert.Equal(Full2, derivedView.Text);
        Assert.Equal(T1 + T2, derivedView.Translation);
        Assert.Equal(new[] { "u1", "u2" }, derivedView.Parts);

        var export = bucket.ExportEntries();
        Assert.Equal(2, export.Count(e => e.Type == "unit"));
        Assert.Equal(2, export.Count(e => e.Type == "view"));
        var derivedEntry = Assert.Single(export, e => e.Type == "view" && e.Derived);
        Assert.Equal(Full2, derivedEntry.Text);
        Assert.Equal(T1 + T2, derivedEntry.Translation);
        Assert.Equal(new[] { "u1", "u2" }, derivedEntry.Parts);

        // SQLite backs the Memory page; it mirrors canonical units only, so the growing derived
        // sentence never appears as an extra memory row. All rows point to the same project.
        var snapshot = h.Memory.Snapshot();
        Assert.Equal(2, snapshot.Count);
        Assert.DoesNotContain(snapshot, e => e.Source == Full2);
        var sqliteSources = snapshot.Select(e => e.Source).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(2, sqliteSources.Count);
        Assert.Contains(S1, sqliteSources);
        Assert.Contains(S2, sqliteSources);
        Assert.All(snapshot, e =>
        {
            Assert.Equal(ProjectId, e.ProjectId);
            Assert.Equal(From, e.SourceLanguage);
            Assert.Equal(To, e.TargetLanguage);
            Assert.False(e.Manual);
        });
        Assert.Equal(T1, snapshot.Single(e => e.Source == S1).Translation);
        Assert.Equal(T2, snapshot.Single(e => e.Source == S2).Translation);
    }

    [Fact]
    public async Task ThirdSentence_ContinuesFromSafeBoundary_SendsOnlyThirdDelta_WithThreeProviderCallsTotal()
    {
        using var h = CreateHarness();
        UseTranslations(h.Router, (S1, T1), (S2, T2), (S3, T3));

        await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { S1 });
        await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { Full2 });
        string[] third = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { Full3 });

        Assert.Equal(new[] { T1 + T2 + T3 }, third);
        Assert.Equal(3, h.Router.Calls);
        Assert.Equal(new[] { S1, S2, S3 },
            h.Router.Log.Select(c => ProjectMemoryText.NormalizeSource(c.Texts.Single())).ToArray());
        Assert.All(h.Router.Log, c => Assert.False(c.WithContext));

        var bucket = h.Manager.Open(ProjectId, From, To);
        Assert.NotNull(bucket);
        var view = bucket!.GetViews().Single(v => v.Text == Full3);
        Assert.True(view.Derived);
        Assert.Equal(new[] { "u1", "u2", "u3" }, view.Parts);
        Assert.Equal(T1 + T2 + T3, view.Translation);
        Assert.Equal(3, bucket.GetUnits().Count);

        var snapshot = h.Memory.Snapshot();
        Assert.Equal(3, snapshot.Count);
        Assert.DoesNotContain(snapshot, e => e.Source == Full3);
        Assert.DoesNotContain(snapshot, e => e.Source == Full2);

        // A repeated request for the longest sentence stays at three provider calls.
        string[] cached = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { Full3 });
        Assert.Equal(new[] { T1 + T2 + T3 }, cached);
        Assert.Equal(3, h.Router.Calls);
    }

    [Theory]
    [InlineData("你好", "你好吗？")]
    [InlineData("你好，", "你好，世界。")]
    public async Task UnsafePrefixBoundary_IsNotReused_WholeTextIsSentToProvider(string oldText, string extendedText)
    {
        using var h = CreateHarness();
        const string oldTranslation = "OLD";
        const string newTranslation = "NEW";
        h.Router.OnCall = call => Task.FromResult(call.Texts
            .Select(t => ProjectMemoryText.NormalizeSource(t) == oldText ? oldTranslation : newTranslation)
            .ToArray());

        string[] first = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { oldText });
        string[] second = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { extendedText });

        Assert.Equal(new[] { oldTranslation }, first);
        Assert.Equal(new[] { newTranslation }, second);
        Assert.Equal(2, h.Router.Calls);
        Assert.Equal(oldText, ProjectMemoryText.NormalizeSource(h.Router.Log[0].Texts.Single()));
        Assert.Equal(extendedText, ProjectMemoryText.NormalizeSource(h.Router.Log[1].Texts.Single()));
        // The suffix after the unsafe boundary must not have been the only thing sent.
        Assert.NotEqual(extendedText[oldText.Length..], h.Router.Log[1].Texts.Single());

        var views = h.Manager.Open(ProjectId, From, To)!.GetViews();
        Assert.Equal(2, views.Count);
        Assert.All(views, v => Assert.False(v.Derived));
    }

    [Fact]
    public async Task IncludePreviousContext_TogglesBetweenPlainDeltaAndContextualDelta()
    {
        using var h = CreateHarness();
        Assert.True(h.Settings.Value.UseIncrementalMemory);
        Assert.False(h.Settings.Value.IncludePreviousContext);

        UseTranslations(h.Router, (S1, T1), (S2, T2), (S3, T3));

        await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { S1 });
        await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { Full2 });

        // Default (IncludePreviousContext=false): plain TranslateAsync, no context, delta only.
        Assert.Equal(2, h.Router.Calls);
        Assert.All(h.Router.Log, call =>
        {
            Assert.False(call.WithContext);
            Assert.Null(call.Context);
        });
        Assert.Equal(S2, ProjectMemoryText.NormalizeSource(h.Router.Log[1].Texts.Single()));

        h.Settings.Value.IncludePreviousContext = true;
        h.Settings.Save();
        Assert.True(new SettingsStore(h.DataDir).Value.IncludePreviousContext);

        string[] result = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { Full3 });

        Assert.Equal(new[] { T1 + T2 + T3 }, result);
        Assert.Equal(3, h.Router.Calls);
        var contextual = h.Router.Log[2];
        Assert.True(contextual.WithContext);
        Assert.False(string.IsNullOrWhiteSpace(contextual.Context));
        string context = contextual.Context!;
        // The context carries the previous complete source and its composed translation.
        Assert.Contains(Full2, context);
        Assert.Contains(T1 + T2, context);
        Assert.Contains(S2, context);
        Assert.Contains(T2, context);
        // The provider still receives only the appended delta and returns only its translation.
        Assert.Equal(S3, ProjectMemoryText.NormalizeSource(contextual.Texts.Single()));

        var bucket = h.Manager.Open(ProjectId, From, To)!;
        var view = bucket.GetViews().Single(v => v.Text == Full3);
        Assert.Equal(T1 + T2 + T3, view.Translation);
        Assert.Equal(T3, bucket.GetUnits().Single(u => u.Text == S3).Translation);
    }

    [Fact]
    public async Task ConcurrentRequests_ForSameCompleteSource_ShareSingleProviderCall()
    {
        using var h = CreateHarness();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        h.Router.OnCall = async _ =>
        {
            entered.TrySetResult(true);
            await gate.Task.ConfigureAwait(false);
            return new[] { T1 };
        };

        Task<string[]> first = h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { S1 });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<string[]> second = h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { S1 });

        // The second call joins the shared in-flight Lazy synchronously before returning its Task;
        // a wrongly independent request would reach the recording router during the call above.
        Assert.Equal(1, h.Router.Calls);
        await Task.Delay(200);
        Assert.Equal(1, h.Router.Calls);
        Assert.False(second.IsCompleted);

        gate.TrySetResult(true);
        string[][] results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { T1 }, results[0]);
        Assert.Equal(new[] { T1 }, results[1]);
        Assert.Equal(1, h.Router.Calls);
        Assert.Equal(new[] { S1 }, h.Router.Log[0].Texts);

        // The single committed result also feeds subsequent cache hits without another call.
        string[] cached = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { S1 });
        Assert.Equal(new[] { T1 }, cached);
        Assert.Equal(1, h.Router.Calls);
    }

    [Fact]
    public async Task CancelledSoleCaller_ThenSharedTaskFails_NextRequestRetriesProviderAndSucceeds()
    {
        using var h = CreateHarness();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;

        h.Router.OnCall = async _ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                entered.TrySetResult(true);
                await gate.Task.ConfigureAwait(false);
                throw new TranslationProviderException(new ProviderError
                {
                    Code = ProviderErrorCodes.Timeout,
                    UserMessage = "simulated provider outage after the caller cancelled",
                    Retryable = true
                });
            }
            return new[] { T1 };
        };

        using var cts = new CancellationTokenSource();
        Task<string[]> cancelled = h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { S1 }, cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, InFlightCount(h.Coordinator));

        cts.Cancel();
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsNotType<TranslationProviderException>(ex);

        // The cancelled caller stopped waiting, but the shared provider call is still pending and
        // its in-flight Lazy must stay reachable until it actually settles.
        Assert.Equal(1, h.Router.Calls);
        Assert.Equal(1, InFlightCount(h.Coordinator));
        Assert.Equal(0, h.Memory.Count);

        // Release the gate so the shared task fails with a ProviderError. Nobody awaits it any
        // more; the coordinator's cleanup continuation is what removes the stale faulted Lazy.
        gate.TrySetResult(true);
        await WaitForInFlightToDrainAsync(h.Coordinator, TimeSpan.FromSeconds(5));

        // A failure must not be committed to translation memory either.
        Assert.Equal(0, h.Memory.Count);

        string[] retried = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { S1 });

        Assert.Equal(new[] { T1 }, retried);
        Assert.Equal(2, h.Router.Calls);
        Assert.Equal(new[] { S1 }, h.Router.Log[1].Texts);
        Assert.Equal(0, InFlightCount(h.Coordinator));
        Assert.Equal(1, h.Memory.Count);
        var bucket = h.Manager.Open(ProjectId, From, To)!;
        var unit = Assert.Single(bucket.GetUnits());
        Assert.Equal(S1, unit.Text);
        Assert.Equal(T1, unit.Translation);
        Assert.Single(bucket.GetViews());
    }

    [Fact]
    public async Task ReusedDeltaUnit_KeepsItsExistingTranslation_InCompositionAndSqliteMirror()
    {
        using var h = CreateHarness();
        const string priorDeltaTranslation = "There was Snow White.";
        const string differentProviderTranslation = "A DIFFERENT PROVIDER TRANSLATION.";

        // S2 was already a complete unit before it shows up as the delta of Full2.
        int call = 0;
        string[] providerReturns = { priorDeltaTranslation, T1, differentProviderTranslation };
        h.Router.OnCall = _ => Task.FromResult(new[] { providerReturns[call++] });

        string[] deltaFirst = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { S2 });
        string[] prefix = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { S1 });
        string[] composed = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { Full2 });

        Assert.Equal(new[] { priorDeltaTranslation }, deltaFirst);
        Assert.Equal(new[] { T1 }, prefix);
        // The provider is sent delta S2 but returns a different translation; the existing reused
        // unit translation must win in the composition.
        Assert.Equal(new[] { T1 + priorDeltaTranslation }, composed);
        Assert.Equal(3, h.Router.Calls);
        Assert.Equal(new[] { S2, S1, S2 },
            h.Router.Log.Select(c => ProjectMemoryText.NormalizeSource(c.Texts.Single())).ToArray());
        Assert.DoesNotContain(differentProviderTranslation, composed[0]);

        var bucket = h.Manager.Open(ProjectId, From, To)!;
        var deltaUnit = bucket.GetUnits().Single(u => u.Text == S2);
        Assert.Equal(priorDeltaTranslation, deltaUnit.Translation);
        var view = bucket.GetViews().Single(v => v.Text == Full2);
        Assert.True(view.Derived);
        // Prefix view P was translated second (u2); the reused delta unit is u1 and no new unit is added.
        Assert.Equal(new[] { "u2", "u1" }, view.Parts);
        Assert.Equal(T1 + priorDeltaTranslation, view.Translation);
        Assert.Equal(2, bucket.GetUnits().Count);

        // The SQLite mirror must match the unit/view that were actually composed, not this call's
        // losing provider response for the reused delta.
        var snapshot = h.Memory.Snapshot();
        Assert.Equal(2, snapshot.Count);
        Assert.DoesNotContain(snapshot, e => e.Source == Full2);
        var mirroredDelta = snapshot.Single(e => e.Source == S2);
        Assert.Equal(priorDeltaTranslation, mirroredDelta.Translation);
        Assert.NotEqual(differentProviderTranslation, mirroredDelta.Translation);
        Assert.Equal(deltaUnit.Translation, mirroredDelta.Translation);
        Assert.Equal(T1, snapshot.Single(e => e.Source == S1).Translation);
    }

    [Fact]
    public async Task LegacySqliteMemory_IsMigratedToPortableMemory_WithoutProviderCall_AndManualStaysManual()
    {
        using var h = CreateHarness();
        const string legacyAutoSource = "自动旧句。";
        const string legacyManualSource = "手工旧句。";
        const string legacyAutoTranslation = "OLD AUTO";
        const string legacyManualTranslation = "OLD MANUAL";

        h.Memory.RememberAuto(ProjectId, From, To, legacyAutoSource, legacyAutoTranslation, "legacy-provider", "legacy-model");
        h.Memory.RememberAuto(ProjectId, From, To, legacyManualSource, "temporary", "legacy-provider", "legacy-model");
        var manualEntry = h.Memory.Find(ProjectId, From, To, legacyManualSource)!;
        Assert.True(h.Memory.SaveManual(manualEntry.Id, legacyManualTranslation));

        // Empty map: any unexpected provider call throws.
        UseTranslations(h.Router);

        string[] auto = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { legacyAutoSource });
        string[] manual = await h.Coordinator.TranslateAsync(ProjectId, From, To, new[] { legacyManualSource });

        Assert.Equal(new[] { legacyAutoTranslation }, auto);
        Assert.Equal(new[] { legacyManualTranslation }, manual);
        Assert.Equal(0, h.Router.Calls);

        var bucket = h.Manager.Open(ProjectId, From, To)!;
        var autoUnit = bucket.GetUnits().Single(u => u.Text == legacyAutoSource);
        var manualUnit = bucket.GetUnits().Single(u => u.Text == legacyManualSource);
        Assert.Equal(legacyAutoTranslation, autoUnit.Translation);
        Assert.False(autoUnit.Manual);
        Assert.Equal("legacy-provider", autoUnit.Provider);
        Assert.Equal("legacy-model", autoUnit.Model);
        Assert.Equal(legacyManualTranslation, manualUnit.Translation);
        Assert.True(manualUnit.Manual);
        Assert.Equal("manual", manualUnit.Status);

        Assert.Equal(2, h.Memory.Snapshot().Count);
        Assert.True(File.Exists(MemoryFilePath(h.GameDir)));
    }

    // ------------------------------------------------------------------ helpers

    private sealed class Harness : IDisposable
    {
        public TempDir Temp { get; } = new();
        public string DataDir => Temp.Path;
        public string GameDir { get; }
        public SettingsStore Settings { get; }
        public TranslationStore Memory { get; }
        public GlossaryStore Glossary { get; }
        public InstallRegistry Installs { get; }
        public ProjectMemoryManager Manager { get; }
        public RecordingRouter Router { get; } = new();
        public TranslationCoordinator Coordinator { get; }

        public Harness()
        {
            GameDir = Temp.Sub("game");
            Settings = new SettingsStore(DataDir);
            Memory = new TranslationStore(DataDir);
            Glossary = new GlossaryStore(DataDir);
            Installs = new InstallRegistry(DataDir);
            Installs.AddOrReplace(new InstallRecord
            {
                GamePath = GameDir,
                ProjectId = ProjectId,
                RuntimePack = "test-pack",
                Backend = "test-backend",
                Architecture = "x64",
                InstalledAt = "2026-12-22T00:00:00.000Z",
                Files = new List<InstalledFile>()
            });
            Manager = new ProjectMemoryManager(Installs);
            Coordinator = new TranslationCoordinator(Settings, Memory, Glossary, Router, Manager);
        }

        public void Dispose() => Temp.Dispose();
    }

    private static Harness CreateHarness() => new();

    private static TranslationCoordinator RecreateCoordinator(string dataDir, RecordingRouter router)
    {
        var settings = new SettingsStore(dataDir);
        var memory = new TranslationStore(dataDir);
        var glossary = new GlossaryStore(dataDir);
        var installs = new InstallRegistry(dataDir);
        var manager = new ProjectMemoryManager(installs);
        return new TranslationCoordinator(settings, memory, glossary, router, manager);
    }

    private static string MemoryFilePath(string gameDir)
        => Path.Combine(ProjectMemoryLayout.MemoryDirectory(gameDir), From + "-to-" + To + ".jsonl");

    private static List<JsonElement> ReadMemoryLines(string path)
    {
        Assert.True(File.Exists(path), $"Expected JSONL memory file at {path}.");
        var lines = new List<JsonElement>();
        foreach (string line in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var document = JsonDocument.Parse(line);
            lines.Add(document.RootElement.Clone());
        }
        return lines;
    }

    private static string Str(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static string[] Parts(JsonElement element)
        => element.TryGetProperty("parts", out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(v => v.GetString() ?? "").ToArray()
            : Array.Empty<string>();

    // Cleanup of a cancelled sole caller's shared task runs in a continuation inside the
    // coordinator (nobody awaits that task). Reading the in-flight dictionary lets the test wait
    // deterministically for that cleanup before issuing the retry.
    private static int InFlightCount(TranslationCoordinator coordinator)
    {
        FieldInfo? field = typeof(TranslationCoordinator).GetField("_incrementalInFlight",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        object? store = field!.GetValue(coordinator);
        Assert.NotNull(store);
        PropertyInfo? count = store!.GetType().GetProperty("Count");
        Assert.NotNull(count);
        return Convert.ToInt32(count!.GetValue(store));
    }

    private static async Task WaitForInFlightToDrainAsync(TranslationCoordinator coordinator, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (InFlightCount(coordinator) > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.Equal(0, InFlightCount(coordinator));
    }

    private static void UseTranslations(RecordingRouter router, params (string Source, string Translation)[] entries)
    {
        var map = entries.ToDictionary(e => ProjectMemoryText.NormalizeSource(e.Source), e => e.Translation,
            StringComparer.Ordinal);
        router.OnCall = call => Task.FromResult(call.Texts
            .Select(text =>
            {
                string key = ProjectMemoryText.NormalizeSource(text);
                if (map.TryGetValue(key, out string? translation)) return translation;
                throw new InvalidOperationException("Unexpected provider input: " + text);
            })
            .ToArray());
    }

    private sealed record RouterCall(
        bool WithContext,
        string[] Texts,
        string? Context,
        string From,
        string To,
        ProviderProfile Profile);

    /// <summary>Records every router entry point; overrides both TranslateAsync and TranslateWithContextAsync.</summary>
    private sealed class RecordingRouter : ProviderRouter
    {
        private readonly object _sync = new();
        private readonly List<RouterCall> _log = new();
        private int _calls;

        public Func<RouterCall, Task<string[]>>? OnCall { get; set; }
        public int Calls => Volatile.Read(ref _calls);
        public RouterCall[] Log { get { lock (_sync) return _log.ToArray(); } }

        public override Task<string[]> TranslateAsync(ProviderProfile profile, string from, string to,
            IReadOnlyList<string> texts, CancellationToken ct, HttpMessageHandler? handler = null)
            => InvokeAsync(false, profile, from, to, texts, null);

        public override Task<string[]> TranslateWithContextAsync(ProviderProfile profile, string from, string to,
            IReadOnlyList<string> texts, string? context, CancellationToken ct, HttpMessageHandler? handler = null)
            => InvokeAsync(true, profile, from, to, texts, context);

        private Task<string[]> InvokeAsync(bool withContext, ProviderProfile profile, string from, string to,
            IReadOnlyList<string> texts, string? context)
        {
            var call = new RouterCall(withContext, texts.ToArray(), context, from, to, profile);
            lock (_sync) _log.Add(call);
            Interlocked.Increment(ref _calls);
            return OnCall != null
                ? OnCall(call)
                : Task.FromResult(call.Texts.Select(t => "译:" + t).ToArray());
        }
    }
}
