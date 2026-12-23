using System.IO;
using System.Text;
using System.Text.Json;

namespace RavenHud;

internal sealed record MapEntry(
    string Id,
    string RealmEn,
    string RealmRu,
    string NameEn,
    string NameRu,
    string[] Aliases,
    string Shape,
    int MainPos,
    int ShackPos,
    string NotesRu,
    string Anchor12Ru = "")
{
    public string DisplayName(bool russian) => russian ? NameRu : NameEn;
    public string DisplayRealm(bool russian) => russian ? RealmRu : RealmEn;
    public override string ToString() => $"{NameRu} ({NameEn})";
}

internal sealed class MapCatalog
{
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp"];
    private readonly List<MapEntry> entries = [];
    private readonly object fileCacheSync = new();
    private readonly Dictionary<string, string?> resolvedImageCache = new(StringComparer.OrdinalIgnoreCase);
    private string? cachedMapsDir;
    private bool fileCacheLoaded;
    private (string FullPath, string NormalizedStem)[] cachedMapFiles = [];

    public IReadOnlyList<MapEntry> Maps => entries;

    public void InvalidateCustomMapsCache()
    {
        lock (fileCacheSync)
        {
            cachedMapsDir = null;
            fileCacheLoaded = false;
            cachedMapFiles = [];
            resolvedImageCache.Clear();
        }
    }

    public static string GetDefaultCustomMapsDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RavenHud",
        "maps");

    public void EnsureLoaded(string? recognitionDir)
    {
        if (entries.Count > 0)
            return;

        if (string.IsNullOrWhiteSpace(recognitionDir))
            return;

        string jsonPath = Path.Combine(recognitionDir, "maps-catalog.json");
        if (!File.Exists(jsonPath))
            return;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
            foreach (JsonElement el in doc.RootElement.EnumerateArray())
            {
                string id = el.GetProperty("id").GetString() ?? "";
                string realmEn = el.GetProperty("realmEn").GetString() ?? "";
                string realmRu = el.GetProperty("realmRu").GetString() ?? realmEn;
                string nameEn = el.GetProperty("nameEn").GetString() ?? id;
                string nameRu = el.GetProperty("nameRu").GetString() ?? nameEn;
                string[] aliases = el.TryGetProperty("aliases", out JsonElement alEl)
                    ? alEl.EnumerateArray().Select(a => a.GetString() ?? "").Where(s => s.Length > 0).ToArray()
                    : [];
                string shape = el.TryGetProperty("shape", out JsonElement shEl) ? shEl.GetString() ?? "square" : "square";
                int mainPos = el.TryGetProperty("mainPos", out JsonElement mpEl) ? mpEl.GetInt32() : 12;
                int shackPos = el.TryGetProperty("shackPos", out JsonElement spEl) ? spEl.GetInt32() : 6;
                string notesRu = el.TryGetProperty("notesRu", out JsonElement nrEl) ? nrEl.GetString() ?? "" : "";
                string anchor12Ru = el.TryGetProperty("anchor12Ru", out JsonElement a12El) ? a12El.GetString() ?? "" : "";
                entries.Add(new MapEntry(id, realmEn, realmRu, nameEn, nameRu, aliases, shape, mainPos, shackPos, notesRu, anchor12Ru));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Не удалось загрузить каталог карт ({jsonPath}).", ex);
        }
    }

    public MapEntry? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        return entries.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public MapEntry? MatchFromOcrText(string? ocrText)
    {
        if (string.IsNullOrWhiteSpace(ocrText) || entries.Count == 0)
            return null;

        string norm = Normalize(ocrText);
        if (norm.Length < 4)
            return null;

        // 1. Exact substring match against full map names (longest first to prefer RPD East Wing over RPD)
        MapEntry? bestExact = null;
        int bestExactLen = 0;
        foreach (MapEntry map in entries)
        {
            foreach (string candidate in CandidateStrings(map))
            {
                if (candidate.Length >= 4 && norm.Contains(candidate, StringComparison.Ordinal) && candidate.Length > bestExactLen)
                {
                    bestExact = map;
                    bestExactLen = candidate.Length;
                }
            }
        }
        if (bestExact is not null)
            return bestExact;

        // 2. Fuzzy token + character similarity (tolerates 1-2 OCR misreads like 0/O or I/l)
        string[] ocrTokens = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        MapEntry? bestFuzzy = null;
        double bestScore = 0.0;

        foreach (MapEntry map in entries)
        {
            foreach (string candidate in CandidateStrings(map))
            {
                string[] candTokens = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (candTokens.Length == 0)
                    continue;

                double tokenHits = 0;
                foreach (string ct in candTokens)
                {
                    double bestTokenSim = 0;
                    foreach (string ot in ocrTokens)
                    {
                        double sim = Similarity(ct, ot);
                        if (sim > bestTokenSim)
                            bestTokenSim = sim;
                    }
                    if (bestTokenSim >= 0.72)
                        tokenHits += bestTokenSim;
                }

                double score = tokenHits / candTokens.Length;
                // Slight tie-breaker for more specific multi-word matches
                if (score > bestScore + 0.01 || (Math.Abs(score - bestScore) <= 0.01 && candidate.Length > (bestFuzzy?.NameEn.Length ?? 0)))
                {
                    bestScore = score;
                    bestFuzzy = map;
                }
            }
        }

        return bestScore >= 0.72 ? bestFuzzy : null;
    }

    public int CountCustomMapFiles(string? customMapsDir) =>
        EnsureCustomMapFilesLoaded(ResolveMapsDirectory(customMapsDir)).Length;

    public string? ResolveCustomMapImage(MapEntry map, string? customMapsDir)
    {
        string dir = ResolveMapsDirectory(customMapsDir);
        lock (fileCacheSync)
        {
            (string FullPath, string NormalizedStem)[] files = EnsureCustomMapFilesLoadedLocked(dir);
            if (files.Length == 0)
                return null;

            if (resolvedImageCache.TryGetValue(map.Id, out string? cached))
                return cached;

            string[] candidates = CandidateStrings(map).ToArray();
            string normId = Normalize(map.Id);
            string? bestPath = null;
            int bestRank = 0;

            for (int i = 0; i < files.Length; i++)
            {
                string file = files[i].FullPath;
                string stem = files[i].NormalizedStem;
                if (stem == normId || candidates.Any(c => c == stem))
                {
                    bestPath = file;
                    break;
                }

                foreach (string cand in candidates)
                {
                    if (cand.Length >= 5 && stem.Contains(cand, StringComparison.Ordinal) && cand.Length > bestRank)
                    {
                        bestRank = cand.Length;
                        bestPath = file;
                    }
                }
            }

            resolvedImageCache[map.Id] = bestPath;
            return bestPath;
        }
    }

    private (string FullPath, string NormalizedStem)[] EnsureCustomMapFilesLoaded(string dir)
    {
        lock (fileCacheSync)
            return EnsureCustomMapFilesLoadedLocked(dir);
    }

    private (string FullPath, string NormalizedStem)[] EnsureCustomMapFilesLoadedLocked(string dir)
    {
        if (fileCacheLoaded && string.Equals(cachedMapsDir, dir, StringComparison.OrdinalIgnoreCase))
            return cachedMapFiles;

        cachedMapsDir = dir;
        fileCacheLoaded = true;
        resolvedImageCache.Clear();

        if (!Directory.Exists(dir))
        {
            cachedMapFiles = [];
            return cachedMapFiles;
        }

        try
        {
            List<(string FullPath, string NormalizedStem)> files = [];
            foreach (string file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            {
                if (!IsImageFile(file))
                    continue;
                files.Add((file, Normalize(Path.GetFileNameWithoutExtension(file))));
            }
            cachedMapFiles = files.ToArray();
        }
        catch (Exception ex)
        {
            AppLogger.LogRateLimited("map-catalog-scan", $"Не удалось проиндексировать папку карт ({dir}).", ex);
            cachedMapFiles = [];
        }

        return cachedMapFiles;
    }

    public static string ResolveMapsDirectory(string? configuredDir) =>
        !string.IsNullOrWhiteSpace(configuredDir) ? configuredDir : GetDefaultCustomMapsDir();

    private static bool IsImageFile(string path)
    {
        string ext = Path.GetExtension(path);
        return ImageExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> CandidateStrings(MapEntry map)
    {
        yield return Normalize(map.NameEn);
        yield return Normalize(map.NameRu);
        foreach (string alias in map.Aliases)
            yield return Normalize(alias);
    }

    private static string Normalize(string input)
    {
        StringBuilder sb = new(input.Length);
        bool prevSpace = true;
        foreach (char ch in input.ToLowerInvariant())
        {
            if (ch is '\'' or '\u2019' or '\u2018' or '`')
                continue;
            if (char.IsLetterOrDigit(ch))
            {
                char mapped = ch switch
                {
                    'ё' => 'е',
                    'é' or 'è' or 'ê' or 'ë' => 'e',
                    'á' or 'à' or 'â' or 'ä' => 'a',
                    'ó' or 'ò' or 'ô' or 'ö' => 'o',
                    'ú' or 'ù' or 'û' or 'ü' => 'u',
                    _ => ch
                };
                sb.Append(mapped);
                prevSpace = false;
            }
            else if (!prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }
        return sb.ToString().Trim();
    }

    private static double Similarity(string a, string b)
    {
        if (a == b) return 1.0;
        int maxLen = Math.Max(a.Length, b.Length);
        if (maxLen == 0) return 0.0;
        int dist = Levenshtein(a, b);
        return 1.0 - (double)dist / maxLen;
    }

    private static int Levenshtein(string a, string b)
    {
        int n = a.Length, m = b.Length;
        int[] prev = new int[m + 1];
        int[] curr = new int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;
        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(prev[j] + 1, curr[j - 1] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[m];
    }
}
