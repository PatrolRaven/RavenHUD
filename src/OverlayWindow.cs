using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace RavenHud;

internal readonly record struct OverlayStyleOptions(
    bool Cards,
    double Opacity,
    double RequestedScale,
    double IconSize,
    double FontSize,
    string Theme,
    bool HideHeader,
    bool ShowPerkSummary,
    bool DragMode,
    string PlayerLabelMode = "Both",
    bool ShowKillerHint = true,
    bool RussianNames = true);

internal sealed class OverlayWindow : OverlayWindowBase
{
    // Original sample symbols drawn for this prototype. They do not represent game perks.
    private static readonly string[] Glyphs =
    [
        "M12,2 L20,18 12,14 4,18 Z M12,7 V12",
        "M3,12 Q12,2 21,12 Q12,22 3,12 Z M12,9 A3,3 0 1 0 12,15 A3,3 0 1 0 12,9",
        "M5,5 L8,19 M10,3 L13,21 M15,3 L18,19",
        "M12,21 V6 M12,15 Q4,14 5,6 Q12,7 12,15 M12,12 Q13,5 20,4 Q20,12 12,12",
        "M12,2 V22 M3.3,7 L20.7,17 M3.3,17 L20.7,7 M8,4 L12,8 16,4 M8,20 L12,16 16,20",
        "M3,18 L9,6 13,14 16,9 21,18 Z",
        "M12,3 C12,3 19,11 19,15 A7,7 0 0 1 5,15 C5,11 12,3 12,3 Z M8,15 Q8,18 11,19",
        "M3,13 H7 L10,6 14,18 17,12 H21",
        "M13,3 C7,4 5,11 8,16 C11,21 18,19 21,15 C14,18 8,10 13,3 Z",
        "M4,20 L20,4 M4,14 V20 H10 M14,4 H20 V10",
        "M8,10 V7 A4,4 0 0 1 16,7 V10 M6,10 H18 V21 H6 Z M12,14 V17",
        "M4,18 L8,14 11,17 20,8 M15,8 H20 V13 M4,7 H8",
        "M3,20 H21 M6,20 V10 H18 V20 M4,10 L12,4 20,10 M10,20 V15 H14 V20",
        "M6,6 L18,18 M6,18 L18,6 M12,2 V22 M2,12 H22",
        "M3,17 C7,17 8,6 13,6 C17,6 17,13 21,13 M3,21 H21",
        "M12,3 L20,7 V16 L12,21 4,16 V7 Z M12,8 L16,12 12,16 8,12 Z"
    ];

    private static readonly string[] TileColors = ["#2D4144", "#413449", "#49372F", "#3A4231"];
    private static readonly string[] MarkColors = ["#C3E0DD", "#DFCAE6", "#F5D0A9", "#DFE1B7"];
    private readonly Dictionary<string, BitmapSource?> iconCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly ScaleTransform scale = new();
    private string? layoutKey;
    private TeamSnapshot currentSnapshot = TeamSnapshot.Demo;
    private KillerEntry? currentKiller;
    private Func<PerkSlot, string?>? iconResolver;
    private Func<string, string>? nameTranslator;
    private bool highlightCategories = true;
    private Size naturalSize;

    internal OverlayWindow()
        : base("RavenHUD — панель команды", new Thickness(12, 9, 12, 10))
    {
        panel.LayoutTransform = scale;
    }

    internal void ClearIconCache() => iconCache.Clear();

    internal void SetTeamData(
        TeamSnapshot snapshot,
        Func<PerkSlot, string?>? resolver,
        Func<string, string>? translator = null,
        bool highlightKeyPerks = true,
        KillerEntry? killer = null)
    {
        currentSnapshot = snapshot;
        iconResolver = resolver;
        nameTranslator = translator;
        highlightCategories = highlightKeyPerks;
        currentKiller = killer;
        layoutKey = null;
    }

    internal Size UpdatePanel(OverlayStyleOptions opts, Size available)
    {
        SetDragMode(opts.DragMode);

        string newKey = $"{opts.Cards}|{opts.IconSize:0}|{opts.FontSize:0.0}|{opts.Theme}|{opts.HideHeader}|{opts.ShowPerkSummary}|{opts.ShowKillerHint}|{opts.RussianNames}|{currentKiller?.Id ?? ""}|{opts.DragMode}|{opts.PlayerLabelMode}";
        if (layoutKey != newKey)
        {
            layoutKey = newKey;
            scale.ScaleX = scale.ScaleY = 1;
            ApplyOuterTheme(opts.Theme, opts.Opacity, opts.DragMode);
            panel.Padding = !opts.DragMode && opts.Theme == "Glass"
                ? new Thickness(10, 8, 10, 8)
                : new Thickness(12, 9, 12, 10);
            panel.Child = BuildTeam(opts);
            panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            naturalSize = panel.DesiredSize;
        }
        else
        {
            ApplyOuterBackground(opts.Theme, opts.Opacity);
        }

        double fittingScale = Math.Min(available.Width / Math.Max(1, naturalSize.Width), available.Height / Math.Max(1, naturalSize.Height));
        scale.ScaleX = scale.ScaleY = Math.Min(opts.RequestedScale, fittingScale);
        return new Size(naturalSize.Width * scale.ScaleX, naturalSize.Height * scale.ScaleY);
    }

    private StackPanel BuildTeam(OverlayStyleOptions opts)
    {
        StackPanel content = new();
        bool showHeader = !opts.HideHeader || currentSnapshot.Rows.Length == 0 || opts.DragMode;

        if (showHeader)
        {
            StackPanel heading = new()
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, currentSnapshot.Rows.Length > 0 ? 7 : 0)
            };
            string dotColor = currentSnapshot.StateKind switch
            {
                LiveStateKind.Ready => "#7FD9A8",
                LiveStateKind.LowConfidence => "#F2B65A",
                LiveStateKind.Stale or LiveStateKind.CaptureError => "#E07A5F",
                LiveStateKind.Waiting or LiveStateKind.Processing => "#8C96A0",
                _ => "#EFC388"
            };
            string badgeColor = currentSnapshot.StateKind switch
            {
                LiveStateKind.Demo => "#DDD0BC",
                LiveStateKind.Stale or LiveStateKind.CaptureError => "#F09B84",
                LiveStateKind.Waiting or LiveStateKind.Processing => "#B3AFA8",
                _ => "#EFC388"
            };

            heading.Children.Add(new Ellipse
            {
                Width = 5, Height = 5, Fill = Ink(dotColor),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0)
            });
            heading.Children.Add(Label(opts.DragMode ? "ПЕРЕТАЩИ МЫШКОЙ" : "КОМАНДА", opts.DragMode ? "#EFC388" : "#F1EBE2", 10, FontWeights.SemiBold));
            if (!opts.DragMode)
            {
                heading.Children.Add(new TextBlock
                {
                    Text = currentSnapshot.BadgeText,
                    Foreground = Ink(badgeColor),
                    FontSize = 10,
                    FontWeight = currentSnapshot.IsDemo ? FontWeights.Normal : FontWeights.SemiBold,
                    Margin = new Thickness(8, 0, 0, 0)
                });
            }

            if (opts.ShowPerkSummary && !opts.DragMode && !currentSnapshot.IsDemo && currentSnapshot.Rows.Length > 0)
                AddPerkSummaryPills(heading);

            content.Children.Add(heading);
        }

        if (currentSnapshot.Rows.Length == 0)
        {
            content.Children.Add(new TextBlock
            {
                Text = currentSnapshot.SummaryText,
                Foreground = Ink("#B8B2A8"),
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 0)
            });
            return content;
        }

        StackPanel team = new()
        {
            Orientation = opts.Cards ? Orientation.Horizontal : Orientation.Vertical,
            Opacity = currentSnapshot.StateKind == LiveStateKind.Stale ? 0.62 : 1.0
        };
        for (int i = 0; i < currentSnapshot.Rows.Length; i++)
            team.Children.Add(BuildPlayer(currentSnapshot.Rows[i], i, opts));

        // Measure team width first so the optional 1-line Killer cheat-sheet never widens the overlay.
        team.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double teamWidth = team.DesiredSize.Width;

        if (opts.ShowKillerHint && currentKiller is not null && !currentSnapshot.IsDemo)
            content.Children.Add(BuildKillerBanner(currentKiller, opts, teamWidth));

        content.Children.Add(team);
        return content;
    }

    private static Border BuildKillerBanner(KillerEntry killer, OverlayStyleOptions opts, double maxPanelWidth)
    {
        string killerName = killer.DisplayName(opts.RussianNames);
        string fullText = $"{killerName} · {killer.Speed} · {killer.TerrorRadius} · {killer.TipRu}";
        string bg = opts.Theme switch
        {
            "Glass" => "#55421822",
            "Contrast" => "#D842141E",
            _ => "#993B1720"
        };
        string border = opts.Theme == "Contrast" ? "#CCF08088" : "#88C95B66";

        TextBlock line = new()
        {
            FontSize = Math.Clamp(opts.FontSize > 0 ? opts.FontSize + 0.5 : 9.5, 9.0, 12.0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        line.Inlines.Add(new Run(killerName) { Foreground = Ink("#FFD6D9"), FontWeight = FontWeights.SemiBold });
        line.Inlines.Add(new Run($" · {killer.Speed} · {killer.TerrorRadius}") { Foreground = Ink("#F2A5AC"), FontWeight = FontWeights.Medium });
        if (!string.IsNullOrWhiteSpace(killer.TipRu))
            line.Inlines.Add(new Run($" · {killer.TipRu}") { Foreground = Ink("#EAE2E3"), FontWeight = FontWeights.Normal });

        DockPanel row = new();
        Ellipse dot = new()
        {
            Width = 5,
            Height = 5,
            Fill = Ink("#E86872"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0)
        };
        DockPanel.SetDock(dot, Dock.Left);
        row.Children.Add(dot);
        row.Children.Add(line);

        Border banner = new()
        {
            Background = Ink(bg),
            BorderBrush = Ink(border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 3, 6, 3),
            Margin = new Thickness(0, 0, 0, 6),
            MaxWidth = Math.Max(180, maxPanelWidth),
            ToolTip = fullText,
            Child = row
        };
        AutomationProperties.SetName(banner, $"Убийца: {fullText}");
        return banner;
    }

    private void AddPerkSummaryPills(StackPanel heading)
    {
        int anti = 0, exh = 0, sup = 0;
        foreach (PlayerRow row in currentSnapshot.Rows)
        {
            foreach (PerkSlot slot in row.Slots)
            {
                if (slot.State is not (PerkSlotState.Perk or PerkSlotState.Candidate))
                    continue;
                switch (PerkCategories.Classify(slot))
                {
                    case PerkCategory.AntiTunnel: anti++; break;
                    case PerkCategory.Exhaustion: exh++; break;
                    case PerkCategory.Support: sup++; break;
                }
            }
        }
        if (anti == 0 && exh == 0 && sup == 0)
            return;

        StackPanel pills = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        if (anti > 0) pills.Children.Add(MakeSummaryChip("#E56B6F", $"Ант {anti}"));
        if (exh > 0) pills.Children.Add(MakeSummaryChip("#F4C95D", $"Уст {exh}"));
        if (sup > 0) pills.Children.Add(MakeSummaryChip("#6AD49B", $"Под {sup}"));
        heading.Children.Add(pills);
    }

    private static StackPanel MakeSummaryChip(string dotHex, string text)
    {
        StackPanel sp = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new Ellipse { Width = 5, Height = 5, Fill = Ink(dotHex), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 3, 0) });
        sp.Children.Add(new TextBlock { Text = text, Foreground = Ink("#D8D3CA"), FontSize = 9.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        return sp;
    }

    private Border BuildPlayer(PlayerRow playerRow, int visualIndex, OverlayStyleOptions opts)
    {
        StackPanel row = new() { Orientation = opts.Cards ? Orientation.Vertical : Orientation.Horizontal };
        double boxSize = Math.Clamp(opts.IconSize, 24, 64);
        bool showText = opts.FontSize >= 6;
        double colWidth = showText
            ? Math.Max(boxSize + (currentSnapshot.IsDemo ? 8 : 10), Math.Round(opts.FontSize * (currentSnapshot.IsDemo ? 6.4 : 6.8)))
            : boxSize;
        double slotsWidth = playerRow.Slots.Length * colWidth + Math.Max(0, playerRow.Slots.Length - 1) * 4;

        UIElement headerElement = BuildPlayerLabel(playerRow, opts, slotsWidth);
        row.Children.Add(headerElement);

        StackPanel slots = new() { Orientation = Orientation.Horizontal };
        for (int slotIndex = 0; slotIndex < playerRow.Slots.Length; slotIndex++)
        {
            PerkSlot slot = playerRow.Slots[slotIndex];
            if (currentSnapshot.IsDemo)
                slots.Children.Add(BuildDemoTile(visualIndex, slotIndex, opts));
            else
                slots.Children.Add(BuildRecognizedTile(slot, slotIndex, opts));
        }
        row.Children.Add(slots);

        string cardBg = opts.Theme switch
        {
            "Glass" => "#22181B20",
            "Contrast" => "#8815171B",
            _ => "#40202327"
        };
        string cardBorder = opts.Theme switch
        {
            "Glass" => "#24FFFFFF",
            "Contrast" => playerRow.Inferred ? "#44FFFFFF" : "#66FFFFFF",
            _ => playerRow.Inferred ? "#2AFFFFFF" : "#40FFFFFF"
        };

        Border card = new()
        {
            Child = row,
            Padding = opts.Cards ? new Thickness(7, 5, 7, 7) : new Thickness(7, 5, 7, 5),
            Margin = new Thickness(opts.Cards && visualIndex > 0 ? 6 : 0, !opts.Cards && visualIndex > 0 ? 4 : 0, 0, 0),
            Background = Ink(cardBg),
            BorderBrush = Ink(cardBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5)
        };
        string rowIdentity = FormatPlayerIdentityPlain(playerRow, opts.PlayerLabelMode);
        string summary = currentSnapshot.IsDemo
            ? $"{rowIdentity}, четыре тестовых слота"
            : $"{rowIdentity}: {string.Join(", ", playerRow.Slots.Select(s => s.FormatTitle(nameTranslator)))}";
        AutomationProperties.SetName(card, summary);
        return card;
    }

    private static UIElement BuildPlayerLabel(PlayerRow playerRow, OverlayStyleOptions opts, double slotsWidth)
    {
        double rowLabelFont = Math.Clamp(opts.FontSize > 0 ? opts.FontSize + 1.5 : 10.5, 10, 14);
        string primaryHex = playerRow.Inferred ? "#B8B2A8" : (opts.Theme == "Contrast" ? "#FFFFFF" : "#E7E1D8");
        string secondaryHex = opts.Theme == "Contrast" ? "#CFC9BE" : "#A6A097";
        string mode = opts.PlayerLabelMode ?? "Both";

        bool hasChar = !string.IsNullOrWhiteSpace(playerRow.CharacterName);
        bool hasNick = !string.IsNullOrWhiteSpace(playerRow.PlayerName);

        if (string.Equals(mode, "Number", StringComparison.OrdinalIgnoreCase) || (!hasChar && !hasNick))
        {
            string fallbackTitle = opts.Cards ? $"Игрок {playerRow.RowNumber}" : $"{playerRow.RowNumber:00}";
            TextBlock numLabel = Label(fallbackTitle, primaryHex, rowLabelFont, FontWeights.SemiBold);
            numLabel.Margin = opts.Cards ? new Thickness(0, 0, 0, 5) : new Thickness(0, 0, 9, 0);
            numLabel.VerticalAlignment = VerticalAlignment.Center;
            return numLabel;
        }

        string primaryText;
        string? secondaryText = null;
        if (string.Equals(mode, "Character", StringComparison.OrdinalIgnoreCase))
        {
            primaryText = hasChar ? playerRow.CharacterName! : (hasNick ? playerRow.PlayerName! : $"Игрок {playerRow.RowNumber}");
        }
        else if (string.Equals(mode, "Player", StringComparison.OrdinalIgnoreCase))
        {
            primaryText = hasNick ? playerRow.PlayerName! : (hasChar ? playerRow.CharacterName! : $"Игрок {playerRow.RowNumber}");
        }
        else // "Both"
        {
            if (hasChar && hasNick)
            {
                primaryText = playerRow.CharacterName!;
                secondaryText = playerRow.PlayerName!;
            }
            else
            {
                primaryText = hasChar ? playerRow.CharacterName! : playerRow.PlayerName!;
            }
        }

        if (opts.Cards)
        {
            TextBlock tb = new()
            {
                FontSize = rowLabelFont,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = Math.Max(80, slotsWidth),
                Margin = new Thickness(0, 0, 0, 5),
                VerticalAlignment = VerticalAlignment.Center
            };
            tb.Inlines.Add(new Run(primaryText) { Foreground = Ink(primaryHex), FontWeight = FontWeights.SemiBold });
            if (!string.IsNullOrWhiteSpace(secondaryText))
                tb.Inlines.Add(new Run($" · {secondaryText}") { Foreground = Ink(secondaryHex), FontWeight = FontWeights.Normal });
            return tb;
        }

        // Column layout: compact fixed-width left identity block
        double colLabelWidth = Math.Clamp(Math.Round(rowLabelFont * 10.5), 96, 134);
        if (!string.IsNullOrWhiteSpace(secondaryText))
        {
            StackPanel sp = new()
            {
                Width = colLabelWidth,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            sp.Children.Add(new TextBlock
            {
                Text = primaryText,
                Foreground = Ink(primaryHex),
                FontSize = rowLabelFont,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            sp.Children.Add(new TextBlock
            {
                Text = secondaryText,
                Foreground = Ink(secondaryHex),
                FontSize = Math.Max(8.5, rowLabelFont - 1.5),
                FontWeight = FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1, 0, 0)
            });
            return sp;
        }

        return new TextBlock
        {
            Text = primaryText,
            Foreground = Ink(primaryHex),
            FontSize = rowLabelFont,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Width = colLabelWidth,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static string FormatPlayerIdentityPlain(PlayerRow row, string mode)
    {
        if (string.Equals(mode, "Number", StringComparison.OrdinalIgnoreCase))
            return $"Игрок {row.RowNumber}";
        if (string.Equals(mode, "Character", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(row.CharacterName))
            return row.CharacterName!;
        if (string.Equals(mode, "Player", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(row.PlayerName))
            return row.PlayerName!;
        if (!string.IsNullOrWhiteSpace(row.CharacterName) && !string.IsNullOrWhiteSpace(row.PlayerName))
            return $"{row.CharacterName} ({row.PlayerName})";
        return row.CharacterName ?? row.PlayerName ?? $"Игрок {row.RowNumber}";
    }

    private static StackPanel BuildDemoTile(int player, int slot, OverlayStyleOptions opts)
    {
        int glyph = (player * 4 + slot) % Glyphs.Length;
        int palette = (player * 3 + slot) % TileColors.Length;
        double boxSize = Math.Clamp(opts.IconSize, 24, 64);
        double glyphSize = Math.Round(boxSize * 0.56);
        bool showText = opts.FontSize >= 6;
        double colWidth = showText ? Math.Max(boxSize + 8, Math.Round(opts.FontSize * 6.4)) : boxSize;

        Border box = new()
        {
            Height = boxSize,
            Width = boxSize,
            CornerRadius = new CornerRadius(5),
            Background = Ink(TileColors[palette]),
            BorderBrush = Ink(opts.Theme == "Contrast" ? "#88FFFFFF" : "#55FFFFFF"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new Path
            {
                Data = Geometry.Parse(Glyphs[glyph]), Stretch = Stretch.Uniform,
                Width = glyphSize, Height = glyphSize, Stroke = Ink(MarkColors[palette]), StrokeThickness = 1.4,
                StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            }
        };

        StackPanel stack = new()
        {
            Width = colWidth,
            Margin = new Thickness(slot == 0 ? 0 : 4, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        stack.Children.Add(box);

        if (showText)
        {
            double lh = Math.Round(opts.FontSize * 1.18);
            stack.Children.Add(new TextBlock
            {
                Text = $"Слот {slot + 1}",
                Foreground = Ink(opts.Theme == "Contrast" ? "#FFFFFF" : "#DCD6CC"),
                FontSize = opts.FontSize,
                LineHeight = lh,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Width = colWidth,
                Margin = new Thickness(0, 3, 0, 0)
            });
        }

        return stack;
    }

    private StackPanel BuildRecognizedTile(PerkSlot slot, int slotIndex, OverlayStyleOptions opts)
    {
        double boxSize = Math.Clamp(opts.IconSize, 24, 64);
        double imgSize = Math.Max(18, boxSize - 4);
        bool showText = opts.FontSize >= 6;
        double colWidth = showText ? Math.Max(boxSize + 10, Math.Round(opts.FontSize * 6.8)) : boxSize;

        bool looksLikeConfirmedPerk = slot.State == PerkSlotState.Perk || slot.IsSamePerkAlias;
        string bgColor = looksLikeConfirmedPerk
            ? "#3B2848"
            : slot.State switch
            {
                PerkSlotState.Candidate => "#4B3B22",
                PerkSlotState.Empty => "#1F2226",
                _ => "#292C31"
            };
        string borderColor = looksLikeConfirmedPerk
            ? (opts.Theme == "Contrast" ? "#B8D9B5F5" : "#88C79EE6")
            : slot.State switch
            {
                PerkSlotState.Candidate => "#B8EFC388",
                PerkSlotState.Empty => "#30FFFFFF",
                _ => "#48FFFFFF"
            };

        UIElement visual;
        string? iconPath = slot.State is PerkSlotState.Perk or PerkSlotState.Candidate
            ? iconResolver?.Invoke(slot)
            : null;
        BitmapSource? bitmap = iconPath is not null ? LoadIcon(iconPath) : null;

        if (bitmap is not null)
        {
            visual = new Image
            {
                Source = bitmap,
                Width = imgSize,
                Height = imgSize,
                Stretch = Stretch.Uniform
            };
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        }
        else
        {
            string symbol = slot.State switch
            {
                PerkSlotState.Perk => Initials(slot.Name ?? ""),
                PerkSlotState.Candidate => "?",
                PerkSlotState.Empty => "—",
                _ => "?"
            };
            visual = new TextBlock
            {
                Text = symbol,
                Foreground = Ink(slot.State == PerkSlotState.Candidate ? "#F6D39A" : "#EFE9DF"),
                FontSize = Math.Max(9, Math.Round(boxSize * (symbol.Length > 2 ? 0.25 : 0.32))),
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        Grid boxContent = new();
        boxContent.Children.Add(visual);
        if (highlightCategories && slot.State is PerkSlotState.Perk or PerkSlotState.Candidate)
        {
            PerkCategory category = PerkCategories.Classify(slot);
            string? tagColor = PerkCategories.AccentColor(category);
            if (tagColor is not null)
            {
                boxContent.Children.Add(new Border
                {
                    Height = Math.Max(2.5, Math.Round(boxSize * 0.08)),
                    Background = Ink(tagColor),
                    CornerRadius = new CornerRadius(1.5),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(3, 0, 3, 1.5)
                });
            }

            string? tacticalTag = PerkCategories.TacticalTag(slot);
            if (tacticalTag is not null)
            {
                double tagFont = Math.Max(6.0, Math.Round(boxSize * 0.19));
                boxContent.Children.Add(new Border
                {
                    Background = Ink("#D814161A"),
                    BorderBrush = Ink(tagColor ?? "#D8B58D"),
                    BorderThickness = new Thickness(0.8),
                    CornerRadius = new CornerRadius(2.5),
                    Padding = new Thickness(1.5, 0, 1.5, 0.5),
                    Margin = new Thickness(0, -1, -1, 0),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Child = new TextBlock
                    {
                        Text = tacticalTag,
                        Foreground = Ink(tagColor ?? "#F2D5A7"),
                        FontSize = tagFont,
                        FontWeight = FontWeights.Bold,
                        LineHeight = tagFont + 1.0,
                        LineStackingStrategy = LineStackingStrategy.BlockLineHeight
                    }
                });
            }
        }

        Border box = new()
        {
            Height = boxSize,
            Width = boxSize,
            CornerRadius = new CornerRadius(5),
            Background = Ink(bgColor),
            BorderBrush = Ink(borderColor),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = boxContent
        };

        StackPanel stack = new()
        {
            Width = colWidth,
            Margin = new Thickness(slotIndex == 0 ? 0 : 4, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        stack.Children.Add(box);

        if (showText)
        {
            double lh = Math.Round(opts.FontSize * 1.18);
            TextBlock caption = new()
            {
                Text = slot.FormatShortLabel(nameTranslator),
                Foreground = Ink(looksLikeConfirmedPerk
                    ? (opts.Theme == "Contrast" ? "#FFFFFF" : "#ECE6DD")
                    : slot.State switch
                    {
                        PerkSlotState.Candidate => "#EFC388",
                        _ => "#9A958E"
                    }),
                FontSize = opts.FontSize,
                LineHeight = lh,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                FontWeight = looksLikeConfirmedPerk ? FontWeights.Medium : FontWeights.Normal,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Width = colWidth,
                MaxHeight = lh * 2 + 2,
                Margin = new Thickness(0, 3, 0, 0)
            };
            stack.Children.Add(caption);
        }

        return stack;
    }

    private BitmapSource? LoadIcon(string path) =>
        LoadCachedBitmap(iconCache, path, 96, "overlay-icon", "Не удалось загрузить иконку перка");

    private static string Initials(string name)
    {
        string[] words = name.Split([' ', '-', ':'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return "?";
        if (words.Length == 1)
            return words[0].Length >= 2 ? words[0][..2].ToUpperInvariant() : words[0].ToUpperInvariant();
        return string.Concat(words.Take(3).Select(w => char.ToUpperInvariant(w[0])));
    }

    private static TextBlock Label(string text, string color, double size, FontWeight weight) =>
        new() { Text = text, Foreground = Ink(color), FontSize = size, FontWeight = weight };
}
