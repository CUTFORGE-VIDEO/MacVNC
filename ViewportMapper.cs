using System;
using MacVNC.Platform;

namespace MacVNC;

public readonly record struct ViewportRect(
    double X,
    double Y,
    double Width,
    double Height,
    double EffectivePhysicalScaleX,
    double EffectivePhysicalScaleY,
    double MaxPanX,
    double MaxPanY);

/// <summary>
/// Computes exact DPI-aware destination rectangles and inverse mouse coordinate mappings
/// between any Windows 11 display (e.g., 4K @ 150% DPI) and any macOS framebuffer resolution.
/// </summary>
public static class ViewportMapper
{
    public static ViewportRect ComputeLayout(
        double viewportDipW,
        double viewportDipH,
        int fbWidth,
        int fbHeight,
        double dpiScaleX,
        double dpiScaleY,
        DisplayScalingMode mode,
        double zoom,
        ref double panX,
        ref double panY)
    {
        if (viewportDipW <= 0 || viewportDipH <= 0 || fbWidth <= 0 || fbHeight <= 0)
        {
            panX = 0;
            panY = 0;
            return new ViewportRect(0, 0, 0, 0, 1, 1, 0, 0);
        }

        dpiScaleX = Math.Max(0.5, dpiScaleX);
        dpiScaleY = Math.Max(0.5, dpiScaleY);
        zoom = Math.Clamp(zoom, 0.25, 4.0);

        double destW, destH, destX, destY;
        double maxPanX = 0, maxPanY = 0;

        switch (mode)
        {
            case DisplayScalingMode.Native1To1:
                // 1 Mac pixel = 1 physical Win11 pixel at zoom = 1.0
                destW = (fbWidth / dpiScaleX) * zoom;
                destH = (fbHeight / dpiScaleY) * zoom;

                if (destW <= viewportDipW)
                {
                    destX = Math.Floor((viewportDipW - destW) * 0.5);
                    panX = 0;
                }
                else
                {
                    maxPanX = destW - viewportDipW;
                    panX = Math.Clamp(panX, 0, maxPanX);
                    destX = -panX;
                }

                if (destH <= viewportDipH)
                {
                    destY = Math.Floor((viewportDipH - destH) * 0.5);
                    panY = 0;
                }
                else
                {
                    maxPanY = destH - viewportDipH;
                    panY = Math.Clamp(panY, 0, maxPanY);
                    destY = -panY;
                }
                break;

            case DisplayScalingMode.Fill:
                destX = 0;
                destY = 0;
                destW = viewportDipW;
                destH = viewportDipH;
                panX = 0;
                panY = 0;
                break;

            case DisplayScalingMode.Fit:
            default:
                double scale = Math.Min(viewportDipW / fbWidth, viewportDipH / fbHeight);
                destW = fbWidth * scale;
                destH = fbHeight * scale;
                destX = (viewportDipW - destW) * 0.5;
                destY = (viewportDipH - destH) * 0.5;
                panX = 0;
                panY = 0;
                break;
        }

        double effScaleX = (destW * dpiScaleX) / fbWidth;
        double effScaleY = (destH * dpiScaleY) / fbHeight;

        return new ViewportRect(destX, destY, destW, destH, effScaleX, effScaleY, maxPanX, maxPanY);
    }

    public static (int FbX, int FbY) MapToFramebuffer(
        double mouseDipX,
        double mouseDipY,
        ViewportRect rect,
        int fbWidth,
        int fbHeight)
    {
        if (rect.Width <= 0 || rect.Height <= 0 || fbWidth <= 0 || fbHeight <= 0)
            return (0, 0);

        double normX = (mouseDipX - rect.X) / rect.Width;
        double normY = (mouseDipY - rect.Y) / rect.Height;

        int fbX = Math.Clamp((int)Math.Floor(normX * fbWidth), 0, fbWidth - 1);
        int fbY = Math.Clamp((int)Math.Floor(normY * fbHeight), 0, fbHeight - 1);
        return (fbX, fbY);
    }
}
