using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace RavenHud;

internal readonly record struct MapOverlayOptions(
    MapEntry? Map,
    string? CustomImagePath,
    bool IsAutoDetected,
    bool RussianNames,
    double Size,
    double Opacity,
    int RotationDegrees,
    bool ShowClockDial,
    string Theme,
    bool DragMode,
    bool IntroBoostActive = false);

internal sealed class MapOverlayWindow : OverlayWindowBase
{
    private readonly Dictionary<string, BitmapSource[]> imageCache = new(StringComparer.OrdinalIgnoreCase);

    private string? renderKey;
    private Size naturalSize;

    internal MapOverlayWindow()
        : base("RavenHUD — мини-карта", new Thickness(10, 8, 10, 9))
    {
    }

    internal void ClearImageCache() => imageCache.Clear();

    internal Size UpdateMap(MapOverlayOptions opts)
    {
        SetDragMode(opts.DragMode);

        double effectiveOpacity = opts.IntroBoostActive ? Math.Max(opts.Opacity, 0.94) : opts.Opacity;
        string newKey = $"{opts.Map?.Id}|{opts.CustomImagePath}|{opts.IsAutoDetected}|{opts.RussianNames}|{opts.Size:0}|{opts.RotationDegrees}|{opts.ShowClockDial}|{opts.Theme}|{opts.DragMode}|{opts.IntroBoostActive}";
        if (renderKey != newKey)
        {
            renderKey = newKey;
            ApplyOuterTheme(opts.Theme, effectiveOpacity, opts.DragMode);
            if (opts.IntroBoostActive && !opts.DragMode)
            {
                panel.BorderBrush = Ink("#FFFFCC66");
                panel.BorderThickness = new Thickness(1.8);
            }
            panel.Child = BuildContent(opts);
            panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            naturalSize = panel.DesiredSize;
        }
        else
        {
            ApplyOuterBackground(opts.Theme, effectiveOpacity);
        }

        return naturalSize;
    }

    private StackPanel BuildContent(MapOverlayOptions opts)
    {
        double rawSize = opts.IntroBoostActive ? Math.Min(420, opts.Size * 1.20) : opts.Size;
        double canvasSize = Math.Clamp(rawSize, 150, 420);

        BitmapSource[] customFrames = !string.IsNullOrWhiteSpace(opts.CustomImagePath)
            ? LoadCustomImageFrames(opts.CustomImagePath)
            : [];
        bool isDualFloor = customFrames.Length >= 2;
        double tileSize = Math.Clamp(Math.Round(canvasSize * 0.82), 130, 260);
        const double floorGap = 6;
        double contentWidth = isDualFloor ? tileSize * 2 + floorGap : canvasSize;

        StackPanel root = new() { Width = contentWidth };

        // Header row
        DockPanel header = new() { Margin = new Thickness(0, 0, 0, 6) };
        string badgeText = opts.DragMode
            ? "ПЕРЕТАЩИ"
            : opts.IntroBoostActive
                ? (opts.RotationDegrees != 0 ? $"СТАРТ · {opts.RotationDegrees}°" : "СТАРТ")
                : opts.RotationDegrees != 0
                    ? $"{(opts.IsAutoDetected ? "АВТО" : "КАРТА")} · {opts.RotationDegrees}°"
                    : (opts.IsAutoDetected ? "АВТО" : "КАРТА");

        UIElement badgeElement;
        if (opts.IntroBoostActive && !opts.DragMode)
        {
            badgeElement = new Border
            {
                Background = Ink("#CC4B3618"),
                BorderBrush = Ink("#FFFFCC66"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = badgeText,
                    Foreground = Ink("#FFFFE08A"),
                    FontSize = 9.5,
                    FontWeight = FontWeights.Bold
                }
            };
        }
        else
        {
            badgeElement = new TextBlock
            {
                Text = badgeText,
                Foreground = Ink(opts.DragMode ? "#EFC388" : (opts.IsAutoDetected ? "#7FD9A8" : "#B3AFA8")),
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };
        }
        DockPanel.SetDock(badgeElement, Dock.Right);
        header.Children.Add(badgeElement);

        StackPanel titleRow = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new Ellipse
        {
            Width = 5, Height = 5,
            Fill = Ink(opts.Map is null ? "#8C96A0" : (opts.IntroBoostActive ? "#FFFFCC66" : (opts.IsAutoDetected ? "#7FD9A8" : "#EFC388"))),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = opts.Map is not null ? opts.Map.DisplayName(opts.RussianNames) : "Ожидание карты…",
            Foreground = Ink(opts.Theme == "Contrast" ? "#FFFFFF" : "#F1EBE2"),
            FontSize = Math.Clamp(canvasSize * 0.048, 10.5, 13.5),
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        header.Children.Add(titleRow);
        root.Children.Add(header);

        // Map viewport (side-by-side for multi-floor GIFs, single frame otherwise)
        string frameBorderColor = opts.IntroBoostActive && !opts.DragMode
            ? "#B8EFC388"
            : (opts.Theme == "Contrast" ? "#55FFFFFF" : "#2EFFFFFF");
        string frameBgColor = opts.Theme == "Glass" ? "#28111317" : "#66101215";

        if (isDualFloor)
        {
            Grid splitGrid = new() { Width = contentWidth, Height = tileSize };
            splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(tileSize) });
            splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(floorGap) });
            splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(tileSize) });

            for (int idx = 0; idx < 2; idx++)
            {
                Grid tileHost = BuildSingleImageHost(customFrames[idx], tileSize, opts);
                Border floorBadge = new()
                {
                    Background = Ink("#DD111317"),
                    BorderBrush = Ink(idx == 0 ? "#AAEFC388" : "#AA5DD3D9"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 1, 4, 1),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(4, 4, 0, 0),
                    Child = new TextBlock
                    {
                        Text = idx == 0 ? "1Э" : "2Э",
                        Foreground = Ink(idx == 0 ? "#FFFFE08A" : "#FF8CF0F4"),
                        FontSize = Math.Clamp(tileSize * 0.048, 9, 11),
                        FontWeight = FontWeights.Bold
                    }
                };
                tileHost.Children.Add(floorBadge);

                Border tileFrame = new()
                {
                    Child = tileHost,
                    Background = Ink(frameBgColor),
                    BorderBrush = Ink(frameBorderColor),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6)
                };
                Grid.SetColumn(tileFrame, idx == 0 ? 0 : 2);
                splitGrid.Children.Add(tileFrame);
            }
            root.Children.Add(splitGrid);
        }
        else
        {
            Grid mapHost;
            if (customFrames.Length == 1)
            {
                mapHost = BuildSingleImageHost(customFrames[0], canvasSize, opts);
            }
            else
            {
                mapHost = new Grid { Width = canvasSize, Height = canvasSize, ClipToBounds = true };
                mapHost.Children.Add(BuildVectorMapCanvas(canvasSize, opts));
                mapHost.Children.Add(BuildClockDialCanvas(canvasSize, opts, drawSpokes: true));
            }

            Border mapFrame = new()
            {
                Child = mapHost,
                Background = Ink(frameBgColor),
                BorderBrush = Ink(frameBorderColor),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6)
            };
            root.Children.Add(mapFrame);
        }

        // High-contrast 12-o'clock visual anchor badge
        string anchorText = opts.Map is not null
            ? (!string.IsNullOrWhiteSpace(opts.Map.Anchor12Ru) ? opts.Map.Anchor12Ru : opts.Map.NotesRu)
            : "";

        if (!string.IsNullOrWhiteSpace(anchorText))
        {
            TextBlock anchorBlock = new()
            {
                FontSize = Math.Clamp(canvasSize * 0.04, 9.5, 11.3),
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = 36,
                LineHeight = Math.Clamp(canvasSize * 0.052, 12.5, 15.0)
            };
            anchorBlock.Inlines.Add(new Run("▲ ")
            {
                Foreground = Ink("#FFFFCC66"),
                FontWeight = FontWeights.Bold
            });
            anchorBlock.Inlines.Add(new Run(anchorText)
            {
                Foreground = Ink(opts.Theme == "Contrast" ? "#FFFFFFFF" : "#F3EDE4"),
                FontWeight = FontWeights.SemiBold
            });

            root.Children.Add(new Border
            {
                Background = Ink(opts.Theme == "Contrast" ? "#EE101214" : "#CC181B20"),
                BorderBrush = Ink(opts.IntroBoostActive ? "#CCEFC388" : "#55EFC388"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 3.5, 6, 3.5),
                Margin = new Thickness(0, 5, 0, 0),
                Child = anchorBlock
            });
        }
        else
        {
            root.Children.Add(new TextBlock
            {
                Text = "Ожидание автоопределения карты (старт / Tab)",
                Foreground = Ink(opts.Theme == "Contrast" ? "#DDD7CE" : "#9E9A92"),
                FontSize = Math.Clamp(canvasSize * 0.038, 9.2, 11.0),
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = 28,
                Margin = new Thickness(1, 5, 1, 0)
            });
        }

        return root;
    }

    private static Grid BuildSingleImageHost(BitmapSource bitmap, double size, MapOverlayOptions opts)
    {
        Grid host = new() { Width = size, Height = size, ClipToBounds = true };
        double pad = opts.ShowClockDial ? Math.Round(size * 0.10) : 0;
        Image img = new()
        {
            Source = bitmap,
            Width = Math.Max(1, size - pad * 2),
            Height = Math.Max(1, size - pad * 2),
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(opts.RotationDegrees)
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        host.Children.Add(img);

        if (opts.ShowClockDial)
            host.Children.Add(BuildClockDialCanvas(size, opts, drawSpokes: false));

        return host;
    }

    private static Canvas BuildVectorMapCanvas(double size, MapOverlayOptions opts)
    {
        Canvas canvas = new() { Width = size, Height = size };
        double cx = size / 2.0;
        double cy = size / 2.0;
        double arenaRadius = size * 0.34;
        string shape = opts.Map?.Shape ?? "square";

        // Determine arena aspect ratio and rotate by RotationDegrees
        double wFactor = shape switch { "wide" => 1.12, "tall" => 0.78, "indoor" => 1.02, _ => 0.96 };
        double hFactor = shape switch { "wide" => 0.78, "tall" => 1.12, "indoor" => 0.92, _ => 0.96 };
        if (opts.RotationDegrees is 90 or 270)
            (wFactor, hFactor) = (hFactor, wFactor);

        double aw = arenaRadius * 2 * wFactor;
        double ah = arenaRadius * 2 * hFactor;
        double ax = cx - aw / 2.0;
        double ay = cy - ah / 2.0;

        // Arena silhouette
        Border arena = new()
        {
            Width = aw,
            Height = ah,
            CornerRadius = new CornerRadius(shape == "indoor" ? 4 : 10),
            Background = Ink(shape == "indoor" ? "#34272F38" : "#2E1E2924"),
            BorderBrush = Ink(shape == "indoor" ? "#669AB3CC" : "#587D9C84"),
            BorderThickness = new Thickness(1.2)
        };
        Canvas.SetLeft(arena, ax);
        Canvas.SetTop(arena, ay);
        canvas.Children.Add(arena);

        // Subtle inner grid lines (3x3 tiles)
        for (int i = 1; i <= 2; i++)
        {
            double gx = ax + aw * i / 3.0;
            double gy = ay + ah * i / 3.0;
            canvas.Children.Add(new Line
            {
                X1 = gx, Y1 = ay + 4, X2 = gx, Y2 = ay + ah - 4,
                Stroke = Ink("#1CFFFFFF"), StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 2, 3 }
            });
            canvas.Children.Add(new Line
            {
                X1 = ax + 4, Y1 = gy, X2 = ax + aw - 4, Y2 = gy,
                Stroke = Ink("#1CFFFFFF"), StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 2, 3 }
            });
        }

        if (opts.Map is null)
            return canvas;

        // Landmark: Main Building
        Point mainPt = ClockToPoint(cx, cy, aw * 0.34, ah * 0.34, opts.Map.MainPos, opts.RotationDegrees);
        AddLandmark(canvas, mainPt,
            opts.Map.Shape == "indoor" ? "ЦЕНТР" : "МЭЙН",
            "#5C462A", "#EFC388", "#F7E1BE",
            Math.Clamp(size * 0.22, 42, 66), Math.Clamp(size * 0.095, 18, 25));

        // Landmark: Killer Shack (when present and distinct from Main)
        if (opts.Map.ShackPos >= 0 && !(opts.Map.MainPos == 0 && opts.Map.ShackPos == 0))
        {
            Point shackPt = ClockToPoint(cx, cy, aw * 0.36, ah * 0.36, opts.Map.ShackPos, opts.RotationDegrees);
            AddLandmark(canvas, shackPt,
                "ЛАЧУГА",
                "#243B3E", "#75B8BE", "#CBEBEF",
                Math.Clamp(size * 0.22, 44, 66), Math.Clamp(size * 0.088, 17, 23));
        }
        else if (opts.Map.MainPos == 0 && opts.Map.ShackPos == 0)
        {
            // Maps like Wreckers' Yard / Rotten Fields where Shack IS in the center
            AddLandmark(canvas, new Point(cx, cy),
                "ЛАЧУГА",
                "#243B3E", "#75B8BE", "#CBEBEF",
                Math.Clamp(size * 0.24, 48, 70), Math.Clamp(size * 0.095, 18, 25));
        }

        return canvas;
    }

    private static Point ClockToPoint(double cx, double cy, double rx, double ry, int clockHour, int rotationDeg)
    {
        if (clockHour <= 0)
            return new Point(cx, cy);

        double angleDeg = (clockHour % 12) * 30.0 + rotationDeg;
        double rad = (angleDeg - 90.0) * Math.PI / 180.0;
        return new Point(cx + rx * Math.Cos(rad), cy + ry * Math.Sin(rad));
    }

    private static void AddLandmark(Canvas canvas, Point center, string text, string bg, string border, string fg, double w, double h)
    {
        Border marker = new()
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(4),
            Background = Ink(bg),
            BorderBrush = Ink(border),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = text,
                Foreground = Ink(fg),
                FontSize = Math.Clamp(h * 0.46, 8, 10.5),
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Canvas.SetLeft(marker, center.X - w / 2.0);
        Canvas.SetTop(marker, center.Y - h / 2.0);
        canvas.Children.Add(marker);
    }

    private static Canvas BuildClockDialCanvas(double size, MapOverlayOptions opts, bool drawSpokes)
    {
        Canvas canvas = new() { Width = size, Height = size, IsHitTestVisible = false };
        double cx = size / 2.0;
        double cy = size / 2.0;
        double ringR = size * 0.425;

        // Subtle outer clock circle
        Ellipse ring = new()
        {
            Width = ringR * 2,
            Height = ringR * 2,
            Stroke = Ink(opts.Theme == "Contrast" ? "#55EFC388" : "#34EFC388"),
            StrokeThickness = 1
        };
        Canvas.SetLeft(ring, cx - ringR);
        Canvas.SetTop(ring, cy - ringR);
        canvas.Children.Add(ring);

        double badgeSize = Math.Clamp(size * 0.088, 17, 24);
        double fontSize = Math.Clamp(size * 0.044, 8.5, 11.5);

        for (int hour = 1; hour <= 12; hour++)
        {
            double angleDeg = (hour % 12) * 30.0;
            double rad = (angleDeg - 90.0) * Math.PI / 180.0;
            double cos = Math.Cos(rad);
            double sin = Math.Sin(rad);
            bool isTwelve = hour == 12;
            bool isSix = hour == 6;
            bool isCardinal = hour is 3 or 6 or 9 or 12;

            if (drawSpokes)
            {
                double innerR = size * 0.09;
                double outerR = ringR - badgeSize * 0.56;
                string spokeColor = isTwelve ? "#66FFCC66" : (isSix ? "#555DD3D9" : (isCardinal ? "#28EFC388" : "#12FFFFFF"));
                canvas.Children.Add(new Line
                {
                    X1 = cx + innerR * cos,
                    Y1 = cy + innerR * sin,
                    X2 = cx + outerR * cos,
                    Y2 = cy + outerR * sin,
                    Stroke = Ink(spokeColor),
                    StrokeThickness = isTwelve ? 1.6 : (isSix ? 1.4 : 0.8)
                });
            }

            double bx = cx + ringR * cos;
            double by = cy + ringR * sin;
            double bw = isTwelve ? badgeSize * 1.65 : badgeSize;
            double bh = isTwelve ? badgeSize * 1.04 : badgeSize;

            string bg = isTwelve ? "#EB4B3618" : (isSix ? "#E615383E" : (isCardinal ? "#D8191B1E" : "#B8141619"));
            string brd = isTwelve ? "#FFFFCC66" : (isSix ? "#FF5DD3D9" : (isCardinal ? "#88EFC388" : "#34FFFFFF"));
            string fg = isTwelve ? "#FFFFE08A" : (isSix ? "#FF8CF0F4" : (isCardinal ? "#FFF5F2EC" : "#FFB8B3AA"));

            Border numBadge = new()
            {
                Width = bw,
                Height = bh,
                CornerRadius = new CornerRadius(bh / 2.0),
                Background = Ink(bg),
                BorderBrush = Ink(brd),
                BorderThickness = new Thickness(isTwelve || isSix ? 1.3 : 0.8),
                Child = new TextBlock
                {
                    Text = isTwelve ? "▲12" : hour.ToString(),
                    Foreground = Ink(fg),
                    FontSize = isTwelve ? fontSize + 0.2 : fontSize,
                    FontWeight = isCardinal ? FontWeights.Bold : FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Canvas.SetLeft(numBadge, bx - bw / 2.0);
            Canvas.SetTop(numBadge, by - bh / 2.0);
            canvas.Children.Add(numBadge);
        }

        return canvas;
    }

    private BitmapSource[] LoadCustomImageFrames(string path) =>
        LoadCachedBitmapFrames(imageCache, path, maxSingleWidth: 640, maxMultiWidth: 480, "map-image", "Не удалось загрузить изображение карты");
}
