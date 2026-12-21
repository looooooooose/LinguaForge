namespace LinguaForge.Tests;

public sealed class TranslationMemoryTests
{
    [Fact]
    public void RememberAuto_PersistsAcrossInstances_AndManualEditWins()
    {
        using var temp = new TempDir();
        var store = new TranslationStore(temp.Path);
        store.RememberAuto("g1", "ja", "zh-CN", "こんにちは", "你好", "本地模型", "qwen-test");
        Assert.Equal(1, store.Count);
        var entry = store.Find("g1", "ja", "zh-CN", "こんにちは");
        Assert.NotNull(entry);
        Assert.False(entry!.Manual);
        Assert.Equal("你好", entry.Translation);
        Assert.Equal("自动", entry.Origin);

        var reopened = new TranslationStore(temp.Path);
        var loaded = reopened.Find("g1", "ja", "zh-CN", "こんにちは");
        Assert.NotNull(loaded);
        Assert.Equal("你好", loaded!.Translation);
        Assert.True(reopened.SaveManual(loaded.Id, "您好"));

        reopened.RememberAuto("g1", "ja", "zh-CN", "こんにちは", "被覆盖的自动译文", "另一个", "other");
        var after = reopened.Find("g1", "ja", "zh-CN", "こんにちは");
        Assert.NotNull(after);
        Assert.Equal("您好", after!.Translation);
        Assert.True(after.Manual);
        Assert.Equal("manual", after.Provider);

        var reopenedAgain = new TranslationStore(temp.Path);
        var persisted = reopenedAgain.Find("g1", "ja", "zh-CN", "こんにちは");
        Assert.NotNull(persisted);
        Assert.True(persisted!.Manual);
        Assert.Equal("您好", persisted.Translation);
        Assert.False(reopenedAgain.SaveManual("missing-id", "x"));
    }

    [Fact]
    public void LineEndings_ShareTheSameEntry_AndClearAutoKeepsManual()
    {
        using var temp = new TempDir();
        var store = new TranslationStore(temp.Path);
        store.RememberAuto("g1", "ja", "zh-CN", "一行\r\n二行", "第一行\n第二行", "p", "m");
        Assert.NotNull(store.Find("g1", "ja", "zh-CN", "一行\n二行"));
        var manualHit = store.Find("g1", "ja", "zh-CN", "一行\n二行")!;
        Assert.True(store.SaveManual(manualHit.Id, "人工两行"));
        store.RememberAuto("g1", "ja", "zh-CN", "別の文", "另一个句子", "p", "m");
        store.RememberAuto("g2", "ja", "zh-CN", "別の文", "另一个游戏", "p", "m");

        var removed = store.ClearAuto();
        Assert.Equal(2, removed);
        Assert.Equal(1, store.Count);
        Assert.NotNull(store.Find("g1", "ja", "zh-CN", "一行\n二行"));
        Assert.True(store.Find("g1", "ja", "zh-CN", "一行\n二行")!.Manual);
        Assert.Null(store.Find("g1", "ja", "zh-CN", "別の文"));
        Assert.True(store.Delete(manualHit.Id));
        Assert.Equal(0, store.Count);
        Assert.False(store.Delete(manualHit.Id));
    }

    [Fact]
    public void Glossary_AddUpdateDelete_PersistsInSqlite()
    {
        using var temp = new TempDir();
        var glossary = new GlossaryStore(temp.Path);
        var added = glossary.Add("魔法", "法术", "统一用词", true, true);
        Assert.Single(glossary.Snapshot());
        Assert.True(glossary.Update(added.Id, "魔法", "魔法术", "改译名", false, false));
        var reopened = new GlossaryStore(temp.Path);
        var entry = Assert.Single(reopened.Snapshot());
        Assert.Equal("魔法术", entry.Target);
        Assert.Equal("改译名", entry.Note);
        Assert.False(entry.Enabled);
        Assert.False(entry.CaseSensitive);
        Assert.Throws<ArgumentException>(() => reopened.Add(" ", "空原文", null, true, true));
        Assert.True(reopened.Delete(added.Id));
        Assert.Empty(reopened.Snapshot());
        Assert.False(reopened.Delete(added.Id));
    }
}
