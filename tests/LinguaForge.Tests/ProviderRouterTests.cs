using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LinguaForge.Tests;

public sealed class ProviderRouterTests
{
    private static ProviderProfile OpenAi(string baseUrl = "http://127.0.0.1:1234/v1", string? key = null) => new()
    {
        Name = "test-openai", Kind = ProviderKinds.OpenAiCompatible, BaseUrl = baseUrl, Model = "qwen-test",
        TimeoutSeconds = 30, Temperature = 0.4, ApiKeyProtected = key == null ? "" : Security.Protect(key)
    };

    [Fact]
    public async Task OpenAi_Batch_PostsCompatibleRequest_AndParsesTranslations()
    {
        using var handler = new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.ChatResponse("你好", "世界"));
        var result = await new ProviderRouter().TranslateAsync(OpenAi(key: "sk-not-a-real-key"), "ja", "zh-CN",
            new[] { "こんにちは", "世界" }, CancellationToken.None, handler);

        Assert.Equal(new[] { "你好", "世界" }, result);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("http://127.0.0.1:1234/v1/chat/completions", request.Url);
        Assert.Equal("Bearer sk-not-a-real-key", request.Authorization);
        using var doc = JsonDocument.Parse(request.Body);
        Assert.Equal("qwen-test", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(0.4, doc.RootElement.GetProperty("temperature").GetDouble(), 3);
        Assert.False(doc.RootElement.GetProperty("stream").GetBoolean());
        var messages = doc.RootElement.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Contains("game localization", messages[0].GetProperty("content").GetString());
        using var input = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
        Assert.Equal(new[] { "こんにちは", "世界" }, input.RootElement.EnumerateArray().Select(x => x.GetString()).ToArray());
    }

    [Theory]
    [InlineData("http://127.0.0.1:11434/v1", "http://127.0.0.1:11434/v1/chat/completions")]
    [InlineData("http://127.0.0.1:11434/v1/", "http://127.0.0.1:11434/v1/chat/completions")]
    [InlineData("http://127.0.0.1:11434/v1/chat/completions", "http://127.0.0.1:11434/v1/chat/completions")]
    [InlineData("http://127.0.0.1:11434", "http://127.0.0.1:11434/v1/chat/completions")]
    public async Task OpenAi_NormalizesEndpoint(string input, string expected)
    {
        using var handler = new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.ChatResponse(new[] { "好" }));
        await new ProviderRouter().TranslateAsync(OpenAi(baseUrl: input), "ja", "zh-CN", new[] { "はい" },
            CancellationToken.None, handler);
        Assert.Equal(expected, Assert.Single(handler.Requests).Url);
    }

    [Fact]
    public async Task OpenAi_AcceptsMarkdownFence_AndRetriesAfterWrongArrayLength()
    {
        using var handler = new StubHttpMessageHandler((_, index) => index == 0
            ? StubHttpMessageHandler.ChatResponse("[\"只有一条\"]")
            : StubHttpMessageHandler.ChatResponse("```json\n[\"甲\",\"乙\"]\n```"));
        var result = await new ProviderRouter().TranslateAsync(OpenAi(), "ja", "zh-CN", new[] { "一", "二" },
            CancellationToken.None, handler);
        Assert.Equal(new[] { "甲", "乙" }, result);
        Assert.Equal(2, handler.Count);
    }

    [Fact]
    public async Task OpenAi_RetriesTransient429_ThenSucceeds()
    {
        using var handler = new StubHttpMessageHandler((_, index) => index == 0
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("busy") }
            : StubHttpMessageHandler.ChatResponse("[\"好\"]"));
        var result = await new ProviderRouter().TranslateAsync(OpenAi(), "ja", "zh-CN", new[] { "はい" },
            CancellationToken.None, handler);
        Assert.Equal(new[] { "好" }, result);
        Assert.Equal(2, handler.Count);
    }

    [Fact]
    public async Task OpenAi_FallsBackToSingleItemCalls_WhenBatchFormatCannotBeParsed()
    {
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            using var doc = JsonDocument.Parse(request.Body);
            string user = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            using var input = JsonDocument.Parse(user);
            return input.RootElement.GetArrayLength() > 1
                ? StubHttpMessageHandler.ChatResponse("not a JSON array")
                : StubHttpMessageHandler.ChatResponse("[\"逐条\"]");
        });
        var result = await new ProviderRouter().TranslateAsync(OpenAi(), "ja", "zh-CN", new[] { "一", "二" },
            CancellationToken.None, handler);
        Assert.Equal(new[] { "逐条", "逐条" }, result);
        Assert.Equal(4, handler.Count);
    }

    [Fact]
    public async Task OpenAi_BadRequest_ThrowsProviderException_WithoutLeakingKey()
    {
        const string key = "sk-not-a-real-key";
        using var handler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("{\"error\":\"bad request\"}", Encoding.UTF8, "application/json")
        });
        var ex = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            new ProviderRouter().TranslateAsync(OpenAi(key: key), "ja", "zh-CN", new[] { "はい" }, CancellationToken.None, handler));
        Assert.Contains("HTTP 400", ex.Message);
        Assert.DoesNotContain(key, ex.Message);
        Assert.Single(handler.Requests);
        Assert.Equal(ProviderErrorCodes.HttpError, ex.Code);
        Assert.Equal(400, ex.HttpStatus);
        Assert.False(ex.Retryable);
    }

    [Fact]
    public async Task LibreTranslate_PostsBatchAndParsesTranslatedText()
    {
        using var handler = new StubHttpMessageHandler((_, _) =>
            StubHttpMessageHandler.JsonResponse(new { translatedText = new[] { "甲", "乙" } }));
        var profile = new ProviderProfile
        {
            Name = "test-libre", Kind = ProviderKinds.LibreTranslate, BaseUrl = "http://127.0.0.1:5000/",
            TimeoutSeconds = 30, ApiKeyProtected = Security.Protect("libre-test-key")
        };
        var result = await new ProviderRouter().TranslateAsync(profile, "ja", "zh-CN", new[] { "一", "二" },
            CancellationToken.None, handler);
        Assert.Equal(new[] { "甲", "乙" }, result);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("http://127.0.0.1:5000/translate", request.Url);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal("ja", body.RootElement.GetProperty("source").GetString());
        Assert.Equal("zh-CN", body.RootElement.GetProperty("target").GetString());
        Assert.Equal("text", body.RootElement.GetProperty("format").GetString());
        Assert.Equal("libre-test-key", body.RootElement.GetProperty("api_key").GetString());
        Assert.Equal(new[] { "一", "二" }, body.RootElement.GetProperty("q").EnumerateArray().Select(x => x.GetString()).ToArray());
    }

    [Fact]
    public async Task OpenAi_TimeoutFromHandler_IsClassifiedAsRetryableProviderException()
    {
        using var handler = new StubHttpMessageHandler((_, _) => throw new TaskCanceledException("simulated timeout"));
        var ex = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            new ProviderRouter().TranslateAsync(OpenAi(), "ja", "zh-CN", new[] { "はい" }, CancellationToken.None, handler));

        Assert.Equal(ProviderErrorCodes.Timeout, ex.Code);
        Assert.True(ex.Retryable);
        Assert.IsType<TaskCanceledException>(ex.InnerException);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task OpenAi_RealRequestTimeout_IsWrappedAndHonorsProfileTimeout()
    {
        using var handler = new HangingHttpMessageHandler();
        var profile = OpenAi();
        profile.TimeoutSeconds = 5;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var running = Assert.ThrowsAsync<TranslationProviderException>(() =>
            new ProviderRouter().TranslateAsync(profile, "ja", "zh-CN", new[] { "はい" }, CancellationToken.None, handler));
        var ex = await running.WaitAsync(TimeSpan.FromSeconds(20));

        watch.Stop();
        Assert.Equal(ProviderErrorCodes.Timeout, ex.Code);
        Assert.True(ex.Retryable);
        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(3.5), $"timed out too early: {watch.Elapsed}");
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task OpenAi_MalformedResponse_IsClassifiedAsInvalidResponse()
    {
        using var handler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>gateway error page</html>", Encoding.UTF8, "text/html")
        });
        var ex = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            new ProviderRouter().TranslateAsync(OpenAi(), "ja", "zh-CN", new[] { "はい" }, CancellationToken.None, handler));

        Assert.Equal(ProviderErrorCodes.InvalidResponse, ex.Code);
        Assert.False(ex.Retryable);
        Assert.IsAssignableFrom<JsonException>(ex.InnerException);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task OpenAi_MissingChoices_IsClassifiedAsInvalidResponse()
    {
        using var handler = new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.JsonResponse(new { ok = true }));
        var ex = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            new ProviderRouter().TranslateAsync(OpenAi(), "ja", "zh-CN", new[] { "はい" }, CancellationToken.None, handler));

        Assert.Equal(ProviderErrorCodes.InvalidResponse, ex.Code);
        Assert.Contains("choices", ex.Message);
        Assert.False(ex.Retryable);
    }

    [Fact]
    public async Task OpenAi_SingleFallbackMalformedResponse_IsWrappedAsProviderException()
    {
        int singleCalls = 0;
        using var handler = new AsyncHttpMessageHandler(async (request, ct) =>
        {
            string body = await request.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            string user = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            using var input = JsonDocument.Parse(user);
            if (input.RootElement.GetArrayLength() > 1)
                return StubHttpMessageHandler.ChatResponse("[]"); // valid JSON, wrong array length -> single fallback
            Interlocked.Increment(ref singleCalls);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{not-json", Encoding.UTF8, "application/json")
            };
        });

        var ex = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            new ProviderRouter().TranslateAsync(OpenAi(), "ja", "zh-CN", new[] { "一", "二" }, CancellationToken.None, handler));

        Assert.Equal(ProviderErrorCodes.InvalidResponse, ex.Code);
        Assert.Equal(2, singleCalls);
        Assert.Equal(4, handler.Count); // two batch attempts + two single-item attempts
        Assert.False(ex.Retryable);
    }

    [Fact]
    public async Task OpenAi_NetworkFailure_IsRetriedThenClassifiedAsRetryableNetworkError()
    {
        using var handler = new StubHttpMessageHandler((_, _) => throw new HttpRequestException("connection refused"));
        var ex = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            new ProviderRouter().TranslateAsync(OpenAi(), "ja", "zh-CN", new[] { "はい" }, CancellationToken.None, handler));

        Assert.Equal(ProviderErrorCodes.Network, ex.Code);
        Assert.True(ex.Retryable);
        Assert.IsType<HttpRequestException>(ex.InnerException);
        Assert.Equal(3, handler.Count);
    }

    [Fact]
    public async Task OpenAi_ServerErrorAfterRetries_IsRetryableHttpError()
    {
        using var handler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("busy")
        });
        var ex = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            new ProviderRouter().TranslateAsync(OpenAi(), "ja", "zh-CN", new[] { "はい" }, CancellationToken.None, handler));

        Assert.Equal(ProviderErrorCodes.HttpError, ex.Code);
        Assert.Equal(503, ex.HttpStatus);
        Assert.True(ex.Retryable);
        Assert.Equal(3, handler.Count);
    }

    [Fact]
    public async Task CallerCancellation_PropagatesOperationCanceledException_NotProviderException()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        using var handler = new AsyncHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return StubHttpMessageHandler.ChatResponse("[\"好\"]");
        });

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ProviderRouter().TranslateAsync(OpenAi(), "ja", "zh-CN", new[] { "はい" }, cts.Token, handler));

        Assert.IsNotType<TranslationProviderException>(ex);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task OpenAi_LargeBatchFallback_IsBoundedAndFailsFast()
    {
        using var handler = new AsyncHttpMessageHandler(async (request, ct) =>
        {
            string body = await request.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            string user = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            using var input = JsonDocument.Parse(user);
            return input.RootElement.GetArrayLength() > 1
                ? StubHttpMessageHandler.ChatResponse("[]")
                : StubHttpMessageHandler.ChatResponse("[\"逐条\"]");
        });
        string[] texts = Enumerable.Range(0, ProviderRouter.MaxSingleItemFallbacks + 5).Select(i => "文" + i).ToArray();

        var ex = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            new ProviderRouter().TranslateAsync(OpenAi(), "ja", "zh-CN", texts, CancellationToken.None, handler));

        Assert.Equal(ProviderErrorCodes.FallbackLimit, ex.Code);
        Assert.False(ex.Retryable);
        Assert.Equal(2, handler.Count); // two batch attempts only, never N single-item calls
        Assert.True(handler.Count < texts.Length);
    }

    [Fact]
    public async Task OpenAi_BatchFallback_ReturnsAllItemsWithinBudget_WithBoundedConcurrency()
    {
        int inFlight = 0;
        int maxInFlight = 0;
        using var handler = new AsyncHttpMessageHandler(async (request, ct) =>
        {
            string body = await request.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            string user = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            using var input = JsonDocument.Parse(user);
            if (input.RootElement.GetArrayLength() > 1) return StubHttpMessageHandler.ChatResponse("[]");

            int current = Interlocked.Increment(ref inFlight);
            int observed = Volatile.Read(ref maxInFlight);
            while (current > observed && Interlocked.CompareExchange(ref maxInFlight, current, observed) != observed)
                observed = Volatile.Read(ref maxInFlight);
            try
            {
                await Task.Delay(30, ct);
                return StubHttpMessageHandler.ChatResponse("[\"逐条\"]");
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        });
        string[] texts = Enumerable.Range(0, ProviderRouter.MaxSingleItemFallbacks).Select(i => "文" + i).ToArray();

        string[] result = await new ProviderRouter().TranslateAsync(OpenAi(), "ja", "zh-CN", texts, CancellationToken.None, handler);

        Assert.Equal(texts.Length, result.Length);
        Assert.All(result, value => Assert.Equal("逐条", value));
        Assert.Equal(2 + texts.Length, handler.Count);
        Assert.Equal(ProviderRouter.MaxSingleItemConcurrency, maxInFlight);
    }

    [Fact]
    public async Task DefaultRouter_ReusesSharedHandler_AndPoolsKeepAliveConnection()
    {
        int port = FreeLoopbackPort();
        var remotePorts = new ConcurrentDictionary<int, byte>();
        string chatJson = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { role = "assistant", content = "[\"好\"]" } } }
        });
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),
            EnvironmentName = Environments.Production
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
        await using var app = builder.Build();
        app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
        {
            using (var reader = new StreamReader(ctx.Request.Body)) await reader.ReadToEndAsync();
            remotePorts.TryAdd(ctx.Connection.RemotePort, 0);
            return Results.Text(chatJson, "application/json");
        });
        await app.StartAsync();
        try
        {
            var profile = OpenAi(baseUrl: $"http://127.0.0.1:{port}/v1");

            // Two separate router instances must share the process-wide transport so the loopback
            // connection is pooled instead of being rebuilt (and closed) for every call.
            var first = await new ProviderRouter().TranslateAsync(profile, "ja", "zh-CN", new[] { "はい" }, CancellationToken.None);
            var second = await new ProviderRouter().TranslateAsync(profile, "ja", "zh-CN", new[] { "はい" }, CancellationToken.None);

            Assert.Equal(new[] { "好" }, first);
            Assert.Equal(new[] { "好" }, second);
            Assert.Single(remotePorts);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task InjectedHandler_IsNotDisposed_AndIsReusedAcrossCalls()
    {
        var handler = new AsyncHttpMessageHandler((_, _) => Task.FromResult(StubHttpMessageHandler.ChatResponse("[\"好\"]")));
        var router = new ProviderRouter();

        await router.TranslateAsync(OpenAi(), "ja", "zh-CN", new[] { "一" }, CancellationToken.None, handler);
        await router.TranslateAsync(OpenAi(), "ja", "zh-CN", new[] { "二" }, CancellationToken.None, handler);
        router.Dispose();

        Assert.Equal(2, handler.Count);
        Assert.False(handler.Disposed);
    }

    private static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class AsyncHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
        private int _count;

        public AsyncHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
            => _responder = responder;

        public int Count => Volatile.Read(ref _count);
        public bool Disposed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            return _responder(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class HangingHttpMessageHandler : HttpMessageHandler
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
