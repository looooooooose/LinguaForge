using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LinguaForge;

public static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    public static T Load<T>(string path, Func<T> fallback)
    {
        try
        {
            if (!File.Exists(path)) return fallback();
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<T>(json, Options) ?? fallback();
        }
        catch
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Copy(path, path + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), true);
                    File.Delete(path);
                }
            }
            catch { /* keep the app usable even if a damaged file cannot be copied */ }
            return fallback();
        }
    }

    public static void Save<T>(string path, T value)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Options), new UTF8Encoding(false));
        File.Move(temp, path, true);
    }
}

public sealed class SettingsStore
{
    public string Path { get; }
    public AppSettings Value { get; private set; }

    public SettingsStore(string dataDir)
    {
        Path = System.IO.Path.Combine(dataDir, "settings.json");
        Value = JsonFile.Load(Path, AppSettings.CreateDefault);
        // First run / a corrupt file replaced by defaults must be written immediately. Otherwise
        // the random bridge token would change on every launch and installed XUnity configs would fail auth.
        bool changed = !File.Exists(Path);
        if (string.IsNullOrWhiteSpace(Value.ApiToken))
        {
            Value.ApiToken = Security.NewToken();
            changed = true;
        }
        if (Value.Providers.Count == 0)
        {
            Value.Providers = AppSettings.CreateDefault().Providers;
            changed = true;
        }
        if (changed) Save();
    }

    public void Save() => JsonFile.Save(Path, Value);
}

internal static class SqliteSupport
{
    public static string ConnectionString(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        string dbPath = Path.Combine(dataDir, "linguaforge.db");
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            ForeignKeys = true
        };
        return builder.ToString();
    }

    public static SqliteConnection Open(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    public static void EnableWal(SqliteConnection connection)
    {
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL;";
        pragma.ExecuteNonQuery();
    }

    public static string Now() => DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss");
}

/// <summary>SQLite-backed translation memory. Manual entries outrank automatic entries.</summary>
public sealed class TranslationStore
{
    private readonly object _sync = new();
    private readonly string _connectionString;

    public event Action? Changed;

    public TranslationStore(string dataDir)
    {
        _connectionString = SqliteSupport.ConnectionString(dataDir);
        using var connection = SqliteSupport.Open(_connectionString);
        SqliteSupport.EnableWal(connection);
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS translations (
                id TEXT PRIMARY KEY,
                project_id TEXT NOT NULL,
                source_language TEXT NOT NULL,
                target_language TEXT NOT NULL,
                source TEXT NOT NULL,
                translation TEXT NOT NULL,
                provider TEXT NOT NULL,
                model TEXT NOT NULL,
                manual INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_translations_project
                ON translations(project_id, source_language, target_language);
            """;
        command.ExecuteNonQuery();
    }

    public static string NormalizeSource(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    public static string MakeId(string projectId, string from, string to, string source)
        => Security.Sha256Text($"{projectId}\u001f{from}\u001f{to}\u001f{NormalizeSource(source)}");

    private static TranslationEntry Read(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        ProjectId = reader.GetString(1),
        SourceLanguage = reader.GetString(2),
        TargetLanguage = reader.GetString(3),
        Source = reader.GetString(4),
        Translation = reader.GetString(5),
        Provider = reader.GetString(6),
        Model = reader.GetString(7),
        Manual = reader.GetInt64(8) != 0,
        UpdatedAt = reader.GetString(9)
    };

    public TranslationEntry? Find(string projectId, string from, string to, string source)
    {
        string id = MakeId(projectId, from, to, source);
        using var connection = SqliteSupport.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, project_id, source_language, target_language, source, translation,
                   provider, model, manual, updated_at
            FROM translations WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public void RememberAuto(string projectId, string from, string to, string source, string translation, string provider, string model)
    {
        string key = NormalizeSource(source);
        string id = MakeId(projectId, from, to, key);
        bool changed = false;
        lock (_sync)
        {
            using var connection = SqliteSupport.Open(_connectionString);
            using var transaction = connection.BeginTransaction();
            bool exists = false;
            bool manual = false;
            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = "SELECT manual, translation, provider, model FROM translations WHERE id = $id;";
                select.Parameters.AddWithValue("$id", id);
                using var reader = select.ExecuteReader();
                if (reader.Read())
                {
                    exists = true;
                    manual = reader.GetInt64(0) != 0;
                    if (manual) { reader.Close(); transaction.Rollback(); return; }
                    if (reader.GetString(1) == translation && reader.GetString(2) == provider && reader.GetString(3) == model)
                    {
                        reader.Close();
                        transaction.Commit();
                        return;
                    }
                }
            }
            using var write = connection.CreateCommand();
            write.Transaction = transaction;
            if (exists)
            {
                write.CommandText = "UPDATE translations SET translation = $translation, provider = $provider, model = $model, updated_at = $now WHERE id = $id;";
            }
            else
            {
                write.CommandText = """
                    INSERT INTO translations
                        (id, project_id, source_language, target_language, source, translation, provider, model, manual, updated_at)
                    VALUES
                        ($id, $project, $from, $to, $source, $translation, $provider, $model, 0, $now);
                    """;
                write.Parameters.AddWithValue("$project", projectId);
                write.Parameters.AddWithValue("$from", from);
                write.Parameters.AddWithValue("$to", to);
                write.Parameters.AddWithValue("$source", source);
            }
            write.Parameters.AddWithValue("$id", id);
            write.Parameters.AddWithValue("$translation", translation);
            write.Parameters.AddWithValue("$provider", provider);
            write.Parameters.AddWithValue("$model", model);
            write.Parameters.AddWithValue("$now", SqliteSupport.Now());
            write.ExecuteNonQuery();
            transaction.Commit();
            changed = true;
        }
        if (changed) Changed?.Invoke();
    }

    public bool SaveManual(string id, string translation)
    {
        bool changed;
        lock (_sync)
        {
            using var connection = SqliteSupport.Open(_connectionString);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE translations
                SET translation = $translation, manual = 1, provider = 'manual', model = '', updated_at = $now
                WHERE id = $id;
                """;
            command.Parameters.AddWithValue("$translation", translation);
            command.Parameters.AddWithValue("$now", SqliteSupport.Now());
            command.Parameters.AddWithValue("$id", id);
            changed = command.ExecuteNonQuery() > 0;
        }
        if (changed) Changed?.Invoke();
        return changed;
    }

    public bool Delete(string id)
    {
        bool changed;
        lock (_sync)
        {
            using var connection = SqliteSupport.Open(_connectionString);
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM translations WHERE id = $id;";
            command.Parameters.AddWithValue("$id", id);
            changed = command.ExecuteNonQuery() > 0;
        }
        if (changed) Changed?.Invoke();
        return changed;
    }

    /// <summary>Remove automatic entries (optionally only for one project), leaving manual edits untouched.</summary>
    public int ClearAuto(string? projectId = null)
    {
        int removed;
        lock (_sync)
        {
            using var connection = SqliteSupport.Open(_connectionString);
            using var command = connection.CreateCommand();
            command.CommandText = string.IsNullOrEmpty(projectId)
                ? "DELETE FROM translations WHERE manual = 0;"
                : "DELETE FROM translations WHERE manual = 0 AND project_id = $project;";
            if (!string.IsNullOrEmpty(projectId)) command.Parameters.AddWithValue("$project", projectId);
            removed = command.ExecuteNonQuery();
        }
        if (removed > 0) Changed?.Invoke();
        return removed;
    }

    public List<TranslationEntry> Snapshot()
    {
        lock (_sync)
        {
            using var connection = SqliteSupport.Open(_connectionString);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, project_id, source_language, target_language, source, translation,
                       provider, model, manual, updated_at
                FROM translations ORDER BY updated_at DESC, project_id, source;
                """;
            using var reader = command.ExecuteReader();
            var entries = new List<TranslationEntry>();
            while (reader.Read()) entries.Add(Read(reader));
            return entries;
        }
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                using var connection = SqliteSupport.Open(_connectionString);
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM translations;";
                return Convert.ToInt32(command.ExecuteScalar());
            }
        }
    }
}

/// <summary>SQLite-backed glossary. Terms are applied by TextProtector before provider submission.</summary>
public sealed class GlossaryStore
{
    private readonly object _sync = new();
    private readonly string _connectionString;

    public event Action? Changed;

    public GlossaryStore(string dataDir)
    {
        _connectionString = SqliteSupport.ConnectionString(dataDir);
        using var connection = SqliteSupport.Open(_connectionString);
        SqliteSupport.EnableWal(connection);
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS glossary (
                id TEXT PRIMARY KEY,
                source TEXT NOT NULL,
                target TEXT NOT NULL,
                note TEXT NOT NULL,
                enabled INTEGER NOT NULL,
                case_sensitive INTEGER NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    private static GlossaryEntry Read(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        Source = reader.GetString(1),
        Target = reader.GetString(2),
        Note = reader.GetString(3),
        Enabled = reader.GetInt64(4) != 0,
        CaseSensitive = reader.GetInt64(5) != 0
    };

    public GlossaryEntry Add(string source, string target, string? note, bool enabled, bool caseSensitive)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target)) throw new ArgumentException("术语的原文和译名不能为空。");
        var entry = new GlossaryEntry { Source = source, Target = target, Note = note ?? "", Enabled = enabled, CaseSensitive = caseSensitive };
        lock (_sync)
        {
            using var connection = SqliteSupport.Open(_connectionString);
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO glossary (id, source, target, note, enabled, case_sensitive)
                VALUES ($id, $source, $target, $note, $enabled, $case);
                """;
            command.Parameters.AddWithValue("$id", entry.Id);
            command.Parameters.AddWithValue("$source", entry.Source);
            command.Parameters.AddWithValue("$target", entry.Target);
            command.Parameters.AddWithValue("$note", entry.Note);
            command.Parameters.AddWithValue("$enabled", entry.Enabled ? 1 : 0);
            command.Parameters.AddWithValue("$case", entry.CaseSensitive ? 1 : 0);
            command.ExecuteNonQuery();
        }
        Changed?.Invoke();
        return entry;
    }

    public bool Update(string id, string source, string target, string? note, bool enabled, bool caseSensitive)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target)) throw new ArgumentException("术语的原文和译名不能为空。");
        bool changed;
        lock (_sync)
        {
            using var connection = SqliteSupport.Open(_connectionString);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE glossary
                SET source = $source, target = $target, note = $note, enabled = $enabled, case_sensitive = $case
                WHERE id = $id;
                """;
            command.Parameters.AddWithValue("$source", source);
            command.Parameters.AddWithValue("$target", target);
            command.Parameters.AddWithValue("$note", note ?? "");
            command.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
            command.Parameters.AddWithValue("$case", caseSensitive ? 1 : 0);
            command.Parameters.AddWithValue("$id", id);
            changed = command.ExecuteNonQuery() > 0;
        }
        if (changed) Changed?.Invoke();
        return changed;
    }

    public bool Delete(string id)
    {
        bool removed;
        lock (_sync)
        {
            using var connection = SqliteSupport.Open(_connectionString);
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM glossary WHERE id = $id;";
            command.Parameters.AddWithValue("$id", id);
            removed = command.ExecuteNonQuery() > 0;
        }
        if (removed) Changed?.Invoke();
        return removed;
    }

    public List<GlossaryEntry> Snapshot()
    {
        lock (_sync)
        {
            using var connection = SqliteSupport.Open(_connectionString);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT id, source, target, note, enabled, case_sensitive FROM glossary ORDER BY enabled DESC, source;";
            using var reader = command.ExecuteReader();
            var entries = new List<GlossaryEntry>();
            while (reader.Read()) entries.Add(Read(reader));
            return entries;
        }
    }
}

public sealed class InstallRegistry
{
    private readonly string _path;
    private List<InstallRecord> _records;

    public InstallRegistry(string dataDir)
    {
        _path = Path.Combine(dataDir, "installs.json");
        _records = JsonFile.Load(_path, () => new List<InstallRecord>());
    }

    public List<InstallRecord> Snapshot() => _records.Select(Clone).ToList();
    public InstallRecord? Find(string gamePath) => _records.FirstOrDefault(r => string.Equals(r.GamePath, gamePath, StringComparison.OrdinalIgnoreCase));

    private static InstallRecord Clone(InstallRecord r) => new()
    {
        GamePath = r.GamePath, ProjectId = r.ProjectId, RuntimePack = r.RuntimePack, Backend = r.Backend,
        Architecture = r.Architecture, InstalledAt = r.InstalledAt,
        Files = r.Files.Select(f => new InstalledFile { RelativePath = f.RelativePath, Sha256 = f.Sha256, BackupPath = f.BackupPath }).ToList()
    };

    public void AddOrReplace(InstallRecord record)
    {
        _records.RemoveAll(r => string.Equals(r.GamePath, record.GamePath, StringComparison.OrdinalIgnoreCase));
        _records.Add(record);
        JsonFile.Save(_path, _records);
    }

    public void Remove(string gamePath)
    {
        _records.RemoveAll(r => string.Equals(r.GamePath, gamePath, StringComparison.OrdinalIgnoreCase));
        JsonFile.Save(_path, _records);
    }
}
