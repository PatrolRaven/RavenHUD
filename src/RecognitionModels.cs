namespace RavenHud;

internal enum PerkSlotState
{
    Demo,
    Perk,
    Candidate,
    Empty,
    Unknown
}

internal enum ScreenKind
{
    Unknown,
    MatchDetails,
    Gameplay,
    Loading,
    LobbyOrSummary
}

internal enum LiveStateKind
{
    Demo,
    Waiting,
    Processing,
    Ready,
    LowConfidence,
    Stale,
    CaptureError
}

internal sealed record PerkSlot(
    PerkSlotState State,
    string? Name,
    string[] CandidateNames,
    string? TemplateId,
    double Score)
{
    private static readonly string[] CanonicalAliasNames =
    [
        "Decisive Strike",
        "Sole Survivor",
        "Object of Obsession"
    ];

    public string? CanonicalAlias => State == PerkSlotState.Candidate
        ? CanonicalAliasNames.FirstOrDefault(c => CandidateNames.Contains(c, StringComparer.OrdinalIgnoreCase))
        : null;

    public bool IsSamePerkAlias => CanonicalAlias is not null;

    public string FormatTitle(Func<string, string>? translate) => State switch
    {
        PerkSlotState.Perk when !string.IsNullOrWhiteSpace(Name) => translate?.Invoke(Name) ?? Name,
        PerkSlotState.Candidate when CanonicalAlias is not null => translate?.Invoke(CanonicalAlias) ?? CanonicalAlias,
        PerkSlotState.Candidate when CandidateNames.Length > 0 => string.Join(" / ", CandidateNames.Select(n => translate?.Invoke(n) ?? n)),
        PerkSlotState.Empty => "Пусто",
        PerkSlotState.Unknown => "?",
        _ => ""
    };

    public string FormatShortLabel(Func<string, string>? translate) => State switch
    {
        PerkSlotState.Perk when !string.IsNullOrWhiteSpace(Name) => Abbreviate(translate?.Invoke(Name) ?? Name),
        PerkSlotState.Candidate when CanonicalAlias is not null => Abbreviate(translate?.Invoke(CanonicalAlias) ?? CanonicalAlias),
        PerkSlotState.Candidate when CandidateNames.Length > 0 => Abbreviate(translate?.Invoke(CandidateNames[0]) ?? CandidateNames[0]) + "?",
        PerkSlotState.Empty => "—",
        PerkSlotState.Unknown => "?",
        _ => ""
    };

    private static string Abbreviate(string name)
    {
        string clean = name
            .Replace("Командная работа: ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Teamwork: ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Boon: ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Дар: ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Чары: ", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
        if (clean.Length <= 22)
            return clean;
        return clean[..21].TrimEnd() + "…";
    }
}

internal sealed record PlayerRow(
    int RowNumber,
    bool Inferred,
    PerkSlot[] Slots,
    string? CharacterName = null,
    string? PlayerName = null);

internal sealed record NormalizedFrameData(
    byte[] Bgra,
    int Width,
    int Height,
    (int RowNumber, int Rx, int Ry)[] RowAnchors);

internal sealed record TeamSnapshot(
    bool IsDemo,
    LiveStateKind StateKind,
    string BadgeText,
    string SummaryText,
    PlayerRow[] Rows,
    DateTime? UpdatedAt = null,
    string? KillerId = null)
{
    private static readonly (string Character, string Player)[] DemoIdentities =
    [
        ("Felix Richter", "Straze"),
        ("Vittorio Toscano", "Player 2"),
        ("Meg Thomas", "Player 3"),
        ("Sable Ward", "Player 4")
    ];

    public static TeamSnapshot Demo { get; } = new(
        IsDemo: true,
        StateKind: LiveStateKind.Demo,
        BadgeText: "ДЕМО",
        SummaryText: "Четыре игрока и тестовые значки перков.",
        Rows: Enumerable.Range(1, 4).Select(row => new PlayerRow(
            row,
            Inferred: false,
            Slots: Enumerable.Range(0, 4).Select(_ => new PerkSlot(PerkSlotState.Demo, null, [], null, 0)).ToArray(),
            CharacterName: DemoIdentities[row - 1].Character,
            PlayerName: DemoIdentities[row - 1].Player
        )).ToArray());

    public static TeamSnapshot Waiting(string reason) => new(
        IsDemo: false,
        StateKind: LiveStateKind.Waiting,
        BadgeText: "ОЖИДАНИЕ",
        SummaryText: reason,
        Rows: []);

    public TeamSnapshot AsStale(string reason) => this with
    {
        StateKind = LiveStateKind.Stale,
        BadgeText = UpdatedAt.HasValue ? $"УСТАРЕЛО · {UpdatedAt.Value:HH:mm:ss}" : "УСТАРЕЛО",
        SummaryText = reason
    };
}

internal sealed record RecognitionOutcome(
    bool Success,
    bool MatchDetails,
    ScreenKind Screen,
    string StatusText,
    TeamSnapshot? Snapshot,
    long ElapsedMs = 0,
    string? ErrorText = null,
    NormalizedFrameData? NormalizedFrame = null);

internal sealed class UserSettings
{
    public bool CardsLayout { get; set; } = true;
    public double Scale { get; set; } = 100;
    public double IconSize { get; set; } = 36;
    public double FontSize { get; set; } = 9;
    public double HudOpacity { get; set; } = 88;
    public string OverlayTheme { get; set; } = "Classic";
    public bool HideOverlayHeader { get; set; } = false;
    public bool ShowPerkSummary { get; set; } = true;
    public bool ShowKillerHint { get; set; } = true;
    public int Position { get; set; } = 7;
    public bool UseCustomPosition { get; set; } = false;
    public double CustomPosX { get; set; } = -1;
    public double CustomPosY { get; set; } = -1;
    public double CustomRelX { get; set; } = -1;
    public double CustomRelY { get; set; } = -1;
    public bool AutoAttachGame { get; set; } = true;
    public int AutoHideSeconds { get; set; } = 0;
    public bool SoundOnUpdate { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;
    public bool HideOnFocusLoss { get; set; } = true;
    public bool RussianPerkNames { get; set; } = true;
    public bool HighlightKeyPerks { get; set; } = true;
    public string PlayerLabelMode { get; set; } = "Both";
    public bool MinimizeToTray { get; set; } = true;
    public string HotKey { get; set; } = "Ctrl+Shift+H";
    public string? AssetsDir { get; set; }
    public string? WatchFolder { get; set; }
    public bool ShowMinimap { get; set; } = true;
    public string? SelectedMapId { get; set; } = "mount-ormond-resort";
    public double MinimapSize { get; set; } = 240;
    public double MinimapOpacity { get; set; } = 88;
    public int MinimapPosition { get; set; } = 2; // Top-right by default
    public bool MinimapUseCustomPos { get; set; } = false;
    public double MinimapCustomX { get; set; } = -1;
    public double MinimapCustomY { get; set; } = -1;
    public double MinimapRelX { get; set; } = -1;
    public double MinimapRelY { get; set; } = -1;
    public int MinimapRotation { get; set; } = 0;
    public bool MinimapAutoOcr { get; set; } = true;
    public bool MinimapIntroBoost { get; set; } = true;
    public bool MinimapShowClock { get; set; } = false;
    public bool MinimapClearOnMatchEnd { get; set; } = false;
    public string? CustomMapsDir { get; set; }
    public bool EnableWebCompanion { get; set; } = false;
    public bool WebCompanionLan { get; set; } = false;
}
