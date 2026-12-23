using Xunit;

namespace RavenHud.Tests;

public class NativeRecognizerViewportTests
{
    [Theory]
    [InlineData(1920, 1080, 0, 0, 1920, 1080)]
    [InlineData(2560, 1440, 0, 0, 2560, 1440)]
    [InlineData(3840, 2160, 0, 0, 3840, 2160)]
    [InlineData(2517, 1426, 0, 0, 2517, 1426)]
    public void ComputeActive16By9Viewport_Standard16By9_ReturnsFullFrame(
        int srcW, int srcH, int expX, int expY, int expW, int expH)
    {
        NativeRecognizer.ViewportRect? vp = NativeRecognizer.ComputeActive16By9Viewport(srcW, srcH);

        Assert.NotNull(vp);
        Assert.Equal(new NativeRecognizer.ViewportRect(expX, expY, expW, expH), vp.Value);
    }

    [Theory]
    [InlineData(3440, 1440, 440, 0, 2560, 1440)]
    [InlineData(2560, 1080, 320, 0, 1920, 1080)]
    [InlineData(5120, 2160, 640, 0, 3840, 2160)]
    public void ComputeActive16By9Viewport_Ultrawide21By9_ReturnsCenteredPillarbox(
        int srcW, int srcH, int expX, int expY, int expW, int expH)
    {
        NativeRecognizer.ViewportRect? vp = NativeRecognizer.ComputeActive16By9Viewport(srcW, srcH);

        Assert.NotNull(vp);
        Assert.Equal(new NativeRecognizer.ViewportRect(expX, expY, expW, expH), vp.Value);
    }

    [Theory]
    [InlineData(1920, 1200, 0, 60, 1920, 1080)]
    [InlineData(2560, 1600, 0, 80, 2560, 1440)]
    public void ComputeActive16By9Viewport_Tall16By10_ReturnsCenteredLetterbox(
        int srcW, int srcH, int expX, int expY, int expW, int expH)
    {
        NativeRecognizer.ViewportRect? vp = NativeRecognizer.ComputeActive16By9Viewport(srcW, srcH);

        Assert.NotNull(vp);
        Assert.Equal(new NativeRecognizer.ViewportRect(expX, expY, expW, expH), vp.Value);
    }

    [Theory]
    [InlineData(0, 1080)]
    [InlineData(1920, 0)]
    [InlineData(-1920, 1080)]
    [InlineData(640, 360)]    // below min height 700
    [InlineData(5120, 1440)]  // 32:9 super-ultrawide > 2.60
    [InlineData(1024, 768)]   // 4:3 < 1.45
    [InlineData(1000, 625)]   // 16:10 below min width 1200
    [InlineData(1080, 1920)]  // portrait
    public void ComputeActive16By9Viewport_UnsupportedAspectOrSize_ReturnsNull(int srcW, int srcH)
    {
        Assert.Null(NativeRecognizer.ComputeActive16By9Viewport(srcW, srcH));
    }
}
