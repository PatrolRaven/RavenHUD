using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RavenHud;

internal sealed class NativeRecognizer
{
    private const int GlyphSize = 48;
    private const int GlyphLen = GlyphSize * GlyphSize;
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

    private readonly Dictionary<string, string> iconByTemplateId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> iconByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> russianByEnglish = new(StringComparer.OrdinalIgnoreCase);
    private readonly object sync = new();

    private string? loadedAssetsDir;
    private bool russianNamesLoaded;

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
    }

    public string TranslatePerkName(string englishName, bool useRussian)
    {
        if (!useRussian || string.IsNullOrWhiteSpace(englishName))
            return englishName;
        EnsureRussianNamesLoaded();
        return russianByEnglish.TryGetValue(englishName, out string? ru) ? ru : englishName;
    }

    public string? ResolveLocalIconPath(PerkSlot slot, string? assetsDir)
    {
        if (string.IsNullOrWhiteSpace(assetsDir) || !Directory.Exists(assetsDir))
            return null;

        if (!string.Equals(loadedAssetsDir, assetsDir, StringComparison.OrdinalIgnoreCase))
            EnsureCatalogIconIndexOnly(assetsDir);

        if (!string.IsNullOrWhiteSpace(slot.TemplateId) && iconByTemplateId.TryGetValue(slot.TemplateId, out string? byId))
            return byId;
        if (!string.IsNullOrWhiteSpace(slot.Name) && iconByName.TryGetValue(slot.Name, out string? byName))
            return byName;
        foreach (string candidate in slot.CandidateNames)
        {
            if (iconByName.TryGetValue(candidate, out string? byCandidate))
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
            return RecognizeBgraInternal(bgra, width, height, Path.GetFileName(imagePath), sw);
        }
        catch (Exception ex)
        {
            return new RecognitionOutcome(false, false, ScreenKind.Unknown, $"Ошибка чтения кадра: {ex.Message}", null, sw.ElapsedMilliseconds, ex.Message);
        }
    }

    public RecognitionOutcome RecognizeBgra(byte[] bgra, int width, int height, string? preferredAssetsDir, string sourceLabel = "WGC")
    {
        Stopwatch sw = Stopwatch.StartNew();
        (bool ok, string msg) = EnsureLoaded(preferredAssetsDir);
        if (!ok)
            return new RecognitionOutcome(false, false, ScreenKind.Unknown, msg, null, sw.ElapsedMilliseconds, msg);

        return RecognizeBgraInternal(bgra, width, height, sourceLabel, sw);
    }

    private RecognitionOutcome RecognizeBgraInternal(byte[] bgra, int width, int height, string label, Stopwatch sw)
    {
        lock (sync)
        {
            if (survivorMarker is null || perks.Length == 0)
                return new RecognitionOutcome(false, false, ScreenKind.Unknown, "Распознаватель не загружен.", null, sw.ElapsedMilliseconds);

            // Auto-normalize 16:9 resolutions (e.g. 1080p, 4K) to native 2560x1440 profile geometry!
            if (Math.Abs(width - refWidth) > 140 || Math.Abs(height - refHeight) > 140)
            {
                double aspect = (double)width / Math.Max(1, height);
                if (aspect is >= 1.68 and <= 1.85 && height is >= 700 and <= 2400)
                {
                    bgra = ResizeBgraBilinear(bgra, width, height, 2560, 1440);
                    width = 2560;
                    height = 1440;
                }
                else
                {
                    sw.Stop();
                    return new RecognitionOutcome(true, false, ScreenKind.Unknown,
                        $"{label} · неподдерживаемая геометрия ({width}×{height})", null, sw.ElapsedMilliseconds);
                }
            }

            float[] gray = ConvertBgraToGray(bgra, width, height);

            (int x, int y, float score)[] hits = new (int, int, float)[headers.Length];
            for (int i = 0; i < headers.Length; i++)
                hits[i] = AnchorGray(gray, width, height, headers[i], headers[i].ExpectedX, headers[i].ExpectedY, 100, 70);

            bool headersOk = hits.All(h => h.score >= 0.76f);
            if (headersOk)
            {
                int minDx = hits.Select((h, i) => h.x - headers[i].ExpectedX).Min();
                int maxDx = hits.Select((h, i) => h.x - headers[i].ExpectedX).Max();
                int minDy = hits.Select((h, i) => h.y - headers[i].ExpectedY).Min();
                int maxDy = hits.Select((h, i) => h.y - headers[i].ExpectedY).Max();
                if (maxDx - minDx > 3 || maxDy - minDy > 3)
                    headersOk = false;
            }

            if (!headersOk)
            {
                ScreenKind screen = DetectResetScreen(bgra, gray, width, height);
                sw.Stop();
                string msg = screen switch
                {
                    ScreenKind.Loading => "Экран загрузки",
                    ScreenKind.LobbyOrSummary => "Лобби или итоговый экран",
                    _ => $"{label} · Match Details не обнаружен"
                };
                return new RecognitionOutcome(true, false, screen, msg, null, sw.ElapsedMilliseconds);
            }

            bool strictHeaders = hits.All(h => h.score >= 0.86f);
            List<(int rowIndex, int x, int y, float score, int dx, int dy)> foundRows = [];
            for (int i = 0; i < rowOrigins.Length; i++)
            {
                int rx = rowOrigins[i].x;
                int ry = rowOrigins[i].y;
                int expectedX = rx + (width - refWidth) / 2;
                int expectedY = ry + (height - refHeight) / 2;
                (int px, int py, float sc) = AnchorGray(gray, width, height, survivorMarker, expectedX, expectedY, 82, 62);
                if (sc >= 0.80f)
                    foundRows.Add((i + 1, px, py, sc, px - rx, py - ry));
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
                if (rx < 0 || ry < 0 || rx >= width || ry >= height)
                    continue;

                PerkSlot[] slots = new PerkSlot[slotOffsets.Length];
                for (int s = 0; s < slotOffsets.Length; s++)
                {
                    totalSlots++;
                    int cx = rx + slotOffsets[s].dx;
                    int cy = ry + slotOffsets[s].dy;
                    PerkSlot slot = ClassifySlot(bgra, width, height, cx, cy);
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

            TeamSnapshot snapshot = new(false, stateKind, badge, status, playerRows.ToArray(), now);
            NormalizedFrameData normalizedFrame = new(bgra, width, height, rowAnchors.ToArray());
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
            return new PerkSlot(PerkSlotState.Unknown, null, [], null, 0);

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

    private ScreenKind DetectResetScreen(byte[] bgra, float[] gray, int width, int height)
    {
        int topEnd = (int)(height * 0.65);
        int darkAll = 0;
        int darkTop = 0;
        int topPixels = topEnd * width;
        for (int i = 0; i < gray.Length; i++)
        {
            if (gray[i] < 18f)
            {
                darkAll++;
                if (i < topPixels) darkTop++;
            }
        }
        if ((double)darkTop / Math.Max(1, topPixels) >= 0.92 && (double)darkAll / Math.Max(1, gray.Length) >= 0.88)
            return ScreenKind.Loading;

        if (gearTemplate is not null)
        {
            int y0 = (int)(height * 0.88);
            int x0 = (int)(width * 0.05);
            int x1 = (int)(width * 0.45);
            float sc = MatchTemplateRegionGray(gray, width, height, gearTemplate, x0, y0, x1 - x0, height - y0);
            if (sc >= 0.75f)
                return ScreenKind.LobbyOrSummary;
        }
        if (auricTemplate is not null)
        {
            int y1 = (int)(height * 0.14);
            int x0 = (int)(width * 0.60);
            float sc = MatchTemplateRegionColor(bgra, width, height, auricTemplate, x0, 0, width - x0, y1);
            if (sc >= 0.70f)
                return ScreenKind.LobbyOrSummary;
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
            double aspect = (double)lw / Math.Max(1, lh);
            if (aspect is >= 1.68 and <= 1.85 && lh is >= 700 and <= 2400)
            {
                layoutBgra = ResizeBgraBilinear(layoutBgra, lw, lh, 2560, 1440);
                lw = 2560; lh = 1440;
                lx = 20; ly = 0;
            }
            else
            {
                throw new InvalidOperationException($"Эталонный скриншот match-details.png должен иметь соотношение 16:9 (например 2560×1440 или 1920×1080), получено {lw}×{lh}.");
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
            catch { }
        }

        List<PerkEntry> loadedPerks = [];
        iconByTemplateId.Clear();
        iconByName.Clear();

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

        // Load full 179-icon catalog
        string catalogPath = Path.Combine(recDir, p.GetProperty("catalog").GetString()!);
        string catalogDir = Path.Combine(assetsDir, "catalog");
        if (!Directory.Exists(catalogDir))
            throw new DirectoryNotFoundException("Каталог иконок (179 шт.) ещё не загружен. Нажми «Скачать каталог иконок».");

        using JsonDocument catDoc = JsonDocument.Parse(File.ReadAllText(catalogPath, Encoding.UTF8));
        foreach (JsonElement item in catDoc.RootElement.GetProperty("perks").EnumerateArray())
        {
            string id = item.GetProperty("id").GetString()!;
            string image = item.GetProperty("image").GetString()!;
            string expectedHash = item.GetProperty("sha256").GetString()!;
            string? name = item.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() : null;
            string[] cands = item.TryGetProperty("candidateNames", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.Array
                ? cEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray()
                : [];

            string imgPath = Path.Combine(catalogDir, image);
            if (!File.Exists(imgPath))
                throw new FileNotFoundException($"Не найден значок каталога: {image}. Нажми «Скачать каталог иконок».");

            byte[] rawBytes = File.ReadAllBytes(imgPath);
            string actualHash = Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant();
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Контрольная сумма SHA-256 не совпала для {image}.");

            (byte[] bgra, int cw, int ch) = DecodeBgraBytes(rawBytes);
            float[] glyph = ExtractGlyphFromBgraPatch(bgra, cw, 0, 0, cw, ch, premultiplyAlpha: true);
            loadedPerks.Add(new PerkEntry(id, name, cands, NormalizeUnit(glyph)));

            iconByTemplateId[id] = imgPath;
            if (!string.IsNullOrWhiteSpace(name)) iconByName[name] = imgPath;
            foreach (string c in cands) iconByName[c] = imgPath;
        }

        perks = loadedPerks.ToArray();
    }

    private void EnsureCatalogIconIndexOnly(string assetsDir)
    {
        string? recDir = FindRecognitionDir();
        if (recDir is null) return;
        string catalogPath = Path.Combine(recDir, "survivor-catalog.json");
        string catalogDir = Path.Combine(assetsDir, "catalog");
        if (!File.Exists(catalogPath) || !Directory.Exists(catalogDir)) return;

        try
        {
            using JsonDocument catDoc = JsonDocument.Parse(File.ReadAllText(catalogPath, Encoding.UTF8));
            foreach (JsonElement item in catDoc.RootElement.GetProperty("perks").EnumerateArray())
            {
                string id = item.GetProperty("id").GetString()!;
                string image = item.GetProperty("image").GetString()!;
                string full = Path.Combine(catalogDir, image);
                if (!File.Exists(full)) continue;
                iconByTemplateId[id] = full;
                if (item.TryGetProperty("name", out JsonElement nEl) && nEl.GetString() is { Length: > 0 } n)
                    iconByName[n] = full;
                if (item.TryGetProperty("candidateNames", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement c in cEl.EnumerateArray())
                        if (c.GetString() is { Length: > 0 } cn) iconByName[cn] = full;
                }
            }
        }
        catch { }
    }

    private void EnsureRussianNamesLoaded()
    {
        if (russianNamesLoaded) return;
        russianNamesLoaded = true;
        string? recDir = FindRecognitionDir();
        if (recDir is null) return;
        string dictPath = Path.Combine(recDir, "perk-names-ru.json");
        if (!File.Exists(dictPath)) return;
        try
        {
            Dictionary<string, string>? map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(dictPath, Encoding.UTF8));
            if (map is not null)
            {
                foreach ((string en, string ru) in map)
                    if (!string.IsNullOrWhiteSpace(en) && !string.IsNullOrWhiteSpace(ru))
                        russianByEnglish[en] = ru;
            }
        }
        catch { }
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

    private static byte[] ResizeBgraBilinear(byte[] src, int sw, int sh, int dw, int dh)
    {
        byte[] dst = new byte[dw * dh * 4];
        float scaleX = (float)sw / dw;
        float scaleY = (float)sh / dh;
        for (int y = 0; y < dh; y++)
        {
            float sy = (y + 0.5f) * scaleY - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(sy), 0, sh - 1);
            int y1 = Math.Min(y0 + 1, sh - 1);
            float fy = Math.Clamp(sy - y0, 0f, 1f);
            float iy = 1f - fy;
            int row0 = y0 * sw * 4;
            int row1 = y1 * sw * 4;
            int dRow = y * dw * 4;

            for (int x = 0; x < dw; x++)
            {
                float sx = (x + 0.5f) * scaleX - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(sx), 0, sw - 1);
                int x1 = Math.Min(x0 + 1, sw - 1);
                float fx = Math.Clamp(sx - x0, 0f, 1f);
                float ix = 1f - fx;

                int i00 = row0 + x0 * 4;
                int i10 = row0 + x1 * 4;
                int i01 = row1 + x0 * 4;
                int i11 = row1 + x1 * 4;
                int di = dRow + x * 4;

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
