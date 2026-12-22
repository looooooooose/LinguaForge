using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LinguaForge;

/// <summary>Loopback-only HTTP bridge consumed by the injected Unity plugin and by the OCR controller.</summary>
public sealed class LocalBridge : IAsyncDisposable
{
    public const string ProductVersion = "0.12.0";
    private readonly SettingsStore _settings;
    private readonly TranslationCoordinator _coordinator;
    private WebApplication? _app;
    public int Port { get; private set; }
    public bool IsRunning { get; private set; }
    private long _requestCount;
    public long RequestCount => Interlocked.Read(ref _requestCount);
    public string LastMessage { get; private set; } = "未启动";
    public DateTime LastActivityLocal { get; private set; }
    public bool IsKestrel => _app != null;

    public LocalBridge(SettingsStore settings, TranslationCoordinator coordinator)
    {
        _settings = settings;
        _coordinator = coordinator;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_app != null) return;
        Port = Math.Clamp(_settings.Value.Port, 1024, 65535);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),
            EnvironmentName = Environments.Production
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, Port));
        var app = builder.Build();
        app.MapGet("/api/health", () => Results.Json(new { ok = true, service = "LinguaForge", version = ProductVersion }));
        app.MapPost("/api/xunity/{projectId}/translate", HandleXunityAsync);
        // Official XUnity.AutoTranslator 5.6.4 ships CustomTranslate (GET, plain-text response), not the
        // older CustomTranslateV2 batch endpoint. The token is part of the localhost URL path.
        app.MapGet("/api/xunity/{projectId}/translate/v1/{token}", HandleXunityV1Async);
        await app.StartAsync(ct);
        _app = app;
        IsRunning = true;
        LastMessage = $"桥接已就绪：http://127.0.0.1:{Port}";
    }

    private async Task<IResult> HandleXunityAsync(HttpContext ctx, string projectId)
    {
        Interlocked.Increment(ref _requestCount);
        LastActivityLocal = DateTime.Now;
        try
        {
            if (string.IsNullOrWhiteSpace(projectId) || projectId.Length > 80)
                return Results.Json(new { error = "invalid projectId" }, statusCode: 400);
            XunityRequest? req;
            try { req = await JsonSerializer.DeserializeAsync<XunityRequest>(ctx.Request.Body, JsonFile.Options, ctx.RequestAborted); }
            catch (JsonException) { return Results.Json(new { error = "invalid JSON" }, statusCode: 400); }
            if (req == null || req.texts == null || req.texts.Length == 0 || req.texts.Length > 200)
                return Results.Json(new { error = "texts must contain 1..200 items" }, statusCode: 400);
            if (!TokenOk(ctx, req.token))
                return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            string from = string.IsNullOrWhiteSpace(req.from) ? _settings.Value.SourceLanguage : req.from!;
            string to = string.IsNullOrWhiteSpace(req.to) ? _settings.Value.TargetLanguage : req.to!;
            string[] translations = await _coordinator.TranslateAsync(projectId, from, to, req.texts, ctx.RequestAborted);
            LastMessage = $"刚刚翻译 {translations.Length} 条（{projectId}，{LanguageCodes.Normalize(from)} → {LanguageCodes.Normalize(to)}）";
            return Results.Json(new { data = new { translations } }, JsonFile.Options);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (Exception ex) when (IsProviderFailure(ex))
        {
            return ProviderFailureJson(ctx, ex);
        }
        catch (Exception ex)
        {
            LastMessage = "内部错误：" + Short(ex.Message, 220);
            return Results.Json(new { error = Short(ex.Message, 500) }, statusCode: 500);
        }
    }

    private bool TokenOk(HttpContext ctx, string? bodyToken)
    {
        string expected = _settings.Value.ApiToken;
        if (string.IsNullOrEmpty(expected)) return true;
        string? supplied = bodyToken;
        string auth = ctx.Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) supplied = auth[7..].Trim();
        return string.Equals(supplied, expected, StringComparison.Ordinal);
    }

    private async Task<IResult> HandleXunityV1Async(HttpContext ctx, string projectId, string token)
    {
        Interlocked.Increment(ref _requestCount);
        LastActivityLocal = DateTime.Now;
        try
        {
            if (!string.Equals(token, _settings.Value.ApiToken, StringComparison.Ordinal))
                return Results.Text("unauthorized", statusCode: 401);
            if (string.IsNullOrWhiteSpace(projectId) || projectId.Length > 80)
                return Results.Text("invalid projectId", statusCode: 400);
            string text = ctx.Request.Query["text"].ToString();
            if (string.IsNullOrWhiteSpace(text)) return Results.Text("missing text", statusCode: 400);
            if (text.Length > 8000) return Results.Text("text too long", statusCode: 413);
            string from = ctx.Request.Query["from"].ToString();
            string to = ctx.Request.Query["to"].ToString();
            if (from.Length == 0) from = _settings.Value.SourceLanguage;
            if (to.Length == 0) to = _settings.Value.TargetLanguage;
            string[] translated = await _coordinator.TranslateAsync(projectId, from, to, new[] { text }, ctx.RequestAborted);
            LastMessage = $"刚刚翻译 1 条（{projectId}，{LanguageCodes.Normalize(from)} → {LanguageCodes.Normalize(to)}，CustomTranslate v1）";
            return Results.Text(translated[0], "text/plain; charset=utf-8");
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (Exception ex) when (IsProviderFailure(ex))
        {
            return ProviderFailureText(ctx, ex);
        }
        catch (Exception ex)
        {
            LastMessage = "内部错误：" + Short(ex.Message, 220);
            return Results.Text("error: " + Short(ex.Message, 500), "text/plain; charset=utf-8", statusCode: 500);
        }
    }

    // Provider-boundary errors always map to 502 with a stable code. A client abort is handled earlier
    // (499), so an OperationCanceledException reaching here is a provider timeout, not a caller cancel.
    private static bool IsProviderFailure(Exception ex)
        => ex is TranslationProviderException or OperationCanceledException or TimeoutException
            or HttpRequestException or System.Text.Json.JsonException;

    private IResult ProviderFailureJson(HttpContext ctx, Exception ex)
    {
        ProviderError error = ProviderErrors.Classify(ex);
        LastMessage = "翻译失败：" + Short(error.UserMessage, 220);
        ctx.Response.Headers["X-Provider-Error-Code"] = error.Code;
        ctx.Response.Headers["X-Provider-Error-Retryable"] = error.Retryable ? "true" : "false";
        return Results.Json(new { error = error.UserMessage, code = error.Code, errorCode = error.Code, retryable = error.Retryable }, statusCode: 502);
    }

    private IResult ProviderFailureText(HttpContext ctx, Exception ex)
    {
        ProviderError error = ProviderErrors.Classify(ex);
        LastMessage = "翻译失败：" + Short(error.UserMessage, 220);
        ctx.Response.Headers["X-Provider-Error-Code"] = error.Code;
        ctx.Response.Headers["X-Provider-Error-Retryable"] = error.Retryable ? "true" : "false";
        return Results.Text("error: " + error.UserMessage + " [code=" + error.Code + "]", "text/plain; charset=utf-8", statusCode: 502);
    }

    private static string Short(string s, int max) => s.Length <= max ? s : s[..max];

    public async Task StopAsync()
    {
        if (_app == null) return;
        var app = _app;
        _app = null;
        IsRunning = false;
        try { await app.StopAsync(TimeSpan.FromSeconds(2)); } catch { }
        try { await app.DisposeAsync(); } catch { }
        LastMessage = "桥接已停止";
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
