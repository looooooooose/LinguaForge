using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LinguaForge.Tests;

public sealed class LocalBridgeTests
{
    private static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static StringContent JsonBody(object value)
        => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    [Fact]
    public async Task XunityEndpoint_UsesTokenCacheManualEdit_AndHealthReturnsOk()
    {
        using var temp = new TempDir();
        var settings = new SettingsStore(temp.Path);
        settings.Value.Port = FreeLoopbackPort();
        settings.Save();
        var memory = new TranslationStore(temp.Path);
        var glossary = new GlossaryStore(temp.Path);
        var router = new FakeRouter { Handler = (_, _, _, texts) => texts.Select(t => "桥:" + t).ToArray() };
        var coordinator = new TranslationCoordinator(settings, memory, glossary, router);
        await using var bridge = new LocalBridge(settings, coordinator);
        await bridge.StartAsync();
        Assert.True(bridge.IsRunning);

        using var client = new HttpClient();
        string baseUrl = $"http://127.0.0.1:{settings.Value.Port}";
        string health = await client.GetStringAsync(baseUrl + "/api/health");
        Assert.Contains("\"ok\":true", health);

        string url = baseUrl + "/api/xunity/g1/translate";
        using (var bad = await client.PostAsync(url, JsonBody(new { from = "ja", to = "zh-CN", texts = new[] { "こんにちは" }, token = "wrong-token" })))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        }
        Assert.Equal(0, router.Calls);

        using (var malformed = await client.PostAsync(url, new StringContent("not json", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        }
        using (var empty = await client.PostAsync(url, JsonBody(new { from = "ja", to = "zh-CN", texts = Array.Empty<string>(), token = settings.Value.ApiToken })))
        {
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        }

        object validBody = new { from = "ja", to = "zh-CN", texts = new[] { "こんにちは", "！？" }, token = settings.Value.ApiToken };
        string[] translations = await ReadTranslationsAsync(await client.PostAsync(url, JsonBody(validBody)));
        Assert.Equal(new[] { "桥:こんにちは", "！？" }, translations);
        Assert.Equal(1, router.Calls);
        Assert.Equal(1, memory.Count);

        string[] cached = await ReadTranslationsAsync(await client.PostAsync(url, JsonBody(validBody)));
        Assert.Equal(translations, cached);
        Assert.Equal(1, router.Calls);

        var entry = memory.Find("g1", "ja", "zh-CN", "こんにちは")!;
        Assert.True(memory.SaveManual(entry.Id, "人工译文"));
        string[] manual = await ReadTranslationsAsync(await client.PostAsync(url, JsonBody(validBody)));
        Assert.Equal("人工译文", manual[0]);
        Assert.Equal(1, router.Calls);

        // Authorization: Bearer is the alternative to XUnity's StaticFields token.
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonBody(new { from = "ja", to = "zh-CN", texts = new[] { "こんにちは" } })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Value.ApiToken);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("人工译文", (await ReadTranslationsAsync(response))[0]);
    }

    private static async Task<string[]> ReadTranslationsAsync(HttpResponseMessage response)
    {
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {body}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("data").GetProperty("translations").EnumerateArray().Select(x => x.GetString()!).ToArray();
    }

    [Fact]
    public async Task XunityV1CustomTranslateGet_ReturnsRawUtf8Text_AndUsesPersistentCache()
    {
        using var temp = new TempDir();
        var settings = new SettingsStore(temp.Path);
        settings.Value.Port = FreeLoopbackPort();
        settings.Save();
        var memory = new TranslationStore(temp.Path);
        var glossary = new GlossaryStore(temp.Path);
        var router = new FakeRouter { Handler = (_, _, _, texts) => texts.Select(t => "原始:" + t).ToArray() };
        var coordinator = new TranslationCoordinator(settings, memory, glossary, router);
        await using var bridge = new LocalBridge(settings, coordinator);
        await bridge.StartAsync();
        using var client = new HttpClient();
        string baseUrl = $"http://127.0.0.1:{settings.Value.Port}/api/xunity/g7/translate/v1";
        string escaped = Uri.EscapeDataString("こんにちは 世界");
        using var wrong = await client.GetAsync($"{baseUrl}/wrong-token?from=ja&to=zh-CN&text={escaped}");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(0, router.Calls);

        using var response = await client.GetAsync($"{baseUrl}/{settings.Value.ApiToken}?from=ja&to=zh-CN&text={escaped}");
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        Assert.Equal("原始:こんにちは 世界", body);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(1, router.Calls);

        using var cached = await client.GetAsync($"{baseUrl}/{settings.Value.ApiToken}?from=ja&to=zh-CN&text={escaped}");
        Assert.Equal("原始:こんにちは 世界", await cached.Content.ReadAsStringAsync());
        Assert.Equal(1, router.Calls);
    }

    [Theory]
    [InlineData("timeout", ProviderErrorCodes.Timeout, true)]
    [InlineData("malformed", ProviderErrorCodes.InvalidResponse, false)]
    [InlineData("http400", ProviderErrorCodes.HttpError, false)]
    public async Task ProviderFailures_MapTo502WithStableCode_InsteadOf500(string kind, string expectedCode, bool expectedRetryable)
    {
        using var temp = new TempDir();
        var settings = new SettingsStore(temp.Path);
        settings.Value.Port = FreeLoopbackPort();
        settings.Save();
        var memory = new TranslationStore(temp.Path);
        var glossary = new GlossaryStore(temp.Path);
        using HttpMessageHandler handler = kind switch
        {
            "timeout" => new StubProviderHandler((_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("simulated timeout"))),
            "malformed" => new StubProviderHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{not-json", Encoding.UTF8, "application/json")
            })),
            _ => new StubProviderHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("bad request", Encoding.UTF8, "text/plain")
            }))
        };
        var coordinator = new TranslationCoordinator(settings, memory, glossary, new HandlerRouter(handler));
        await using var bridge = new LocalBridge(settings, coordinator);
        await bridge.StartAsync();
        using var client = new HttpClient();
        string url = $"http://127.0.0.1:{settings.Value.Port}/api/xunity/g1/translate";

        using var response = await client.PostAsync(url, JsonBody(new
        {
            from = "ja", to = "zh-CN", texts = new[] { "こんにちは" }, token = settings.Value.ApiToken
        }));
        string body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(expectedCode, doc.RootElement.GetProperty("code").GetString());
        Assert.Equal(expectedRetryable, doc.RootElement.GetProperty("retryable").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
        Assert.Equal(expectedCode, Assert.Single(response.Headers.GetValues("X-Provider-Error-Code")));
        Assert.Equal(0, memory.Count);
        Assert.Contains("翻译失败", bridge.LastMessage);
    }

    [Fact]
    public async Task XunityV1_ProviderFailure_Returns502PlainTextWithStableCode()
    {
        using var temp = new TempDir();
        var settings = new SettingsStore(temp.Path);
        settings.Value.Port = FreeLoopbackPort();
        settings.Save();
        var memory = new TranslationStore(temp.Path);
        var glossary = new GlossaryStore(temp.Path);
        using var handler = new StubProviderHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{not-json", Encoding.UTF8, "application/json")
        }));
        var coordinator = new TranslationCoordinator(settings, memory, glossary, new HandlerRouter(handler));
        await using var bridge = new LocalBridge(settings, coordinator);
        await bridge.StartAsync();
        using var client = new HttpClient();
        string escaped = Uri.EscapeDataString("こんにちは");
        string url = $"http://127.0.0.1:{settings.Value.Port}/api/xunity/g7/translate/v1/{settings.Value.ApiToken}?from=ja&to=zh-CN&text={escaped}";

        using var response = await client.GetAsync(url);
        string body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("error: ", body);
        Assert.Contains("code=invalid_response", body);
        Assert.Equal(ProviderErrorCodes.InvalidResponse, Assert.Single(response.Headers.GetValues("X-Provider-Error-Code")));
        Assert.Equal(0, memory.Count);
    }

    [Fact]
    public async Task CustomRouterTimeout_AlsoMapsTo502Timeout()
    {
        using var temp = new TempDir();
        var settings = new SettingsStore(temp.Path);
        settings.Value.Port = FreeLoopbackPort();
        settings.Save();
        var memory = new TranslationStore(temp.Path);
        var glossary = new GlossaryStore(temp.Path);
        var router = new FakeRouter { Handler = (_, _, _, _) => throw new TaskCanceledException("simulated timeout") };
        var coordinator = new TranslationCoordinator(settings, memory, glossary, router);
        await using var bridge = new LocalBridge(settings, coordinator);
        await bridge.StartAsync();
        using var client = new HttpClient();
        string url = $"http://127.0.0.1:{settings.Value.Port}/api/xunity/g1/translate";

        using var response = await client.PostAsync(url, JsonBody(new
        {
            from = "ja", to = "zh-CN", texts = new[] { "こんにちは" }, token = settings.Value.ApiToken
        }));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(ProviderErrorCodes.Timeout, doc.RootElement.GetProperty("code").GetString());
        Assert.True(doc.RootElement.GetProperty("retryable").GetBoolean());
        Assert.Equal(0, memory.Count);
    }

    [Fact]
    public async Task UnexpectedRouterException_StillReturns500InternalError()
    {
        using var temp = new TempDir();
        var settings = new SettingsStore(temp.Path);
        settings.Value.Port = FreeLoopbackPort();
        settings.Save();
        var memory = new TranslationStore(temp.Path);
        var glossary = new GlossaryStore(temp.Path);
        var router = new FakeRouter { Handler = (_, _, _, _) => throw new InvalidOperationException("boom") };
        var coordinator = new TranslationCoordinator(settings, memory, glossary, router);
        await using var bridge = new LocalBridge(settings, coordinator);
        await bridge.StartAsync();
        using var client = new HttpClient();
        string url = $"http://127.0.0.1:{settings.Value.Port}/api/xunity/g1/translate";

        using var response = await client.PostAsync(url, JsonBody(new
        {
            from = "ja", to = "zh-CN", texts = new[] { "こんにちは" }, token = settings.Value.ApiToken
        }));
        string body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("boom", body);
        Assert.Contains("内部错误", bridge.LastMessage);
    }

    private sealed class HandlerRouter : ProviderRouter
    {
        private readonly HttpMessageHandler _handler;
        public HandlerRouter(HttpMessageHandler handler) => _handler = handler;

        public override Task<string[]> TranslateAsync(ProviderProfile profile, string from, string to, IReadOnlyList<string> texts,
            CancellationToken ct, HttpMessageHandler? handler = null)
            => base.TranslateAsync(profile, from, to, texts, ct, _handler);
    }

    private sealed class StubProviderHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
        public StubProviderHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _responder(request, cancellationToken);
    }
}
