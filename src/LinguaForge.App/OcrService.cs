using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace LinguaForge;

/// <summary>Thin wrapper over the built-in Windows OCR engine (fully local, no network).</summary>
public static class OcrService
{
    public static IReadOnlyList<string> AvailableLanguageTags
    {
        get
        {
            try { return OcrEngine.AvailableRecognizerLanguages.Select(x => x.LanguageTag).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(); }
            catch { return Array.Empty<string>(); }
        }
    }

    public static bool CanRecognize(string languageTag)
    {
        try { return OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language(languageTag)) != null; }
        catch { return false; }
    }

    public static async Task<string> RecognizeAsync(BitmapSource image, string languageTag)
        => (await RecognizeBlocksAsync(image, languageTag).ConfigureAwait(false)).Text;

    /// <summary>
    /// Runs Windows OCR once and keeps every recognized line as structured text plus its
    /// bounding box in physical pixels of <paramref name="image"/> (frame-local coordinates).
    /// <see cref="OcrRecognitionResult.Text"/> is normalized exactly like the legacy string API.
    /// </summary>
    public static async Task<OcrRecognitionResult> RecognizeBlocksAsync(BitmapSource image, string languageTag)
    {
        ArgumentNullException.ThrowIfNull(image);
        OcrEngine engine = OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language(languageTag))
                           ?? throw new InvalidOperationException($"Windows OCR 没有可用的语言引擎：{languageTag}。请在 Windows 设置中安装该语言的 OCR 功能。");
        using var ms = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(ms);
        byte[] png = ms.ToArray();

        using var ras = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(png);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        ras.Seek(0);
        Windows.Graphics.Imaging.BitmapDecoder decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(ras);
        using Windows.Graphics.Imaging.SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
        OcrResult result = await engine.RecognizeAsync(bitmap);

        var lines = new List<OcrRawLine>();
        foreach (OcrLine line in result.Lines)
        {
            var words = new List<OcrRawWord>();
            foreach (OcrWord word in line.Words)
            {
                Windows.Foundation.Rect r = word.BoundingRect;
                if (double.IsNaN(r.X) || double.IsNaN(r.Y) || double.IsNaN(r.Width) || double.IsNaN(r.Height)) continue;
                if (r.Width <= 0 || r.Height <= 0) continue;
                // Outward rounding keeps every glyph pixel inside the line box.
                int left = (int)Math.Floor(r.X);
                int top = (int)Math.Floor(r.Y);
                int right = (int)Math.Ceiling(r.X + r.Width);
                int bottom = (int)Math.Ceiling(r.Y + r.Height);
                words.Add(new OcrRawWord(word.Text ?? "", new IntRect(left, top, right - left, bottom - top)));
            }
            lines.Add(new OcrRawLine(line.Text ?? "", words));
        }
        return OcrResultBuilder.Build(lines, result.Text, image.PixelWidth, image.PixelHeight);
    }

    /// <summary>Collapse OCR's inserted spaces between CJK glyphs while keeping real line breaks.</summary>
    public static string Normalize(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string unified = text.Replace("\r\n", "\n").Replace('\r', '\n');
        unified = Regex.Replace(unified, @"[ \t]+", " ");
        // OCR often inserts spaces around CJK punctuation; attach it before collapsing inter-character spaces.
        unified = Regex.Replace(unified, @"[ \t]+(?=[、。，．！？：；!?;:）］｝」』】〕〉》])", "");
        unified = Regex.Replace(unified, @"(?<=[、。，．！？：；!?（［｛「『【〔〈《(）］｝」』】〕〉》])[ \t]+", "");
        unified = Regex.Replace(unified, @"(?<=[\u3040-\u30ff\u3400-\u9fff\uff66-\uff9f])[ \t]+(?=[\u3040-\u30ff\u3400-\u9fff\uff66-\uff9f])", "");
        return string.Join("\n", unified.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0));
    }
}

public sealed class CapturedFrame
{
    public required BitmapSource Image { get; init; }
    public required byte[] BgraPixels { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Stride { get; init; }
    public required double[] Signature { get; init; }
}

/// <summary>GDI screen capture for an OCR selection. This works for ordinary windowed and borderless games.</summary>
public static class ScreenCapture
{
    private const int GridWidth = 32;
    private const int GridHeight = 16;

    public static CapturedFrame Capture(IntRect rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0) throw new ArgumentOutOfRangeException(nameof(rect));
        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) throw new Win32Exception("无法获取屏幕设备上下文。");
        IntPtr memoryDc = IntPtr.Zero, bitmap = IntPtr.Zero, oldObject = IntPtr.Zero;
        try
        {
            memoryDc = NativeMethods.CreateCompatibleDC(screenDc);
            bitmap = NativeMethods.CreateCompatibleBitmap(screenDc, rect.Width, rect.Height);
            if (memoryDc == IntPtr.Zero || bitmap == IntPtr.Zero) throw new Win32Exception("无法创建截屏缓冲区。");
            oldObject = NativeMethods.SelectObject(memoryDc, bitmap);
            if (!NativeMethods.BitBlt(memoryDc, 0, 0, rect.Width, rect.Height, screenDc, rect.X, rect.Y, NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "BitBlt 截屏失败。");
            var hBitmapSource = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            int stride = rect.Width * 4;
            byte[] pixels = new byte[stride * rect.Height];
            hBitmapSource.CopyPixels(pixels, stride, 0);
            BitmapSource frozen = BitmapSource.Create(rect.Width, rect.Height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            frozen.Freeze();
            return new CapturedFrame
            {
                Image = frozen,
                BgraPixels = pixels,
                Width = rect.Width,
                Height = rect.Height,
                Stride = stride,
                Signature = BuildSignature(pixels, rect.Width, rect.Height, stride)
            };
        }
        finally
        {
            if (oldObject != IntPtr.Zero && memoryDc != IntPtr.Zero) NativeMethods.SelectObject(memoryDc, oldObject);
            if (bitmap != IntPtr.Zero) NativeMethods.DeleteObject(bitmap);
            if (memoryDc != IntPtr.Zero) NativeMethods.DeleteDC(memoryDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public static double[] BuildSignature(byte[] bgra, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0) return Array.Empty<double>();
        var signature = new double[GridWidth * GridHeight];
        for (int gy = 0; gy < GridHeight; gy++)
        {
            int y0 = gy * height / GridHeight;
            int y1 = Math.Max(y0 + 1, (gy + 1) * height / GridHeight);
            y1 = Math.Min(y1, height);
            for (int gx = 0; gx < GridWidth; gx++)
            {
                int x0 = gx * width / GridWidth;
                int x1 = Math.Max(x0 + 1, (gx + 1) * width / GridWidth);
                x1 = Math.Min(x1, width);
                double sum = 0;
                int count = 0;
                for (int y = y0; y < y1; y++)
                {
                    int row = y * stride;
                    for (int x = x0; x < x1; x++)
                    {
                        int p = row + x * 4;
                        double luminance = (0.114 * bgra[p] + 0.587 * bgra[p + 1] + 0.299 * bgra[p + 2]) / 255.0;
                        sum += luminance;
                        count++;
                    }
                }
                signature[gy * GridWidth + gx] = count > 0 ? sum / count : 0;
            }
        }
        return signature;
    }

    /// <summary>Mean absolute luminance difference in the 0..1 range.</summary>
    public static double Difference(double[] a, double[] b)
    {
        if (a.Length == 0 || a.Length != b.Length) return 1.0;
        double sum = 0;
        for (int i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return sum / a.Length;
    }
}
