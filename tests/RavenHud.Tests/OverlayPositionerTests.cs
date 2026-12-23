using System.Windows;
using Xunit;

namespace RavenHud.Tests;

public class OverlayPositionerTests
{
    [Fact]
    public void ComputePhysicalPosition_GridPositions3x3_RespectsDpiAndMargins()
    {
        Rect bounds = new(0, 0, 2560, 1440);
        Size panelDip = new(300, 120);
        double scale = 1.25; // 125% DPI -> 2048x1152 DIP, margin=24 -> available 2000x1104

        Point topLeft = OverlayPositioner.ComputePhysicalPosition(bounds, panelDip, scale, scale, 0, false, -1, -1);
        Point center = OverlayPositioner.ComputePhysicalPosition(bounds, panelDip, scale, scale, 4, false, -1, -1);
        Point bottomRight = OverlayPositioner.ComputePhysicalPosition(bounds, panelDip, scale, scale, 8, false, -1, -1);

        Assert.Equal(24 * scale, topLeft.X, precision: 3);
        Assert.Equal(24 * scale, topLeft.Y, precision: 3);

        double expectedCenterX = (24 + (2000 - 300) / 2.0) * scale;
        double expectedCenterY = (24 + (1104 - 120) / 2.0) * scale;
        Assert.Equal(expectedCenterX, center.X, precision: 3);
        Assert.Equal(expectedCenterY, center.Y, precision: 3);

        double expectedRightX = 2560 - 24 * scale - 300 * scale;
        double expectedBottomY = 1440 - 24 * scale - 120 * scale;
        Assert.Equal(expectedRightX, bottomRight.X, precision: 3);
        Assert.Equal(expectedBottomY, bottomRight.Y, precision: 3);
    }

    [Fact]
    public void ComputePhysicalPosition_CustomPosition_ClampsInsideWindowBounds()
    {
        Rect bounds = new(100, 50, 1920, 1080);
        Size panelDip = new(400, 200);

        // Slightly left of bounds.Left (within -80 tolerance) -> clamped to bounds.Left
        Point clampedLeft = OverlayPositioner.ComputePhysicalPosition(bounds, panelDip, 1.0, 1.0, 7, true, 50, 120);
        Assert.Equal(100, clampedLeft.X);
        Assert.Equal(120, clampedLeft.Y);

        // Near right/bottom edge (within -40 tolerance) -> clamped so panel stays inside bounds
        Point clampedRightBottom = OverlayPositioner.ComputePhysicalPosition(bounds, panelDip, 1.0, 1.0, 7, true, 1970, 1080);
        Assert.Equal(100 + 1920 - 400, clampedRightBottom.X);
        Assert.Equal(50 + 1080 - 200, clampedRightBottom.Y);
    }

    [Fact]
    public void ComputePhysicalPosition_CustomPositionOutOfBounds_FallsBackToGrid()
    {
        Rect bounds = new(0, 0, 1920, 1080);
        Size panelDip = new(300, 100);

        Point fallback = OverlayPositioner.ComputePhysicalPosition(bounds, panelDip, 1.0, 1.0, 2, true, 5000, 5000);
        Point gridTopRight = OverlayPositioner.ComputePhysicalPosition(bounds, panelDip, 1.0, 1.0, 2, false, -1, -1);

        Assert.Equal(gridTopRight, fallback);
    }

    [Fact]
    public void RelativePosition_RoundTripsAcross1080p_1440p_4K()
    {
        Size panelDip = new(360, 140);
        Rect bounds1080 = new(0, 0, 1920, 1080);
        Rect bounds1440 = new(0, 0, 2560, 1440);
        Rect bounds4k = new(0, 0, 3840, 2160);

        // User dragged panel to ~(140, 790) on 1080p (100% DPI)
        Point dragged1080 = new(140, 790);
        Point rel = OverlayPositioner.ComputeRelativePosition(bounds1080, panelDip, 1.0, 1.0, dragged1080);
        Assert.InRange(rel.X, 0.0, 1.0);
        Assert.InRange(rel.Y, 0.0, 1.0);

        // Apply on 1440p (125% DPI) -> convert back to relative -> exact match
        Point pos1440 = OverlayPositioner.ComputePhysicalPosition(
            bounds1440, panelDip, 1.25, 1.25, 7, true, -1, -1, OverlayPositioner.DefaultScreenMarginDip, rel.X, rel.Y);
        Point relBack1440 = OverlayPositioner.ComputeRelativePosition(bounds1440, panelDip, 1.25, 1.25, pos1440);
        Assert.Equal(rel.X, relBack1440.X, precision: 6);
        Assert.Equal(rel.Y, relBack1440.Y, precision: 6);

        // Apply on 4K (150% DPI) on a secondary monitor shifted by (2560, 0) -> convert back -> exact match
        Rect shifted4k = new(2560, 0, bounds4k.Width, bounds4k.Height);
        Point pos4k = OverlayPositioner.ComputePhysicalPosition(
            shifted4k, panelDip, 1.5, 1.5, 7, true, -1, -1, OverlayPositioner.DefaultScreenMarginDip, rel.X, rel.Y);
        Point relBack4k = OverlayPositioner.ComputeRelativePosition(shifted4k, panelDip, 1.5, 1.5, pos4k);
        Assert.Equal(rel.X, relBack4k.X, precision: 6);
        Assert.Equal(rel.Y, relBack4k.Y, precision: 6);
        Assert.True(pos4k.X >= shifted4k.Left && pos4k.X <= shifted4k.Right - panelDip.Width * 1.5);
    }

    [Fact]
    public void RelativePosition_InvalidNegativeRel_FallsBackToLegacyAbsoluteCoords()
    {
        Rect bounds = new(0, 0, 1920, 1080);
        Size panelDip = new(300, 100);

        Point legacy = OverlayPositioner.ComputePhysicalPosition(
            bounds, panelDip, 1.0, 1.0, 7, true, 220, 640, OverlayPositioner.DefaultScreenMarginDip, relX: -1, relY: -1);

        Assert.Equal(220, legacy.X);
        Assert.Equal(640, legacy.Y);
    }
}
