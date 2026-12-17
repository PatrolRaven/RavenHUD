using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace RavenHud;

internal sealed record WindowTarget(nint Handle, string Title, string ClassName, Rect Bounds, bool IsPrimaryMonitor)
{
    public bool IsDeadByDaylightGame =>
        string.Equals(ClassName, "UnrealWindow", StringComparison.OrdinalIgnoreCase)
        && Title.Replace(" ", "").Contains("DeadByDaylight", StringComparison.OrdinalIgnoreCase);

    public override string ToString() =>
        $"{Title} ({Bounds.Width:0}×{Bounds.Height:0} · {(IsPrimaryMonitor ? "Осн." : "Доп.")})";
}

internal sealed unsafe class WindowCaptureService : IDisposable
{
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IidDxgiDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    private static readonly Guid IidDirect3DDxgiAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IidD3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    private readonly object sync = new();

    private nint d3dDevice;
    private nint d3dContext;
    private nint stagingTexture;
    private int stagingWidth;
    private int stagingHeight;
    private IDirect3DDevice? winrtDevice;
    private GraphicsCaptureItem? captureItem;
    private Direct3D11CaptureFramePool? framePool;
    private GraphicsCaptureSession? session;
    private SizeInt32 lastSize;
    private long lastEmitTicks;
    private int writingFrame;
    private bool disposed;

    public nint TargetHandle { get; private set; }
    public bool IsCapturing => session is not null;

    public event Action<byte[], int, int>? FrameCaptured;
    public event Action? CaptureClosed;
    public event Action<string>? CaptureError;

    private static readonly HashSet<string> IgnoredWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "CEF-OSC-WIDGET", "Windows.UI.Core.CoreWindow"
    };

    private static readonly HashSet<string> IgnoredWindowTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Program Manager", "Discord Overlay", "NVIDIA GeForce Overlay"
    };

    private static readonly HashSet<string> BrowserClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Chrome_WidgetWin_1", "MozillaWindowClass", "ApplicationFrameWindow"
    };

    public static List<WindowTarget> EnumerateVisibleWindows(nint excludeHwnd)
    {
        List<WindowTarget> results = [];
        double primaryW = SystemParameters.PrimaryScreenWidth;
        double primaryH = SystemParameters.PrimaryScreenHeight;

        EnumWindows((hwnd, _) =>
        {
            if (hwnd == excludeHwnd || !IsWindowVisible(hwnd))
                return true;

            int cloaked = 0;
            if (DwmGetWindowAttribute(hwnd, 14, out cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            int len = GetWindowTextLength(hwnd);
            if (len <= 0)
                return true;

            StringBuilder sb = new(len + 1);
            if (GetWindowText(hwnd, sb, sb.Capacity) <= 0)
                return true;

            string title = sb.ToString().Trim();
            if (title.Length == 0
                || title.StartsWith("RavenHUD", StringComparison.OrdinalIgnoreCase)
                || IgnoredWindowTitles.Contains(title))
                return true;

            StringBuilder cb = new(128);
            string className = GetClassName(hwnd, cb, cb.Capacity) > 0 ? cb.ToString() : "";
            if (IgnoredWindowClasses.Contains(className))
                return true;

            if (TryGetWindowBounds(hwnd, out Rect rect) && rect.Width >= 200 && rect.Height >= 150)
            {
                double cx = rect.Left + rect.Width / 2.0;
                double cy = rect.Top + rect.Height / 2.0;
                bool isPrimary = IsPointOnPrimaryMonitor(cx, cy, primaryW, primaryH);
                results.Add(new WindowTarget(hwnd, title, className, rect, isPrimary));
            }

            return true;
        }, 0);

        return results
            .OrderByDescending(w => w.IsDeadByDaylightGame)
            .ThenByDescending(w => w.IsPrimaryMonitor)
            .ThenBy(w => w.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static WindowTarget? FindDeadByDaylightWindow(IEnumerable<WindowTarget> windows)
    {
        List<WindowTarget> list = windows.ToList();
        WindowTarget? unreal = list
            .Where(w => w.IsDeadByDaylightGame)
            .OrderByDescending(w => w.IsPrimaryMonitor)
            .ThenByDescending(w => w.Bounds.Width * w.Bounds.Height)
            .FirstOrDefault();
        if (unreal is not null)
            return unreal;

        return list
            .Where(w => !BrowserClasses.Contains(w.ClassName)
                        && w.Title.Replace(" ", "").Contains("DeadByDaylight", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(w => w.IsPrimaryMonitor)
            .ThenByDescending(w => w.Bounds.Width * w.Bounds.Height)
            .FirstOrDefault();
    }

    public static double GetWindowDpiScale(nint hwnd, double fallback = 1.0)
    {
        if (hwnd == 0)
            return fallback;
        try
        {
            uint dpi = GetDpiForWindow(hwnd);
            if (dpi >= 96 && dpi <= 480)
                return dpi / 96.0;
        }
        catch
        {
        }
        return fallback;
    }

    private static bool IsPointOnPrimaryMonitor(double px, double py, double fallbackW, double fallbackH)
    {
        try
        {
            System.Drawing.Rectangle b = System.Windows.Forms.Screen.PrimaryScreen?.Bounds
                ?? new System.Drawing.Rectangle(0, 0, (int)fallbackW, (int)fallbackH);
            return px >= b.Left && px < b.Right && py >= b.Top && py < b.Bottom;
        }
        catch
        {
            return px >= 0 && py >= 0;
        }
    }

    public static bool TryGetWindowBounds(nint hwnd, out Rect physicalRect)
    {
        if (DwmGetWindowAttributeRect(hwnd, 9, out WinRect dwmRect, sizeof(WinRect)) == 0
            && dwmRect.Right > dwmRect.Left && dwmRect.Bottom > dwmRect.Top)
        {
            physicalRect = new Rect(dwmRect.Left, dwmRect.Top, dwmRect.Right - dwmRect.Left, dwmRect.Bottom - dwmRect.Top);
            return true;
        }
        if (GetWindowRect(hwnd, out WinRect winRect) && winRect.Right > winRect.Left && winRect.Bottom > winRect.Top)
        {
            physicalRect = new Rect(winRect.Left, winRect.Top, winRect.Right - winRect.Left, winRect.Bottom - winRect.Top);
            return true;
        }
        physicalRect = Rect.Empty;
        return false;
    }

    public static bool IsWindowAlive(nint hwnd) => hwnd != 0 && IsWindow(hwnd);
    public static bool IsWindowMinimized(nint hwnd) => hwnd != 0 && IsIconic(hwnd);
    public static bool IsWindowFocused(nint hwnd) => hwnd != 0 && GetForegroundWindow() == hwnd;

    public void Start(nint hwnd)
    {
        Stop();
        if (!GraphicsCaptureSession.IsSupported())
            throw new NotSupportedException("Windows Graphics Capture не поддерживается в этой системе.");
        if (!IsWindow(hwnd))
            throw new InvalidOperationException("Выбранное окно больше не существует.");

        lock (sync)
        {
            EnsureD3DDevice();
            captureItem = CreateItemForWindow(hwnd);
            if (captureItem is null)
                throw new InvalidOperationException("Не удалось создать элемент захвата окна (CreateForWindow).");

            TargetHandle = hwnd;
            lastSize = captureItem.Size;
            lastEmitTicks = 0;

            captureItem.Closed += OnItemClosed;
            framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                winrtDevice!,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                lastSize);
            framePool.FrameArrived += OnFrameArrived;

            session = framePool.CreateCaptureSession(captureItem);
            try { session.IsCursorCaptureEnabled = false; } catch { /* Older Windows 10 builds */ }
            session.StartCapture();
        }
    }

    public void Stop()
    {
        lock (sync)
        {
            TargetHandle = 0;
            if (session is not null)
            {
                try { session.Dispose(); } catch { }
                session = null;
            }
            if (framePool is not null)
            {
                framePool.FrameArrived -= OnFrameArrived;
                try { framePool.Dispose(); } catch { }
                framePool = null;
            }
            if (captureItem is not null)
            {
                captureItem.Closed -= OnItemClosed;
                captureItem = null;
            }
            ReleaseCom(ref stagingTexture);
            stagingWidth = stagingHeight = 0;
        }
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
    {
        Stop();
        CaptureClosed?.Invoke();
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        using Direct3D11CaptureFrame? frame = sender.TryGetNextFrame();
        if (frame is null || disposed)
            return;

        SizeInt32 contentSize = frame.ContentSize;
        if (contentSize.Width <= 0 || contentSize.Height <= 0)
            return;

        if (contentSize.Width != lastSize.Width || contentSize.Height != lastSize.Height)
        {
            lock (sync)
            {
                if (framePool is null || winrtDevice is null)
                    return;
                lastSize = contentSize;
                framePool.Recreate(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, lastSize);
            }
            return;
        }

        // Throttle captures to ~3 Hz to keep CPU/GPU usage minimal while updating well under 1 second.
        long now = Environment.TickCount64;
        if (now - Volatile.Read(ref lastEmitTicks) < 330)
            return;
        if (Interlocked.CompareExchange(ref writingFrame, 1, 0) != 0)
            return;

        try
        {
            Volatile.Write(ref lastEmitTicks, now);
            byte[]? pixels = null;
            int w = 0, h = 0;

            lock (sync)
            {
                if (d3dDevice == 0 || d3dContext == 0 || session is null)
                    return;

                pixels = CopySurfaceToBgra(frame.Surface, out w, out h);
            }

            if (pixels is not null)
                FrameCaptured?.Invoke(pixels, w, h);
        }
        catch (Exception ex)
        {
            CaptureError?.Invoke(ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref writingFrame, 0);
        }
    }

    private byte[]? CopySurfaceToBgra(IDirect3DSurface surface, out int width, out int height)
    {
        width = height = 0;
        nint surfaceUnknown = MarshalInspectable<IDirect3DSurface>.FromManaged(surface);
        nint accessPtr = 0;
        nint srcTex = 0;
        try
        {
            Guid iidAccess = IidDirect3DDxgiAccess;
            int hr = Marshal.QueryInterface(surfaceUnknown, in iidAccess, out accessPtr);
            if (hr < 0 || accessPtr == 0)
                return null;

            // IDirect3DDxgiInterfaceAccess::GetInterface is vtable slot 3.
            var getInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)accessPtr)[3];
            Guid iidTex = IidD3D11Texture2D;
            hr = getInterface(accessPtr, &iidTex, &srcTex);
            if (hr < 0 || srcTex == 0)
                return null;

            // ID3D11Texture2D::GetDesc is vtable slot 10.
            D3D11Texture2DDesc desc = default;
            var getDesc = (delegate* unmanaged[Stdcall]<nint, D3D11Texture2DDesc*, void>)(*(nint**)srcTex)[10];
            getDesc(srcTex, &desc);

            width = (int)desc.Width;
            height = (int)desc.Height;
            if (width <= 0 || height <= 0)
                return null;

            EnsureStagingTexture(desc);
            if (stagingTexture == 0)
                return null;

            // ID3D11DeviceContext::CopyResource is vtable slot 47.
            var copyResource = (delegate* unmanaged[Stdcall]<nint, nint, nint, void>)(*(nint**)d3dContext)[47];
            copyResource(d3dContext, stagingTexture, srcTex);

            // ID3D11DeviceContext::Map is vtable slot 14; Unmap is slot 15.
            D3D11MappedSubresource mapped = default;
            var map = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, D3D11MappedSubresource*, int>)(*(nint**)d3dContext)[14];
            var unmap = (delegate* unmanaged[Stdcall]<nint, nint, uint, void>)(*(nint**)d3dContext)[15];
            hr = map(d3dContext, stagingTexture, 0, 1 /* D3D11_MAP_READ */, 0, &mapped);
            if (hr < 0 || mapped.DataPointer == 0)
                return null;

            try
            {
                int rowBytes = width * 4;
                byte[] buffer = new byte[rowBytes * height];
                byte* src = (byte*)mapped.DataPointer;
                int srcPitch = (int)mapped.RowPitch;
                for (int y = 0; y < height; y++)
                    Marshal.Copy((nint)(src + y * srcPitch), buffer, y * rowBytes, rowBytes);
                return buffer;
            }
            finally
            {
                unmap(d3dContext, stagingTexture, 0);
            }
        }
        finally
        {
            ReleaseCom(ref srcTex);
            ReleaseCom(ref accessPtr);
            if (surfaceUnknown != 0)
                Marshal.Release(surfaceUnknown);
        }
    }

    private void EnsureStagingTexture(D3D11Texture2DDesc srcDesc)
    {
        if (stagingTexture != 0 && stagingWidth == (int)srcDesc.Width && stagingHeight == (int)srcDesc.Height)
            return;

        ReleaseCom(ref stagingTexture);
        D3D11Texture2DDesc desc = new()
        {
            Width = srcDesc.Width,
            Height = srcDesc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = srcDesc.Format,
            SampleDescCount = 1,
            SampleDescQuality = 0,
            Usage = 3, // D3D11_USAGE_STAGING
            BindFlags = 0,
            CpuAccessFlags = 0x20000, // D3D11_CPU_ACCESS_READ
            MiscFlags = 0
        };

        // ID3D11Device::CreateTexture2D is vtable slot 5.
        var createTex = (delegate* unmanaged[Stdcall]<nint, D3D11Texture2DDesc*, nint, nint*, int>)(*(nint**)d3dDevice)[5];
        nint tex = 0;
        int hr = createTex(d3dDevice, &desc, 0, &tex);
        if (hr < 0 || tex == 0)
            Marshal.ThrowExceptionForHR(hr);

        stagingTexture = tex;
        stagingWidth = (int)srcDesc.Width;
        stagingHeight = (int)srcDesc.Height;
    }

    private void EnsureD3DDevice()
    {
        if (winrtDevice is not null && d3dDevice != 0 && d3dContext != 0)
            return;

        const uint bgraSupport = 0x20;
        int hr = D3D11CreateDevice(0, 1 /* HARDWARE */, 0, bgraSupport, 0, 0, 7 /* SDK_VERSION */,
            out d3dDevice, out _, out d3dContext);
        if (hr < 0)
        {
            hr = D3D11CreateDevice(0, 5 /* WARP */, 0, bgraSupport, 0, 0, 7,
                out d3dDevice, out _, out d3dContext);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);
        }

        Guid iidDxgi = IidDxgiDevice;
        hr = Marshal.QueryInterface(d3dDevice, in iidDxgi, out nint dxgiDevice);
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);

        nint inspectable = 0;
        try
        {
            hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out inspectable);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);
            winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
        }
        finally
        {
            ReleaseCom(ref inspectable);
            ReleaseCom(ref dxgiDevice);
        }
    }

    private static GraphicsCaptureItem? CreateItemForWindow(nint hwnd)
    {
        var factory = GraphicsCaptureItem.As<IWinRTObject>();
        nint factoryPtr = factory.NativeObject.ThisPtr;
        Guid iidInterop = IidGraphicsCaptureItemInterop;
        int hr = Marshal.QueryInterface(factoryPtr, in iidInterop, out nint interopPtr);
        if (hr < 0 || interopPtr == 0)
            Marshal.ThrowExceptionForHR(hr);

        nint itemPtr = 0;
        try
        {
            // IGraphicsCaptureItemInterop::CreateForWindow is vtable slot 3.
            var createForWindow = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)interopPtr)[3];
            Guid iidItem = IidGraphicsCaptureItem;
            hr = createForWindow(interopPtr, hwnd, &iidItem, &itemPtr);
            if (hr < 0 || itemPtr == 0)
                Marshal.ThrowExceptionForHR(hr);

            return GraphicsCaptureItem.FromAbi(itemPtr);
        }
        finally
        {
            ReleaseCom(ref itemPtr);
            ReleaseCom(ref interopPtr);
        }
    }

    private static void ReleaseCom(ref nint ptr)
    {
        if (ptr != 0)
        {
            Marshal.Release(ptr);
            ptr = 0;
        }
    }

    public void Dispose()
    {
        disposed = true;
        Stop();
        lock (sync)
        {
            winrtDevice = null;
            ReleaseCom(ref d3dContext);
            ReleaseCom(ref d3dDevice);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11Texture2DDesc
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public uint SampleDescCount;
        public uint SampleDescQuality;
        public uint Usage;
        public uint BindFlags;
        public uint CpuAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11MappedSubresource
    {
        public nint DataPointer;
        public uint RowPitch;
        public uint DepthPitch;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out WinRect lpRect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetWindowAttributeRect(nint hwnd, int dwAttribute, out WinRect pvAttribute, int cbAttribute);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        nint adapter, uint driverType, nint software, uint flags,
        nint featureLevels, uint featureLevelsCount, uint sdkVersion,
        out nint device, out uint featureLevel, out nint immediateContext);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);
}
