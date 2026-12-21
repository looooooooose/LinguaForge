namespace LinguaForge.Tests;

public sealed class TranslationCoordinatorTests
{
    private sealed record Harness(TempDir Temp, SettingsStore Settings, TranslationStore Memory, GlossaryStore Glossary, FakeRouter Router, TranslationCoordinator Coordinator) : IDisposable
    {
        public void Dispose() => Temp.Dispose();
    }

    private static Harness Create()
    {
        var temp = new TempDir();
        var settings = new SettingsStore(temp.Path);
        var memory = new TranslationStore(temp.Path);
        var glossary = new GlossaryStore(temp.Path);
        var router = new FakeRouter();
        var coordinator = new TranslationCoordinator(settings, memory, glossary, router);
        return new Harness(temp, settings, memory, glossary, router, coordinator);
    }

    [Fact]
    public async Task AutoTranslation_IsCachedAcrossFactoryCalls_AndManualEditWins()
    {
        using var h = Create();
        string[] first = await h.Coordinator.TranslateAsync("g1", "ja", "zh-CN", new[] { "こんにちは", "！？" });
        Assert.Equal(new[] { "译:こんにちは", "！？" }, first);
        Assert.Equal(1, h.Router.Calls);
        Assert.Equal(new[] { "こんにちは" }, h.Router.Log[0].Texts);
        Assert.Equal(1, h.Memory.Count);

        string[] second = await h.Coordinator.TranslateAsync("g1", "ja", "zh-CN", new[] { "こんにちは" });
        Assert.Equal(new[] { "译:こんにちは" }, second);
        Assert.Equal(1, h.Router.Calls);

        var entry = h.Memory.Find("g1", "ja", "zh-CN", "こんにちは")!;
        Assert.True(h.Memory.SaveManual(entry.Id, "你好"));
        string[] manual = await h.Coordinator.TranslateAsync("g1", "ja", "zh-CN", new[] { "こんにちは" });
        Assert.Equal(new[] { "你好" }, manual);
        Assert.Equal(1, h.Router.Calls);
        Assert.True(h.Memory.Find("g1", "ja", "zh-CN", "こんにちは")!.Manual);
    }

    [Fact]
    public async Task Glossary_IsMaskedBeforeProvider_AndRestoredAfterTranslation()
    {
        using var h = Create();
        h.Glossary.Add("こんにちは", "您好", null, true, true);
        string[] result = await h.Coordinator.TranslateAsync("g9", "ja", "zh-CN", new[] { "こんにちは" });
        Assert.Equal(new[] { "译:您好" }, result);
        Assert.Equal(1, h.Router.Calls);
        Assert.DoesNotContain("こんにちは", h.Router.Log[0].Texts[0]);
        var persisted = h.Memory.Find("g9", "ja", "zh-CN", "こんにちは");
        Assert.NotNull(persisted);
        Assert.Equal("译:您好", persisted!.Translation);
    }

    [Fact]
    public async Task LanguageTags_AreNormalized_AndProviderFailureIsNotCached()
    {
        using var h = Create();
        h.Router.Handler = (_, _, _, _) => throw new TranslationProviderException("simulated outage");
        await Assert.ThrowsAsync<TranslationProviderException>(() =>
            h.Coordinator.TranslateAsync("g1", "ja-JP", "zh-CN", new[] { "元気？" }));
        Assert.Equal(1, h.Router.Calls);
        Assert.Equal(0, h.Memory.Count);

        h.Router.Handler = null;
        string[] result = await h.Coordinator.TranslateAsync("g1", "ja-JP", "zh-CN", new[] { "元気？" });
        Assert.Equal(new[] { "译:元気？" }, result);
        Assert.Equal(2, h.Router.Calls);
        Assert.Equal("ja", h.Router.Log[1].From);
        Assert.Equal("zh-CN", h.Router.Log[1].To);
        Assert.NotNull(h.Memory.Find("g1", "ja", "zh-CN", "元気？"));
    }

    [Fact]
    public async Task WrongCount_OrLostPlaceholder_IsRejectedWithoutWritingMemory()
    {
        using var h = Create();
        h.Router.Handler = (_, _, _, _) => new[] { "只有一条" };
        await Assert.ThrowsAsync<TranslationProviderException>(() =>
            h.Coordinator.TranslateAsync("g1", "ja", "zh-CN", new[] { "一", "二" }));
        Assert.Equal(0, h.Memory.Count);

        h.Router.Handler = (_, _, _, _) => new[] { "占位符丢了" };
        h.Glossary.Add("魔法", "法术", null, true, true);
        await Assert.ThrowsAsync<TranslationProviderException>(() =>
            h.Coordinator.TranslateAsync("g1", "ja", "zh-CN", new[] { "魔法" }));
        Assert.Equal(0, h.Memory.Count);
    }
}
