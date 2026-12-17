using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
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
    bool DragMode);

internal sealed class MapOverlayWindow : Window
{
    private readonly Border panel = new()
    {
        CornerRadius = new CornerRadius(8),
        BorderBrush = Ink("#A57C6248"),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(10, 8, 10, 9)
    };
    private readonly Dictionary<string, BitmapSource?> imageCache = new(StringComparer.OrdinalIgnoreCase);

    private string? renderKey;
    private Size naturalSize;
    private bool? currentClickThrough;
    private bool dragModeActive;

    internal bool IsDragging { get; private set; }
    public event Action<Point>? PositionDragged;

    internal MapOverlayWindow()
    {
        Title = "RavenHUD — мини-карта";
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
        SourceInitialized += (_, _) => SetClickThrough(!dragModeActive);
        MouseLeftButtonDown += OnOverlayMouseDown;
    }

    internal void ClearImageCache() => imageCache.Clear();

    internal Size UpdateMap(MapOverlayOptions opts)
    {
        dragModeActive = opts.DragMode;
        SetClickThrough(!opts.DragMode);

        string newKey = $"{opts.Map?.Id}|{opts.CustomImagePath}|{opts.IsAutoDetected}|{opts.RussianNames}|{opts.Size:0}|{opts.RotationDegrees}|{opts.ShowClockDial}|{opts.Theme}|{opts.DragMode}";
        if (renderKey != newKey)
        {
            renderKey = newKey;
            ApplyOuterTheme(opts);
            panel.Child = BuildContent(opts);
            panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            naturalSize = panel.DesiredSize;
        }
        else
        {
            ApplyOuterBackground(opts);
        }

        return naturalSize;
    }

    private void ApplyOuterTheme(MapOverlayOptions opts)
    {
        ApplyOuterBackground(opts);
        if (opts.DragMode)
        {
            panel.BorderBrush = Ink("#FFEFC388");
            panel.BorderThickness = new Thickness(1.5);
            panel.CornerRadius = new CornerRadius(8);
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
                break;
            case "Contrast":
                panel.BorderBrush = Ink("#D8A68253");
                panel.BorderThickness = new Thickness(1.5);
                panel.CornerRadius = new CornerRadius(7);
                break;
            default:
                panel.BorderBrush = Ink("#A57C6248");
                panel.BorderThickness = new Thickness(1);
                panel.CornerRadius = new CornerRadius(8);
                break;
        }
    }

    private void ApplyOuterBackground(MapOverlayOptions opts)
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

    private StackPanel BuildContent(MapOverlayOptions opts)
    {
        double canvasSize = Math.Clamp(opts.Size, 150, 420);
        StackPanel root = new() { Width = canvasSize };

        // Header row
        DockPanel header = new() { Margin = new Thickness(0, 0, 0, 6) };
        string badgeText = opts.DragMode
            ? "ПЕРЕТАЩИ"
            : opts.RotationDegrees != 0
                ? $"{(opts.IsAutoDetected ? "АВТО" : "КАРТА")} · {opts.RotationDegrees}°"
                : (opts.IsAutoDetected ? "АВТО" : "КАРТА");
        TextBlock badge = new()
        {
            Text = badgeText,
            Foreground = Ink(opts.DragMode ? "#EFC388" : (opts.IsAutoDetected ? "#7FD9A8" : "#B3AFA8")),
            FontSize = 9.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        DockPanel.SetDock(badge, Dock.Right);
        header.Children.Add(badge);

        StackPanel titleRow = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new Ellipse
        {
            Width = 5, Height = 5,
            Fill = Ink(opts.Map is null ? "#8C96A0" : (opts.IsAutoDetected ? "#7FD9A8" : "#EFC388")),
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

        // Map viewport
        Grid mapHost = new()
        {
            Width = canvasSize,
            Height = canvasSize,
            ClipToBounds = true
        };

        BitmapSource? customBitmap = !string.IsNullOrWhiteSpace(opts.CustomImagePath)
            ? LoadCustomImage(opts.CustomImagePath)
            : null;

        if (customBitmap is not null)
        {
            double pad = opts.ShowClockDial ? Math.Round(canvasSize * 0.10) : 0;
            Image img = new()
            {
                Source = customBitmap,
                Width = canvasSize - pad * 2,
                Height = canvasSize - pad * 2,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform(opts.RotationDegrees)
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            mapHost.Children.Add(img);

            if (opts.ShowClockDial)
                mapHost.Children.Add(BuildClockDialCanvas(canvasSize, opts, drawSpokes: false));
        }
        else
        {
            mapHost.Children.Add(BuildVectorMapCanvas(canvasSize, opts));
            mapHost.Children.Add(BuildClockDialCanvas(canvasSize, opts, drawSpokes: true));
        }

        Border mapFrame = new()
        {
            Child = mapHost,
            Background = Ink(opts.Theme == "Glass" ? "#28111317" : "#66101215"),
            BorderBrush = Ink(opts.Theme == "Contrast" ? "#55FFFFFF" : "#2EFFFFFF"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };
        root.Children.Add(mapFrame);

        // Footer hint
        string footerText = customBitmap is not null
            ? $"Своя карта · {System.IO.Path.GetFileNameWithoutExtension(opts.CustomImagePath)}"
            : (opts.Map is not null && !string.IsNullOrWhiteSpace(opts.Map.NotesRu)
                ? opts.Map.NotesRu
                : "Нажми Tab в матче или выбери карту вручную");

        root.Children.Add(new TextBlock
        {
            Text = footerText,
            Foreground = Ink(opts.Theme == "Contrast" ? "#DDD7CE" : "#9E9A92"),
            FontSize = Math.Clamp(canvasSize * 0.04, 9.5, 11.5),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 28,
            Margin = new Thickness(1, 5, 1, 0)
        });

        return root;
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
        double ringR = size * 0.43;

        // Subtle outer clock circle
        Ellipse ring = new()
        {
            Width = ringR * 2,
            Height = ringR * 2,
            Stroke = Ink(opts.Theme == "Contrast" ? "#44EFC388" : "#2AEFC388"),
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
            bool isCardinal = hour is 3 or 6 or 9 or 12;

            if (drawSpokes)
            {
                double innerR = size * 0.09;
                double outerR = ringR - badgeSize * 0.55;
                canvas.Children.Add(new Line
                {
                    X1 = cx + innerR * cos,
                    Y1 = cy + innerR * sin,
                    X2 = cx + outerR * cos,
                    Y2 = cy + outerR * sin,
                    Stroke = Ink(isCardinal ? "#24EFC388" : "#12FFFFFF"),
                    StrokeThickness = isTwelve ? 1.2 : 0.8
                });
            }

            double bx = cx + ringR * cos;
            double by = cy + ringR * sin;

            Border numBadge = new()
            {
                Width = badgeSize,
                Height = badgeSize,
                CornerRadius = new CornerRadius(badgeSize / 2.0),
                Background = Ink(isTwelve ? "#E6463623" : (isCardinal ? "#D8191B1E" : "#B8141619")),
                BorderBrush = Ink(isTwelve ? "#FFEFC388" : (isCardinal ? "#88EFC388" : "#34FFFFFF")),
                BorderThickness = new Thickness(isTwelve ? 1.2 : 0.8),
                Child = new TextBlock
                {
                    Text = hour.ToString(),
                    Foreground = Ink(isTwelve ? "#FFEFC388" : (isCardinal ? "#FFF5F2EC" : "#FFB8B3AA")),
                    FontSize = isTwelve ? fontSize + 0.5 : fontSize,
                    FontWeight = isCardinal ? FontWeights.Bold : FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Canvas.SetLeft(numBadge, bx - badgeSize / 2.0);
            Canvas.SetTop(numBadge, by - badgeSize / 2.0);
            canvas.Children.Add(numBadge);
        }

        return canvas;
    }

    private BitmapSource? LoadCustomImage(string path)
    {
        if (imageCache.TryGetValue(path, out BitmapSource? cached))
            return cached;

        try
        {
            BitmapImage bmp = new();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.DecodePixelWidth = 640;
            bmp.EndInit();
            bmp.Freeze();
            imageCache[path] = bmp;
            return bmp;
        }
        catch
        {
            imageCache[path] = null;
            return null;
        }
    }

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
