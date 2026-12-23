using System.Buffers;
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
    private readonly OcrEngine? enEngine;
    private readonly OcrEngine? ruEngine;

    public MapOcrService()
    {
        enEngine = TryCreateEngine("en-US") ?? TryCreateUserProfileEngine();
        OcrEngine? ru = TryCreateEngine("ru");
        if (ru is not null && (enEngine is null || !string.Equals(enEngine.RecognizerLanguage.LanguageTag, ru.RecognizerLanguage.LanguageTag, StringComparison.OrdinalIgnoreCase)))
            ruEngine = ru;
    }

    public bool IsAvailable => enEngine is not null || ruEngine is not null;

    public Task<string> ReadMapStripFromBgraAsync(byte[] bgra, int width, int height, Func<string, bool>? matchAccepted = null)
    {
        // Bottom-center area of Match Details → Players within the active 16:9 viewport (supports 16:9, 16:10, 21:9).
        NativeRecognizer.ViewportRect vp = NativeRecognizer.ComputeActive16By9Viewport(width, height)
            ?? new NativeRecognizer.ViewportRect(0, 0, width, height);
        double rx0 = (vp.X + vp.Width * 0.24) / Math.Max(1, width);
        double rx1 = (vp.X + vp.Width * 0.76) / Math.Max(1, width);
        double ry0 = (vp.Y + vp.Height * 0.80) / Math.Max(1, height);
        double ry1 = (vp.Y + vp.Height * 0.91) / Math.Max(1, height);
        return ReadRoiAsync(bgra, width, height, rx0, rx1, ry0, ry1, matchAccepted);
    }

    public Task<string> ReadIntroBannerFromBgraAsync(byte[] bgra, int width, int height, Func<string, bool>? matchAccepted = null) =>
        // Bottom-left intro banner displayed for ~4–5s after Loading finishes ("REALM\nMAP NAME").
        ReadRoiAsync(bgra, width, height, 0.02, 0.56, 0.70, 0.94, matchAccepted);

    private async Task<string> ReadRoiAsync(
        byte[] bgra,
        int width,
        int height,
        double rx0,
        double rx1,
        double ry0,
        double ry1,
        Func<string, bool>? matchAccepted)
    {
        if (!IsAvailable || width < 320 || height < 200 || bgra.Length < width * height * 4)
            return "";

        int x0 = Math.Clamp((int)(width * rx0), 0, width - 1);
        int x1 = Math.Clamp((int)(width * rx1), x0 + 1, width);
        int y0 = Math.Clamp((int)(height * ry0), 0, height - 1);
        int y1 = Math.Clamp((int)(height * ry1), y0 + 1, height);
        int cw = Math.Max(1, x1 - x0);
        int ch = Math.Max(1, y1 - y0);

        // Upscale 2x with high-contrast brightening so small light-gray font on dark fog OCRs accurately.
        int ow = cw * 2;
        int oh = ch * 2;
        int byteCount = ow * oh * 4;
        byte[] outBgra = ArrayPool<byte>.Shared.Rent(byteCount);

        try
        {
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
                    int boosted = Math.Clamp((lum - 70) * 2, 0, 255);
                    byte v = (byte)boosted;
                    int di = dstRow + x * 4;
                    outBgra[di] = v;
                    outBgra[di + 1] = v;
                    outBgra[di + 2] = v;
                    outBgra[di + 3] = 255;
                }
            }

            using SoftwareBitmap sb = SoftwareBitmap.CreateCopyFromBuffer(
                outBgra.AsBuffer(0, byteCount),
                BitmapPixelFormat.Bgra8,
                ow,
                oh,
                BitmapAlphaMode.Premultiplied);

            string enText = "";
            if (enEngine is not null)
            {
                OcrResult enResult = await enEngine.RecognizeAsync(sb);
                enText = enResult.Text?.Trim() ?? "";
                if (enText.Length > 0 && (matchAccepted is null || matchAccepted(enText)))
                    return enText;
            }

            if (ruEngine is not null)
            {
                OcrResult ruResult = await ruEngine.RecognizeAsync(sb);
                string ruText = ruResult.Text?.Trim() ?? "";
                if (ruText.Length > 0 && (matchAccepted is null || matchAccepted(ruText)))
                    return ruText;
                if (ruText.Length > enText.Length)
                    return ruText;
            }

            return enText;
        }
        catch
        {
            return "";
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(outBgra);
        }
    }

    public async Task<string> ReadMapStripFromFileAsync(string imagePath, Func<string, bool>? matchAccepted = null)
    {
        if (!IsAvailable || !File.Exists(imagePath))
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
            return await ReadMapStripFromBgraAsync(bgra, width, height, matchAccepted);
        }
        catch
        {
            return "";
        }
    }

    private static OcrEngine? TryCreateEngine(string langTag)
    {
        try
        {
            return OcrEngine.TryCreateFromLanguage(new Language(langTag));
        }
        catch
        {
            return null;
        }
    }

    private static OcrEngine? TryCreateUserProfileEngine()
    {
        try
        {
            return OcrEngine.TryCreateFromUserProfileLanguages();
        }
        catch
        {
            return null;
        }
    }
}
