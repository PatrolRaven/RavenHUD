using System.Globalization;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace RavenHud;

internal readonly record struct PlayerIdentity(string? CharacterName, string? PlayerName);

internal sealed partial class PlayerOcrService
{
    private readonly OcrEngine? enEngine;
    private readonly OcrEngine? ruEngine;

    // Known DBD survivor names for expanding truncated strings like "VITTORIO TOS..."
    private static readonly string[] KnownSurvivors =
    [
        "Dwight Fairfield", "Meg Thomas", "Claudette Morel", "Jake Park", "Nea Karlsson",
        "Laurie Strode", "Ace Visconti", "William \"Bill\" Overbeck", "Feng Min", "David King",
        "Quentin Smith", "David Tapp", "Kate Denson", "Adam Francis", "Jeff Johansen",
        "Jane Romero", "Ash J. Williams", "Nancy Wheeler", "Steve Harrington", "Yui Kimura",
        "Zarina Kassir", "Cheryl Mason", "Felix Richter", "Elodie Rakoto", "Yun-Jin Lee",
        "Jill Valentine", "Leon S. Kennedy", "Mikaela Reid", "Jonah Vasquez", "Yoichi Asakawa",
        "Haddie Kaur", "Ada Wong", "Rebecca Chambers", "Vittorio Toscano", "Thalita Lyra",
        "Renato Lyra", "Gabriel Soma", "Nicolas Cage", "Ellen Ripley", "Alan Wake",
        "Sable Ward", "Aestri Yazar", "Baermar Uraz", "Lara Croft", "Trevor Belmont",
        "Taurie Cain", "Orela Rose", "Rick Grimes", "Michonne", "Daryl Dixon",
        "Vee Boonyasak", "Eleven", "Hopper", "Dustin Henderson", "Robin Buckley",
        "Chris Redfield", "Claire Redfield", "Sheva Alomar", "Carlos Oliveira",
        "Jonathan Byers", "Cybil Bennett", "Lisa Garland", "James Sunderland", "Maria",
        "Alucard", "Soma Cruz", "Rain Carradine", "Rose Marigold", "Saga Anderson",
        "Geralt of Rivia", "A2", "2B", "9S"
    ];

    private const string UniqueCyrillicChars = "бгдёжзийлпфцчшщъыьэюяБГДЁЖЗИЙЛПУФЦЧШЩЪЫЬЭЮЯ";

    public PlayerOcrService()
    {
        try
        {
            enEngine = OcrEngine.TryCreateFromLanguage(new Language("en-US"))
                    ?? OcrEngine.TryCreateFromUserProfileLanguages();
        }
        catch
        {
            enEngine = null;
        }

        try
        {
            ruEngine = OcrEngine.TryCreateFromLanguage(new Language("ru"));
        }
        catch
        {
            ruEngine = null;
        }
    }

    public bool IsAvailable => enEngine is not null || ruEngine is not null;

    public async Task<Dictionary<int, PlayerIdentity>> ReadPlayersFromBgraAsync(
        byte[] bgra,
        int width,
        int height,
        IReadOnlyList<(int RowNumber, int Rx, int Ry)> rowAnchors)
    {
        Dictionary<int, PlayerIdentity> result = [];
        if (!IsAvailable || width < 320 || height < 200 || bgra.Length < width * height * 4 || rowAnchors.Count == 0)
            return result;

        foreach ((int rowNumber, int rx, int ry) in rowAnchors)
        {
            PlayerIdentity identity = await ReadSingleRowAsync(bgra, width, height, rx, ry);
            result[rowNumber] = identity;
        }

        return result;
    }

    public async Task<KillerEntry?> ReadKillerNameFromBgraAsync(
        byte[] bgra,
        int width,
        int height,
        IReadOnlyList<(int RowNumber, int Rx, int Ry)> rowAnchors,
        KillerCatalog killerCatalog)
    {
        if (!IsAvailable || width < 320 || height < 200 || bgra.Length < width * height * 4
            || rowAnchors.Count == 0 || killerCatalog.Killers.Count == 0)
            return null;

        // Anchor Row 5 (Killer) directly from survivor row origins (152px row pitch, +166px after Row 4 to top of hook/text).
        double avgRx = rowAnchors.Average(a => a.Rx);
        double avgRow4Ry = rowAnchors.Average(a => a.Ry + (4 - a.RowNumber) * 152.0);
        int rx = (int)Math.Round(avgRx);
        int killerTopY = (int)Math.Round(avgRow4Ry + 166.0);

        int stripX0 = Math.Clamp(rx + 42, 0, width - 1);
        int stripX1 = Math.Clamp(rx + 740, stripX0 + 1, width);
        int stripY0 = Math.Clamp(killerTopY - 12, 0, height - 1);
        int stripY1 = Math.Clamp(killerTopY + 46, stripY0 + 1, height);
        int stripW = stripX1 - stripX0;
        int stripH = stripY1 - stripY0;
        if (stripW < 40 || stripH < 20)
            return null;

        int bandY0 = Math.Clamp(killerTopY - 4, stripY0, stripY1 - 1);
        int bandY1 = Math.Clamp(killerTopY + 40, bandY0 + 1, stripY1);
        int[] colMaxLum = new int[stripW];
        for (int dx = 0; dx < stripW; dx++)
        {
            int maxL = 0;
            int px = stripX0 + dx;
            for (int py = bandY0; py < bandY1; py++)
            {
                int idx = (py * width + px) * 4;
                int lum = (bgra[idx + 2] * 77 + bgra[idx + 1] * 150 + bgra[idx] * 29) >> 8;
                if (lum > maxL) maxL = lum;
            }
            colMaxLum[dx] = maxL;
        }

        List<(int start, int end)> brightSpans = FindSpans(colMaxLum, minLum: 192, maxGap: 14);
        if (brightSpans.Count == 0)
            return null;

        // Skip optional crossplay globe icon (same slot as survivor rows).
        int nameSpanIdx = 0;
        if (brightSpans.Count >= 2)
        {
            var first = brightSpans[0];
            var second = brightSpans[1];
            int firstW = first.end - first.start;
            int gap = second.start - first.end;
            if (first.start >= 21 && first.start <= 42 && firstW <= 34 && gap >= 12 && second.start >= 58 && second.start <= 96)
                nameSpanIdx = 1;
        }

        var nameSpan = brightSpans[nameSpanIdx];
        int cropX0 = Math.Max(stripX0, stripX0 + nameSpan.start - 8);
        int cropX1 = Math.Min(stripX1, stripX0 + nameSpan.end + 8);
        if (cropX1 - cropX0 < 24)
            return null;

        if (enEngine is not null)
        {
            string enRaw = await RecognizeCropAsync(bgra, width, height, cropX0, stripY0, cropX1, stripY1, enEngine, lumFloor: 105, gain: 2.2);
            KillerEntry? enMatch = killerCatalog.MatchFromOcrText(enRaw);
            if (enMatch is not null)
                return enMatch;
        }

        if (ruEngine is not null)
        {
            string ruRaw = await RecognizeCropAsync(bgra, width, height, cropX0, stripY0, cropX1, stripY1, ruEngine, lumFloor: 105, gain: 2.2);
            KillerEntry? ruMatch = killerCatalog.MatchFromOcrText(ruRaw);
            if (ruMatch is not null)
                return ruMatch;
        }

        return null;
    }

    private async Task<PlayerIdentity> ReadSingleRowAsync(byte[] bgra, int width, int height, int rx, int ry)
    {
        int stripX0 = Math.Clamp(rx + 42, 0, width - 1);
        int stripX1 = Math.Clamp(rx + 740, stripX0 + 1, width);
        int stripY0 = Math.Clamp(ry - 2, 0, height - 1);
        int stripY1 = Math.Clamp(ry + 48, stripY0 + 1, height);
        int stripW = stripX1 - stripX0;
        int stripH = stripY1 - stripY0;
        if (stripW < 40 || stripH < 20)
            return new PlayerIdentity(null, null);

        // Compute max luminance per column inside the text band (ry+4 .. ry+40)
        int bandY0 = Math.Clamp(ry + 4, stripY0, stripY1 - 1);
        int bandY1 = Math.Clamp(ry + 40, bandY0 + 1, stripY1);
        int[] colMaxLum = new int[stripW];
        for (int dx = 0; dx < stripW; dx++)
        {
            int maxL = 0;
            int px = stripX0 + dx;
            for (int py = bandY0; py < bandY1; py++)
            {
                int idx = (py * width + px) * 4;
                int lum = (bgra[idx + 2] * 77 + bgra[idx + 1] * 150 + bgra[idx] * 29) >> 8;
                if (lum > maxL) maxL = lum;
            }
            colMaxLum[dx] = maxL;
        }

        // Find bright spans (character name, optional crossplay globe, and ping)
        List<(int start, int end)> brightSpans = FindSpans(colMaxLum, minLum: 192, maxGap: 14);
        if (brightSpans.Count == 0)
            return new PlayerIdentity(null, null);

        // Detect and skip optional crossplay globe icon at rx+64..rx+98 (dx ~ 22..56 relative to rx+42)
        int charSpanIdx = 0;
        if (brightSpans.Count >= 2)
        {
            var first = brightSpans[0];
            var second = brightSpans[1];
            int firstW = first.end - first.start;
            int gap = second.start - first.end;
            // Without globe, character name starts at dx ~ 14..18 (rx+56..60).
            // With globe, globe starts at dx ~ 23..32 (rx+65..74), width ~ 22..32, then gap >= 14 before char name at dx ~ 68..76.
            if (first.start >= 21 && first.start <= 36 && firstW <= 34 && gap >= 14 && second.start >= 60 && second.start <= 90)
                charSpanIdx = 1;
        }

        var charSpan = brightSpans[charSpanIdx];
        int charCropX0 = Math.Max(stripX0, stripX0 + charSpan.start - 8);
        int charCropX1 = Math.Min(stripX1, stripX0 + charSpan.end + 8);

        string rawChar = await RecognizeCropAsync(bgra, width, height, charCropX0, stripY0, charCropX1, stripY1, enEngine ?? ruEngine!, lumFloor: 105, gain: 2.2);
        string? characterName = NormalizeCharacterName(rawChar);

        // Find player nickname span between character name and ping
        int nickSearchStart = charSpan.end + 8;
        int pingStart = stripW;
        if (charSpanIdx + 1 < brightSpans.Count)
        {
            // The last bright span after the character name is typically ping ("73 ms")
            var lastBright = brightSpans[^1];
            if (lastBright.start > nickSearchStart + 8)
                pingStart = lastBright.start;
        }

        // Find medium-gray text columns between character name and ping
        int nickStart = -1;
        int nickEnd = -1;
        int searchLimit = Math.Min(stripW, pingStart - 3);
        for (int dx = Math.Max(0, nickSearchStart); dx < searchLimit; dx++)
        {
            if (colMaxLum[dx] >= 115)
            {
                if (nickStart < 0) nickStart = dx;
                nickEnd = dx;
            }
        }

        string? playerName = null;
        if (nickStart >= 0 && nickEnd - nickStart >= 6)
        {
            int nickCropX0 = Math.Max(stripX0, stripX0 + nickStart - 6);
            int nickCropX1 = Math.Min(stripX1, stripX0 + nickEnd + 6);

            string enNick = enEngine is not null
                ? await RecognizeCropAsync(bgra, width, height, nickCropX0, stripY0, nickCropX1, stripY1, enEngine, lumFloor: 62, gain: 2.6)
                : "";
            string ruNick = ruEngine is not null
                ? await RecognizeCropAsync(bgra, width, height, nickCropX0, stripY0, nickCropX1, stripY1, ruEngine, lumFloor: 62, gain: 2.6)
                : "";

            playerName = PickBestNickname(enNick, ruNick);
        }

        // Fallback for very short 2-char character names (e.g. "A2", "2B") that OCR skips in isolation:
        // read the combined [character + player] line so OCR has full baseline context, then strip the player suffix.
        if (characterName is null && !string.IsNullOrWhiteSpace(playerName))
        {
            int combX1 = Math.Min(stripX1, stripX0 + Math.Max(charSpan.end + 12, nickEnd + 6));
            string combined = await RecognizeCropAsync(bgra, width, height, charCropX0, stripY0, combX1, stripY1, enEngine ?? ruEngine!, lumFloor: 65, gain: 2.4);
            if (!string.IsNullOrWhiteSpace(combined))
            {
                int nickPos = combined.LastIndexOf(playerName, StringComparison.OrdinalIgnoreCase);
                string prefix = nickPos > 0 ? combined[..nickPos].Trim() : combined.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
                if (!string.Equals(prefix, playerName, StringComparison.OrdinalIgnoreCase))
                    characterName = NormalizeCharacterName(prefix);
            }
        }

        return new PlayerIdentity(characterName, playerName);
    }

    private static List<(int start, int end)> FindSpans(int[] colMaxLum, int minLum, int maxGap)
    {
        List<(int start, int end)> spans = [];
        int start = -1;
        int last = -1;

        for (int i = 0; i < colMaxLum.Length; i++)
        {
            if (colMaxLum[i] >= minLum)
            {
                if (start < 0)
                {
                    start = i;
                    last = i;
                }
                else if (i - last <= maxGap)
                {
                    last = i;
                }
                else
                {
                    if (last - start >= 3)
                        spans.Add((start, last));
                    start = i;
                    last = i;
                }
            }
        }

        if (start >= 0 && last - start >= 3)
            spans.Add((start, last));

        return spans;
    }

    private static async Task<string> RecognizeCropAsync(
        byte[] bgra,
        int width,
        int height,
        int x0,
        int y0,
        int x1,
        int y1,
        OcrEngine engine,
        int lumFloor,
        double gain)
    {
        int cw = Math.Max(1, x1 - x0);
        int ch = Math.Max(1, y1 - y0);
        // Upscale 3x with black padding around the text so Windows OCR reads small UI fonts reliably
        const int scale = 3;
        const int padY = 20;
        int padX = Math.Max(24, (260 - cw * scale) / 2);
        int ow = cw * scale + padX * 2;
        int oh = ch * scale + padY * 2;
        byte[] outBgra = new byte[ow * oh * 4];

        // Fill opaque black padding
        for (int i = 3; i < outBgra.Length; i += 4)
            outBgra[i] = 255;

        for (int y = 0; y < ch * scale; y++)
        {
            double sy = y0 + (y + 0.5) / scale - 0.5;
            int sy0 = Math.Clamp((int)Math.Floor(sy), 0, height - 1);
            int sy1 = Math.Clamp(sy0 + 1, 0, height - 1);
            double fy = sy - sy0;

            int dstRow = (y + padY) * ow * 4;
            for (int x = 0; x < cw * scale; x++)
            {
                double sx = x0 + (x + 0.5) / scale - 0.5;
                int sx0 = Math.Clamp((int)Math.Floor(sx), 0, width - 1);
                int sx1 = Math.Clamp(sx0 + 1, 0, width - 1);
                double fx = sx - sx0;

                double l00 = LumAt(bgra, width, sx0, sy0);
                double l10 = LumAt(bgra, width, sx1, sy0);
                double l01 = LumAt(bgra, width, sx0, sy1);
                double l11 = LumAt(bgra, width, sx1, sy1);
                double lum = (l00 * (1 - fx) + l10 * fx) * (1 - fy) + (l01 * (1 - fx) + l11 * fx) * fy;

                int boosted = Math.Clamp((int)Math.Round((lum - lumFloor) * gain), 0, 255);
                byte v = (byte)boosted;
                int di = dstRow + (x + padX) * 4;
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
            OcrResult res = await engine.RecognizeAsync(sb);
            string text = CollapseSpaces(res.Text);
            if (!string.IsNullOrEmpty(text))
                return text;

            // Fallback for very short 2-char tokens (e.g., "A2"): invert to dark text on light background
            for (int i = 0; i < outBgra.Length; i += 4)
            {
                byte inv = (byte)(255 - outBgra[i]);
                outBgra[i] = inv;
                outBgra[i + 1] = inv;
                outBgra[i + 2] = inv;
            }
            using SoftwareBitmap sbInv = SoftwareBitmap.CreateCopyFromBuffer(
                outBgra.AsBuffer(),
                BitmapPixelFormat.Bgra8,
                ow,
                oh,
                BitmapAlphaMode.Premultiplied);
            OcrResult resInv = await engine.RecognizeAsync(sbInv);
            return CollapseSpaces(resInv.Text);
        }
        catch
        {
            return "";
        }
    }

    private static double LumAt(byte[] bgra, int width, int x, int y)
    {
        int i = (y * width + x) * 4;
        return (bgra[i + 2] * 77 + bgra[i + 1] * 150 + bgra[i] * 29) / 256.0;
    }

    internal static string? NormalizeCharacterName(string raw)
    {
        string cleaned = StripPing(raw).Trim(' ', '.', ',', '-', '_', '|', '·', '•', ':', ';');
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Length < 2)
            return null;

        string norm = Regex.Replace(cleaned, @"[^A-Za-z0-9\s\-']", "").Trim();
        if (norm.Length < 2)
            return null;

        // Exact or prefix match against known DBD survivors (handles "VITTORIO TOS..." -> "Vittorio Toscano")
        string compactNorm = Regex.Replace(norm, @"\s+", " ").Trim();
        foreach (string survivor in KnownSurvivors)
        {
            if (string.Equals(survivor, compactNorm, StringComparison.OrdinalIgnoreCase))
                return survivor;
        }

        if (compactNorm.Length >= 5)
        {
            string? prefixMatch = KnownSurvivors.FirstOrDefault(s =>
                s.StartsWith(compactNorm, StringComparison.OrdinalIgnoreCase));
            if (prefixMatch is not null)
                return prefixMatch;
        }

        // Short codes like "A2", "2B", "9S" stay uppercase
        if (compactNorm.Length <= 3 && compactNorm.Any(char.IsDigit))
            return compactNorm.ToUpperInvariant();

        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(compactNorm.ToLowerInvariant());
    }

    internal static string? PickBestNickname(string enRaw, string ruRaw)
    {
        string en = CleanNickname(enRaw);
        string ru = CleanNickname(ruRaw);

        if (string.IsNullOrWhiteSpace(en) && string.IsNullOrWhiteSpace(ru))
            return null;
        if (string.IsNullOrWhiteSpace(en))
            return ru;
        if (string.IsNullOrWhiteSpace(ru))
            return en;

        // If Russian OCR detected genuine uniquely-Cyrillic letters, prefer Russian OCR
        int uniqueCyr = ru.Count(c => UniqueCyrillicChars.Contains(c));
        if (uniqueCyr >= 1)
            return ru;

        return en;
    }

    private static string CleanNickname(string raw)
    {
        string s = StripPing(raw);
        s = CollapseSpaces(s).Trim(' ', '|', '·', '•');
        return s;
    }

    private static string StripPing(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        return PingRegex().Replace(text, "").Trim();
    }

    private static string CollapseSpaces(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        return MultiSpaceRegex().Replace(text.Replace('\r', ' ').Replace('\n', ' '), " ").Trim();
    }

    [GeneratedRegex(@"\s*\b\d{1,4}\s*m[s5]\b.*$", RegexOptions.IgnoreCase)]
    private static partial Regex PingRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();
}
