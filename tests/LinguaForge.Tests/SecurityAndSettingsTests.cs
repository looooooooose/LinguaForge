using System.Text.RegularExpressions;

namespace LinguaForge.Tests;

public sealed class SecurityAndSettingsTests
{
    [Fact]
    public void Dpapi_RoundTrips_AndDoesNotStorePlaintext()
    {
        string plain = "unit-test-not-a-real-key-" + Guid.NewGuid().ToString("N");
        string stored = Security.Protect(plain);
        Assert.StartsWith("dpapi:", stored);
        Assert.DoesNotContain(plain, stored);
        Assert.Equal(plain, Security.Unprotect(stored));
        Assert.Equal("", Security.Unprotect("not-a-dpapi-string"));
    }

    [Fact]
    public void Settings_PersistTokenAndProfiles_AcrossRestart()
    {
        using var temp = new TempDir();
        var first = new SettingsStore(temp.Path);
        Assert.True(File.Exists(Path.Combine(temp.Path, "settings.json")));
        string token = first.Value.ApiToken;
        Assert.Matches("^[0-9a-f]{48}$", token);
        Assert.Equal(3, first.Value.Providers.Count);
        Assert.NotNull(first.Value.ActiveProvider);

        first.Value.SourceLanguage = "en";
        first.Value.Port = 18080;
        first.Save();
        string savedJson = File.ReadAllText(Path.Combine(temp.Path, "settings.json"));
        Assert.DoesNotContain("\"ActiveProvider\":", savedJson);
        Assert.Contains("本地 AI", savedJson);

        var second = new SettingsStore(temp.Path);
        Assert.Equal(token, second.Value.ApiToken);
        Assert.Equal("en", second.Value.SourceLanguage);
        Assert.Equal(18080, second.Value.Port);
        Assert.Equal(first.Value.Providers.Select(p => p.Id), second.Value.Providers.Select(p => p.Id));
    }
}
