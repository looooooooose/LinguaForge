using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace LinguaForge;

public partial class MainWindow : Window
{
    private readonly AppServices _services;
    private readonly DispatcherTimer _statusTimer;
    private GameInfo? _gameInfo;
    private List<TranslationEntry> _memoryEntries = new();
    private TranslationEntry? _selectedMemoryEntry;
    private GlossaryEntry? _selectedGlossaryEntry;
    private bool _uiReady;
    private bool _installing;
    private OcrWindowController? _ocrController;
    private const int OcrHotkeyId = 0x4F43;
    private HwndSource? _hwndSource;
    private bool _hotkeyRegistered;
    private NativeMethods.NOTIFYICONDATA _trayData;
    private bool _trayIconAdded;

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
        _trayData = new NativeMethods.NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd = _hwndSource.Handle,
            uID = 1,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            uCallbackMessage = NativeMethods.TrayCallbackMessage,
            hIcon = NativeMethods.LoadIconW(IntPtr.Zero, new IntPtr(32512)),
            szTip = "灵译 LinguaForge · OCR 热键 Ctrl+Alt+O（双击恢复窗口）",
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
        _uiReady = true;
        _statusTimer.Start();
        DataDirText.Text = "本地数据目录：" + _services.DataDir;
        UnitySourceLangBox.Text = _services.Settings.SourceLanguage;
        UnityTargetLangBox.Text = _services.Settings.TargetLanguage;
        RefreshProviders();
        RefreshMemory();
        RefreshGlossary();
        FillOcrSettingsControls();
        RefreshOcrAvailability();
        RefreshOcrWindows();
        UpdateRuntimeStatus();
        OcrHotkeyText.Text = _hotkeyRegistered
            ? "全局热键 Ctrl+Alt+O 已注册：游戏在前台时直接打开框选；OCR 运行中再按一次停止并返回本窗口。"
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
    }

    private void RefreshStatus_Click(object sender, RoutedEventArgs e)
    {
        UpdateRuntimeStatus();
        RefreshMemory(_selectedMemoryEntry?.Id);
        RefreshGlossary(_selectedGlossaryEntry?.Id);
        RefreshProviders(ProviderList.SelectedItem is ProviderProfile p ? p.Id : null);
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

    private void RefreshMemory(string? selectId = null)
    {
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
        MemorySummaryText.Text = $"共 {all.Count} 条 · 人工 {all.Count(x => x.Manual)} · 自动 {all.Count(x => !x.Manual)}" +
                                 (query.Length > 0 ? $" · 筛选结果 {_memoryEntries.Count}" : "");
        if (selectEntry == null)
        {
            _selectedMemoryEntry = null;
            MemorySourceText.Text = "选择上方一条记忆后，可在此改写为人工译文。";
            TranslationEditBox.Text = "";
        }
    }

    private void MemoryGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MemoryGrid.SelectedItem is TranslationEntry entry)
        {
            _selectedMemoryEntry = entry;
            MemorySourceText.Text = $"原文：{entry.Source}    ·    项目 {entry.ProjectId}    ·    {entry.Origin}";
            TranslationEditBox.Text = entry.Translation;
            MemoryEditHint.Text = entry.Manual
                ? "人工译文已锁定，自动翻译不会覆盖它。"
                : "这是自动译文；修改并保存后会锁定为人工译文。";
        }
    }

    private void MemorySearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_uiReady) RefreshMemory();
    }

    private void MemoryRefresh_Click(object sender, RoutedEventArgs e) => RefreshMemory(_selectedMemoryEntry?.Id);

    private int ClearXUnityGeneratedCaches()
    {
        int removed = 0;
        foreach (var install in _services.Installs.Snapshot())
            removed += UnityInstaller.ClearGeneratedXunityCache(install.GamePath);
        return removed;
    }

    private void MemorySaveManual_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMemoryEntry == null) { ShowWarning("请先在记忆列表里选择一条记录。"); return; }
        string translation = TranslationEditBox.Text.Trim();
        if (translation.Length == 0) { ShowWarning("人工译文不能为空。"); return; }
        if (!_services.Memory.SaveManual(_selectedMemoryEntry.Id, translation)) { ShowWarning("未找到该记忆，可能已被删除。"); return; }
        ClearXUnityGeneratedCaches();
        RefreshMemory(_selectedMemoryEntry.Id);
        MemoryEditHint.Text = "已保存为人工译文并锁定；已清理 XUnity 自动缓存，重启游戏后生效。";
        UpdateRuntimeStatus();
    }

    private void MemoryDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMemoryEntry == null) { ShowWarning("请先在记忆列表里选择一条记录。"); return; }
        if (MessageBox.Show("删除所选翻译记忆？下次遇到同一原文会重新请求翻译。", "灵译 LinguaForge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _services.Memory.Delete(_selectedMemoryEntry.Id);
        ClearXUnityGeneratedCaches();
        _selectedMemoryEntry = null;
        RefreshMemory();
        UpdateRuntimeStatus();
    }

    private void MemoryClearAuto_Click(object sender, RoutedEventArgs e)
    {
        int autoCount = _services.Memory.Snapshot().Count(x => !x.Manual);
        if (autoCount == 0) { ShowInfo("没有自动译文可清除。"); return; }
        if (MessageBox.Show($"将删除 {autoCount} 条自动译文（人工译文保留）。继续？", "灵译 LinguaForge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        int removed = _services.Memory.ClearAuto();
        ClearXUnityGeneratedCaches();
        _selectedMemoryEntry = null;
        RefreshMemory();
        UpdateRuntimeStatus();
        MemoryEditHint.Text = $"已清除 {removed} 条自动译文。";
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
        int caches = ClearXUnityGeneratedCaches();
        UpdateRuntimeStatus();
        GlossaryStatusText.Text = $"术语已更新；已清除 {removed} 条自动译文并清理 {caches} 个 XUnity 自动缓存。人工译文不受影响。";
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
        try
        {
            _gameInfo = GameDetector.Detect(path);
            GamePathBox.Text = _gameInfo.GamePath;
            string loader = _gameInfo.HasExistingLoader ? "检测到已有 BepInEx / Doorstop / winhttp（默认拒绝自动覆盖）" : "没有检测到已有加载器";
            bool hasPack = UnityInstaller.HasPack(_gameInfo);
            UnityInfoText.Text = $"可安装：{_gameInfo.RuntimePack}    ·    {_gameInfo.Backend} / {_gameInfo.Architecture}    ·    Unity {_gameInfo.UnityVersion}\n" +
                                 $"入口 EXE：{_gameInfo.ExecutableName}    ·    项目 ID：{_gameInfo.ProjectId}\n加载器：{loader}\n运行库包：{(hasPack ? "已在程序目录找到" : "缺失：未找到 runtimes\\Unity\\" + _gameInfo.RuntimePack)}";
            UnityLogText.Text = hasPack
                ? "游戏识别成功，可以安装。安装前请退出游戏。"
                : $"游戏识别成功，但缺少运行库包 runtimes\\Unity\\{_gameInfo.RuntimePack}，尚未复制任何文件。可将官方 BepInEx/XUnity 组件按该目录布局放入后再点「分析」。";
        }
        catch (Exception ex)
        {
            _gameInfo = null;
            UnityInfoText.Text = "分析失败：" + ex.Message;
            UnityLogText.Text = "未修改任何文件。";
        }
    }

    private async void UnityInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_installing) return;
        if (_gameInfo == null) AnalyzeGame();
        if (_gameInfo == null) return;
        string from = UnitySourceLangBox.Text.Trim();
        string to = UnityTargetLangBox.Text.Trim();
        if (from.Length == 0 || to.Length == 0) { ShowWarning("请填写源语言和目标语言代码，例如 ja 与 zh-CN。"); return; }
        if (_gameInfo.HasExistingLoader && AllowOverwriteBox.IsChecked != true)
        {
            ShowWarning("检测到已有加载器。为避免破坏其他 Mod，默认不覆盖。请先自行备份并确认允许覆盖（本工具也会备份将被覆盖的文件）。");
            return;
        }
        if (_services.Installs.Find(_gameInfo.GamePath) != null)
        {
            if (MessageBox.Show("此游戏已有本软件的安装记录。更新会先撤销旧安装再重装，继续？", "灵译 LinguaForge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        }
        else
        {
            if (MessageBox.Show($"即将向以下目录安装运行库并写入 XUnity 配置：\n{_gameInfo.GamePath}\n\n请确认这是游戏副本或你允许修改的目录。继续？", "灵译 LinguaForge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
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
            UnityLogText.Text = $"开始安装 {_gameInfo.RuntimePack}…";
            var progress = new Progress<string>(message => UnityLogText.Text = message);
            var record = await UnityInstaller.InstallAsync(_gameInfo, from, to, _services.Settings.Port, _services.Settings.ApiToken,
                _services.DataDir, _services.Installs, allowExistingLoader: true, progress);
            UnityLogText.Text = $"安装完成：共 {record.Files.Count} 个文件，运行库 {record.RuntimePack}。\n" +
                                $"XUnity 配置已写入 BepInEx\\config\\AutoTranslatorConfig.ini，指向本机桥 127.0.0.1:{_services.Settings.Port}。\n" +
                                "现在可启动游戏；若翻译未出现，请检查游戏目录 BepInEx\\LogOutput.log 以及本页提示。";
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
        string path = GamePathBox.Text.Trim();
        if (path.Length == 0) { ShowWarning("请先选择已安装的游戏目录。"); return; }
        var record = _services.Installs.Find(path);
        if (record == null) { ShowInfo("本软件没有这个目录的安装记录。"); return; }
        if (MessageBox.Show($"将从以下目录移除本软件安装的文件并恢复备份：\n{record.GamePath}\n继续？", "灵译 LinguaForge", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            UnityLogText.Text = "正在卸载并恢复备份…";
            string summary = await UnityInstaller.UninstallAsync(record.GamePath, _services.Installs, message => UnityLogText.Text = message);
            UnityLogText.Text = summary;
            UpdateRuntimeStatus();
        }
        catch (Exception ex)
        {
            UnityLogText.Text = "卸载失败：" + ex.Message;
            MessageBox.Show("卸载失败：\n" + ex.Message, "灵译 LinguaForge", MessageBoxButton.OK, MessageBoxImage.Error);
        }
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
        OcrFontSizeBox.Text = _services.Settings.OcrFontSize.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        OcrPollIntervalBox.Text = _services.Settings.OcrPollIntervalMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        OcrThresholdBox.Text = _services.Settings.OcrChangeThreshold.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        OcrSourceLangBox.Text = _services.Settings.SourceLanguage;
        OcrTargetLangBox.Text = _services.Settings.TargetLanguage;
    }

    private void OcrSaveSettings_Click(object sender, RoutedEventArgs e)
    {
        string language = OcrLanguageCombo.SelectedItem as string ?? _services.Settings.OcrLanguage;
        if (!OcrService.CanRecognize(language)) { ShowWarning($"Windows OCR 无法创建语言引擎「{language}」。请安装对应 OCR 语言资源或选择可用语言。"); return; }
        if (!double.TryParse(OcrFontSizeBox.Text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double fontSize) || fontSize < 12 || fontSize > 72)
        { ShowWarning("浮层字号必须在 12 到 72 之间。"); return; }
        if (!int.TryParse(OcrPollIntervalBox.Text.Trim(), out int poll) || poll < 150 || poll > 3000)
        { ShowWarning("轮询间隔必须在 150 到 3000 毫秒之间。"); return; }
        if (!double.TryParse(OcrThresholdBox.Text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double threshold) || threshold < 0.001 || threshold > 0.25)
        { ShowWarning("变化阈值必须在 0.001 到 0.25 之间（建议 0.01–0.05）。"); return; }
        string from = LanguageCodes.Normalize(OcrSourceLangBox.Text.Trim());
        string to = LanguageCodes.Normalize(OcrTargetLangBox.Text.Trim());
        if (from.Length == 0 || to.Length == 0) { ShowWarning("源语言和目标语言不能为空。"); return; }
        var s = _services.Settings;
        s.OcrLanguage = language;
        s.OcrFontSize = fontSize;
        s.OcrPollIntervalMs = poll;
        s.OcrChangeThreshold = threshold;
        s.SourceLanguage = from;
        s.TargetLanguage = to;
        _services.SaveSettings();
        UnitySourceLangBox.Text = from;
        UnityTargetLangBox.Text = to;
        RefreshOcrAvailability();
        OcrSettingsStatusText.Text = $"已保存：OCR {language}，{from} → {to}，字号 {fontSize:0.#}，轮询 {poll} ms，阈值 {threshold:0.###}。对下一次 OCR 会话生效。";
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
}
