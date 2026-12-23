using System.Text;

namespace RavenHud;

internal static class SnapshotMerger
{
    internal static bool IsNewMatch(TeamSnapshot current, TeamSnapshot incoming)
    {
        if (current.IsDemo || current.Rows.Length == 0 || incoming.Rows.Length == 0)
            return false;

        Dictionary<int, PlayerRow> curByRow = current.Rows.ToDictionary(r => r.RowNumber);
        int perkDisagreements = 0;
        int identityDisagreements = 0;
        foreach (PlayerRow incRow in incoming.Rows)
        {
            if (!curByRow.TryGetValue(incRow.RowNumber, out PlayerRow? curRow))
                continue;

            int count = Math.Min(curRow.Slots.Length, incRow.Slots.Length);
            for (int s = 0; s < count; s++)
            {
                PerkSlot cs = curRow.Slots[s];
                PerkSlot ins = incRow.Slots[s];
                if (IsConfidentSlot(cs) && IsConfidentSlot(ins) && !SameSlotIdentity(cs, ins))
                    perkDisagreements++;
            }

            if (NamesConfidentlyDiffer(curRow.CharacterName, incRow.CharacterName, minLength: 4))
                identityDisagreements++;
            if (NamesConfidentlyDiffer(curRow.PlayerName, incRow.PlayerName, minLength: 3))
                identityDisagreements++;
        }

        return perkDisagreements >= 2 || identityDisagreements >= 2;
    }

    internal static TeamSnapshot MergeWithPreviousMatchSnapshot(TeamSnapshot current, TeamSnapshot incoming)
    {
        if (current.IsDemo || current.Rows.Length == 0 || incoming.Rows.Length == 0)
            return incoming;

        if (IsNewMatch(current, incoming))
            return incoming;

        Dictionary<int, PlayerRow> curByRow = current.Rows.ToDictionary(r => r.RowNumber);
        Dictionary<int, PlayerRow> incByRow = incoming.Rows.ToDictionary(r => r.RowNumber);

        // Same match: merge slot-by-slot and name-by-name so hover tooltips in Tab never erase known perks/names
        int[] allRowNums = curByRow.Keys.Union(incByRow.Keys).OrderBy(n => n).ToArray();
        List<PlayerRow> mergedRows = [];
        int namedCount = 0;
        int candidateCount = 0;
        int emptyCount = 0;
        int totalSlots = 0;

        foreach (int rowNum in allRowNums)
        {
            bool hasCur = curByRow.TryGetValue(rowNum, out PlayerRow? curRow);
            bool hasInc = incByRow.TryGetValue(rowNum, out PlayerRow? incRow);

            if (hasCur && !hasInc)
            {
                mergedRows.Add(curRow!);
                CountSlots(curRow!.Slots, ref namedCount, ref candidateCount, ref emptyCount, ref totalSlots);
                continue;
            }
            if (!hasCur && hasInc)
            {
                mergedRows.Add(incRow!);
                CountSlots(incRow!.Slots, ref namedCount, ref candidateCount, ref emptyCount, ref totalSlots);
                continue;
            }

            int slotLen = Math.Max(curRow!.Slots.Length, incRow!.Slots.Length);
            PerkSlot[] mergedSlots = new PerkSlot[slotLen];
            int incKnown = incRow.Slots.Count(IsConfidentSlot);
            int curKnown = curRow.Slots.Count(IsConfidentSlot);
            bool rowLooksOccluded = incKnown < curKnown;

            for (int s = 0; s < slotLen; s++)
            {
                PerkSlot? cs = s < curRow.Slots.Length ? curRow.Slots[s] : null;
                PerkSlot? ins = s < incRow.Slots.Length ? incRow.Slots[s] : null;
                if (cs is null) mergedSlots[s] = ins!;
                else if (ins is null) mergedSlots[s] = cs;
                else if (ins.State == PerkSlotState.Unknown && cs.State != PerkSlotState.Unknown)
                    mergedSlots[s] = cs;
                else if (IsConfidentSlot(ins) && (!IsConfidentSlot(cs) || ins.Score >= cs.Score - 0.02))
                    mergedSlots[s] = ins;
                else
                    mergedSlots[s] = cs;
            }

            string? charName = PickBetterName(curRow.CharacterName, incRow.CharacterName, rowLooksOccluded);
            string? playerName = PickBetterName(curRow.PlayerName, incRow.PlayerName, rowLooksOccluded);
            PlayerRow mergedRow = new(rowNum, curRow.Inferred && incRow.Inferred, mergedSlots, charName, playerName);
            mergedRows.Add(mergedRow);
            CountSlots(mergedSlots, ref namedCount, ref candidateCount, ref emptyCount, ref totalSlots);
        }

        int resolved = namedCount + candidateCount + emptyCount;
        bool lowConf = resolved < (int)Math.Ceiling(totalSlots * 0.75);
        LiveStateKind stateKind = lowConf ? LiveStateKind.LowConfidence : LiveStateKind.Ready;
        DateTime ts = incoming.UpdatedAt ?? DateTime.Now;
        string details = $"{namedCount}/{totalSlots} перков";
        if (candidateCount > 0) details += $" · {candidateCount} общ.";
        if (emptyCount > 0) details += $" · {emptyCount} пуст.";
        string badge = lowConf
            ? $"НИЗК. УВЕР. · {namedCount}/{totalSlots} · {ts:HH:mm:ss}"
            : $"{namedCount}/{totalSlots} · {ts:HH:mm:ss}";
        string status = lowConf
            ? $"Низкая уверенность ({details})"
            : $"Обновлено {ts:HH:mm:ss} · {details}";

        string? killerId = !string.IsNullOrWhiteSpace(incoming.KillerId) ? incoming.KillerId : current.KillerId;
        return new TeamSnapshot(false, stateKind, badge, status, mergedRows.ToArray(), ts, killerId);
    }

    internal static bool SnapshotsHaveSameContent(TeamSnapshot a, TeamSnapshot b)
    {
        if (a.IsDemo != b.IsDemo
            || a.Rows.Length != b.Rows.Length
            || !string.Equals(a.KillerId, b.KillerId, StringComparison.OrdinalIgnoreCase))
            return false;

        for (int i = 0; i < a.Rows.Length; i++)
        {
            PlayerRow ra = a.Rows[i];
            PlayerRow rb = b.Rows[i];
            if (ra.RowNumber != rb.RowNumber
                || !string.Equals(ra.CharacterName, rb.CharacterName, StringComparison.Ordinal)
                || !string.Equals(ra.PlayerName, rb.PlayerName, StringComparison.Ordinal)
                || ra.Slots.Length != rb.Slots.Length)
                return false;

            for (int s = 0; s < ra.Slots.Length; s++)
            {
                PerkSlot sa = ra.Slots[s];
                PerkSlot sb = rb.Slots[s];
                if (sa.State != sb.State
                    || !string.Equals(sa.Name, sb.Name, StringComparison.Ordinal)
                    || !string.Equals(sa.TemplateId, sb.TemplateId, StringComparison.OrdinalIgnoreCase)
                    || !sa.CandidateNames.SequenceEqual(sb.CandidateNames, StringComparer.OrdinalIgnoreCase))
                    return false;
            }
        }

        return true;
    }

    internal static List<(int RowNumber, int Rx, int Ry)> SelectRowAnchorsNeedingOcr(
        TeamSnapshot previous,
        TeamSnapshot incoming,
        IReadOnlyList<(int RowNumber, int Rx, int Ry)> anchors,
        bool readAll)
    {
        if (readAll || previous.IsDemo || previous.Rows.Length == 0)
            return anchors.ToList();

        Dictionary<int, PlayerRow> prevByRow = previous.Rows.ToDictionary(r => r.RowNumber);
        Dictionary<int, PlayerRow> incByRow = incoming.Rows.ToDictionary(r => r.RowNumber);
        List<(int RowNumber, int Rx, int Ry)> needed = [];
        foreach (var anchor in anchors)
        {
            if (!prevByRow.TryGetValue(anchor.RowNumber, out PlayerRow? prevRow)
                || !incByRow.TryGetValue(anchor.RowNumber, out PlayerRow? incRow)
                || RowNeedsPlayerOcr(prevRow, incRow))
            {
                needed.Add(anchor);
            }
        }
        return needed;
    }

    internal static bool RowNeedsPlayerOcr(PlayerRow prevRow, PlayerRow incRow)
    {
        if (string.IsNullOrWhiteSpace(prevRow.CharacterName) || string.IsNullOrWhiteSpace(prevRow.PlayerName))
            return true;
        if (prevRow.Slots.Length != incRow.Slots.Length)
            return true;
        for (int s = 0; s < incRow.Slots.Length; s++)
        {
            PerkSlot incSlot = incRow.Slots[s];
            if (IsConfidentSlot(incSlot) && !SameSlotIdentity(prevRow.Slots[s], incSlot))
                return true;
        }
        return false;
    }

    internal static bool IsConfidentSlot(PerkSlot s) =>
        s.State is PerkSlotState.Perk or PerkSlotState.Candidate;

    internal static bool SameSlotIdentity(PerkSlot a, PerkSlot b)
    {
        if (a.State != b.State)
            return false;
        if (a.State == PerkSlotState.Perk)
            return string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        if (a.State == PerkSlotState.Candidate)
            return string.Equals(a.TemplateId, b.TemplateId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.CanonicalAlias, b.CanonicalAlias, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    internal static string? PickBetterName(string? existing, string? incoming, bool rowLooksOccluded)
    {
        if (string.IsNullOrWhiteSpace(existing))
            return string.IsNullOrWhiteSpace(incoming) ? null : incoming;
        if (string.IsNullOrWhiteSpace(incoming))
            return existing;
        if (rowLooksOccluded)
            return existing;
        return incoming.Length >= existing.Length ? incoming : existing;
    }

    internal static void CountSlots(PerkSlot[] slots, ref int named, ref int cand, ref int empty, ref int total)
    {
        foreach (PerkSlot s in slots)
        {
            total++;
            if (s.State == PerkSlotState.Perk || s.IsSamePerkAlias) named++;
            else if (s.State == PerkSlotState.Candidate) cand++;
            else if (s.State == PerkSlotState.Empty) empty++;
        }
    }

    internal static bool NamesConfidentlyDiffer(string? a, string? b, int minLength)
    {
        string na = NormalizeIdentityName(a);
        string nb = NormalizeIdentityName(b);
        if (na.Length < minLength || nb.Length < minLength)
            return false;
        if (string.Equals(na, nb, StringComparison.Ordinal))
            return false;
        if (na.StartsWith(nb, StringComparison.Ordinal) || nb.StartsWith(na, StringComparison.Ordinal))
            return false;

        return IdentitySimilarity(na, nb) < 0.65;
    }

    private static string NormalizeIdentityName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        StringBuilder sb = new(value.Length);
        foreach (char ch in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(ch);
        }
        return sb.ToString();
    }

    private static double IdentitySimilarity(string a, string b)
    {
        int maxLen = Math.Max(a.Length, b.Length);
        if (maxLen == 0)
            return 1.0;

        int n = a.Length;
        int m = b.Length;
        int[] prev = new int[m + 1];
        int[] curr = new int[m + 1];
        for (int j = 0; j <= m; j++)
            prev[j] = j;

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

        return 1.0 - (double)prev[m] / maxLen;
    }
}
