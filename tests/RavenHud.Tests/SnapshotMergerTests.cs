using Xunit;

namespace RavenHud.Tests;

public class SnapshotMergerTests
{
    private static PerkSlot Perk(string name, double score = 0.92, string? templateId = null) =>
        new(PerkSlotState.Perk, name, [name], templateId ?? name, score);

    private static PerkSlot Candidate(string templateId, double score = 0.85, params string[] names) =>
        new(PerkSlotState.Candidate, null, names, templateId, score);

    private static PerkSlot Unknown(double score = 0.2) =>
        new(PerkSlotState.Unknown, null, [], null, score);

    private static PerkSlot Empty(double score = 0.9) =>
        new(PerkSlotState.Empty, null, [], null, score);

    private static TeamSnapshot MakeSnapshot(params PlayerRow[] rows) =>
        new(false, LiveStateKind.Ready, "16/16", "ok", rows, new DateTime(2026, 12, 23, 12, 0, 0));

    [Fact]
    public void Merge_TooltipOcclusion_DoesNotOverwriteKnownPerksOrNames()
    {
        TeamSnapshot current = MakeSnapshot(
            new PlayerRow(1, false,
                [Perk("Dead Hard"), Perk("Decisive Strike"), Perk("Resilience"), Perk("Kindred")],
                "Vittorio Toscano", "PlayerOne"),
            new PlayerRow(2, false,
                [Perk("Lithe"), Perk("Windows of Opportunity"), Perk("Adrenaline"), Perk("Off the Record")],
                "Meg Thomas", "PlayerTwo"));

        TeamSnapshot occludedIncoming = MakeSnapshot(
            new PlayerRow(1, false,
                [Perk("Dead Hard"), Unknown(), Unknown(), Perk("Kindred")],
                "Vittorio", "P1"),
            new PlayerRow(2, false,
                [Perk("Lithe"), Perk("Windows of Opportunity"), Perk("Adrenaline"), Perk("Off the Record")],
                "Meg Thomas", "PlayerTwo"));

        TeamSnapshot merged = SnapshotMerger.MergeWithPreviousMatchSnapshot(current, occludedIncoming);

        Assert.Equal(2, merged.Rows.Length);
        Assert.Equal("Decisive Strike", merged.Rows[0].Slots[1].Name);
        Assert.Equal("Resilience", merged.Rows[0].Slots[2].Name);
        Assert.Equal("Vittorio Toscano", merged.Rows[0].CharacterName);
        Assert.Equal("PlayerOne", merged.Rows[0].PlayerName);
    }

    [Fact]
    public void IsNewMatch_DetectsTwoOrMoreDifferentPerks()
    {
        TeamSnapshot match1 = MakeSnapshot(
            new PlayerRow(1, false, [Perk("Dead Hard"), Perk("Lithe"), Perk("Bond"), Perk("Kindred")]));
        TeamSnapshot match2 = MakeSnapshot(
            new PlayerRow(1, false, [Perk("Sprint Burst"), Perk("Balanced Landing"), Perk("Bond"), Perk("Kindred")]));

        Assert.True(SnapshotMerger.IsNewMatch(match1, match2));
        TeamSnapshot merged = SnapshotMerger.MergeWithPreviousMatchSnapshot(match1, match2);
        Assert.Equal("Sprint Burst", merged.Rows[0].Slots[0].Name);
        Assert.Equal("Balanced Landing", merged.Rows[0].Slots[1].Name);
    }

    [Fact]
    public void IsNewMatch_DetectsTwoOrMoreConfidentlyDifferentNames()
    {
        TeamSnapshot match1 = MakeSnapshot(
            new PlayerRow(1, false, [Perk("Dead Hard"), Unknown(), Unknown(), Unknown()], "Felix Richter", "Straze"),
            new PlayerRow(2, false, [Perk("Lithe"), Unknown(), Unknown(), Unknown()], "Meg Thomas", "Alpha"));

        TeamSnapshot match2 = MakeSnapshot(
            new PlayerRow(1, false, [Perk("Dead Hard"), Unknown(), Unknown(), Unknown()], "Sable Ward", "Straze"),
            new PlayerRow(2, false, [Perk("Lithe"), Unknown(), Unknown(), Unknown()], "Meg Thomas", "Omega99"));

        Assert.True(SnapshotMerger.IsNewMatch(match1, match2));
    }

    [Fact]
    public void IsNewMatch_IgnoresSmallOcrNoiseAndTruncation()
    {
        TeamSnapshot match1 = MakeSnapshot(
            new PlayerRow(1, false, [Perk("Dead Hard"), Perk("Lithe"), Perk("Bond"), Perk("Kindred")],
                "Vittorio Toscano", "NightRaven"),
            new PlayerRow(2, false, [Perk("Adrenaline"), Perk("Resilience"), Perk("Hope"), Perk("Prove Thyself")],
                "Dwight Fairfield", "PlayerOne"));

        // Truncated character name + 1-char OCR typo on nickname
        TeamSnapshot noisySameMatch = MakeSnapshot(
            new PlayerRow(1, false, [Perk("Dead Hard"), Perk("Lithe"), Perk("Bond"), Perk("Kindred")],
                "Vittorio Tos", "NightRave1"),
            new PlayerRow(2, false, [Perk("Adrenaline"), Perk("Resilience"), Perk("Hope"), Perk("Prove Thyself")],
                "Dwight Fair", "Player0ne"));

        Assert.False(SnapshotMerger.IsNewMatch(match1, noisySameMatch));
    }

    [Fact]
    public void SnapshotsHaveSameContent_ComparesTemplateIdAndCandidateNames()
    {
        TeamSnapshot a = MakeSnapshot(
            new PlayerRow(1, false, [Candidate("tpl_1", 0.85, "Decisive Strike", "Sole Survivor")]));
        TeamSnapshot same = MakeSnapshot(
            new PlayerRow(1, false, [Candidate("TPL_1", 0.90, "decisive strike", "sole survivor")]));
        TeamSnapshot diffTemplate = MakeSnapshot(
            new PlayerRow(1, false, [Candidate("tpl_2", 0.85, "Decisive Strike", "Sole Survivor")]));
        TeamSnapshot diffCandidates = MakeSnapshot(
            new PlayerRow(1, false, [Candidate("tpl_1", 0.85, "Decisive Strike", "Object of Obsession")]));

        Assert.True(SnapshotMerger.SnapshotsHaveSameContent(a, same));
        Assert.False(SnapshotMerger.SnapshotsHaveSameContent(a, diffTemplate));
        Assert.False(SnapshotMerger.SnapshotsHaveSameContent(a, diffCandidates));
    }

    [Fact]
    public void SlotAndNameHelpers_BehaveAsExpected()
    {
        Assert.True(SnapshotMerger.IsConfidentSlot(Perk("Bond")));
        Assert.True(SnapshotMerger.IsConfidentSlot(Candidate("tpl", 0.8, "A", "B")));
        Assert.False(SnapshotMerger.IsConfidentSlot(Unknown()));
        Assert.False(SnapshotMerger.IsConfidentSlot(Empty()));

        Assert.True(SnapshotMerger.SameSlotIdentity(
            Candidate("tpl-a", 0.8, "X"),
            Candidate("TPL-A", 0.9, "Y")));
        Assert.True(SnapshotMerger.SameSlotIdentity(
            Candidate("tpl-a", 0.8, "Decisive Strike"),
            Candidate("tpl-b", 0.8, "Decisive Strike")));
        Assert.False(SnapshotMerger.SameSlotIdentity(Perk("Bond"), Candidate("Bond", 0.8, "Bond")));

        Assert.Equal("LongerName", SnapshotMerger.PickBetterName("Short", "LongerName", rowLooksOccluded: false));
        Assert.Equal("Short", SnapshotMerger.PickBetterName("Short", "LongerName", rowLooksOccluded: true));

        int named = 0, cand = 0, empty = 0, total = 0;
        SnapshotMerger.CountSlots(
            [
                Perk("Bond"),
                Candidate("ds", 0.85, "Decisive Strike", "Sole Survivor"), // CanonicalAlias counts as named
                Candidate("pair", 0.80, "Perk A", "Perk B"),
                Empty()
            ],
            ref named, ref cand, ref empty, ref total);

        Assert.Equal(4, total);
        Assert.Equal(2, named);
        Assert.Equal(1, cand);
        Assert.Equal(1, empty);
    }

    [Fact]
    public void SelectRowAnchorsNeedingOcr_ReadAllForcesReReadWhenPerksMatch()
    {
        TeamSnapshot prev = MakeSnapshot(
            new PlayerRow(1, false, [Perk("Lithe"), Perk("Resilience"), Perk("Bond"), Perk("Dead Hard")], "Felix Richter", "Alpha"),
            new PlayerRow(2, false, [Perk("Sprint Burst"), Perk("Adrenaline"), Perk("Kindred"), Perk("Windows of Opportunity")], "Meg Thomas", "Bravo"));
        TeamSnapshot samePerksNoNames = MakeSnapshot(
            new PlayerRow(1, false, [Perk("Lithe"), Perk("Resilience"), Perk("Bond"), Perk("Dead Hard")]),
            new PlayerRow(2, false, [Perk("Sprint Burst"), Perk("Adrenaline"), Perk("Kindred"), Perk("Windows of Opportunity")]));

        (int RowNumber, int Rx, int Ry)[] anchors = [(1, 955, 247), (2, 955, 399)];

        // Continuous Tab hold (readAll=false): skips OCR because perks match and names are already known
        Assert.Empty(SnapshotMerger.SelectRowAnchorsNeedingOcr(prev, samePerksNoNames, anchors, readAll: false));

        // Reopened after gameplay gap (readAll=true): re-reads all rows so name changes trigger IsNewMatch
        var forced = SnapshotMerger.SelectRowAnchorsNeedingOcr(prev, samePerksNoNames, anchors, readAll: true);
        Assert.Equal(2, forced.Count);
    }

    [Fact]
    public void Merge_PreservesKillerIdInsideMatchAndResetsOnNewMatch()
    {
        TeamSnapshot currentWithKiller = MakeSnapshot(
            new PlayerRow(1, false, [Perk("Dead Hard"), Perk("Lithe"), Perk("Bond"), Perk("Kindred")], "Felix Richter", "Alpha"))
            with { KillerId = "deathslinger" };

        TeamSnapshot occludedWithoutKiller = MakeSnapshot(
            new PlayerRow(1, false, [Perk("Dead Hard"), Unknown(), Perk("Bond"), Perk("Kindred")], "Felix Richter", "Alpha"))
            with { KillerId = null };

        TeamSnapshot mergedSame = SnapshotMerger.MergeWithPreviousMatchSnapshot(currentWithKiller, occludedWithoutKiller);
        Assert.Equal("deathslinger", mergedSame.KillerId);
        Assert.False(SnapshotMerger.SnapshotsHaveSameContent(currentWithKiller, currentWithKiller with { KillerId = "blight" }));

        TeamSnapshot newMatchWithoutKiller = MakeSnapshot(
            new PlayerRow(1, false, [Perk("Sprint Burst"), Perk("Adrenaline"), Perk("Bond"), Perk("Kindred")], "Meg Thomas", "Beta"))
            with { KillerId = null };

        Assert.True(SnapshotMerger.IsNewMatch(currentWithKiller, newMatchWithoutKiller));
        TeamSnapshot mergedNew = SnapshotMerger.MergeWithPreviousMatchSnapshot(currentWithKiller, newMatchWithoutKiller);
        Assert.Null(mergedNew.KillerId);
    }
}
