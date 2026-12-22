using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace LinguaForge;

public sealed class ProtectedText
{
    public string Text { get; init; } = "";
    public Dictionary<string, string> Tokens { get; init; } = new(StringComparer.Ordinal);

    public string Restore(string translated)
    {
        if (string.IsNullOrEmpty(translated)) throw new TranslationProviderException("翻译提供方返回了空译文。");
        if (Tokens.Count == 0) return translated;

        foreach (string token in Tokens.Keys)
        {
            if (!translated.Contains(token, StringComparison.Ordinal))
                throw new TranslationProviderException($"翻译未保留受保护占位符 {token}。可以换用更遵守指令的模型，或缩短原文。");
        }

        // Single pass, longest key first: a restored value that happens to look like another token is never
        // expanded again, and each token is replaced exactly once even if the model repeats it.
        string pattern = string.Join("|", Tokens.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape));
        return Regex.Replace(translated, pattern, match => Tokens[match.Value], RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
}

/// <summary>Protects formatting and applies per-project glossary without exposing glossary terms to the MT model.</summary>
public static class TextProtector
{
    private sealed class Segment
    {
        public Segment(string value, bool isToken)
        {
            Value = value;
            IsToken = isToken;
        }

        public string Value { get; }
        public bool IsToken { get; }
    }

    private static readonly Regex[] StructuralPatterns =
    {
        // Tags first so a URL inside an attribute stays part of one opaque tag token.
        new(@"</?[a-zA-Z][^<>\r\n]{0,300}>", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"https?://[^\s<>""']+", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"\{\{?[^{}\r\n]{1,120}\}?\}", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"%(\d+\$)?[-+0 #]*\d*(?:\.\d+)?[sdifxXoc]", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"\\[nrt]", RegexOptions.Compiled | RegexOptions.CultureInvariant)
    };

    private static readonly ConcurrentDictionary<(string Source, bool CaseSensitive), Regex> GlossaryRegexCache = new();

    public static bool NeedsTranslation(string text) => text.Any(char.IsLetter);

    public static ProtectedText Prepare(string source, IEnumerable<GlossaryEntry> glossary)
    {
        source ??= "";
        var entries = (glossary ?? Enumerable.Empty<GlossaryEntry>())
            .Where(g => g != null && g.Enabled && !string.IsNullOrEmpty(g.Source))
            .ToList();
        var reservedValues = entries.Select(e => e.Target ?? "").Where(t => t.Length > 0).ToArray();

        int serial = 0;
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);

        string NextToken(string value)
        {
            string token;
            do
            {
                token = $"⟦{serial++}⟧";
            }
            while (source.Contains(token, StringComparison.Ordinal) || reservedValues.Any(v => v.Contains(token, StringComparison.Ordinal)));
            tokens[token] = value;
            return token;
        }

        // Structural spans become opaque tokens first. Every later pass only visits literal segments, so a
        // glossary term such as "0" can never rewrite the digits inside an existing placeholder (F-14).
        var segments = new List<Segment> { new(source, false) };
        foreach (var pattern in StructuralPatterns)
        {
            segments = ReplaceOutsideTokens(segments, pattern, match => NextToken(match.Value));
        }

        // Longer terms first so that a longer phrase wins over a shorter contained term.
        foreach (var entry in entries.OrderByDescending(g => g.Source.Length))
        {
            var regex = RegexFor(entry);
            string target = entry.Target ?? "";
            segments = ReplaceOutsideTokens(segments, regex, _ => NextToken(target));
        }

        var text = new StringBuilder(source.Length);
        foreach (var segment in segments) text.Append(segment.Value);
        return new ProtectedText { Text = text.ToString(), Tokens = tokens };
    }

    private static List<Segment> ReplaceOutsideTokens(List<Segment> segments, Regex regex, Func<Match, string> tokenFor)
    {
        var next = new List<Segment>(segments.Count);
        foreach (var segment in segments)
        {
            if (segment.IsToken)
            {
                next.Add(segment);
                continue;
            }

            string value = segment.Value;
            int position = 0;
            foreach (Match match in regex.Matches(value))
            {
                if (match.Length == 0) continue;
                if (match.Index > position) next.Add(new Segment(value[position..match.Index], false));
                next.Add(new Segment(tokenFor(match), true));
                position = match.Index + match.Length;
            }
            if (position < value.Length) next.Add(new Segment(value[position..], false));
        }
        return next;
    }

    private static Regex RegexFor(GlossaryEntry entry)
    {
        return GlossaryRegexCache.GetOrAdd((entry.Source, entry.CaseSensitive), static key =>
        {
            var options = RegexOptions.CultureInvariant | RegexOptions.Compiled;
            if (!key.CaseSensitive) options |= RegexOptions.IgnoreCase;
            return new Regex(Regex.Escape(key.Source), options, TimeSpan.FromSeconds(1));
        });
    }
}
