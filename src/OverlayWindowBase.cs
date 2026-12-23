using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RavenHud;

internal abstract class OverlayWindowBase : Window
{
    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);

    protected readonly Border panel;

    private bool? currentClickThrough;
    private bool dragModeActive;
    private Color? lastBackgroundColor;
    private int lastPosX;
    private int lastPosY;
    private bool? lastTopmost;
    private bool hasAppliedPosition;

    internal bool IsDragging { get; private set; }
    public event Action<Point>? PositionDragged;

    protected OverlayWindowBase(string title, Thickness defaultPadding)
    {
        Title = title;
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

        panel = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderBrush = Ink("#A57C6248"),
            BorderThickness = new Thickness(1),
            Padding = defaultPadding
        };
        Content = panel;

        SourceInitialized += (_, _) => SetClickThrough(!dragModeActive);
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
                hasAppliedPosition = false;
        };
        MouseLeftButtonDown += OnOverlayMouseDown;
    }

    internal void ResetPositionCache() => hasAppliedPosition = false;

    protected void SetDragMode(bool dragMode)
    {
        dragModeActive = dragMode;
        SetClickThrough(!dragMode);
    }

    protected void ApplyOuterTheme(string theme, double opacity, bool dragMode)
    {
        ApplyOuterBackground(theme, opacity);
        if (dragMode)
        {
            panel.BorderBrush = Ink("#FFEFC388");
            panel.BorderThickness = new Thickness(1.5);
            panel.CornerRadius = new CornerRadius(8);
            Cursor = Cursors.SizeAll;
            return;
        }

        Cursor = Cursors.Arrow;
        switch (theme)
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

    protected void ApplyOuterBackground(string theme, double opacity)
    {
        double alphaFactor = theme switch
        {
            "Glass" => opacity * 0.62,
            "Contrast" => Math.Min(1.0, opacity * 1.12),
            _ => opacity
        };
        byte a = (byte)Math.Round(Math.Clamp(alphaFactor, 0.12, 1.0) * 255);
        Color baseColor = theme switch
        {
            "Glass" => Color.FromArgb(a, 14, 16, 20),
            "Contrast" => Color.FromArgb(a, 9, 10, 12),
            _ => Color.FromArgb(a, 19, 21, 24)
        };
        if (lastBackgroundColor == baseColor)
            return;

        lastBackgroundColor = baseColor;
        SolidColorBrush bg = new(baseColor);
        bg.Freeze();
        panel.Background = bg;
    }

    internal void MoveTo(Point physicalPixels, bool topmost)
    {
        if (currentClickThrough is null)
            SetClickThrough(!dragModeActive);

        int x = (int)Math.Round(physicalPixels.X);
        int y = (int)Math.Round(physicalPixels.Y);
        if (hasAppliedPosition && lastPosX == x && lastPosY == y && lastTopmost == topmost)
            return;

        const uint noSize = 0x0001;
        const uint noZOrder = 0x0004;
        const uint noActivate = 0x0010;
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0)
            return;

        if (topmost)
        {
            if (!Topmost)
                Topmost = true;
            SetWindowPos(hwnd, new nint(-1), x, y, 0, 0, noSize | noActivate);
        }
        else
        {
            if (Topmost)
                Topmost = false;
            SetWindowPos(hwnd, 0, x, y, 0, 0, noSize | noZOrder | noActivate);
        }

        lastPosX = x;
        lastPosY = y;
        lastTopmost = topmost;
        hasAppliedPosition = true;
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
            {
                lastPosX = rect.Left;
                lastPosY = rect.Top;
                hasAppliedPosition = true;
                PositionDragged?.Invoke(new Point(rect.Left, rect.Top));
            }
            else
            {
                hasAppliedPosition = false;
            }
        }
        catch (Exception ex)
        {
            AppLogger.LogRateLimited("overlay-drag-move", "Ошибка перетаскивания окна оверлея.", ex);
        }
        finally
        {
            IsDragging = false;
        }
    }

    protected static BitmapSource? LoadCachedBitmap(
        Dictionary<string, BitmapSource?> cache,
        string path,
        int decodePixelWidth,
        string logKeyPrefix,
        string logDescription)
    {
        if (cache.TryGetValue(path, out BitmapSource? cached))
            return cached;

        try
        {
            BitmapImage bmp = new();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.DecodePixelWidth = decodePixelWidth;
            bmp.EndInit();
            bmp.Freeze();
            cache[path] = bmp;
            return bmp;
        }
        catch (Exception ex)
        {
            // Never cache null so transient read/decode failures can recover on next redraw or cache clear.
            AppLogger.LogRateLimited($"{logKeyPrefix}-{path}", $"{logDescription} ({path}).", ex);
            return null;
        }
    }

    protected static BitmapSource[] LoadCachedBitmapFrames(
        Dictionary<string, BitmapSource[]> cache,
        string path,
        int maxSingleWidth,
        int maxMultiWidth,
        string logKeyPrefix,
        string logDescription)
    {
        if (cache.TryGetValue(path, out BitmapSource[]? cached))
            return cached;

        try
        {
            using FileStream fs = File.OpenRead(path);
            BitmapDecoder decoder = BitmapDecoder.Create(
                fs,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);

            if (decoder.Frames.Count >= 2)
            {
                BitmapSource[] multi = DecodeMultiFrameKeyBitmaps(decoder, maxMultiWidth);
                if (multi.Length > 0)
                {
                    cache[path] = multi;
                    return multi;
                }
            }

            if (decoder.Frames.Count >= 1)
            {
                BitmapSource single = DownscaleAndFreeze(decoder.Frames[0], maxSingleWidth);
                BitmapSource[] result = [single];
                cache[path] = result;
                return result;
            }

            return [];
        }
        catch (Exception ex)
        {
            // Never cache failures so transient read/decode errors can recover on next redraw or cache clear.
            AppLogger.LogRateLimited($"{logKeyPrefix}-{path}", $"{logDescription} ({path}).", ex);
            return [];
        }
    }

    private static BitmapSource[] DecodeMultiFrameKeyBitmaps(BitmapDecoder decoder, int maxWidth)
    {
        int canvasW = decoder.Frames[0].PixelWidth;
        int canvasH = decoder.Frames[0].PixelHeight;
        if (canvasW <= 0 || canvasH <= 0)
            return [];

        List<(BitmapSource Image, int Delay)> composited = new(decoder.Frames.Count);
        BitmapSource? prevCanvas = null;

        for (int i = 0; i < decoder.Frames.Count; i++)
        {
            BitmapFrame frame = decoder.Frames[i];
            int left = 0, top = 0, delay = 0, disposal = 0;
            if (frame.Metadata is BitmapMetadata meta)
            {
                left = ReadGifInt(meta, "/imgdesc/Left");
                top = ReadGifInt(meta, "/imgdesc/Top");
                delay = ReadGifInt(meta, "/grctlext/Delay");
                disposal = ReadGifInt(meta, "/grctlext/Disposal");
            }

            DrawingVisual dv = new();
            using (DrawingContext dc = dv.RenderOpen())
            {
                if (prevCanvas is not null)
                    dc.DrawImage(prevCanvas, new Rect(0, 0, canvasW, canvasH));
                dc.DrawImage(frame, new Rect(left, top, frame.PixelWidth, frame.PixelHeight));
            }

            RenderTargetBitmap rtb = new(canvasW, canvasH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();

            composited.Add((rtb, delay));
            // Disposal 2 = restore to background (skip keeping this frame for the next delta).
            if (disposal != 2)
                prevCanvas = rtb;
        }

        List<BitmapSource> held = composited
            .Where(item => item.Delay >= 50)
            .Select(item => DownscaleAndFreeze(item.Image, maxWidth))
            .Take(2)
            .ToList();

        if (held.Count >= 2)
            return held.ToArray();

        // Fallback for 2-frame GIFs without long pause delays: first and middle/second frame.
        int secondIndex = composited.Count == 2 ? 1 : composited.Count / 2;
        if (secondIndex > 0 && secondIndex < composited.Count)
            return [DownscaleAndFreeze(composited[0].Image, maxWidth), DownscaleAndFreeze(composited[secondIndex].Image, maxWidth)];

        return [DownscaleAndFreeze(composited[0].Image, maxWidth)];
    }

    private static BitmapSource DownscaleAndFreeze(BitmapSource source, int maxDimension)
    {
        int maxSide = Math.Max(source.PixelWidth, source.PixelHeight);
        if (maxSide <= maxDimension)
        {
            if (source.CanFreeze && !source.IsFrozen)
                source.Freeze();
            return source;
        }

        double scale = (double)maxDimension / maxSide;
        TransformedBitmap scaled = new(source, new ScaleTransform(scale, scale));
        scaled.Freeze();
        return scaled;
    }

    private static int ReadGifInt(BitmapMetadata meta, string query)
    {
        try
        {
            object? val = meta.GetQuery(query);
            return val is null ? 0 : Convert.ToInt32(val);
        }
        catch
        {
            return 0;
        }
    }

    protected static SolidColorBrush Ink(string color)
    {
        if (BrushCache.TryGetValue(color, out SolidColorBrush? cached))
            return cached;
        SolidColorBrush brush = new((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        BrushCache[color] = brush;
        return brush;
    }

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
