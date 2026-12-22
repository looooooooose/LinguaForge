using System.Net.Sockets;
using System.Collections.Concurrent;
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
    private readonly ProjectMemoryManager? _projectMemory;
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _incrementalInFlight = new(StringComparer.Ordinal);
    private readonly HashSet<string> _legacyMemoryImported = new(StringComparer.OrdinalIgnoreCase);

    public TranslationCoordinator(SettingsStore settings, TranslationStore memory, GlossaryStore glossary, ProviderRouter? router = null,
        ProjectMemoryManager? projectMemory = null)
    {
        _settings = settings;
        _memory = memory;
        _glossary = glossary;
        _router = router ?? new ProviderRouter();
        _projectMemory = projectMemory;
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
        if (useCache && _projectMemory != null && _settings.Value.UseIncrementalMemory && _settings.Value.ActiveProvider != null)
        {
            ProjectMemoryBucket? bucket = null;
            try { bucket = _projectMemory.Open(projectId, from, to); } catch { /* unwritable game dir falls back to legacy memory */ }
            if (bucket != null) return await TranslateWithProjectMemoryAsync(bucket, projectId, from, to, texts, ct).ConfigureAwait(false);
        }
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

    private async Task<string[]> TranslateWithProjectMemoryAsync(ProjectMemoryBucket bucket, string projectId, string from, string to,
        string[] texts, CancellationToken ct)
    {
        var results = new string[texts.Length];
        for (int i = 0; i < texts.Length; i++)
        {
            string raw = texts[i] ?? "";
            if (!TextProtector.NeedsTranslation(raw)) { results[i] = raw; continue; }
            string normalized = ProjectMemoryText.NormalizeSource(raw);
            if (normalized.Length == 0) { results[i] = raw; continue; }
            string key = bucket.FilePath + "\u0000" + normalized;
            var lazy = _incrementalInFlight.GetOrAdd(key, _ => new Lazy<Task<string>>(
                () => TranslateIncrementalOneAsync(bucket, projectId, from, to, normalized), LazyThreadSafetyMode.ExecutionAndPublication));
            Task<string> shared = lazy.Value;
            // If the only HTTP caller cancels while the shared provider call is still running,
            // nobody awaits it in this call. Remove it as soon as it settles so a later retry
            // cannot observe a stale faulted Lazy from the dictionary.
            _ = shared.ContinueWith(_ => _incrementalInFlight.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(key, lazy)),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            try
            {
                // The shared operation is allowed to finish and commit even if one HTTP caller goes away;
                // each caller still observes its own cancellation through WaitAsync.
                results[i] = await shared.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                if (shared.IsCompleted) _incrementalInFlight.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(key, lazy));
            }
        }
        return results;
    }

    private async Task<string> TranslateIncrementalOneAsync(ProjectMemoryBucket bucket, string projectId, string from, string to, string normalized)
    {
        ImportLegacyMemoryOnce(bucket, projectId, from, to);
        ProjectMemoryPlan? plan = bucket.Plan(normalized);
        if (plan is { ExactHit: true } && plan.CachedTranslation != null) return plan.CachedTranslation;

        // Look for a legacy full-string translation once. If found, migrate it into the portable
        // per-game file so subsequent launches do not require the SQLite database.
        if (plan is null)
        {
            var old = _memory.Find(projectId, from, to, normalized);
            if (old != null)
            {
                string migrated = bucket.CommitExact(normalized, old.Translation, old.Provider, old.Model);
                if (old.Manual) bucket.UpdateUnitToManual(normalized, migrated);
                return migrated;
            }
        }

        string input = plan is { HasIncrement: true } ? plan.Delta : normalized;
        string translation;
        if (!TextProtector.NeedsTranslation(input))
        {
            translation = input;
        }
        else
        {
            var profile = _settings.Value.ActiveProvider ?? throw new TranslationProviderException(new ProviderError
            {
                Code = ProviderErrorCodes.InvalidConfig,
                UserMessage = "没有可用的翻译途径。请在“翻译途径”页添加并设为当前。",
                Retryable = false
            });
            var glossary = _glossary.Snapshot();
            var protectedInput = TextProtector.Prepare(input, glossary);
            string[] translated;
            try
            {
                string? context = null;
                if (plan is { HasIncrement: true } && _settings.Value.IncludePreviousContext && !string.IsNullOrWhiteSpace(plan.PrefixTranslation))
                    context = "Previous source (already shown, do not translate or repeat):\n" + (plan.PrefixText ?? "") +
                              "\nPrevious translation (already shown, do not translate or repeat):\n" + plan.PrefixTranslation;
                translated = context == null
                    ? await _router.TranslateAsync(profile, from, to, new[] { protectedInput.Text }, CancellationToken.None).ConfigureAwait(false)
                    : await _router.TranslateWithContextAsync(profile, from, to, new[] { protectedInput.Text }, context, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TranslationProviderException) { throw; }
            catch (OperationCanceledException ex)
            {
                throw new TranslationProviderException(ProviderErrors.Classify(ex), ex);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or HttpRequestException or SocketException or IOException or JsonException)
            {
                throw new TranslationProviderException(ProviderErrors.Classify(ex), ex);
            }
            if (translated.Length != 1)
                throw new TranslationProviderException(new ProviderError
                {
                    Code = ProviderErrorCodes.InvalidResponse,
                    UserMessage = $"翻译服务返回 {translated.Length} 条译文，应为 1 条。",
                    Retryable = false
                });
            translation = protectedInput.Restore(translated[0]);

            if (plan is { HasIncrement: true })
            {
                if (bucket.TryCommitIncrement(plan, translation, profile.Name, profile.Model, out string? final) && final != null)
                {
                    MirrorCommittedUnit(bucket, projectId, from, to, ProjectMemoryText.NormalizeSource(plan.Delta), translation, profile);
                    return final;
                }
                // A concurrent request changed the prefix or committed the very same source first.
                // Re-plan once against the latest memory: exact hit wins, otherwise translate normally.
                return await TranslateIncrementalOneAsync(bucket, projectId, from, to, normalized).ConfigureAwait(false);
            }
            string committed = bucket.CommitExact(normalized, translation, profile.Name, profile.Model);
            MirrorCommittedUnit(bucket, projectId, from, to, normalized, translation, profile);
            return committed;
        }

        // Non-translatable suffix (for example only punctuation): append without a provider call.
        if (plan is { HasIncrement: true })
        {
            if (bucket.TryCommitIncrement(plan, translation, "local", "punctuation", out string? final) && final != null)
            {
                MirrorCommittedUnit(bucket, projectId, from, to, ProjectMemoryText.NormalizeSource(plan.Delta), translation, null);
                return final;
            }
            return await TranslateIncrementalOneAsync(bucket, projectId, from, to, normalized).ConfigureAwait(false);
        }
        return bucket.CommitExact(normalized, translation, "local", "copy");
    }

    private void RememberUnit(string projectId, string from, string to, string source, string translation, ProviderProfile? profile)
    {
        if (string.IsNullOrWhiteSpace(source)) return;
        // SQLite is only the searchable UI index for the canonical unit. Derived full views never
        // go here, so "翻译记忆" no longer fills with duplicate growing prefixes.
        _memory.RememberAuto(projectId, from, to, source, translation, profile?.Name ?? "本地", profile?.Model ?? "copy");
    }

    /// <summary>
    /// Upgrade path for games translated by v0.11/v0.12 before the portable file existed:
    /// on the first request for an empty per-game bucket, import that game's SQLite history.
    /// Later requests only see the canonical JSONL file. Legacy rows are imported as exact
    /// units/views; appended requests can reuse them by safe prefix, and new derived views
    /// are not mirrored as additional SQLite rows.
    /// </summary>
    private void ImportLegacyMemoryOnce(ProjectMemoryBucket bucket, string projectId, string from, string to)
    {
        if (bucket.UnitCount > 0) return;
        lock (_legacyMemoryImported)
        {
            if (bucket.UnitCount > 0 || _legacyMemoryImported.Contains(bucket.FilePath)) return;
            try
            {
                var legacy = _memory.Snapshot()
                    .Where(e => string.Equals(e.ProjectId, projectId, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(LanguageCodes.Normalize(e.SourceLanguage), from, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(LanguageCodes.Normalize(e.TargetLanguage), to, StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrWhiteSpace(e.Source) && !string.IsNullOrWhiteSpace(e.Translation))
                    .OrderBy(e => ProjectMemoryText.NormalizeSource(e.Source).Length).ThenBy(e => e.Source, StringComparer.Ordinal)
                    .ToList();
                foreach (var entry in legacy)
                {
                    try
                    {
                        bucket.CommitExact(entry.Source, entry.Translation, entry.Provider, entry.Model);
                        if (entry.Manual) bucket.UpdateUnitToManual(entry.Source, entry.Translation);
                    }
                    catch (ArgumentException) { /* skip malformed legacy rows, keep the rest usable */ }
                }
                _legacyMemoryImported.Add(bucket.FilePath);
            }
            catch
            {
                // Migration is best-effort; the translation request itself must remain usable.
            }
        }
    }

    /// <summary>Called at startup so an existing game's SQLite memory becomes a portable file before its next game request.</summary>
    public void ImportLegacyMemory(ProjectMemoryBucket bucket, string projectId, string from, string to)
    {
        from = LanguageCodes.Normalize(from);
        to = LanguageCodes.Normalize(to);
        ImportLegacyMemoryOnce(bucket, projectId, from, to);
    }

    private void MirrorCommittedUnit(ProjectMemoryBucket bucket, string projectId, string from, string to,
        string unitText, string fallbackTranslation, ProviderProfile? profile)
    {
        // A concurrent equal delta may reuse a unit with an older/manual translation. Mirror what
        // was actually composed into the JSONL view, not the losing provider response.
        var actual = bucket.GetUnits().FirstOrDefault(u => string.Equals(u.Text, unitText, StringComparison.Ordinal));
        RememberUnit(projectId, from, to, unitText, actual?.Translation ?? fallbackTranslation, profile);
    }
}
