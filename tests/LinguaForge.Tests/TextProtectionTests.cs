namespace LinguaForge.Tests;

public sealed class TextProtectionTests
{
    [Fact]
    public void Glossary_LongestTermWins_AndRestoreReturnsTarget()
    {
        var entries = new[]
        {
            new GlossaryEntry { Source = "魔法使い", Target = "魔法师", Enabled = true, CaseSensitive = true },
            new GlossaryEntry { Source = "魔法", Target = "魔术", Enabled = true, CaseSensitive = true }
        };
        var prepared = TextProtector.Prepare("魔法使いと魔法", entries);
        Assert.DoesNotContain("魔法", prepared.Text);
        Assert.Equal(2, prepared.Tokens.Count);
        Assert.Equal("转 魔法师と魔术", prepared.Restore("转 " + prepared.Text));
    }

    [Fact]
    public void Glossary_DisabledEntry_IsNotApplied_AndCaseOptionIsHonored()
    {
        var disabled = new GlossaryEntry { Source = "Health", Target = "生命值", Enabled = false, CaseSensitive = true };
        var plain = TextProtector.Prepare("Health", new[] { disabled });
        Assert.Equal("Health", plain.Text);
        Assert.Empty(plain.Tokens);

        var insensitive = new GlossaryEntry { Source = "Health", Target = "生命值", Enabled = true, CaseSensitive = false };
        var masked = TextProtector.Prepare("HEALTH and health", new[] { insensitive });
        Assert.Equal(2, masked.Tokens.Count);
        Assert.Equal("生命值 and 生命值", masked.Restore(masked.Text));

        var sensitive = new GlossaryEntry { Source = "Health", Target = "生命值", Enabled = true, CaseSensitive = true };
        var onlyExact = TextProtector.Prepare("Health and health", new[] { sensitive });
        Assert.Single(onlyExact.Tokens);
        Assert.Equal("生命值 and health", onlyExact.Restore(onlyExact.Text));
    }

    [Fact]
    public void StructuralTokens_AreProtectedAndRestored_WithoutTranslation()
    {
        const string original = "<color=#ff0000>HP +10</color> {0} https://example.com/a?b=1 100%";
        var prepared = TextProtector.Prepare(original, Array.Empty<GlossaryEntry>());
        Assert.True(prepared.Tokens.Count >= 4);
        Assert.DoesNotContain("<color=", prepared.Text);
        Assert.DoesNotContain("https://", prepared.Text);
        Assert.DoesNotContain("{0}", prepared.Text);
        Assert.Equal(original, prepared.Restore(prepared.Text));
        Assert.Throws<TranslationProviderException>(() => prepared.Restore("译文丢掉了所有占位符"));
        Assert.False(TextProtector.NeedsTranslation("！？… 123"));
        Assert.True(TextProtector.NeedsTranslation("こんにちは"));
    }

    [Fact]
    public void Glossary_DigitTerm_DoesNotCorruptStructuralPlaceholder()
    {
        // Regression for F-14: the old implementation masked structural placeholders first and then let
        // the glossary regex "0" rewrite the digit inside ⟦0⟧, producing ⟦⟦1⟧⟧ and an unrestorable token.
        var entries = new[]
        {
            new GlossaryEntry { Source = "0", Target = "零", Enabled = true, CaseSensitive = true }
        };
        var prepared = TextProtector.Prepare("{0}", entries);

        Assert.Equal("⟦0⟧", prepared.Text);
        Assert.Single(prepared.Tokens);
        Assert.Equal("{0}", Assert.Single(prepared.Tokens).Value);
        Assert.Equal("译 {0}", prepared.Restore("译 " + prepared.Text));
        Assert.DoesNotContain("零", prepared.Restore("译 " + prepared.Text));
    }

    [Fact]
    public void Glossary_AppliesOutsideStructuralTokens_WithoutTouchingThem()
    {
        const string original = "<color=#ff0000>HP</color> {0}";
        var entries = new[]
        {
            new GlossaryEntry { Source = "0", Target = "零", Enabled = true, CaseSensitive = true },
            new GlossaryEntry { Source = "HP", Target = "生命值", Enabled = true, CaseSensitive = true }
        };
        var prepared = TextProtector.Prepare(original, entries);

        Assert.Equal(4, prepared.Tokens.Count); // open tag, close tag, {0}, HP
        Assert.Equal("<color=#ff0000>生命值</color> {0}", prepared.Restore(prepared.Text));
        Assert.DoesNotContain("零", prepared.Text);
    }

    [Fact]
    public void Glossary_LaterTerm_DoesNotRewriteDigitsInsideEarlierGlossaryToken()
    {
        var entries = new[]
        {
            new GlossaryEntry { Source = "魔法", Target = "法术", Enabled = true, CaseSensitive = true },
            new GlossaryEntry { Source = "0", Target = "零", Enabled = true, CaseSensitive = true }
        };
        var prepared = TextProtector.Prepare("魔法", entries);

        Assert.Single(prepared.Tokens);
        Assert.Equal("法术", Assert.Single(prepared.Tokens).Value);
        Assert.Equal("译 法术", prepared.Restore("译 " + prepared.Text));
    }

    [Fact]
    public void StructuralTags_AreSingleOpaqueTokens_AndNeverNestPlaceholders()
    {
        const string original = "<a href=\"https://example.com/a?b=1\">link</a>";
        var prepared = TextProtector.Prepare(original, Array.Empty<GlossaryEntry>());

        Assert.DoesNotContain("<a", prepared.Text);
        Assert.Contains("link", prepared.Text);
        Assert.Equal(original, prepared.Restore(prepared.Text));
        Assert.All(prepared.Tokens.Values, value => Assert.DoesNotContain("⟦", value));
    }

    [Fact]
    public void SourceTextContainingPlaceholderLikeSequence_IsPreserved()
    {
        const string original = "⟦0⟧ {0}";
        var prepared = TextProtector.Prepare(original, Array.Empty<GlossaryEntry>());

        Assert.Single(prepared.Tokens);
        Assert.DoesNotContain("⟦0⟧", prepared.Tokens.Keys);
        Assert.Equal(original, prepared.Restore(prepared.Text));
    }

    [Fact]
    public void GlossaryTargetContainingPlaceholderLikeText_DoesNotShadowStructuralTokens()
    {
        var entries = new[]
        {
            new GlossaryEntry { Source = "魔法", Target = "⟦0⟧", Enabled = true, CaseSensitive = true }
        };
        var prepared = TextProtector.Prepare("魔法 {0}", entries);

        Assert.Equal(2, prepared.Tokens.Count);
        Assert.Equal("⟦0⟧ {0}", prepared.Restore(prepared.Text));
        Assert.Contains("⟦0⟧", prepared.Tokens.Values);
    }
}
