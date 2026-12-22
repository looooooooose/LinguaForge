using System.Diagnostics;
using System.Reflection.PortableExecutable;

namespace LinguaForge;

public sealed class GameInfo
{
    public string GamePath { get; set; } = "";
    public string ExecutableName { get; set; } = "";
    public string Backend { get; set; } = "";
    public string Architecture { get; set; } = "";
    public string RuntimePack { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string UnityVersion { get; set; } = "";
    public bool HasExistingLoader { get; set; }
    public string Display => $"{ExecutableName} · Unity {UnityVersion} · {Backend} {Architecture} · 项目 {ProjectId}";
}

public static class GameDetector
{
    public static GameInfo? TryDetect(string directory)
    {
        try { return Detect(directory); }
        catch { return null; }
    }

    public static GameInfo Detect(string directory)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("游戏目录不存在：" + root);
        string unityPlayer = Path.Combine(root, "UnityPlayer.dll");
        if (!File.Exists(unityPlayer)) throw new InvalidOperationException("没有找到 UnityPlayer.dll；这不是标准的 Unity 游戏目录。");

        string arch;
        try
        {
            using var fs = File.OpenRead(unityPlayer);
            using var pe = new PEReader(fs);
            var machine = pe.PEHeaders.CoffHeader.Machine;
            arch = machine == Machine.Amd64 ? "x64" : machine == Machine.I386 ? "x86" : throw new InvalidOperationException("不支持的 Unity 架构：" + machine);
        }
        catch (InvalidOperationException) { throw; }
        catch (Exception ex) { throw new InvalidOperationException("无法读取 UnityPlayer.dll 的 PE 架构：" + ex.Message, ex); }

        string[] dataDirs = Directory.GetDirectories(root, "*_Data");
        bool il2cpp = File.Exists(Path.Combine(root, "GameAssembly.dll")) ||
                      dataDirs.Any(d => Directory.Exists(Path.Combine(d, "il2cpp_data")));
        bool mono = dataDirs.Any(d => File.Exists(Path.Combine(d, "Managed", "Assembly-CSharp.dll"))) ||
                    Directory.Exists(Path.Combine(root, "MonoBleedingEdge"));
        string backend = il2cpp ? "IL2CPP" : mono ? "Mono" : "";
        if (backend.Length == 0) throw new InvalidOperationException("没有识别到 Mono/IL2CPP 运行时布局。可能不是受支持的 Unity 启动方式。");

        var exeCandidates = Directory.GetFiles(root, "*.exe", SearchOption.TopDirectoryOnly)
            .Where(f => !Path.GetFileName(f).Contains("UnityCrashHandler", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => new FileInfo(f).Length).ToList();
        if (exeCandidates.Count == 0) throw new InvalidOperationException("游戏目录没有找到启动 EXE。");
        string exe = exeCandidates[0];
        string version = "";
        try { version = FileVersionInfo.GetVersionInfo(unityPlayer).FileVersion ?? ""; } catch { }
        if (string.IsNullOrWhiteSpace(version)) version = "未知";

        string key = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();
        string projectId = "g" + Security.Sha256Text(key)[..12];
        string pack = $"{backend}-{arch}";
        return new GameInfo
        {
            GamePath = root,
            ExecutableName = Path.GetFileName(exe),
            Backend = backend,
            Architecture = arch,
            RuntimePack = pack,
            ProjectId = projectId,
            UnityVersion = version,
            HasExistingLoader = File.Exists(Path.Combine(root, "winhttp.dll")) ||
                                File.Exists(Path.Combine(root, "doorstop_config.ini")) ||
                                Directory.Exists(Path.Combine(root, "BepInEx"))
        };
    }
}
