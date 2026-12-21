using System.Text.RegularExpressions;

namespace LinguaForge;

public sealed class ProtectedText
{
    public string Text { get; init; } = "";
    public Dictionary<string, string> Tokens { get; init; } = new(StringComparer.Ordinal);

    public string Restore(string translated)
    {
        if (string.IsNullOrEmpty(translated)) throw new TranslationProviderException("翻译提供方返回了空译文。");
        string result = translated;
        foreach (var pair in Tokens)
        {
            if (!result.Contains(pair.Key, StringComparison.Ordinal))
                throw new TranslationProviderException($"翻译未保留受保护占位符 {pair.Key}。可以换用更遵守指令的模型，或缩短原文。");
            result = result.Replace(pair.Key, pair.Value, StringComparison.Ordinal);
        }
        return result;
    }
}

/// <summary>Protects formatting and applies per-project glossary without exposing glossary terms to the MT model.</summary>
public static class TextProtector
{
    private static readonly Regex[] StructuralPatterns =
    {
        new(@"https?://[^\s<>""']+", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"</?[a-zA-Z][^<>\r\n]{0,300}>", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"\{\{?[^{}\r\n]{1,120}\}?\}", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"%(\d+\$)?[-+0 #]*\d*(?:\.\d+)?[sdifxXoc]", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"\\[nrt]", RegexOptions.Compiled | RegexOptions.CultureInvariant)
    };

    public static bool NeedsTranslation(string text) => text.Any(char.IsLetter);

    public static ProtectedText Prepare(string source, IEnumerable<GlossaryEntry> glossary)
    {
        string current = source;
        int serial = 0;
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);

        string NextToken() => $"⟦{serial++}⟧";

        foreach (var pattern in StructuralPatterns)
        {
            current = pattern.Replace(current, match =>
            {
                string token = NextToken();
                tokens[token] = match.Value;
                return token;
            });
        }

        // Longer terms first so that a longer phrase wins over a shorter contained term.
        foreach (var entry in glossary.Where(g => g.Enabled && !string.IsNullOrEmpty(g.Source)).OrderByDescending(g => g.Source.Length))
        {
            var options = RegexOptions.CultureInvariant | RegexOptions.Compiled;
            if (!entry.CaseSensitive) options |= RegexOptions.IgnoreCase;
            var regex = new Regex(Regex.Escape(entry.Source), options, TimeSpan.FromSeconds(1));
            current = regex.Replace(current, match =>
            {
                string token = NextToken();
                tokens[token] = entry.Target;
                return token;
            });
        }

        return new ProtectedText { Text = current, Tokens = tokens };
    }
}
