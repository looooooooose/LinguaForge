using System.Text.Json.Serialization;

namespace LinguaForge;

/// <summary>Persistent application settings. API keys are stored encrypted, never in plain text.</summary>
public sealed class AppSettings
{
    public int Port { get; set; } = 17635;
    public string ApiToken { get; set; } = "";
    public string SourceLanguage { get; set; } = "ja";
    public string TargetLanguage { get; set; } = "zh-CN";
    // Per-game incremental translation memory (LinguaForge\memory under the game directory).
    public bool UseIncrementalMemory { get; set; } = true;
    // Only translate the new suffix; optionally give the previous sentence as read-only context.
    public bool IncludePreviousContext { get; set; }
    public string ActiveProviderId { get; set; } = "local-qwen";
    public List<ProviderProfile> Providers { get; set; } = new();

    // Live OCR defaults (Windows OCR recognizer language tags).
    public string OcrLanguage { get; set; } = "ja-JP";
    public string OcrProjectId { get; set; } = "ocr-live";
    public int OcrPollIntervalMs { get; set; } = 350;
    public double OcrChangeThreshold { get; set; } = 0.018;
    public double OcrFontSize { get; set; } = 26;
    // "bubble" keeps the v0.11 below/above caption; "inplace" paints per-line
    // translated cards over the original OCR blocks.
    public string OcrDisplayMode { get; set; } = "bubble";
    public string OcrFontFamily { get; set; } = "Microsoft YaHei UI";
    public string OcrTextColor { get; set; } = "#FFF6FAFC";
    public string OcrBackgroundColor { get; set; } = "#F21A2B36";
    public double OcrBackgroundOpacity { get; set; } = 0.94;
    public int OcrTextDifferenceThreshold { get; set; } = 3;

    public static AppSettings CreateDefault()
    {
        var s = new AppSettings
        {
            ApiToken = Security.NewToken(),
            Providers = new List<ProviderProfile>
            {
                new()
                {
                    Id = "local-qwen", Name = "本地 AI · Strata/Qwen（OpenAI 兼容）", Kind = ProviderKinds.OpenAiCompatible,
                    BaseUrl = "http://127.0.0.1:8080/v1", Model = "qwen4-35b-a3b-ud-iq4_xs", TimeoutSeconds = 180
                },
                new()
                {
                    Id = "remote-openai", Name = "远程 API · OpenAI 兼容（自填 Key）", Kind = ProviderKinds.OpenAiCompatible,
                    BaseUrl = "https://api.deepseek.com/v1", Model = "deepseek-chat", TimeoutSeconds = 120
                },
                new()
                {
                    Id = "libre-local", Name = "LibreTranslate · 本地/自托管", Kind = ProviderKinds.LibreTranslate,
                    BaseUrl = "http://127.0.0.1:5000", TimeoutSeconds = 120
                }
            }
        };
        return s;
    }

    public ProviderProfile? FindProvider(string? id) => Providers.FirstOrDefault(p => p.Id == id);

    [JsonIgnore]
    public ProviderProfile? ActiveProvider => FindProvider(ActiveProviderId) ?? Providers.FirstOrDefault();
}

public static class ProviderKinds
{
    public const string OpenAiCompatible = "openai";
    public const string LibreTranslate = "libre";
}

public sealed class ProviderProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新翻译途径";
    public string Kind { get; set; } = ProviderKinds.OpenAiCompatible;
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string ApiKeyProtected { get; set; } = "";
    public double Temperature { get; set; } = 0.2;
    public int TimeoutSeconds { get; set; } = 120;
}

public sealed class TranslationEntry
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string SourceLanguage { get; set; } = "";
    public string TargetLanguage { get; set; } = "";
    public string Source { get; set; } = "";
    public string Translation { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public bool Manual { get; set; }
    public string UpdatedAt { get; set; } = "";

    [JsonIgnore] public string Origin => Manual ? "人工" : "自动";
    [JsonIgnore] public string Direction => $"{SourceLanguage} → {TargetLanguage}";
}

public sealed class GlossaryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public string Note { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool CaseSensitive { get; set; } = true;

    [JsonIgnore] public string State => Enabled ? "启用" : "停用";
}

public sealed class InstalledFile
{
    public string RelativePath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string? BackupPath { get; set; }
}

public sealed class InstallRecord
{
    public string GamePath { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string RuntimePack { get; set; } = "";
    public string Backend { get; set; } = "";
    public string Architecture { get; set; } = "";
    public string InstalledAt { get; set; } = "";
    public List<InstalledFile> Files { get; set; } = new();
}

public sealed class XunityRequest
{
    public string? from { get; set; }
    public string? to { get; set; }
    public string[]? texts { get; set; }
    public string? token { get; set; }
}

public sealed class OcrRegion
{
    public IntPtr TargetHwnd { get; set; }
    public string TargetTitle { get; set; } = "";
    public int RelativeX { get; set; }
    public int RelativeY { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

public sealed record WindowInfo(IntPtr Hwnd, string Title, string ProcessName, RectD Bounds)
{
    public string Display => $"{Title}  —  {ProcessName}  [{Bounds.Width}×{Bounds.Height}]";
    public override string ToString() => Display;
}

public readonly record struct RectD(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

public readonly record struct IntRect(int X, int Y, int Width, int Height);
