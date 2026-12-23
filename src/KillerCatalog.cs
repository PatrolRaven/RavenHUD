using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RavenHud;

internal sealed record KillerEntry(
    string Id,
    string NameEn,
    string NameRu,
    string[] Aliases,
    string Speed,
    string TerrorRadius,
    string TipRu)
{
    public string DisplayName(bool russian) => russian ? NameRu : NameEn;
    public string StatsText => $"{Speed} · {TerrorRadius}";
    public override string ToString() => $"{NameRu} ({NameEn})";
}

internal sealed partial class KillerCatalog
{
    private readonly List<KillerEntry> entries = [];

    public IReadOnlyList<KillerEntry> Killers => entries;

    public void EnsureLoaded(string? recognitionDir)
    {
        if (entries.Count > 0 || string.IsNullOrWhiteSpace(recognitionDir))
            return;

        string jsonPath = Path.Combine(recognitionDir, "killers-catalog.json");
        if (!File.Exists(jsonPath))
            return;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
            foreach (JsonElement el in doc.RootElement.EnumerateArray())
            {
                string id = el.GetProperty("id").GetString() ?? "";
                string nameEn = el.GetProperty("nameEn").GetString() ?? id;
                string nameRu = el.GetProperty("nameRu").GetString() ?? nameEn;
                string[] aliases = el.TryGetProperty("aliases", out JsonElement alEl)
                    ? alEl.EnumerateArray().Select(a => a.GetString() ?? "").Where(s => s.Length > 0).ToArray()
                    : [];
                string speed = el.GetProperty("speed").GetString() ?? "";
                string terrorRadius = el.GetProperty("terrorRadius").GetString() ?? "";
                string tipRu = el.GetProperty("tipRu").GetString() ?? "";
                entries.Add(new KillerEntry(id, nameEn, nameRu, aliases, speed, terrorRadius, tipRu));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Не удалось загрузить справочник убийц ({jsonPath}).", ex);
        }
    }

    public KillerEntry? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        return entries.FirstOrDefault(k => string.Equals(k.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public KillerEntry? MatchFromOcrText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || entries.Count == 0)
            return null;

        string withoutPing = PingRegex().Replace(raw, "").Trim();
        if (string.IsNullOrWhiteSpace(withoutPing))
            return null;

        // Ignore pure numeric / ms strings (e.g., "60 ms", "164", "ms")
        if (PurePingOrDigitsRegex().IsMatch(withoutPing))
            return null;

        string normFull = Normalize(withoutPing);
        if (normFull.Length < 4)
            return null;

        bool hasThePrefix = normFull.StartsWith("the ", StringComparison.Ordinal);
        string normCore = hasThePrefix ? normFull[4..].TrimStart() : normFull;
        if (normCore.Length < 3 || (!hasThePrefix && normCore.Length < 4))
            return null;

        // 1. Exact match against nameEn, nameRu, aliases (with or without leading "the ").
        foreach (KillerEntry killer in entries)
        {
            foreach (string cand in CandidateStrings(killer))
            {
                if (normFull == cand || normCore == StripLeadingThe(cand))
                    return killer;
            }
        }

        // 2. Prefix expansion for truncated strings like "THE DEATHSLI..." -> "The Deathslinger".
        if (normCore.Length >= 5)
        {
            KillerEntry? bestPrefix = null;
            int bestCandLen = int.MaxValue;
            int prefixHits = 0;
            foreach (KillerEntry killer in entries)
            {
                bool matchedKiller = false;
                foreach (string cand in CandidateStrings(killer))
                {
                    string candCore = StripLeadingThe(cand);
                    if (candCore.Length >= normCore.Length && candCore.StartsWith(normCore, StringComparison.Ordinal))
                    {
                        matchedKiller = true;
                        if (candCore.Length < bestCandLen)
                        {
                            bestCandLen = candCore.Length;
                            bestPrefix = killer;
                        }
                    }
                }
                if (matchedKiller)
                    prefixHits++;
            }
            if (prefixHits == 1 && bestPrefix is not null)
                return bestPrefix;
        }

        // 3. Fuzzy match tolerating 1-2 OCR typos (only on strings of sufficient length to avoid false positives).
        if (normCore.Length < 4)
            return null;

        KillerEntry? bestFuzzy = null;
        double bestScore = 0.0;
        int bestDist = int.MaxValue;

        foreach (KillerEntry killer in entries)
        {
            foreach (string cand in CandidateStrings(killer))
            {
                string candCore = StripLeadingThe(cand);
                if (candCore.Length < 4)
                    continue;

                int dist = Levenshtein(normCore, candCore);
                int maxLen = Math.Max(normCore.Length, candCore.Length);
                double sim = 1.0 - (double)dist / maxLen;
                int allowedDist = candCore.Length >= 7 ? 2 : 1;

                if (dist <= allowedDist && sim >= 0.75 && (sim > bestScore || (Math.Abs(sim - bestScore) <= 0.001 && dist < bestDist)))
                {
                    bestScore = sim;
                    bestDist = dist;
                    bestFuzzy = killer;
                }
            }
        }

        return bestFuzzy;
    }

    private static IEnumerable<string> CandidateStrings(KillerEntry killer)
    {
        yield return Normalize(killer.NameEn);
        yield return Normalize(killer.NameRu);
        foreach (string alias in killer.Aliases)
        {
            string norm = Normalize(alias);
            if (norm.Length > 0)
                yield return norm;
        }
    }

    private static string StripLeadingThe(string value) =>
        value.StartsWith("the ", StringComparison.Ordinal) ? value[4..].TrimStart() : value;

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
                    'ō' or 'ó' or 'ò' or 'ô' or 'ö' => 'o',
                    'é' or 'è' or 'ê' or 'ë' => 'e',
                    'á' or 'à' or 'â' or 'ä' => 'a',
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

    [GeneratedRegex(@"\s*\b\d{1,4}\s*m[s5]\b.*$", RegexOptions.IgnoreCase)]
    private static partial Regex PingRegex();

    [GeneratedRegex(@"^[\s\d\.\-_,:;]+(?:m[s5])?$", RegexOptions.IgnoreCase)]
    private static partial Regex PurePingOrDigitsRegex();
}
