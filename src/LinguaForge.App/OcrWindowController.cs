using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace LinguaForge;

/// <summary>
/// Owns the live OCR session (window tracking, selection capture, frame-change debounce,
/// structured Windows OCR, per-line in-place overlay or classic bubble) and the one-shot
/// OCR flow (free screen region → one OCR + translation → click/Esc-dismissable card).
/// </summary>
public sealed class OcrWindowController
{
    private sealed record SessionOptions(
        string ProjectId, string SourceLanguage, string TargetLanguage, string OcrLanguage,
        int PollIntervalMs, double ChangeThreshold, string DisplayMode, int TextDifferenceThreshold,
        OcrOverlayStyle Style, IntPtr TargetHwnd, int RelativeX, int RelativeY, int Width, int Height)
    {
        public bool IsInplace => string.Equals(DisplayMode, "inplace", StringComparison.OrdinalIgnoreCase);

        public static SessionOptions From(AppSettings s, IntPtr targetHwnd, int relativeX, int relativeY, int width, int height)
        {
            string mode = string.Equals(s.OcrDisplayMode, "inplace", StringComparison.OrdinalIgnoreCase) ? "inplace" : "bubble";
            return new SessionOptions(
                s.OcrProjectId, s.SourceLanguage, s.TargetLanguage, s.OcrLanguage,
                Math.Clamp(s.OcrPollIntervalMs, 150, 3000),
                Math.Clamp(s.OcrChangeThreshold, 0.002, 0.25),
                mode,
                Math.Clamp(s.OcrTextDifferenceThreshold, 0, 100),
                OcrOverlayStyle.FromSettings(s),
                targetHwnd, relativeX, relativeY, width, height);
        }
    }

    private readonly AppServices _services;
    private OcrOverlayWindow? _overlay;
    private DispatcherTimer? _trackTimer;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile bool _running;
    private volatile bool _livePaused;
    private bool _overlayHiddenForCapture;
    private int _sessionId;
    private IntPtr _targetHwnd;
    private int _relativeX, _relativeY, _width, _height;
    private int _forceRecheck;

    // One-shot state. Everything except the volatile flags is touched on the UI dispatcher only.
    private OcrOverlayWindow? _onceOverlay;
    private DispatcherTimer? _onceDismissTimer;
    private CancellationTokenSource? _onceCts;
    private volatile bool _onceOpen;
    private volatile bool _onceBusy;
    private bool _onceMouseArmed;
    private bool _singleShotPausedLive;
    private IntRect? _lastOnceRegion;
    private IntPtr _lastOnceHostWindow;

    public bool IsRunning => _running;
    public event Action<string>? StatusChanged;
    public event Action<string, string>? Recognized;

    /// <summary>True while a one-shot result card (or its notice) is visible.</summary>
    public bool IsSingleShotOpen => _onceOpen;

    /// <summary>True after a one-shot selection succeeded; enables "再次 OCR" without dragging again.</summary>
    public bool HasLastSingleShotSelection => _lastOnceRegion.HasValue;

    public OcrWindowController(AppServices services)
    {
        _services = services;
    }

    // ------------------------------------------------------------------ live session

    /// <summary>Shows the full-screen region picker, clamps the chosen rectangle to the target window, then starts.</summary>
    public Task<bool> SelectAndStartAsync(Window owner, WindowInfo target)
    {
        if (_onceOpen || _onceOverlay != null) CloseSingleShotCore(resumeLive: false);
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
        _livePaused = false;
        _overlayHiddenForCapture = false;
        Interlocked.Exchange(ref _forceRecheck, 0);

        // Settings are snapshotted for the whole session, matching the "applies to the next OCR session" UI text.
        SessionOptions options = SessionOptions.From(_services.Settings, _targetHwnd, _relativeX, _relativeY, _width, _height);
        _overlay = new OcrOverlayWindow(options.Style, options.IsInplace ? "inplace" : "bubble");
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
        CancellationToken token = _cts.Token;
        _loop = Task.Run(() => LoopAsync(sessionId, options, token));
        StatusChanged?.Invoke(options.IsInplace
            ? "OCR 正在运行（原地逐行覆盖）：当选区画面变化并稳定后会自动识别与翻译。"
            : "OCR 正在运行：当选区画面变化并稳定后会自动识别与翻译。");
        return Task.FromResult(true);
    }

    private IntRect ScreenRegion()
    {
        var windowRect = NativeMethods.GetRect(_targetHwnd) ?? throw new InvalidOperationException("无法读取目标窗口位置。");
        return new IntRect(windowRect.Left + _relativeX, windowRect.Top + _relativeY, _width, _height);
    }

    private static IntRect ScreenRegion(SessionOptions options)
    {
        var windowRect = NativeMethods.GetRect(options.TargetHwnd) ?? throw new InvalidOperationException("无法读取目标窗口位置。");
        return new IntRect(windowRect.Left + options.RelativeX, windowRect.Top + options.RelativeY, options.Width, options.Height);
    }

    private bool UpdateOverlayGeometry()
    {
        if (_overlay == null) return false;
        if (!NativeMethods.IsWindow(_targetHwnd) || !NativeMethods.IsWindowVisible(_targetHwnd) || NativeMethods.IsIconic(_targetHwnd))
        {
            if (_overlay.IsVisible) _overlay.Hide();
            return false;
        }
        if (_livePaused || _overlayHiddenForCapture) return true;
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

    private async Task LoopAsync(int sessionId, SessionOptions options, CancellationToken ct)
    {
        bool inplace = options.IsInplace;
        double[]? pending = null;
        double[]? lastAccepted = null;
        string lastOcrText = "";
        int lastRegionWidth = 0, lastRegionHeight = 0;
        while (!ct.IsCancellationRequested && sessionId == _sessionId)
        {
            try
            {
                await Task.Delay(options.PollIntervalMs, ct).ConfigureAwait(false);
                if (sessionId != _sessionId) break;
                if (Interlocked.Exchange(ref _forceRecheck, 0) > 0)
                {
                    // A one-shot card closed, or the user asked to re-check: forget the old baseline so the
                    // same frame is recognized and translated once more.
                    pending = null;
                    lastAccepted = null;
                    lastOcrText = "";
                }
                if (!NativeMethods.IsWindow(options.TargetHwnd) || !NativeMethods.IsWindowVisible(options.TargetHwnd) || NativeMethods.IsIconic(options.TargetHwnd))
                    continue;
                if (_livePaused)
                {
                    pending = null;
                    continue;
                }

                IntRect region = ScreenRegion(options);
                if (region.Width != lastRegionWidth || region.Height != lastRegionHeight)
                {
                    // The selection was resized: old frame-relative cards are no longer valid, so clear
                    // them and forget the text baseline. The first frame at the new size must be
                    // recognized and translated once, even if the OCR text itself is identical.
                    lastRegionWidth = region.Width;
                    lastRegionHeight = region.Height;
                    pending = null;
                    lastAccepted = null;
                    lastOcrText = "";
                    if (inplace) DispatchLive(sessionId, () => _overlay?.ClearBlocks());
                }
                // Bubble mode keeps the v0.11 3px inset so the selection frame is never read back as text.
                // In-place mode owns the whole selection (the overlay is excluded from capture) so block
                // rectangles map 1:1 onto the overlay canvas without an offset.
                int inset = inplace ? 0 : 3;
                IntRect captureRect = new(region.X + inset, region.Y + inset, region.Width - 2 * inset, region.Height - 2 * inset);
                if (captureRect.Width < 4 || captureRect.Height < 4) continue;

                CapturedFrame frame = await CaptureForLiveAsync(captureRect, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || sessionId != _sessionId) break;
                if (_livePaused)
                {
                    pending = null;
                    continue;
                }

                if (lastAccepted != null && ScreenCapture.Difference(frame.Signature, lastAccepted) < options.ChangeThreshold)
                {
                    pending = null;
                    continue;
                }
                if (pending == null || ScreenCapture.Difference(frame.Signature, pending) >= options.ChangeThreshold * 0.6)
                {
                    pending = frame.Signature;
                    continue;
                }

                pending = null;
                lastAccepted = frame.Signature;
                DispatchLive(sessionId, () => _overlay?.SetStatus("正在识别文字…"));
                OcrRecognitionResult recognition = await OcrService.RecognizeBlocksAsync(frame.Image, options.OcrLanguage).ConfigureAwait(false);
                if (ct.IsCancellationRequested || sessionId != _sessionId) break;
                if (_livePaused) continue;

                string text = recognition.Text;
                if (string.IsNullOrWhiteSpace(text))
                {
                    // Empty frame: clear the dedupe baseline (fixes the v0.11 "same text never returns" bug)
                    // and hide in-place translations instead of leaving stale cards on screen.
                    lastOcrText = "";
                    if (inplace) DispatchLive(sessionId, () => _overlay?.ClearBlocks());
                    else DispatchLive(sessionId, () => _overlay?.SetStatus("未识别到文字"));
                    StatusChanged?.Invoke("OCR 未识别到文字。");
                    continue;
                }
                // An empty baseline always counts as a change (short 1-2 char texts must not be
                // swallowed by the threshold after a blank frame or a reset).
                if (!OcrTextDiff.ShouldTranslate(lastOcrText, text, options.TextDifferenceThreshold)) continue;
                lastOcrText = text;

                string snippet = text.Replace('\n', ' ');
                if (snippet.Length > 60) snippet = snippet[..60] + "…";
                StatusChanged?.Invoke($"识别到文字：{snippet} · 正在翻译…");
                DispatchLive(sessionId, () => _overlay?.SetStatus("正在翻译…"));

                if (inplace)
                {
                    List<OcrTextBlock> blocks = EnsureLayoutBlocks(recognition, region);
                    OcrTranslationPlan plan = OcrTranslationBatch.Plan(blocks.Select(b => b.Text).ToList());
                    string[] uniqueTranslated = await _services.Coordinator.TranslateAsync(
                        options.ProjectId, options.SourceLanguage, options.TargetLanguage,
                        plan.UniqueSources.ToArray(), ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || sessionId != _sessionId) break;
                    if (_livePaused) continue;
                    string[] translations = OcrTranslationBatch.Expand(plan, uniqueTranslated);
                    DispatchLive(sessionId, () => _overlay?.SetBlocks(blocks, translations));
                    Recognized?.Invoke(text, string.Join("\n", translations));
                }
                else
                {
                    string[] translated = await _services.Coordinator.TranslateAsync(
                        options.ProjectId, options.SourceLanguage, options.TargetLanguage,
                        new[] { text }, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || sessionId != _sessionId) break;
                    if (_livePaused) continue;
                    string result = translated[0];
                    DispatchLive(sessionId, () => _overlay?.SetTranslation(result));
                    Recognized?.Invoke(text, result);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (sessionId != _sessionId) break;
                // Transient OCR/provider errors should not kill the live session. Reset all debounce
                // state so the same frame is retried after a 1.5 s backoff.
                pending = null;
                lastAccepted = null;
                lastOcrText = "";
                StatusChanged?.Invoke("OCR 本轮失败，将自动重试：" + ex.Message);
                if (inplace) DispatchLive(sessionId, () => _overlay?.ClearBlocks());
                else DispatchLive(sessionId, () => _overlay?.SetStatus("翻译暂时失败，稍后重试…"));
                try { await Task.Delay(1500, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private static List<OcrTextBlock> EnsureLayoutBlocks(OcrRecognitionResult recognition, IntRect region)
    {
        List<OcrTextBlock> blocks = recognition.Blocks.Where(b => !string.IsNullOrWhiteSpace(b.Text)).ToList();
        if (blocks.Count == 0 && !string.IsNullOrWhiteSpace(recognition.Text))
            blocks.Add(new OcrTextBlock(recognition.Text, new IntRect(0, 0, region.Width, region.Height)));
        return blocks;
    }

    private void DispatchLive(int sessionId, Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        dispatcher.BeginInvoke(new Action(() =>
        {
            if (sessionId == _sessionId && _running && !_livePaused) action();
        }));
    }

    /// <summary>
    /// Grabs a clean frame for the live loop. Normally the overlay is excluded from capture with
    /// WDA_EXCLUDEFROMCAPTURE and stays visible (no flicker). On Windows builds where that fails,
    /// briefly hide the overlay, flush DWM and wait one composition frame before capturing.
    /// </summary>
    private async Task<CapturedFrame> CaptureForLiveAsync(IntRect captureRect, CancellationToken ct)
    {
        OcrOverlayWindow? overlay = _overlay;
        if (overlay == null || !overlay.IsVisible || overlay.IsCaptureExcluded)
            return ScreenCapture.Capture(captureRect);

        await RunOnUiAsync(() =>
        {
            _overlayHiddenForCapture = true;
            overlay.Hide();
            NativeMethods.DwmFlush();
        }).ConfigureAwait(false);
        try
        {
            await Task.Delay(45, ct).ConfigureAwait(false);
            return ScreenCapture.Capture(captureRect);
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                _overlayHiddenForCapture = false;
                if (ReferenceEquals(_overlay, overlay) && _running && !_livePaused)
                {
                    if (!overlay.IsVisible) overlay.Show();
                    overlay.UpdateGeometry(ScreenRegion());
                }
            }).ConfigureAwait(false);
        }
    }

    private static Task RunOnUiAsync(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        try { return dispatcher.InvokeAsync(action).Task; }
        catch { return Task.CompletedTask; }
    }

    /// <summary>Stops the live session and closes any one-shot card (used by the "stop OCR" button / hotkey).</summary>
    public void Stop()
    {
        bool wasActive = _running || _onceOpen || _onceOverlay != null || _onceBusy;
        _sessionId++;
        _running = false;
        _livePaused = false;
        _singleShotPausedLive = false;
        _trackTimer?.Stop();
        _trackTimer = null;
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _onceCts?.Cancel();
        _onceDismissTimer?.Stop();
        _onceDismissTimer = null;
        _onceMouseArmed = false;
        try { _onceOverlay?.Close(); } catch { }
        _onceOverlay = null;
        _onceOpen = false;
        try { _overlay?.Close(); } catch { }
        _overlay = null;
        _overlayHiddenForCapture = false;
        if (wasActive) StatusChanged?.Invoke("OCR 已停止。");
    }

    // ------------------------------------------------------------------ one-shot OCR

    /// <summary>
    /// Free-screen selection (not clamped to a target window) → captures the frame at mouse-up →
    /// one OCR pass → one batch translation → per-line in-place card. Does not start polling.
    /// While a live session runs it is paused and its overlay hidden; closing the card resumes it
    /// and forces one fresh recognition. Returns true only when OCR + translation succeeded.
    /// </summary>
    public async Task<bool> SelectAndRecognizeOnceAsync(Window owner)
    {
        if (_onceBusy) return false;
        _onceBusy = true;
        CloseOnceOverlayOnly();
        PauseLiveForSingleShot();
        var cts = new CancellationTokenSource();
        _onceCts = cts;
        try
        {
            var picker = new RegionPickerWindow(singleShot: true);
            bool? accepted = picker.ShowDialog();
            if (accepted != true || picker.Selection is not IntRect selection || cts.IsCancellationRequested)
                return false;

            CapturedFrame? frame = picker.SelectionFrame;
            if (frame == null)
            {
                try { frame = ScreenCapture.Capture(selection); }
                catch { frame = null; }
            }
            _lastOnceRegion = selection;
            _lastOnceHostWindow = NativeMethods.RootWindowAt(selection.X + selection.Width / 2, selection.Y + selection.Height / 2);
            if (frame == null)
            {
                StatusChanged?.Invoke("单次 OCR 未能抓取选区画面，请重试。");
                await ShowOnceNoticeAsync(selection, OcrOverlayStyle.FromSettings(_services.Settings), "未能抓取选区画面").ConfigureAwait(false);
                return false;
            }
            return await ExecuteSingleShotAsync(selection, frame, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke("单次 OCR 失败：" + ex.Message);
            return false;
        }
        finally
        {
            if (ReferenceEquals(_onceCts, cts)) _onceCts = null;
            cts.Dispose();
            _onceBusy = false;
            if (!_onceOpen && _onceOverlay == null)
                await RunOnUiAsync(() => { if (!_onceOpen && _onceOverlay == null) ResumeLiveAfterSingleShot(); }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// "再次 OCR": re-captures the last single-shot rectangle (no drag) and runs one OCR+translation.
    /// If the window recorded under that rectangle is gone or minimized the call reports it and
    /// leaves any existing card untouched.
    /// </summary>
    public async Task<bool> RepeatLastRecognitionOnceAsync()
    {
        if (_onceBusy) return false;
        if (_lastOnceRegion is not IntRect region)
        {
            StatusChanged?.Invoke("没有上一次单次 OCR 选区，请先框选一次。");
            return false;
        }
        if (_lastOnceHostWindow != IntPtr.Zero &&
            (!NativeMethods.IsWindow(_lastOnceHostWindow) || !NativeMethods.IsWindowVisible(_lastOnceHostWindow) || NativeMethods.IsIconic(_lastOnceHostWindow)))
        {
            StatusChanged?.Invoke("上一次选区所在的窗口已不存在或已最小化，请重新框选。");
            return false;
        }

        _onceBusy = true;
        bool wasPaused = _singleShotPausedLive;
        CloseOnceOverlayOnly();
        if (!wasPaused) PauseLiveForSingleShot();
        var cts = new CancellationTokenSource();
        _onceCts = cts;
        try
        {
            CapturedFrame frame;
            try { frame = ScreenCapture.Capture(region); }
            catch (Exception ex)
            {
                StatusChanged?.Invoke("单次 OCR 再次识别失败：" + ex.Message);
                await ShowOnceNoticeAsync(region, OcrOverlayStyle.FromSettings(_services.Settings), "再次识别失败，请重试").ConfigureAwait(false);
                return false;
            }
            return await ExecuteSingleShotAsync(region, frame, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (ReferenceEquals(_onceCts, cts)) _onceCts = null;
            cts.Dispose();
            _onceBusy = false;
            if (!_onceOpen && _onceOverlay == null)
                await RunOnUiAsync(() => { if (!_onceOpen && _onceOverlay == null) ResumeLiveAfterSingleShot(); }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Hotkey entry point: closes an open one-shot card; otherwise starts a fresh one-shot selection.
    /// (Use <see cref="RepeatLastRecognitionOnceAsync"/> for a "再次 OCR" button.)
    /// </summary>
    public Task<bool> ToggleSingleShotAsync(Window owner)
    {
        if (IsSingleShotOpen)
        {
            CloseSingleShot();
            return Task.FromResult(true);
        }
        if (_onceBusy) return Task.FromResult(false);
        return SelectAndRecognizeOnceAsync(owner);
    }

    /// <summary>Closes the visible one-shot card and resumes a paused live session (with one forced re-check).</summary>
    public void CloseSingleShot()
    {
        if (!_onceOpen && _onceOverlay == null && !_singleShotPausedLive) return;
        _onceCts?.Cancel();
        bool hadCard = _onceOpen || _onceOverlay != null;
        CloseOnceOverlayOnly();
        bool resumed = ResumeLiveAfterSingleShot();
        if (hadCard && !resumed) StatusChanged?.Invoke("单次 OCR 已关闭。");
    }

    private async Task<bool> ExecuteSingleShotAsync(IntRect region, CapturedFrame frame, CancellationToken ct)
    {
        AppSettings settings = _services.Settings;
        string language = settings.OcrLanguage;
        string projectId = settings.OcrProjectId;
        string sourceLanguage = settings.SourceLanguage;
        string targetLanguage = settings.TargetLanguage;
        OcrOverlayStyle style = OcrOverlayStyle.FromSettings(settings);
        try
        {
            if (!OcrService.CanRecognize(language))
            {
                StatusChanged?.Invoke($"单次 OCR 失败：Windows OCR 没有可用的语言引擎：{language}。请在 Windows 设置中安装该语言的 OCR 功能。");
                await ShowOnceNoticeAsync(region, style, "未安装 OCR 语言：" + language).ConfigureAwait(false);
                return false;
            }

            StatusChanged?.Invoke("单次 OCR：正在识别文字…");
            OcrRecognitionResult recognition = await OcrService.RecognizeBlocksAsync(frame.Image, language).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(recognition.Text))
            {
                StatusChanged?.Invoke("单次 OCR：未识别到文字。");
                await ShowOnceNoticeAsync(region, style, "未识别到文字").ConfigureAwait(false);
                return false;
            }

            List<OcrTextBlock> blocks = EnsureLayoutBlocks(recognition, region);
            OcrTranslationPlan plan = OcrTranslationBatch.Plan(blocks.Select(b => b.Text).ToList());
            StatusChanged?.Invoke($"单次 OCR 识别到 {blocks.Count} 个文字块，正在翻译…");
            string[] uniqueTranslated;
            try
            {
                uniqueTranslated = await _services.Coordinator.TranslateAsync(
                    projectId, sourceLanguage, targetLanguage, plan.UniqueSources.ToArray(), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                StatusChanged?.Invoke("单次 OCR 翻译失败：" + ex.Message + "（可再次 OCR 重试）");
                await ShowOnceNoticeAsync(region, style, "翻译失败，可再次 OCR 重试").ConfigureAwait(false);
                return false;
            }
            ct.ThrowIfCancellationRequested();
            string[] translations = OcrTranslationBatch.Expand(plan, uniqueTranslated);
            string joined = string.Join("\n", translations);

            await RunOnUiAsync(() =>
            {
                CloseOnceOverlayOnly();
                var overlay = new OcrOverlayWindow(style, "inplace");
                _onceOverlay = overlay;
                overlay.Show();
                overlay.UpdateGeometry(region);
                overlay.SetBlocks(blocks, translations);
                _onceOpen = true;
                BeginOnceDismissWatch();
            }).ConfigureAwait(false);

            StatusChanged?.Invoke("单次 OCR 完成 · 点击任意位置、按 Esc 或再次按热键关闭。");
            Recognized?.Invoke(recognition.Text, joined);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke("单次 OCR 失败：" + ex.Message);
            await ShowOnceNoticeAsync(region, style, "识别失败，可再次 OCR 重试").ConfigureAwait(false);
            return false;
        }
    }

    private Task ShowOnceNoticeAsync(IntRect region, OcrOverlayStyle style, string message)
    {
        return RunOnUiAsync(() =>
        {
            CloseOnceOverlayOnly();
            var overlay = new OcrOverlayWindow(style, "inplace");
            _onceOverlay = overlay;
            overlay.Show();
            overlay.UpdateGeometry(region);
            overlay.SetNotice(message);
            _onceOpen = true;
            BeginOnceDismissWatch();
        });
    }

    private void CloseOnceOverlayOnly()
    {
        _onceDismissTimer?.Stop();
        _onceDismissTimer = null;
        _onceMouseArmed = false;
        _onceOpen = false;
        try { _onceOverlay?.Close(); } catch { }
        _onceOverlay = null;
    }

    private void BeginOnceDismissWatch()
    {
        _onceMouseArmed = false;
        _onceDismissTimer?.Stop();
        _onceDismissTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(40) };
        _onceDismissTimer.Tick += OnceDismissTimer_Tick;
        _onceDismissTimer.Start();
    }

    private void OnceDismissTimer_Tick(object? sender, EventArgs e)
    {
        if (!_onceOpen) return;
        bool down = NativeMethods.IsAnyMouseButtonDown() || NativeMethods.IsKeyDown(NativeMethods.VK_ESCAPE);
        if (!_onceMouseArmed)
        {
            // Ignore the mouse-up that ended the drag selection (and a held Esc used to cancel it).
            if (!down) _onceMouseArmed = true;
            return;
        }
        if (down) CloseSingleShot();
    }

    private void PauseLiveForSingleShot()
    {
        if (!_running)
        {
            _singleShotPausedLive = false;
            return;
        }
        _singleShotPausedLive = true;
        _livePaused = true;
        Interlocked.Increment(ref _forceRecheck);
        if (_overlay != null && _overlay.IsVisible) _overlay.Hide();
    }

    private bool ResumeLiveAfterSingleShot()
    {
        if (!_singleShotPausedLive)
        {
            _livePaused = false;
            return false;
        }
        _singleShotPausedLive = false;
        _livePaused = false;
        if (!_running) return false;
        Interlocked.Increment(ref _forceRecheck);
        if (_overlay != null)
        {
            if (!_overlay.IsVisible) _overlay.Show();
            UpdateOverlayGeometry();
        }
        StatusChanged?.Invoke("常驻 OCR 已恢复，将重新识别当前画面。");
        return true;
    }

    private void CloseSingleShotCore(bool resumeLive)
    {
        bool hadCard = _onceOpen || _onceOverlay != null;
        CloseOnceOverlayOnly();
        if (resumeLive)
        {
            bool resumed = ResumeLiveAfterSingleShot();
            if (hadCard && !resumed) StatusChanged?.Invoke("单次 OCR 已关闭。");
        }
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
    /// <summary>Frame grabbed at mouse-up while the picker was still on screen (excluded from capture via WDA).</summary>
    public CapturedFrame? SelectionFrame { get; private set; }
    public bool IsCaptureExcluded { get; private set; }

    public RegionPickerWindow(bool singleShot = false)
    {
        Title = "选择 OCR 区域";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(145, 7, 16, 28));
        Topmost = true;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        var grid = new Grid { Background = Brushes.Transparent };
        _canvas = new Canvas { Background = Brushes.Transparent };
        grid.Children.Add(_canvas);
        _box = new System.Windows.Shapes.Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(94, 234, 212)),
            Fill = new SolidColorBrush(Color.FromArgb(55, 94, 234, 212)),
            StrokeThickness = 2, RadiusX = 4, RadiusY = 4, Visibility = Visibility.Collapsed
        };
        _canvas.Children.Add(_box);
        var hint = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(230, 11, 37, 49)),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(18, 12, 18, 12),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 28, 0, 0), IsHitTestVisible = false
        };
        hint.Child = new TextBlock
        {
            Text = singleShot
                ? "拖动鼠标框选要识别一次的区域    ·    松开确认    ·    Esc / 右键取消"
                : "拖动鼠标框选要实时翻译的区域    ·    松开确认    ·    Esc / 右键取消",
            Foreground = Brushes.White, FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 16
        };
        grid.Children.Add(hint);
        Content = grid;

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            IsCaptureExcluded = NativeMethods.TryExcludeWindowFromCapture(hwnd);
        };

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

    private async void OnMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        e.Handled = true;

        Point endScreen = PointToScreen(e.GetPosition(this));
        int left = (int)Math.Round(Math.Min(_startScreen.X, endScreen.X));
        int top = (int)Math.Round(Math.Min(_startScreen.Y, endScreen.Y));
        int right = (int)Math.Round(Math.Max(_startScreen.X, endScreen.X));
        int bottom = (int)Math.Round(Math.Max(_startScreen.Y, endScreen.Y));
        if (right - left < 8 || bottom - top < 8)
        {
            Selection = null;
            DialogResult = false;
            Close();
            return;
        }

        var rect = new IntRect(left, top, right - left, bottom - top);
        Selection = rect;
        try
        {
            if (IsCaptureExcluded)
            {
                // The picker mask itself is excluded from capture, so the frame grabbed before closing
                // is the real content under the cursor at mouse-up (no post-close re-capture).
                SelectionFrame = ScreenCapture.Capture(rect);
            }
            else
            {
                // WDA_EXCLUDEFROMCAPTURE unsupported (Windows 10 1809-1903): hide the mask, wait for
                // DWM to present a clean frame, capture, then close.
                Hide();
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                NativeMethods.DwmFlush();
                await Task.Delay(45);
                SelectionFrame = ScreenCapture.Capture(rect);
            }
        }
        catch
        {
            SelectionFrame = null;
        }
        try { DialogResult = true; } catch { }
        Close();
    }
}

/// <summary>Draws all in-place card backgrounds first and all texts afterwards (so adjacent cards never hide each other's text).</summary>
public sealed class OcrBlockLayer : FrameworkElement
{
    private readonly OcrOverlayStyle _style;
    private IReadOnlyList<OcrBlockVisual> _visuals = Array.Empty<OcrBlockVisual>();
    private SolidColorBrush? _backgroundBrush;
    private SolidColorBrush? _textBrush;
    private Typeface? _typeface;

    public OcrBlockLayer(OcrOverlayStyle style)
    {
        _style = style;
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    public void SetVisuals(IReadOnlyList<OcrBlockVisual> visuals)
    {
        _visuals = visuals ?? Array.Empty<OcrBlockVisual>();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_visuals.Count == 0) return;
        _backgroundBrush ??= MakeBrush(_style.BackgroundColor);
        _textBrush ??= MakeBrush(_style.TextColor);
        _typeface ??= new Typeface(new FontFamily(string.IsNullOrWhiteSpace(_style.FontFamily) ? OcrOverlayStyle.DefaultFontFamily : _style.FontFamily),
            FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        // Pass 1: every card background.
        foreach (OcrBlockVisual v in _visuals)
        {
            OcrRectD c = v.CardRect;
            if (c.Width <= 0 || c.Height <= 0) continue;
            double radius = Math.Min(4, Math.Min(c.Width, c.Height) / 2);
            dc.DrawRoundedRectangle(_backgroundBrush, null, new Rect(c.X, c.Y, c.Width, c.Height), radius, radius);
        }

        // Pass 2: every text, clipped to its own card.
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (double.IsNaN(pixelsPerDip) || pixelsPerDip <= 0) pixelsPerDip = 1.0;
        foreach (OcrBlockVisual v in _visuals)
        {
            if (string.IsNullOrEmpty(v.Text)) continue;
            OcrRectD c = v.CardRect;
            OcrRectD t = v.TextRect;
            if (c.Width <= 0 || c.Height <= 0 || t.Width <= 0 || t.Height <= 0) continue;
            var formatted = new FormattedText(v.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, _typeface,
                Math.Max(1, v.FontSizeDip), _textBrush, pixelsPerDip) { MaxTextWidth = Math.Max(1, t.Width) };
            dc.PushClip(new RectangleGeometry(new Rect(c.X, c.Y, c.Width, c.Height)));
            dc.DrawText(formatted, new Point(t.X, t.Y));
            dc.Pop();
        }
    }

    private static SolidColorBrush MakeBrush(OcrArgb color)
    {
        var brush = new SolidColorBrush(Color.FromArgb(color.A, color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }
}

public sealed class OcrOverlayWindow : Window
{
    private readonly string _mode;
    private readonly OcrOverlayStyle _style;
    private readonly Canvas _root;
    private readonly Border _frame;
    private readonly Border _caption;
    private readonly TextBlock _captionText;
    private readonly OcrBlockLayer _blockLayer;
    private IntRect _region;
    private List<OcrTextBlock> _blocks = new();
    private IReadOnlyList<string> _translations = Array.Empty<string>();
    private string? _notice;
    private bool _layoutDirty = true;
    private double _layoutScale = double.NaN;
    private int _layoutRegionWidth, _layoutRegionHeight;

    /// <summary>True when WDA_EXCLUDEFROMCAPTURE is active for this window (no self-capture, no flicker).</summary>
    public bool IsCaptureExcluded { get; private set; }

    /// <summary>Kept for callers built against v0.11: fractional font size, classic bubble mode.</summary>
    public OcrOverlayWindow(double fontSize) : this(new OcrOverlayStyle { FontSize = fontSize }, "bubble") { }

    public OcrOverlayWindow(OcrOverlayStyle style, string displayMode)
    {
        _style = style ?? new OcrOverlayStyle();
        _mode = string.Equals(displayMode, "inplace", StringComparison.OrdinalIgnoreCase) ? "inplace" : "bubble";

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        Focusable = false;
        Width = 24;
        Height = 24;
        Left = -10000;
        Top = -10000;

        _root = new Canvas { Background = Brushes.Transparent };
        _frame = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(94, 234, 212)),
            BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(6), Background = Brushes.Transparent,
            IsHitTestVisible = false
        };
        _captionText = new TextBlock
        {
            Text = "正在等待文字变化…",
            Foreground = MakeBrush(_style.TextColor),
            FontFamily = new FontFamily(string.IsNullOrWhiteSpace(_style.FontFamily) ? OcrOverlayStyle.DefaultFontFamily : _style.FontFamily),
            FontSize = _style.FontSize,
            TextWrapping = TextWrapping.Wrap
        };
        _caption = new Border
        {
            Background = MakeBrush(_style.BackgroundColor),
            BorderBrush = new SolidColorBrush(Color.FromArgb(180, 94, 234, 212)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8),
            Child = _captionText, IsHitTestVisible = false
        };
        _blockLayer = new OcrBlockLayer(_style) { Visibility = Visibility.Collapsed };
        _root.Children.Add(_frame);
        _root.Children.Add(_caption);
        _root.Children.Add(_blockLayer);
        Content = _root;

        if (_mode == "inplace")
        {
            _frame.Visibility = Visibility.Collapsed;
            _caption.Visibility = Visibility.Collapsed;
            _blockLayer.Visibility = Visibility.Visible;
        }

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            long style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            style |= NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(style));
            IsCaptureExcluded = NativeMethods.TryExcludeWindowFromCapture(hwnd);
        };
    }

    private static SolidColorBrush MakeBrush(OcrArgb color)
    {
        var brush = new SolidColorBrush(Color.FromArgb(color.A, color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }

    public void SetStatus(string text)
    {
        if (_mode != "bubble") return;
        _captionText.Text = text;
        ApplyGeometry();
    }

    public void SetTranslation(string text)
    {
        if (_mode != "bubble") return;
        _captionText.Text = text;
        ApplyGeometry();
    }

    /// <summary>Replaces the in-place cards with per-line translations. Pass the blocks in frame/region pixel space.</summary>
    public void SetBlocks(IReadOnlyList<OcrTextBlock> blocks, IReadOnlyList<string> translations)
    {
        if (_mode != "inplace") return;
        _notice = null;
        _blocks = blocks?.ToList() ?? new List<OcrTextBlock>();
        _translations = translations ?? Array.Empty<string>();
        _layoutDirty = true;
        ApplyGeometry();
    }

    /// <summary>Hides every card (empty OCR result / recognition failure) without showing stale text.</summary>
    public void ClearBlocks()
    {
        if (_mode != "inplace") return;
        _notice = null;
        _blocks = new List<OcrTextBlock>();
        _translations = Array.Empty<string>();
        _layoutDirty = true;
        ApplyGeometry();
    }

    /// <summary>Shows a centered one-line notice (one-shot empty result / error) instead of cards.</summary>
    public void SetNotice(string text)
    {
        if (_mode != "inplace") return;
        _blocks = new List<OcrTextBlock>();
        _translations = Array.Empty<string>();
        _notice = text ?? "";
        _layoutDirty = true;
        ApplyGeometry();
    }

    public void UpdateGeometry(IntRect region)
    {
        bool sizeChanged = _region.Width > 0 && _region.Height > 0 &&
                           (region.Width != _region.Width || region.Height != _region.Height);
        _region = region;
        if (sizeChanged && _mode == "inplace")
        {
            // Old frame-relative rectangles no longer match a resized selection; never draw them at stale positions.
            _blocks = new List<OcrTextBlock>();
            _translations = Array.Empty<string>();
            _notice = null;
            _layoutDirty = true;
        }
        ApplyGeometry();
    }

    private void ApplyGeometry()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || _region.Width <= 0 || _region.Height <= 0) return;
        // Use the target monitor's DPI (not the overlay's current monitor) so the first frame at a
        // new selection is laid out in the right DIP scale, including negative-coordinate monitors.
        double scale = NativeMethods.DpiScaleForRect(_region);
        if (double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0) scale = 1.0;
        if (_mode == "inplace") ApplyInplaceGeometry(hwnd, scale);
        else ApplyBubbleGeometry(hwnd, scale);
    }

    private void ApplyBubbleGeometry(IntPtr hwnd, double scale)
    {
        double frameWidthDip = _region.Width / scale;
        _frame.Width = frameWidthDip;
        _frame.Height = _region.Height / scale;
        _caption.Width = Math.Max(frameWidthDip, 280);
        _caption.Measure(new Size(_caption.Width, double.PositiveInfinity));
        double captionHeightDip = Math.Max(_caption.DesiredSize.Height, _captionText.FontSize + 22);
        const double gapDip = 6;
        // Keep the bubble on the same monitor/work area: flip above the selection near the bottom edge
        // and shift horizontally when a short selection's minimum-width caption would leave the screen.
        OverlayWindowPlacement placement = OverlayLayout.Compute(_region, scale, captionHeightDip, gapDip, NativeMethods.WorkAreaFor(_region));
        _root.Width = placement.RootWidthDip;
        _root.Height = placement.RootHeightDip;
        Canvas.SetLeft(_frame, placement.FrameLeftDip);
        Canvas.SetTop(_frame, placement.FrameTopDip);
        Canvas.SetLeft(_caption, 0);
        Canvas.SetTop(_caption, placement.CaptionTopDip);
        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, placement.WindowX, placement.WindowY, placement.WindowWidth, placement.WindowHeight,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    private void ApplyInplaceGeometry(IntPtr hwnd, double scale)
    {
        double regionW = _region.Width / scale;
        double regionH = _region.Height / scale;
        _root.Width = regionW;
        _root.Height = regionH;
        _blockLayer.Width = regionW;
        _blockLayer.Height = regionH;
        Canvas.SetLeft(_blockLayer, 0);
        Canvas.SetTop(_blockLayer, 0);

        // The 100 ms follow timer calls UpdateGeometry repeatedly; only re-run font fitting when the
        // content, region size or DPI actually changed (moves alone keep the same DIP-relative cards).
        if (_layoutDirty || _layoutScale != scale || _layoutRegionWidth != _region.Width || _layoutRegionHeight != _region.Height)
        {
            IReadOnlyList<OcrBlockVisual> visuals = _notice != null
                ? BuildNotice(_notice, regionW, regionH)
                : OcrBlockLayout.Compute(_blocks, _translations, _region.Width, _region.Height, _style, scale);
            _blockLayer.SetVisuals(visuals);
            _layoutDirty = false;
            _layoutScale = scale;
            _layoutRegionWidth = _region.Width;
            _layoutRegionHeight = _region.Height;
        }

        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, _region.X, _region.Y, _region.Width, _region.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    private IReadOnlyList<OcrBlockVisual> BuildNotice(string text, double regionW, double regionH)
    {
        double fontSize = Math.Clamp(_style.FontSize, 14, 22);
        OcrSize measured = WpfTextMeasure.Measure(text, fontSize, Math.Max(40, regionW - 24), _style.FontFamily);
        double cardW = Math.Min(Math.Max(48, regionW - 8), Math.Max(48, measured.Width + 24));
        double cardH = Math.Min(Math.Max(24, regionH - 8), Math.Max(24, measured.Height + 16));
        double x = Math.Max(0, (regionW - cardW) / 2);
        double y = Math.Max(0, (regionH - cardH) / 2);
        var card = new OcrRectD(x, y, Math.Max(1, cardW), Math.Max(1, cardH));
        var textRect = new OcrRectD(x + 12, y + 8, Math.Max(1, cardW - 24), Math.Max(1, cardH - 16));
        return new[] { new OcrBlockVisual(-1, text, card, card, textRect, fontSize, false) };
    }
}
