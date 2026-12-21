using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LinguaForge;

public sealed class TranslationProviderException : Exception
{
    public TranslationProviderException(string message) : base(message) { }
    public TranslationProviderException(string message, Exception inner) : base(message, inner) { }
}

public static class ProviderKindsDisplay
{
    public static string ToDisplay(string kind) => kind == ProviderKinds.LibreTranslate ? "LibreTranslate（本地/自托管）" : "OpenAI 兼容 API / 本地 AI";
    public static string FromDisplay(string? value) => value != null && value.Contains("LibreTranslate", StringComparison.OrdinalIgnoreCase) ? ProviderKinds.LibreTranslate : ProviderKinds.OpenAiCompatible;
}

public class ProviderRouter
{
    private static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Translate texts directly with the selected provider (no translation-memory lookup).</summary>
    public virtual async Task<string[]> TranslateAsync(ProviderProfile profile, string from, string to, IReadOnlyList<string> texts,
        CancellationToken ct, HttpMessageHandler? handler = null)
    {
        if (texts.Count == 0) return Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(profile.BaseUrl)) throw new TranslationProviderException("翻译途径没有填写 Base URL。");
        return profile.Kind == ProviderKinds.LibreTranslate
            ? await LibreTranslateAsync(profile, from, to, texts, ct, handler)
            : await OpenAiCompatibleAsync(profile, from, to, texts, ct, handler);
    }

    private static HttpClient MakeClient(ProviderProfile profile, HttpMessageHandler? handler)
    {
        var client = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(Math.Clamp(profile.TimeoutSeconds <= 0 ? 120 : profile.TimeoutSeconds, 5, 900));
        return client;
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

    private async Task<string[]> OpenAiCompatibleAsync(ProviderProfile profile, string from, string to, IReadOnlyList<string> texts,
        CancellationToken ct, HttpMessageHandler? handler)
    {
        if (string.IsNullOrWhiteSpace(profile.Model)) throw new TranslationProviderException("OpenAI 兼容途径没有填写模型名。");
        using var client = MakeClient(profile, handler);
        string endpoint = EndpointForOpenAi(profile.BaseUrl);
        string apiKey = Security.Unprotect(profile.ApiKeyProtected);
        string system = BuildSystemPrompt(from, to);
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
            ct.ThrowIfCancellationRequested();
            string body = JsonSerializer.Serialize(request, WireJson);
            using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrEmpty(apiKey)) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using HttpResponseMessage response = await SendWithRetryAsync(client, message, ct);
            string responseText = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new TranslationProviderException($"翻译服务返回 HTTP {(int)response.StatusCode}：{Snippet(responseText, 500)}");
            }
            string content;
            try
            {
                using var doc = JsonDocument.Parse(responseText);
                if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                    throw new TranslationProviderException("OpenAI 兼容服务响应中没有 choices。");
                var messageEl = choices[0].GetProperty("message");
                content = ExtractContent(messageEl);
            }
            catch (Exception ex) when (ex is not TranslationProviderException and not OperationCanceledException)
            {
                throw new TranslationProviderException("无法解析 OpenAI 兼容服务响应：" + ex.Message, ex);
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
        // Some local models do not follow array-output instructions reliably. Fall back to one item at a time.
        if (input.Length > 1)
        {
            var singles = new List<string>();
            for (int i = 0; i < input.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                singles.Add(await OpenAiSingleAsync(profile, from, to, input[i], ct, handler));
            }
            return singles.ToArray();
        }
        throw new TranslationProviderException($"无法让模型返回可解析的译文数组：{lastError}");
    }

    private async Task<string> OpenAiSingleAsync(ProviderProfile profile, string from, string to, string text, CancellationToken ct, HttpMessageHandler? handler)
    {
        using var client = MakeClient(profile, handler);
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
        using var response = await SendWithRetryAsync(client, message, ct);
        string responseText = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode) throw new TranslationProviderException($"翻译服务返回 HTTP {(int)response.StatusCode}：{Snippet(responseText, 300)}");
        using var doc = JsonDocument.Parse(responseText);
        string content = ExtractContent(doc.RootElement.GetProperty("choices")[0].GetProperty("message"));
        if (TryParseArray(content, 1, out var arr)) return arr[0];
        string trimmed = content.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            try { trimmed = JsonSerializer.Deserialize<string>(trimmed) ?? trimmed; } catch { }
        }
        if (trimmed.Length == 0 || trimmed.StartsWith('[') || trimmed.StartsWith('{')) throw new TranslationProviderException("模型返回了无法解析的译文格式。");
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
        CancellationToken ct, HttpMessageHandler? handler)
    {
        using var client = MakeClient(profile, handler);
        string endpoint = profile.BaseUrl.Trim().TrimEnd('/') + "/translate";
        string key = Security.Unprotect(profile.ApiKeyProtected);
        var payload = new Dictionary<string, object?> { ["q"] = texts.ToArray(), ["source"] = from, ["target"] = to, ["format"] = "text" };
        if (!string.IsNullOrEmpty(key)) payload["api_key"] = key;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, WireJson), Encoding.UTF8, "application/json")
            };
            using var response = await SendWithRetryAsync(client, req, ct);
            string responseText = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) throw new TranslationProviderException($"LibreTranslate 返回 HTTP {(int)response.StatusCode}：{Snippet(responseText, 300)}");
            try
            {
                using var doc = JsonDocument.Parse(responseText);
                if (!doc.RootElement.TryGetProperty("translatedText", out var translated)) throw new TranslationProviderException("LibreTranslate 响应缺少 translatedText。");
                string[] arr;
                if (translated.ValueKind == JsonValueKind.String && texts.Count == 1) arr = new[] { translated.GetString() ?? "" };
                else if (translated.ValueKind == JsonValueKind.Array) arr = translated.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
                else throw new TranslationProviderException("LibreTranslate translatedText 格式不符合预期。");
                if (arr.Length == texts.Count && arr.All(x => !string.IsNullOrEmpty(x))) return arr;
            }
            catch (JsonException ex) { throw new TranslationProviderException("无法解析 LibreTranslate 响应：" + ex.Message, ex); }
        }
        throw new TranslationProviderException("LibreTranslate 没有返回完整的译文数组。");
    }

    private static async Task<HttpResponseMessage> SendWithRetryAsync(HttpClient client, HttpRequestMessage original, CancellationToken ct)
    {
        // Recreate the request for each retry because HttpRequestMessage cannot be sent twice.
        for (int attempt = 0; ; attempt++)
        {
            HttpRequestMessage request = attempt == 0 ? original : await CloneRequestAsync(original, ct);
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException) when (attempt < 2)
            {
                await Task.Delay(400 * (attempt + 1), ct);
                continue;
            }
            if (((int)response.StatusCode == 429 || (int)response.StatusCode >= 500) && attempt < 2)
            {
                response.Dispose();
                await Task.Delay(500 * (attempt + 1), ct);
                continue;
            }
            return response;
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
}
