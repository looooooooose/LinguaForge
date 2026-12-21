namespace LinguaForge.Tests;

public sealed class OcrLogicTests
{
    [Fact]
    public void Normalize_CollapsesCjkSpaces_ButKeepsLineBreaksAndLatinWords()
    {
        Assert.Equal("こんにちは世界\nHello world", OcrService.Normalize(" こんにちは 世界 \r\n Hello  world "));
        Assert.Equal("一行\n二行", OcrService.Normalize("一行\n二行"));
        Assert.Equal("こんにちは、世界!セーブ、してください。", OcrService.Normalize("こんにちは 、 世界 ! セーブ 、 してください 。"));
        Assert.Equal("（例）「テスト」", OcrService.Normalize("（ 例 ） 「 テスト 」"));
        Assert.Equal("", OcrService.Normalize("  \n "));
    }

    [Fact]
    public void Signature_IsStableForSamePixels_AndDetectsAChangedArea()
    {
        const int width = 64, height = 32, stride = width * 4;
        byte[] black = new byte[stride * height];
        byte[] brighter = (byte[])black.Clone();
        for (int y = 0; y < height / 2; y++)
        for (int x = 0; x < width / 2; x++)
        {
            int p = y * stride + x * 4;
            brighter[p] = brighter[p + 1] = brighter[p + 2] = 255;
        }

        var a = ScreenCapture.BuildSignature(black, width, height, stride);
        var b = ScreenCapture.BuildSignature(black, width, height, stride);
        var changed = ScreenCapture.BuildSignature(brighter, width, height, stride);
        Assert.Equal(32 * 16, a.Length);
        Assert.Equal(0, ScreenCapture.Difference(a, b));
        Assert.True(ScreenCapture.Difference(a, changed) > 0.1);
        Assert.Equal(1.0, ScreenCapture.Difference(a, Array.Empty<double>()));
    }

    [Fact]
    public void WorkAreaForScreenPoint_ReturnsUsableMonitorBounds()
    {
        var area = NativeMethods.WorkAreaFor(new IntRect(10, 10, 100, 100));
        Assert.NotNull(area);
        Assert.True(area!.Value.Width >= 640);
        Assert.True(area.Value.Height >= 480);
        Assert.True(area.Value.Right > 10 && area.Value.Bottom > 10);
    }

    [Fact]
    public void OverlayLayout_FlipsAboveNearBottom_AndRespectsGap()
    {
        var work = new RectD(0, 0, 1920, 1080);
        var normal = OverlayLayout.Compute(new IntRect(300, 676, 450, 89), 1, 52, 6, work);
        Assert.False(normal.CaptionAbove);
        Assert.Equal(676, normal.WindowY);
        Assert.Equal(0, normal.FrameTopDip);
        Assert.Equal(89 + 6, normal.CaptionTopDip);
        Assert.Equal(147, normal.WindowHeight);

        // 942 + 103 + 6 + 52 = 1103 exceeds the work area: put the whole bubble above y=942.
        var flipped = OverlayLayout.Compute(new IntRect(300, 942, 450, 103), 1, 52, 6, work);
        Assert.True(flipped.CaptionAbove);
        Assert.Equal(884, flipped.WindowY);
        Assert.Equal(58, flipped.FrameTopDip);
        Assert.Equal(0, flipped.CaptionTopDip);
        Assert.Equal(161, flipped.WindowHeight);

        // Not enough room above either: stay below rather than cover the selected original text.
        var fallback = OverlayLayout.Compute(new IntRect(300, 30, 450, 100), 1, 52, 6, new RectD(0, 0, 1920, 180));
        Assert.False(fallback.CaptionAbove);
        Assert.Equal(30, fallback.WindowY);
    }

    [Fact]
    public void OverlayLayout_ClampsShortCaptionsToWorkArea_AndHandlesSecondaryMonitors()
    {
        var primary = new RectD(0, 0, 1920, 1080);
        var onRight = OverlayLayout.Compute(new IntRect(1800, 500, 100, 50), 1, 50, 6, primary);
        Assert.Equal(1640, onRight.WindowX);
        Assert.Equal(160, onRight.FrameLeftDip);
        Assert.Equal(280, onRight.WindowWidth);

        // A monitor to the left has negative coordinates; normal placement must remain local to it.
        var leftMonitor = new RectD(-1920, 0, 0, 1080);
        var onLeft = OverlayLayout.Compute(new IntRect(-1500, 500, 300, 80), 1, 50, 6, leftMonitor);
        Assert.Equal(-1500, onLeft.WindowX);
        Assert.Equal(0, onLeft.FrameLeftDip);
        Assert.False(onLeft.CaptionAbove);

        var rightMonitor = new RectD(1920, 0, 3840, 1080);
        var flipRight = OverlayLayout.Compute(new IntRect(2000, 1000, 300, 60), 1, 50, 6, rightMonitor);
        Assert.True(flipRight.CaptionAbove);
        Assert.Equal(944, flipRight.WindowY);
        Assert.Equal(2000, flipRight.WindowX);
    }

    [Fact]
    public void OverlayLayout_ScalesByDpi_WithoutDriftingFromRegion()
    {
        var placement = OverlayLayout.Compute(new IntRect(600, 400, 450, 120), 1.5, 40, 6, new RectD(0, 0, 2880, 1620));
        Assert.False(placement.CaptionAbove);
        Assert.Equal(600, placement.WindowX);
        Assert.Equal(400, placement.WindowY);
        Assert.Equal(450, placement.WindowWidth); // 300 DIP * 1.5
        Assert.Equal(120 + 9 + 60, placement.WindowHeight); // gap & caption rounded to device pixels
        Assert.Equal(300, placement.RootWidthDip, 4);
        Assert.Equal(0, placement.FrameLeftDip);
        Assert.Equal(120 / 1.5 + 6, placement.CaptionTopDip, 4);
    }
}
