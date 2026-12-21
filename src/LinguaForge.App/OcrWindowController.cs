using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace LinguaForge;

/// <summary>
/// Owns one live OCR session: window tracking, selection capture, frame-change debounce,
/// Windows OCR and forwarding text to the shared TranslationCoordinator.
/// </summary>
public sealed class OcrWindowController
{
    private readonly AppServices _services;
    private OcrOverlayWindow? _overlay;
    private DispatcherTimer? _trackTimer;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile bool _running;
    private int _sessionId;
    private IntPtr _targetHwnd;
    private int _relativeX, _relativeY, _width, _height;
    private string _lastOcrText = "";

    public bool IsRunning => _running;
    public event Action<string>? StatusChanged;
    public event Action<string, string>? Recognized;

    public OcrWindowController(AppServices services)
    {
        _services = services;
    }

    /// <summary>Shows the full-screen region picker, clamps the chosen rectangle to the target window, then starts.</summary>
    public Task<bool> SelectAndStartAsync(Window owner, WindowInfo target)
    {
        if (_running) Stop();
        if (!NativeMethods.IsWindow(target.Hwnd) || NativeMethods.IsIconic(target.Hwnd))
            throw new InvalidOperationException("目标窗口已不存在或处于最小化状态。");
        var picker = new RegionPickerWindow();
        if (picker.ShowDialog() != true || picker.Selection is not IntRect selection) return Task.FromResult(false);
        var windowRect = NativeMethods.GetRect(target.Hwnd);
        if (windowRect == null) throw new InvalidOperationException("无法读取目标窗口位置。");

        int left = Math.Max(selection.X, windowRect.Value.Left);
        int top = Math.Max(selection.Y, windowRect.Value.Top);
        int right = Math.Min(selection.X + selection.Width, windowRect.Value.Right);
        int bottom = Math.Min(selection.Y + selection.Height, windowRect.Value.Bottom);
        if (right - left < 8 || bottom - top < 8)
            throw new InvalidOperationException("选区需要位于目标窗口内部，并至少为 8×8 像素。");

        _targetHwnd = target.Hwnd;
        _relativeX = left - windowRect.Value.Left;
        _relativeY = top - windowRect.Value.Top;
        _width = right - left;
        _height = bottom - top;
        _lastOcrText = "";

        _overlay = new OcrOverlayWindow(_services.Settings.OcrFontSize);
        _overlay.Show();
        if (!UpdateOverlayGeometry())
        {
            _overlay.Close();
            _overlay = null;
            return Task.FromResult(false);
        }

        _trackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _trackTimer.Tick += TrackTimer_Tick;
        _trackTimer.Start();
        _cts = new CancellationTokenSource();
        int sessionId = ++_sessionId;
        _running = true;
        _loop = Task.Run(() => LoopAsync(sessionId, _cts.Token));
        StatusChanged?.Invoke("OCR 正在运行：当选区画面变化并稳定后会自动识别与翻译。");
        return Task.FromResult(true);
    }

    private IntRect ScreenRegion()
    {
        var windowRect = NativeMethods.GetRect(_targetHwnd) ?? throw new InvalidOperationException("无法读取目标窗口位置。");
        return new IntRect(windowRect.Left + _relativeX, windowRect.Top + _relativeY, _width, _height);
    }

    private bool UpdateOverlayGeometry()
    {
        if (_overlay == null) return false;
        if (!NativeMethods.IsWindow(_targetHwnd) || !NativeMethods.IsWindowVisible(_targetHwnd) || NativeMethods.IsIconic(_targetHwnd))
        {
            if (_overlay.IsVisible) _overlay.Hide();
            return false;
        }
        if (!_overlay.IsVisible) _overlay.Show();
        _overlay.UpdateGeometry(ScreenRegion());
        return true;
    }

    private void TrackTimer_Tick(object? sender, EventArgs e)
    {
        if (!_running) return;
        if (!NativeMethods.IsWindow(_targetHwnd))
        {
            Stop();
            StatusChanged?.Invoke("目标窗口已关闭，OCR 已停止。");
            return;
        }
        UpdateOverlayGeometry();
    }

    private async Task LoopAsync(int sessionId, CancellationToken ct)
    {
        double[]? pending = null;
        double[]? lastAccepted = null;
        while (!ct.IsCancellationRequested && sessionId == _sessionId)
        {
            try
            {
                int delay = Math.Clamp(_services.Settings.OcrPollIntervalMs, 150, 2000);
                await Task.Delay(delay, ct).ConfigureAwait(false);
                if (sessionId != _sessionId) break;
                if (!NativeMethods.IsWindow(_targetHwnd) || !NativeMethods.IsWindowVisible(_targetHwnd) || NativeMethods.IsIconic(_targetHwnd))
                    continue;

                IntRect region = ScreenRegion();
                // The frame is drawn inside the selection's outer edge; OCR the clean interior.
                IntRect captureRect = new(region.X + 3, region.Y + 3, region.Width - 6, region.Height - 6);
                if (captureRect.Width < 4 || captureRect.Height < 4) continue;

                CapturedFrame frame = ScreenCapture.Capture(captureRect);
                double threshold = Math.Clamp(_services.Settings.OcrChangeThreshold, 0.002, 0.25);
                if (lastAccepted != null && ScreenCapture.Difference(frame.Signature, lastAccepted) < threshold)
                {
                    pending = null;
                    continue;
                }
                if (pending != null && ScreenCapture.Difference(frame.Signature, pending) < threshold * 0.6)
                {
                    pending = null;
                    lastAccepted = frame.Signature;
                    DispatchOverlay(sessionId, () => _overlay?.SetStatus("正在识别文字…"));
                    string text = await OcrService.RecognizeAsync(frame.Image, _services.Settings.OcrLanguage).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || sessionId != _sessionId) break;
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        DispatchOverlay(sessionId, () => _overlay?.SetStatus("未识别到文字"));
                        continue;
                    }
                    if (text == _lastOcrText) continue;
                    _lastOcrText = text;
                    string snippet = text.Replace('\n', ' ');
                    if (snippet.Length > 60) snippet = snippet[..60] + "…";
                    StatusChanged?.Invoke($"识别到文字：{snippet} · 正在翻译…");
                    DispatchOverlay(sessionId, () => _overlay?.SetStatus("正在翻译…"));
                    string[] translated = await _services.Coordinator.TranslateAsync(
                        _services.Settings.OcrProjectId, _services.Settings.SourceLanguage, _services.Settings.TargetLanguage,
                        new[] { text }, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || sessionId != _sessionId) break;
                    string result = translated[0];
                    DispatchOverlay(sessionId, () => _overlay?.SetTranslation(result));
                    Recognized?.Invoke(text, result);
                }
                else
                {
                    pending = frame.Signature;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (sessionId != _sessionId) break;
                // Transient provider/OCR errors should not permanently kill the live session.
                // Reset the stability state so the same frame is retried after a backoff.
                pending = null;
                lastAccepted = null;
                _lastOcrText = "";
                StatusChanged?.Invoke("OCR 本轮失败，将自动重试：" + ex.Message);
                DispatchOverlay(sessionId, () => _overlay?.SetStatus("翻译暂时失败，稍后重试…"));
                try { await Task.Delay(1500, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private void DispatchOverlay(int sessionId, Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        dispatcher.BeginInvoke(new Action(() =>
        {
            if (sessionId == _sessionId && _running) action();
        }));
    }

    public void Stop()
    {
        if (!_running) return;
        _sessionId++;
        _running = false;
        _trackTimer?.Stop();
        _trackTimer = null;
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
        try { _overlay?.Close(); } catch { }
        _overlay = null;
        _lastOcrText = "";
        StatusChanged?.Invoke("OCR 已停止。");
    }
}

public sealed class RegionPickerWindow : Window
{
    private readonly Canvas _canvas;
    private readonly System.Windows.Shapes.Rectangle _box;
    private Point _startScreen;
    private Point _startLocal;
    private bool _dragging;
    public IntRect? Selection { get; private set; }

    public RegionPickerWindow()
    {
        Title = "选择 OCR 区域";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(145, 7, 16, 28));
        Topmost = true;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        var grid = new Grid { Background = System.Windows.Media.Brushes.Transparent };
        _canvas = new Canvas { Background = System.Windows.Media.Brushes.Transparent };
        grid.Children.Add(_canvas);
        _box = new System.Windows.Shapes.Rectangle
        {
            Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(94, 234, 212)),
            Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(55, 94, 234, 212)),
            StrokeThickness = 2, RadiusX = 4, RadiusY = 4, Visibility = Visibility.Collapsed
        };
        _canvas.Children.Add(_box);
        var hint = new Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(230, 11, 37, 49)),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(18, 12, 18, 12),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 28, 0, 0), IsHitTestVisible = false
        };
        hint.Child = new TextBlock
        {
            Text = "拖动鼠标框选要实时翻译的区域    ·    松开确认    ·    Esc / 右键取消",
            Foreground = System.Windows.Media.Brushes.White, FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI"), FontSize = 16
        };
        grid.Children.Add(hint);
        Content = grid;

        MouseLeftButtonDown += OnMouseLeftButtonDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseLeftButtonUp;
        MouseRightButtonDown += (_, e) => { Selection = null; DialogResult = false; Close(); e.Handled = true; };
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape) { Selection = null; DialogResult = false; Close(); e.Handled = true; return; }
        base.OnPreviewKeyDown(e);
    }

    private void OnMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _startScreen = PointToScreen(e.GetPosition(this));
        _startLocal = e.GetPosition(_canvas);
        _dragging = true;
        _box.Visibility = Visibility.Visible;
        Canvas.SetLeft(_box, _startLocal.X);
        Canvas.SetTop(_box, _startLocal.Y);
        _box.Width = 1;
        _box.Height = 1;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_dragging) return;
        Point local = e.GetPosition(_canvas);
        Canvas.SetLeft(_box, Math.Min(_startLocal.X, local.X));
        Canvas.SetTop(_box, Math.Min(_startLocal.Y, local.Y));
        _box.Width = Math.Abs(local.X - _startLocal.X);
        _box.Height = Math.Abs(local.Y - _startLocal.Y);
    }

    private void OnMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        Point endScreen = PointToScreen(e.GetPosition(this));
        int left = (int)Math.Round(Math.Min(_startScreen.X, endScreen.X));
        int top = (int)Math.Round(Math.Min(_startScreen.Y, endScreen.Y));
        int right = (int)Math.Round(Math.Max(_startScreen.X, endScreen.X));
        int bottom = (int)Math.Round(Math.Max(_startScreen.Y, endScreen.Y));
        if (right - left >= 8 && bottom - top >= 8)
        {
            Selection = new IntRect(left, top, right - left, bottom - top);
            DialogResult = true;
        }
        else
        {
            Selection = null;
            DialogResult = false;
        }
        Close();
        e.Handled = true;
    }
}

public sealed class OcrOverlayWindow : Window
{
    private readonly Canvas _root;
    private readonly Border _frame;
    private readonly Border _caption;
    private readonly TextBlock _captionText;
    private IntRect _region;

    public OcrOverlayWindow(double fontSize)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        Focusable = false;
        Width = 24;
        Height = 24;
        Left = -10000;
        Top = -10000;
        _root = new Canvas { Background = System.Windows.Media.Brushes.Transparent };
        _frame = new Border
        {
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(94, 234, 212)),
            BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(6), Background = System.Windows.Media.Brushes.Transparent,
            IsHitTestVisible = false
        };
        _captionText = new TextBlock
        {
            Text = "正在等待文字变化…", Foreground = System.Windows.Media.Brushes.White,
            FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI"), FontSize = fontSize, TextWrapping = TextWrapping.Wrap
        };
        _caption = new Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(236, 15, 23, 42)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(180, 94, 234, 212)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8),
            Child = _captionText, IsHitTestVisible = false
        };
        _root.Children.Add(_frame);
        _root.Children.Add(_caption);
        Content = _root;
        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            long style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            style |= NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(style));
        };
    }

    public void SetStatus(string text) { _captionText.Text = text; ApplyGeometry(); }

    public void SetTranslation(string text) { _captionText.Text = text; ApplyGeometry(); }

    public void UpdateGeometry(IntRect region)
    {
        _region = region;
        ApplyGeometry();
    }

    private void ApplyGeometry()
    {
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || _region.Width <= 0 || _region.Height <= 0) return;
        uint dpi = NativeMethods.GetDpiForWindow(hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;
        double frameWidthDip = _region.Width / scale;
        _frame.Width = frameWidthDip;
        _frame.Height = _region.Height / scale;
        _caption.Width = Math.Max(frameWidthDip, 280);
        _caption.Measure(new Size(_caption.Width, double.PositiveInfinity));
        double captionHeightDip = Math.Max(_caption.DesiredSize.Height, fontSizeMinimum());
        const double gapDip = 6;
        // Keep the bubble on the same monitor/work area: flip above the selection near the bottom edge
        // and shift horizontally when a short selection's minimum-width caption would leave the screen.
        var placement = OverlayLayout.Compute(_region, scale, captionHeightDip, gapDip, NativeMethods.WorkAreaFor(_region));
        _root.Width = placement.RootWidthDip;
        _root.Height = placement.RootHeightDip;
        Canvas.SetLeft(_frame, placement.FrameLeftDip);
        Canvas.SetTop(_frame, placement.FrameTopDip);
        Canvas.SetLeft(_caption, 0);
        Canvas.SetTop(_caption, placement.CaptionTopDip);
        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, placement.WindowX, placement.WindowY, placement.WindowWidth, placement.WindowHeight,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    private double fontSizeMinimum() => _captionText.FontSize + 22;
}
