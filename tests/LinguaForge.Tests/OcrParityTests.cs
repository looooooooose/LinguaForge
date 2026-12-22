namespace LinguaForge.Tests;

/// <summary>
/// Pure-logic coverage for v0.12 OCR parity: structured line blocks, text-difference gating,
/// overlay style parsing and per-line in-place layout (DPI mapping, font fitting, growth, clamping).
/// No WinRT recognition or WPF window is created here.
/// </summary>
public sealed class OcrParityTests
{
    // Deterministic fake glyph metrics: 0.6 em per character, 1.2 em per wrapped line.
    private static readonly OcrTextMeasure FakeMeasure = (text, fontSize, maxWidth) =>
    {
        double charWidth = 0.6 * fontSize;
        double lineHeight = 1.2 * fontSize;
        double width = Math.Max(0, text.Length) * charWidth;
        int lines = Math.Max(1, (int)Math.Ceiling(width / Math.Max(1, maxWidth)));
        return new OcrSize(Math.Min(width, Math.Max(1, maxWidth)), lines * lineHeight);
    };

    // ------------------------------------------------------------------ structured OCR result

    [Fact]
    public void ResultBuilder_TwoLines_KeepsNormalizedTextAndPixelRectsThatDoNotOverlap()
    {
        var lines = new[]
        {
            new OcrRawLine("Hello world", new[]
            {
                new OcrRawWord("Hello", new IntRect(10, 12, 60, 20)),
                new OcrRawWord("world", new IntRect(76, 12, 55, 20))
            }),
            new OcrRawLine("セーブ して ください", new[]
            {
                new OcrRawWord("セーブ", new IntRect(12, 50, 72, 24)),
                new OcrRawWord("して", new IntRect(90, 50, 46, 24)),
                new OcrRawWord("ください", new IntRect(142, 50, 88, 24))
            })
        };

        OcrRecognitionResult result = OcrResultBuilder.Build(lines, "Hello world\r\nセーブ して ください", 320, 96);

        Assert.Equal(OcrService.Normalize("Hello world\r\nセーブ して ください"), result.Text);
        Assert.Equal("Hello world\nセーブしてください", result.Text);
        Assert.Equal(2, result.Blocks.Count);
        Assert.False(result.UsedWholeImageFallback);
        Assert.Equal(320, result.ImageWidth);
        Assert.Equal(96, result.ImageHeight);

        OcrTextBlock first = result.Blocks[0];
        Assert.Equal("Hello world", first.Text);
        Assert.Equal(new IntRect(10, 12, 121, 20), first.Rect);

        OcrTextBlock second = result.Blocks[1];
        Assert.Equal("セーブしてください", second.Text);
        Assert.Equal(new IntRect(12, 50, 218, 24), second.Rect);

        // Physical pixel boxes are in-bounds and the two lines do not overlap.
        foreach (OcrTextBlock block in result.Blocks)
        {
            Assert.True(block.Rect.X >= 0 && block.Rect.Y >= 0);
            Assert.True(block.Rect.X + block.Rect.Width <= result.ImageWidth);
            Assert.True(block.Rect.Y + block.Rect.Height <= result.ImageHeight);
        }
        bool overlaps = first.Rect.X < second.Rect.X + second.Rect.Width &&
                        second.Rect.X < first.Rect.X + first.Rect.Width &&
                        first.Rect.Y < second.Rect.Y + second.Rect.Height &&
                        second.Rect.Y < first.Rect.Y + first.Rect.Height;
        Assert.False(overlaps);
    }

    [Fact]
    public void ResultBuilder_DerivesFullTextFromLines_AndClampsOutOfFrameWords()
    {
        var lines = new[]
        {
            new OcrRawLine("こんにちは 世界", new[]
            {
                new OcrRawWord("こんにちは", new IntRect(-8, 4, 40, 20)),
                new OcrRawWord("世界", new IntRect(90, 4, 50, 20))
            })
        };

        OcrRecognitionResult result = OcrResultBuilder.Build(lines, null, 120, 40);

        Assert.Equal("こんにちは世界", result.Text);
        OcrTextBlock block = Assert.Single(result.Blocks);
        Assert.Equal(new IntRect(0, 4, 120, 20), block.Rect);
    }

    [Fact]
    public void ResultBuilder_NoUsableWordRects_FallsBackToWholeImageBlock()
    {
        var lines = new[]
        {
            new OcrRawLine("No boxes here", Array.Empty<OcrRawWord>()),
            new OcrRawLine("第二行", new[] { new OcrRawWord("x", new IntRect(0, 0, 0, 0)) })
        };

        OcrRecognitionResult result = OcrResultBuilder.Build(lines, null, 200, 80);

        Assert.True(result.UsedWholeImageFallback);
        Assert.Equal("No boxes here\n第二行", result.Text);
        OcrTextBlock block = Assert.Single(result.Blocks);
        Assert.Equal(new IntRect(0, 0, 200, 80), block.Rect);
        Assert.Equal(result.Text, block.Text);
    }

    [Fact]
    public void ResultBuilder_EmptyRecognition_ReturnsNoBlocksAndEmptyText()
    {
        OcrRecognitionResult result = OcrResultBuilder.Build(Array.Empty<OcrRawLine>(), "  \n ", 64, 32);
        Assert.Equal("", result.Text);
        Assert.Empty(result.Blocks);
        Assert.False(result.UsedWholeImageFallback);
    }

    // ------------------------------------------------------------------ text difference gate

    [Fact]
    public void TextDiff_Levenshtein_HandlesAsciiCjkAndMultiline()
    {
        Assert.Equal(0, OcrTextDiff.Levenshtein("", ""));
        Assert.Equal(3, OcrTextDiff.Levenshtein("kitten", "sitting"));
        Assert.Equal(0, OcrTextDiff.Levenshtein("セーブしてください", "セーブしてください"));
        Assert.Equal(2, OcrTextDiff.Levenshtein("こんにちは", "こんばんは"));
        Assert.Equal(1, OcrTextDiff.Levenshtein("一行\n二行", "一行\n三行"));
        Assert.Equal(2, OcrTextDiff.Levenshtein(null, "ab"));
        Assert.Equal(2, OcrTextDiff.Levenshtein("ab", null));
    }

    [Fact]
    public void TextDiff_Threshold_ZeroIsStrictAndNonZeroIgnoresNearDuplicates()
    {
        // Default behaviour: distance < 3 is treated as "did not change"; identical text always is.
        Assert.True(OcrTextDiff.IsBelowThreshold("abcdef", "abcdeg", 3));
        Assert.True(OcrTextDiff.IsBelowThreshold("abcdef", "abcdxy", 3));
        Assert.False(OcrTextDiff.IsBelowThreshold("abcdef", "abcxyz", 3)); // distance 3
        Assert.True(OcrTextDiff.IsBelowThreshold("同じ文", "同じ文", 3));
        Assert.True(OcrTextDiff.IsBelowThreshold("こんにちは", "こんにちわ", 3));

        // Threshold 0: only an exact match is suppressed -> translate strict differences.
        Assert.True(OcrTextDiff.IsBelowThreshold("同じ文", "同じ文", 0));
        Assert.False(OcrTextDiff.IsBelowThreshold("同じ文", "同じ文!", 0));

        Assert.False(OcrTextDiff.IsBelowThreshold("", "abc", 3));
        Assert.True(OcrTextDiff.IsBelowThreshold("", "ab", 3));
        Assert.False(OcrTextDiff.IsBelowThreshold(null, null, 3));
        Assert.False(OcrTextDiff.IsBelowThreshold("abc", null, 3));
    }

    [Fact]
    public void TextDiff_ShouldTranslate_EmptyBaselineAlwaysAdmitsShortTextAfterBlankOrReset()
    {
        // Regression for v0.11's "same text never comes back after a blank frame": a reset baseline
        // must admit even a 1-2 character text that the default threshold would otherwise absorb.
        Assert.True(OcrTextDiff.ShouldTranslate("", "あ", 3));
        Assert.True(OcrTextDiff.ShouldTranslate("", "ab", 3));
        Assert.True(OcrTextDiff.ShouldTranslate(null, "ab", 3));
        Assert.True(OcrTextDiff.ShouldTranslate("", "ab", 0));

        Assert.False(OcrTextDiff.ShouldTranslate("", "", 3));
        Assert.False(OcrTextDiff.ShouldTranslate("abc", "  ", 3));
        Assert.False(OcrTextDiff.ShouldTranslate("こんにちは世界", "こんにちは世界", 3));
        Assert.False(OcrTextDiff.ShouldTranslate("abcdef", "abcdeg", 3));
        Assert.True(OcrTextDiff.ShouldTranslate("abcdef", "abcxyz", 3));
        Assert.True(OcrTextDiff.ShouldTranslate("同じ文", "同じ文!", 0));
    }

    // ------------------------------------------------------------------ overlay style

    [Fact]
    public void OverlayStyle_FromSettings_DefaultsMatchModelAndApplyOpacityToBackgroundAlpha()
    {
        OcrOverlayStyle style = OcrOverlayStyle.FromSettings(AppSettings.CreateDefault());

        Assert.Equal("Microsoft YaHei UI", style.FontFamily);
        Assert.Equal(26, style.FontSize);
        Assert.Equal(new OcrArgb(0xFF, 0xF6, 0xFA, 0xFC), style.TextColor);
        Assert.Equal(new OcrArgb(0xE3, 0x1A, 0x2B, 0x36), style.BackgroundColor); // 0xF2 * 0.94 = 227.48 -> 0xE3
        Assert.Equal(0.94, style.BackgroundOpacity);
    }

    [Fact]
    public void OverlayStyle_FromSettings_ParsesHexFormatsClampsRangesAndFallsBackSafely()
    {
        var custom = new AppSettings
        {
            OcrFontFamily = "  ", OcrFontSize = 999,
            OcrTextColor = "#0f0", OcrBackgroundColor = "#80112233", OcrBackgroundOpacity = 0.5
        };
        OcrOverlayStyle style = OcrOverlayStyle.FromSettings(custom);
        Assert.Equal("Microsoft YaHei UI", style.FontFamily);
        Assert.Equal(72, style.FontSize);
        Assert.Equal(new OcrArgb(255, 0, 255, 0), style.TextColor);
        Assert.Equal(new OcrArgb(0x40, 0x11, 0x22, 0x33), style.BackgroundColor);

        var odd = new AppSettings
        {
            OcrFontSize = double.NaN, OcrTextColor = "not-a-colour", OcrBackgroundColor = "#12",
            OcrBackgroundOpacity = double.NaN
        };
        OcrOverlayStyle fallback = OcrOverlayStyle.FromSettings(odd);
        Assert.Equal(26, fallback.FontSize);
        Assert.Equal(OcrArgb.DefaultText, fallback.TextColor);
        Assert.Equal(OcrArgb.DefaultBackground.WithOpacity(0.94), fallback.BackgroundColor);
        Assert.Equal(0.94, fallback.BackgroundOpacity);

        Assert.True(OcrOverlayStyle.TryParseColor("#F0A", out OcrArgb shortHex));
        Assert.Equal(new OcrArgb(255, 255, 0, 170), shortHex);
        Assert.True(OcrOverlayStyle.TryParseColor("#8ABC", out OcrArgb argb));
        Assert.Equal(new OcrArgb(0x88, 0xAA, 0xBB, 0xCC), argb);
        Assert.True(OcrOverlayStyle.TryParseColor("11223344", out OcrArgb bare));
        Assert.Equal(new OcrArgb(0x11, 0x22, 0x33, 0x44), bare);
        Assert.False(OcrOverlayStyle.TryParseColor("#12", out _));
        Assert.False(OcrOverlayStyle.TryParseColor("", out _));

        Assert.Equal(0, new OcrArgb(0xF2, 1, 2, 3).WithOpacity(0).A);
        Assert.Equal(0xF2, new OcrArgb(0xF2, 1, 2, 3).WithOpacity(5).A);
    }

    // ------------------------------------------------------------------ in-place block layout

    [Fact]
    public void BlockLayout_MapsFramePixelsToDipAt150Percent()
    {
        var style = new OcrOverlayStyle { FontSize = 26 };
        var blocks = new[] { new OcrTextBlock("原文", new IntRect(150, 300, 450, 90)) };

        IReadOnlyList<OcrBlockVisual> visuals = OcrBlockLayout.Compute(blocks, new[] { "译文" }, 1200, 900, style, 1.5, FakeMeasure);

        OcrBlockVisual v = Assert.Single(visuals);
        Assert.Equal(100, v.SourceRect.X, 3);
        Assert.Equal(200, v.SourceRect.Y, 3);
        Assert.Equal(300, v.SourceRect.Width, 3);
        Assert.Equal(60, v.SourceRect.Height, 3);
        Assert.Equal(26, v.FontSizeDip, 3);
        Assert.False(v.Expanded);
        Assert.Equal(v.SourceRect.X, v.TextRect.X, 3);
        Assert.Equal(v.SourceRect.Y, v.TextRect.Y, 3);
        Assert.Equal(v.SourceRect.Width, v.TextRect.Width, 3);

        // Background grows by at most 4 physical px (4 / 1.5 DIP here) and stays inside the selection.
        Assert.InRange(v.SourceRect.X - v.CardRect.X, 0, 4.0 / 1.5 + 0.001);
        Assert.InRange(v.SourceRect.Y - v.CardRect.Y, 0, 4.0 / 1.5 + 0.001);
        Assert.True(v.CardRect.X >= 0 && v.CardRect.Y >= 0);
        Assert.True(v.CardRect.Right <= 800 + 0.001 && v.CardRect.Bottom <= 600 + 0.001);
        Assert.True(v.CardRect.X <= v.SourceRect.X + 0.001 && v.CardRect.Y <= v.SourceRect.Y + 0.001);
        Assert.True(v.CardRect.Right >= v.SourceRect.Right - 0.001 && v.CardRect.Bottom >= v.SourceRect.Bottom - 0.001);
    }

    [Fact]
    public void BlockLayout_IsDpiInvariantWhenTheFrameIsScaledWithTheMonitor()
    {
        var style = new OcrOverlayStyle { FontSize = 26 };
        var oneX = new[] { new OcrTextBlock("原文", new IntRect(100, 100, 300, 60)) };
        var oneAndHalf = new[] { new OcrTextBlock("原文", new IntRect(150, 150, 450, 90)) };

        OcrBlockVisual a = OcrBlockLayout.Compute(oneX, new[] { "短句" }, 600, 300, style, 1.0, FakeMeasure)[0];
        OcrBlockVisual b = OcrBlockLayout.Compute(oneAndHalf, new[] { "短句" }, 900, 450, style, 1.5, FakeMeasure)[0];

        Assert.Equal(a.SourceRect, b.SourceRect);
        Assert.Equal(a.FontSizeDip, b.FontSizeDip, 3);
        Assert.Equal(26, a.FontSizeDip, 3);
        // Background padding is a physical-pixel constant (<= 4 px), so it scales with DPI in DIPs.
        Assert.Equal((a.SourceRect.X - a.CardRect.X) * 1.0, (b.SourceRect.X - b.CardRect.X) * 1.5, 3);
        Assert.Equal((a.SourceRect.Y - a.CardRect.Y) * 1.0, (b.SourceRect.Y - b.CardRect.Y) * 1.5, 3);
        Assert.Equal(4, (a.SourceRect.X - a.CardRect.X) * 1.0, 3);
    }

    [Fact]
    public void BlockLayout_UsesUserFontSizeWhenTheTranslationFits()
    {
        var style = new OcrOverlayStyle { FontSize = 26 };
        var blocks = new[] { new OcrTextBlock("Hello", new IntRect(40, 50, 300, 40)) };

        OcrBlockVisual v = OcrBlockLayout.Compute(blocks, new[] { "你好" }, 400, 300, style, 1.0, FakeMeasure)[0];

        Assert.Equal(26, v.FontSizeDip, 3);
        Assert.False(v.Expanded);
        Assert.Equal(v.SourceRect, v.TextRect);
        // pad = clamp(min(300,40)/12, 1, 4) = 3.333 px
        Assert.Equal(40 - 40 / 12.0, v.CardRect.X, 3);
    }

    [Fact]
    public void BlockLayout_ShrinksFontStepwiseButNeverBelowTwelve()
    {
        var style = new OcrOverlayStyle { FontSize = 26 };
        var blocks = new[] { new OcrTextBlock("x", new IntRect(40, 50, 100, 30)) };

        OcrBlockVisual v = OcrBlockLayout.Compute(blocks, new[] { new string('a', 10) }, 300, 300, style, 1.0, FakeMeasure)[0];

        // 16 DIP => 96 px wide, 19.2 px tall (fits); 17 DIP wraps to two lines => 40.8 px (does not fit).
        Assert.Equal(16, v.FontSizeDip, 3);
        Assert.InRange(v.FontSizeDip, 12, 26);
        Assert.False(v.Expanded);
        Assert.Equal(v.SourceRect.X, v.TextRect.X, 3);
        Assert.Equal(v.SourceRect.Y, v.TextRect.Y, 3);
        Assert.True(v.CardRect.Bottom <= 300 + 0.001);
    }

    [Fact]
    public void BlockLayout_WhenMinFontStillDoesNotFit_WrapsGrowsDownwardAndKeepsTwelve()
    {
        var style = new OcrOverlayStyle { FontSize = 26 };
        var blocks = new[] { new OcrTextBlock("x", new IntRect(40, 80, 100, 30)) };
        string longText = new('字', 60);

        OcrBlockVisual v = OcrBlockLayout.Compute(blocks, new[] { longText }, 300, 500, style, 1.0, FakeMeasure)[0];

        // 12 DIP: 60 * 7.2 = 432 px => 5 wrapped lines * 14.4 = 72 px > 30 px box.
        Assert.Equal(12, v.FontSizeDip, 3);
        Assert.True(v.Expanded);
        Assert.True(v.CardRect.Height >= 72 - 0.001);
        Assert.True(v.CardRect.Y <= 80);
        Assert.True(v.CardRect.Bottom >= 110);
        Assert.InRange(v.CardRect.Bottom, 0, 500.001);
        // The card still carries its <= 4px horizontal padding and grows vertically only.
        Assert.Equal(40 - 30 / 12.0, v.CardRect.X, 3);
        Assert.Equal(v.SourceRect.Width + 30 / 12.0 * 2, v.CardRect.Width, 3);
        Assert.True(v.TextRect.Height >= 72 - 0.01);
        Assert.True(v.TextRect.Y >= v.CardRect.Y && v.TextRect.Bottom <= v.CardRect.Bottom + 0.001);
    }

    [Fact]
    public void BlockLayout_BottomEdgeCard_ShiftsUpToStayInsideSelectionAndCoversTheBlock()
    {
        var style = new OcrOverlayStyle { FontSize = 26 };
        var blocks = new[] { new OcrTextBlock("x", new IntRect(40, 450, 100, 30)) };

        OcrBlockVisual v = OcrBlockLayout.Compute(blocks, new[] { new string('字', 60) }, 300, 500, style, 1.0, FakeMeasure)[0];

        Assert.True(v.Expanded);
        Assert.Equal(12, v.FontSizeDip, 3);
        Assert.True(v.CardRect.Y >= -0.001);
        Assert.True(v.CardRect.Bottom <= 500.001);
        Assert.True(v.CardRect.Bottom >= 480);
        Assert.True(v.CardRect.Y <= 450);
        Assert.True(v.CardRect.Bottom >= v.SourceRect.Bottom);
        Assert.True(v.TextRect.Height >= 72 - 0.01);
        Assert.True(v.TextRect.Y >= v.CardRect.Y && v.TextRect.Bottom <= v.CardRect.Bottom + 0.001);
    }

    [Fact]
    public void BlockLayout_EdgeCardsNeverLeaveTheSelection_AndEmptyBlocksAreSkipped()
    {
        var style = new OcrOverlayStyle { FontSize = 26 };
        var blocks = new[]
        {
            new OcrTextBlock("", new IntRect(0, 0, 40, 20)),
            new OcrTextBlock("top", new IntRect(0, 0, 40, 20)),
            new OcrTextBlock("right", new IntRect(280, 480, 20, 20)),
            new OcrTextBlock("outside", new IntRect(500, 500, 40, 20))
        };

        IReadOnlyList<OcrBlockVisual> visuals = OcrBlockLayout.Compute(
            blocks, new[] { "不应显示", "上", "右下", "外" }, 300, 500, style, 1.0, FakeMeasure);

        Assert.Equal(2, visuals.Count);
        Assert.Equal(1, visuals[0].Index);
        Assert.Equal(2, visuals[1].Index);
        foreach (OcrBlockVisual v in visuals)
        {
            Assert.True(v.CardRect.X >= -0.001 && v.CardRect.Y >= -0.001);
            Assert.True(v.CardRect.Right <= 300.001 && v.CardRect.Bottom <= 500.001);
            Assert.InRange(v.FontSizeDip, 12, 26);
        }
    }

    [Fact]
    public void BlockLayout_UsesSourceTextWhenTranslationIsMissing_AndHandlesFourLinesAt125Percent()
    {
        var style = new OcrOverlayStyle { FontSize = 26 };
        var blocks = new[]
        {
            new OcrTextBlock("一", new IntRect(10, 10, 100, 24)),
            new OcrTextBlock("二", new IntRect(10, 40, 100, 24)),
            new OcrTextBlock("三", new IntRect(10, 70, 100, 24)),
            new OcrTextBlock("四", new IntRect(10, 100, 100, 24))
        };

        IReadOnlyList<OcrBlockVisual> visuals = OcrBlockLayout.Compute(
            blocks, new[] { "一译", "二译", "", "四译" }, 400, 300, style, 1.25, FakeMeasure);

        Assert.Equal(4, visuals.Count);
        Assert.Equal("三", visuals[2].Text); // missing translation falls back to the source line
        Assert.Equal("四译", visuals[3].Text);
        foreach (OcrBlockVisual v in visuals)
        {
            Assert.InRange(v.FontSizeDip, 12, 26);
            Assert.True(v.CardRect.X >= -0.001 && v.CardRect.Y >= -0.001);
            Assert.True(v.CardRect.Right <= 400 / 1.25 + 0.001 && v.CardRect.Bottom <= 300 / 1.25 + 0.001);
        }
    }

    [Fact]
    public void BlockLayout_SmallerThanTwelveUserFontUsesThatCapAsItsOwnFloor()
    {
        var style = new OcrOverlayStyle { FontSize = 9 };
        var blocks = new[] { new OcrTextBlock("x", new IntRect(10, 10, 40, 200)) };

        OcrBlockVisual v = OcrBlockLayout.Compute(blocks, new[] { "短" }, 200, 300, style, 1.0, FakeMeasure)[0];
        Assert.Equal(9, v.FontSizeDip, 3);
        Assert.False(v.Expanded);
    }

    [Fact]
    public void BlockLayout_RejectsEmptyInputAndInvalidRegion()
    {
        var style = new OcrOverlayStyle { FontSize = 26 };
        Assert.Empty(OcrBlockLayout.Compute(Array.Empty<OcrTextBlock>(), null, 300, 200, style, 1.0, FakeMeasure));
        Assert.Empty(OcrBlockLayout.Compute(new[] { new OcrTextBlock("x", new IntRect(1, 1, 10, 10)) }, null, 0, 200, style, 1.0, FakeMeasure));
        Assert.Empty(OcrBlockLayout.Compute(new[] { new OcrTextBlock("x", new IntRect(1, 1, 10, 10)) }, null, 300, 0, style, 1.0, FakeMeasure));
        // Invalid DPI scale degrades to 1.0 instead of throwing or producing NaN rectangles.
        OcrBlockVisual v = OcrBlockLayout.Compute(new[] { new OcrTextBlock("x", new IntRect(10, 10, 100, 30)) }, new[] { "短" }, 300, 200, style, 0, FakeMeasure)[0];
        Assert.Equal(10, v.SourceRect.X, 3);
    }

    [Fact]
    public void BlockLayout_WithRealWpfTextMeasure_FitsShortJapaneseAtCapAndGrowsLongWrappedText()
    {
        var style = new OcrOverlayStyle { FontSize = 26, FontFamily = "Microsoft YaHei UI" };
        var blocks = new[] { new OcrTextBlock("セーブしてください", new IntRect(20, 20, 360, 48)) };

        OcrBlockVisual shortLine = OcrBlockLayout.Compute(blocks, new[] { "请保存" }, 420, 200, style, 1.0)[0];
        Assert.Equal(26, shortLine.FontSizeDip, 3);
        Assert.False(shortLine.Expanded);

        OcrBlockVisual longLine = OcrBlockLayout.Compute(blocks, new[] { new string('请', 120) }, 420, 400, style, 1.0)[0];
        Assert.InRange(longLine.FontSizeDip, 12, 26);
        Assert.True(longLine.Expanded);
        Assert.True(longLine.CardRect.Y >= -0.001 && longLine.CardRect.Bottom <= 400.001);
        Assert.True(longLine.CardRect.Right <= 420.001);
    }

    // ------------------------------------------------------------------ batch translation plan

    [Fact]
    public void TranslationBatch_DeduplicatesSourcesAndExpandsResultsBackToEveryBlock()
    {
        OcrTranslationPlan plan = OcrTranslationBatch.Plan(new[] { "A", "B", "A", "C", "B" });

        Assert.Equal(new[] { "A", "B", "C" }, plan.UniqueSources);
        Assert.Equal(new[] { 0, 1, 0, 2, 1 }, plan.SourceIndexes);

        string[] expanded = OcrTranslationBatch.Expand(plan, new[] { "甲", "乙", "丙" });
        Assert.Equal(new[] { "甲", "乙", "甲", "丙", "乙" }, expanded);
        Assert.Empty(OcrTranslationBatch.Expand(OcrTranslationBatch.Plan(Array.Empty<string>()), Array.Empty<string>()));
    }
}
