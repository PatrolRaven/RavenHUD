using System.Windows.Media.Imaging;
using Xunit;

namespace RavenHud.Tests;

public class QrCodeGeneratorTests
{
    [Fact]
    public void GenerateMatrix_LanUrl_HasValidVersionSizeAndThreeFinderPatterns()
    {
        const string url = "http://192.168.1.105:27410/";
        QrMatrix qr = QrCodeGenerator.GenerateMatrix(url);

        Assert.InRange(qr.Version, 1, 6);
        int expectedSize = 21 + 4 * (qr.Version - 1);
        Assert.Equal(expectedSize, qr.Size);
        Assert.Equal(2, qr.Version); // 27 UTF-8 bytes fits Version 2 ECC-L (cap 32 bytes)

        AssertFinderPattern(qr, 0, 0);
        AssertFinderPattern(qr, 0, qr.Size - 7);
        AssertFinderPattern(qr, qr.Size - 7, 0);

        // Dark module invariant at (4*version + 9, 8)
        Assert.True(qr[4 * qr.Version + 9, 8]);
    }

    [Fact]
    public void RenderToBitmapSource_ReturnsFrozenNonEmptyBitmapWithQuietZone()
    {
        BitmapSource bmp = QrCodeGenerator.RenderToBitmapSource("http://192.168.1.105:27410/", quietZoneModules: 4, pixelsPerModule: 5);
        Assert.True(bmp.IsFrozen);
        // Version 2 = 25 modules + 8 quiet zone = 33 * 5 = 165 px
        Assert.Equal(165, bmp.PixelWidth);
        Assert.Equal(165, bmp.PixelHeight);
    }

    private static void AssertFinderPattern(QrMatrix qr, int row0, int col0)
    {
        for (int dr = 0; dr < 7; dr++)
        {
            for (int dc = 0; dc < 7; dc++)
            {
                bool expectedDark = dr is 0 or 6 || dc is 0 or 6 || (dr is >= 2 and <= 4 && dc is >= 2 and <= 4);
                Assert.Equal(expectedDark, qr[row0 + dr, col0 + dc]);
            }
        }
    }
}
