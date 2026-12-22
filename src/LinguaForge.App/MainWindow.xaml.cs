using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace LinguaForge;

public partial class MainWindow : Window
{
    private readonly AppServices _services;
    private readonly DispatcherTimer _statusTimer;
    private GameInspection? _homeInspection;
    private bool _workflowBusy;
    private bool _libraryBusy;
    private string _homeLibrarySignature = "";
    private int _homeInspectVersion;
    private List<TranslationEntry> _memoryEntries = new();
    private TranslationEntry? _selectedMemoryEntry;
    private List<ProjectMemoryBucket> _memoryArchiveBuckets = new();
    private string? _memoryArchiveError;
    private int _memoryArchiveUnits;
    private int _memoryArchiveManualUnits;
    private int _memoryArchiveAutoUnits;
    private int _memoryArchiveViews;
    private int _memoryArchiveCorruptLines;
    private bool _updatingMemorySettings;
    private GlossaryEntry? _selectedGlossaryEntry;
    private bool _uiReady;
    private bool _installing;
    private OcrWindowController? _ocrController;
    private const int OcrHotkeyId = 0x4F43;
    private const int SingleShotHotkeyId = 0x4F44;
    private HwndSource? _hwndSource;
    private bool _hotkeyRegistered;
    private bool _singleShotHotkeyRegistered;
    private NativeMethods.NOTIFYICONDATA _trayData;
    private bool _trayIconAdded;

    private static readonly Brush DropIdleBackground = MakeBrush("#FFF6FEFC");
    private static readonly Brush DropHoverBackground = MakeBrush("#FFE6FBF7");
    private static readonly Brush DropIdleBorder = MakeBrush("#FF99F6E4");
    private static readonly Brush DropHoverBorder = MakeBrush("#FF0F766E");
    private static readonly Brush InkTextBrush = MakeBrush("#FF172033");
    private static readonly Brush AccentTextBrush = MakeBrush("#FF0F766E");
    private static readonly Brush DangerTextBrush = MakeBrush("#FFB42318");
    private static readonly Brush WarningTextBrush = MakeBrush("#FFB54708");
    private static readonly Brush SuccessPanelBackground = MakeBrush("#FFF0FDFA");
    private static readonly Brush SuccessPanelBorder = MakeBrush("#FF99F6E4");
    private static readonly Brush ErrorPanelBackground = MakeBrush("#FFFEF3F2");
    private static readonly Brush ErrorPanelBorder = MakeBrush("#FFFECDCA");
    private static readonly Brush InstalledStatusBackground = MakeBrush("#FFE0F2EF");
    private static readonly Brush InstalledStatusForeground = MakeBrush("#FF0F766E");
    private static readonly Brush NeutralStatusBackground = MakeBrush("#FFF2F4F7");
    private static readonly Brush NeutralStatusForeground = MakeBrush("#FF475467");
    private static readonly Brush LaunchStatusBackground = MakeBrush("#FFEFF8FF");
    private static readonly Brush LaunchStatusForeground = MakeBrush("#FF175CD3");
    private static readonly Brush MutedTextBrush = MakeBrush("#FF667085");
    private static readonly Brush AccentPanelBackground = MakeBrush("#FFE0F2EF");

    private static SolidColorBrush MakeBrush(string hex)
        => new((Color)ColorConverter.ConvertFromString(hex)!);

    public MainWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statusTimer.Tick += (_, _) => UpdateRuntimeStatus();
        StateChanged += MainWindow_StateChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
        if (_hwndSource == null) return;
        _hwndSource.AddHook(WndProc);
        uint key = (uint)KeyInterop.VirtualKeyFromKey(Key.O);
        _hotkeyRegistered = NativeMethods.RegisterHotKey(_hwndSource.Handle, OcrHotkeyId,
            NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT, key);
        _singleShotHotkeyRegistered = NativeMethods.RegisterHotKey(_hwndSource.Handle, SingleShotHotkeyId,
            NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_SHIFT | NativeMethods.MOD_NOREPEAT, key);
        _trayData = new NativeMethods.NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd = _hwndSource.Handle,
            uID = 1,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            uCallbackMessage = NativeMethods.TrayCallbackMessage,
            hIcon = NativeMethods.LoadIconW(IntPtr.Zero, new IntPtr(32512)),
            szTip = "灵译 LinguaForge · 常驻 OCR Ctrl+Alt+O / 单次 OCR Ctrl+Alt+Shift+O（双击恢复窗口）",
            szInfo = "",
            szInfoTitle = ""
        };
        _trayIconAdded = NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_ADD, ref _trayData);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == OcrHotkeyId)
        {
            handled = true;
            Dispatcher.BeginInvoke(new Action(async () => await ToggleOcrFromHotkeyAsync()));
        }
        else if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == SingleShotHotkeyId)
        {
            handled = true;
            Dispatcher.BeginInvoke(new Action(async () => await ToggleSingleShotFromHotkeyAsync()));
        }
        else if (msg == (int)NativeMethods.TrayCallbackMessage && _trayIconAdded)
        {
            int notification = (int)(lParam.ToInt64() & 0xFFFF);
            if (notification == NativeMethods.WM_LBUTTONDBLCLK || notification == NativeMethods.WM_RBUTTONUP)
            {
                handled = true;
                Dispatcher.BeginInvoke(new Action(RestoreMainWindowFromTray));
            }
        }
        return IntPtr.Zero;
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _trayIconAdded && IsVisible)
        {
            ShowInTaskbar = false;
            Hide();
            FooterStatusText.Text = "已最小化到系统托盘：双击托盘图标（或右键）恢复；Ctrl+Alt+O 始终可用。";
        }
    }

    private void RestoreMainWindowFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        FillMemorySettingsControls();
        _uiReady = true;
        _statusTimer.Start();
        DataDirText.Text = "本地数据目录：" + _services.DataDir;
        UnitySourceLangBox.Text = _services.Settings.SourceLanguage;
        UnityTargetLangBox.Text = _services.Settings.TargetLanguage;
        MainTabs.SelectedItem = WorkbenchTab;
        RefreshProviders();
        RefreshMemory();
        RefreshGlossary();
        RefreshHomeLibrary();
        UpdateHomePrimaryState();
        FillOcrSettingsControls();
        RefreshOcrAvailability();
        RefreshOcrWindows();
        UpdateRuntimeStatus();
        OcrHotkeyText.Text = _hotkeyRegistered
            ? "热键：Ctrl+Alt+O 启停常驻 OCR；Ctrl+Alt+Shift+O 即框即译（单次）。" +
              (_singleShotHotkeyRegistered ? " 两个热键均已注册；目标窗口在前台时可直接按下。" : " 单次 OCR 热键注册失败，可用下方按钮。")
            : "全局热键 Ctrl+Alt+O 注册失败（可能被其他程序占用）；仍可使用下方按钮。";

        if (_services.Bridge.IsRunning)
        {
            FooterStatusText.Text = $"翻译桥已在运行：127.0.0.1:{_services.Bridge.Port}";
            return;
        }
        FooterStatusText.Text = $"正在启动翻译桥（127.0.0.1:{_services.Settings.Port}）…";
        await _services.StartBridgeAsync();
        UpdateRuntimeStatus();
        if (!_services.Bridge.IsRunning)
        {
            FooterStatusText.Text = "翻译桥未能启动：" + _services.LastBridgeError;
            BridgeStatusText.Text = "桥接：启动失败";
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _statusTimer.Stop();
        _ocrController?.Stop();
        if (_hwndSource != null)
        {
            if (_hotkeyRegistered) NativeMethods.UnregisterHotKey(_hwndSource.Handle, OcrHotkeyId);
            if (_singleShotHotkeyRegistered) NativeMethods.UnregisterHotKey(_hwndSource.Handle, SingleShotHotkeyId);
            if (_trayIconAdded)
            {
                var data = _trayData;
                NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, ref data);
                _trayIconAdded = false;
            }
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
    }

    private void UpdateRuntimeStatus()
    {
        bool running = _services.Bridge.IsRunning && _services.Bridge.IsKestrel;
        BridgeStatusText.Text = running
            ? $"● 翻译桥运行中 · 127.0.0.1:{_services.Bridge.Port}"
            : "○ 翻译桥未运行";
        OverviewBridgeText.Text = running ? $"运行中 · 端口 {_services.Bridge.Port}" : "未启动";
        OverviewMemoryText.Text = $"{_services.Memory.Count} 条";
        OverviewProviderText.Text = _services.Settings.ActiveProvider?.Name ?? "未配置";
        OverviewDirectionText.Text = $"{_services.Settings.SourceLanguage} → {_services.Settings.TargetLanguage}";
        var active = _services.Settings.ActiveProvider;
        ActiveProviderText.Text = active == null ? "当前途径：未选择" : $"当前途径：{active.Name}";
        FooterStatusText.Text = $"{_services.Bridge.LastMessage}  ·  记录数 {_services.Memory.Count}";
        if (!running && !string.IsNullOrEmpty(_services.LastBridgeError))
            FooterStatusText.Text += "  ·  桥接错误：" + _services.LastBridgeError;
        if (_uiReady) RefreshHomeLibrary(force: false);
    }

    private void RefreshStatus_Click(object sender, RoutedEventArgs e)
    {
        UpdateRuntimeStatus();
        RefreshMemory(_selectedMemoryEntry?.Id);
        RefreshGlossary(_selectedGlossaryEntry?.Id);
        RefreshProviders(ProviderList.SelectedItem is ProviderProfile p ? p.Id : null);
        RefreshHomeLibrary();
    }

    private static void ShowWarning(string text) => MessageBox.Show(text, "灵译 LinguaForge", MessageBoxButton.OK, MessageBoxImage.Warning);
    private static void ShowInfo(string text) => MessageBox.Show(text, "灵译 LinguaForge", MessageBoxButton.OK, MessageBoxImage.Information);

    // ---------------------------------------------------------------------
    // Translation providers
    // ---------------------------------------------------------------------

    private void RefreshProviders(string? selectId = null)
    {
        var list = _services.Settings.Providers.ToList();
        string? wanted = selectId ?? (ProviderList.SelectedItem as ProviderProfile)?.Id ?? _services.Settings.ActiveProviderId;
        ProviderList.ItemsSource = list;
        ProviderList.SelectedItem = list.FirstOrDefault(p => p.Id == wanted) ?? list.FirstOrDefault();
        UpdateRuntimeStatus();
    }

    private void ProviderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || ProviderList.SelectedItem is not ProviderProfile profile) return;
        ProviderNameBox.Text = profile.Name;
        ProviderBaseUrlBox.Text = profile.BaseUrl;
        ProviderModelBox.Text = profile.Model;
        ProviderTemperatureBox.Text = profile.Temperature.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        ProviderTimeoutBox.Text = profile.TimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ProviderKindBox.SelectedIndex = profile.Kind == ProviderKinds.LibreTranslate ? 1 : 0;
        ProviderApiKeyBox.Password = Security.Unprotect(profile.ApiKeyProtected);
        ProviderStatusText.Text = profile.Id == _services.Settings.ActiveProviderId ? "这是当前使用的翻译途径。" : "修改后请点击「保存修改」；点击「设为当前」会同时保存并启用它。";
    }

    private string SelectedProviderKind()
        => (ProviderKindBox.SelectedItem as ComboBoxItem)?.Tag as string ?? ProviderKinds.OpenAiCompatible;

    private bool PopulateProfileFromFields(ProviderProfile profile, out string error)
    {
        error = "";
        string name = ProviderNameBox.Text.Trim();
        string baseUrl = ProviderBaseUrlBox.Text.Trim();
        if (name.Length == 0) { error = "请填写途径名称。"; return false; }
        if (baseUrl.Length == 0) { error = "请填写 Base URL。"; return false; }
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "Base URL 必须是 http:// 或 https:// 开头的完整地址。";
            return false;
        }
        if (!double.TryParse(ProviderTemperatureBox.Text.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double temperature) || temperature < 0 || temperature > 2)
        {
            error = "Temperature 必须在 0 到 2 之间。";
            return false;
        }
        if (!int.TryParse(ProviderTimeoutBox.Text.Trim(), out int timeout) || timeout < 5 || timeout > 900)
        {
            error = "超时秒数必须在 5 到 900 之间。";
            return false;
        }
        profile.Name = name;
        profile.Kind = SelectedProviderKind();
        profile.BaseUrl = baseUrl;
        profile.Model = ProviderModelBox.Text.Trim();
        profile.Temperature = temperature;
        profile.TimeoutSeconds = timeout;
        profile.ApiKeyProtected = string.IsNullOrEmpty(ProviderApiKeyBox.Password) ? "" : Security.Protect(ProviderApiKeyBox.Password);
        if (profile.Kind == ProviderKinds.OpenAiCompatible && profile.Model.Length == 0)
        {
            error = "OpenAI 兼容途径需要填写模型名。";
            return false;
        }
        return true;
    }

    private void ProviderSave_Click(object sender, RoutedEventArgs e)
    {
        if (ProviderList.SelectedItem is not ProviderProfile profile) return;
        if (!PopulateProfileFromFields(profile, out string error)) { ShowWarning(error); return; }
        _services.SaveSettings();
        RefreshProviders(profile.Id);
        ProviderStatusText.Text = "已保存。API Key 已使用 Windows DPAPI 加密保存，不会写入日志。";
    }

    private void ProviderSetActive_Click(object sender, RoutedEventArgs e)
    {
        if (ProviderList.SelectedItem is not ProviderProfile profile) return;
        if (!PopulateProfileFromFields(profile, out string error)) { ShowWarning(error); return; }
        _services.Settings.ActiveProviderId = profile.Id;
        _services.SaveSettings();
        RefreshProviders(profile.Id);
        UpdateRuntimeStatus();
        ProviderStatusText.Text = $"已将「{profile.Name}」设为当前翻译途径。";
    }

    private void ProviderNew_Click(object sender, RoutedEventArgs e)
    {
        var profile = new ProviderProfile { Name = "新翻译途径", Kind = ProviderKinds.OpenAiCompatible, BaseUrl = "", Model = "", Temperature = 0.2, TimeoutSeconds = 120 };
        _services.Settings.Providers.Add(profile);
        _services.SaveSettings();
        RefreshProviders(profile.Id);
        ProviderList.Focus();
        ProviderStatusText.Text = "已创建新途径，请填写配置后点击「保存修改」。";
    }

    private void ProviderDelete_Click(object sender, RoutedEventArgs e)
    {
        if (ProviderList.SelectedItem is not ProviderProfile profile) return;
        if (_services.Settings.Providers.Count <= 1) { ShowWarning("至少需要保留一个翻译途径。"); return; }
        var answer = MessageBox.Show($"要删除翻译途径「{profile.Name}」吗？", "灵译 LinguaForge", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        _services.Settings.Providers.Remove(profile);
        if (_services.Settings.ActiveProviderId == profile.Id)
            _services.Settings.ActiveProviderId = _services.Settings.Providers[0].Id;
        _services.SaveSettings();
        RefreshProviders();
        UpdateRuntimeStatus();
        ProviderStatusText.Text = "已删除所选途径。";
    }

    private async void ProviderTest_Click(object sender, RoutedEventArgs e)
    {
        if (ProviderList.SelectedItem is not ProviderProfile selected) return;
        var probe = new ProviderProfile { Id = selected.Id };
        if (!PopulateProfileFromFields(probe, out string error)) { ShowWarning(error); return; }
        ProviderStatusText.Text = "正在测试当前输入（使用短句：こんにちは、世界！）…";
        if (sender is Button button) button.IsEnabled = false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(probe.TimeoutSeconds, 5, 900) + 15));
            var result = await _services.Router.TranslateAsync(probe, _services.Settings.SourceLanguage, _services.Settings.TargetLanguage,
                new[] { "こんにちは、世界！" }, cts.Token);
            string shown = result.Length > 0 ? result[0] : "";
            if (shown.Length > 200) shown = shown[..200] + "…";
            ProviderStatusText.Text = $"连接成功，模型返回：{shown}";
        }
        catch (Exception ex)
        {
            ProviderStatusText.Text = "测试失败：" + ex.Message;
        }
        finally
        {
            if (sender is Button button2) button2.IsEnabled = true;
        }
    }

    // ---------------------------------------------------------------------
    // Translation memory
    // ---------------------------------------------------------------------

    private void RefreshMemory(string? selectId = null, bool reloadArchive = true)
    {
        if (reloadArchive) ReloadMemoryArchive();
        var all = _services.Memory.Snapshot();
        string query = MemorySearchBox?.Text?.Trim() ?? "";
        IEnumerable<TranslationEntry> filtered = all;
        if (query.Length > 0)
        {
            filtered = all.Where(entry =>
                entry.Source.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                entry.Translation.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                entry.ProjectId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                entry.Provider.Contains(query, StringComparison.CurrentCultureIgnoreCase));
        }
        _memoryEntries = filtered.ToList();
        string? wanted = selectId ?? _selectedMemoryEntry?.Id;
        MemoryGrid.ItemsSource = _memoryEntries;
        var selectEntry = _memoryEntries.FirstOrDefault(entry => entry.Id == wanted);
        MemoryGrid.SelectedItem = selectEntry;

        string summary = $"SQLite 共 {all.Count} 条 · 人工 {all.Count(x => x.Manual)} · 自动 {all.Count(x => !x.Manual)}";
        if (_memoryArchiveError != null)
            summary += " · 每游戏翻译档读取失败：" + _memoryArchiveError;
        else if (_memoryArchiveBuckets.Count > 0)
            summary += $" · 每游戏翻译档 {_memoryArchiveBuckets.Count} 个文件 / {_memoryArchiveUnits} 个 Unit / {_memoryArchiveViews} 个 View（人工 {_memoryArchiveManualUnits}）";
        else
            summary += " · 暂无每游戏翻译档";
        if (_memoryArchiveError == null && _memoryArchiveCorruptLines > 0)
            summary += $" · 已跳过损坏行 {_memoryArchiveCorruptLines}";
        if (query.Length > 0) summary += $" · 筛选结果 {_memoryEntries.Count}";
        MemorySummaryText.Text = summary;

        if (selectEntry == null)
        {
            _selectedMemoryEntry = null;
            MemorySourceText.Text = "选择上方一条记忆后，可在此改写为人工译文。";
            TranslationEditBox.Text = "";
        }
        UpdateMemoryFileInfoText();
    }

    private void MemoryGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MemoryGrid.SelectedItem is TranslationEntry entry)
        {
            _selectedMemoryEntry = entry;
            MemorySourceText.Text = $"原文：{entry.Source}    ·    项目 {entry.ProjectId}    ·    {entry.Origin}";
            TranslationEditBox.Text = entry.Translation;
            MemoryEditHint.Foreground = MutedTextBrush;
            MemoryEditHint.Text = entry.Manual
                ? "人工译文已锁定，自动翻译不会覆盖它；保存/删除会同步到该游戏的翻译档。"
                : "这是自动译文；修改并保存后会锁定为人工译文，并同步到该游戏的翻译档。";
            UpdateMemoryFileInfoText();
        }
    }

    private void MemorySearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_uiReady) RefreshMemory(reloadArchive: false);
    }

    private void MemoryRefresh_Click(object sender, RoutedEventArgs e) => RefreshMemory(_selectedMemoryEntry?.Id);

    private int ClearXUnityGeneratedCaches()
    {
        int removed = 0;
        foreach (var install in _services.Installs.Snapshot())
            removed += UnityInstaller.ClearGeneratedXunityCache(install.GamePath);
        return removed;
    }

    // ---------------------------------------------------------------------
    // Per-game incremental memory archive (LinguaForge\memory under the game directory)
    // ---------------------------------------------------------------------

    private void FillMemorySettingsControls()
    {
        var settings = _services.Settings;
        UseIncrementalMemoryCheckBox.IsChecked = settings.UseIncrementalMemory;
        IncludePreviousContextCheckBox.IsChecked = settings.IncludePreviousContext;
        MemorySettingsStatusText.Foreground = MutedTextBrush;
        MemorySettingsStatusText.Text = "切换后立即保存并生效。";
        UpdateMemorySettingsDisplay();
    }

    private void UpdateMemorySettingsDisplay()
    {
        bool enabled = UseIncrementalMemoryCheckBox.IsChecked == true;
        MemoryArchiveModeText.Text = enabled ? "已启用" : "未启用";
        MemoryArchiveModeText.Foreground = enabled ? AccentTextBrush : NeutralStatusForeground;
        MemoryArchiveBadge.Background = enabled ? AccentPanelBackground : NeutralStatusBackground;
    }

    private void MemorySettingsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _updatingMemorySettings) return;
        bool useIncremental = UseIncrementalMemoryCheckBox.IsChecked == true;
        bool includePrevious = IncludePreviousContextCheckBox.IsChecked == true;
        var settings = _services.Settings;
        if (settings.UseIncrementalMemory == useIncremental && settings.IncludePreviousContext == includePrevious)
        {
            UpdateMemorySettingsDisplay();
            return;
        }
        bool oldUseIncremental = settings.UseIncrementalMemory;
        bool oldIncludePrevious = settings.IncludePreviousContext;
        settings.UseIncrementalMemory = useIncremental;
        settings.IncludePreviousContext = includePrevious;
        try
        {
            _services.SaveSettings();
            MemorySettingsStatusText.Foreground = AccentTextBrush;
            MemorySettingsStatusText.Text =
                $"已保存并生效：每游戏翻译档{(useIncremental ? "已启用" : "未启用")}；增量翻译" +
                $"{(includePrevious ? "会带上上一句作参考" : "只翻译新增片段")}。";
        }
        catch (Exception ex)
        {
            settings.UseIncrementalMemory = oldUseIncremental;
            settings.IncludePreviousContext = oldIncludePrevious;
            _updatingMemorySettings = true;
            try
            {
                UseIncrementalMemoryCheckBox.IsChecked = oldUseIncremental;
                IncludePreviousContextCheckBox.IsChecked = oldIncludePrevious;
            }
            finally { _updatingMemorySettings = false; }
            MemorySettingsStatusText.Foreground = DangerTextBrush;
            MemorySettingsStatusText.Text = "设置保存失败（已恢复原值）：" + ex.Message;
        }
        UpdateMemorySettingsDisplay();
    }

    private void ReloadMemoryArchive()
    {
        _memoryArchiveError = null;
        try
        {
            _memoryArchiveBuckets = _services.ProjectMemory.OpenAll().ToList();
            (_memoryArchiveUnits, _memoryArchiveManualUnits) = CountMemoryArchiveUnits(_memoryArchiveBuckets);
            _memoryArchiveAutoUnits = Math.Max(0, _memoryArchiveUnits - _memoryArchiveManualUnits);
            _memoryArchiveViews = _memoryArchiveBuckets.Sum(bucket => bucket.ViewCount);
            _memoryArchiveCorruptLines = _memoryArchiveBuckets.Sum(bucket => bucket.CorruptLineCount);
        }
        catch (Exception ex)
        {
            _memoryArchiveBuckets = new List<ProjectMemoryBucket>();
            _memoryArchiveUnits = 0;
            _memoryArchiveManualUnits = 0;
            _memoryArchiveAutoUnits = 0;
            _memoryArchiveViews = 0;
            _memoryArchiveCorruptLines = 0;
            _memoryArchiveError = ex.Message;
        }
    }

    private static (int Units, int Manual) CountMemoryArchiveUnits(IReadOnlyList<ProjectMemoryBucket> buckets)
    {
        int units = 0;
        int manual = 0;
        foreach (var bucket in buckets)
        {
            var list = bucket.GetUnits();
            units += list.Count;
            manual += list.Count(unit => unit.Manual);
        }
        return (units, manual);
    }

    private void UpdateMemoryFileInfoText()
    {
        var entry = _selectedMemoryEntry;
        ProjectMemoryBucket? bucket = null;
        string? openError = null;
        if (entry != null)
        {
            try { bucket = _services.ProjectMemory.Open(entry.ProjectId, entry.SourceLanguage, entry.TargetLanguage); }
            catch (Exception ex) { openError = ex.Message; }
        }
        if (openError != null)
        {
            MemoryFileInfoText.Text = "读取所选项目的每游戏翻译档失败：" + openError;
            return;
        }
        if (bucket != null)
        {
            bool exists = false;
            try { exists = File.Exists(bucket.FilePath); } catch { }
            MemoryFileInfoText.Text = $"当前所选项目的翻译档（{bucket.UnitCount} 个 Unit / {bucket.ViewCount} 个 View）：{bucket.FilePath}" +
                                      (exists ? "" : "（尚未生成文件，将在首次增量翻译或保存人工译文时写入）");
            return;
        }
        if (entry != null)
        {
            MemoryFileInfoText.Text = $"当前所选项目 {entry.ProjectId} 未关联可用的游戏目录（未安装或目录不可写），未使用每游戏翻译档；该记忆仍保存在 SQLite。";
            return;
        }
        if (_memoryArchiveError != null)
        {
            MemoryFileInfoText.Text = "每游戏翻译档读取失败：" + _memoryArchiveError;
            return;
        }
        if (_memoryArchiveBuckets.Count > 0)
        {
            MemoryFileInfoText.Text = $"已发现 {_memoryArchiveBuckets.Count} 个每游戏翻译档，共 {_memoryArchiveUnits} 个 Unit / {_memoryArchiveViews} 个 View（人工 {_memoryArchiveManualUnits}）；选择一条记忆可查看对应文件路径。";
            return;
        }
        MemoryFileInfoText.Text = "尚未发现每游戏翻译档；启用后，游戏中的增量翻译会写入游戏目录 LinguaForge\\memory。";
    }

    private void MemoryOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var entry = _selectedMemoryEntry;
            ProjectMemoryBucket? bucket = null;
            if (entry != null)
                bucket = _services.ProjectMemory.Open(entry.ProjectId, entry.SourceLanguage, entry.TargetLanguage);
            if (bucket == null && entry == null && _memoryArchiveBuckets.Count == 0)
                ReloadMemoryArchive();
            if (bucket == null && entry == null && _memoryArchiveBuckets.Count > 0)
                bucket = _memoryArchiveBuckets[0];

            if (bucket != null)
            {
                if (File.Exists(bucket.FilePath))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{bucket.FilePath}\"") { UseShellExecute = true });
                    return;
                }
                string? dir = Path.GetDirectoryName(bucket.FilePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
                    return;
                }
                ShowInfo("该游戏的每游戏翻译档尚未生成，首次增量翻译或保存人工译文后会写入：\n" + bucket.FilePath);
                return;
            }

            // No bucket: fall back to an install record so the user can still reach the memory folder.
            InstallRecord? install;
            if (entry != null)
                install = _services.Installs.Snapshot().FirstOrDefault(r =>
                    string.Equals(r.ProjectId, entry.ProjectId, StringComparison.OrdinalIgnoreCase));
            else
                install = _services.Installs.Snapshot().FirstOrDefault(r => Directory.Exists(r.GamePath));

            if (install != null)
            {
                string memoryDir = Path.Combine(install.GamePath, "LinguaForge", "memory");
                if (Directory.Exists(memoryDir))
                {
                    Process.Start(new ProcessStartInfo { FileName = memoryDir, UseShellExecute = true });
                    return;
                }
                if (Directory.Exists(install.GamePath))
                {
                    ShowInfo("该游戏的每游戏翻译档尚未生成，启用后会写入：\n" + memoryDir);
                    return;
                }
            }

            ShowInfo(entry != null
                ? "当前所选记忆没有关联到已安装的游戏目录，无法定位每游戏翻译档。OCR 与旧项目的记忆保存在 SQLite 中。"
                : "尚未生成每游戏翻译档。启用「每游戏翻译档」并翻译游戏文本后，会写入 <游戏目录>\\LinguaForge\\memory\\<源语言>-to-<目标语言>.jsonl。");
        }
        catch (Exception ex)
        {
            ShowWarning("无法打开翻译档目录：" + ex.Message);
        }
    }

    private void SetMemoryEditHint(string text, bool isError = false)
    {
        MemoryEditHint.Foreground = isError ? DangerTextBrush : MutedTextBrush;
        MemoryEditHint.Text = text;
    }

    private (bool Synced, bool Failed, string Message) SyncMemoryArchiveManual(TranslationEntry entry, string translation)
    {
        try
        {
            var bucket = _services.ProjectMemory.Open(entry.ProjectId, entry.SourceLanguage, entry.TargetLanguage);
            if (bucket == null)
                return (false, false, "该项目未关联可用的游戏目录（未安装或目录不可写），未写入每游戏翻译档");
            bool updated = bucket.UpdateUnitToManual(entry.Source, translation);
            return updated
                ? (true, false, "已同步到每游戏翻译档")
                : (false, false, "翻译档中未找到对应 Unit 或 View，仅更新了 SQLite");
        }
        catch (Exception ex)
        {
            return (false, true, "每游戏翻译档同步失败：" + ex.Message);
        }
    }

    private string DeleteMemoryArchiveUnit(TranslationEntry entry)
    {
        try
        {
            var bucket = _services.ProjectMemory.Open(entry.ProjectId, entry.SourceLanguage, entry.TargetLanguage);
            if (bucket == null)
                return "该项目未关联可用的游戏目录（未安装或目录不可写），未改动每游戏翻译档";
            bool deleted = bucket.DeleteUnit(entry.Source);
            return deleted
                ? "已同步删除每游戏翻译档中的对应 Unit 与派生 View"
                : "翻译档中未找到对应 Unit 或 View，仅删除了 SQLite 记录";
        }
        catch (Exception ex)
        {
            return "每游戏翻译档删除失败：" + ex.Message;
        }
    }

    private (int Files, int Units, string? Error) ClearAllMemoryArchiveAuto()
    {
        int files = 0;
        int units = 0;
        var errors = new List<string>();
        IReadOnlyList<ProjectMemoryBucket> buckets;
        try { buckets = _services.ProjectMemory.OpenAll(); }
        catch (Exception ex) { return (0, 0, "读取每游戏翻译档失败：" + ex.Message); }
        foreach (var bucket in buckets)
        {
            try
            {
                units += bucket.ClearAuto();
                files++;
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(bucket.FilePath)}：{ex.Message}");
            }
        }
        return (files, units, errors.Count == 0 ? null : string.Join("；", errors));
    }

    private void MemorySaveManual_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMemoryEntry == null) { ShowWarning("请先在记忆列表里选择一条记录。"); return; }
        var entry = _selectedMemoryEntry;
        string translation = TranslationEditBox.Text.Trim();
        if (translation.Length == 0) { ShowWarning("人工译文不能为空。"); return; }
        bool saved;
        try { saved = _services.Memory.SaveManual(entry.Id, translation); }
        catch (Exception ex) { ShowWarning("保存人工译文失败：" + ex.Message); return; }
        if (!saved) { ShowWarning("未找到该记忆，可能已被删除。"); return; }

        var sync = SyncMemoryArchiveManual(entry, translation);
        ClearXUnityGeneratedCaches();
        RefreshMemory(entry.Id);
        SetMemoryEditHint(sync.Synced
            ? "已保存为人工译文并锁定，已同步到每游戏翻译档并清理 XUnity 自动缓存；重启游戏后生效。"
            : "已保存为人工译文并锁定；" + sync.Message + "。已清理 XUnity 自动缓存，重启游戏后生效。",
            isError: sync.Failed);
        if (sync.Failed) ShowWarning("SQLite 已保存人工译文，但" + sync.Message + "。");
        UpdateRuntimeStatus();
    }

    private void MemoryDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMemoryEntry == null) { ShowWarning("请先在记忆列表里选择一条记录。"); return; }
        var entry = _selectedMemoryEntry;
        if (MessageBox.Show("删除所选翻译记忆？下次遇到同一原文会重新请求翻译。", "灵译 LinguaForge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { _services.Memory.Delete(entry.Id); }
        catch (Exception ex) { ShowWarning("删除翻译记忆失败：" + ex.Message); return; }
        string archiveNote = DeleteMemoryArchiveUnit(entry);
        ClearXUnityGeneratedCaches();
        _selectedMemoryEntry = null;
        RefreshMemory();
        UpdateRuntimeStatus();
        bool archiveFailed = archiveNote.Contains("失败", StringComparison.Ordinal);
        SetMemoryEditHint("已删除所选译文；" + archiveNote + "；已清理 XUnity 自动缓存。", isError: archiveFailed);
        if (archiveFailed) ShowWarning("SQLite 记录已删除，但" + archiveNote + "。");
    }

    private void MemoryClearAuto_Click(object sender, RoutedEventArgs e)
    {
        ReloadMemoryArchive();
        int autoCount = _services.Memory.Snapshot().Count(x => !x.Manual);
        int archiveAutoCount = _memoryArchiveAutoUnits;
        if (autoCount == 0 && archiveAutoCount == 0)
        {
            ShowInfo(_memoryArchiveError == null
                ? "没有自动译文可清除。"
                : "没有 SQLite 自动译文可清除；每游戏翻译档读取失败：" + _memoryArchiveError);
            return;
        }
        string prompt = $"将删除 {autoCount} 条 SQLite 自动译文" +
                        (archiveAutoCount > 0 ? $"与 {archiveAutoCount} 个每游戏翻译档自动 Unit（含派生 View）" : "") +
                        "，人工译文与人工 Unit 保留。继续？";
        if (MessageBox.Show(prompt, "灵译 LinguaForge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        int removed;
        try { removed = _services.Memory.ClearAuto(); }
        catch (Exception ex) { ShowWarning("清除 SQLite 自动译文失败：" + ex.Message); return; }
        var archive = ClearAllMemoryArchiveAuto();
        int caches = ClearXUnityGeneratedCaches();
        _selectedMemoryEntry = null;
        RefreshMemory();
        UpdateRuntimeStatus();
        SetMemoryEditHint(
            $"已清除 {removed} 条 SQLite 自动译文" +
            (archive.Error == null
                ? $"、{archive.Files} 个每游戏翻译档的 {archive.Units} 个自动 Unit 及派生 View"
                : $"；每游戏翻译档清理失败：{archive.Error}") +
            $"，并清理 {caches} 个 XUnity 自动缓存。",
            isError: archive.Error != null);
        if (archive.Error != null) ShowWarning("SQLite 自动译文已清除，但部分每游戏翻译档清理失败：" + archive.Error);
    }

    // ---------------------------------------------------------------------
    // Glossary
    // ---------------------------------------------------------------------

    private void RefreshGlossary(string? selectId = null)
    {
        var list = _services.Glossary.Snapshot();
        GlossaryGrid.ItemsSource = list;
        string? wanted = selectId ?? _selectedGlossaryEntry?.Id;
        _selectedGlossaryEntry = list.FirstOrDefault(x => x.Id == wanted);
        GlossaryGrid.SelectedItem = _selectedGlossaryEntry;
        GlossaryStatusText.Text = list.Count == 0 ? "尚无术语。" : $"术语 {list.Count} 条（启用 {list.Count(x => x.Enabled)} 条）";
    }

    private void GlossaryGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GlossaryGrid.SelectedItem is not GlossaryEntry entry) return;
        _selectedGlossaryEntry = entry;
        GlossarySourceBox.Text = entry.Source;
        GlossaryTargetBox.Text = entry.Target;
        GlossaryNoteBox.Text = entry.Note;
        GlossaryEnabledBox.IsChecked = entry.Enabled;
        GlossaryCaseBox.IsChecked = entry.CaseSensitive;
    }

    private bool ReadGlossaryFields(out string source, out string target, out string note, out bool enabled, out bool caseSensitive)
    {
        source = GlossarySourceBox.Text.Trim();
        target = GlossaryTargetBox.Text.Trim();
        note = GlossaryNoteBox.Text.Trim();
        enabled = GlossaryEnabledBox.IsChecked == true;
        caseSensitive = GlossaryCaseBox.IsChecked == true;
        if (source.Length == 0 || target.Length == 0) { ShowWarning("原文术语和指定译名都不能为空。"); return false; }
        return true;
    }

    private void InvalidateAutoForGlossaryChange()
    {
        int removed = _services.Memory.ClearAuto();
        var archive = ClearAllMemoryArchiveAuto();
        int caches = ClearXUnityGeneratedCaches();
        UpdateRuntimeStatus();
        GlossaryStatusText.Text = archive.Error == null
            ? $"术语已更新；已清除 {removed} 条 SQLite 自动与 {archive.Units} 个翻译档 Unit，清理 {caches} 个 XUnity 缓存。人工译文不受影响。"
            : $"术语已更新；已清除 {removed} 条 SQLite 自动译文，清理 {caches} 个 XUnity 缓存；部分翻译档清理失败。";
        if (archive.Error != null) ShowWarning("自动译文已部分清理，但每游戏翻译档清理失败：" + archive.Error);
        if (_uiReady) RefreshMemory(_selectedMemoryEntry?.Id);
    }

    private void GlossaryAdd_Click(object sender, RoutedEventArgs e)
    {
        if (!ReadGlossaryFields(out string source, out string target, out string note, out bool enabled, out bool caseSensitive)) return;
        var added = _services.Glossary.Add(source, target, note, enabled, caseSensitive);
        InvalidateAutoForGlossaryChange();
        RefreshGlossary(added.Id);
    }

    private void GlossaryUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedGlossaryEntry == null) { ShowWarning("请先在术语表里选择一条记录。"); return; }
        if (!ReadGlossaryFields(out string source, out string target, out string note, out bool enabled, out bool caseSensitive)) return;
        _services.Glossary.Update(_selectedGlossaryEntry.Id, source, target, note, enabled, caseSensitive);
        InvalidateAutoForGlossaryChange();
        RefreshGlossary(_selectedGlossaryEntry.Id);
    }

    private void GlossaryDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedGlossaryEntry == null) { ShowWarning("请先在术语表里选择一条记录。"); return; }
        if (MessageBox.Show("删除所选术语？", "灵译 LinguaForge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _services.Glossary.Delete(_selectedGlossaryEntry.Id);
        _selectedGlossaryEntry = null;
        InvalidateAutoForGlossaryChange();
        RefreshGlossary();
        GlossarySourceBox.Text = GlossaryTargetBox.Text = GlossaryNoteBox.Text = "";
    }

    // ---------------------------------------------------------------------
    // Unity injection
    // ---------------------------------------------------------------------

    private void UnityBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择 Unity 游戏目录（建议先用游戏副本）", Multiselect = false };
        if (Directory.Exists(GamePathBox.Text.Trim())) dialog.InitialDirectory = GamePathBox.Text.Trim();
        if (dialog.ShowDialog(this) == true)
        {
            GamePathBox.Text = dialog.FolderName;
            AnalyzeGame();
        }
    }

    private void UnityAnalyze_Click(object sender, RoutedEventArgs e) => AnalyzeGame();

    private void AnalyzeGame()
    {
        string path = GamePathBox.Text.Trim();
        if (path.Length == 0) { ShowWarning("请先选择或填写游戏目录。"); return; }
        // Unified, fresh inspection: also recognises non-Unity engines and checks the runtime pack.
        var inspection = _services.Workflow.Inspect(path);
        ApplyUnityInspection(inspection);
        if (inspection.HasExistingLoader) AllowOverwriteBox.IsChecked = false;
    }

    private void ApplyUnityInspection(GameInspection inspection)
    {
        if (!string.IsNullOrWhiteSpace(inspection.GameDirectory)) GamePathBox.Text = inspection.GameDirectory;
        if (inspection.IsUnity && inspection.UnityInfo is { } info)
        {
            string loader = inspection.HasExistingLoader
                ? "检测到已有 BepInEx / Doorstop / winhttp（默认拒绝覆盖；需勾选「允许覆盖已有加载器」）"
                : "没有检测到已有加载器";
            UnityInfoText.Text = $"可安装：{inspection.RuntimePack}    ·    {inspection.Backend} / {inspection.Architecture}    ·    Unity {inspection.UnityVersion}\n" +
                                 $"入口 EXE：{inspection.ExecutableName}    ·    项目 ID：{inspection.ProjectId}\n加载器：{loader}\n" +
                                 $"运行库包：{(inspection.HasRuntimePack ? "已在程序目录找到" : "缺失：未找到 runtimes\\Unity\\" + inspection.RuntimePack)}";
            UnityLogText.Text = inspection.HasRuntimePack
                ? "游戏识别成功，可以安装。安装前请退出游戏；若检测到已有加载器，请先勾选允许覆盖。"
                : $"游戏识别成功，但缺少运行库包 runtimes\\Unity\\{inspection.RuntimePack}，尚未复制任何文件。可将官方 BepInEx/XUnity 组件按该目录布局放入后再点「分析」。";
        }
        else
        {
            UnityInfoText.Text = $"无法直接注入：{inspection.Summary}\n{inspection.Guidance}";
            UnityLogText.Text = "未修改任何文件。非 Unity 游戏不会写入目录，可使用「OCR 实时翻译」作为不改游戏的兜底。";
        }
    }

    private async void UnityInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_installing) return;
        string path = GamePathBox.Text.Trim();
        if (path.Length == 0) { ShowWarning("请先选择或填写游戏目录。"); return; }
        // F-03: always inspect the current path afresh on click; never reuse an old analysis snapshot.
        var check = _services.Workflow.Inspect(path);
        ApplyUnityInspection(check);
        if (!check.IsUnity || check.UnityInfo is null) { ShowWarning("当前路径无法直接注入：" + check.Guidance); return; }
        if (!check.HasRuntimePack) { ShowWarning($"缺少运行库包 runtimes\\Unity\\{check.RuntimePack}，未复制任何文件。请补齐运行库后再试。"); return; }
        string from = UnitySourceLangBox.Text.Trim();
        string to = UnityTargetLangBox.Text.Trim();
        if (from.Length == 0 || to.Length == 0) { ShowWarning("请填写源语言和目标语言代码，例如 ja 与 zh-CN。"); return; }
        bool allowOverwrite = AllowOverwriteBox.IsChecked ?? false;
        if (check.HasExistingLoader && !allowOverwrite)
        {
            ShowWarning("检测到已有加载器。为避免破坏其他 Mod，默认不覆盖。请先自行备份并确认允许覆盖（本工具也会备份将被覆盖的文件）。");
            return;
        }
        if (_services.Installs.Find(check.GameDirectory) != null)
        {
            if (MessageBox.Show("此游戏已有本软件的安装记录。更新会先撤销旧安装再重装，继续？", "灵译 LinguaForge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        }
        else
        {
            if (MessageBox.Show($"即将向以下目录安装运行库并写入 XUnity 配置：\n{check.GameDirectory}\n\n请确认这是游戏副本或你允许修改的目录。继续？", "灵译 LinguaForge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        }

        _installing = true;
        try
        {
            _services.Settings.SourceLanguage = LanguageCodes.Normalize(from);
            _services.Settings.TargetLanguage = LanguageCodes.Normalize(to);
            _services.SaveSettings();
            OcrSourceLangBox.Text = _services.Settings.SourceLanguage;
            OcrTargetLangBox.Text = _services.Settings.TargetLanguage;
            UnitySourceLangBox.Text = _services.Settings.SourceLanguage;
            UnityTargetLangBox.Text = _services.Settings.TargetLanguage;
            UnityLogText.Text = $"开始安装 {check.RuntimePack}…";
            var progress = new Progress<string>(message => UnityLogText.Text = message);
            var result = await _services.Workflow.InstallAsync(check.GameDirectory, from, to, allowOverwrite, progress);
            if (!result.Ok)
            {
                UnityLogText.Text = "安装失败：" + result.Message;
                ShowWarning(result.Message);
                return;
            }
            var record = result.Install;
            UnityLogText.Text = $"安装完成：共 {record?.Files.Count ?? 0} 个文件，运行库 {check.RuntimePack}。\n" +
                                $"XUnity 配置已写入 BepInEx\\config\\AutoTranslatorConfig.ini，指向本机桥 127.0.0.1:{_services.Settings.Port}。\n" +
                                "现在可启动游戏；若翻译未出现，请检查游戏目录 BepInEx\\LogOutput.log 以及本页提示。";
            RefreshHomeLibrary();
            UpdateRuntimeStatus();
            ShowInfo("安装完成。\n请保持灵译运行并启动游戏；首次启动 BepInEx 可能较慢。\n若要撤销，可使用「卸载并恢复」。");
        }
        catch (Exception ex)
        {
            UnityLogText.Text = "安装失败：" + ex.Message;
            MessageBox.Show("安装失败：\n" + ex.Message, "灵译 LinguaForge", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { _installing = false; }
    }

    private async void UnityUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_installing) return;
        string path = GamePathBox.Text.Trim();
        if (path.Length == 0) { ShowWarning("请先选择已安装的游戏目录。"); return; }
        string full = path;
        try
        {
            full = Path.GetFullPath(path);
            if (File.Exists(full)) full = Path.GetDirectoryName(full) ?? full;
        }
        catch { /* fall back to the raw text */ }
        var record = _services.Installs.Find(full);
        if (record == null) { ShowInfo("本软件没有这个目录的安装记录。"); return; }
        if (MessageBox.Show($"将从以下目录移除本软件安装的文件并恢复备份：\n{record.GamePath}\n继续？", "灵译 LinguaForge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _installing = true;
        try
        {
            UnityLogText.Text = "正在卸载并恢复备份…";
            var result = await _services.Workflow.UninstallAsync(record.GamePath,
                message => Dispatcher.BeginInvoke(new Action(() => UnityLogText.Text = message)));
            UnityLogText.Text = result.Message;
            await RefreshHomeInspectionIfSameAsync(record.GamePath);
            RefreshHomeLibrary();
            UpdateRuntimeStatus();
        }
        catch (Exception ex)
        {
            UnityLogText.Text = "卸载失败：" + ex.Message;
            MessageBox.Show("卸载失败：\n" + ex.Message, "灵译 LinguaForge", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { _installing = false; }
    }

    private void UnityOpenBackups_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = Path.Combine(_services.DataDir, "backups");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex) { ShowWarning("无法打开备份目录：" + ex.Message); }
    }

    // ---------------------------------------------------------------------
    // OCR (live overlay controller is hosted in OcrWindowController)
    // ---------------------------------------------------------------------

    private void RefreshOcrAvailability()
    {
        try
        {
            var languages = OcrService.AvailableLanguageTags;
            bool hasConfigured = OcrService.CanRecognize(_services.Settings.OcrLanguage);
            OcrAvailabilityText.Text = ($"Windows OCR 可用语言：{string.Join(", ", languages)} · 当前选择 {_services.Settings.OcrLanguage} " +
                                         (hasConfigured ? "（可用）" : "（未安装；请在 Windows 设置添加对应语言的 OCR 功能）"));
        }
        catch (Exception ex)
        {
            OcrAvailabilityText.Text = "Windows OCR 不可用：" + ex.Message;
        }
    }

    private void FillOcrSettingsControls()
    {
        var choices = OcrService.AvailableLanguageTags.ToList();
        string configured = _services.Settings.OcrLanguage;
        if (!choices.Contains(configured, StringComparer.OrdinalIgnoreCase)) choices.Insert(0, configured);
        OcrLanguageCombo.ItemsSource = choices;
        OcrLanguageCombo.SelectedItem = choices.FirstOrDefault(x => string.Equals(x, configured, StringComparison.OrdinalIgnoreCase)) ?? choices.FirstOrDefault();
        OcrFontSizeBox.Text = _services.Settings.OcrFontSize.ToString("0.#", CultureInfo.InvariantCulture);
        OcrPollIntervalBox.Text = _services.Settings.OcrPollIntervalMs.ToString(CultureInfo.InvariantCulture);
        OcrThresholdBox.Text = _services.Settings.OcrChangeThreshold.ToString("0.###", CultureInfo.InvariantCulture);
        OcrSourceLangBox.Text = _services.Settings.SourceLanguage;
        OcrTargetLangBox.Text = _services.Settings.TargetLanguage;

        bool inplace = string.Equals(_services.Settings.OcrDisplayMode, "inplace", StringComparison.OrdinalIgnoreCase);
        OcrDisplayBubbleRadio.IsChecked = !inplace;
        OcrDisplayInplaceRadio.IsChecked = inplace;
        PopulateOcrFontFamilyChoices();
        OcrFontFamilyCombo.Text = string.IsNullOrWhiteSpace(_services.Settings.OcrFontFamily) ? "Microsoft YaHei UI" : _services.Settings.OcrFontFamily;
        OcrBackgroundOpacityBox.Text = _services.Settings.OcrBackgroundOpacity.ToString("0.###", CultureInfo.InvariantCulture);
        OcrTextDifferenceThresholdBox.Text = _services.Settings.OcrTextDifferenceThreshold.ToString(CultureInfo.InvariantCulture);
    }

    private void PopulateOcrFontFamilyChoices()
    {
        var fonts = new List<string>();
        try
        {
            fonts.AddRange(Fonts.SystemFontFamilies.Select(f => f.Source).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase));
        }
        catch { /* fall back to the curated defaults below */ }
        foreach (var fallback in new[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimSun", "SimHei", "DengXian", "KaiTi", "Noto Sans SC", "Source Han Sans SC" })
            if (!fonts.Contains(fallback, StringComparer.OrdinalIgnoreCase)) fonts.Insert(0, fallback);
        string current = (_services.Settings.OcrFontFamily ?? "").Trim();
        if (current.Length > 0 && !fonts.Contains(current, StringComparer.OrdinalIgnoreCase)) fonts.Insert(0, current);
        OcrFontFamilyCombo.ItemsSource = fonts;
    }

    private void OcrSaveSettings_Click(object sender, RoutedEventArgs e)
    {
        string language = OcrLanguageCombo.SelectedItem as string ?? _services.Settings.OcrLanguage;
        if (!OcrService.CanRecognize(language)) { ShowWarning($"Windows OCR 无法创建语言引擎「{language}」。请安装对应 OCR 语言资源或选择可用语言。"); return; }
        if (!double.TryParse(OcrFontSizeBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double fontSize) || fontSize < 12 || fontSize > 72)
        { ShowWarning("浮层字号必须在 12 到 72 之间。"); return; }
        if (!int.TryParse(OcrPollIntervalBox.Text.Trim(), out int poll) || poll < 150 || poll > 3000)
        { ShowWarning("轮询间隔必须在 150 到 3000 毫秒之间。"); return; }
        if (!double.TryParse(OcrThresholdBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double threshold) || threshold < 0.001 || threshold > 0.25)
        { ShowWarning("变化阈值必须在 0.001 到 0.25 之间（建议 0.01–0.05）。"); return; }
        string fontFamily = (OcrFontFamilyCombo.Text ?? "").Trim();
        if (fontFamily.Length == 0) { ShowWarning("请填写浮层字体族（例如 Microsoft YaHei UI）。"); return; }
        if (fontFamily.Length > 100) { ShowWarning("浮层字体族名称过长，请填写单个已安装字体的名称。"); return; }
        if (!double.TryParse(OcrBackgroundOpacityBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double backgroundOpacity) || backgroundOpacity < 0 || backgroundOpacity > 1)
        { ShowWarning("背景透明度必须在 0 到 1 之间（0 为全透明，1 为不透明）。"); return; }
        if (!int.TryParse(OcrTextDifferenceThresholdBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int textDiff) || textDiff < 0 || textDiff > 100)
        { ShowWarning("文字差阈值必须是 0 到 100 的整数（默认 3；0 表示每次文本变化都送译）。"); return; }
        string from = LanguageCodes.Normalize(OcrSourceLangBox.Text.Trim());
        string to = LanguageCodes.Normalize(OcrTargetLangBox.Text.Trim());
        if (from.Length == 0 || to.Length == 0) { ShowWarning("源语言和目标语言不能为空。"); return; }
        var s = _services.Settings;
        s.OcrLanguage = language;
        s.OcrFontSize = fontSize;
        s.OcrPollIntervalMs = poll;
        s.OcrChangeThreshold = threshold;
        s.OcrDisplayMode = OcrDisplayInplaceRadio.IsChecked == true ? "inplace" : "bubble";
        s.OcrFontFamily = fontFamily;
        s.OcrBackgroundOpacity = backgroundOpacity;
        s.OcrTextDifferenceThreshold = textDiff;
        s.SourceLanguage = from;
        s.TargetLanguage = to;
        _services.SaveSettings();
        UnitySourceLangBox.Text = from;
        UnityTargetLangBox.Text = to;
        RefreshOcrAvailability();
        OcrSettingsStatusText.Text = $"已保存：OCR {language}，{from} → {to}，字号 {fontSize:0.#}，轮询 {poll} ms，阈值 {threshold:0.###}；" +
                                     $"显示方式 {(s.OcrDisplayMode == "inplace" ? "原地逐行覆盖" : "气泡浮层")}，字体 {fontFamily}，背景透明度 {backgroundOpacity:0.###}，文字差阈值 {textDiff}。对下一次 OCR 会话生效。";
    }

    private void RefreshOcrWindows()
    {
        var windows = NativeMethods.ListWindows();
        OcrWindowCombo.ItemsSource = windows;
        if (windows.Count > 0) OcrWindowCombo.SelectedIndex = 0;
    }

    private void OcrRefreshWindows_Click(object sender, RoutedEventArgs e) => RefreshOcrWindows();

    private async void OcrSelectAndStart_Click(object sender, RoutedEventArgs e)
    {
        if (_ocrController is { IsRunning: true })
        {
            _ocrController.Stop();
            OcrStatusText.Text = "OCR 已停止。";
            MessageBox.Show("OCR 已停止。", "灵译 LinguaForge", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (OcrWindowCombo.SelectedItem is not WindowInfo target) { ShowWarning("请先选择一个目标游戏窗口。"); return; }
        await StartOcrAsync(target);
    }

    private async Task ToggleOcrFromHotkeyAsync()
    {
        if (_ocrController is { IsRunning: true })
        {
            _ocrController.Stop();
            RestoreMainWindowFromTray();
            OcrStatusText.Text = "OCR 已停止（热键 Ctrl+Alt+O）。";
            return;
        }
        var foreground = NativeMethods.ForegroundWindowInfo();
        if (foreground == null || string.Equals(foreground.ProcessName, "LinguaForge", StringComparison.OrdinalIgnoreCase))
        {
            FooterStatusText.Text = "Ctrl+Alt+O：请先将目标游戏窗口置于前台，再按热键。";
            return;
        }
        await StartOcrAsync(foreground);
    }

    private void EnsureOcrController()
    {
        if (_ocrController != null) return;
        _ocrController = new OcrWindowController(_services);
        _ocrController.StatusChanged += text => Dispatcher.InvokeAsync(() => OcrStatusText.Text = text);
        _ocrController.Recognized += (source, translation) => Dispatcher.InvokeAsync(() =>
        {
            OcrResultPreview.Text = $"原文（OCR）：{source}\n译文：{translation}";
            OcrStatusText.Text = $"OCR 已完成 · 原文 {source.Length} 字符";
        });
    }

    private async Task StartOcrAsync(WindowInfo target)
    {
        try
        {
            EnsureOcrController();
            // Let the game window be visible while the user drags the region. The taskbar icon restores
            // this window so the same button can stop OCR again.
            WindowState = WindowState.Minimized;
            bool started = await _ocrController!.SelectAndStartAsync(this, target);
            if (started)
            {
                OcrStatusText.Text = "OCR 正在运行：移动或缩放目标窗口时选区会跟随。再按 Ctrl+Alt+O，或恢复本窗口后再次点击按钮即可停止。";
            }
            else
            {
                RestoreMainWindowFromTray();
            }
        }
        catch (Exception ex)
        {
            RestoreMainWindowFromTray();
            OcrStatusText.Text = "OCR 启动失败：" + ex.Message;
            MessageBox.Show("OCR 启动失败：\n" + ex.Message, "灵译 LinguaForge", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ---------------------------------------------------------------------
    // One-shot OCR (Luna-style "box → translate once"): free screen selection,
    // no polling. The card closes on Esc / any mouse click / the same hotkey.
    // ---------------------------------------------------------------------

    private async void OcrSingleShot_Click(object sender, RoutedEventArgs e)
    {
        try { await RunSingleShotAsync(controller => controller.SelectAndRecognizeOnceAsync(this)); }
        catch (Exception ex) { ShowOcrError("单次 OCR", ex); }
    }

    private async void OcrRepeatOnce_Click(object sender, RoutedEventArgs e)
    {
        EnsureOcrController();
        if (!_ocrController!.HasLastSingleShotSelection)
        {
            ShowWarning("还没有可复用的单次 OCR 选区。请先点击「单次 OCR（即框即译）」框选一次。");
            return;
        }
        try { await RunSingleShotAsync(controller => controller.RepeatLastRecognitionOnceAsync()); }
        catch (Exception ex) { ShowOcrError("再次 OCR", ex); }
    }

    private async Task ToggleSingleShotFromHotkeyAsync()
    {
        EnsureOcrController();
        if (_ocrController!.IsSingleShotOpen)
        {
            _ocrController.CloseSingleShot();
            RestoreMainWindowFromTray();
            return;
        }
        try { await RunSingleShotAsync(controller => controller.ToggleSingleShotAsync(this)); }
        catch (Exception ex) { ShowOcrError("单次 OCR", ex); }
    }

    private async Task<bool> RunSingleShotAsync(Func<OcrWindowController, Task<bool>> action)
    {
        EnsureOcrController();
        var controller = _ocrController!;
        bool liveWasRunning = controller.IsRunning;
        WindowState = WindowState.Minimized;
        bool ok = await action(controller);
        if (!controller.IsSingleShotOpen)
        {
            if (!liveWasRunning) RestoreMainWindowFromTray();
            return ok;
        }
        // A success OR an error-notice leaves a visible card. Restore the workbench once the
        // user dismisses it (Esc / click / hotkey). If a live OCR session was paused by the
        // one-shot, leave the window hidden: the live session resumes in the background.
        if (!liveWasRunning) _ = RestoreAfterSingleShotClosesAsync(controller);
        return ok;
    }

    private async Task RestoreAfterSingleShotClosesAsync(OcrWindowController controller)
    {
        try
        {
            while (ReferenceEquals(_ocrController, controller) && controller.IsSingleShotOpen)
                await Task.Delay(200);
            if (ReferenceEquals(_ocrController, controller) && !controller.IsRunning) RestoreMainWindowFromTray();
        }
        catch { /* the app is closing; nothing to restore */ }
    }

    private void ShowOcrError(string action, Exception ex)
    {
        RestoreMainWindowFromTray();
        string message = $"{action}失败：{ex.Message}";
        OcrStatusText.Text = message;
        MessageBox.Show(message, "灵译 LinguaForge", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ---------------------------------------------------------------------
    // Game-first workbench (drag & drop, one-click install + launch, recent games)
    // ---------------------------------------------------------------------

    private void HomeChooseExe_Click(object sender, RoutedEventArgs e)
    {
        if (_workflowBusy) return;
        var dialog = new OpenFileDialog
        {
            Title = "选择游戏启动程序（.exe）",
            Filter = "游戏启动程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        string? dir = CurrentHomeDirectory();
        if (!string.IsNullOrWhiteSpace(dir)) dialog.InitialDirectory = dir;
        if (dialog.ShowDialog(this) == true) _ = InspectHomePathAsync(dialog.FileName);
    }

    private void HomeChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_workflowBusy) return;
        var dialog = new OpenFolderDialog { Title = "选择游戏目录（建议先用游戏副本）", Multiselect = false };
        string? dir = CurrentHomeDirectory();
        if (!string.IsNullOrWhiteSpace(dir)) dialog.InitialDirectory = dir;
        if (dialog.ShowDialog(this) == true) _ = InspectHomePathAsync(dialog.FolderName);
    }

    private string? CurrentHomeDirectory()
    {
        string? dir = _homeInspection?.GameDirectory;
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)) return dir;
        return null;
    }

    private void HomeDropZone_DragEnter(object sender, DragEventArgs e) => SetHomeDropEffects(e, highlight: true);
    private void HomeDropZone_DragOver(object sender, DragEventArgs e) => SetHomeDropEffects(e, highlight: true);
    private void HomeDropZone_DragLeave(object sender, DragEventArgs e) => SetHomeDropHighlight(false);

    private void SetHomeDropEffects(DragEventArgs e, bool highlight)
    {
        bool accepts = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        SetHomeDropHighlight(accepts && highlight);
    }

    private void SetHomeDropHighlight(bool on)
    {
        HomeDropZone.Background = on ? DropHoverBackground : DropIdleBackground;
        HomeDropZone.BorderBrush = on ? DropHoverBorder : DropIdleBorder;
    }

    private async void HomeDropZone_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        SetHomeDropHighlight(false);
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
        {
            ShowHomeOutcome(false, "没有可读取的文件", "请从资源管理器拖入游戏启动程序（.exe）或游戏文件夹。");
            return;
        }
        string path = files[0];
        if (files.Length > 1)
            HomeDropHintText.Text = $"一次只分析一个游戏，已选择第一个：{path}";
        if (!Directory.Exists(path) && !(File.Exists(path) && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
        {
            ShowHomeOutcome(false, "无法识别拖入的内容", "请拖入游戏启动程序（.exe）或游戏文件夹。其他文件不会被分析，也不会写入磁盘。");
            return;
        }
        await InspectHomePathAsync(path);
    }

    private async Task InspectHomePathAsync(string path)
    {
        if (_workflowBusy) return;
        int version = ++_homeInspectVersion;
        ClearHomeOutcome();
        HomeDropHintText.Text = $"正在分析：{path}";
        try
        {
            var inspection = await Task.Run(() => _services.Workflow.Inspect(path));
            if (version != _homeInspectVersion || _workflowBusy) return;
            ApplyHomeInspection(inspection);
            HomeDropHintText.Text = inspection.IsUnity && inspection.UnityInfo != null
                ? (inspection.CanInject ? "分析完成。确认上方信息后点击「一键汉化并启动」。" : "分析完成，但当前无法直接注入：请查看上方说明。")
                : "分析完成：未检测到可直接注入的 Unity 游戏，可使用 OCR 实时翻译。";
        }
        catch (Exception ex)
        {
            if (version != _homeInspectVersion) return;
            _homeInspection = null;
            HomeInspectCard.Visibility = Visibility.Collapsed;
            UpdateHomePrimaryState();
            ShowHomeOutcome(false, "分析失败", ex.Message + " 请确认路径存在且有读取权限后重试。");
            HomeDropHintText.Text = "支持 .exe 与文件夹 · 建议先对游戏副本操作";
        }
    }

    private void ApplyHomeInspection(GameInspection inspection)
    {
        _homeInspection = inspection;
        HomeInspectCard.Visibility = Visibility.Visible;
        HomeInspectPathText.Text = string.IsNullOrWhiteSpace(inspection.GameDirectory) ? inspection.InputPath : inspection.GameDirectory;

        bool unity = inspection.IsUnity && inspection.UnityInfo != null;
        bool invalid = inspection.Summary == "路径无效" || inspection.Summary == "Unity 目录检测失败";
        if (invalid)
            HomeInspectTitleText.Text = inspection.Summary;
        else if (unity)
            HomeInspectTitleText.Text = string.IsNullOrWhiteSpace(inspection.ExecutableName)
                ? "已识别 Unity 游戏"
                : $"已识别 Unity 游戏：{Path.GetFileNameWithoutExtension(inspection.ExecutableName)}";
        else if (!string.IsNullOrWhiteSpace(inspection.Engine) && inspection.Engine != "Unknown")
            HomeInspectTitleText.Text = $"检测到 {inspection.Engine} 游戏（暂不支持原生注入）";
        else
            HomeInspectTitleText.Text = "未识别到可直接注入的 Unity 游戏";

        HomeEngineValueText.Text = unity
            ? (string.IsNullOrWhiteSpace(inspection.UnityVersion) || inspection.UnityVersion == "未知" ? "Unity" : $"Unity {inspection.UnityVersion}")
            : (string.IsNullOrWhiteSpace(inspection.Engine) ? "—" : inspection.Engine);
        HomeBackendValueText.Text = unity ? $"{inspection.Backend} · {inspection.Architecture}" : "—";
        HomeRuntimeValueText.Text = unity
            ? $"{(string.IsNullOrWhiteSpace(inspection.RuntimePack) ? "运行库" : inspection.RuntimePack)} · {(inspection.HasRuntimePack ? "已就绪" : "缺失")}"
            : "不适用";
        HomeRuntimeValueText.Foreground = unity ? (inspection.HasRuntimePack ? AccentTextBrush : DangerTextBrush) : InkTextBrush;
        HomeLoaderValueText.Text = unity ? (inspection.HasExistingLoader ? "有 · 需确认覆盖" : "未检测到") : "—";
        HomeLoaderValueText.Foreground = inspection.HasExistingLoader ? WarningTextBrush : InkTextBrush;
        HomeInspectGuidanceText.Text = string.IsNullOrWhiteSpace(inspection.Guidance) ? inspection.Summary : inspection.Guidance;

        HomeExistingLoaderPanel.Visibility = inspection.HasExistingLoader ? Visibility.Visible : Visibility.Collapsed;
        HomeAllowOverwriteCheckBox.IsChecked = false;
        HomeOpenRuntimeFolderButton.Visibility = unity && !inspection.HasRuntimePack ? Visibility.Visible : Visibility.Collapsed;
        UpdateHomePrimaryState();
    }

    private void UpdateHomePrimaryState()
    {
        bool hasInspection = _homeInspection != null;
        bool canInject = _homeInspection?.CanInject == true;
        bool loaderConfirmed = _homeInspection?.HasExistingLoader != true || HomeAllowOverwriteCheckBox.IsChecked == true;
        HomeOneClickButton.IsEnabled = !_workflowBusy && canInject && loaderConfirmed;
        HomeOneClickButton.Content = _workflowBusy ? "正在处理…" : "一键汉化并启动";
        HomeChooseExeButton.IsEnabled = !_workflowBusy;
        HomeChooseFolderButton.IsEnabled = !_workflowBusy;
        HomeReinspectButton.IsEnabled = !_workflowBusy && hasInspection;
        HomeOpenUnityButton.IsEnabled = !_workflowBusy;
        HomeAllowOverwriteCheckBox.IsEnabled = !_workflowBusy;
        HomeOneClickButton.ToolTip = !hasInspection ? "请先拖入游戏或选择游戏文件夹"
            : !canInject ? "当前游戏不能直接注入：请查看上方说明"
            : _workflowBusy ? "正在汉化并启动，请稍候…"
            : !loaderConfirmed ? "请先勾选上方确认，允许覆盖已有加载器"
            : "备份原文件 → 安装 XUnity 运行库 → 启动游戏";
    }

    private void HomeAllowOverwriteCheckBox_Changed(object sender, RoutedEventArgs e) => UpdateHomePrimaryState();

    private async void HomeReinspect_Click(object sender, RoutedEventArgs e)
    {
        if (_workflowBusy) return;
        string? path = _homeInspection?.GameDirectory;
        if (string.IsNullOrWhiteSpace(path)) path = _homeInspection?.InputPath;
        if (string.IsNullOrWhiteSpace(path)) { ShowWarning("请先拖入游戏 EXE 或选择游戏文件夹。"); return; }
        await InspectHomePathAsync(path);
    }

    private async void HomeOneClick_Click(object sender, RoutedEventArgs e)
    {
        if (_workflowBusy || _homeInspection == null) return;
        if (!_homeInspection.CanInject)
        {
            ShowHomeOutcome(false, "当前游戏无法直接注入", _homeInspection.Guidance);
            return;
        }
        string path = _homeInspection.GameDirectory;
        _workflowBusy = true;
        ClearHomeOutcome();
        HomeProgressPanel.Visibility = Visibility.Visible;
        HomeProgressText.Text = "正在复核游戏目录…";
        UpdateHomePrimaryState();
        try
        {
            // F-03: fresh inspection at click time; never rely on the snapshot taken when the game was dropped.
            var fresh = await Task.Run(() => _services.Workflow.Inspect(path));
            bool stateChanged = !string.Equals(fresh.GameDirectory, _homeInspection.GameDirectory, StringComparison.OrdinalIgnoreCase)
                                || fresh.HasExistingLoader != _homeInspection.HasExistingLoader
                                || fresh.IsUnity != _homeInspection.IsUnity
                                || fresh.HasRuntimePack != _homeInspection.HasRuntimePack;
            if (stateChanged) ApplyHomeInspection(fresh); // also resets the overwrite confirmation
            if (!fresh.IsUnity || !fresh.CanInject)
            {
                ShowHomeOutcome(false, "当前游戏无法直接注入", fresh.Guidance);
                return;
            }
            bool allowOverwrite = fresh.HasExistingLoader && HomeAllowOverwriteCheckBox.IsChecked == true;
            if (fresh.HasExistingLoader && !allowOverwrite)
            {
                ShowHomeOutcome(false, "检测到已有加载器，需要你明确确认",
                    "请阅读上方「检测到已有加载器」提示并勾选确认框，然后再次点击「一键汉化并启动」。本次未修改任何文件。");
                return;
            }

            if (!_services.Bridge.IsRunning)
            {
                HomeProgressText.Text = "翻译桥尚未运行，正在启动…";
                await _services.StartBridgeAsync();
            }
            if (!_services.Bridge.IsRunning)
            {
                ShowHomeOutcome(false, "翻译桥未能启动",
                    $"未启动 127.0.0.1:{_services.Settings.Port}：{_services.LastBridgeError ?? "未知错误"}。请检查端口是否被占用，然后点击页脚「刷新状态」或重试。本次未修改任何文件。");
                return;
            }

            string source = _services.Settings.SourceLanguage;
            string target = _services.Settings.TargetLanguage;
            HomeProgressText.Text = "正在校验并安装汉化运行库…";
            var progress = new Progress<string>(message => HomeProgressText.Text = message);
            var install = await _services.Workflow.InstallAsync(path, source, target, allowOverwrite, progress);
            if (!install.Ok)
            {
                ShowHomeOutcome(false, "汉化安装未完成", install.Message + " 未启动游戏；可按提示处理后重试。");
                return;
            }

            HomeProgressText.Text = "汉化运行库已就绪，正在启动游戏…";
            var launch = await _services.Workflow.LaunchAsync(install.Project?.ProjectId ?? path);
            if (!launch.Ok)
            {
                ShowHomeOutcome(false, "汉化已安装，但游戏启动失败",
                    launch.Message + " 可在下方「最近游戏」点击「启动」重试，或直接运行游戏目录中的 EXE。");
                return;
            }

            string displayName = install.Project?.DisplayName ?? Path.GetFileNameWithoutExtension(path);
            ShowHomeOutcome(true, "已汉化并启动",
                $"「{displayName}」已启动。保持灵译在后台运行，游戏内首次翻译可能稍慢；语言 {source} → {target}。\n游戏目录：{path}");
            // Refresh the card so it truthfully reflects the loader that was just installed.
            try
            {
                var after = await Task.Run(() => _services.Workflow.Inspect(path));
                ApplyHomeInspection(after);
                HomeInspectGuidanceText.Text = "已安装完成。若需更新或重装，请先勾选确认覆盖已有加载器，再点击「一键汉化并启动」；日常游玩可直接在下方「最近游戏」点「启动」。";
                HomeDropHintText.Text = "已安装并启动。如需重装，请先勾选确认覆盖已有加载器，再点击「一键汉化并启动」。";
            }
            catch { /* the install + launch already succeeded; refreshing the card is best effort */ }
        }
        catch (Exception ex)
        {
            ShowHomeOutcome(false, "汉化并启动失败",
                ex.Message + " 本次操作已中止；请查看「Unity 注入」页日志，确认已退出游戏并检查目录权限后重试。");
        }
        finally
        {
            _workflowBusy = false;
            HomeProgressPanel.Visibility = Visibility.Collapsed;
            UpdateHomePrimaryState();
            RefreshHomeLibrary();
            UpdateRuntimeStatus();
        }
    }

    private void ShowHomeOutcome(bool success, string title, string message)
    {
        HomeOutcomePanel.Visibility = Visibility.Visible;
        HomeOutcomePanel.Background = success ? SuccessPanelBackground : ErrorPanelBackground;
        HomeOutcomePanel.BorderBrush = success ? SuccessPanelBorder : ErrorPanelBorder;
        HomeOutcomeTitleText.Foreground = success ? AccentTextBrush : DangerTextBrush;
        HomeOutcomeTitleText.Text = (success ? "✓ " : "！ ") + title;
        HomeOutcomeText.Foreground = success ? InkTextBrush : DangerTextBrush;
        HomeOutcomeText.Text = message;
        // The inspection card can grow (e.g. the loader confirmation after a successful install),
        // so make sure the outcome is brought into view once layout settles.
        Dispatcher.BeginInvoke(new Action(() => HomeOutcomePanel.BringIntoView()), DispatcherPriority.Background);
    }

    private void ClearHomeOutcome()
    {
        HomeOutcomePanel.Visibility = Visibility.Collapsed;
        HomeOutcomeTitleText.Text = "";
        HomeOutcomeText.Text = "";
    }

    private void HomeOpenOcr_Click(object sender, RoutedEventArgs e)
    {
        MainTabs.SelectedItem = OcrTab;
        if (_uiReady) RefreshOcrWindows();
    }

    private void HomeOpenProviders_Click(object sender, RoutedEventArgs e) => MainTabs.SelectedItem = ProvidersTab;

    private void HomeOpenUnity_Click(object sender, RoutedEventArgs e)
    {
        if (_homeInspection != null && !string.IsNullOrWhiteSpace(_homeInspection.GameDirectory))
        {
            GamePathBox.Text = _homeInspection.GameDirectory;
            AnalyzeGame();
        }
        MainTabs.SelectedItem = UnityTab;
    }

    private void HomeOpenRuntimeFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = UnityInstaller.RuntimeRoot;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
            HomeDropHintText.Text = $"已打开运行库目录：{dir}。请将 {_homeInspection?.RuntimePack ?? "对应"} 运行库包放入后点「重新分析」。";
        }
        catch (Exception ex)
        {
            ShowWarning("无法打开运行库目录：" + ex.Message);
        }
    }

    private void RefreshHomeLibrary(bool force = true)
    {
        if (!force && (_workflowBusy || _libraryBusy)) return;
        List<GameProjectRecord> records;
        try { records = _services.GameLibrary.Snapshot(); }
        catch (Exception ex)
        {
            HomeLibraryNoticeText.Text = "读取最近游戏失败：" + ex.Message;
            return;
        }
        string signature = string.Join("\n", records.Select(r => string.Join("|", r.ProjectId, r.Name, r.LastStatus,
            r.LastLaunchedAt, r.TotalPlaySeconds.ToString("0.###", CultureInfo.InvariantCulture), r.LastMessage, r.InstalledAt, r.GameDirectory)));
        if (!force && signature == _homeLibrarySignature) return;
        _homeLibrarySignature = signature;

        var cards = new List<HomeLibraryCard>();
        foreach (var record in records)
        {
            bool installed = _services.Installs.Find(record.GameDirectory) != null;
            bool launched = string.Equals(record.LastStatus, "launched", StringComparison.OrdinalIgnoreCase);
            string statusText;
            Brush statusBackground;
            Brush statusForeground;
            if (installed)
            {
                statusText = launched ? "已启动 · 已安装" : "已安装";
                statusBackground = InstalledStatusBackground;
                statusForeground = InstalledStatusForeground;
            }
            else if (launched)
            {
                statusText = "已启动";
                statusBackground = LaunchStatusBackground;
                statusForeground = LaunchStatusForeground;
            }
            else if (string.Equals(record.LastStatus, "restored", StringComparison.OrdinalIgnoreCase))
            {
                statusText = "已恢复原状";
                statusBackground = NeutralStatusBackground;
                statusForeground = NeutralStatusForeground;
            }
            else
            {
                statusText = "仅记录";
                statusBackground = NeutralStatusBackground;
                statusForeground = NeutralStatusForeground;
            }

            var runtimeParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(record.Engine)) runtimeParts.Add(record.Engine);
            if (!string.IsNullOrWhiteSpace(record.Backend)) runtimeParts.Add(record.Backend);
            if (!string.IsNullOrWhiteSpace(record.Architecture)) runtimeParts.Add(record.Architecture);
            if (!string.IsNullOrWhiteSpace(record.UnityVersion) && record.UnityVersion != "未知") runtimeParts.Add("Unity " + record.UnityVersion);
            if (runtimeParts.Count == 0 && !string.IsNullOrWhiteSpace(record.RuntimePack)) runtimeParts.Add(record.RuntimePack);

            cards.Add(new HomeLibraryCard
            {
                ProjectId = record.ProjectId,
                Name = record.DisplayName,
                GameDirectory = record.GameDirectory,
                RuntimeText = runtimeParts.Count == 0 ? "引擎未知" : string.Join(" · ", runtimeParts),
                LanguageText = $"语言：{record.SourceLanguage} → {record.TargetLanguage}",
                LastLaunchText = string.IsNullOrWhiteSpace(record.LastLaunchedAt) ? "上次启动：—" : $"上次启动：{record.LastLaunchedAt}",
                PlayText = $"游玩时长：{record.PlayLabel}",
                MessageText = record.LastMessage ?? "",
                StatusText = statusText,
                StatusBackground = statusBackground,
                StatusForeground = statusForeground,
                CanRestore = installed
            });
        }

        HomeLibraryList.ItemsSource = cards;
        HomeLibraryCountText.Text = $"{cards.Count} 个";
        HomeLibraryEmptyBorder.Visibility = cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HomeLibraryList.Visibility = cards.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void HomeLibraryRefresh_Click(object sender, RoutedEventArgs e)
    {
        _ = _services.GameLibrary.Snapshot();
        RefreshHomeLibrary();
        HomeLibraryNoticeText.Text = $"已刷新最近游戏（{_services.GameLibrary.Snapshot().Count} 个）。";
    }

    private static HomeLibraryCard? CardFrom(object sender)
        => (sender as FrameworkElement)?.DataContext as HomeLibraryCard;

    private async void HomeLibraryLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (_libraryBusy) { HomeLibraryNoticeText.Text = "正在处理上一个游戏库操作，请稍候…"; return; }
        if (CardFrom(sender) is not { } card) return;
        _libraryBusy = true;
        HomeLibraryNoticeText.Text = $"正在启动「{card.Name}」…";
        try
        {
            var result = await _services.Workflow.LaunchAsync(card.ProjectId);
            HomeLibraryNoticeText.Text = result.Ok
                ? $"已启动「{card.Name}」。{result.Message}"
                : $"启动失败：{result.Message}";
        }
        catch (Exception ex)
        {
            HomeLibraryNoticeText.Text = "启动失败：" + ex.Message;
        }
        finally
        {
            _libraryBusy = false;
            RefreshHomeLibrary();
            UpdateRuntimeStatus();
        }
    }

    private async void HomeLibraryUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_libraryBusy) { HomeLibraryNoticeText.Text = "正在处理上一个游戏库操作，请稍候…"; return; }
        if (CardFrom(sender) is not { } card) return;
        if (!card.CanRestore)
        {
            HomeLibraryNoticeText.Text = $"「{card.Name}」没有可恢复的安装记录。";
            return;
        }
        if (MessageBox.Show($"将移除本软件在以下目录安装的文件，并恢复备份：\n{card.GameDirectory}\n\n不会删除翻译记忆与术语；继续？",
                "灵译 LinguaForge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _libraryBusy = true;
        HomeLibraryNoticeText.Text = $"正在恢复「{card.Name}」原状…";
        try
        {
            var result = await _services.Workflow.UninstallAsync(card.ProjectId,
                message => Dispatcher.BeginInvoke(new Action(() => HomeLibraryNoticeText.Text = message)));
            HomeLibraryNoticeText.Text = $"「{card.Name}」：{result.Message}";
            await RefreshHomeInspectionIfSameAsync(card.GameDirectory);
        }
        catch (Exception ex)
        {
            HomeLibraryNoticeText.Text = "恢复原状失败：" + ex.Message;
        }
        finally
        {
            _libraryBusy = false;
            RefreshHomeLibrary();
            UpdateRuntimeStatus();
        }
    }

    private void HomeLibraryRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_libraryBusy) { HomeLibraryNoticeText.Text = "正在处理上一个游戏库操作，请稍候…"; return; }
        if (CardFrom(sender) is not { } card) return;
        if (MessageBox.Show($"从最近游戏中移除「{card.Name}」？\n\n只移除这条游戏库记录，不会改动游戏目录，也不会卸载已安装的汉化。\n如需卸载，请先使用「恢复原状」。",
                "灵译 LinguaForge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            _services.GameLibrary.Remove(card.ProjectId);
            RefreshHomeLibrary();
            HomeLibraryNoticeText.Text = $"已从最近游戏移除「{card.Name}」。游戏目录未被改动。";
        }
        catch (Exception ex)
        {
            HomeLibraryNoticeText.Text = "移除失败：" + ex.Message;
        }
    }

    private void HomeLibraryRename_Click(object sender, RoutedEventArgs e)
    {
        if (_libraryBusy) { HomeLibraryNoticeText.Text = "正在处理上一个游戏库操作，请稍候…"; return; }
        if (CardFrom(sender) is not { } card) return;
        try
        {
            var updated = _services.Workflow.Rename(card.ProjectId, card.Name ?? "");
            if (updated == null)
            {
                HomeLibraryNoticeText.Text = "改名失败：游戏库中找不到该记录。";
                return;
            }
            RefreshHomeLibrary();
            HomeLibraryNoticeText.Text = $"已保存别名「{updated.DisplayName}」。";
        }
        catch (Exception ex)
        {
            HomeLibraryNoticeText.Text = "改名失败：" + ex.Message;
        }
    }

    private async Task RefreshHomeInspectionIfSameAsync(string directory)
    {
        if (_homeInspection == null || _workflowBusy) return;
        string? current = _homeInspection.GameDirectory;
        if (string.IsNullOrWhiteSpace(current) || !string.Equals(current, directory, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var fresh = await Task.Run(() => _services.Workflow.Inspect(directory));
            if (_workflowBusy || _homeInspection == null) return;
            if (!string.Equals(_homeInspection.GameDirectory, directory, StringComparison.OrdinalIgnoreCase)) return;
            ApplyHomeInspection(fresh);
            ClearHomeOutcome();
            HomeDropHintText.Text = "已按最新目录状态刷新分析结果。";
        }
        catch { /* best-effort UI refresh after an external uninstall */ }
    }
}

/// <summary>View row for one recent game; rebuilt from GameLibraryStore.Snapshot() after every change.</summary>
public sealed class HomeLibraryCard
{
    public string ProjectId { get; init; } = "";
    public string Name { get; set; } = "";
    public string GameDirectory { get; init; } = "";
    public string RuntimeText { get; init; } = "";
    public string LanguageText { get; init; } = "";
    public string LastLaunchText { get; init; } = "";
    public string PlayText { get; init; } = "";
    public string MessageText { get; init; } = "";
    public string StatusText { get; init; } = "";
    public Brush StatusBackground { get; init; } = Brushes.Transparent;
    public Brush StatusForeground { get; init; } = Brushes.Black;
    public bool CanRestore { get; init; }
}
