using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RavenHud;

internal sealed class QrMatrix
{
    private readonly bool[,] modules;

    internal QrMatrix(int version, bool[,] modules)
    {
        Version = version;
        this.modules = modules;
        Size = modules.GetLength(0);
    }

    internal int Version { get; }
    internal int Size { get; }
    internal bool this[int row, int col] => modules[row, col];
}

internal static class QrCodeGenerator
{
    private readonly record struct VersionSpec(int Version, int DataCodewords, int EcPerBlock, int Blocks, int AlignmentCoord);

    // ISO/IEC 18004 ECC Level L specs for Versions 1..6 (Byte mode)
    private static readonly VersionSpec[] Specs =
    [
        new(1, 19, 7, 1, -1),
        new(2, 34, 10, 1, 18),
        new(3, 55, 15, 1, 22),
        new(4, 80, 20, 1, 26),
        new(5, 108, 26, 1, 30),
        new(6, 136, 18, 2, 34)
    ];

    private static readonly byte[] GfExp = BuildGfExp();
    private static readonly byte[] GfLog = BuildGfLog(GfExp);

    internal static QrMatrix GenerateMatrix(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        byte[] utf8 = Encoding.UTF8.GetBytes(text);

        VersionSpec spec = default;
        bool found = false;
        foreach (VersionSpec candidate in Specs)
        {
            if (utf8.Length <= candidate.DataCodewords - 2)
            {
                spec = candidate;
                found = true;
                break;
            }
        }
        if (!found)
            throw new ArgumentException($"Текст длиной {utf8.Length} байт превышает предел QR версий 1–6 (134 байта).", nameof(text));

        byte[] dataCodewords = EncodeByteData(utf8, spec.DataCodewords);
        byte[] finalStream = BuildErrorCorrectionAndInterleave(dataCodewords, spec);

        int size = 21 + 4 * (spec.Version - 1);
        bool[,] isFunction = new bool[size, size];
        bool[,] baseModules = new bool[size, size];
        PlaceFunctionPatterns(baseModules, isFunction, spec);
        PlaceDataBits(baseModules, isFunction, finalStream);

        int bestMask = 0;
        int bestPenalty = int.MaxValue;
        bool[,]? bestModules = null;

        for (int mask = 0; mask < 8; mask++)
        {
            bool[,] trial = (bool[,])baseModules.Clone();
            ApplyMask(trial, isFunction, mask);
            WriteFormatInfo(trial, mask);
            int penalty = ComputePenalty(trial);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
                bestModules = trial;
            }
        }

        _ = bestMask;
        return new QrMatrix(spec.Version, bestModules!);
    }

    internal static BitmapSource RenderToBitmapSource(string text, int quietZoneModules = 4, int pixelsPerModule = 6)
    {
        QrMatrix qr = GenerateMatrix(text);
        int totalModules = qr.Size + quietZoneModules * 2;
        int imgSize = totalModules * pixelsPerModule;
        int stride = imgSize * 4;
        byte[] pixels = new byte[stride * imgSize];
        Array.Fill(pixels, (byte)255); // White opaque background (B=G=R=A=255)

        for (int r = 0; r < qr.Size; r++)
        {
            for (int c = 0; c < qr.Size; c++)
            {
                if (!qr[r, c])
                    continue;

                int x0 = (c + quietZoneModules) * pixelsPerModule;
                int y0 = (r + quietZoneModules) * pixelsPerModule;
                for (int py = 0; py < pixelsPerModule; py++)
                {
                    int rowOffset = (y0 + py) * stride;
                    for (int px = 0; px < pixelsPerModule; px++)
                    {
                        int idx = rowOffset + (x0 + px) * 4;
                        pixels[idx] = 17;     // B
                        pixels[idx + 1] = 18; // G
                        pixels[idx + 2] = 20; // R
                        pixels[idx + 3] = 255;
                    }
                }
            }
        }

        BitmapSource bmp = BitmapSource.Create(imgSize, imgSize, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    private static byte[] EncodeByteData(byte[] payload, int totalDataCodewords)
    {
        byte[] result = new byte[totalDataCodewords];
        int bitPos = 0;

        void AppendBits(int value, int bitCount)
        {
            for (int i = bitCount - 1; i >= 0; i--)
            {
                if (((value >> i) & 1) != 0)
                    result[bitPos >> 3] |= (byte)(1 << (7 - (bitPos & 7)));
                bitPos++;
            }
        }

        AppendBits(0b0100, 4); // Byte mode
        AppendBits(payload.Length, 8); // Char count (8 bits for versions 1..9)
        foreach (byte b in payload)
            AppendBits(b, 8);

        int capacityBits = totalDataCodewords * 8;
        int terminator = Math.Min(4, capacityBits - bitPos);
        AppendBits(0, terminator);

        if ((bitPos & 7) != 0)
            bitPos += 8 - (bitPos & 7);

        int byteIdx = bitPos >> 3;
        bool toggle = false;
        while (byteIdx < totalDataCodewords)
        {
            result[byteIdx++] = toggle ? (byte)0x11 : (byte)0xEC;
            toggle = !toggle;
        }

        return result;
    }

    private static byte[] BuildErrorCorrectionAndInterleave(byte[] data, VersionSpec spec)
    {
        int blockSize = spec.DataCodewords / spec.Blocks;
        byte[][] dataBlocks = new byte[spec.Blocks][];
        byte[][] ecBlocks = new byte[spec.Blocks][];
        byte[] gen = BuildRsGenerator(spec.EcPerBlock);

        for (int b = 0; b < spec.Blocks; b++)
        {
            byte[] slice = new byte[blockSize];
            Array.Copy(data, b * blockSize, slice, 0, blockSize);
            dataBlocks[b] = slice;
            ecBlocks[b] = ComputeRsRemainder(slice, gen, spec.EcPerBlock);
        }

        byte[] interleaved = new byte[spec.DataCodewords + spec.Blocks * spec.EcPerBlock];
        int pos = 0;
        for (int i = 0; i < blockSize; i++)
            for (int b = 0; b < spec.Blocks; b++)
                interleaved[pos++] = dataBlocks[b][i];

        for (int i = 0; i < spec.EcPerBlock; i++)
            for (int b = 0; b < spec.Blocks; b++)
                interleaved[pos++] = ecBlocks[b][i];

        return interleaved;
    }

    private static void PlaceFunctionPatterns(bool[,] modules, bool[,] isFunc, VersionSpec spec)
    {
        int size = modules.GetLength(0);

        void DrawFinder(int row0, int col0)
        {
            for (int dr = -1; dr <= 7; dr++)
            {
                for (int dc = -1; dc <= 7; dc++)
                {
                    int r = row0 + dr;
                    int c = col0 + dc;
                    if (r < 0 || r >= size || c < 0 || c >= size)
                        continue;

                    isFunc[r, c] = true;
                    bool dark = dr is >= 0 and <= 6 && dc is >= 0 and <= 6
                        && (dr is 0 or 6 || dc is 0 or 6 || (dr is >= 2 and <= 4 && dc is >= 2 and <= 4));
                    modules[r, c] = dark;
                }
            }
        }

        DrawFinder(0, 0);
        DrawFinder(0, size - 7);
        DrawFinder(size - 7, 0);

        // Timing patterns
        for (int i = 8; i < size - 8; i++)
        {
            bool dark = (i & 1) == 0;
            isFunc[6, i] = true;
            modules[6, i] = dark;
            isFunc[i, 6] = true;
            modules[i, 6] = dark;
        }

        // Alignment pattern (Versions 2..6 have one free alignment center at (coord, coord))
        if (spec.AlignmentCoord > 0)
        {
            int ar = spec.AlignmentCoord;
            int ac = spec.AlignmentCoord;
            for (int dr = -2; dr <= 2; dr++)
            {
                for (int dc = -2; dc <= 2; dc++)
                {
                    int r = ar + dr;
                    int c = ac + dc;
                    isFunc[r, c] = true;
                    modules[r, c] = Math.Max(Math.Abs(dr), Math.Abs(dc)) != 1;
                }
            }
        }

        // Dark module
        isFunc[size - 8, 8] = true;
        modules[size - 8, 8] = true;

        // Reserve format info areas
        for (int i = 0; i < 9; i++)
        {
            if (i != 6)
            {
                isFunc[8, i] = true;
                isFunc[i, 8] = true;
            }
        }
        for (int i = 0; i < 8; i++)
            isFunc[8, size - 1 - i] = true;
        for (int i = 0; i < 7; i++)
            isFunc[size - 1 - i, 8] = true;
    }

    private static void PlaceDataBits(bool[,] modules, bool[,] isFunc, byte[] codewords)
    {
        int size = modules.GetLength(0);
        int bitIdx = 0;
        int totalBits = codewords.Length * 8;
        bool upward = true;

        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
                right = 5;

            for (int step = 0; step < size; step++)
            {
                int r = upward ? size - 1 - step : step;
                for (int dx = 0; dx < 2; dx++)
                {
                    int c = right - dx;
                    if (isFunc[r, c])
                        continue;

                    bool bit = false;
                    if (bitIdx < totalBits)
                    {
                        bit = ((codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                    modules[r, c] = bit;
                }
            }
            upward = !upward;
        }
    }

    private static void ApplyMask(bool[,] modules, bool[,] isFunc, int mask)
    {
        int size = modules.GetLength(0);
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                if (isFunc[r, c])
                    continue;

                bool invert = mask switch
                {
                    0 => ((r + c) & 1) == 0,
                    1 => (r & 1) == 0,
                    2 => c % 3 == 0,
                    3 => (r + c) % 3 == 0,
                    4 => (((r / 2) + (c / 3)) & 1) == 0,
                    5 => (r * c) % 2 + (r * c) % 3 == 0,
                    6 => (((r * c) % 2) + ((r * c) % 3)) % 2 == 0,
                    7 => (((r + c) % 2) + ((r * c) % 3)) % 2 == 0,
                    _ => false
                };
                if (invert)
                    modules[r, c] = !modules[r, c];
            }
        }
    }

    private static void WriteFormatInfo(bool[,] modules, int mask)
    {
        int size = modules.GetLength(0);
        int data = (1 << 3) | mask; // ECC Level L = 01
        int rem = data << 10;
        for (int i = 4; i >= 0; i--)
        {
            if ((rem & (1 << (i + 10))) != 0)
                rem ^= 0x537 << i;
        }
        int bits = ((data << 10) | rem) ^ 0x5412;

        for (int i = 0; i < 6; i++)
            modules[8, i] = ((bits >> (14 - i)) & 1) != 0;
        modules[8, 7] = ((bits >> 8) & 1) != 0;
        modules[8, 8] = ((bits >> 7) & 1) != 0;
        modules[7, 8] = ((bits >> 6) & 1) != 0;
        for (int i = 0; i < 6; i++)
            modules[5 - i, 8] = ((bits >> (5 - i)) & 1) != 0;

        for (int i = 0; i < 7; i++)
            modules[size - 1 - i, 8] = ((bits >> (14 - i)) & 1) != 0;
        for (int i = 0; i < 8; i++)
            modules[8, size - 8 + i] = ((bits >> (7 - i)) & 1) != 0;
    }

    private static int ComputePenalty(bool[,] m)
    {
        int size = m.GetLength(0);
        int penalty = 0;

        // Rule 1: 5+ consecutive same-color modules in rows/cols
        for (int r = 0; r < size; r++)
        {
            int runRow = 1, runCol = 1;
            for (int c = 1; c < size; c++)
            {
                if (m[r, c] == m[r, c - 1]) runRow++;
                else { if (runRow >= 5) penalty += 3 + (runRow - 5); runRow = 1; }

                if (m[c, r] == m[c - 1, r]) runCol++;
                else { if (runCol >= 5) penalty += 3 + (runCol - 5); runCol = 1; }
            }
            if (runRow >= 5) penalty += 3 + (runRow - 5);
            if (runCol >= 5) penalty += 3 + (runCol - 5);
        }

        // Rule 2: 2x2 blocks
        for (int r = 0; r < size - 1; r++)
            for (int c = 0; c < size - 1; c++)
                if (m[r, c] == m[r, c + 1] && m[r, c] == m[r + 1, c] && m[r, c] == m[r + 1, c + 1])
                    penalty += 3;

        // Rule 3: finder-like 1:1:3:1:1 patterns
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c <= size - 11; c++)
            {
                if (IsFinderLikeRow(m, r, c)) penalty += 40;
                if (IsFinderLikeCol(m, c, r)) penalty += 40;
            }
        }

        // Rule 4: dark ratio deviation from 50%
        int dark = 0;
        for (int r = 0; r < size; r++)
            for (int c = 0; c < size; c++)
                if (m[r, c]) dark++;
        int percent = dark * 100 / (size * size);
        int dev = Math.Min(Math.Abs(percent - (percent / 5) * 5), Math.Abs(percent - ((percent / 5) + 1) * 5));
        _ = dev;
        penalty += (Math.Abs(percent - 50) / 5) * 10;

        return penalty;
    }

    private static bool IsFinderLikeRow(bool[,] m, int r, int c) =>
        (m[r, c] && !m[r, c + 1] && m[r, c + 2] && m[r, c + 3] && m[r, c + 4] && !m[r, c + 5] && m[r, c + 6]
         && !m[r, c + 7] && !m[r, c + 8] && !m[r, c + 9] && !m[r, c + 10])
        || (!m[r, c] && !m[r, c + 1] && !m[r, c + 2] && !m[r, c + 3]
            && m[r, c + 4] && !m[r, c + 5] && m[r, c + 6] && m[r, c + 7] && m[r, c + 8] && !m[r, c + 9] && m[r, c + 10]);

    private static bool IsFinderLikeCol(bool[,] m, int r, int c) =>
        (m[r, c] && !m[r + 1, c] && m[r + 2, c] && m[r + 3, c] && m[r + 4, c] && !m[r + 5, c] && m[r + 6, c]
         && !m[r + 7, c] && !m[r + 8, c] && !m[r + 9, c] && !m[r + 10, c])
        || (!m[r, c] && !m[r + 1, c] && !m[r + 2, c] && !m[r + 3, c]
            && m[r + 4, c] && !m[r + 5, c] && m[r + 6, c] && m[r + 7, c] && m[r + 8, c] && !m[r + 9, c] && m[r + 10, c]);

    private static byte[] BuildGfExp()
    {
        byte[] exp = new byte[512];
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            exp[i] = (byte)x;
            exp[i + 255] = (byte)x;
            x <<= 1;
            if ((x & 0x100) != 0)
                x ^= 0x11D;
        }
        return exp;
    }

    private static byte[] BuildGfLog(byte[] exp)
    {
        byte[] log = new byte[256];
        for (int i = 0; i < 255; i++)
            log[exp[i]] = (byte)i;
        return log;
    }

    private static byte GfMul(byte a, byte b) =>
        a == 0 || b == 0 ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];

    private static byte[] BuildRsGenerator(int ecCount)
    {
        byte[] poly = [1];
        for (int i = 0; i < ecCount; i++)
        {
            byte root = GfExp[i];
            byte[] next = new byte[poly.Length + 1];
            for (int j = 0; j < poly.Length; j++)
            {
                next[j] ^= poly[j];
                next[j + 1] ^= GfMul(poly[j], root);
            }
            poly = next;
        }
        return poly;
    }

    private static byte[] ComputeRsRemainder(byte[] data, byte[] gen, int ecCount)
    {
        byte[] rem = new byte[ecCount];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Buffer.BlockCopy(rem, 1, rem, 0, ecCount - 1);
            rem[ecCount - 1] = 0;
            if (factor != 0)
            {
                for (int i = 0; i < ecCount; i++)
                    rem[i] ^= GfMul(gen[i + 1], factor);
            }
        }
        return rem;
    }
}
