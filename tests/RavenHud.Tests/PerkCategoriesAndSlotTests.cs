using Xunit;

namespace RavenHud.Tests;

public class PerkCategoriesAndSlotTests
{
    [Fact]
    public void Classify_IdentifiesCategoriesAndCandidateFallback()
    {
        PerkSlot anti = new(PerkSlotState.Perk, "Decisive Strike", [], null, 0.9);
        PerkSlot exh = new(PerkSlotState.Perk, "dead hard", [], null, 0.9);
        PerkSlot sup = new(PerkSlotState.Candidate, null, ["Unknown", "We'll Make It"], "tpl", 0.85);
        PerkSlot none = new(PerkSlotState.Perk, "Resilience", [], null, 0.9);

        Assert.Equal(PerkCategory.AntiTunnel, PerkCategories.Classify(anti));
        Assert.Equal(PerkCategory.Exhaustion, PerkCategories.Classify(exh));
        Assert.Equal(PerkCategory.Support, PerkCategories.Classify(sup));
        Assert.Equal(PerkCategory.None, PerkCategories.Classify(none));

        Assert.NotNull(PerkCategories.AccentColor(PerkCategory.AntiTunnel));
        Assert.NotNull(PerkCategories.AccentColor(PerkCategory.Exhaustion));
        Assert.NotNull(PerkCategories.AccentColor(PerkCategory.Support));
        Assert.Null(PerkCategories.AccentColor(PerkCategory.None));
    }

    [Fact]
    public void PerkSlot_CanonicalAliasAndShortLabels_WorkCorrectly()
    {
        PerkSlot aliasSlot = new(PerkSlotState.Candidate, null, ["Sole Survivor", "Decisive Strike"], "tpl-ds", 0.88);
        Assert.Equal("Decisive Strike", aliasSlot.CanonicalAlias);
        Assert.True(aliasSlot.IsSamePerkAlias);
        Assert.Equal("Решающий удар", aliasSlot.FormatShortLabel(_ => "Решающий удар"));

        PerkSlot candSlot = new(PerkSlotState.Candidate, null, ["Boon: Circle of Healing", "Boon: Shadow Step"], "tpl-boon", 0.82);
        Assert.Null(candSlot.CanonicalAlias);
        Assert.False(candSlot.IsSamePerkAlias);
        Assert.Equal("Circle of Healing?", candSlot.FormatShortLabel(null));

        PerkSlot longRu = new(PerkSlotState.Perk, "Teamwork: Power of Two", [], null, 0.95);
        Assert.Equal("Power of Two", longRu.FormatShortLabel(null));

        PerkSlot veryLong = new(PerkSlotState.Perk, "Very Long Perk Name That Exceeds Twenty Two Chars", [], null, 0.95);
        string abbreviated = veryLong.FormatShortLabel(null);
        Assert.True(abbreviated.Length <= 22);
        Assert.EndsWith("…", abbreviated);

        Assert.Equal("—", new PerkSlot(PerkSlotState.Empty, null, [], null, 0).FormatShortLabel(null));
        Assert.Equal("?", new PerkSlot(PerkSlotState.Unknown, null, [], null, 0).FormatShortLabel(null));
    }

    [Fact]
    public void TacticalTag_ReturnsCompactRussianTagForCriticalPerksOnly()
    {
        Assert.Equal("ОСВ", PerkCategories.TacticalTag(new PerkSlot(PerkSlotState.Perk, "Deliverance", [], null, 0.9)));
        Assert.Equal("НЕС", PerkCategories.TacticalTag(new PerkSlot(PerkSlotState.Perk, "Unbreakable", [], null, 0.9)));
        Assert.Equal("ОСК", PerkCategories.TacticalTag(new PerkSlot(PerkSlotState.Candidate, null, ["Will to Live", "Decisive Strike"], "tpl-ds", 0.9)));
        Assert.Equal("ЛЮД", PerkCategories.TacticalTag(new PerkSlot(PerkSlotState.Perk, "For the People", [], null, 0.9)));
        Assert.Equal("БРМ", PerkCategories.TacticalTag(new PerkSlot(PerkSlotState.Perk, "Shoulder the Burden", [], null, 0.9)));
        Assert.Equal("УЗЫ", PerkCategories.TacticalTag(new PerkSlot(PerkSlotState.Perk, "Kindred", [], null, 0.9)));
        Assert.Equal("ДОК", PerkCategories.TacticalTag(new PerkSlot(PerkSlotState.Perk, "Prove Thyself", [], null, 0.9)));
        Assert.Equal("УСП", PerkCategories.TacticalTag(new PerkSlot(PerkSlotState.Perk, "We'll Make It", [], null, 0.9)));
        Assert.Equal("ОБО", PerkCategories.TacticalTag(new PerkSlot(PerkSlotState.Perk, "Reassurance", [], null, 0.9)));
        Assert.Equal("ПОВ", PerkCategories.TacticalTag(new PerkSlot(PerkSlotState.Perk, "Plot Twist", [], null, 0.9)));

        Assert.Null(PerkCategories.TacticalTag(new PerkSlot(PerkSlotState.Perk, "Resilience", [], null, 0.9)));
        Assert.Null(PerkCategories.TacticalTag(new PerkSlot(PerkSlotState.Empty, null, [], null, 1.0)));
        Assert.Null(PerkCategories.TacticalTag(new PerkSlot(PerkSlotState.Unknown, null, [], null, 0)));
    }
}
