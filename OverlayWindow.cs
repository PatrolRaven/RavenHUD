using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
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
    string PlayerLabelMode = "Both");

internal sealed class OverlayWindow : Window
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

    private readonly Border panel = new()
    {
        CornerRadius = new CornerRadius(8),
        BorderBrush = Ink("#A57C6248"),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(12, 9, 12, 10)
    };
    private readonly ScaleTransform scale = new();
    private string? layoutKey;
    private TeamSnapshot currentSnapshot = TeamSnapshot.Demo;
    private Func<PerkSlot, string?>? iconResolver;
    private Func<string, string>? nameTranslator;
    private bool highlightCategories = true;
    private Size naturalSize;
    private bool? currentClickThrough;
    private bool dragModeActive;

    internal bool IsDragging { get; private set; }
    public event Action<Point>? PositionDragged;

    internal OverlayWindow()
    {
        Title = "RavenHUD — панель команды";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Segoe UI");
        Content = panel;
        panel.LayoutTransform = scale;
        SourceInitialized += (_, _) => SetClickThrough(!dragModeActive);
        MouseLeftButtonDown += OnOverlayMouseDown;
    }

    internal void SetTeamData(TeamSnapshot snapshot, Func<PerkSlot, string?>? resolver, Func<string, string>? translator = null, bool highlightKeyPerks = true)
    {
        currentSnapshot = snapshot;
        iconResolver = resolver;
        nameTranslator = translator;
        highlightCategories = highlightKeyPerks;
        layoutKey = null;
    }

    internal Size UpdatePanel(OverlayStyleOptions opts, Size available)
    {
        dragModeActive = opts.DragMode;
        SetClickThrough(!opts.DragMode);

        string newKey = $"{opts.Cards}|{opts.IconSize:0}|{opts.FontSize:0.0}|{opts.Theme}|{opts.HideHeader}|{opts.ShowPerkSummary}|{opts.DragMode}|{opts.PlayerLabelMode}";
        if (layoutKey != newKey)
        {
            layoutKey = newKey;
            scale.ScaleX = scale.ScaleY = 1;
            ApplyOuterTheme(opts);
            panel.Child = BuildTeam(opts);
            panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            naturalSize = panel.DesiredSize;
        }
        else
        {
            ApplyOuterBackground(opts);
        }

        double fittingScale = Math.Min(available.Width / Math.Max(1, naturalSize.Width), available.Height / Math.Max(1, naturalSize.Height));
        scale.ScaleX = scale.ScaleY = Math.Min(opts.RequestedScale, fittingScale);
        return new Size(naturalSize.Width * scale.ScaleX, naturalSize.Height * scale.ScaleY);
    }

    private void ApplyOuterTheme(OverlayStyleOptions opts)
    {
        ApplyOuterBackground(opts);
        if (opts.DragMode)
        {
            panel.BorderBrush = Ink("#FFEFC388");
            panel.BorderThickness = new Thickness(1.5);
            panel.CornerRadius = new CornerRadius(8);
            panel.Padding = new Thickness(12, 9, 12, 10);
            Cursor = Cursors.SizeAll;
            return;
        }

        Cursor = Cursors.Arrow;
        switch (opts.Theme)
        {
            case "Glass":
                panel.BorderBrush = Ink("#2AFFFFFF");
                panel.BorderThickness = new Thickness(1);
                panel.CornerRadius = new CornerRadius(10);
                panel.Padding = new Thickness(10, 8, 10, 8);
                break;
            case "Contrast":
                panel.BorderBrush = Ink("#D8A68253");
                panel.BorderThickness = new Thickness(1.5);
                panel.CornerRadius = new CornerRadius(7);
                panel.Padding = new Thickness(12, 9, 12, 10);
                break;
            default:
                panel.BorderBrush = Ink("#A57C6248");
                panel.BorderThickness = new Thickness(1);
                panel.CornerRadius = new CornerRadius(8);
                panel.Padding = new Thickness(12, 9, 12, 10);
                break;
        }
    }

    private void ApplyOuterBackground(OverlayStyleOptions opts)
    {
        double alphaFactor = opts.Theme switch
        {
            "Glass" => opts.Opacity * 0.62,
            "Contrast" => Math.Min(1.0, opts.Opacity * 1.12),
            _ => opts.Opacity
        };
        byte a = (byte)Math.Round(Math.Clamp(alphaFactor, 0.12, 1.0) * 255);
        Color baseColor = opts.Theme switch
        {
            "Glass" => Color.FromArgb(a, 14, 16, 20),
            "Contrast" => Color.FromArgb(a, 9, 10, 12),
            _ => Color.FromArgb(a, 19, 21, 24)
        };
        panel.Background = new SolidColorBrush(baseColor);
    }

    internal void MoveTo(Point physicalPixels, bool topmost)
    {
        if (currentClickThrough is null)
            SetClickThrough(!dragModeActive);

        const uint noSize = 0x0001;
        const uint noZOrder = 0x0004;
        const uint noActivate = 0x0010;
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0)
            return;

        if (topmost)
        {
            Topmost = true;
            SetWindowPos(hwnd, new nint(-1),
                (int)Math.Round(physicalPixels.X), (int)Math.Round(physicalPixels.Y), 0, 0,
                noSize | noActivate);
        }
        else
        {
            Topmost = false;
            SetWindowPos(hwnd, 0,
                (int)Math.Round(physicalPixels.X), (int)Math.Round(physicalPixels.Y), 0, 0,
                noSize | noZOrder | noActivate);
        }
    }

    private void SetClickThrough(bool clickThrough)
    {
        if (currentClickThrough == clickThrough)
            return;

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0)
            return;

        const int gwlExStyle = -20;
        const int wsExTransparent = 0x00000020;
        const int wsExToolWindow = 0x00000080;
        const int wsExNoActivate = 0x08000000;
        int exStyle = GetWindowLong(hwnd, gwlExStyle);
        if (clickThrough)
            exStyle |= wsExTransparent | wsExToolWindow | wsExNoActivate;
        else
            exStyle = (exStyle | wsExToolWindow) & ~(wsExTransparent | wsExNoActivate);

        SetWindowLong(hwnd, gwlExStyle, exStyle);
        IsHitTestVisible = !clickThrough;
        Focusable = !clickThrough;
        currentClickThrough = clickThrough;
    }

    private void OnOverlayMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!dragModeActive || e.ChangedButton != MouseButton.Left)
            return;

        IsDragging = true;
        try
        {
            DragMove();
            nint hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0 && GetWindowRect(hwnd, out RECT rect))
                PositionDragged?.Invoke(new Point(rect.Left, rect.Top));
        }
        catch
        {
        }
        finally
        {
            IsDragging = false;
        }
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

        content.Children.Add(team);
        return content;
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
            string? tagColor = PerkCategories.AccentColor(PerkCategories.Classify(slot));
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

    private BitmapSource? LoadIcon(string path)
    {
        if (iconCache.TryGetValue(path, out BitmapSource? cached))
            return cached;

        try
        {
            BitmapImage bmp = new();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.DecodePixelWidth = 96;
            bmp.EndInit();
            bmp.Freeze();
            iconCache[path] = bmp;
            return bmp;
        }
        catch
        {
            iconCache[path] = null;
            return null;
        }
    }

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

    private static SolidColorBrush Ink(string color) => new((Color)ColorConverter.ConvertFromString(color));

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out RECT rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(nint window, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(nint window, int index, int newStyle);
}
