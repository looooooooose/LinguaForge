namespace LinguaForge;

/// <summary>
/// Physical-pixel window placement plus WPF device-independent canvas positions for the OCR overlay.
/// Pure geometry, so edge cases can be unit tested without creating a window.
/// </summary>
public readonly record struct OverlayWindowPlacement(
    int WindowX, int WindowY, int WindowWidth, int WindowHeight,
    double FrameLeftDip, double FrameTopDip, double CaptionTopDip,
    double RootWidthDip, double RootHeightDip, bool CaptionAbove);

public static class OverlayLayout
{
    public static OverlayWindowPlacement Compute(IntRect region, double dpiScale, double captionHeightDip,
        double gapDip, RectD? workArea)
    {
        if (region.Width <= 0 || region.Height <= 0) throw new ArgumentOutOfRangeException(nameof(region));
        if (dpiScale <= 0) dpiScale = 1.0;
        double frameWidthDip = region.Width / dpiScale;
        double frameHeightDip = region.Height / dpiScale;
        double captionWidthDip = Math.Max(frameWidthDip, 280);
        int gapPx = (int)Math.Ceiling(gapDip * dpiScale);
        int captionHeightPx = (int)Math.Ceiling(captionHeightDip * dpiScale);
        int windowWidthPx = (int)Math.Ceiling(Math.Max(frameWidthDip, captionWidthDip) * dpiScale);
        int windowHeightPx = region.Height + gapPx + captionHeightPx;
        int windowX = region.X;
        int windowY = region.Y;
        bool captionAbove = false;

        if (workArea is RectD work)
        {
            if (windowY + windowHeightPx > work.Bottom && region.Y - captionHeightPx - gapPx >= work.Top)
            {
                captionAbove = true;
                windowY = region.Y - captionHeightPx - gapPx;
            }
            if (windowX + windowWidthPx > work.Right) windowX = Math.Max(work.Left, work.Right - windowWidthPx);
            if (windowX < work.Left) windowX = work.Left;
        }

        return new OverlayWindowPlacement(
            windowX, windowY, windowWidthPx, windowHeightPx,
            (region.X - windowX) / dpiScale,
            captionAbove ? captionHeightDip + gapDip : 0,
            captionAbove ? 0 : frameHeightDip + gapDip,
            windowWidthPx / dpiScale, windowHeightPx / dpiScale, captionAbove);
    }
}
