namespace LinguaForge;

/// <summary>Composition root for the non-UI services. Data stays in a user-selected local directory.</summary>
public sealed class AppServices : IAsyncDisposable
{
    public string DataDir { get; }
    public SettingsStore SettingsStore { get; }
    public AppSettings Settings => SettingsStore.Value;
    public TranslationStore Memory { get; }
    public GlossaryStore Glossary { get; }
    public InstallRegistry Installs { get; }
    public ProjectMemoryManager ProjectMemory { get; }
    public GameLibraryStore GameLibrary { get; }
    public GameWorkflowService Workflow { get; }
    public ProviderRouter Router { get; }
    public TranslationCoordinator Coordinator { get; }
    public LocalBridge Bridge { get; }
    public string? LastBridgeError { get; private set; }

    private AppServices(string dataDir)
    {
        DataDir = dataDir;
        SettingsStore = new SettingsStore(dataDir);
        Memory = new TranslationStore(dataDir);
        Glossary = new GlossaryStore(dataDir);
        Installs = new InstallRegistry(dataDir);
        ProjectMemory = new ProjectMemoryManager(Installs);
        GameLibrary = new GameLibraryStore(dataDir);
        Router = new ProviderRouter();
        Coordinator = new TranslationCoordinator(SettingsStore, Memory, Glossary, Router, ProjectMemory);
        Bridge = new LocalBridge(SettingsStore, Coordinator);
        Workflow = new GameWorkflowService(this, GameLibrary);
    }

    public static AppServices Create(string? dataDir = null)
    {
        string dir = dataDir
                     ?? Environment.GetEnvironmentVariable("LINGUAFORGE_DATA_DIR")
                     ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LinguaForge");
        return new AppServices(Path.GetFullPath(dir));
    }

    public async Task<bool> StartBridgeAsync(CancellationToken ct = default)
    {
        try
        {
            await Bridge.StartAsync(ct);
            LastBridgeError = null;
            return true;
        }
        catch (Exception ex)
        {
            LastBridgeError = ex.Message;
            return false;
        }
    }

    public async Task<bool> RestartBridgeAsync(int port, CancellationToken ct = default)
    {
        await Bridge.StopAsync();
        Settings.Port = Math.Clamp(port, 1024, 65535);
        SettingsStore.Save();
        return await StartBridgeAsync(ct);
    }

    public void SaveSettings() => SettingsStore.Save();

    public async ValueTask DisposeAsync()
    {
        await Bridge.DisposeAsync();
    }
}
