using System.Text.Json;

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

    [Theory]
    [InlineData("timeout", ProviderErrorCodes.Timeout, true)]
    [InlineData("network", ProviderErrorCodes.Network, true)]
    [InlineData("parse", ProviderErrorCodes.InvalidResponse, false)]
    public async Task RawProviderExceptions_FromRouter_AreNormalizedToProviderException(string kind, string expectedCode, bool expectedRetryable)
    {
        using var h = Create();
        h.Router.Handler = (_, _, _, _) => throw kind switch
        {
            "timeout" => new TaskCanceledException("simulated timeout"),
            "network" => new HttpRequestException("connection refused"),
            _ => new JsonException("bad json")
        };

        var ex = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            h.Coordinator.TranslateAsync("g1", "ja", "zh-CN", new[] { "元気？" }));

        Assert.Equal(expectedCode, ex.Code);
        Assert.Equal(expectedRetryable, ex.Retryable);
        Assert.Equal(0, h.Memory.Count);
        Assert.Equal(1, h.Router.Calls);
    }

    [Fact]
    public async Task UnexpectedRouterException_IsNotReclassifiedAsProviderFailure()
    {
        using var h = Create();
        h.Router.Handler = (_, _, _, _) => throw new InvalidOperationException("boom");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.Coordinator.TranslateAsync("g1", "ja", "zh-CN", new[] { "元気？" }));

        Assert.Equal("boom", ex.Message);
        Assert.Equal(0, h.Memory.Count);
    }

    [Fact]
    public async Task CallerCancellation_FromRouter_IsNotWrappedAsProviderFailure()
    {
        using var h = Create();
        using var cts = new CancellationTokenSource();
        h.Router.Handler = (_, _, _, _) => throw new OperationCanceledException("cancelled", cts.Token);
        cts.Cancel();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            h.Coordinator.TranslateAsync("g1", "ja", "zh-CN", new[] { "元気？" }, cts.Token));

        Assert.IsNotType<TranslationProviderException>(ex);
        Assert.Equal(0, h.Memory.Count);
    }

    [Fact]
    public async Task GlossaryDigitTerm_WithStructuralPlaceholder_RestoresIntact()
    {
        using var h = Create();
        h.Glossary.Add("0", "零", null, true, true);

        string[] result = await h.Coordinator.TranslateAsync("g10", "ja", "zh-CN", new[] { "HP {0}" });

        Assert.Equal(new[] { "译:HP {0}" }, result);
        Assert.DoesNotContain("零", h.Router.Log[0].Texts[0]);
        Assert.Equal("译:HP {0}", h.Memory.Find("g10", "ja", "zh-CN", "HP {0}")!.Translation);
    }

    [Fact]
    public async Task Coordinator_WithRealRouter_BoundsBatchFallback()
    {
        using var temp = new TempDir();
        var settings = new SettingsStore(temp.Path);
        var memory = new TranslationStore(temp.Path);
        var glossary = new GlossaryStore(temp.Path);
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            using var doc = JsonDocument.Parse(request.Body);
            string user = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            using var input = JsonDocument.Parse(user);
            return input.RootElement.GetArrayLength() > 1
                ? StubHttpMessageHandler.ChatResponse("[]")
                : StubHttpMessageHandler.ChatResponse("[\"逐条\"]");
        });
        var router = new HandlerRouter(handler);
        var coordinator = new TranslationCoordinator(settings, memory, glossary, router);
        string[] texts = Enumerable.Range(0, ProviderRouter.MaxSingleItemFallbacks + 2).Select(i => "文" + i).ToArray();

        var ex = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            coordinator.TranslateAsync("g1", "ja", "zh-CN", texts));

        Assert.Equal(ProviderErrorCodes.FallbackLimit, ex.Code);
        Assert.Equal(2, handler.Count);
        Assert.Equal(0, memory.Count);
    }

    private sealed class HandlerRouter : ProviderRouter
    {
        private readonly HttpMessageHandler _handler;
        public HandlerRouter(HttpMessageHandler handler) => _handler = handler;

        public override Task<string[]> TranslateAsync(ProviderProfile profile, string from, string to, IReadOnlyList<string> texts,
            CancellationToken ct, HttpMessageHandler? handler = null)
            => base.TranslateAsync(profile, from, to, texts, ct, _handler);
    }
}
