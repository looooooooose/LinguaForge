using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LinguaForge;

/// <summary>
/// Pure text rules for the per-game incremental translation memory. Kept separate from storage so the
/// safe-prefix boundary can be unit-tested without touching the file system.
/// </summary>
public static class ProjectMemoryText
{
    private static readonly Regex HorizontalWhitespace = new("[ \\t]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Canonical matching form: CRLF/CR become LF, runs of spaces/tabs collapse to one space, outer
    /// whitespace is trimmed. Punctuation, newlines inside the text and placeholders are preserved.
    /// </summary>
    public static string NormalizeSource(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        normalized = HorizontalWhitespace.Replace(normalized, " ");
        return normalized.Trim();
    }

    /// <summary>
    /// Whether a confirmed view may be reused as a translation prefix. The text must end in a sentence
    /// terminator (。！？!?… or an ellipsis run of dots), optionally followed by closing quotes/brackets.
    /// A literal trailing newline is also a boundary. Deliberately conservative: commas, particles,
    /// single ASCII periods, half words, half placeholders and half tags are never boundaries.
    /// </summary>
    public static bool IsSafePrefixBoundary(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        // A raw newline at the end is a complete dialogue/line boundary. Stored views are normalized
        // and trimmed, so the Plan step also accepts a newline directly after a confirmed view.
        if (text.EndsWith('\n')) return true;
        string s = NormalizeSource(text);
        if (s.Length == 0) return false;
        int end = s.Length - 1;
        while (end >= 0 && IsClosingMark(s[end])) end--;
        if (end < 0) return false;
        char c = s[end];
        if (c is '。' or '！' or '？' or '!' or '?' or '…') return true;
        return c == '.' && end > 0 && s[end - 1] == '.';
    }

    private static bool IsClosingMark(char c) =>
        c is '」' or '』' or '”' or '’' or '）' or ')' or ']' or '】' or '》' or '〉' or '］' or '｝' or '}'
            or '"' or '\'' or '»' or '›' or '〕' or '〗' or '〙' or '〛';
}

/// <summary>Layout and stable identity helpers for the portable per-game memory directory.</summary>
public static class ProjectMemoryLayout
{
    private static readonly Regex ProjectIdPattern = new(@"\A[A-Za-z0-9_-]{1,80}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions ProjectJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public static bool IsValidProjectId(string? projectId)
        => !string.IsNullOrEmpty(projectId) && ProjectIdPattern.IsMatch(projectId);

    /// <summary>&lt;gameDir&gt;\LinguaForge\project.json</summary>
    public static string ProjectFilePath(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) throw new ArgumentException("游戏目录不能为空。", nameof(gameDir));
        return Path.Combine(gameDir, "LinguaForge", "project.json");
    }

    /// <summary>&lt;gameDir&gt;\LinguaForge\memory</summary>
    public static string MemoryDirectory(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) throw new ArgumentException("游戏目录不能为空。", nameof(gameDir));
        return Path.Combine(gameDir, "LinguaForge", "memory");
    }

    /// <summary>Read the stable project id from an existing valid project.json; null if absent/damaged/invalid.</summary>
    public static string? ReadProjectId(string gameDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(gameDir)) return null;
            string path = ProjectFilePath(gameDir);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 256 * 1024) return null;
            string json = File.ReadAllText(path, Encoding.UTF8);
            var project = JsonSerializer.Deserialize<ProjectFileDto>(json, ProjectJsonOptions);
            return project != null && IsValidProjectId(project.ProjectId) ? project.ProjectId : null;
        }
        catch
        {
            return null;
        }
    }

    internal static string? ReadGameName(string gameDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(gameDir)) return null;
            string path = ProjectFilePath(gameDir);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 256 * 1024) return null;
            string json = File.ReadAllText(path, Encoding.UTF8);
            var project = JsonSerializer.Deserialize<ProjectFileDto>(json, ProjectJsonOptions);
            return string.IsNullOrWhiteSpace(project?.GameName) ? null : project!.GameName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Create LinguaForge\project.json once and return the effective project id. An existing valid
    /// project.json is never overwritten (the existing id wins); a damaged/invalid one is backed up
    /// before being replaced. Returns the id stored in the file.
    /// </summary>
    public static string EnsureProject(string gameDir, string projectId, string gameName)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) throw new ArgumentException("游戏目录不能为空。", nameof(gameDir));
        if (!IsValidProjectId(projectId))
            throw new ArgumentException("项目 ID 只能包含字母、数字、下划线和连字符（1-80 个字符）。", nameof(projectId));

        string root = Path.Combine(gameDir, "LinguaForge");
        string path = ProjectFilePath(gameDir);
        lock (Gate)
        {
            string? existing = ReadProjectId(gameDir);
            if (existing != null) return existing;

            Directory.CreateDirectory(root);
            if (File.Exists(path))
            {
                try
                {
                    string backup = path + ".bad-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6];
                    File.Copy(path, backup, false);
                }
                catch { /* best effort backup; an invalid project.json may still be replaced */ }
            }

            var dto = new ProjectFileDto
            {
                Version = 1,
                ProjectId = projectId,
                GameName = gameName ?? "",
                CreatedAt = NowIso()
            };
            string json = JsonSerializer.Serialize(dto, ProjectJsonOptions) + "\n";
            WriteAtomic(path, json);
            return projectId;
        }
    }

    internal static string NowIso() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static void WriteAtomic(string path, string content)
    {
        string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            File.Move(temp, path, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private sealed class ProjectFileDto
    {
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("projectId")] public string? ProjectId { get; set; }
        [JsonPropertyName("gameName")] public string? GameName { get; set; }
        [JsonPropertyName("createdAt")] public string? CreatedAt { get; set; }
    }
}

/// <summary>One portable memory file discovered under an installed game directory.</summary>
public sealed record ProjectMemoryFileInfo(string FilePath, string GameName, string From, string To)
{
    public string ProjectId { get; init; } = "";
}

/// <summary>Read-only unit record for UI/tests.</summary>
public sealed record ProjectMemoryUnit(
    string Id,
    string Text,
    string Translation,
    string Status,
    string Provider,
    string Model,
    string CreatedAt,
    string UpdatedAt)
{
    public bool Manual => string.Equals(Status, "manual", StringComparison.Ordinal);
}

/// <summary>Read-only view (an actually displayed full string) with its composed translation.</summary>
public sealed record ProjectMemoryView(
    string Id,
    string Text,
    IReadOnlyList<string> Parts,
    bool Derived,
    string Translation,
    string UpdatedAt);

/// <summary>Unified export row: Type is "unit" or "view".</summary>
public sealed record ProjectMemoryEntry(
    string Type,
    string Id,
    string Text,
    string Translation,
    string Status,
    IReadOnlyList<string> Parts,
    bool Derived,
    string Provider,
    string Model,
    string CreatedAt,
    string UpdatedAt)
{
    public bool Manual => string.Equals(Status, "manual", StringComparison.Ordinal);
}

/// <summary>
/// Result of planning a complete source string. ExactHit=true → CachedTranslation/ExactViewId
/// (or ExactUnitId) are valid. Otherwise HasIncrement=true → PrefixTranslation + PrefixViewId +
/// PrefixUnitIds + non-empty Delta (the suffix of the normalized source, boundary whitespace included).
/// </summary>
public sealed class ProjectMemoryPlan
{
    public string Source { get; init; } = "";
    public string? CachedTranslation { get; init; }
    public bool ExactHit { get; init; }
    public string? PrefixTranslation { get; init; }
    public string? PrefixViewId { get; init; }
    public string Delta { get; init; } = "";
    public bool HasIncrement { get; init; }
    public IReadOnlyList<string> PrefixUnitIds { get; init; } = Array.Empty<string>();
    public string? ExactViewId { get; init; }

    // Extra traceability fields (optional for callers).
    public string? ExactUnitId { get; init; }
    public string? PrefixText { get; init; }
    public string BucketFilePath { get; init; } = "";
}

/// <summary>Convenience view over Plan: Kind = "view-exact" | "unit-exact" | "prefix".</summary>
public sealed class ProjectMemoryLookup
{
    public string Source { get; init; } = "";
    public string Kind { get; init; } = "";
    public string? Translation { get; init; }
    public ProjectMemoryPlan? Plan { get; init; }
    public string? ViewId { get; init; }
    public string? UnitId { get; init; }
    public string? PrefixViewId { get; init; }
    public string? PrefixTranslation { get; init; }
    public string? Delta { get; init; }
    public bool ExactHit => Plan?.ExactHit == true;
}

/// <summary>
/// Resolves installed games to their per-game memory files. Open returns null when no installed game
/// (with an existing directory) matches projectId, so the coordinator can fall back to SQLite.
/// </summary>
public sealed class ProjectMemoryManager
{
    private readonly InstallRegistry _installs;

    public ProjectMemoryManager(InstallRegistry installs)
        => _installs = installs ?? throw new ArgumentNullException(nameof(installs));

    public ProjectMemoryBucket? Open(string projectId, string from, string to)
        => TryOpen(projectId, from, to, out var bucket, out _) ? bucket : null;

    public bool TryOpen(string projectId, string from, string to, out ProjectMemoryBucket? bucket, out string? error)
    {
        bucket = null;
        error = null;
        if (!ProjectMemoryLayout.IsValidProjectId(projectId))
        {
            error = "项目 ID 不合法。";
            return false;
        }
        string? gamePath = FindGameDirectory(projectId!);
        if (gamePath == null)
        {
            error = "未找到该项目的已安装游戏目录。";
            return false;
        }
        try
        {
            string fullGameDir = Path.GetFullPath(gamePath);
            string gameName = ProjectMemoryLayout.ReadGameName(fullGameDir) ?? DefaultGameName(fullGameDir);
            string projectFileId = ProjectMemoryLayout.ReadProjectId(fullGameDir) ?? projectId!;
            string effectiveId = ProjectMemoryLayout.EnsureProject(fullGameDir, projectFileId, gameName);
            string memoryDir = ProjectMemoryLayout.MemoryDirectory(fullGameDir);
            Directory.CreateDirectory(memoryDir);

            string fromToken = ProjectMemoryBucket.SafeLanguageToken(from);
            string toToken = ProjectMemoryBucket.SafeLanguageToken(to);
            string fileName = fromToken + "-to-" + toToken + ".jsonl";
            string memoryFull = Path.GetFullPath(memoryDir);
            string fileFull = Path.GetFullPath(Path.Combine(memoryDir, fileName));
            if (!fileFull.StartsWith(memoryFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                error = "记忆文件路径越界。";
                return false;
            }

            bucket = ProjectMemoryBucket.OpenInternal(fileFull, effectiveId, gameName, fromToken, toToken);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
        {
            error = ex.Message;
            bucket = null;
            return false;
        }
    }

    /// <summary>All existing memory files of installed games, including files not yet opened this run.</summary>
    public IReadOnlyList<ProjectMemoryFileInfo> EnumerateFiles()
    {
        var results = new List<ProjectMemoryFileInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<InstallRecord> records;
        try { records = _installs.Snapshot(); }
        catch { records = new List<InstallRecord>(); }

        foreach (var record in records)
        {
            string? gamePath = record.GamePath;
            if (!IsExistingDirectory(gamePath)) continue;
            string gameDir;
            try { gameDir = Path.GetFullPath(gamePath!); }
            catch { continue; }
            string memoryDir = ProjectMemoryLayout.MemoryDirectory(gameDir);
            if (!Directory.Exists(memoryDir)) continue;
            string gameName = ProjectMemoryLayout.ReadGameName(gameDir) ?? DefaultGameName(gameDir);
            string recordProjectId = ProjectMemoryLayout.ReadProjectId(gameDir) ?? record.ProjectId ?? "";

            string[] files;
            try { files = Directory.GetFiles(memoryDir, "*.jsonl", SearchOption.TopDirectoryOnly); }
            catch { continue; }
            foreach (string file in files)
            {
                string full;
                try { full = Path.GetFullPath(file); }
                catch { continue; }
                if (!seen.Add(full)) continue;

                string from;
                string to;
                string fileProjectId = recordProjectId;
                if (ProjectMemoryBucket.TryReadMeta(full, out string metaProjectId, out from, out to))
                {
                    fileProjectId = metaProjectId;
                }
                else if (!TryParseMemoryFileName(Path.GetFileName(full), out from, out to))
                {
                    continue;
                }
                results.Add(new ProjectMemoryFileInfo(full, gameName, from, to) { ProjectId = fileProjectId });
            }
        }
        return results
            .OrderBy(f => f.GameName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Open every existing memory file of every installed game (read-only discovery + lazy load).</summary>
    public IReadOnlyList<ProjectMemoryBucket> OpenAll()
    {
        var list = new List<ProjectMemoryBucket>();
        foreach (var info in EnumerateFiles())
        {
            try
            {
                string projectId = ProjectMemoryLayout.IsValidProjectId(info.ProjectId) ? info.ProjectId : "unknown";
                list.Add(ProjectMemoryBucket.OpenInternal(
                    info.FilePath,
                    projectId,
                    info.GameName,
                    ProjectMemoryBucket.SafeLanguageToken(info.From),
                    ProjectMemoryBucket.SafeLanguageToken(info.To)));
            }
            catch { /* an unreadable file must not hide the other games */ }
        }
        return list;
    }

    private string? FindGameDirectory(string projectId)
    {
        var records = _installs.Snapshot();
        foreach (var record in records)
        {
            if (string.Equals(record.ProjectId, projectId, StringComparison.OrdinalIgnoreCase) && IsExistingDirectory(record.GamePath))
                return record.GamePath;
        }
        // Portability: a copied/moved game directory may be re-registered under a fresh record id; the
        // project.json inside the game folder is the stable identity, so accept that as a fallback.
        foreach (var record in records)
        {
            if (!IsExistingDirectory(record.GamePath)) continue;
            try
            {
                string? id = ProjectMemoryLayout.ReadProjectId(record.GamePath);
                if (string.Equals(id, projectId, StringComparison.OrdinalIgnoreCase)) return record.GamePath;
            }
            catch { }
        }
        return null;
    }

    private static bool IsExistingDirectory(string? path)
    {
        try { return !string.IsNullOrWhiteSpace(path) && Directory.Exists(path); }
        catch { return false; }
    }

    private static string DefaultGameName(string gameDir)
    {
        try
        {
            string trimmed = Path.TrimEndingDirectorySeparator(gameDir);
            string name = Path.GetFileName(trimmed);
            return string.IsNullOrEmpty(name) ? gameDir : name;
        }
        catch { return gameDir; }
    }

    private static bool TryParseMemoryFileName(string fileName, out string from, out string to)
    {
        from = "";
        to = "";
        if (!fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) return false;
        string stem = fileName[..^6];
        int index = stem.IndexOf("-to-", StringComparison.Ordinal);
        if (index <= 0) return false;
        from = stem[..index];
        to = stem[(index + 4)..];
        return from.Length > 0 && to.Length > 0;
    }
}

/// <summary>
/// One per-(project, source language, target language) JSONL memory. Thread-safe across instances
/// that point at the same file: every operation takes a per-path lock, reloads when the file changed
/// on disk, and writes atomically via a temp file + Move. Views are derived from unit translations,
/// so manual unit edits are reflected immediately without rewriting stored view translations.
/// </summary>
public sealed class ProjectMemoryBucket
{
    private const int MaxLineLength = 4 * 1024 * 1024;

    private static readonly ConcurrentDictionary<string, object> PathGates = new(StringComparer.OrdinalIgnoreCase);
    // In-process write generations complement the file fingerprint: even on file systems with a coarse
    // timestamp resolution, a bucket instance notices writes made through another bucket instance.
    private static readonly ConcurrentDictionary<string, long> PathRevisions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private readonly object _sync;
    private Dictionary<string, UnitState> _units = new(StringComparer.Ordinal);
    private Dictionary<string, UnitState> _unitByText = new(StringComparer.Ordinal);
    private Dictionary<string, ViewState> _views = new(StringComparer.Ordinal);
    private Dictionary<string, ViewState> _viewByText = new(StringComparer.Ordinal);
    private int _nextUnitNumber = 1;
    private int _nextViewNumber = 1;
    private string _metaCreatedAt = "";
    private bool _fileExists;
    private long _fileLength;
    private long _fileWriteTicks;
    private long _knownRevision;
    private int _corruptLineCount;
    private string? _lastBackupPath;

    private ProjectMemoryBucket(string filePath, string projectId, string gameName, string from, string to)
    {
        FilePath = filePath;
        ProjectId = projectId;
        GameName = gameName;
        From = from;
        To = to;
        _sync = PathGates.GetOrAdd(filePath, _ => new object());
    }

    public string FilePath { get; }
    public string From { get; }
    public string To { get; }
    public string ProjectId { get; }
    public string GameName { get; }

    public event Action? Changed;

    public int UnitCount
    {
        get { lock (_sync) { RefreshFromDiskLocked(); return _units.Count; } }
    }

    public int ViewCount
    {
        get { lock (_sync) { RefreshFromDiskLocked(); return _views.Count; } }
    }

    /// <summary>Number of malformed/orphan lines skipped by the most recent load (0 for a clean file).</summary>
    public int CorruptLineCount
    {
        get { lock (_sync) { return _corruptLineCount; } }
    }

    /// <summary>Backup copy of the last damaged file, if one was made.</summary>
    public string? LastBackupPath
    {
        get { lock (_sync) { return _lastBackupPath; } }
    }

    internal static string SafeLanguageToken(string? language)
    {
        string source = (language ?? "").Trim();
        var sb = new StringBuilder(Math.Min(source.Length + 1, 64));
        foreach (char c in source)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.') sb.Append(c);
            else sb.Append('_');
        }
        string token = sb.ToString();
        while (token.Contains("..", StringComparison.Ordinal))
            token = token.Replace("..", ".", StringComparison.Ordinal);
        token = token.Trim('.', ' ');
        if (token.Length == 0) token = "auto";
        if (token.Length > 48) token = token[..48];
        return token;
    }

    internal static ProjectMemoryBucket OpenInternal(string filePath, string projectId, string gameName, string from, string to)
    {
        string fullPath;
        try { fullPath = Path.GetFullPath(filePath); }
        catch { fullPath = filePath; }
        var bucket = new ProjectMemoryBucket(fullPath, projectId, gameName, from, to);
        lock (bucket._sync) { bucket.LoadFromDiskLocked(); }
        return bucket;
    }

    internal static bool TryReadMeta(string filePath, out string projectId, out string from, out string to)
    {
        projectId = "";
        from = "";
        to = "";
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            string? first = reader.ReadLine();
            if (first == null || first.Length > MaxLineLength) return false;
            var record = JsonSerializer.Deserialize<JsonRecord>(first, JsonOptions);
            if (record == null || record.Type != "meta" || record.Version != 1) return false;
            if (!ProjectMemoryLayout.IsValidProjectId(record.ProjectId) || string.IsNullOrWhiteSpace(record.From) || string.IsNullOrWhiteSpace(record.To))
                return false;
            projectId = record.ProjectId!;
            from = record.From!;
            to = record.To!;
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ planning

    /// <summary>
    /// Exact hit (view first, then a unit that has no view) → ExactHit=true. Otherwise the longest
    /// confirmed safe-boundary view prefix → HasIncrement=true. Null means a full translation is needed.
    /// </summary>
    public ProjectMemoryPlan? Plan(string source)
    {
        string normalized = ProjectMemoryText.NormalizeSource(source);
        if (normalized.Length == 0) return null;
        lock (_sync)
        {
            RefreshFromDiskLocked();
            return BuildPlanLocked(normalized);
        }
    }

    public ProjectMemoryLookup? Lookup(string source)
    {
        var plan = Plan(source);
        if (plan == null) return null;
        if (plan.ExactHit)
        {
            return new ProjectMemoryLookup
            {
                Source = plan.Source,
                Kind = plan.ExactViewId != null ? "view-exact" : "unit-exact",
                Translation = plan.CachedTranslation,
                Plan = plan,
                ViewId = plan.ExactViewId,
                UnitId = plan.ExactUnitId
            };
        }
        return new ProjectMemoryLookup
        {
            Source = plan.Source,
            Kind = "prefix",
            Translation = plan.PrefixTranslation,
            Plan = plan,
            PrefixViewId = plan.PrefixViewId,
            PrefixTranslation = plan.PrefixTranslation,
            Delta = plan.Delta
        };
    }

    private ProjectMemoryPlan? BuildPlanLocked(string normalized)
    {
        if (normalized.Length == 0) return null;

        if (_viewByText.TryGetValue(normalized, out var exactView) && TryComposeLocked(exactView, out string exactTranslation))
        {
            return new ProjectMemoryPlan
            {
                Source = normalized,
                CachedTranslation = exactTranslation,
                ExactHit = true,
                ExactViewId = exactView.Id,
                ExactUnitId = exactView.Parts.Count == 1 ? exactView.Parts[0] : null,
                Delta = "",
                HasIncrement = false,
                PrefixUnitIds = Array.Empty<string>(),
                BucketFilePath = FilePath
            };
        }
        if (_unitByText.TryGetValue(normalized, out var exactUnit))
        {
            return new ProjectMemoryPlan
            {
                Source = normalized,
                CachedTranslation = exactUnit.Translation,
                ExactHit = true,
                ExactViewId = null,
                ExactUnitId = exactUnit.Id,
                Delta = "",
                HasIncrement = false,
                PrefixUnitIds = Array.Empty<string>(),
                BucketFilePath = FilePath
            };
        }

        ViewState? best = null;
        foreach (var view in _views.Values)
        {
            if (view.Text.Length >= normalized.Length) continue;
            if (!normalized.StartsWith(view.Text, StringComparison.Ordinal)) continue;
            bool safe = ProjectMemoryText.IsSafePrefixBoundary(view.Text)
                        || normalized[view.Text.Length] == '\n';
            if (!safe) continue;
            if (!TryComposeLocked(view, out _)) continue;
            if (best == null || view.Text.Length > best.Text.Length) best = view;
        }
        if (best == null) return null;

        string delta = normalized[best.Text.Length..];
        if (delta.Length == 0 || delta.Trim().Length == 0) return null;
        if (!TryComposeLocked(best, out string prefixTranslation)) return null;
        return new ProjectMemoryPlan
        {
            Source = normalized,
            CachedTranslation = null,
            ExactHit = false,
            PrefixTranslation = prefixTranslation,
            PrefixViewId = best.Id,
            Delta = delta,
            HasIncrement = true,
            PrefixUnitIds = best.Parts.ToArray(),
            ExactViewId = null,
            ExactUnitId = null,
            PrefixText = best.Text,
            BucketFilePath = FilePath
        };
    }

    // ------------------------------------------------------------------ commits

    /// <summary>
    /// Record a full translation (unit + non-derived view). An existing exact view is never replaced
    /// (manual translations always win; automatic duplicates are idempotent). Empty input throws.
    /// Returns the translation now stored for this source.
    /// </summary>
    public string CommitExact(string source, string translation, string provider, string model)
    {
        string normalized = ProjectMemoryText.NormalizeSource(source);
        string clean = CleanTranslation(translation);
        if (normalized.Length == 0) throw new ArgumentException("原文不能为空。", nameof(source));
        if (clean.Length == 0) throw new ArgumentException("译文不能为空。", nameof(translation));
        string cleanProvider = CleanMeta(provider);
        string cleanModel = CleanMeta(model);

        string result;
        lock (_sync)
        {
            RefreshFromDiskLocked();
            if (_viewByText.TryGetValue(normalized, out var exactView))
            {
                if (TryComposeLocked(exactView, out string existing)) return existing;
                RemoveViewLocked(exactView); // defensive: a stale view whose units disappeared
            }

            string now = ProjectMemoryLayout.NowIso();
            UnitState unit;
            if (_unitByText.TryGetValue(normalized, out var existingUnit))
            {
                // An existing unit (manual or an earlier automatic delta/full segment) is the single
                // source of truth for this normalized text. Reuse it verbatim instead of rewriting
                // translations that already-backed derived views depend on; a fresh view is added.
                unit = existingUnit;
            }
            else
            {
                unit = new UnitState
                {
                    Id = NextUnitIdLocked(),
                    Text = normalized,
                    Translation = clean,
                    Status = "auto",
                    Provider = cleanProvider,
                    Model = cleanModel,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _units[unit.Id] = unit;
                _unitByText[unit.Text] = unit;
            }

            var view = new ViewState
            {
                Id = NextViewIdLocked(),
                Text = normalized,
                Parts = new List<string> { unit.Id },
                Derived = false,
                UpdatedAt = now
            };
            _views[view.Id] = view;
            _viewByText[view.Text] = view;
            result = unit.Translation;
            SaveLocked();
        }
        RaiseChanged();
        return result;
    }

    /// <summary>
    /// Commit only the newly translated suffix produced from a Plan. Creates/reuses the delta unit
    /// (manual unit translations win) and a derived view whose Parts are the prefix view's parts plus
    /// the delta unit. Returns the composed full translation.
    /// </summary>
    public string CommitIncrement(ProjectMemoryPlan plan, string deltaTranslation, string provider, string model)
    {
        if (!TryCommitIncrement(plan, deltaTranslation, provider, model, out string? result) || result == null)
            throw new InvalidOperationException("翻译记忆在规划后已变化，请重新规划后再提交增量。");
        return result;
    }

    /// <summary>
    /// Non-throwing variant of CommitIncrement: returns false when the plan is stale (prefix/delta
    /// changed) so the caller can re-plan or fall back to a full translation. Argument errors throw.
    /// </summary>
    public bool TryCommitIncrement(ProjectMemoryPlan plan, string deltaTranslation, string provider, string model, out string? finalTranslation)
    {
        finalTranslation = null;
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        string source = ProjectMemoryText.NormalizeSource(plan.Source);
        string deltaText = ProjectMemoryText.NormalizeSource(plan.Delta);
        string cleanDelta = CleanTranslation(deltaTranslation);
        if (source.Length == 0) throw new ArgumentException("计划缺少源文本。", nameof(plan));
        if (deltaText.Length == 0) throw new ArgumentException("增量计划的 Delta 不能为空。", nameof(plan));
        if (cleanDelta.Length == 0) throw new ArgumentException("译文不能为空。", nameof(deltaTranslation));
        string cleanProvider = CleanMeta(provider);
        string cleanModel = CleanMeta(model);

        bool changed = false;
        lock (_sync)
        {
            RefreshFromDiskLocked();
            if (!string.IsNullOrEmpty(plan.BucketFilePath) && !PathEquals(plan.BucketFilePath, FilePath))
                return false;

            var fresh = BuildPlanLocked(source);
            if (fresh == null) return false;
            if (fresh.ExactHit)
            {
                // Someone committed this full source while the delta was in flight; the committed
                // (possibly manual) exact translation wins and no duplicate view/unit is written.
                finalTranslation = fresh.CachedTranslation ?? "";
                return true;
            }
            if (!fresh.HasIncrement || fresh.PrefixViewId == null || fresh.PrefixText == null) return false;
            if (!string.Equals(fresh.PrefixViewId, plan.PrefixViewId, StringComparison.Ordinal)) return false;
            if (!string.Equals(fresh.PrefixText, plan.PrefixText, StringComparison.Ordinal)) return false;
            if (!string.Equals(ProjectMemoryText.NormalizeSource(fresh.Delta), deltaText, StringComparison.Ordinal)) return false;
            if (!_views.TryGetValue(fresh.PrefixViewId, out var prefixView)) return false;

            string now = ProjectMemoryLayout.NowIso();
            bool addedUnit = false;
            if (!_unitByText.TryGetValue(deltaText, out var deltaUnit))
            {
                deltaUnit = new UnitState
                {
                    Id = NextUnitIdLocked(),
                    Text = deltaText,
                    Translation = cleanDelta,
                    Status = "auto",
                    Provider = cleanProvider,
                    Model = cleanModel,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _units[deltaUnit.Id] = deltaUnit;
                _unitByText[deltaUnit.Text] = deltaUnit;
                addedUnit = true;
            }

            if (_viewByText.TryGetValue(source, out var collision))
            {
                // Defensive: BuildPlanLocked should have returned ExactHit for any existing view.
                if (TryComposeLocked(collision, out string collisionTranslation))
                {
                    if (addedUnit)
                    {
                        _units.Remove(deltaUnit.Id);
                        _unitByText.Remove(deltaUnit.Text);
                    }
                    finalTranslation = collisionTranslation;
                    return true;
                }
                RemoveViewLocked(collision);
            }

            var parts = new List<string>(prefixView.Parts.Count + 1);
            parts.AddRange(prefixView.Parts);
            parts.Add(deltaUnit.Id);
            var view = new ViewState
            {
                Id = NextViewIdLocked(),
                Text = source,
                Parts = parts,
                Derived = true,
                UpdatedAt = now
            };
            _views[view.Id] = view;
            _viewByText[view.Text] = view;
            if (!TryComposeLocked(view, out string composed) || composed.Length == 0)
            {
                RemoveViewLocked(view);
                if (addedUnit)
                {
                    _units.Remove(deltaUnit.Id);
                    _unitByText.Remove(deltaUnit.Text);
                }
                return false;
            }
            finalTranslation = composed;
            SaveLocked();
            changed = true;
        }
        if (changed) RaiseChanged();
        return finalTranslation != null;
    }

    // ------------------------------------------------------------------ manual maintenance

    /// <summary>
    /// Make the unit with this normalized text a manual translation and recompute all dependent
    /// views (their translations are derived from units, so the manual text wins immediately).
    /// If no unit has this text but an exact view does (a derived sentence row), a manual unit is
    /// created and that view is repointed to it with Derived=false. Returns false if neither exists.
    /// </summary>
    public bool UpdateUnitToManual(string source, string translation)
    {
        string normalized = ProjectMemoryText.NormalizeSource(source);
        string clean = CleanTranslation(translation);
        if (normalized.Length == 0) return false;
        if (clean.Length == 0) throw new ArgumentException("译文不能为空。", nameof(translation));

        bool changed = false;
        lock (_sync)
        {
            RefreshFromDiskLocked();
            string now = ProjectMemoryLayout.NowIso();
            if (_unitByText.TryGetValue(normalized, out var unit))
            {
                unit.Translation = clean;
                unit.Status = "manual";
                unit.Provider = "manual";
                unit.Model = "";
                unit.UpdatedAt = now;
                TouchViewsContainingLocked(unit.Id, now);
                SaveLocked();
                changed = true;
            }
            else if (_viewByText.TryGetValue(normalized, out var view))
            {
                var manual = new UnitState
                {
                    Id = NextUnitIdLocked(),
                    Text = normalized,
                    Translation = clean,
                    Status = "manual",
                    Provider = "manual",
                    Model = "",
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _units[manual.Id] = manual;
                _unitByText[manual.Text] = manual;
                view.Parts = new List<string> { manual.Id };
                view.Derived = false;
                view.UpdatedAt = now;
                SaveLocked();
                changed = true;
            }
        }
        if (changed) RaiseChanged();
        return changed;
    }

    /// <summary>
    /// Delete the unit with this normalized text and every view that references it (other units stay
    /// cached). If only an exact derived view has this text, remove just that view. Returns changed.
    /// </summary>
    public bool DeleteUnit(string source)
    {
        string normalized = ProjectMemoryText.NormalizeSource(source);
        if (normalized.Length == 0) return false;
        bool changed = false;
        lock (_sync)
        {
            RefreshFromDiskLocked();
            if (_unitByText.TryGetValue(normalized, out var unit))
            {
                _units.Remove(unit.Id);
                _unitByText.Remove(unit.Text);
                foreach (var view in _views.Values.Where(v => v.Parts.Contains(unit.Id)).ToList())
                    RemoveViewLocked(view);
                SaveLocked();
                changed = true;
            }
            else if (_viewByText.TryGetValue(normalized, out var view))
            {
                RemoveViewLocked(view);
                SaveLocked();
                changed = true;
            }
        }
        if (changed) RaiseChanged();
        return changed;
    }

    /// <summary>Remove a single exact view; its units remain reusable memory. Returns changed.</summary>
    public bool DeleteView(string source)
    {
        string normalized = ProjectMemoryText.NormalizeSource(source);
        if (normalized.Length == 0) return false;
        bool changed = false;
        lock (_sync)
        {
            RefreshFromDiskLocked();
            if (_viewByText.TryGetValue(normalized, out var view))
            {
                RemoveViewLocked(view);
                SaveLocked();
                changed = true;
            }
        }
        if (changed) RaiseChanged();
        return changed;
    }

    /// <summary>
    /// Remove automatic units and every view depending on them; keep manual units and views composed
    /// solely of manual units. Returns the number of automatic units removed.
    /// </summary>
    public int ClearAuto()
    {
        int removed = 0;
        lock (_sync)
        {
            RefreshFromDiskLocked();
            var autoUnits = _units.Values.Where(u => !string.Equals(u.Status, "manual", StringComparison.Ordinal)).ToList();
            if (autoUnits.Count == 0) return 0;
            var autoIds = new HashSet<string>(autoUnits.Select(u => u.Id), StringComparer.Ordinal);
            foreach (var unit in autoUnits)
            {
                _units.Remove(unit.Id);
                _unitByText.Remove(unit.Text);
            }
            foreach (var view in _views.Values.Where(v => v.Parts.Any(autoIds.Contains)).ToList())
                RemoveViewLocked(view);
            removed = autoUnits.Count;
            SaveLocked();
        }
        if (removed > 0) RaiseChanged();
        return removed;
    }

    // ------------------------------------------------------------------ read-only projections

    /// <summary>Units first, then views, each in numeric id order. Views include their composed translation.</summary>
    public IReadOnlyList<ProjectMemoryEntry> ExportEntries()
    {
        lock (_sync)
        {
            RefreshFromDiskLocked();
            var entries = new List<ProjectMemoryEntry>(_units.Count + _views.Count);
            foreach (var unit in _units.Values.OrderBy(u => IdNumber(u.Id)))
            {
                entries.Add(new ProjectMemoryEntry(
                    "unit", unit.Id, unit.Text, unit.Translation, unit.Status, Array.Empty<string>(), false,
                    unit.Provider, unit.Model, unit.CreatedAt, unit.UpdatedAt));
            }
            foreach (var view in _views.Values.OrderBy(v => IdNumber(v.Id)))
            {
                if (!TryComposeLocked(view, out string translation)) continue;
                string status = "auto";
                if (view.Derived)
                {
                    status = "derived";
                }
                else if (view.Parts.Count == 1 && _units.TryGetValue(view.Parts[0], out var onlyUnit))
                {
                    status = onlyUnit.Status;
                }
                entries.Add(new ProjectMemoryEntry(
                    "view", view.Id, view.Text, translation, status, view.Parts.ToArray(), view.Derived,
                    "", "", "", view.UpdatedAt));
            }
            return entries;
        }
    }

    public IReadOnlyList<ProjectMemoryUnit> GetUnits()
    {
        lock (_sync)
        {
            RefreshFromDiskLocked();
            return _units.Values
                .OrderBy(u => IdNumber(u.Id))
                .Select(u => new ProjectMemoryUnit(u.Id, u.Text, u.Translation, u.Status, u.Provider, u.Model, u.CreatedAt, u.UpdatedAt))
                .ToList();
        }
    }

    public IReadOnlyList<ProjectMemoryView> GetViews()
    {
        lock (_sync)
        {
            RefreshFromDiskLocked();
            var list = new List<ProjectMemoryView>(_views.Count);
            foreach (var view in _views.Values.OrderBy(v => IdNumber(v.Id)))
            {
                if (!TryComposeLocked(view, out string translation)) continue;
                list.Add(new ProjectMemoryView(view.Id, view.Text, view.Parts.ToArray(), view.Derived, translation, view.UpdatedAt));
            }
            return list;
        }
    }

    // ------------------------------------------------------------------ persistence

    private void LoadFromDiskLocked()
    {
        var units = new Dictionary<string, UnitState>(StringComparer.Ordinal);
        var unitByText = new Dictionary<string, UnitState>(StringComparer.Ordinal);
        var views = new Dictionary<string, ViewState>(StringComparer.Ordinal);
        var viewByText = new Dictionary<string, ViewState>(StringComparer.Ordinal);
        var pendingViews = new List<ViewState>();
        int bad = 0;
        bool hasMeta = false;
        string? metaCreatedAt = null;
        string[] lines = Array.Empty<string>();

        if (File.Exists(FilePath))
            lines = File.ReadAllLines(FilePath, Encoding.UTF8);

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.Length > MaxLineLength) { bad++; continue; }
            JsonRecord? record;
            try { record = JsonSerializer.Deserialize<JsonRecord>(line, JsonOptions); }
            catch { bad++; continue; }
            if (record == null || string.IsNullOrEmpty(record.Type)) { bad++; continue; }

            switch (record.Type)
            {
                case "meta":
                    if (i != 0 || hasMeta || record.Version != 1
                        || !ProjectMemoryLayout.IsValidProjectId(record.ProjectId)
                        || string.IsNullOrWhiteSpace(record.From) || string.IsNullOrWhiteSpace(record.To))
                    {
                        bad++;
                        break;
                    }
                    hasMeta = true;
                    metaCreatedAt = string.IsNullOrEmpty(record.CreatedAt) ? null : record.CreatedAt;
                    break;
                case "unit":
                    if (!TryBuildUnit(record, out var unit) || units.ContainsKey(unit.Id) || unitByText.ContainsKey(unit.Text))
                    {
                        bad++;
                        break;
                    }
                    units[unit.Id] = unit;
                    unitByText[unit.Text] = unit;
                    break;
                case "view":
                    if (!TryBuildView(record, out var view) || views.ContainsKey(view.Id) || viewByText.ContainsKey(view.Text))
                    {
                        bad++;
                        break;
                    }
                    views[view.Id] = view;
                    viewByText[view.Text] = view;
                    pendingViews.Add(view);
                    break;
                default:
                    bad++;
                    break;
            }
        }

        foreach (var view in pendingViews)
        {
            bool ok = view.Parts.Count > 0;
            if (ok)
            {
                foreach (string part in view.Parts)
                {
                    if (!units.ContainsKey(part)) { ok = false; break; }
                }
            }
            if (ok && !TryCompose(view, units, out _)) ok = false;
            if (!ok)
            {
                views.Remove(view.Id);
                viewByText.Remove(view.Text);
                bad++;
            }
        }

        _units = units;
        _unitByText = unitByText;
        _views = views;
        _viewByText = viewByText;
        _nextUnitNumber = 1;
        foreach (string id in units.Keys)
        {
            if (TryParseNumericId(id, 'u', out int number) && number >= _nextUnitNumber)
                _nextUnitNumber = number + 1;
        }
        _nextViewNumber = 1;
        foreach (string id in views.Keys)
        {
            if (TryParseNumericId(id, 'v', out int number) && number >= _nextViewNumber)
                _nextViewNumber = number + 1;
        }
        _corruptLineCount = bad;
        _lastBackupPath = null;
        _metaCreatedAt = metaCreatedAt ?? ProjectMemoryLayout.NowIso();
        CaptureFingerprintLocked();

        if (bad > 0)
        {
            _lastBackupPath = TryBackupLocked();
            if (_lastBackupPath != null) SaveLocked();
        }
        else if (!hasMeta)
        {
            // New/legacy file without a meta header: add it so future discovery is unambiguous.
            SaveLocked();
        }
        _knownRevision = PathRevisions.GetValueOrDefault(FilePath, 0);
    }

    private void RefreshFromDiskLocked()
    {
        FileInfo info;
        try { info = new FileInfo(FilePath); }
        catch { return; }
        if (!info.Exists)
        {
            if (_fileExists)
            {
                _units = new Dictionary<string, UnitState>(StringComparer.Ordinal);
                _unitByText = new Dictionary<string, UnitState>(StringComparer.Ordinal);
                _views = new Dictionary<string, ViewState>(StringComparer.Ordinal);
                _viewByText = new Dictionary<string, ViewState>(StringComparer.Ordinal);
                _nextUnitNumber = 1;
                _nextViewNumber = 1;
                _fileExists = false;
                _fileLength = 0;
                _fileWriteTicks = 0;
                _corruptLineCount = 0;
                _lastBackupPath = null;
                _metaCreatedAt = ProjectMemoryLayout.NowIso();
                _knownRevision = PathRevisions.GetValueOrDefault(FilePath, 0);
            }
            return;
        }
        long length;
        long ticks;
        try
        {
            length = info.Length;
            ticks = info.LastWriteTimeUtc.Ticks;
        }
        catch { return; }
        long revision = PathRevisions.GetValueOrDefault(FilePath, 0);
        if (_fileExists && length == _fileLength && ticks == _fileWriteTicks && _knownRevision == revision) return;
        LoadFromDiskLocked();
    }

    private void CaptureFingerprintLocked()
    {
        try
        {
            var info = new FileInfo(FilePath);
            if (info.Exists)
            {
                _fileExists = true;
                _fileLength = info.Length;
                _fileWriteTicks = info.LastWriteTimeUtc.Ticks;
            }
            else
            {
                _fileExists = false;
                _fileLength = 0;
                _fileWriteTicks = 0;
            }
        }
        catch
        {
            _fileExists = false;
            _fileLength = 0;
            _fileWriteTicks = 0;
        }
    }

    private string? TryBackupLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(FilePath);
            if (string.IsNullOrEmpty(dir)) return null;
            string fileName = Path.GetFileName(FilePath);
            for (int attempt = 0; attempt < 8; attempt++)
            {
                string candidate = Path.Combine(
                    dir,
                    fileName + ".bad-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture)
                    + "-" + Guid.NewGuid().ToString("N")[..6]);
                if (File.Exists(candidate)) continue;
                File.Copy(FilePath, candidate, false);
                return candidate;
            }
        }
        catch { }
        return null;
    }

    private void SaveLocked()
    {
        string? dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var sb = new StringBuilder(4096);
        sb.Append(JsonSerializer.Serialize(new MetaRecord
        {
            Type = "meta",
            Version = 1,
            ProjectId = ProjectId,
            From = From,
            To = To,
            CreatedAt = _metaCreatedAt
        }, JsonOptions)).Append('\n');
        foreach (var unit in _units.Values.OrderBy(u => IdNumber(u.Id)))
        {
            sb.Append(JsonSerializer.Serialize(new UnitRecord
            {
                Type = "unit",
                Id = unit.Id,
                Text = unit.Text,
                Translation = unit.Translation,
                Status = unit.Status,
                Provider = unit.Provider,
                Model = unit.Model,
                CreatedAt = unit.CreatedAt,
                UpdatedAt = unit.UpdatedAt
            }, JsonOptions)).Append('\n');
        }
        foreach (var view in _views.Values.OrderBy(v => IdNumber(v.Id)))
        {
            sb.Append(JsonSerializer.Serialize(new ViewRecord
            {
                Type = "view",
                Id = view.Id,
                Text = view.Text,
                Parts = view.Parts.ToList(),
                Derived = view.Derived,
                UpdatedAt = view.UpdatedAt
            }, JsonOptions)).Append('\n');
        }

        string temp = FilePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
            File.Move(temp, FilePath, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
        CaptureFingerprintLocked();
        _knownRevision = PathRevisions.AddOrUpdate(FilePath, 1, (_, value) => value + 1);
    }

    // ------------------------------------------------------------------ state helpers

    private string NextUnitIdLocked() => "u" + (_nextUnitNumber++).ToString(CultureInfo.InvariantCulture);
    private string NextViewIdLocked() => "v" + (_nextViewNumber++).ToString(CultureInfo.InvariantCulture);

    private void RemoveViewLocked(ViewState view)
    {
        _views.Remove(view.Id);
        if (_viewByText.TryGetValue(view.Text, out var mapped) && ReferenceEquals(mapped, view))
            _viewByText.Remove(view.Text);
    }

    private void TouchViewsContainingLocked(string unitId, string now)
    {
        foreach (var view in _views.Values)
        {
            if (view.Parts.Contains(unitId)) view.UpdatedAt = now;
        }
    }

    private bool TryComposeLocked(ViewState view, out string translation)
        => TryCompose(view, _units, out translation);

    /// <summary>
    /// Derive a view's translation purely from its units. Boundary whitespace that was present in the
    /// original full source between two unit texts is preserved from view.Text (never invented).
    /// Returns false if the parts cannot reconstruct view.Text, so such a view is treated as corrupt.
    /// </summary>
    private static bool TryCompose(ViewState view, Dictionary<string, UnitState> units, out string translation)
    {
        translation = "";
        if (view.Parts.Count == 0) return false;
        var sb = new StringBuilder();
        int position = 0;
        for (int i = 0; i < view.Parts.Count; i++)
        {
            if (!units.TryGetValue(view.Parts[i], out var unit)) return false;
            string text = unit.Text;
            if (text.Length == 0) return false;
            if (i == 0)
            {
                if (position + text.Length > view.Text.Length) return false;
                if (!view.Text.AsSpan(position, text.Length).SequenceEqual(text.AsSpan())) return false;
                sb.Append(unit.Translation);
                position += text.Length;
            }
            else
            {
                int gapStart = position;
                int cursor = position;
                while (cursor < view.Text.Length)
                {
                    int remaining = view.Text.Length - cursor;
                    if (remaining >= text.Length
                        && view.Text.AsSpan(cursor, text.Length).SequenceEqual(text.AsSpan()))
                        break;
                    if (!char.IsWhiteSpace(view.Text[cursor])) return false;
                    cursor++;
                }
                if (cursor >= view.Text.Length || view.Text.Length - cursor < text.Length) return false;
                if (!view.Text.AsSpan(cursor, text.Length).SequenceEqual(text.AsSpan())) return false;
                sb.Append(view.Text, gapStart, cursor - gapStart);
                sb.Append(unit.Translation);
                position = cursor + text.Length;
            }
        }
        if (position != view.Text.Length) return false;
        translation = sb.ToString();
        return translation.Length > 0;
    }

    private static bool TryBuildUnit(JsonRecord record, out UnitState unit)
    {
        unit = null!;
        if (!TryParseNumericId(record.Id, 'u', out _)) return false;
        if (string.IsNullOrEmpty(record.Text) || string.IsNullOrEmpty(record.Translation)) return false;
        string text = ProjectMemoryText.NormalizeSource(record.Text);
        string translation = CleanTranslation(record.Translation);
        if (text.Length == 0 || translation.Length == 0) return false;
        if (!string.Equals(text, record.Text, StringComparison.Ordinal)) return false;
        string status = string.IsNullOrEmpty(record.Status) ? "auto" : record.Status;
        if (status is not ("auto" or "manual")) return false;
        unit = new UnitState
        {
            Id = record.Id!,
            Text = text,
            Translation = translation,
            Status = status,
            Provider = record.Provider ?? "",
            Model = record.Model ?? "",
            CreatedAt = record.CreatedAt ?? "",
            UpdatedAt = record.UpdatedAt ?? ""
        };
        return true;
    }

    private static bool TryBuildView(JsonRecord record, out ViewState view)
    {
        view = null!;
        if (!TryParseNumericId(record.Id, 'v', out _)) return false;
        if (string.IsNullOrEmpty(record.Text)) return false;
        string text = ProjectMemoryText.NormalizeSource(record.Text);
        if (text.Length == 0 || !string.Equals(text, record.Text, StringComparison.Ordinal)) return false;
        if (record.Parts == null || record.Parts.Count == 0) return false;
        foreach (string? part in record.Parts)
        {
            if (string.IsNullOrEmpty(part)) return false;
        }
        view = new ViewState
        {
            Id = record.Id!,
            Text = text,
            Parts = new List<string>(record.Parts!),
            Derived = record.Derived ?? false,
            UpdatedAt = record.UpdatedAt ?? ""
        };
        return true;
    }

    private static bool TryParseNumericId(string? id, char prefix, out int number)
    {
        number = 0;
        if (string.IsNullOrEmpty(id) || id.Length < 2 || id[0] != prefix) return false;
        if (id[1] == '0') return false;
        return int.TryParse(id.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0;
    }

    private static int IdNumber(string id)
        => TryParseNumericId(id, id.Length > 0 ? id[0] : '?', out int number) ? number : int.MaxValue;

    private static string CleanTranslation(string? translation)
    {
        if (string.IsNullOrWhiteSpace(translation)) return "";
        return translation.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
    }

    private static string CleanMeta(string? value) => (value ?? "").Trim();

    private static bool PathEquals(string left, string right)
    {
        try { return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals(left, right, StringComparison.OrdinalIgnoreCase); }
    }

    private void RaiseChanged()
    {
        var handlers = Changed;
        if (handlers == null) return;
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try { ((Action)handler)(); }
            catch { /* a UI subscriber must never break persistence */ }
        }
    }

    private sealed class UnitState
    {
        public string Id = "";
        public string Text = "";
        public string Translation = "";
        public string Status = "auto";
        public string Provider = "";
        public string Model = "";
        public string CreatedAt = "";
        public string UpdatedAt = "";
    }

    private sealed class ViewState
    {
        public string Id = "";
        public string Text = "";
        public List<string> Parts = new();
        public bool Derived;
        public string UpdatedAt = "";
    }

    private sealed class JsonRecord
    {
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("version")] public int? Version { get; set; }
        [JsonPropertyName("projectId")] public string? ProjectId { get; set; }
        [JsonPropertyName("from")] public string? From { get; set; }
        [JsonPropertyName("to")] public string? To { get; set; }
        [JsonPropertyName("createdAt")] public string? CreatedAt { get; set; }
        [JsonPropertyName("updatedAt")] public string? UpdatedAt { get; set; }
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("text")] public string? Text { get; set; }
        [JsonPropertyName("translation")] public string? Translation { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("provider")] public string? Provider { get; set; }
        [JsonPropertyName("model")] public string? Model { get; set; }
        [JsonPropertyName("parts")] public List<string>? Parts { get; set; }
        [JsonPropertyName("derived")] public bool? Derived { get; set; }
    }

    private sealed class MetaRecord
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "meta";
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("projectId")] public string ProjectId { get; set; } = "";
        [JsonPropertyName("from")] public string From { get; set; } = "";
        [JsonPropertyName("to")] public string To { get; set; } = "";
        [JsonPropertyName("createdAt")] public string CreatedAt { get; set; } = "";
    }

    private sealed class UnitRecord
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "unit";
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("text")] public string Text { get; set; } = "";
        [JsonPropertyName("translation")] public string Translation { get; set; } = "";
        [JsonPropertyName("status")] public string Status { get; set; } = "auto";
        [JsonPropertyName("provider")] public string Provider { get; set; } = "";
        [JsonPropertyName("model")] public string Model { get; set; } = "";
        [JsonPropertyName("createdAt")] public string CreatedAt { get; set; } = "";
        [JsonPropertyName("updatedAt")] public string UpdatedAt { get; set; } = "";
    }

    private sealed class ViewRecord
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "view";
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("text")] public string Text { get; set; } = "";
        [JsonPropertyName("parts")] public List<string> Parts { get; set; } = new();
        [JsonPropertyName("derived")] public bool Derived { get; set; }
        [JsonPropertyName("updatedAt")] public string UpdatedAt { get; set; } = "";
    }
}
