using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace RavenHud;

internal sealed class WindowEventMonitor : IDisposable
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;

    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    private const int OBJID_WINDOW = 0;
    private const int CHILDID_SELF = 0;

    private delegate void WinEventDelegate(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(
        uint eventMin,
        uint eventMax,
        nint hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    private readonly Dispatcher dispatcher;
    private readonly Action onWindowStateChanged;
    // Keep the native callback delegate rooted for the entire monitor lifetime so GC cannot collect it.
    private readonly WinEventDelegate callback;

    private nint foregroundHook;
    private nint minimizeHook;
    private nint locationHook;
    private nint targetHwnd;
    private uint locationHookPid;
    private int pendingImmediate;
    private int pendingLocation;
    private int disposed;

    internal bool IsActive => Volatile.Read(ref disposed) == 0 && foregroundHook != 0 && minimizeHook != 0;
    internal bool HasLocationHook => Volatile.Read(ref disposed) == 0 && locationHook != 0;
    internal nint TargetHandle => Volatile.Read(ref targetHwnd);

    internal WindowEventMonitor(Dispatcher dispatcher, Action onWindowStateChanged)
    {
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.onWindowStateChanged = onWindowStateChanged ?? throw new ArgumentNullException(nameof(onWindowStateChanged));
        callback = HandleWinEvent;
    }

    internal void Start()
    {
        if (Volatile.Read(ref disposed) != 0)
            return;

        RunOnUiThread(() =>
        {
            if (Volatile.Read(ref disposed) != 0)
                return;

            const uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
            if (foregroundHook == 0)
                foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, callback, 0, 0, flags);
            if (minimizeHook == 0)
                minimizeHook = SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND, 0, callback, 0, 0, flags);

            UpdateLocationHookLocked(Volatile.Read(ref targetHwnd));
        });
    }

    internal void SetTargetWindow(nint hwnd)
    {
        if (Volatile.Read(ref disposed) != 0)
            return;

        Volatile.Write(ref targetHwnd, hwnd);
        RunOnUiThread(() =>
        {
            if (Volatile.Read(ref disposed) != 0)
                return;
            UpdateLocationHookLocked(hwnd);
        });
    }

    private void UpdateLocationHookLocked(nint hwnd)
    {
        uint newPid = 0;
        if (hwnd != 0)
            GetWindowThreadProcessId(hwnd, out newPid);

        if (newPid == locationHookPid && (newPid == 0 ? locationHook == 0 : locationHook != 0))
            return;

        if (locationHook != 0)
        {
            UnhookWinEvent(locationHook);
            locationHook = 0;
            locationHookPid = 0;
        }

        if (newPid != 0 && foregroundHook != 0)
        {
            const uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
            locationHook = SetWinEventHook(
                EVENT_OBJECT_LOCATIONCHANGE,
                EVENT_OBJECT_LOCATIONCHANGE,
                0,
                callback,
                newPid,
                0,
                flags);
            if (locationHook != 0)
                locationHookPid = newPid;
        }
    }

    private void HandleWinEvent(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (Volatile.Read(ref disposed) != 0)
            return;

        nint target = Volatile.Read(ref targetHwnd);
        if (eventType == EVENT_SYSTEM_FOREGROUND)
        {
            if (target != 0)
                ScheduleImmediate();
            return;
        }

        if (eventType is EVENT_SYSTEM_MINIMIZESTART or EVENT_SYSTEM_MINIMIZEEND)
        {
            if (target != 0 && hwnd == target)
                ScheduleImmediate();
            return;
        }

        if (eventType == EVENT_OBJECT_LOCATIONCHANGE)
        {
            if (target != 0 && hwnd == target && idObject == OBJID_WINDOW && idChild == CHILDID_SELF)
                ScheduleLocation();
        }
    }

    private void ScheduleImmediate()
    {
        if (Volatile.Read(ref disposed) != 0 || Interlocked.CompareExchange(ref pendingImmediate, 1, 0) != 0)
            return;

        dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            Interlocked.Exchange(ref pendingImmediate, 0);
            if (Volatile.Read(ref disposed) == 0)
                onWindowStateChanged();
        });
    }

    private void ScheduleLocation()
    {
        if (Volatile.Read(ref disposed) != 0 || Interlocked.CompareExchange(ref pendingLocation, 1, 0) != 0)
            return;

        dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref pendingLocation, 0);
            if (Volatile.Read(ref disposed) == 0)
                onWindowStateChanged();
        });
    }

    private void RunOnUiThread(Action action)
    {
        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        try
        {
            dispatcher.Invoke(action);
        }
        catch (TaskCanceledException)
        {
        }
    }

    private void UnhookAll()
    {
        if (locationHook != 0)
        {
            UnhookWinEvent(locationHook);
            locationHook = 0;
            locationHookPid = 0;
        }
        if (minimizeHook != 0)
        {
            UnhookWinEvent(minimizeHook);
            minimizeHook = 0;
        }
        if (foregroundHook != 0)
        {
            UnhookWinEvent(foregroundHook);
            foregroundHook = 0;
        }
        Volatile.Write(ref targetHwnd, 0);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        if (dispatcher.CheckAccess())
        {
            UnhookAll();
            return;
        }

        if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
        {
            try
            {
                dispatcher.Invoke(UnhookAll);
                return;
            }
            catch (TaskCanceledException)
            {
            }
        }

        UnhookAll();
    }
}
