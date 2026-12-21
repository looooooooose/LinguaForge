using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace LinguaForge.Tests;

internal sealed class TempDir : IDisposable
{
    public string Path { get; }

    public TempDir()
    {
        Path = System.IO.Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Sub(string relative)
    {
        string path = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch { }
    }
}

internal sealed record ProviderCall(ProviderProfile Profile, string From, string To, string[] Texts);

internal sealed class FakeRouter : ProviderRouter
{
    public int Calls { get; private set; }
    public List<ProviderCall> Log { get; } = new();
    public Func<ProviderProfile, string, string, string[], string[]>? Handler { get; set; }

    public override Task<string[]> TranslateAsync(ProviderProfile profile, string from, string to, IReadOnlyList<string> texts,
        CancellationToken ct, HttpMessageHandler? handler = null)
    {
        Calls++;
        var copy = texts.ToArray();
        Log.Add(new ProviderCall(profile, from, to, copy));
        if (Handler != null) return Task.FromResult(Handler(profile, from, to, copy));
        return Task.FromResult(copy.Select(t => "译:" + t).ToArray());
    }
}

internal sealed record CapturedHttpRequest(string Method, string Url, string? Authorization, string Body);

internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<CapturedHttpRequest, int, HttpResponseMessage> _responder;
    private int _count;
    public List<CapturedHttpRequest> Requests { get; } = new();
    public int Count => _count;

    public StubHttpMessageHandler(Func<CapturedHttpRequest, int, HttpResponseMessage> responder) => _responder = responder;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var captured = new CapturedHttpRequest(request.Method.Method, request.RequestUri!.ToString(),
            request.Headers.Authorization?.ToString(), body);
        Requests.Add(captured);
        int index = _count++;
        return _responder(captured, index);
    }

    public static HttpResponseMessage JsonResponse(object value, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage ChatResponse(string content, HttpStatusCode status = HttpStatusCode.OK)
        => JsonResponse(new { choices = new[] { new { message = new { role = "assistant", content } } } }, status);

    public static HttpResponseMessage ChatResponse(params string[] translated)
        => ChatResponse(JsonSerializer.Serialize(translated));
}
