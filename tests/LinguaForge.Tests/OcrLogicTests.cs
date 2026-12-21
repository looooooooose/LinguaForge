namespace LinguaForge.Tests;

public sealed class OcrLogicTests
{
    [Fact]
    public void Normalize_CollapsesCjkSpaces_ButKeepsLineBreaksAndLatinWords()
    {
        Assert.Equal("こんにちは世界\nHello world", OcrService.Normalize(" こんにちは 世界 \r\n Hello  world "));
        Assert.Equal("一行\n二行", OcrService.Normalize("一行\n二行"));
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
}
