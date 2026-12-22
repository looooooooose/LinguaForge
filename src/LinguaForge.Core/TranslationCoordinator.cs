using System.Net.Sockets;
using System.Text.Json;

namespace LinguaForge;

public static class LanguageCodes
{
    public static string Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "auto";
        string c = code.Trim().Replace('_', '-');
        if (c.Equals("auto", StringComparison.OrdinalIgnoreCase)) return "auto";
        string low = c.ToLowerInvariant();
        if (low.StartsWith("zh-hans") || low.StartsWith("zh-cn") || low == "zh") return "zh-CN";
        if (low.StartsWith("zh-hant") || low.StartsWith("zh-tw") || low.StartsWith("zh-hk")) return "zh-TW";
        if (low.StartsWith("ja")) return "ja";
        if (low.StartsWith("ko")) return "ko";
        if (low.StartsWith("ru")) return "ru";
        if (low.StartsWith("en")) return "en";
        // Custom language tags remain untouched so callers can use tags their provider understands.
        return c;
    }
}

public sealed class TranslationCoordinator
{
    private readonly SettingsStore _settings;
    private readonly TranslationStore _memory;
    private readonly GlossaryStore _glossary;
    private readonly ProviderRouter _router;

    public TranslationCoordinator(SettingsStore settings, TranslationStore memory, GlossaryStore glossary, ProviderRouter? router = null)
    {
        _settings = settings;
        _memory = memory;
        _glossary = glossary;
        _router = router ?? new ProviderRouter();
    }

    public ProviderRouter Router => _router;

    /// <summary>
    /// Translate a batch for one game project. Successful automatic results are persisted in the
    /// translation memory. Existing automatic entries are reused; manual entries are never overwritten.
    /// </summary>
    public async Task<string[]> TranslateAsync(string projectId, string from, string to, string[] texts,
        CancellationToken ct = default, bool useCache = true)
    {
        if (texts == null || texts.Length == 0) return Array.Empty<string>();
        from = LanguageCodes.Normalize(from);
        to = LanguageCodes.Normalize(to);
        var results = new string[texts.Length];
        var missing = new List<int>();
        for (int i = 0; i < texts.Length; i++)
        {
            string source = texts[i] ?? "";
            if (!TextProtector.NeedsTranslation(source))
            {
                results[i] = source;
                continue;
            }
            var hit = useCache ? _memory.Find(projectId, from, to, source) : null;
            if (hit != null) results[i] = hit.Translation;
            else missing.Add(i);
        }
        if (missing.Count == 0) return results;

        var profile = _settings.Value.ActiveProvider ?? throw new TranslationProviderException(new ProviderError
        {
            Code = ProviderErrorCodes.InvalidConfig,
            UserMessage = "没有可用的翻译途径。请在“翻译途径”页添加并设为当前。",
            Retryable = false
        });
        var glossary = _glossary.Snapshot();
        var protectedInputs = missing.Select(i => TextProtector.Prepare(texts[i], glossary)).ToList();
        var sent = protectedInputs.Select(p => p.Text).ToArray();
        string[] translated;
        try
        {
            translated = await _router.TranslateAsync(profile, from, to, sent, ct);
        }
        catch (TranslationProviderException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Caller aborted: keep cancellation semantics instead of misreporting a provider timeout.
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or HttpRequestException
            or SocketException or IOException or JsonException)
        {
            // Custom routers/tests can surface raw timeout, network or parsing errors; normalize them at the
            // pipeline boundary so the bridge always maps provider failures to 502 (F-08).
            throw new TranslationProviderException(ProviderErrors.Classify(ex), ex);
        }
        if (translated.Length != missing.Count)
            throw new TranslationProviderException(new ProviderError
            {
                Code = ProviderErrorCodes.InvalidResponse,
                UserMessage = $"翻译服务返回 {translated.Length} 条译文，应为 {missing.Count} 条。",
                Retryable = false
            });

        for (int j = 0; j < missing.Count; j++)
        {
            int index = missing[j];
            string restored = protectedInputs[j].Restore(translated[j]);
            results[index] = restored;
            _memory.RememberAuto(projectId, from, to, texts[index], restored, profile.Name, profile.Model);
        }
        return results;
    }
}
