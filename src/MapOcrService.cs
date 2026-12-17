using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace RavenHud;

internal sealed class MapOcrService
{
    private readonly OcrEngine? engine;

    public MapOcrService()
    {
        try
        {
            engine = OcrEngine.TryCreateFromLanguage(new Language("en-US"))
                  ?? OcrEngine.TryCreateFromUserProfileLanguages();
        }
        catch
        {
            engine = null;
        }
    }

    public bool IsAvailable => engine is not null;

    public async Task<string> ReadMapStripFromBgraAsync(byte[] bgra, int width, int height)
    {
        if (engine is null || width < 320 || height < 200 || bgra.Length < width * height * 4)
            return "";

        // Bottom-center area of Match Details → Players where "REALM - MAP NAME" is rendered.
        int x0 = (int)(width * 0.24);
        int x1 = (int)(width * 0.76);
        int y0 = (int)(height * 0.80);
        int y1 = (int)(height * 0.91);
        int cw = Math.Max(1, x1 - x0);
        int ch = Math.Max(1, y1 - y0);

        // Upscale 2x with high-contrast brightening so small light-gray font on dark fog OCRs accurately.
        int ow = cw * 2;
        int oh = ch * 2;
        byte[] outBgra = new byte[ow * oh * 4];

        for (int y = 0; y < oh; y++)
        {
            int sy = y0 + y / 2;
            int srcRow = sy * width * 4;
            int dstRow = y * ow * 4;
            for (int x = 0; x < ow; x++)
            {
                int sx = x0 + x / 2;
                int si = srcRow + sx * 4;
                int lum = (bgra[si + 2] * 77 + bgra[si + 1] * 150 + bgra[si] * 29) >> 8;
                // Stretch contrast around bright text on dark fog background
                int boosted = Math.Clamp((lum - 70) * 2, 0, 255);
                byte v = (byte)boosted;
                int di = dstRow + x * 4;
                outBgra[di] = v;
                outBgra[di + 1] = v;
                outBgra[di + 2] = v;
                outBgra[di + 3] = 255;
            }
        }

        try
        {
            using SoftwareBitmap sb = SoftwareBitmap.CreateCopyFromBuffer(
                outBgra.AsBuffer(),
                BitmapPixelFormat.Bgra8,
                ow,
                oh,
                BitmapAlphaMode.Premultiplied);
            OcrResult result = await engine.RecognizeAsync(sb);
            return result.Text?.Trim() ?? "";
        }
        catch
        {
            return "";
        }
    }

    public async Task<string> ReadMapStripFromFileAsync(string imagePath)
    {
        if (engine is null || !File.Exists(imagePath))
            return "";

        try
        {
            byte[] bgra;
            int width, height;
            using (FileStream fs = File.OpenRead(imagePath))
            {
                System.Windows.Media.Imaging.BitmapDecoder decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                FormatConvertedBitmap conv = new(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
                width = conv.PixelWidth;
                height = conv.PixelHeight;
                bgra = new byte[width * height * 4];
                conv.CopyPixels(bgra, width * 4, 0);
            }
            return await ReadMapStripFromBgraAsync(bgra, width, height);
        }
        catch
        {
            return "";
        }
    }
}
