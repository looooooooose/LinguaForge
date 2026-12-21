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
}
