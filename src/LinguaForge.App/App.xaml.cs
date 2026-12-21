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
