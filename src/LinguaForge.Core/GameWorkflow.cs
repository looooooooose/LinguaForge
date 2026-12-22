using System.Diagnostics;
using System.Text.Json.Serialization;

namespace LinguaForge;

/// <summary>A game the user has worked with. Persisted separately from the detailed install manifest.</summary>
public sealed class GameProjectRecord
{
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";
    public string GameDirectory { get; set; } = "";
    public string ExecutablePath { get; set; } = "";
    public string Engine { get; set; } = "Unity";
    public string Backend { get; set; } = "";
    public string Architecture { get; set; } = "";
    public string RuntimePack { get; set; } = "";
    public string UnityVersion { get; set; } = "";
    public string SourceLanguage { get; set; } = "ja";
    public string TargetLanguage { get; set; } = "zh-CN";
    public string LastStatus { get; set; } = "ready";
    public string LastMessage { get; set; } = "";
    public string InstalledAt { get; set; } = "";
    public string LastLaunchedAt { get; set; } = "";
    public double TotalPlaySeconds { get; set; }

    [JsonIgnore] public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Path.GetFileNameWithoutExtension(ExecutablePath) : Name;
    [JsonIgnore] public string RuntimeLabel => string.IsNullOrWhiteSpace(Backend) ? Engine : $"{Backend} {Architecture}";
    [JsonIgnore] public bool HasInstall => !string.IsNullOrWhiteSpace(InstalledAt);
    [JsonIgnore] public string PlayLabel => TotalPlaySeconds < 60 ? $"{TotalPlaySeconds:0} 秒" : $"{TotalPlaySeconds / 60:0.0} 分钟";
}

public sealed class GameLibraryData
{
    public int Version { get; set; } = 1;
    public List<GameProjectRecord> Games { get; set; } = new();
}

/// <summary>Small JSON-backed recent-games library used by the workbench home page.</summary>
public sealed class GameLibraryStore
{
    private readonly object _sync = new();
    private readonly string _path;
    private GameLibraryData _data;

    public string Path => _path;

    public GameLibraryStore(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _path = System.IO.Path.Combine(dataDir, "games.json");
        _data = JsonFile.Load(_path, () => new GameLibraryData());
        _data.Games ??= new List<GameProjectRecord>();
    }

    public List<GameProjectRecord> Snapshot()
    {
        lock (_sync) return _data.Games.Select(Clone).ToList();
    }

    public GameProjectRecord? Find(string idOrDirectory)
    {
        if (string.IsNullOrWhiteSpace(idOrDirectory)) return null;
        string normalized;
        try { normalized = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(idOrDirectory)); } catch { normalized = idOrDirectory; }
        lock (_sync)
            return _data.Games.FirstOrDefault(g =>
                string.Equals(g.ProjectId, idOrDirectory, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(NormalizePath(g.GameDirectory), normalized, StringComparison.OrdinalIgnoreCase)) is { } hit ? Clone(hit) : null;
    }

    public GameProjectRecord Upsert(GameProjectRecord project)
    {
        lock (_sync)
        {
            project.GameDirectory = NormalizePath(project.GameDirectory);
            if (!string.IsNullOrWhiteSpace(project.ExecutablePath)) project.ExecutablePath = NormalizePath(project.ExecutablePath);
            int index = _data.Games.FindIndex(g => string.Equals(g.ProjectId, project.ProjectId, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) _data.Games[index] = Clone(project);
            else _data.Games.Add(Clone(project));
            _data.Games = _data.Games.OrderByDescending(g => g.LastLaunchedAt, StringComparer.Ordinal).ThenBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
            JsonFile.Save(_path, _data);
            return Clone(project);
        }
    }

    public void Remove(string projectId)
    {
        lock (_sync)
        {
            if (_data.Games.RemoveAll(g => string.Equals(g.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) > 0)
                JsonFile.Save(_path, _data);
        }
    }

    private static GameProjectRecord Clone(GameProjectRecord source) => new()
    {
        ProjectId = source.ProjectId, Name = source.Name, GameDirectory = source.GameDirectory,
        ExecutablePath = source.ExecutablePath, Engine = source.Engine, Backend = source.Backend,
        Architecture = source.Architecture, RuntimePack = source.RuntimePack, UnityVersion = source.UnityVersion,
        SourceLanguage = source.SourceLanguage, TargetLanguage = source.TargetLanguage, LastStatus = source.LastStatus,
        LastMessage = source.LastMessage, InstalledAt = source.InstalledAt, LastLaunchedAt = source.LastLaunchedAt,
        TotalPlaySeconds = source.TotalPlaySeconds
    };

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path)); } catch { return path; }
    }
}

public sealed class GameInspection
{
    public string InputPath { get; init; } = "";
    public string GameDirectory { get; init; } = "";
    public string ExecutableName { get; init; } = "";
    public string Engine { get; init; } = "Unknown";
    public string Backend { get; init; } = "";
    public string Architecture { get; init; } = "";
    public string RuntimePack { get; init; } = "";
    public string ProjectId { get; init; } = "";
    public string UnityVersion { get; init; } = "";
    public bool IsUnity { get; init; }
    public bool HasRuntimePack { get; init; }
    public bool HasExistingLoader { get; init; }
    public string Summary { get; init; } = "";
    public string Guidance { get; init; } = "";
    public GameInfo? UnityInfo { get; init; }
    public bool CanInject => IsUnity && HasRuntimePack && !string.IsNullOrWhiteSpace(ProjectId);
    public bool SupportedRoute => CanInject;
}

public sealed class GameWorkflowResult
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public GameProjectRecord? Project { get; init; }
    public InstallRecord? Install { get; init; }
}

public sealed class GameLaunchResult
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public int ProcessId { get; init; }
    public GameProjectRecord? Project { get; init; }
}

/// <summary>
/// Application-level use cases behind the workbench: inspect a dropped exe/folder, install
/// with the user's selected language, remember the game, and launch / track it.
/// The underlying UnityInstaller remains static/low-level; this type owns workflow policy.
/// </summary>
public sealed class GameWorkflowService
{
    private readonly AppServices _services;
    private readonly GameLibraryStore _library;

    public GameWorkflowService(AppServices services, GameLibraryStore library)
    {
        _services = services;
        _library = library;
    }

    public GameLibraryStore Library => _library;

    public static string ResolveDirectory(string selectedPath)
    {
        string value = (selectedPath ?? "").Trim().Trim('"');
        if (value.Length == 0) throw new ArgumentException("请选择游戏目录或游戏 EXE。");
        string full = Path.GetFullPath(value);
        if (File.Exists(full)) return Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(full) ?? throw new InvalidOperationException("无法确定游戏目录。"));
        if (Directory.Exists(full)) return Path.TrimEndingDirectorySeparator(full);
        throw new FileNotFoundException("路径不存在：" + full);
    }

    /// <summary>Fresh, side-effect-free inspection. Never writes into the selected game directory.</summary>
    public GameInspection Inspect(string selectedPath, string? runtimeRoot = null)
    {
        string directory;
        try { directory = ResolveDirectory(selectedPath); }
        catch (Exception ex)
        {
            return new GameInspection { InputPath = selectedPath ?? "", Summary = "路径无效", Guidance = ex.Message };
        }

        if (File.Exists(Path.Combine(directory, "UnityPlayer.dll")))
        {
            try
            {
                var info = GameDetector.Detect(directory);
                // A game directory carries its stable project identity with it. Existing installs
                // without project.json keep the legacy path-based id until their next install.
                string? portableId = ProjectMemoryLayout.ReadProjectId(info.GamePath);
                if (!string.IsNullOrWhiteSpace(portableId)) info.ProjectId = portableId;
                bool hasPack = UnityInstaller.HasPack(info, runtimeRoot);
                string guidance = hasPack
                    ? $"可注入 · {info.RuntimePack} 运行库就绪。点击「一键汉化并启动」将备份原文件、安装 XUnity 并启动游戏。"
                    : $"检测到 Unity {info.Backend} {info.Architecture}，但本机缺少 {info.RuntimePack} 运行库。请补齐该运行库或使用 OCR 路径；不会向游戏写入半成品。";
                return new GameInspection
                {
                    InputPath = selectedPath, GameDirectory = info.GamePath, ExecutableName = info.ExecutableName,
                    Engine = "Unity", Backend = info.Backend, Architecture = info.Architecture, RuntimePack = info.RuntimePack,
                    ProjectId = info.ProjectId, UnityVersion = info.UnityVersion, IsUnity = true, HasRuntimePack = hasPack,
                    HasExistingLoader = info.HasExistingLoader, UnityInfo = info,
                    Summary = $"Unity {info.UnityVersion} · {info.Backend} {info.Architecture} · 入口 {info.ExecutableName}",
                    Guidance = guidance
                };
            }
            catch (Exception ex)
            {
                return new GameInspection { InputPath = selectedPath, GameDirectory = directory, Engine = "Unity", Summary = "Unity 目录检测失败", Guidance = ex.Message };
            }
        }

        string engine = SniffEngine(directory, out string executable, out string why);
        return new GameInspection
        {
            InputPath = selectedPath, GameDirectory = directory, ExecutableName = executable, Engine = engine,
            Summary = engine == "Unknown" ? "未识别到受支持的 Unity 游戏" : $"检测到 {engine}，暂不支持原生注入",
            Guidance = engine == "Unknown"
                ? "当前可直接注入的是 Unity Mono。请选择包含 UnityPlayer.dll 的游戏目录；若是其它引擎，可使用 OCR 实时翻译作为不改游戏的兜底。"
                : $"{why}。不会写入游戏目录；可使用 OCR 实时翻译覆盖该窗口，后续版本再评估引擎专用 hook。"
        };
    }

    internal static string SniffEngine(string directory, out string executable, out string why)
    {
        executable = Directory.EnumerateFiles(directory, "*.exe", SearchOption.TopDirectoryOnly)
            .OrderByDescending(f => new FileInfo(f).Length).Select(Path.GetFileName).FirstOrDefault() ?? "";
        bool rpa = Directory.EnumerateFiles(directory, "*.rpa", SearchOption.TopDirectoryOnly).Any() ||
                   Directory.Exists(Path.Combine(directory, "renpy")) ||
                   Directory.Exists(Path.Combine(directory, "game")) &&
                   Directory.EnumerateFiles(Path.Combine(directory, "game"), "*.rpyc", SearchOption.TopDirectoryOnly).Any();
        if (rpa) { why = "发现 Ren'Py 资源 (*.rpa/*.rpyc 或 renpy 目录)"; return "Ren'Py"; }
        if (Directory.EnumerateFiles(directory, "RGSS*.dll", SearchOption.TopDirectoryOnly).Any() ||
            Directory.EnumerateFiles(directory, "Game.rgss*", SearchOption.TopDirectoryOnly).Any())
        { why = "发现 RPG Maker RGSS 运行时"; return "RPG Maker"; }
        if (File.Exists(Path.Combine(directory, "resources", "app.asar")) ||
            Directory.Exists(Path.Combine(directory, "resources", "app.asar.unpacked")))
        { why = "发现 Electron resources/app.asar"; return "Electron"; }
        why = "未发现 UnityPlayer.dll";
        return "Unknown";
    }

    /// <summary>
    /// Fresh inspect → verified install → remember project. Never trust a previous form snapshot.
    /// </summary>
    public async Task<GameWorkflowResult> InstallAsync(string selectedPath, string? sourceLang = null, string? targetLang = null,
        bool allowExistingLoader = false, IProgress<string>? progress = null, CancellationToken ct = default, string? runtimeRoot = null)
    {
        var check = Inspect(selectedPath, runtimeRoot);
        if (!check.IsUnity || check.UnityInfo is null) return new GameWorkflowResult { Ok = false, Message = check.Guidance };
        if (!check.HasRuntimePack) return new GameWorkflowResult { Ok = false, Message = check.Guidance };
        if (check.HasExistingLoader && !allowExistingLoader) return new GameWorkflowResult { Ok = false, Message = "检测到已有加载器。确认覆盖前请明确允许覆盖；原文件会被备份。" };

        string source = string.IsNullOrWhiteSpace(sourceLang) ? _services.Settings.SourceLanguage : sourceLang;
        string target = string.IsNullOrWhiteSpace(targetLang) ? _services.Settings.TargetLanguage : targetLang;
        progress?.Report("正在校验并安装汉化运行库…");
        var install = await UnityInstaller.InstallAsync(check.UnityInfo, source, target, _services.Settings.Port,
            _services.Settings.ApiToken, _services.DataDir, _services.Installs, allowExistingLoader, progress, ct, runtimeRoot).ConfigureAwait(false);
        try
        {
            ProjectMemoryLayout.EnsureProject(check.GameDirectory, check.ProjectId,
                Path.GetFileNameWithoutExtension(check.ExecutableName));
        }
        catch
        {
            // The translation file is optional for injection. If project.json cannot be written,
            // the coordinator simply keeps using the legacy SQLite memory for this game.
        }
        var record = _library.Find(check.ProjectId) ?? new GameProjectRecord { ProjectId = check.ProjectId };
        record.Name = string.IsNullOrWhiteSpace(record.Name) ? Path.GetFileNameWithoutExtension(check.ExecutableName) : record.Name;
        record.GameDirectory = check.GameDirectory;
        record.ExecutablePath = Path.Combine(check.GameDirectory, check.ExecutableName);
        record.Engine = "Unity"; record.Backend = check.Backend; record.Architecture = check.Architecture;
        record.RuntimePack = check.RuntimePack; record.UnityVersion = check.UnityVersion;
        record.SourceLanguage = source; record.TargetLanguage = target; record.InstalledAt = install.InstalledAt;
        record.LastStatus = "installed"; record.LastMessage = "汉化运行库已安装，可启动游戏";
        record = _library.Upsert(record);
        return new GameWorkflowResult { Ok = true, Message = "汉化运行库已安装并已备份原文件。", Project = record, Install = install };
    }

    public async Task<GameWorkflowResult> UninstallAsync(string projectIdOrDirectory, Action<string>? report = null, CancellationToken ct = default)
    {
        var project = _library.Find(projectIdOrDirectory);
        string directory = project?.GameDirectory ?? ResolveDirectory(projectIdOrDirectory);
        string summary = await UnityInstaller.UninstallAsync(directory, _services.Installs, report, ct).ConfigureAwait(false);
        if (project is not null)
        {
            project.InstalledAt = ""; project.LastStatus = "restored"; project.LastMessage = summary;
            _library.Upsert(project);
        }
        return new GameWorkflowResult { Ok = true, Message = summary, Project = project };
    }

    /// <summary>Start the selected game and track its run time in the recent-games library.</summary>
    public Task<GameLaunchResult> LaunchAsync(string idOrDirectory)
    {
        var project = _library.Find(idOrDirectory);
        if (project is null)
        {
            var inspection = Inspect(idOrDirectory);
            if (!inspection.IsUnity) return Task.FromResult(new GameLaunchResult { Ok = false, Message = inspection.Guidance });
            project = _library.Find(inspection.ProjectId) ?? new GameProjectRecord
            {
                ProjectId = inspection.ProjectId, Name = Path.GetFileNameWithoutExtension(inspection.ExecutableName),
                GameDirectory = inspection.GameDirectory, ExecutablePath = Path.Combine(inspection.GameDirectory, inspection.ExecutableName),
                Engine = "Unity", Backend = inspection.Backend, Architecture = inspection.Architecture,
                RuntimePack = inspection.RuntimePack, UnityVersion = inspection.UnityVersion
            };
        }
        string exe = string.IsNullOrWhiteSpace(project.ExecutablePath) ? Path.Combine(project.GameDirectory, "") : project.ExecutablePath;
        if (!File.Exists(exe)) return Task.FromResult(new GameLaunchResult { Ok = false, Message = "没有找到游戏启动程序：" + exe, Project = project });
        try
        {
            var psi = new ProcessStartInfo(exe) { WorkingDirectory = project.GameDirectory, UseShellExecute = true };
            var process = Process.Start(psi);
            if (process is null) return Task.FromResult(new GameLaunchResult { Ok = false, Message = "Windows 未能启动游戏进程。", Project = project });
            project.LastLaunchedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"); project.LastStatus = "launched";
            project.LastMessage = "游戏已启动，等待 XUnity 在游戏内翻译。";
            project = _library.Upsert(project);
            _ = TrackPlayAsync(project.ProjectId, process);
            return Task.FromResult(new GameLaunchResult { Ok = true, Message = "游戏已启动。首次翻译由游戏内 XUnity 发起。", ProcessId = process.Id, Project = project });
        }
        catch (Exception ex)
        {
            return Task.FromResult(new GameLaunchResult { Ok = false, Message = "启动游戏失败：" + ex.Message, Project = project });
        }
    }

    private async Task TrackPlayAsync(string projectId, Process process)
    {
        try
        {
            var started = DateTime.UtcNow;
            await process.WaitForExitAsync().ConfigureAwait(false);
            var elapsed = (DateTime.UtcNow - started).TotalSeconds;
            var record = _library.Find(projectId);
            if (record is null) return;
            record.TotalPlaySeconds += Math.Max(0, elapsed);
            record.LastStatus = "ready"; record.LastMessage = $"上次游玩 {elapsed:0} 秒";
            _library.Upsert(record);
        }
        catch { /* play-time accounting is best effort and must never crash the app */ }
    }

    /// <summary>Rename a recent-game card without touching the game directory.</summary>
    public GameProjectRecord? Rename(string projectId, string alias)
    {
        var record = _library.Find(projectId);
        if (record is null) return null;
        record.Name = string.IsNullOrWhiteSpace(alias) ? Path.GetFileNameWithoutExtension(record.ExecutablePath) : alias.Trim();
        return _library.Upsert(record);
    }
}
