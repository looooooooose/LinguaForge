using System.Windows;
using System.Windows.Threading;

namespace LinguaForge;

public partial class App : Application
{
    private AppServices? _services;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string? dataDir = null;
        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (string.Equals(e.Args[i], "--data-dir", StringComparison.OrdinalIgnoreCase))
                dataDir = e.Args[i + 1];
        }

        try
        {
            _services = AppServices.Create(dataDir);
            // If a previous install/update was interrupted by a crash or forced exit,
            // restore the affected game from its durable journal before showing the UI.
            try { UnityInstaller.RecoverPendingTransactions(_services.Installs, dataDir: _services.DataDir); }
            catch (Exception ex)
            {
                MessageBox.Show("检测到未完成的安装事务，但暂时无法自动恢复：\n" + ex.Message +
                                "\n\n请保留游戏目录，重新启动 LinguaForge 或稍后重试。", "LinguaForge",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            try
            {
                // Upgrade v0.12 SQLite memories into each game's portable LinguaForge\memory file
                // immediately, even before the next XUnity request arrives.
                if (_services.Settings.UseIncrementalMemory)
                {
                    var legacy = _services.Memory.Snapshot();
                    foreach (var install in _services.Installs.Snapshot())
                    {
                        if (!System.IO.Directory.Exists(install.GamePath)) continue;
                        var project = _services.GameLibrary.Find(install.ProjectId) ?? _services.GameLibrary.Find(install.GamePath);
                        string from = LanguageCodes.Normalize(project?.SourceLanguage ?? _services.Settings.SourceLanguage);
                        string to = LanguageCodes.Normalize(project?.TargetLanguage ?? _services.Settings.TargetLanguage);
                        if (!legacy.Any(e => string.Equals(e.ProjectId, install.ProjectId, StringComparison.OrdinalIgnoreCase) &&
                                             string.Equals(LanguageCodes.Normalize(e.SourceLanguage), from, StringComparison.OrdinalIgnoreCase) &&
                                             string.Equals(LanguageCodes.Normalize(e.TargetLanguage), to, StringComparison.OrdinalIgnoreCase) &&
                                             !string.IsNullOrWhiteSpace(e.Source) && !string.IsNullOrWhiteSpace(e.Translation))) continue;
                        var bucket = _services.ProjectMemory.Open(install.ProjectId, from, to);
                        if (bucket != null) _services.Coordinator.ImportLegacyMemory(bucket, install.ProjectId, from, to);
                    }
                }
            }
            catch { /* best-effort migration; legacy SQLite memory remains usable */ }
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法打开本地数据目录：\n" + ex.Message, "LinguaForge", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        var window = new MainWindow(_services);
        MainWindow = window;
        window.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show("界面操作出现未处理错误：\n" + e.Exception.Message, "LinguaForge", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _services?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        base.OnExit(e);
    }
}
