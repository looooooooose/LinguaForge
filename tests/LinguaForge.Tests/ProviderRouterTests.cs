using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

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
}
