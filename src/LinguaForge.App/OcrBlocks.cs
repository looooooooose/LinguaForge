using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace LinguaForge;

/// <summary>One OCR line: normalized text plus its axis-aligned bounding rectangle in captured-frame pixels.</summary>
public sealed record OcrTextBlock(string Text, IntRect Rect);

/// <summary>Structured Windows OCR result: normalized full text plus per-line blocks and geometry.</summary>
public sealed class OcrRecognitionResult
{
    public string Text { get; init; } = "";
    public IReadOnlyList<OcrTextBlock> Blocks { get; init; } = Array.Empty<OcrTextBlock>();
    public int ImageWidth { get; init; }
    public int ImageHeight { get; init; }
    /// <summary>True when the engine produced no usable line boxes and the whole frame was used as one fallback block.</summary>
    public bool UsedWholeImageFallback { get; init; }
}

public readonly record struct OcrRawWord(string Text, IntRect Bounds);
public sealed record OcrRawLine(string Text, IReadOnlyList<OcrRawWord> Words);

/// <summary>Pure mapping from Windows OCR lines/word rectangles to normalized blocks (unit-testable without WinRT).</summary>
public static class OcrResultBuilder
{
    public static OcrRecognitionResult Build(IReadOnlyList<OcrRawLine>? lines, string? fullText, int imageWidth, int imageHeight)
    {
        imageWidth = Math.Max(1, imageWidth);
        imageHeight = Math.Max(1, imageHeight);
        string rawFull = fullText ?? "";
        if (string.IsNullOrWhiteSpace(rawFull) && lines is { Count: > 0 })
            rawFull = string.Join("\n", lines.Select(line => line.Text ?? ""));
        string text = OcrService.Normalize(rawFull);

        var blocks = new List<OcrTextBlock>();
        if (lines != null)
        {
            foreach (OcrRawLine? line in lines)
            {
                if (line == null) continue;
                string lineText = OcrService.Normalize(line.Text ?? "").Replace('\n', ' ');
                if (lineText.Length == 0) continue;
                if (!TryUnionBounds(line.Words, imageWidth, imageHeight, out IntRect rect)) continue;
                blocks.Add(new OcrTextBlock(lineText, rect));
            }
        }

        bool fallback = false;
        if (blocks.Count == 0 && text.Length > 0)
        {
            blocks.Add(new OcrTextBlock(text, new IntRect(0, 0, imageWidth, imageHeight)));
            fallback = true;
        }

        return new OcrRecognitionResult
        {
            Text = text,
            Blocks = blocks,
            ImageWidth = imageWidth,
            ImageHeight = imageHeight,
            UsedWholeImageFallback = fallback
        };
    }

    private static bool TryUnionBounds(IReadOnlyList<OcrRawWord>? words, int imageWidth, int imageHeight, out IntRect union)
    {
        union = default;
        if (words == null || words.Count == 0) return false;
        int left = int.MaxValue, top = int.MaxValue, right = int.MinValue, bottom = int.MinValue;
        foreach (OcrRawWord word in words)
        {
            IntRect r = word.Bounds;
            if (r.Width <= 0 || r.Height <= 0) continue;
            int x0 = Math.Clamp(r.X, 0, imageWidth);
            int y0 = Math.Clamp(r.Y, 0, imageHeight);
            int x1 = Math.Clamp(r.X + r.Width, 0, imageWidth);
            int y1 = Math.Clamp(r.Y + r.Height, 0, imageHeight);
            if (x1 <= x0 || y1 <= y0) continue;
            left = Math.Min(left, x0);
            top = Math.Min(top, y0);
            right = Math.Max(right, x1);
            bottom = Math.Max(bottom, y1);
        }
        if (left >= right || top >= bottom) return false;
        union = new IntRect(left, top, right - left, bottom - top);
        return true;
    }
}

/// <summary>UTF-16 Levenshtein distance and the "text did not really change" gate (P0-3 parity).</summary>
public static class OcrTextDiff
{
    public static int Levenshtein(string? a, string? b)
    {
        a ??= "";
        b ??= "";
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) previous[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            char ca = a[i - 1];
            for (int j = 1; j <= b.Length; j++)
            {
                int replace = previous[j - 1] + (ca == b[j - 1] ? 0 : 1);
                int insert = current[j - 1] + 1;
                int delete = previous[j] + 1;
                current[j] = Math.Min(Math.Min(insert, delete), replace);
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }

    /// <summary>
    /// True when <paramref name="current"/> should be treated as an unchanged OCR result:
    /// identical text always counts as unchanged; otherwise the edit distance must be strictly below
    /// <paramref name="threshold"/>. A threshold of 0 therefore means "translate only when text differs".
    /// </summary>
    public static bool IsBelowThreshold(string? previous, string? current, int threshold)
    {
        if (previous == null || current == null) return false;
        if (string.Equals(previous, current, StringComparison.Ordinal)) return true;
        return threshold > 0 && Levenshtein(previous, current) < threshold;
    }

    /// <summary>
    /// The live-loop admission rule: an empty baseline (first result, after a blank frame, after a
    /// resize or after a one-shot reset) always admits the text — even a 1-2 character text that
    /// would otherwise fall inside the default threshold. Empty current text never translates.
    /// </summary>
    public static bool ShouldTranslate(string? previous, string? current, int threshold)
    {
        if (string.IsNullOrWhiteSpace(current)) return false;
        if (string.IsNullOrWhiteSpace(previous)) return true;
        return !IsBelowThreshold(previous, current, threshold);
    }
}

public readonly record struct OcrArgb(byte A, byte R, byte G, byte B)
{
    public static readonly OcrArgb DefaultText = new(0xFF, 0xF6, 0xFA, 0xFC);
    public static readonly OcrArgb DefaultBackground = new(0xF2, 0x1A, 0x2B, 0x36);

    /// <summary>Multiplies alpha by a 0..1 opacity (never changes RGB).</summary>
    public OcrArgb WithOpacity(double opacity)
    {
        if (double.IsNaN(opacity)) opacity = 1.0;
        opacity = Math.Clamp(opacity, 0.0, 1.0);
        return this with { A = (byte)Math.Clamp((int)Math.Round(A * opacity, MidpointRounding.AwayFromZero), 0, 255) };
    }
}

/// <summary>Snapshot of the OCR overlay typography/colour settings used by both bubble and in-place modes.</summary>
public sealed record OcrOverlayStyle
{
    public const string DefaultFontFamily = "Microsoft YaHei UI";

    public string FontFamily { get; init; } = DefaultFontFamily;
    public double FontSize { get; init; } = 26;
    public OcrArgb TextColor { get; init; } = OcrArgb.DefaultText;
    /// <summary>Final background colour: its alpha already has <see cref="BackgroundOpacity"/> applied.</summary>
    public OcrArgb BackgroundColor { get; init; } = OcrArgb.DefaultBackground.WithOpacity(0.94);
    public double BackgroundOpacity { get; init; } = 0.94;

    public static OcrOverlayStyle FromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string family = string.IsNullOrWhiteSpace(settings.OcrFontFamily) ? DefaultFontFamily : settings.OcrFontFamily.Trim();
        double fontSize = double.IsFinite(settings.OcrFontSize) ? Math.Clamp(settings.OcrFontSize, 12, 72) : 26;
        OcrArgb text = TryParseColor(settings.OcrTextColor, out OcrArgb parsedText) ? parsedText : OcrArgb.DefaultText;
        OcrArgb background = TryParseColor(settings.OcrBackgroundColor, out OcrArgb parsedBackground) ? parsedBackground : OcrArgb.DefaultBackground;
        double opacity = double.IsFinite(settings.OcrBackgroundOpacity) ? Math.Clamp(settings.OcrBackgroundOpacity, 0, 1) : 0.94;
        return new OcrOverlayStyle
        {
            FontFamily = family,
            FontSize = fontSize,
            TextColor = text,
            BackgroundColor = background.WithOpacity(opacity),
            BackgroundOpacity = opacity
        };
    }

    /// <summary>Parses #RGB, #ARGB, #RRGGBB or #AARRGGBB (leading # optional).</summary>
    public static bool TryParseColor(string? text, out OcrArgb color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length is not (3 or 4 or 6 or 8)) return false;
        for (int i = 0; i < s.Length; i++)
            if (!Uri.IsHexDigit(s[i])) return false;

        static byte Expand(char c) => (byte)(Convert.ToInt32(new string(c, 2), 16));
        if (s.Length == 3) { color = new OcrArgb(255, Expand(s[0]), Expand(s[1]), Expand(s[2])); return true; }
        if (s.Length == 4) { color = new OcrArgb(Expand(s[0]), Expand(s[1]), Expand(s[2]), Expand(s[3])); return true; }
        if (!byte.TryParse(s.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte a) ||
            !byte.TryParse(s.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) ||
            !byte.TryParse(s.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) ||
            !byte.TryParse(s.AsSpan(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
            return false;
        color = new OcrArgb(a, r, g, b);
        return true;
    }
}

/// <summary>Glyph measurement result in device-independent pixels.</summary>
public readonly record struct OcrSize(double Width, double Height);

/// <summary>Measures wrapped text in DIPs. Injectable so layout tests do not depend on system fonts.</summary>
public delegate OcrSize OcrTextMeasure(string text, double fontSizeDip, double maxWidthDip);

public readonly record struct OcrRectD(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public bool IsEmpty => Width <= 0.001 || Height <= 0.001;
}

/// <summary>One per-block draw decision produced by <see cref="OcrBlockLayout"/> (all rectangles in DIPs, region-local).</summary>
public sealed record OcrBlockVisual(
    int Index,
    string Text,
    OcrRectD SourceRect,
    OcrRectD CardRect,
    OcrRectD TextRect,
    double FontSizeDip,
    bool Expanded);

/// <summary>WPF FormattedText based measure used by the overlay at runtime.</summary>
public static class WpfTextMeasure
{
    public static OcrSize Measure(string text, double fontSizeDip, double maxWidthDip, string fontFamily)
    {
        if (string.IsNullOrEmpty(text)) return new OcrSize(0, 0);
        string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        string family = string.IsNullOrWhiteSpace(fontFamily) ? OcrOverlayStyle.DefaultFontFamily : fontFamily;
        var typeface = new Typeface(new FontFamily(family), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var formatted = new FormattedText(normalized, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            typeface, Math.Max(1, fontSizeDip), Brushes.Black, 1.0);
        if (maxWidthDip > 0 && double.IsFinite(maxWidthDip)) formatted.MaxTextWidth = Math.Max(1, maxWidthDip);
        double width = formatted.WidthIncludingTrailingWhitespace;
        if (double.IsNaN(width) || double.IsInfinity(width)) width = 0;
        double height = formatted.Height;
        if (double.IsNaN(height) || double.IsInfinity(height)) height = 0;
        return new OcrSize(width, height);
    }
}

/// <summary>
/// Pure per-line in-place layout: maps frame-pixel OCR boxes onto DIP canvas rectangles, fits the
/// translation font inside each line box (cap = user font size, floor = 12 DIP), wraps and grows the
/// card when even the minimum size does not fit, and never lets a card leave the selection rectangle.
/// </summary>
public static class OcrBlockLayout
{
    public const double MinFontSizeDip = 12;
    public const double MaxFontSizeDip = 72;

    public static IReadOnlyList<OcrBlockVisual> Compute(
        IReadOnlyList<OcrTextBlock> blocks,
        IReadOnlyList<string>? translations,
        int regionWidthPx,
        int regionHeightPx,
        OcrOverlayStyle style,
        double dpiScale,
        OcrTextMeasure? measure = null)
    {
        if (blocks == null || blocks.Count == 0 || regionWidthPx <= 0 || regionHeightPx <= 0)
            return Array.Empty<OcrBlockVisual>();
        if (double.IsNaN(dpiScale) || double.IsInfinity(dpiScale) || dpiScale <= 0) dpiScale = 1.0;
        style ??= new OcrOverlayStyle();
        OcrTextMeasure textMeasure = measure ?? ((text, size, width) => WpfTextMeasure.Measure(text, size, width, style.FontFamily));

        double regionW = regionWidthPx / dpiScale;
        double regionH = regionHeightPx / dpiScale;
        double cap = Math.Clamp(style.FontSize, 1, MaxFontSizeDip);
        double minFont = Math.Min(MinFontSizeDip, cap);
        var result = new List<OcrBlockVisual>(blocks.Count);

        for (int i = 0; i < blocks.Count; i++)
        {
            OcrTextBlock block = blocks[i];
            if (block == null) continue;
            string source = (block.Text ?? "").Trim();
            if (source.Length == 0) continue;
            string translated = translations != null && i < translations.Count ? (translations[i] ?? "").Trim() : "";
            string text = translated.Length > 0 ? translated : source;

            int x0 = Math.Clamp(block.Rect.X, 0, regionWidthPx);
            int y0 = Math.Clamp(block.Rect.Y, 0, regionHeightPx);
            int x1 = Math.Clamp(block.Rect.X + block.Rect.Width, 0, regionWidthPx);
            int y1 = Math.Clamp(block.Rect.Y + block.Rect.Height, 0, regionHeightPx);
            if (x1 - x0 < 1 || y1 - y0 < 1) continue;

            double bx = x0 / dpiScale;
            double by = y0 / dpiScale;
            double bw = (x1 - x0) / dpiScale;
            double bh = (y1 - y0) / dpiScale;
            double pad = Math.Clamp(Math.Min(x1 - x0, y1 - y0) / 12.0, 1.0, 4.0) / dpiScale;
            OcrRectD sourceRect = new(bx, by, bw, bh);
            OcrRectD baseCard = ClampRect(bx - pad, by - pad, bw + 2 * pad, bh + 2 * pad, regionW, regionH);
            double maxWidth = Math.Max(1.0, bw);

            if (TryFit(text, cap, minFont, maxWidth, bh, textMeasure, out _, out double fittedFont))
            {
                result.Add(new OcrBlockVisual(i, text, sourceRect, baseCard, sourceRect, fittedFont, false));
                continue;
            }

            // Even the minimum font does not fit: wrap at the line width, keep the minimum font
            // (never below 12 DIP when the user asked for >= 12), and grow the card downward,
            // shifting it up only when the selection bottom would be crossed.
            OcrSize smallest = textMeasure(text, minFont, maxWidth);
            double neededHeight = Math.Max(0, smallest.Height);
            double cardHeight = Math.Min(regionH, Math.Max(baseCard.Height, neededHeight + 2 * pad));
            double cardTop = baseCard.Y;
            if (cardTop + cardHeight > regionH) cardTop = Math.Max(0, regionH - cardHeight);
            if (cardTop > baseCard.Y) cardTop = baseCard.Y;
            OcrRectD card = new(baseCard.X, cardTop, baseCard.Width, Math.Min(cardHeight, regionH - cardTop));
            // When the card had to shift upward, start the text at its padded top so the whole
            // wrapped translation uses the grown area; otherwise keep the original line's top edge.
            double textTop = cardTop < baseCard.Y ? cardTop + pad : by;
            double textHeight = Math.Max(1, card.Bottom - pad - textTop);
            OcrRectD textRect = new(bx, textTop, bw, Math.Min(Math.Max(textHeight, 1), Math.Max(1, smallest.Height)));
            result.Add(new OcrBlockVisual(i, text, sourceRect, card, textRect, minFont, true));
        }
        return result;
    }

    private static bool TryFit(string text, double cap, double minFont, double maxWidth, double maxHeight,
        OcrTextMeasure measure, out OcrSize size, out double font)
    {
        size = default;
        font = 0;
        // Honour a fractional cap (e.g. 26.5) first; integer binary search below otherwise.
        OcrSize atCap = measure(text, cap, maxWidth);
        if (Fits(atCap, maxWidth, maxHeight)) { size = atCap; font = cap; return true; }

        int lo = (int)Math.Ceiling(minFont);
        int hi = (int)Math.Floor(cap + 1e-9);
        if (Math.Abs(cap - hi) < 1e-6) hi--; // cap itself was already tested above
        if (hi < lo) return false;
        bool found = false;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            OcrSize candidate = measure(text, mid, maxWidth);
            if (Fits(candidate, maxWidth, maxHeight))
            {
                found = true;
                size = candidate;
                font = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return found;
    }

    private static bool Fits(OcrSize size, double maxWidth, double maxHeight) =>
        size.Height <= maxHeight + 0.01 && size.Width <= maxWidth + 0.5;

    private static OcrRectD ClampRect(double x, double y, double width, double height, double regionW, double regionH)
    {
        double left = Math.Clamp(x, 0, regionW);
        double top = Math.Clamp(y, 0, regionH);
        double right = Math.Clamp(x + width, 0, regionW);
        double bottom = Math.Clamp(y + height, 0, regionH);
        return new OcrRectD(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }
}

public sealed record OcrTranslationPlan(IReadOnlyList<string> UniqueSources, IReadOnlyList<int> SourceIndexes);

/// <summary>Deduplicates per-line texts before sending one batch translation request, then maps results back.</summary>
public static class OcrTranslationBatch
{
    public static OcrTranslationPlan Plan(IReadOnlyList<string> blockTexts)
    {
        var unique = new List<string>();
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        var indexes = new int[blockTexts.Count];
        for (int i = 0; i < blockTexts.Count; i++)
        {
            string text = blockTexts[i] ?? "";
            if (!map.TryGetValue(text, out int index))
            {
                index = unique.Count;
                map[text] = index;
                unique.Add(text);
            }
            indexes[i] = index;
        }
        return new OcrTranslationPlan(unique, indexes);
    }

    public static string[] Expand(OcrTranslationPlan plan, IReadOnlyList<string> uniqueTranslations)
    {
        var result = new string[plan.SourceIndexes.Count];
        for (int i = 0; i < result.Length; i++)
        {
            int index = plan.SourceIndexes[i];
            result[i] = index >= 0 && index < uniqueTranslations.Count ? (uniqueTranslations[index] ?? "") : "";
        }
        return result;
    }
}
