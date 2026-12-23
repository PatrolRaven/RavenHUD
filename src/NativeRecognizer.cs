using System.Collections.Frozen;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RavenHud;

internal sealed class NativeRecognizer
{
    internal readonly record struct ViewportRect(int X, int Y, int Width, int Height);

    private const int GlyphSize = 48;
    private const int GlyphLen = GlyphSize * GlyphSize;
    private const uint VectorCacheMagic = 0x43564852; // "RHVC"
    private const int VectorCacheVersion = 1;
    private const int HeaderSearchDx = 100;
    private const int HeaderSearchDy = 70;
    private const int MarkerSearchDx = 82;
    private const int MarkerSearchDy = 62;
    private static readonly float[] DiamondMask = BuildDiamondMask();
    private static readonly float[] GaussKernel3 = BuildGauss3(0.5f);
    private static readonly (int dy, int dx)[] SlotShifts =
    [
        (-1, -1), (-1, 0), (-1, 1),
        (0, -1),  (0, 0),  (0, 1),
        (1, -1),  (1, 0),  (1, 1)
    ];

    private sealed record TemplatePatch(int ExpectedX, int ExpectedY, int Width, int Height, float[] ZeroMean, float Norm);
    private sealed record ColorPatch(int Width, int Height, float[] ZeroMean, float Norm);
    private sealed record PerkEntry(string Id, string? Name, string[] CandidateNames, float[] UnitVector);

    private int refWidth;
    private int refHeight;
    private int slotRadius;
    private (int x, int y)[] rowOrigins = [];
    private (int dx, int dy)[] slotOffsets = [];
    private TemplatePatch[] headers = [];
    private TemplatePatch? survivorMarker;
    private TemplatePatch? gearTemplate;
    private ColorPatch? auricTemplate;
    private PerkEntry[] perks = [];

    private sealed record IconIndexSnapshot(
        string? AssetsDir,
        FrozenDictionary<string, string> ByTemplateId,
        FrozenDictionary<string, string> ByName)
    {
        public static readonly IconIndexSnapshot Empty = new(
            null,
            FrozenDictionary<string, string>.Empty,
            FrozenDictionary<string, string>.Empty);
    }

    private IconIndexSnapshot iconIndex = IconIndexSnapshot.Empty;
    private FrozenDictionary<string, string> russianByEnglish = FrozenDictionary<string, string>.Empty;
    private readonly object sync = new();
    private readonly object iconSync = new();
    private readonly object ruSync = new();

    private string? loadedAssetsDir;
    private int russianNamesLoaded;

    private float[] headerRoiGray = [];
    private float[] markerRoiGray = [];
    private float[] gearRoiGray = [];
    private byte[] auricRoiBgra = [];
    private int[] sampleX0 = [];
    private int[] sampleX1 = [];
    private float[] sampleFx = [];
    private float[] sampleIx = [];

    public bool IsLoaded => survivorMarker is not null && perks.Length > 0;
    public int LoadedCatalogCount => perks.Length;

    public string? FindRecognitionDir()
    {
        foreach (string root in CandidateRoots())
        {
            string dir = Path.Combine(root, "recognition");
            if (File.Exists(Path.Combine(dir, "starter-profile.json")))
                return dir;
        }
        return null;
    }

    public string? FindAssetsPath(string? preferred)
    {
        if (!string.IsNullOrWhiteSpace(preferred) && HasRequiredAssets(preferred))
            return preferred;

        string localAssets = GetDefaultAssetsDir();
        if (HasRequiredAssets(localAssets))
            return localAssets;

        string tempAssets = Path.Combine(Path.GetTempPath(), "RavenHud-start");
        if (HasRequiredAssets(tempAssets))
            return tempAssets;

        return null;
    }

    public static string GetDefaultAssetsDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RavenHud", "assets");

    public static bool HasRequiredAssets(string dir) =>
        Directory.Exists(dir) && File.Exists(Path.Combine(dir, "match-details.png"));

    public void Invalidate()
    {
        lock (sync)
        {
            loadedAssetsDir = null;
            survivorMarker = null;
            perks = [];
        }
        Volatile.Write(ref iconIndex, IconIndexSnapshot.Empty);
    }

    public string TranslatePerkName(string englishName, bool useRussian)
    {
        if (!useRussian || string.IsNullOrWhiteSpace(englishName))
            return englishName;
        EnsureRussianNamesLoaded();
        FrozenDictionary<string, string> map = Volatile.Read(ref russianByEnglish);
        return map.TryGetValue(englishName, out string? ru) ? ru : englishName;
    }

    public string? ResolveLocalIconPath(PerkSlot slot, string? assetsDir)
    {
        if (string.IsNullOrWhiteSpace(assetsDir) || !Directory.Exists(assetsDir))
            return null;

        IconIndexSnapshot snap = Volatile.Read(ref iconIndex);
        if (!string.Equals(snap.AssetsDir, assetsDir, StringComparison.OrdinalIgnoreCase))
        {
            EnsureCatalogIconIndexOnly(assetsDir);
            snap = Volatile.Read(ref iconIndex);
        }

        if (!string.IsNullOrWhiteSpace(slot.TemplateId) && snap.ByTemplateId.TryGetValue(slot.TemplateId, out string? byId))
            return byId;
        if (!string.IsNullOrWhiteSpace(slot.Name) && snap.ByName.TryGetValue(slot.Name, out string? byName))
            return byName;
        foreach (string candidate in slot.CandidateNames)
        {
            if (snap.ByName.TryGetValue(candidate, out string? byCandidate))
                return byCandidate;
        }
        return null;
    }

    public (bool Ok, string Message) EnsureLoaded(string? preferredAssetsDir)
    {
        string? recDir = FindRecognitionDir();
        if (recDir is null)
            return (false, "Папка recognition/ с профилем не найдена.");

        string? assetsDir = FindAssetsPath(preferredAssetsDir);
        if (assetsDir is null)
            return (false, "Нужен эталонный скриншот match-details.png и каталог иконок (см. кнопку настройки).");

        lock (sync)
        {
            if (IsLoaded && string.Equals(loadedAssetsDir, assetsDir, StringComparison.OrdinalIgnoreCase))
                return (true, $"Готов ({perks.Length} эталонов)");

            try
            {
                LoadProfileAndCatalog(recDir, assetsDir);
                loadedAssetsDir = assetsDir;
                return (true, $"Готов ({perks.Length} эталонов)");
            }
            catch (Exception ex)
            {
                loadedAssetsDir = null;
                survivorMarker = null;
                perks = [];
                return (false, ex.Message);
            }
        }
    }

    public RecognitionOutcome RecognizeFile(string imagePath, string? preferredAssetsDir)
    {
        if (!File.Exists(imagePath))
            return new RecognitionOutcome(false, false, ScreenKind.Unknown, "Файл не найден.", null, ErrorText: "Файл не найден.");

        Stopwatch sw = Stopwatch.StartNew();
        (bool ok, string msg) = EnsureLoaded(preferredAssetsDir);
        if (!ok)
            return new RecognitionOutcome(false, false, ScreenKind.Unknown, msg, null, sw.ElapsedMilliseconds, msg);

        try
        {
            (byte[] bgra, int width, int height) = LoadImageBgra(imagePath);
            return RecognizeBgraInternal(bgra, width, height, Path.GetFileName(imagePath), sw, checkLobbyReset: true);
        }
        catch (Exception ex)
        {
            return new RecognitionOutcome(false, false, ScreenKind.Unknown, $"Ошибка чтения кадра: {ex.Message}", null, sw.ElapsedMilliseconds, ex.Message);
        }
    }

    public RecognitionOutcome RecognizeBgra(byte[] bgra, int width, int height, string? preferredAssetsDir, string sourceLabel = "WGC", bool checkLobbyReset = false)
    {
        Stopwatch sw = Stopwatch.StartNew();
        (bool ok, string msg) = EnsureLoaded(preferredAssetsDir);
        if (!ok)
            return new RecognitionOutcome(false, false, ScreenKind.Unknown, msg, null, sw.ElapsedMilliseconds, msg);

        return RecognizeBgraInternal(bgra, width, height, sourceLabel, sw, checkLobbyReset);
    }

    internal static ViewportRect? ComputeActive16By9Viewport(int srcW, int srcH)
    {
        if (srcW <= 0 || srcH <= 0)
            return null;

        double aspect = (double)srcW / srcH;
        if (aspect is >= 1.68 and <= 1.85)
            return srcH is >= 700 and <= 2400 ? new ViewportRect(0, 0, srcW, srcH) : null;

        if (aspect is > 1.85 and <= 2.60)
        {
            if (srcH is < 700 or > 2400)
                return null;
            int activeW = Math.Min(srcW, (int)Math.Round(srcH * 16.0 / 9.0));
            int cropX = (srcW - activeW) / 2;
            return new ViewportRect(cropX, 0, activeW, srcH);
        }

        if (aspect is >= 1.45 and < 1.68)
        {
            if (srcW < 1200 || srcH > 2600)
                return null;
            int activeH = Math.Min(srcH, (int)Math.Round(srcW * 9.0 / 16.0));
            int cropY = (srcH - activeH) / 2;
            return new ViewportRect(0, cropY, srcW, activeH);
        }

        return null;
    }

    private RecognitionOutcome RecognizeBgraInternal(byte[] srcBgra, int srcW, int srcH, string label, Stopwatch sw, bool checkLobbyReset)
    {
        lock (sync)
        {
            if (survivorMarker is null || perks.Length == 0 || headers.Length == 0)
                return new RecognitionOutcome(false, false, ScreenKind.Unknown, "Распознаватель не загружен.", null, sw.ElapsedMilliseconds);

            // Auto-normalize 16:9, 16:10 (letterbox), and 21:9 ultrawide (pillarbox) to the active 16:9 viewport.
            ViewportRect? activeViewport = ComputeActive16By9Viewport(srcW, srcH);
            if (activeViewport is null)
            {
                sw.Stop();
                return new RecognitionOutcome(true, false, ScreenKind.Unknown,
                    $"{label} · неподдерживаемая геометрия ({srcW}×{srcH})", null, sw.ElapsedMilliseconds);
            }

            ViewportRect vp = activeViewport.Value;
            bool needsCrop = vp.X != 0 || vp.Y != 0 || vp.Width != srcW || vp.Height != srcH;
            bool needsResize = Math.Abs(vp.Width - refWidth) > 140 || Math.Abs(vp.Height - refHeight) > 140;
            int normW = needsResize ? 2560 : vp.Width;
            int normH = needsResize ? 1440 : vp.Height;

            // Stage A: compute minimal bounding box covering all header search windows (~693x165 px) and convert only that ROI.
            int hMinX = normW, hMinY = normH, hMaxX = 0, hMaxY = 0;
            for (int i = 0; i < headers.Length; i++)
            {
                TemplatePatch tpl = headers[i];
                int left = Math.Max(0, tpl.ExpectedX - HeaderSearchDx);
                int top = Math.Max(0, tpl.ExpectedY - HeaderSearchDy);
                int right = Math.Min(normW, Math.Min(normW - tpl.Width, tpl.ExpectedX + HeaderSearchDx) + tpl.Width);
                int bottom = Math.Min(normH, Math.Min(normH - tpl.Height, tpl.ExpectedY + HeaderSearchDy) + tpl.Height);
                if (left < hMinX) hMinX = left;
                if (top < hMinY) hMinY = top;
                if (right > hMaxX) hMaxX = right;
                if (bottom > hMaxY) hMaxY = bottom;
            }

            int hRoiW = Math.Max(0, hMaxX - hMinX);
            int hRoiH = Math.Max(0, hMaxY - hMinY);
            bool headersOk = hRoiW > 0 && hRoiH > 0;
            (int x, int y, float score)[] hits = new (int, int, float)[headers.Length];
            if (headersOk)
            {
                ExtractGrayRoi(srcBgra, srcW, vp, normW, normH, needsResize, hMinX, hMinY, hRoiW, hRoiH, ref headerRoiGray);
                for (int i = 0; i < headers.Length; i++)
                {
                    (int hx, int hy, float hs) = AnchorGray(
                        headerRoiGray, hRoiW, hRoiH, headers[i],
                        headers[i].ExpectedX - hMinX, headers[i].ExpectedY - hMinY,
                        HeaderSearchDx, HeaderSearchDy);
                    hits[i] = (hx + hMinX, hy + hMinY, hs);
                }

                headersOk = hits.All(h => h.score >= 0.76f);
                if (headersOk)
                {
                    int minDx = hits.Select((h, i) => h.x - headers[i].ExpectedX).Min();
                    int maxDx = hits.Select((h, i) => h.x - headers[i].ExpectedX).Max();
                    int minDy = hits.Select((h, i) => h.y - headers[i].ExpectedY).Min();
                    int maxDy = hits.Select((h, i) => h.y - headers[i].ExpectedY).Max();
                    if (maxDx - minDx > 3 || maxDy - minDy > 3)
                        headersOk = false;
                }
            }

            if (!headersOk)
            {
                ScreenKind screen = DetectResetScreen(srcBgra, srcW, srcH, vp, normW, normH, needsResize, checkLobbyReset);
                sw.Stop();
                string msg = screen switch
                {
                    ScreenKind.Loading => "Экран загрузки",
                    ScreenKind.LobbyOrSummary => "Лобби или итоговый экран",
                    _ => $"{label} · Match Details не обнаружен"
                };
                return new RecognitionOutcome(true, false, screen, msg, null, sw.ElapsedMilliseconds);
            }

            // Stage B: search survivor row markers using only the compact vertical marker ROI.
            bool strictHeaders = hits.All(h => h.score >= 0.86f);
            int offsetX = (normW - refWidth) / 2;
            int offsetY = (normH - refHeight) / 2;
            int mMinX = normW, mMinY = normH, mMaxX = 0, mMaxY = 0;
            for (int i = 0; i < rowOrigins.Length; i++)
            {
                int expX = rowOrigins[i].x + offsetX;
                int expY = rowOrigins[i].y + offsetY;
                int left = Math.Max(0, expX - MarkerSearchDx);
                int top = Math.Max(0, expY - MarkerSearchDy);
                int right = Math.Min(normW, Math.Min(normW - survivorMarker.Width, expX + MarkerSearchDx) + survivorMarker.Width);
                int bottom = Math.Min(normH, Math.Min(normH - survivorMarker.Height, expY + MarkerSearchDy) + survivorMarker.Height);
                if (left < mMinX) mMinX = left;
                if (top < mMinY) mMinY = top;
                if (right > mMaxX) mMaxX = right;
                if (bottom > mMaxY) mMaxY = bottom;
            }

            int mRoiW = Math.Max(0, mMaxX - mMinX);
            int mRoiH = Math.Max(0, mMaxY - mMinY);
            List<(int rowIndex, int x, int y, float score, int dx, int dy)> foundRows = [];
            if (mRoiW > 0 && mRoiH > 0)
            {
                ExtractGrayRoi(srcBgra, srcW, vp, normW, normH, needsResize, mMinX, mMinY, mRoiW, mRoiH, ref markerRoiGray);
                for (int i = 0; i < rowOrigins.Length; i++)
                {
                    int rx = rowOrigins[i].x;
                    int ry = rowOrigins[i].y;
                    int expectedX = rx + offsetX;
                    int expectedY = ry + offsetY;
                    (int px, int py, float sc) = AnchorGray(
                        markerRoiGray, mRoiW, mRoiH, survivorMarker,
                        expectedX - mMinX, expectedY - mMinY,
                        MarkerSearchDx, MarkerSearchDy);
                    px += mMinX;
                    py += mMinY;
                    if (sc >= 0.80f)
                        foundRows.Add((i + 1, px, py, sc, px - rx, py - ry));
                }
            }

            if (foundRows.Count == 0)
            {
                sw.Stop();
                return new RecognitionOutcome(true, strictHeaders, strictHeaders ? ScreenKind.MatchDetails : ScreenKind.Gameplay,
                    strictHeaders ? $"{label} · Match Details (без сетки 1v4)" : $"{label} · Match Details не обнаружен",
                    null, sw.ElapsedMilliseconds);
            }

            static bool Agrees((int rowIndex, int x, int y, float score, int dx, int dy) a,
                               (int rowIndex, int x, int y, float score, int dx, int dy) b) =>
                Math.Abs(a.dx - b.dx) <= 3 && Math.Abs(a.dy - b.dy) <= 3;

            var origin = foundRows
                .OrderByDescending(r => foundRows.Count(o => Agrees(r, o)))
                .ThenByDescending(r => r.score)
                .First();

            if (foundRows.Count > 1 && foundRows.Count(o => Agrees(origin, o)) < 2)
            {
                sw.Stop();
                return new RecognitionOutcome(true, strictHeaders, strictHeaders ? ScreenKind.MatchDetails : ScreenKind.Gameplay,
                    $"{label} · Match Details (несогласованные строки)", null, sw.ElapsedMilliseconds);
            }
            if (foundRows.Count == 1 && (!strictHeaders || origin.score < 0.88f))
            {
                sw.Stop();
                return new RecognitionOutcome(true, strictHeaders, strictHeaders ? ScreenKind.MatchDetails : ScreenKind.Gameplay,
                    $"{label} · Match Details (слабый маркер)", null, sw.ElapsedMilliseconds);
            }

            // Only now normalize the active 16:9 viewport (for ClassifySlot and safe async OCR NormalizedFrameData).
            byte[] workBgra;
            byte[]? safeFrame;
            if (needsResize)
            {
                workBgra = ResizeBgraBilinear(srcBgra, srcW, vp, normW, normH);
                safeFrame = workBgra;
            }
            else if (needsCrop)
            {
                workBgra = CropBgra(srcBgra, srcW, vp);
                safeFrame = workBgra;
            }
            else
            {
                workBgra = srcBgra;
                safeFrame = null;
            }

            Dictionary<int, (int rowIndex, int x, int y, float score, int dx, int dy)> matched =
                foundRows.Where(r => Agrees(origin, r)).ToDictionary(r => r.rowIndex);

            List<PlayerRow> playerRows = [];
            List<(int RowNumber, int Rx, int Ry)> rowAnchors = [];
            int namedCount = 0;
            int candidateCount = 0;
            int emptyCount = 0;
            int totalSlots = 0;

            for (int i = 0; i < rowOrigins.Length; i++)
            {
                int rowNum = i + 1;
                bool inferred = !matched.TryGetValue(rowNum, out var hit);
                int rx = inferred ? rowOrigins[i].x + origin.dx : hit.x;
                int ry = inferred ? rowOrigins[i].y + origin.dy : hit.y;
                if (rx < 0 || ry < 0 || rx >= normW || ry >= normH)
                    continue;

                PerkSlot[] slots = new PerkSlot[slotOffsets.Length];
                for (int s = 0; s < slotOffsets.Length; s++)
                {
                    totalSlots++;
                    int cx = rx + slotOffsets[s].dx;
                    int cy = ry + slotOffsets[s].dy;
                    PerkSlot slot = ClassifySlot(workBgra, normW, normH, cx, cy);
                    slots[s] = slot;
                    if (slot.State == PerkSlotState.Perk) namedCount++;
                    else if (slot.State == PerkSlotState.Candidate) candidateCount++;
                    else if (slot.State == PerkSlotState.Empty) emptyCount++;
                }

                rowAnchors.Add((rowNum, rx, ry));
                playerRows.Add(new PlayerRow(rowNum, inferred, slots));
            }

            sw.Stop();
            int resolved = namedCount + candidateCount + emptyCount;
            if (resolved == 0)
                return new RecognitionOutcome(true, true, ScreenKind.MatchDetails, $"{label} · Match Details (перки скрыты)", null, sw.ElapsedMilliseconds);

            DateTime now = DateTime.Now;
            bool lowConf = resolved < (int)Math.Ceiling(totalSlots * 0.75);
            LiveStateKind stateKind = lowConf ? LiveStateKind.LowConfidence : LiveStateKind.Ready;
            string details = $"{namedCount}/{totalSlots} перков";
            if (candidateCount > 0) details += $" · {candidateCount} общ.";
            if (emptyCount > 0) details += $" · {emptyCount} пуст.";

            string badge = lowConf
                ? $"НИЗК. УВЕР. · {namedCount}/{totalSlots} · {now:HH:mm:ss}"
                : $"{namedCount}/{totalSlots} · {now:HH:mm:ss}";
            string status = lowConf
                ? $"Низкая уверенность ({details}, {sw.ElapsedMilliseconds} мс)"
                : $"Обновлено {now:HH:mm:ss} · {details} ({sw.ElapsedMilliseconds} мс)";

            // Guarantee the buffer passed to async OCR cannot be overwritten by a future WGC ping-pong capture.
            if (safeFrame is null)
            {
                safeFrame = new byte[checked(normW * normH * 4)];
                Buffer.BlockCopy(srcBgra, 0, safeFrame, 0, safeFrame.Length);
            }

            TeamSnapshot snapshot = new(false, stateKind, badge, status, playerRows.ToArray(), now);
            NormalizedFrameData normalizedFrame = new(safeFrame, normW, normH, rowAnchors.ToArray());
            return new RecognitionOutcome(true, true, ScreenKind.MatchDetails, status, snapshot, sw.ElapsedMilliseconds, NormalizedFrame: normalizedFrame);
        }
    }

    private PerkSlot ClassifySlot(byte[] bgra, int width, int height, int cx, int cy)
    {
        int x0 = cx - slotRadius;
        int y0 = cy - slotRadius;
        int size = slotRadius * 2;
        if (x0 < 0 || y0 < 0 || x0 + size > width || y0 + size > height)
            return new PerkSlot(PerkSlotState.Unknown, null, [], null, 0);

        float[] ink = ExtractGlyphFromBgraPatch(bgra, width, x0, y0, size, size, premultiplyAlpha: false);
        float inkSum = SimdSum(ink);
        if (inkSum < 24f)
        {
            if (IsConfidentlyEmptySlot(bgra, width, x0, y0, size))
                return new PerkSlot(PerkSlotState.Empty, null, [], null, 1.0);
            return new PerkSlot(PerkSlotState.Unknown, null, [], null, 0);
        }

        float norm = MathF.Sqrt(SimdSumOfSquares(ink));
        if (norm <= 1e-6f)
            return new PerkSlot(PerkSlotState.Unknown, null, [], null, 0);

        float[][] shifted = new float[SlotShifts.Length][];
        for (int s = 0; s < SlotShifts.Length; s++)
            shifted[s] = RollGlyph(ink, SlotShifts[s].dy, SlotShifts[s].dx, norm);

        Dictionary<string, (float score, int index)> bestByClass = new(StringComparer.Ordinal);
        for (int i = 0; i < perks.Length; i++)
        {
            float[] vec = perks[i].UnitVector;
            float maxSim = float.NegativeInfinity;
            for (int s = 0; s < shifted.Length; s++)
            {
                float dot = SimdDot(vec, shifted[s]);
                if (dot > maxSim) maxSim = dot;
            }
            string key = perks[i].Name ?? perks[i].Id;
            if (!bestByClass.TryGetValue(key, out var prev) || maxSim > prev.score)
                bestByClass[key] = (maxSim, i);
        }

        var ranked = bestByClass.Values.OrderByDescending(v => v.score).ToArray();
        if (ranked.Length == 0)
            return new PerkSlot(PerkSlotState.Unknown, null, [], null, 0);

        float score = ranked[0].score;
        int bestIdx = ranked[0].index;
        float secondScore = ranked.Length > 1 ? ranked[1].score : 0f;
        float margin = score - secondScore;
        float pairSim = ranked.Length > 1
            ? SimdDot(perks[bestIdx].UnitVector, perks[ranked[1].index].UnitVector)
            : 0f;
        float relativeMargin = margin / MathF.Max(1e-6f, 1f - pairSim);

        bool accepted =
            (score >= 0.87f && margin >= 0.10f)
            || (score >= 0.97f && margin >= 0.06f)
            || (score >= 0.87f && margin >= 0.04f && relativeMargin >= 0.45f)
            || (score >= 0.80f && margin >= 0.15f);

        if (!accepted)
            return new PerkSlot(PerkSlotState.Unknown, null, [], null, Math.Round(score, 3));

        PerkEntry best = perks[bestIdx];
        if (!string.IsNullOrWhiteSpace(best.Name))
            return new PerkSlot(PerkSlotState.Perk, best.Name, [], best.Id, Math.Round(score, 3));
        if (best.CandidateNames.Length > 0)
            return new PerkSlot(PerkSlotState.Candidate, null, best.CandidateNames, best.Id, Math.Round(score, 3));

        return new PerkSlot(PerkSlotState.Unknown, null, [], best.Id, Math.Round(score, 3));
    }

    private static bool IsConfidentlyEmptySlot(byte[] bgra, int width, int x0, int y0, int size)
    {
        float half = size * 0.5f;
        float innerLimit = size * 0.34f;
        float outerMin = size * 0.48f;

        float innerSum = 0f, innerSumSq = 0f, innerMax = 0f;
        int innerCount = 0, innerBright = 0;
        float outerSum = 0f;
        int outerCount = 0;

        for (int dy = 0; dy < size; dy++)
        {
            float ay = MathF.Abs((dy + 0.5f) - half);
            int rowOff = (y0 + dy) * width * 4;
            for (int dx = 0; dx < size; dx++)
            {
                float ax = MathF.Abs((dx + 0.5f) - half);
                float manhattan = ax + ay;
                int p = rowOff + (x0 + dx) * 4;
                float lum = (29 * bgra[p] + 150 * bgra[p + 1] + 77 * bgra[p + 2]) * (1f / 256f);

                if (manhattan < innerLimit)
                {
                    innerSum += lum;
                    innerSumSq += lum * lum;
                    innerCount++;
                    if (lum > innerMax) innerMax = lum;
                    if (lum >= 135f) innerBright++;
                }
                else if (manhattan >= outerMin)
                {
                    outerSum += lum;
                    outerCount++;
                }
            }
        }

        if (innerCount < 64 || outerCount < 32)
            return false;
        if (innerBright > 0 || innerMax > 125f)
            return false;

        float innerMean = innerSum / innerCount;
        float innerVar = MathF.Max(0f, innerSumSq / innerCount - innerMean * innerMean);
        float innerStd = MathF.Sqrt(innerVar);
        float outerMean = outerSum / outerCount;

        // Real empty diamonds show uniform translucent blue-gray fog (mean ~65-81, std ~2-6),
        // whereas opaque dark tooltip boxes sit near black (mean ~14-20, std ~13+).
        return innerStd <= 7.0f
            && innerMean is >= 30f and <= 118f
            && outerMean is >= 28f and <= 125f
            && MathF.Abs(outerMean - innerMean) <= 20f;
    }

    private ScreenKind DetectResetScreen(byte[] srcBgra, int srcW, int srcH, ViewportRect vp, int normW, int normH, bool needsResize, bool checkLobbyReset)
    {
        const int step = 16;
        int topEnd = (int)(srcH * 0.65);
        int totalAll = 0;
        int darkAll = 0;
        int totalTop = 0;
        int darkTop = 0;
        for (int y = 0; y < srcH; y += step)
        {
            bool inTop = y < topEnd;
            int rowOff = y * srcW * 4;
            for (int x = 0; x < srcW; x += step)
            {
                int p = rowOff + x * 4;
                int lum = (29 * srcBgra[p] + 150 * srcBgra[p + 1] + 77 * srcBgra[p + 2] + 128) >> 8;
                totalAll++;
                if (inTop) totalTop++;
                if (lum < 18)
                {
                    darkAll++;
                    if (inTop) darkTop++;
                }
            }
        }
        if (totalTop > 0 && totalAll > 0
            && (double)darkTop / totalTop >= 0.92
            && (double)darkAll / totalAll >= 0.88)
            return ScreenKind.Loading;

        if (!checkLobbyReset)
            return ScreenKind.Gameplay;

        if (gearTemplate is not null)
        {
            int y0 = (int)(normH * 0.88);
            int x0 = (int)(normW * 0.05);
            int x1 = (int)(normW * 0.45);
            int rw = x1 - x0;
            int rh = normH - y0;
            if (rw >= gearTemplate.Width && rh >= gearTemplate.Height)
            {
                ExtractGrayRoi(srcBgra, srcW, vp, normW, normH, needsResize, x0, y0, rw, rh, ref gearRoiGray);
                float sc = MatchTemplateRegionGray(gearRoiGray, rw, rh, gearTemplate, 0, 0, rw, rh);
                if (sc >= 0.75f)
                    return ScreenKind.LobbyOrSummary;
            }
        }
        if (auricTemplate is not null)
        {
            int y1 = (int)(normH * 0.14);
            int x0 = (int)(normW * 0.60);
            int rw = normW - x0;
            int rh = y1;
            if (rw >= auricTemplate.Width && rh >= auricTemplate.Height)
            {
                ExtractBgraRoi(srcBgra, srcW, vp, normW, normH, needsResize, x0, 0, rw, rh, ref auricRoiBgra);
                float sc = MatchTemplateRegionColor(auricRoiBgra, rw, rh, auricTemplate, 0, 0, rw, rh);
                if (sc >= 0.70f)
                    return ScreenKind.LobbyOrSummary;
            }
        }
        return ScreenKind.Gameplay;
    }

    private void LoadProfileAndCatalog(string recDir, string assetsDir)
    {
        using JsonDocument profileDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(recDir, "starter-profile.json"), Encoding.UTF8));
        JsonElement p = profileDoc.RootElement;
        refWidth = p.GetProperty("referenceSize")[0].GetInt32();
        refHeight = p.GetProperty("referenceSize")[1].GetInt32();
        slotRadius = p.GetProperty("slotRadius").GetInt32();

        rowOrigins = p.GetProperty("rowOrigins").EnumerateArray()
            .Select(e => (e[0].GetInt32(), e[1].GetInt32())).ToArray();
        slotOffsets = p.GetProperty("slotOffsets").EnumerateArray()
            .Select(e => (e[0].GetInt32(), e[1].GetInt32())).ToArray();

        string layoutFile = p.GetProperty("layoutSource").GetProperty("file").GetString()!;
        string layoutPath = Path.Combine(assetsDir, layoutFile);
        if (!File.Exists(layoutPath))
            throw new FileNotFoundException($"Не найден эталонный скриншот {layoutFile} в {assetsDir}.");

        (byte[] layoutBgra, int lw, int lh) = LoadImageBgra(layoutPath);
        int lx = 0, ly = 0;
        if (lw == refWidth && lh == refHeight)
        {
            lx = 0; ly = 0;
        }
        else if (lw == 2560 && lh == 1440)
        {
            lx = 20; ly = 0;
        }
        else
        {
            ViewportRect? vp = ComputeActive16By9Viewport(lw, lh);
            if (vp is null)
                throw new InvalidOperationException($"Эталонный скриншот match-details.png должен иметь соотношение 16:9, 16:10 или 21:9 (например 2560×1440, 1920×1080, 2560×1600, 3440×1440), получено {lw}×{lh}.");

            ViewportRect active = vp.Value;
            bool needsCrop = active.X != 0 || active.Y != 0 || active.Width != lw || active.Height != lh;
            if (active.Width == 2560 && active.Height == 1440)
            {
                if (needsCrop)
                    layoutBgra = CropBgra(layoutBgra, lw, active);
                lw = 2560; lh = 1440;
                lx = 20; ly = 0;
            }
            else
            {
                layoutBgra = ResizeBgraBilinear(layoutBgra, lw, active, 2560, 1440);
                lw = 2560; lh = 1440;
                lx = 20; ly = 0;
            }
        }

        float[] layoutGray = ConvertBgraToGray(layoutBgra, lw, lh);
        headers = p.GetProperty("header").EnumerateArray().Select(box =>
        {
            int bx = box[0].GetInt32();
            int by = box[1].GetInt32();
            int bw = box[2].GetInt32();
            int bh = box[3].GetInt32();
            return BuildGrayTemplate(layoutGray, lw, bx + lx, by + ly, bw, bh, bx, by);
        }).ToArray();

        JsonElement mBox = p.GetProperty("survivorMarker");
        survivorMarker = BuildGrayTemplate(layoutGray, lw,
            mBox[0].GetInt32() + lx, mBox[1].GetInt32() + ly,
            mBox[2].GetInt32(), mBox[3].GetInt32(),
            mBox[0].GetInt32(), mBox[1].GetInt32());

        // Optional lobby.png for lobby/scoreboard auto-reset
        gearTemplate = null;
        auricTemplate = null;
        string lobbyPath = Path.Combine(assetsDir, "lobby.png");
        if (File.Exists(lobbyPath))
        {
            try
            {
                (byte[] lobBgra, int lobW, int lobH) = LoadImageBgra(lobbyPath);
                if (lobH >= 1370 && lobW >= 2150)
                {
                    int dx = lobW == 2560 && lobH == 1440 ? 20 : 0;
                    int dyBot = lobW == 2560 && lobH == 1440 ? lobH - 1381 : 0;
                    float[] lobGray = ConvertBgraToGray(lobBgra, lobW, lobH);
                    gearTemplate = BuildGrayTemplate(lobGray, lobW, 464 + dx, 1310 + dyBot, 58, 58, 0, 0);
                    auricTemplate = BuildColorTemplate(lobBgra, lobW, 1874 + dx, 65, 36, 36);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Не удалось загрузить необязательный шаблон lobby.png ({lobbyPath}).", ex);
            }
        }

        List<PerkEntry> loadedPerks = [];
        Dictionary<string, string> localByTemplateId = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> localByName = new(StringComparer.OrdinalIgnoreCase);

        // Load optional extra templates from profile if their source PNGs exist
        Dictionary<string, (byte[] bgra, int w, int h)> extraSources = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement tmpl in p.GetProperty("templates").EnumerateArray())
        {
            if (tmpl.GetProperty("state").GetString() != "perk")
                continue;
            string file = tmpl.GetProperty("file").GetString()!;
            string full = Path.Combine(assetsDir, file);
            if (!File.Exists(full))
                continue;
            if (!extraSources.TryGetValue(full, out var src))
                extraSources[full] = src = LoadImageBgra(full);

            int cx = tmpl.GetProperty("center")[0].GetInt32();
            int cy = tmpl.GetProperty("center")[1].GetInt32();
            int rad = tmpl.GetProperty("radius").GetInt32();
            float[] glyph = ExtractGlyphFromBgraPatch(src.bgra, src.w, cx - rad, cy - rad, rad * 2, rad * 2, premultiplyAlpha: false);
            float[] unit = NormalizeUnit(glyph);
            loadedPerks.Add(new PerkEntry(
                tmpl.GetProperty("id").GetString()!,
                tmpl.GetProperty("name").GetString(),
                [],
                unit));
        }

        // Load full 179-icon catalog (using binary UnitVector cache when catalog JSON + file metadata match)
        string catalogPath = Path.Combine(recDir, p.GetProperty("catalog").GetString()!);
        string catalogDir = Path.Combine(assetsDir, "catalog");
        if (!Directory.Exists(catalogDir))
            throw new DirectoryNotFoundException("Каталог иконок (179 шт.) ещё не загружен. Нажми «Скачать каталог иконок».");

        byte[] catalogJsonBytes = File.ReadAllBytes(catalogPath);
        string catalogJsonSha = Convert.ToHexString(SHA256.HashData(catalogJsonBytes)).ToLowerInvariant();
        string fullCatalogDir = Path.GetFullPath(catalogDir);
        using JsonDocument catDoc = JsonDocument.Parse(catalogJsonBytes);

        List<CatalogItemMeta> catalogMeta = [];
        foreach (JsonElement item in catDoc.RootElement.GetProperty("perks").EnumerateArray())
        {
            string id = item.GetProperty("id").GetString()!;
            string image = item.GetProperty("image").GetString()!;
            string expectedHash = item.GetProperty("sha256").GetString()!;
            string? name = item.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() : null;
            string[] cands = item.TryGetProperty("candidateNames", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.Array
                ? cEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray()
                : [];

            string imgPath = Path.Combine(fullCatalogDir, image);
            if (!File.Exists(imgPath))
                throw new FileNotFoundException($"Не найден значок каталога: {image}. Нажми «Скачать каталог иконок».");

            FileInfo fi = new(imgPath);
            catalogMeta.Add(new CatalogItemMeta(id, name, cands, image, expectedHash, imgPath, fi.Length, fi.LastWriteTimeUtc.Ticks));
        }

        List<PerkEntry>? cachedEntries = TryLoadCatalogVectorCache(catalogJsonSha, fullCatalogDir, catalogMeta);
        if (cachedEntries is not null)
        {
            foreach (PerkEntry entry in cachedEntries)
                loadedPerks.Add(entry);
            foreach (CatalogItemMeta meta in catalogMeta)
                RegisterIconPath(meta, localByTemplateId, localByName);
        }
        else
        {
            List<PerkEntry> freshCatalogEntries = new(catalogMeta.Count);
            foreach (CatalogItemMeta meta in catalogMeta)
            {
                byte[] rawBytes = File.ReadAllBytes(meta.FullPath);
                string actualHash = Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant();
                if (!string.Equals(actualHash, meta.ExpectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Контрольная сумма SHA-256 не совпала для {meta.Image}.");

                (byte[] bgra, int cw, int ch) = DecodeBgraBytes(rawBytes);
                float[] glyph = ExtractGlyphFromBgraPatch(bgra, cw, 0, 0, cw, ch, premultiplyAlpha: true);
                PerkEntry entry = new(meta.Id, meta.Name, meta.CandidateNames, NormalizeUnit(glyph));
                freshCatalogEntries.Add(entry);
                loadedPerks.Add(entry);
                RegisterIconPath(meta, localByTemplateId, localByName);
            }
            TrySaveCatalogVectorCache(catalogJsonSha, fullCatalogDir, catalogMeta, freshCatalogEntries);
        }

        Volatile.Write(ref iconIndex, new IconIndexSnapshot(
            assetsDir,
            localByTemplateId.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            localByName.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)));
        perks = loadedPerks.ToArray();
    }

    private sealed record CatalogItemMeta(
        string Id,
        string? Name,
        string[] CandidateNames,
        string Image,
        string ExpectedHash,
        string FullPath,
        long FileLength,
        long LastWriteUtcTicks);

    private static string GetVectorCachePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RavenHud", "cache", "catalog-vectors.bin");

    private static void RegisterIconPath(CatalogItemMeta meta, Dictionary<string, string> byId, Dictionary<string, string> byName)
    {
        byId[meta.Id] = meta.FullPath;
        if (!string.IsNullOrWhiteSpace(meta.Name)) byName[meta.Name] = meta.FullPath;
        foreach (string c in meta.CandidateNames) byName[c] = meta.FullPath;
    }

    private static List<PerkEntry>? TryLoadCatalogVectorCache(string catalogJsonSha, string fullCatalogDir, List<CatalogItemMeta> expectedMeta)
    {
        string cachePath = GetVectorCachePath();
        if (!File.Exists(cachePath))
            return null;

        try
        {
            using FileStream fs = File.OpenRead(cachePath);
            using BinaryReader br = new(fs, Encoding.UTF8);
            if (br.ReadUInt32() != VectorCacheMagic) return null;
            if (br.ReadInt32() != VectorCacheVersion) return null;
            if (br.ReadInt32() != GlyphLen) return null;
            if (!string.Equals(br.ReadString(), catalogJsonSha, StringComparison.OrdinalIgnoreCase)) return null;
            if (!string.Equals(br.ReadString(), fullCatalogDir, StringComparison.OrdinalIgnoreCase)) return null;
            int count = br.ReadInt32();
            if (count != expectedMeta.Count) return null;

            List<PerkEntry> entries = new(count);
            for (int i = 0; i < count; i++)
            {
                CatalogItemMeta meta = expectedMeta[i];
                string id = br.ReadString();
                string image = br.ReadString();
                long fileLength = br.ReadInt64();
                long lastWriteTicks = br.ReadInt64();
                if (!string.Equals(id, meta.Id, StringComparison.Ordinal)
                    || !string.Equals(image, meta.Image, StringComparison.Ordinal)
                    || fileLength != meta.FileLength
                    || lastWriteTicks != meta.LastWriteUtcTicks)
                    return null;

                float[] unitVec = new float[GlyphLen];
                int byteLen = GlyphLen * sizeof(float);
                if (fs.Read(MemoryMarshal.AsBytes(unitVec.AsSpan())) != byteLen)
                    return null;

                entries.Add(new PerkEntry(meta.Id, meta.Name, meta.CandidateNames, unitVec));
            }
            return entries;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Кэш векторов каталога не прочитан ({cachePath}); будет пересобран.", ex);
            return null;
        }
    }

    private static void TrySaveCatalogVectorCache(string catalogJsonSha, string fullCatalogDir, List<CatalogItemMeta> metas, List<PerkEntry> entries)
    {
        try
        {
            string cachePath = GetVectorCachePath();
            string? dir = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            string tmpPath = cachePath + ".tmp";
            using (FileStream fs = File.Create(tmpPath))
            using (BinaryWriter bw = new(fs, Encoding.UTF8))
            {
                bw.Write(VectorCacheMagic);
                bw.Write(VectorCacheVersion);
                bw.Write(GlyphLen);
                bw.Write(catalogJsonSha);
                bw.Write(fullCatalogDir);
                bw.Write(entries.Count);
                for (int i = 0; i < entries.Count; i++)
                {
                    CatalogItemMeta meta = metas[i];
                    bw.Write(meta.Id);
                    bw.Write(meta.Image);
                    bw.Write(meta.FileLength);
                    bw.Write(meta.LastWriteUtcTicks);
                    bw.Flush();
                    fs.Write(MemoryMarshal.AsBytes(entries[i].UnitVector.AsSpan()));
                }
            }
            File.Move(tmpPath, cachePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Не удалось сохранить кэш векторов каталога.", ex);
        }
    }

    private void EnsureCatalogIconIndexOnly(string assetsDir)
    {
        lock (iconSync)
        {
            IconIndexSnapshot current = Volatile.Read(ref iconIndex);
            if (string.Equals(current.AssetsDir, assetsDir, StringComparison.OrdinalIgnoreCase))
                return;

            string? recDir = FindRecognitionDir();
            if (recDir is null) return;
            string catalogPath = Path.Combine(recDir, "survivor-catalog.json");
            string catalogDir = Path.Combine(assetsDir, "catalog");
            if (!File.Exists(catalogPath) || !Directory.Exists(catalogDir)) return;

            try
            {
                Dictionary<string, string> localByTemplateId = new(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> localByName = new(StringComparer.OrdinalIgnoreCase);
                using JsonDocument catDoc = JsonDocument.Parse(File.ReadAllText(catalogPath, Encoding.UTF8));
                foreach (JsonElement item in catDoc.RootElement.GetProperty("perks").EnumerateArray())
                {
                    string id = item.GetProperty("id").GetString()!;
                    string image = item.GetProperty("image").GetString()!;
                    string full = Path.Combine(catalogDir, image);
                    if (!File.Exists(full)) continue;
                    localByTemplateId[id] = full;
                    if (item.TryGetProperty("name", out JsonElement nEl) && nEl.GetString() is { Length: > 0 } n)
                        localByName[n] = full;
                    if (item.TryGetProperty("candidateNames", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement c in cEl.EnumerateArray())
                            if (c.GetString() is { Length: > 0 } cn) localByName[cn] = full;
                    }
                }
                Volatile.Write(ref iconIndex, new IconIndexSnapshot(
                    assetsDir,
                    localByTemplateId.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                    localByName.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)));
            }
            catch (Exception ex)
            {
                AppLogger.LogRateLimited("icon-index-only", $"Ошибка индексации значков каталога ({catalogDir}).", ex);
            }
        }
    }

    private void EnsureRussianNamesLoaded()
    {
        if (Volatile.Read(ref russianNamesLoaded) != 0)
            return;

        lock (ruSync)
        {
            if (Volatile.Read(ref russianNamesLoaded) != 0)
                return;

            string? recDir = FindRecognitionDir();
            if (recDir is null)
            {
                Volatile.Write(ref russianNamesLoaded, 1);
                return;
            }
            string dictPath = Path.Combine(recDir, "perk-names-ru.json");
            if (!File.Exists(dictPath))
            {
                Volatile.Write(ref russianNamesLoaded, 1);
                return;
            }
            try
            {
                Dictionary<string, string>? map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(dictPath, Encoding.UTF8));
                if (map is not null)
                {
                    Dictionary<string, string> local = new(StringComparer.OrdinalIgnoreCase);
                    foreach ((string en, string ru) in map)
                        if (!string.IsNullOrWhiteSpace(en) && !string.IsNullOrWhiteSpace(ru))
                            local[en] = ru;
                    Volatile.Write(ref russianByEnglish, local.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase));
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Не удалось загрузить словарь переводов перков ({dictPath}).", ex);
            }
            finally
            {
                Volatile.Write(ref russianNamesLoaded, 1);
            }
        }
    }

    private static (byte[] bgra, int width, int height) LoadImageBgra(string path) =>
        DecodeBgraBytes(File.ReadAllBytes(path));

    private static (byte[] bgra, int width, int height) DecodeBgraBytes(byte[] bytes)
    {
        using MemoryStream ms = new(bytes);
        BitmapDecoder decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource frame = decoder.Frames[0];
        FormatConvertedBitmap bgra = new(frame, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        byte[] pixels = new byte[w * h * 4];
        bgra.CopyPixels(pixels, w * 4, 0);
        return (pixels, w, h);
    }

    private void EnsureSampleXTable(int vpX, int vpW, int normW, int roiX, int roiW)
    {
        if (sampleX0.Length < roiW)
        {
            sampleX0 = new int[roiW];
            sampleX1 = new int[roiW];
            sampleFx = new float[roiW];
            sampleIx = new float[roiW];
        }
        int maxSrcX = vpX + vpW - 1;
        float scaleX = (float)vpW / normW;
        for (int x = 0; x < roiW; x++)
        {
            float sx = vpX + (roiX + x + 0.5f) * scaleX - 0.5f;
            int x0 = Math.Clamp((int)MathF.Floor(sx), vpX, maxSrcX);
            int x1 = Math.Min(x0 + 1, maxSrcX);
            float fx = Math.Clamp(sx - x0, 0f, 1f);
            sampleX0[x] = x0 * 4;
            sampleX1[x] = x1 * 4;
            sampleFx[x] = fx;
            sampleIx[x] = 1f - fx;
        }
    }

    private void ExtractGrayRoi(byte[] src, int srcW, ViewportRect vp, int normW, int normH, bool needsResize,
        int roiX, int roiY, int roiW, int roiH, ref float[] dst)
    {
        int len = roiW * roiH;
        if (dst.Length < len)
            dst = new float[len];

        if (!needsResize)
        {
            for (int y = 0; y < roiH; y++)
            {
                int srcRow = ((vp.Y + roiY + y) * srcW + (vp.X + roiX)) * 4;
                int dstRow = y * roiW;
                for (int x = 0; x < roiW; x++)
                {
                    int p = srcRow + x * 4;
                    dst[dstRow + x] = (29 * src[p] + 150 * src[p + 1] + 77 * src[p + 2] + 128) >> 8;
                }
            }
            return;
        }

        EnsureSampleXTable(vp.X, vp.Width, normW, roiX, roiW);
        int maxSrcY = vp.Y + vp.Height - 1;
        float scaleY = (float)vp.Height / normH;
        for (int y = 0; y < roiH; y++)
        {
            float sy = vp.Y + (roiY + y + 0.5f) * scaleY - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(sy), vp.Y, maxSrcY);
            int y1 = Math.Min(y0 + 1, maxSrcY);
            float fy = Math.Clamp(sy - y0, 0f, 1f);
            float iy = 1f - fy;
            int row0 = y0 * srcW * 4;
            int row1 = y1 * srcW * 4;
            int dstRow = y * roiW;

            for (int x = 0; x < roiW; x++)
            {
                int ox0 = sampleX0[x];
                int ox1 = sampleX1[x];
                float fx = sampleFx[x];
                float ix = sampleIx[x];
                int i00 = row0 + ox0;
                int i10 = row0 + ox1;
                int i01 = row1 + ox0;
                int i11 = row1 + ox1;

                float w00 = ix * iy, w10 = fx * iy, w01 = ix * fy, w11 = fx * fy;
                byte b = (byte)(src[i00] * w00 + src[i10] * w10 + src[i01] * w01 + src[i11] * w11 + 0.5f);
                byte g = (byte)(src[i00 + 1] * w00 + src[i10 + 1] * w10 + src[i01 + 1] * w01 + src[i11 + 1] * w11 + 0.5f);
                byte r = (byte)(src[i00 + 2] * w00 + src[i10 + 2] * w10 + src[i01 + 2] * w01 + src[i11 + 2] * w11 + 0.5f);
                dst[dstRow + x] = (29 * b + 150 * g + 77 * r + 128) >> 8;
            }
        }
    }

    private void ExtractBgraRoi(byte[] src, int srcW, ViewportRect vp, int normW, int normH, bool needsResize,
        int roiX, int roiY, int roiW, int roiH, ref byte[] dst)
    {
        int rowBytes = roiW * 4;
        int len = rowBytes * roiH;
        if (dst.Length < len)
            dst = new byte[len];

        if (!needsResize)
        {
            for (int y = 0; y < roiH; y++)
            {
                int srcOff = ((vp.Y + roiY + y) * srcW + (vp.X + roiX)) * 4;
                Buffer.BlockCopy(src, srcOff, dst, y * rowBytes, rowBytes);
            }
            return;
        }

        EnsureSampleXTable(vp.X, vp.Width, normW, roiX, roiW);
        int maxSrcY = vp.Y + vp.Height - 1;
        float scaleY = (float)vp.Height / normH;
        for (int y = 0; y < roiH; y++)
        {
            float sy = vp.Y + (roiY + y + 0.5f) * scaleY - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(sy), vp.Y, maxSrcY);
            int y1 = Math.Min(y0 + 1, maxSrcY);
            float fy = Math.Clamp(sy - y0, 0f, 1f);
            float iy = 1f - fy;
            int row0 = y0 * srcW * 4;
            int row1 = y1 * srcW * 4;
            int dRow = y * rowBytes;

            for (int x = 0; x < roiW; x++)
            {
                int ox0 = sampleX0[x];
                int ox1 = sampleX1[x];
                float fx = sampleFx[x];
                float ix = sampleIx[x];
                int i00 = row0 + ox0;
                int i10 = row0 + ox1;
                int i01 = row1 + ox0;
                int i11 = row1 + ox1;
                int di = dRow + x * 4;

                float w00 = ix * iy, w10 = fx * iy, w01 = ix * fy, w11 = fx * fy;
                dst[di] = (byte)(src[i00] * w00 + src[i10] * w10 + src[i01] * w01 + src[i11] * w11 + 0.5f);
                dst[di + 1] = (byte)(src[i00 + 1] * w00 + src[i10 + 1] * w10 + src[i01 + 1] * w01 + src[i11 + 1] * w11 + 0.5f);
                dst[di + 2] = (byte)(src[i00 + 2] * w00 + src[i10 + 2] * w10 + src[i01 + 2] * w01 + src[i11 + 2] * w11 + 0.5f);
                dst[di + 3] = 255;
            }
        }
    }

    private static byte[] CropBgra(byte[] src, int sw, ViewportRect vp)
    {
        int rowBytes = vp.Width * 4;
        byte[] dst = new byte[checked(rowBytes * vp.Height)];
        for (int y = 0; y < vp.Height; y++)
        {
            int srcOff = ((vp.Y + y) * sw + vp.X) * 4;
            Buffer.BlockCopy(src, srcOff, dst, y * rowBytes, rowBytes);
        }
        return dst;
    }

    private static byte[] ResizeBgraBilinear(byte[] src, int sw, ViewportRect vp, int dw, int dh)
    {
        byte[] dst = new byte[checked(dw * dh * 4)];
        int maxSrcX = vp.X + vp.Width - 1;
        int maxSrcY = vp.Y + vp.Height - 1;
        float scaleX = (float)vp.Width / dw;
        float scaleY = (float)vp.Height / dh;
        int[] x0Off = new int[dw];
        int[] x1Off = new int[dw];
        float[] fxs = new float[dw];
        float[] ixs = new float[dw];
        for (int x = 0; x < dw; x++)
        {
            float sx = vp.X + (x + 0.5f) * scaleX - 0.5f;
            int x0 = Math.Clamp((int)MathF.Floor(sx), vp.X, maxSrcX);
            int x1 = Math.Min(x0 + 1, maxSrcX);
            float fx = Math.Clamp(sx - x0, 0f, 1f);
            x0Off[x] = x0 * 4;
            x1Off[x] = x1 * 4;
            fxs[x] = fx;
            ixs[x] = 1f - fx;
        }
        for (int y = 0; y < dh; y++)
        {
            float sy = vp.Y + (y + 0.5f) * scaleY - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(sy), vp.Y, maxSrcY);
            int y1 = Math.Min(y0 + 1, maxSrcY);
            float fy = Math.Clamp(sy - y0, 0f, 1f);
            float iy = 1f - fy;
            int row0 = y0 * sw * 4;
            int row1 = y1 * sw * 4;
            int dRow = y * dw * 4;

            for (int x = 0; x < dw; x++)
            {
                int i00 = row0 + x0Off[x];
                int i10 = row0 + x1Off[x];
                int i01 = row1 + x0Off[x];
                int i11 = row1 + x1Off[x];
                int di = dRow + x * 4;

                float fx = fxs[x], ix = ixs[x];
                float w00 = ix * iy, w10 = fx * iy, w01 = ix * fy, w11 = fx * fy;
                dst[di] = (byte)(src[i00] * w00 + src[i10] * w10 + src[i01] * w01 + src[i11] * w11 + 0.5f);
                dst[di + 1] = (byte)(src[i00 + 1] * w00 + src[i10 + 1] * w10 + src[i01 + 1] * w01 + src[i11 + 1] * w11 + 0.5f);
                dst[di + 2] = (byte)(src[i00 + 2] * w00 + src[i10 + 2] * w10 + src[i01 + 2] * w01 + src[i11 + 2] * w11 + 0.5f);
                dst[di + 3] = 255;
            }
        }
        return dst;
    }

    private static float[] ConvertBgraToGray(byte[] bgra, int width, int height)
    {
        float[] gray = new float[width * height];
        for (int i = 0, p = 0; i < gray.Length; i++, p += 4)
            gray[i] = (29 * bgra[p] + 150 * bgra[p + 1] + 77 * bgra[p + 2] + 128) >> 8;
        return gray;
    }

    private static TemplatePatch BuildGrayTemplate(float[] gray, int stride, int x, int y, int w, int h, int expX, int expY)
    {
        float[] vals = new float[w * h];
        for (int r = 0; r < h; r++)
            Array.Copy(gray, (y + r) * stride + x, vals, r * w, w);
        float mean = SimdSum(vals) / vals.Length;
        for (int i = 0; i < vals.Length; i++)
            vals[i] -= mean;
        float norm = MathF.Sqrt(SimdSumOfSquares(vals));
        return new TemplatePatch(expX, expY, w, h, vals, norm);
    }

    private static ColorPatch BuildColorTemplate(byte[] bgra, int stride, int x, int y, int w, int h)
    {
        float[] vals = new float[w * h * 3];
        int k = 0;
        for (int r = 0; r < h; r++)
        {
            int rowOff = ((y + r) * stride + x) * 4;
            for (int c = 0; c < w; c++)
            {
                int p = rowOff + c * 4;
                vals[k++] = bgra[p];
                vals[k++] = bgra[p + 1];
                vals[k++] = bgra[p + 2];
            }
        }
        // Per-channel mean subtraction matches OpenCV 3-channel TM_CCOEFF_NORMED!
        for (int ch = 0; ch < 3; ch++)
        {
            float sum = 0;
            for (int i = ch; i < vals.Length; i += 3) sum += vals[i];
            float mean = sum / (w * h);
            for (int i = ch; i < vals.Length; i += 3) vals[i] -= mean;
        }
        float norm = MathF.Sqrt(SimdSumOfSquares(vals));
        return new ColorPatch(w, h, vals, norm);
    }

    private static (int x, int y, float score) AnchorGray(float[] gray, int imgW, int imgH, TemplatePatch tpl, int expX, int expY, int dx, int dy)
    {
        int left = Math.Max(0, expX - dx);
        int top = Math.Max(0, expY - dy);
        int right = Math.Min(imgW - tpl.Width, expX + dx);
        int bottom = Math.Min(imgH - tpl.Height, expY + dy);
        if (right < left || bottom < top || tpl.Norm <= 1e-6f)
            return (expX, expY, 0f);

        // 2px coarse scan followed by 1px refinement around the top coarse hit.
        int bestX = left, bestY = top;
        float bestScore = float.NegativeInfinity;
        for (int y = top; y <= bottom; y += 2)
        {
            for (int x = left; x <= right; x += 2)
            {
                float sc = NccGrayAt(gray, imgW, tpl, x, y);
                if (sc > bestScore) { bestScore = sc; bestX = x; bestY = y; }
            }
        }

        int rLeft = Math.Max(left, bestX - 2);
        int rRight = Math.Min(right, bestX + 2);
        int rTop = Math.Max(top, bestY - 2);
        int rBottom = Math.Min(bottom, bestY + 2);
        for (int y = rTop; y <= rBottom; y++)
        {
            for (int x = rLeft; x <= rRight; x++)
            {
                float sc = NccGrayAt(gray, imgW, tpl, x, y);
                if (sc > bestScore) { bestScore = sc; bestX = x; bestY = y; }
            }
        }
        return (bestX, bestY, bestScore);
    }

    private static float MatchTemplateRegionGray(float[] gray, int imgW, int imgH, TemplatePatch tpl, int rx, int ry, int rw, int rh)
    {
        int right = Math.Min(imgW - tpl.Width, rx + rw - tpl.Width);
        int bottom = Math.Min(imgH - tpl.Height, ry + rh - tpl.Height);
        if (right < rx || bottom < ry || tpl.Norm <= 1e-6f) return 0f;
        int bestX = rx, bestY = ry;
        float best = float.NegativeInfinity;
        for (int y = ry; y <= bottom; y += 2)
        {
            for (int x = rx; x <= right; x += 2)
            {
                float sc = NccGrayAt(gray, imgW, tpl, x, y);
                if (sc > best) { best = sc; bestX = x; bestY = y; }
            }
        }
        for (int y = Math.Max(ry, bestY - 2); y <= Math.Min(bottom, bestY + 2); y++)
        {
            for (int x = Math.Max(rx, bestX - 2); x <= Math.Min(right, bestX + 2); x++)
            {
                float sc = NccGrayAt(gray, imgW, tpl, x, y);
                if (sc > best) best = sc;
            }
        }
        return best;
    }

    private static float MatchTemplateRegionColor(byte[] bgra, int imgW, int imgH, ColorPatch tpl, int rx, int ry, int rw, int rh)
    {
        int right = Math.Min(imgW - tpl.Width, rx + rw - tpl.Width);
        int bottom = Math.Min(imgH - tpl.Height, ry + rh - tpl.Height);
        if (right < rx || bottom < ry || tpl.Norm <= 1e-6f) return 0f;
        int bestX = rx, bestY = ry;
        float best = float.NegativeInfinity;
        for (int y = ry; y <= bottom; y += 3)
        {
            for (int x = rx; x <= right; x += 3)
            {
                float sc = NccColorAt(bgra, imgW, tpl, x, y);
                if (sc > best) { best = sc; bestX = x; bestY = y; }
            }
        }
        for (int y = Math.Max(ry, bestY - 3); y <= Math.Min(bottom, bestY + 3); y++)
        {
            for (int x = Math.Max(rx, bestX - 3); x <= Math.Min(right, bestX + 3); x++)
            {
                float sc = NccColorAt(bgra, imgW, tpl, x, y);
                if (sc > best) best = sc;
            }
        }
        return best;
    }

    private static float NccGrayAt(float[] gray, int imgW, TemplatePatch tpl, int x, int y)
    {
        int tw = tpl.Width, th = tpl.Height;
        float dot = 0f, sum = 0f, sumSq = 0f;
        ReadOnlySpan<float> graySpan = gray;
        ReadOnlySpan<float> tplSpan = tpl.ZeroMean;
        for (int r = 0; r < th; r++)
        {
            ReadOnlySpan<float> gRow = graySpan.Slice((y + r) * imgW + x, tw);
            ReadOnlySpan<float> tRow = tplSpan.Slice(r * tw, tw);
            dot += SimdDot(gRow, tRow);
            sum += SimdSum(gRow);
            sumSq += SimdSumOfSquares(gRow);
        }
        float n = tw * th;
        float var = sumSq - (sum * sum) / n;
        if (var <= 1e-3f) return 0f;
        return dot / (MathF.Sqrt(var) * tpl.Norm);
    }

    private static float NccColorAt(byte[] bgra, int imgW, ColorPatch tpl, int x, int y)
    {
        int tw = tpl.Width, th = tpl.Height;
        float dot = 0f;
        float sum0 = 0f, sum1 = 0f, sum2 = 0f;
        float sq0 = 0f, sq1 = 0f, sq2 = 0f;
        float[] t = tpl.ZeroMean;
        int k = 0;
        for (int r = 0; r < th; r++)
        {
            int rowOff = ((y + r) * imgW + x) * 4;
            for (int c = 0; c < tw; c++)
            {
                int p = rowOff + c * 4;
                float b = bgra[p], g = bgra[p + 1], rd = bgra[p + 2];
                dot += b * t[k++] + g * t[k++] + rd * t[k++];
                sum0 += b; sum1 += g; sum2 += rd;
                sq0 += b * b; sq1 += g * g; sq2 += rd * rd;
            }
        }
        float n = tw * th;
        float var = (sq0 - sum0 * sum0 / n) + (sq1 - sum1 * sum1 / n) + (sq2 - sum2 * sum2 / n);
        if (var <= 1e-3f) return 0f;
        return dot / (MathF.Sqrt(var) * tpl.Norm);
    }

    private static float[] ExtractGlyphFromBgraPatch(byte[] bgra, int stride, int x0, int y0, int pw, int ph, bool premultiplyAlpha)
    {
        // Step 1: min(B, G, R) neutral channel
        float[] neutral = new float[pw * ph];
        for (int r = 0; r < ph; r++)
        {
            int rowOff = ((y0 + r) * stride + x0) * 4;
            int nRow = r * pw;
            for (int c = 0; c < pw; c++)
            {
                int p = rowOff + c * 4;
                int b = bgra[p], g = bgra[p + 1], rd = bgra[p + 2];
                if (premultiplyAlpha)
                {
                    int a = bgra[p + 3];
                    b = (b * a) / 255;
                    g = (g * a) / 255;
                    rd = (rd * a) / 255;
                }
                neutral[nRow + c] = Math.Min(b, Math.Min(g, rd));
            }
        }

        // Step 2: INTER_AREA box-filter resize to 48 x 48
        float[] small = ResizeArea(neutral, pw, ph, GlyphSize, GlyphSize);

        // Step 3: Threshold & diamond mask
        for (int i = 0; i < GlyphLen; i++)
        {
            float v = (small[i] - 120f) / 100f;
            if (v < 0f) v = 0f;
            else if (v > 1f) v = 1f;
            small[i] = v * DiamondMask[i];
        }

        // Step 4: GaussianBlur(3x3, sigma=0.5)
        return GaussianBlur3x3(small, GlyphSize, GlyphSize);
    }

    private static float[] ResizeArea(float[] src, int sw, int sh, int dw, int dh)
    {
        float[] dst = new float[dw * dh];
        float scaleX = (float)sw / dw;
        float scaleY = (float)sh / dh;
        for (int dy = 0; dy < dh; dy++)
        {
            float sy0 = dy * scaleY;
            float sy1 = (dy + 1) * scaleY;
            int iy0 = (int)MathF.Floor(sy0);
            int iy1 = Math.Min(sh - 1, (int)MathF.Ceiling(sy1) - 1);
            for (int dx = 0; dx < dw; dx++)
            {
                float sx0 = dx * scaleX;
                float sx1 = (dx + 1) * scaleX;
                int ix0 = (int)MathF.Floor(sx0);
                int ix1 = Math.Min(sw - 1, (int)MathF.Ceiling(sx1) - 1);
                float sum = 0f, wSum = 0f;
                for (int sy = iy0; sy <= iy1; sy++)
                {
                    float wy = MathF.Min(sy + 1, sy1) - MathF.Max(sy, sy0);
                    int sRow = sy * sw;
                    for (int sx = ix0; sx <= ix1; sx++)
                    {
                        float wx = MathF.Min(sx + 1, sx1) - MathF.Max(sx, sx0);
                        float w = wx * wy;
                        sum += src[sRow + sx] * w;
                        wSum += w;
                    }
                }
                dst[dy * dw + dx] = wSum > 0f ? sum / wSum : 0f;
            }
        }
        return dst;
    }

    private static float[] GaussianBlur3x3(float[] src, int w, int h)
    {
        float k0 = GaussKernel3[0], k1 = GaussKernel3[1], k2 = GaussKernel3[2];
        float[] tmp = new float[w * h];
        float[] dst = new float[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int xm = x == 0 ? 1 : x - 1;
                int xp = x == w - 1 ? w - 2 : x + 1;
                tmp[row + x] = src[row + xm] * k0 + src[row + x] * k1 + src[row + xp] * k2;
            }
        }
        for (int y = 0; y < h; y++)
        {
            int ym = (y == 0 ? 1 : y - 1) * w;
            int yc = y * w;
            int yp = (y == h - 1 ? h - 2 : y + 1) * w;
            for (int x = 0; x < w; x++)
                dst[yc + x] = tmp[ym + x] * k0 + tmp[yc + x] * k1 + tmp[yp + x] * k2;
        }
        return dst;
    }

    private static float[] RollGlyph(float[] src, int dy, int dx, float invNormDivisor)
    {
        float[] dst = new float[GlyphLen];
        float inv = 1f / invNormDivisor;
        for (int y = 0; y < GlyphSize; y++)
        {
            int sy = (y - dy + GlyphSize) % GlyphSize;
            int dRow = y * GlyphSize;
            int sRow = sy * GlyphSize;
            for (int x = 0; x < GlyphSize; x++)
            {
                int sx = (x - dx + GlyphSize) % GlyphSize;
                dst[dRow + x] = src[sRow + sx] * inv;
            }
        }
        return dst;
    }

    private static float[] NormalizeUnit(float[] vec)
    {
        float norm = MathF.Sqrt(SimdSumOfSquares(vec));
        if (norm <= 1e-6f) throw new InvalidOperationException("Perk template has no visible glyph.");
        float[] unit = new float[vec.Length];
        float inv = 1f / norm;
        for (int i = 0; i < vec.Length; i++)
            unit[i] = vec[i] * inv;
        return unit;
    }

    private static float SimdDot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int i = 0;
        int step = Vector<float>.Count;
        Vector<float> acc = Vector<float>.Zero;
        for (; i <= a.Length - step; i += step)
            acc += new Vector<float>(a.Slice(i, step)) * new Vector<float>(b.Slice(i, step));
        float sum = Vector.Sum(acc);
        for (; i < a.Length; i++)
            sum += a[i] * b[i];
        return sum;
    }

    private static float SimdSum(ReadOnlySpan<float> a)
    {
        int i = 0;
        int step = Vector<float>.Count;
        Vector<float> acc = Vector<float>.Zero;
        for (; i <= a.Length - step; i += step)
            acc += new Vector<float>(a.Slice(i, step));
        float sum = Vector.Sum(acc);
        for (; i < a.Length; i++)
            sum += a[i];
        return sum;
    }

    private static float SimdSumOfSquares(ReadOnlySpan<float> a)
    {
        int i = 0;
        int step = Vector<float>.Count;
        Vector<float> acc = Vector<float>.Zero;
        for (; i <= a.Length - step; i += step)
        {
            Vector<float> v = new(a.Slice(i, step));
            acc += v * v;
        }
        float sum = Vector.Sum(acc);
        for (; i < a.Length; i++)
            sum += a[i] * a[i];
        return sum;
    }

    private static float[] BuildDiamondMask()
    {
        float[] mask = new float[GlyphLen];
        for (int y = 0; y < GlyphSize; y++)
        {
            float ay = MathF.Abs(y - 23.5f);
            for (int x = 0; x < GlyphSize; x++)
                mask[y * GlyphSize + x] = ay + MathF.Abs(x - 23.5f) < 20f ? 1f : 0f;
        }
        return mask;
    }

    private static float[] BuildGauss3(float sigma)
    {
        float w0 = MathF.Exp(-1f / (2f * sigma * sigma));
        float w1 = 1f;
        float sum = w0 + w1 + w0;
        return [w0 / sum, w1 / sum, w0 / sum];
    }

    private static IEnumerable<string> CandidateRoots()
    {
        string? current = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrWhiteSpace(current); i++)
        {
            yield return current;
            current = Directory.GetParent(current)?.FullName;
        }
        yield return Environment.CurrentDirectory;
    }
}
