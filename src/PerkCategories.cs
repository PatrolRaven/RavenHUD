namespace RavenHud;

internal enum PerkCategory
{
    None,
    AntiTunnel,
    Exhaustion,
    Support
}

internal static class PerkCategories
{
    private static readonly HashSet<string> AntiTunnel = new(StringComparer.OrdinalIgnoreCase)
    {
        "Decisive Strike", "Will to Live", "Unbreakable", "Off the Record", "Borrowed Time",
        "Deliverance", "For the People", "Shoulder the Burden", "Reassurance", "Soul Guard",
        "We're Gonna Live Forever", "Babysitter", "Plot Twist", "Tenacity", "Flip-Flop",
        "Power Struggle", "Buckle Up", "Mettle of Man", "Conviction"
    };

    private static readonly HashSet<string> Exhaustion = new(StringComparer.OrdinalIgnoreCase)
    {
        "Dead Hard", "Lithe", "Sprint Burst", "Balanced Landing", "Overcome",
        "Head On", "Smash Hit", "Background Player", "Dramaturgy", "Adrenaline",
        "Finesse", "Valkyrie's Rage"
    };

    private static readonly HashSet<string> Support = new(StringComparer.OrdinalIgnoreCase)
    {
        "We'll Make It", "Botany Knowledge", "Boon: Circle of Healing", "Boon: Exponential",
        "Boon: Shadow Step", "Boon: Dark Theory", "Boon: Steadfast", "Do No Harm",
        "Desperate Measures", "Prove Thyself", "Déjà Vu", "Kindred", "Bond",
        "Empathy", "Empathic Connection", "Resurgence", "Solidarity", "Duty of Care"
    };

    public static PerkCategory Classify(PerkSlot slot)
    {
        if (!string.IsNullOrWhiteSpace(slot.Name))
            return ClassifyName(slot.Name);

        foreach (string cand in slot.CandidateNames)
        {
            PerkCategory cat = ClassifyName(cand);
            if (cat != PerkCategory.None)
                return cat;
        }
        return PerkCategory.None;
    }

    private static PerkCategory ClassifyName(string englishName)
    {
        if (AntiTunnel.Contains(englishName)) return PerkCategory.AntiTunnel;
        if (Exhaustion.Contains(englishName)) return PerkCategory.Exhaustion;
        if (Support.Contains(englishName)) return PerkCategory.Support;
        return PerkCategory.None;
    }

    private static readonly Dictionary<string, string> KeyTacticalTags = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Deliverance"] = "ОСВ",
        ["Unbreakable"] = "НЕС",
        ["Decisive Strike"] = "ОСК",
        ["For the People"] = "ЛЮД",
        ["Shoulder the Burden"] = "БРМ",
        ["Kindred"] = "УЗЫ",
        ["Prove Thyself"] = "ДОК",
        ["We'll Make It"] = "УСП",
        ["Reassurance"] = "ОБО",
        ["Plot Twist"] = "ПОВ"
    };

    public static string? TacticalTag(PerkSlot slot)
    {
        if (slot.State is not (PerkSlotState.Perk or PerkSlotState.Candidate))
            return null;

        if (!string.IsNullOrWhiteSpace(slot.Name) && KeyTacticalTags.TryGetValue(slot.Name, out string? exactTag))
            return exactTag;

        if (!string.IsNullOrWhiteSpace(slot.CanonicalAlias) && KeyTacticalTags.TryGetValue(slot.CanonicalAlias, out string? aliasTag))
            return aliasTag;

        return null;
    }

    public static string? AccentColor(PerkCategory category) => category switch
    {
        PerkCategory.AntiTunnel => "#E56B6F",
        PerkCategory.Exhaustion => "#F4C95D",
        PerkCategory.Support => "#6AD49B",
        _ => null
    };
}
