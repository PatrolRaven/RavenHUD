using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace RavenHud;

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
        Padding = new Thickness(13, 10, 13, 11)
    };
    private readonly ScaleTransform scale = new();
    private bool? cardsLayout;
    private TeamSnapshot currentSnapshot = TeamSnapshot.Demo;
    private Func<PerkSlot, string?>? iconResolver;
    private Func<string, string>? nameTranslator;
    private bool highlightCategories = true;
    private Size naturalSize;
    private bool clickThroughApplied;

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
        SourceInitialized += (_, _) => ApplyClickThroughStyle();
    }

    internal void SetTeamData(TeamSnapshot snapshot, Func<PerkSlot, string?>? resolver, Func<string, string>? translator = null, bool highlightKeyPerks = true)
    {
        currentSnapshot = snapshot;
        iconResolver = resolver;
        nameTranslator = translator;
        highlightCategories = highlightKeyPerks;
        cardsLayout = null;
    }

    internal Size UpdatePanel(bool cards, double opacity, double requestedScale, Size available)
    {
        if (cardsLayout != cards)
        {
            cardsLayout = cards;
            scale.ScaleX = scale.ScaleY = 1;
            panel.Child = BuildTeam(cards);
            panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            naturalSize = panel.DesiredSize;
        }

        panel.Background = new SolidColorBrush(Color.FromArgb((byte)Math.Round(opacity * 255), 19, 21, 24));
        double fittingScale = Math.Min(available.Width / naturalSize.Width, available.Height / naturalSize.Height);
        scale.ScaleX = scale.ScaleY = Math.Min(requestedScale, fittingScale);
        return new Size(naturalSize.Width * scale.ScaleX, naturalSize.Height * scale.ScaleY);
    }

    internal void MoveTo(Point physicalPixels, bool topmost)
    {
        if (!clickThroughApplied)
            ApplyClickThroughStyle();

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

    private void ApplyClickThroughStyle()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0)
            return;

        const int gwlExStyle = -20;
        const int wsExTransparent = 0x00000020;
        const int wsExToolWindow = 0x00000080;
        const int wsExNoActivate = 0x08000000;
        int exStyle = GetWindowLong(hwnd, gwlExStyle);
        SetWindowLong(hwnd, gwlExStyle, exStyle | wsExTransparent | wsExToolWindow | wsExNoActivate);
        clickThroughApplied = true;
    }

    private StackPanel BuildTeam(bool cards)
    {
        StackPanel content = new();
        StackPanel heading = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, currentSnapshot.Rows.Length > 0 ? 8 : 0) };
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
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0)
        });
        heading.Children.Add(Label("КОМАНДА", "#F1EBE2", 10, FontWeights.SemiBold));
        heading.Children.Add(new TextBlock
        {
            Text = currentSnapshot.BadgeText,
            Foreground = Ink(badgeColor),
            FontSize = 10,
            FontWeight = currentSnapshot.IsDemo ? FontWeights.Normal : FontWeights.SemiBold,
            Margin = new Thickness(9, 0, 0, 0)
        });
        content.Children.Add(heading);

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
            Orientation = cards ? Orientation.Horizontal : Orientation.Vertical,
            Opacity = currentSnapshot.StateKind == LiveStateKind.Stale ? 0.62 : 1.0
        };
        for (int i = 0; i < currentSnapshot.Rows.Length; i++)
            team.Children.Add(BuildPlayer(currentSnapshot.Rows[i], i, cards));

        content.Children.Add(team);
        return content;
    }

    private Border BuildPlayer(PlayerRow playerRow, int visualIndex, bool cards)
    {
        StackPanel row = new() { Orientation = cards ? Orientation.Vertical : Orientation.Horizontal };
        string rowTitle = cards ? $"Игрок {playerRow.RowNumber}" : $"{playerRow.RowNumber:00}";
        TextBlock label = Label(rowTitle, playerRow.Inferred ? "#B8B2A8" : "#E7E1D8", 11, FontWeights.SemiBold);
        label.Margin = cards ? new Thickness(0, 0, 0, 5) : new Thickness(0, 0, 10, 0);
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);

        StackPanel slots = new() { Orientation = Orientation.Horizontal };
        for (int slotIndex = 0; slotIndex < playerRow.Slots.Length; slotIndex++)
        {
            PerkSlot slot = playerRow.Slots[slotIndex];
            if (currentSnapshot.IsDemo)
                slots.Children.Add(BuildDemoTile(visualIndex, slotIndex));
            else
                slots.Children.Add(BuildRecognizedTile(slot, slotIndex));
        }
        row.Children.Add(slots);

        Border card = new()
        {
            Child = row,
            Padding = cards ? new Thickness(7, 5, 7, 7) : new Thickness(7, 5, 7, 5),
            Margin = new Thickness(cards && visualIndex > 0 ? 6 : 0, !cards && visualIndex > 0 ? 4 : 0, 0, 0),
            Background = Ink("#40202327"),
            BorderBrush = Ink(playerRow.Inferred ? "#2AFFFFFF" : "#40FFFFFF"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5)
        };
        string summary = currentSnapshot.IsDemo
            ? $"Игрок {playerRow.RowNumber}, четыре тестовых слота"
            : $"Игрок {playerRow.RowNumber}: {string.Join(", ", playerRow.Slots.Select(s => s.FormatTitle(nameTranslator)))}";
        AutomationProperties.SetName(card, summary);
        return card;
    }

    private static Border BuildDemoTile(int player, int slot)
    {
        int glyph = (player * 4 + slot) % Glyphs.Length;
        int palette = (player * 3 + slot) % TileColors.Length;
        return new Border
        {
            Height = 32, Width = 32, CornerRadius = new CornerRadius(4),
            Background = Ink(TileColors[palette]), BorderBrush = Ink("#55FFFFFF"),
            BorderThickness = new Thickness(1), Margin = new Thickness(slot == 0 ? 0 : 4, 0, 0, 0),
            Child = new Path
            {
                Data = Geometry.Parse(Glyphs[glyph]), Stretch = Stretch.Uniform,
                Width = 19, Height = 19, Stroke = Ink(MarkColors[palette]), StrokeThickness = 1.35,
                StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            }
        };
    }

    private StackPanel BuildRecognizedTile(PerkSlot slot, int slotIndex)
    {
        string bgColor = slot.State switch
        {
            PerkSlotState.Perk => "#3B2848",
            PerkSlotState.Candidate => "#4B3B22",
            PerkSlotState.Empty => "#1F2226",
            _ => "#292C31"
        };
        string borderColor = slot.State switch
        {
            PerkSlotState.Perk => "#88C79EE6",
            PerkSlotState.Candidate => "#A0EFC388",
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
                Width = 30,
                Height = 30,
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
                FontSize = symbol.Length > 2 ? 9 : 11,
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
                    Height = 2.5,
                    Background = Ink(tagColor),
                    CornerRadius = new CornerRadius(1),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(3, 0, 3, 1.5)
                });
            }
        }

        Border box = new()
        {
            Height = 34,
            Width = 34,
            CornerRadius = new CornerRadius(5),
            Background = Ink(bgColor),
            BorderBrush = Ink(borderColor),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = boxContent
        };

        TextBlock caption = new()
        {
            Text = slot.FormatShortLabel(nameTranslator),
            Foreground = Ink(slot.State switch
            {
                PerkSlotState.Perk => "#ECE6DD",
                PerkSlotState.Candidate => "#EFC388",
                _ => "#9A958E"
            }),
            FontSize = 8.5,
            LineHeight = 10,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = slot.State == PerkSlotState.Perk ? FontWeights.Medium : FontWeights.Normal,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Width = 60,
            MaxHeight = 21,
            Margin = new Thickness(0, 3, 0, 0)
        };

        StackPanel stack = new()
        {
            Width = 60,
            Margin = new Thickness(slotIndex == 0 ? 0 : 4, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        stack.Children.Add(box);
        stack.Children.Add(caption);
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
            bmp.DecodePixelWidth = 64;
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

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(nint window, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(nint window, int index, int newStyle);
}
