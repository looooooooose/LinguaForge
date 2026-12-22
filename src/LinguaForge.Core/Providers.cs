using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LinguaForge;

/// <summary>Stable provider error codes surfaced by the router and mapped by the local bridge (502).</summary>
public static class ProviderErrorCodes
{
    public const string InvalidConfig = "invalid_config";
    public const string Timeout = "timeout";
    public const string Network = "network";
    public const string HttpError = "http_error";
    public const string InvalidResponse = "invalid_response";
    public const string BatchFailed = "batch_failed";
    public const string FallbackLimit = "fallback_limit";
    public const string Unknown = "provider_error";
}

/// <summary>Classified provider failure. <see cref="Code"/> is stable; <see cref="UserMessage"/> is display text.</summary>
public sealed record ProviderError
{
    public string Code { get; init; } = ProviderErrorCodes.Unknown;
    public string UserMessage { get; init; } = "";
    public bool Retryable { get; init; }
    public int? HttpStatus { get; init; }
}

public sealed class TranslationProviderException : Exception
{
    public TranslationProviderException(string message) : this(message, null, ProviderErrorCodes.Unknown, false) { }
    public TranslationProviderException(string message, Exception? inner) : this(message, inner, ProviderErrorCodes.Unknown, false) { }

    public TranslationProviderException(ProviderError error, Exception? inner = null)
        : base((error ?? throw new ArgumentNullException(nameof(error))).UserMessage, inner)
    {
        Error = error!;
    }

    private TranslationProviderException(string message, Exception? inner, string code, bool retryable) : base(message, inner)
    {
        Error = new ProviderError { Code = code, UserMessage = message, Retryable = retryable };
    }

    public ProviderError Error { get; }
    public string Code => Error.Code;
    public string UserMessage => Error.UserMessage;
    public bool Retryable => Error.Retryable;
    public int? HttpStatus => Error.HttpStatus;
}

/// <summary>Maps arbitrary provider-boundary failures to a stable <see cref="ProviderError"/>.</summary>
public static class ProviderErrors
{
    public static ProviderError Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            TranslationProviderException provider => provider.Error,
            OperationCanceledException cancelled => new ProviderError
            {
                Code = ProviderErrorCodes.Timeout,
                UserMessage = string.IsNullOrWhiteSpace(cancelled.Message) ? "翻译服务请求超时。" : "翻译服务请求超时：" + cancelled.Message,
                Retryable = true
            },
            TimeoutException timeout => new ProviderError
            {
                Code = ProviderErrorCodes.Timeout,
                UserMessage = string.IsNullOrWhiteSpace(timeout.Message) ? "翻译服务请求超时。" : "翻译服务请求超时：" + timeout.Message,
                Retryable = true
            },
            HttpRequestException network => new ProviderError
            {
                Code = ProviderErrorCodes.Network,
                UserMessage = "无法连接翻译服务：" + network.Message,
                Retryable = true
            },
            SocketException socket => new ProviderError
            {
                Code = ProviderErrorCodes.Network,
                UserMessage = "无法连接翻译服务：" + socket.Message,
                Retryable = true
            },
            IOException io => new ProviderError
            {
                Code = ProviderErrorCodes.Network,
                UserMessage = "读取翻译服务响应失败：" + io.Message,
                Retryable = true
            },
            JsonException json => new ProviderError
            {
                Code = ProviderErrorCodes.InvalidResponse,
                UserMessage = "无法解析翻译服务响应：" + json.Message,
                Retryable = false
            },
            _ => new ProviderError { Code = ProviderErrorCodes.Unknown, UserMessage = exception.Message, Retryable = false }
        };
    }
}

/// <summary>
/// Long-lived HTTP transport for provider calls. The shared instance pools connections across all
/// <see cref="ProviderRouter"/> instances; per-call timeouts are applied with a linked token so the shared
/// client's timeout never has to change. Test-injected handlers get a cached, non-owning client as well.
/// </summary>
public sealed class ProviderHttpClientFactory : IDisposable
{
    private readonly HttpClient _sharedClient;
    private readonly ConditionalWeakTable<HttpMessageHandler, HttpClient> _injectedClients = new();
    private int _disposed;

    /// <summary>Process-wide transport shared by the default <see cref="ProviderRouter"/> constructor.</summary>
    public static ProviderHttpClientFactory Shared { get; } = new();

    public ProviderHttpClientFactory()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _sharedClient = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public HttpClient GetClient(HttpMessageHandler? handler)
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(ProviderHttpClientFactory));
        if (handler == null) return _sharedClient;
        return _injectedClients.GetValue(handler, static h => new HttpClient(h, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _sharedClient.Dispose();
    }
}

public static class ProviderKindsDisplay
{
    public static string ToDisplay(string kind) => kind == ProviderKinds.LibreTranslate ? "LibreTranslate（本地/自托管）" : "OpenAI 兼容 API / 本地 AI";
    public static string FromDisplay(string? value) => value != null && value.Contains("LibreTranslate", StringComparison.OrdinalIgnoreCase) ? ProviderKinds.LibreTranslate : ProviderKinds.OpenAiCompatible;
}

public class ProviderRouter : IDisposable
{
    /// <summary>Maximum number of single-item fallback requests after a batch reply cannot be parsed.</summary>
    public const int MaxSingleItemFallbacks = 8;

    /// <summary>Maximum number of single-item fallback requests in flight at once.</summary>
    public const int MaxSingleItemConcurrency = 4;

    private static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly ProviderHttpClientFactory _httpClients;
    private readonly bool _ownsHttpClients;

    public ProviderRouter() : this(ProviderHttpClientFactory.Shared, ownsHttpClients: false) { }

    public ProviderRouter(ProviderHttpClientFactory httpClients)
        : this(httpClients ?? throw new ArgumentNullException(nameof(httpClients)), ownsHttpClients: true) { }

    private ProviderRouter(ProviderHttpClientFactory httpClients, bool ownsHttpClients)
    {
        _httpClients = httpClients;
        _ownsHttpClients = ownsHttpClients;
    }

    public void Dispose()
    {
        if (_ownsHttpClients) _httpClients.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Translate texts directly with the selected provider (no translation-memory lookup).</summary>
    /// <remarks>
    /// All HTTP, timeout, network and response-parsing failures are normalized to
    /// <see cref="TranslationProviderException"/> with a stable <see cref="ProviderError.Code"/>.
    /// Cancellation requested by the caller is re-thrown as <see cref="OperationCanceledException"/>.
    /// </remarks>
    public virtual async Task<string[]> TranslateAsync(ProviderProfile profile, string from, string to, IReadOnlyList<string> texts,
        CancellationToken ct, HttpMessageHandler? handler = null)
        => await TranslateCoreAsync(profile, from, to, texts, context: null, ct, handler);

    /// <summary>
    /// Translate only new text while optionally giving the previous sentence as read-only context.
    /// The context is never included in the returned translation. LibreTranslate has no context
    /// parameter, so it falls back to a normal translation of the delta.
    /// </summary>
    public virtual Task<string[]> TranslateWithContextAsync(ProviderProfile profile, string from, string to, IReadOnlyList<string> texts,
        string? context, CancellationToken ct, HttpMessageHandler? handler = null)
        => TranslateCoreAsync(profile, from, to, texts, context, ct, handler);

    private async Task<string[]> TranslateCoreAsync(ProviderProfile profile, string from, string to, IReadOnlyList<string> texts,
        string? context, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        if (texts == null || texts.Count == 0) return Array.Empty<string>();
        ct.ThrowIfCancellationRequested();
        if (profile == null) throw Fail(ProviderErrorCodes.InvalidConfig, "没有可用的翻译途径。");
        if (string.IsNullOrWhiteSpace(profile.BaseUrl)) throw Fail(ProviderErrorCodes.InvalidConfig, "翻译途径没有填写 Base URL。");

        int timeoutSeconds = EffectiveTimeoutSeconds(profile);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        CancellationToken requestToken = timeoutCts.Token;
        try
        {
            return profile.Kind == ProviderKinds.LibreTranslate
                ? await LibreTranslateAsync(profile, from, to, texts, requestToken, ct, handler)
                : await OpenAiCompatibleAsync(profile, from, to, texts, requestToken, ct, handler, context);
        }
        catch (TranslationProviderException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller aborted: keep cancellation semantics for the bridge (499, no error state).
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw TimeoutError(timeoutSeconds, ex);
        }
        catch (TimeoutException ex)
        {
            throw TimeoutError(timeoutSeconds, ex);
        }
        catch (HttpRequestException ex) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("翻译请求已取消。", ex, ct);
        }
        catch (HttpRequestException ex)
        {
            throw Fail(ProviderErrorCodes.Network, "无法连接翻译服务：" + Short(ex.Message, 240), retryable: true, ex);
        }
        catch (SocketException ex)
        {
            throw Fail(ProviderErrorCodes.Network, "无法连接翻译服务：" + Short(ex.Message, 240), retryable: true, ex);
        }
        catch (IOException ex)
        {
            throw Fail(ProviderErrorCodes.Network, "读取翻译服务响应失败：" + Short(ex.Message, 240), retryable: true, ex);
        }
        catch (JsonException ex)
        {
            throw Fail(ProviderErrorCodes.InvalidResponse, "无法解析翻译服务响应：" + Short(ex.Message, 240), retryable: false, ex);
        }
        catch (UriFormatException ex)
        {
            throw Fail(ProviderErrorCodes.InvalidConfig, "翻译途径的 Base URL 格式无效：" + Short(ex.Message, 200), retryable: false, ex);
        }
        catch (Exception ex)
        {
            throw Fail(ProviderErrorCodes.Unknown, "翻译提供方调用失败：" + Short(ex.Message, 240), retryable: false, ex);
        }
    }

    private static int EffectiveTimeoutSeconds(ProviderProfile profile)
        => Math.Clamp(profile.TimeoutSeconds <= 0 ? 120 : profile.TimeoutSeconds, 5, 900);

    private static TranslationProviderException Fail(string code, string message, bool retryable = false, Exception? inner = null, int? httpStatus = null)
        => new(new ProviderError { Code = code, UserMessage = message, Retryable = retryable, HttpStatus = httpStatus }, inner);

    private static TranslationProviderException TimeoutError(int timeoutSeconds, Exception inner)
        => Fail(ProviderErrorCodes.Timeout, $"翻译服务请求超时（超过 {timeoutSeconds} 秒）。", retryable: true, inner);

    private static TranslationProviderException HttpStatusError(HttpStatusCode status, string responseText, string? secret, string label = "翻译服务")
    {
        int code = (int)status;
        bool retryable = code == 408 || code == 429 || code >= 500;
        string detail = Redact(Snippet(responseText, 300), secret);
        string message = string.IsNullOrWhiteSpace(detail)
            ? $"{label}返回 HTTP {code}。"
            : $"{label}返回 HTTP {code}：{detail}";
        return Fail(ProviderErrorCodes.HttpError, message, retryable, httpStatus: code);
    }

    private static string Redact(string text, string? secret)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(secret)) return text;
        return text.Replace(secret, "***", StringComparison.Ordinal);
    }

    private static string EndpointForOpenAi(string baseUrl)
    {
        string u = baseUrl.Trim().TrimEnd('/');
        if (u.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return u;
        if (u.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return u + "/chat/completions";
        return u + "/v1/chat/completions";
    }

    private static string LanguageName(string code)
    {
        string lower = code.ToLowerInvariant();
        if (lower.StartsWith("ja")) return "Japanese";
        if (lower.StartsWith("zh-tw") || lower.StartsWith("zh-hk")) return "Traditional Chinese";
        if (lower.StartsWith("zh")) return "Simplified Chinese";
        if (lower.StartsWith("en")) return "English";
        if (lower.StartsWith("ko")) return "Korean";
        if (lower.StartsWith("ru")) return "Russian";
        if (lower == "auto") return "the detected source language";
        return code;
    }

    private static string BuildSystemPrompt(string from, string to) =>
        $"You are a professional game localization engine. Translate every string in the input JSON array from {LanguageName(from)} to {LanguageName(to)}. " +
        "Write natural, concise dialogue or UI wording that sounds native to the target-language version of the game. " +
        "For short Japanese game-menu labels use their standard UI meanings: ロード/ロードゲーム means Load (not lord), セーブ means Save, セーブしてください means Please save your game (never 'please be safe'), 設定 means Settings, 終了 means Exit or Quit. " +
        "Return ONLY a valid JSON array of strings, with exactly the same number of items and the same order as the input. No markdown, no commentary, no object wrapper. " +
        "Preserve numbering, line breaks, punctuation style, rich-text tags and any protected tokens of the form ⟦N⟧ exactly; never translate or remove those tokens.";

    private static string BuildSystemPrompt(string from, string to, string? context)
    {
        string prompt = BuildSystemPrompt(from, to);
        if (string.IsNullOrWhiteSpace(context)) return prompt;
        return prompt + "\n\nINCREMENTAL TRANSLATION CONTEXT (READ-ONLY, DO NOT TRANSLATE OR REPEAT):\n" + context +
               "\nThe input array contains ONLY the newly appended text. Translate only that new text and return only its translation(s); " +
               "the previous translation is already on screen and must not be repeated.";
    }

    private async Task<string[]> OpenAiCompatibleAsync(ProviderProfile profile, string from, string to, IReadOnlyList<string> texts,
        CancellationToken requestToken, CancellationToken callerToken, HttpMessageHandler? handler, string? context = null)
    {
        if (string.IsNullOrWhiteSpace(profile.Model))
            throw Fail(ProviderErrorCodes.InvalidConfig, "OpenAI 兼容途径没有填写模型名。");

        HttpClient client = _httpClients.GetClient(handler);
        string endpoint = EndpointForOpenAi(profile.BaseUrl);
        string apiKey = Security.Unprotect(profile.ApiKeyProtected);
        string system = BuildSystemPrompt(from, to, context);
        var input = texts.ToArray();
        var request = new
        {
            model = profile.Model,
            messages = new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = JsonSerializer.Serialize(input, WireJson) }
            },
            temperature = Math.Clamp(profile.Temperature, 0.0, 2.0),
            stream = false
        };
        string? lastError = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            requestToken.ThrowIfCancellationRequested();
            string body = JsonSerializer.Serialize(request, WireJson);
            using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrEmpty(apiKey)) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using HttpResponseMessage response = await SendWithRetryAsync(client, message, requestToken, callerToken);
            string responseText = await response.Content.ReadAsStringAsync(requestToken);
            if (!response.IsSuccessStatusCode)
            {
                throw HttpStatusError(response.StatusCode, responseText, apiKey);
            }
            string content;
            try
            {
                using var doc = JsonDocument.Parse(responseText);
                if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                    throw Fail(ProviderErrorCodes.InvalidResponse, "OpenAI 兼容服务响应中没有 choices。");
                var messageEl = choices[0].GetProperty("message");
                content = ExtractContent(messageEl);
            }
            catch (Exception ex) when (ex is not TranslationProviderException and not OperationCanceledException)
            {
                throw Fail(ProviderErrorCodes.InvalidResponse, "无法解析 OpenAI 兼容服务响应：" + ex.Message, retryable: false, ex);
            }

            if (TryParseArray(content, input.Length, out var parsed))
            {
                if (parsed.All(v => !string.IsNullOrEmpty(v))) return parsed;
            }
            lastError = "模型没有返回所需长度的 JSON 字符串数组";
            if (attempt == 0)
            {
                system += $" Previous output was not acceptable ({lastError}). Return strictly a JSON array of exactly {input.Length} strings, nothing else.";
                request = new
                {
                    model = profile.Model,
                    messages = new object[]
                    {
                        new { role = "system", content = system },
                        new { role = "user", content = JsonSerializer.Serialize(input, WireJson) }
                    },
                    temperature = Math.Clamp(profile.Temperature, 0.0, 2.0),
                    stream = false
                };
            }
        }
        // Some local models do not follow array-output instructions reliably. Fall back to one item at a
        // time, but only within a bounded budget so a misbehaving model cannot cause N unbounded requests.
        if (input.Length > 1)
        {
            if (input.Length > MaxSingleItemFallbacks)
            {
                throw Fail(ProviderErrorCodes.FallbackLimit,
                    $"模型没有返回可解析的批量译文，且本批 {input.Length} 条超过逐条回退上限 {MaxSingleItemFallbacks} 条。请减少单次翻译条数后重试。");
            }
            return await TranslateSinglesBoundedAsync(profile, from, to, input, client, requestToken, callerToken);
        }
        throw Fail(ProviderErrorCodes.BatchFailed, $"无法让模型返回可解析的译文数组：{lastError}");
    }

    private async Task<string[]> TranslateSinglesBoundedAsync(ProviderProfile profile, string from, string to, string[] input,
        HttpClient client, CancellationToken requestToken, CancellationToken callerToken)
    {
        var results = new string[input.Length];
        int concurrency = Math.Min(MaxSingleItemConcurrency, input.Length);
        for (int offset = 0; offset < input.Length; offset += concurrency)
        {
            int count = Math.Min(concurrency, input.Length - offset);
            if (count == 1)
            {
                results[offset] = await OpenAiSingleAsync(profile, from, to, input[offset], client, requestToken, callerToken);
                continue;
            }
            var tasks = new Task<string>[count];
            for (int i = 0; i < count; i++)
            {
                int index = offset + i;
                tasks[i] = OpenAiSingleAsync(profile, from, to, input[index], client, requestToken, callerToken);
            }
            string[] chunk = await Task.WhenAll(tasks);
            Array.Copy(chunk, 0, results, offset, count);
        }
        return results;
    }

    private async Task<string> OpenAiSingleAsync(ProviderProfile profile, string from, string to, string text,
        HttpClient client, CancellationToken requestToken, CancellationToken callerToken)
    {
        string apiKey = Security.Unprotect(profile.ApiKeyProtected);
        var request = new
        {
            model = profile.Model,
            messages = new object[]
            {
                new { role = "system", content = BuildSystemPrompt(from, to) + " For this request the input is one plain string; return a JSON array containing one translated string." },
                new { role = "user", content = JsonSerializer.Serialize(new[] { text }, WireJson) }
            },
            temperature = Math.Clamp(profile.Temperature, 0.0, 2.0),
            stream = false
        };
        using var message = new HttpRequestMessage(HttpMethod.Post, EndpointForOpenAi(profile.BaseUrl))
        {
            Content = new StringContent(JsonSerializer.Serialize(request, WireJson), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(apiKey)) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using HttpResponseMessage response = await SendWithRetryAsync(client, message, requestToken, callerToken);
        string responseText = await response.Content.ReadAsStringAsync(requestToken);
        if (!response.IsSuccessStatusCode)
        {
            throw HttpStatusError(response.StatusCode, responseText, apiKey);
        }

        string content;
        try
        {
            using var doc = JsonDocument.Parse(responseText);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                throw Fail(ProviderErrorCodes.InvalidResponse, "OpenAI 兼容服务响应中没有 choices。");
            content = ExtractContent(choices[0].GetProperty("message"));
        }
        catch (Exception ex) when (ex is not TranslationProviderException and not OperationCanceledException)
        {
            throw Fail(ProviderErrorCodes.InvalidResponse, "无法解析 OpenAI 兼容服务响应：" + ex.Message, retryable: false, ex);
        }

        if (TryParseArray(content, 1, out var arr)) return arr[0];
        string trimmed = content.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            try { trimmed = JsonSerializer.Deserialize<string>(trimmed) ?? trimmed; } catch { }
        }
        if (trimmed.Length == 0 || trimmed.StartsWith('[') || trimmed.StartsWith('{'))
            throw Fail(ProviderErrorCodes.InvalidResponse, "模型返回了无法解析的译文格式。");
        return trimmed;
    }

    private static string ExtractContent(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind == JsonValueKind.Null) return "";
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
        if (content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String) sb.Append(text.GetString());
                else if (part.ValueKind == JsonValueKind.String) sb.Append(part.GetString());
            }
            return sb.ToString();
        }
        return content.ToString();
    }

    internal static bool TryParseArray(string content, int expectedCount, out string[] parsed)
    {
        parsed = Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(content)) return false;
        string t = content.Trim();
        // Remove a Markdown fence if a model insists on wrapping its JSON.
        t = Regex.Replace(t, @"^```(?:json)?\s*", "", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"\s*```\s*$", "");
        int start = t.IndexOf('[');
        int end = t.LastIndexOf(']');
        if (start < 0 || end <= start) return false;
        try
        {
            using var doc = JsonDocument.Parse(t[start..(end + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return false;
            var arr = doc.RootElement.EnumerateArray().ToArray();
            if (arr.Length != expectedCount || arr.Any(v => v.ValueKind != JsonValueKind.String)) return false;
            parsed = arr.Select(v => v.GetString() ?? "").ToArray();
            return true;
        }
        catch (JsonException) { return false; }
    }

    private async Task<string[]> LibreTranslateAsync(ProviderProfile profile, string from, string to, IReadOnlyList<string> texts,
        CancellationToken requestToken, CancellationToken callerToken, HttpMessageHandler? handler)
    {
        HttpClient client = _httpClients.GetClient(handler);
        string endpoint = profile.BaseUrl.Trim().TrimEnd('/') + "/translate";
        string key = Security.Unprotect(profile.ApiKeyProtected);
        var payload = new Dictionary<string, object?> { ["q"] = texts.ToArray(), ["source"] = from, ["target"] = to, ["format"] = "text" };
        if (!string.IsNullOrEmpty(key)) payload["api_key"] = key;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            requestToken.ThrowIfCancellationRequested();
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, WireJson), Encoding.UTF8, "application/json")
            };
            using var response = await SendWithRetryAsync(client, req, requestToken, callerToken);
            string responseText = await response.Content.ReadAsStringAsync(requestToken);
            if (!response.IsSuccessStatusCode) throw HttpStatusError(response.StatusCode, responseText, key, "LibreTranslate ");
            try
            {
                using var doc = JsonDocument.Parse(responseText);
                if (!doc.RootElement.TryGetProperty("translatedText", out var translated))
                    throw Fail(ProviderErrorCodes.InvalidResponse, "LibreTranslate 响应缺少 translatedText。");
                string[] arr;
                if (translated.ValueKind == JsonValueKind.String && texts.Count == 1) arr = new[] { translated.GetString() ?? "" };
                else if (translated.ValueKind == JsonValueKind.Array) arr = translated.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
                else throw Fail(ProviderErrorCodes.InvalidResponse, "LibreTranslate translatedText 格式不符合预期。");
                if (arr.Length == texts.Count && arr.All(x => !string.IsNullOrEmpty(x))) return arr;
            }
            catch (Exception ex) when (ex is not TranslationProviderException and not OperationCanceledException)
            {
                throw Fail(ProviderErrorCodes.InvalidResponse, "无法解析 LibreTranslate 响应：" + ex.Message, retryable: false, ex);
            }
        }
        throw Fail(ProviderErrorCodes.InvalidResponse, "LibreTranslate 没有返回完整的译文数组。");
    }

    private static async Task<HttpResponseMessage> SendWithRetryAsync(HttpClient client, HttpRequestMessage original, CancellationToken requestToken, CancellationToken callerToken)
    {
        const int maxAttempts = 3;
        // Recreate the request for each retry because HttpRequestMessage cannot be sent twice.
        for (int attempt = 0; ; attempt++)
        {
            requestToken.ThrowIfCancellationRequested();
            HttpRequestMessage request = attempt == 0 ? original : await CloneRequestAsync(original, requestToken);
            try
            {
                HttpResponseMessage response;
                try
                {
                    response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestToken);
                }
                catch (HttpRequestException) when (attempt < maxAttempts - 1 && !callerToken.IsCancellationRequested)
                {
                    await Task.Delay(400 * (attempt + 1), requestToken);
                    continue;
                }
                if (((int)response.StatusCode == 429 || (int)response.StatusCode >= 500) && attempt < maxAttempts - 1)
                {
                    response.Dispose();
                    await Task.Delay(500 * (attempt + 1), requestToken);
                    continue;
                }
                return response;
            }
            finally
            {
                // Clones are owned here; the original is owned (and disposed) by the calling provider method.
                if (!ReferenceEquals(request, original)) request.Dispose();
            }
        }
    }

    private static async Task<HttpRequestMessage> CloneRequestAsync(HttpRequestMessage original, CancellationToken ct)
    {
        var clone = new HttpRequestMessage(original.Method, original.RequestUri);
        foreach (var header in original.Headers) clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        if (original.Content != null)
        {
            byte[] bytes = await original.Content.ReadAsByteArrayAsync(ct);
            clone.Content = new ByteArrayContent(bytes);
            foreach (var header in original.Content.Headers) clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        return clone;
    }

    private static string Snippet(string text, int max) => text.Length <= max ? text : text[..max];

    private static string Short(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text[..max];
    }
}
