using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RavenHud;

internal sealed record HotKeyPreset(string Id, string Label, uint Modifiers, uint VirtualKey);

internal sealed class GlobalHotKey : IDisposable
{
    public static readonly HotKeyPreset[] Presets =
    [
        new("Ctrl+Shift+H", "Ctrl+Shift+H", ModControl | ModShift, 0x48),
        new("Ctrl+Shift+R", "Ctrl+Shift+R", ModControl | ModShift, 0x52),
        new("Alt+Shift+H", "Alt+Shift+H", ModAlt | ModShift, 0x48),
        new("F9", "F9", 0, 0x78),
        new("F10", "F10", 0, 0x79),
        new("None", "Отключена", 0, 0)
    ];

    private const int HotKeyId = 0x5248; // 'RH'
    private const int WmHotKey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;

    private HwndSource? source;
    private nint hwnd;
    private bool registered;

    public event Action? Pressed;

    public void Attach(Window window)
    {
        hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0)
            return;

        source = HwndSource.FromHwnd(hwnd);
        source?.AddHook(WndProc);
    }

    public (bool Ok, string Status) Register(string presetId)
    {
        Unregister();
        HotKeyPreset preset = Presets.FirstOrDefault(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase))
                              ?? Presets[0];
        if (preset.VirtualKey == 0)
            return (true, "Горячая клавиша отключена");

        if (hwnd == 0)
            return (false, "Окно ещё не инициализировано");

        if (RegisterHotKey(hwnd, HotKeyId, preset.Modifiers | ModNoRepeat, preset.VirtualKey))
        {
            registered = true;
            return (true, $"Показ/скрытие: {preset.Label}");
        }

        return (false, $"Конфликт клавиши {preset.Label} — занята другим приложением");
    }

    public void Unregister()
    {
        if (registered && hwnd != 0)
        {
            UnregisterHotKey(hwnd, HotKeyId);
            registered = false;
        }
    }

    private nint WndProc(nint window, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmHotKey && wParam.ToInt32() == HotKeyId)
        {
            Pressed?.Invoke();
            handled = true;
        }
        return 0;
    }

    public void Dispose()
    {
        Unregister();
        source?.RemoveHook(WndProc);
        source = null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);
}
