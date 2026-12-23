using System.Windows;

namespace RavenHud;

internal static class OverlayPositioner
{
    internal const double DefaultScreenMarginDip = 24;

    internal static Size ComputeAvailableDipSize(Rect physicalBounds, double scaleX, double scaleY, double margin = DefaultScreenMarginDip)
    {
        double safeScaleX = scaleX > 0 ? scaleX : 1.0;
        double safeScaleY = scaleY > 0 ? scaleY : 1.0;
        double dipWidth = physicalBounds.Width / safeScaleX;
        double dipHeight = physicalBounds.Height / safeScaleY;
        return new Size(Math.Max(100, dipWidth - 2 * margin), Math.Max(100, dipHeight - 2 * margin));
    }

    internal static bool IsRelativePositionValid(bool useCustomPosition, double relX, double relY) =>
        useCustomPosition
        && double.IsFinite(relX)
        && double.IsFinite(relY)
        && relX >= 0.0 && relX <= 1.0
        && relY >= 0.0 && relY <= 1.0;

    internal static Point ComputeRelativePosition(
        Rect physicalBounds,
        Size panelDipSize,
        double scaleX,
        double scaleY,
        Point physicalTopLeft)
    {
        double safeScaleX = scaleX > 0 ? scaleX : 1.0;
        double safeScaleY = scaleY > 0 ? scaleY : 1.0;
        double panelPhysW = panelDipSize.Width * safeScaleX;
        double panelPhysH = panelDipSize.Height * safeScaleY;
        double freeW = physicalBounds.Width - panelPhysW;
        double freeH = physicalBounds.Height - panelPhysH;
        double relX = freeW > 1.0 ? Math.Clamp((physicalTopLeft.X - physicalBounds.Left) / freeW, 0.0, 1.0) : 0.0;
        double relY = freeH > 1.0 ? Math.Clamp((physicalTopLeft.Y - physicalBounds.Top) / freeH, 0.0, 1.0) : 0.0;
        return new Point(relX, relY);
    }

    internal static bool IsCustomPositionInBounds(Rect physicalBounds, bool useCustomPosition, double customX, double customY) =>
        useCustomPosition
        && double.IsFinite(customX)
        && double.IsFinite(customY)
        && customX >= physicalBounds.Left - 80
        && customX < physicalBounds.Right - 40
        && customY >= physicalBounds.Top - 40
        && customY < physicalBounds.Bottom - 40;

    internal static Point ComputePhysicalPosition(
        Rect physicalBounds,
        Size panelDipSize,
        double scaleX,
        double scaleY,
        int gridPosition,
        bool useCustomPosition,
        double customX,
        double customY,
        double margin = DefaultScreenMarginDip,
        double relX = -1,
        double relY = -1)
    {
        double safeScaleX = scaleX > 0 ? scaleX : 1.0;
        double safeScaleY = scaleY > 0 ? scaleY : 1.0;

        if (IsRelativePositionValid(useCustomPosition, relX, relY))
        {
            double panelPhysW = panelDipSize.Width * safeScaleX;
            double panelPhysH = panelDipSize.Height * safeScaleY;
            double freeW = Math.Max(0, physicalBounds.Width - panelPhysW);
            double freeH = Math.Max(0, physicalBounds.Height - panelPhysH);
            return new Point(physicalBounds.Left + freeW * relX, physicalBounds.Top + freeH * relY);
        }

        if (IsCustomPositionInBounds(physicalBounds, useCustomPosition, customX, customY))
        {
            double panelPhysW = panelDipSize.Width * safeScaleX;
            double panelPhysH = panelDipSize.Height * safeScaleY;
            double clampedX = Math.Clamp(customX, physicalBounds.Left, Math.Max(physicalBounds.Left, physicalBounds.Right - panelPhysW));
            double clampedY = Math.Clamp(customY, physicalBounds.Top, Math.Max(physicalBounds.Top, physicalBounds.Bottom - panelPhysH));
            return new Point(clampedX, clampedY);
        }

        Size available = ComputeAvailableDipSize(physicalBounds, safeScaleX, safeScaleY, margin);
        int clampedPos = Math.Clamp(gridPosition, 0, 8);
        double dipX = margin + Math.Max(0, available.Width - panelDipSize.Width) * (clampedPos % 3) / 2.0;
        double dipY = margin + Math.Max(0, available.Height - panelDipSize.Height) * (clampedPos / 3) / 2.0;
        return new Point(physicalBounds.Left + dipX * safeScaleX, physicalBounds.Top + dipY * safeScaleY);
    }

    internal static Rect ComputeImageFitBounds(Rect containerBounds, double imageWidth, double imageHeight)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || containerBounds.Width <= 0 || containerBounds.Height <= 0)
            return containerBounds;

        double fit = Math.Min(containerBounds.Width / imageWidth, containerBounds.Height / imageHeight);
        double width = imageWidth * fit;
        double height = imageHeight * fit;
        return new Rect(
            containerBounds.X + (containerBounds.Width - width) / 2.0,
            containerBounds.Y + (containerBounds.Height - height) / 2.0,
            width,
            height);
    }

    internal static double ComputePreviewMargin(Rect bounds) =>
        Math.Min(20, Math.Min(bounds.Width, bounds.Height) * 0.07);

    internal static Size ComputePreviewAvailableSize(Rect bounds, double margin) =>
        new(Math.Max(0, bounds.Width - 2 * margin), Math.Max(0, bounds.Height - 2 * margin));

    internal static double ComputePreviewMinimapCap(Size available) =>
        Math.Max(150, Math.Min(available.Width * 0.48, available.Height * 0.72));

    internal static Point ComputePreviewOrigin(
        Rect bounds,
        double margin,
        Size available,
        Size panelSize,
        int gridPosition,
        bool clampNonNegative = false)
    {
        int clampedPos = Math.Clamp(gridPosition, 0, 8);
        double dx = available.Width - panelSize.Width;
        double dy = available.Height - panelSize.Height;
        if (clampNonNegative)
        {
            dx = Math.Max(0, dx);
            dy = Math.Max(0, dy);
        }

        return new Point(
            bounds.X + margin + dx * (clampedPos % 3) / 2.0,
            bounds.Y + margin + dy * (clampedPos / 3) / 2.0);
    }
}
