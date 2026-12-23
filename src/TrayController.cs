using System.IO;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace RavenHud;

internal sealed class TrayController : IDisposable
{
    private readonly WinForms.NotifyIcon trayIcon;
    private readonly WinForms.ContextMenuStrip menu;
    private readonly System.Drawing.Icon? extractedIcon;
    private bool disposed;

    internal TrayController(
        Dispatcher dispatcher,
        Action onOpen,
        Action onToggleOverlay,
        Action onClearMatch,
        Action onExit)
    {
        menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Открыть RavenHUD", null, (_, _) => dispatcher.Invoke(onOpen));
        menu.Items.Add("Показать / скрыть оверлей", null, (_, _) => dispatcher.Invoke(onToggleOverlay));
        menu.Items.Add("Очистить матч", null, (_, _) => dispatcher.Invoke(onClearMatch));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => dispatcher.Invoke(onExit));

        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
                extractedIcon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
        }
        catch (Exception ex)
        {
            AppLogger.LogOnce("tray-icon-extract", "Не удалось извлечь иконку для трея.", ex);
        }

        trayIcon = new WinForms.NotifyIcon
        {
            Text = "RavenHUD",
            Icon = extractedIcon ?? System.Drawing.SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = false
        };
        trayIcon.DoubleClick += (_, _) => dispatcher.Invoke(onOpen);
    }

    internal bool IsVisible => !disposed && trayIcon.Visible;

    internal void Show()
    {
        if (!disposed)
            trayIcon.Visible = true;
    }

    internal void Hide()
    {
        if (!disposed)
            trayIcon.Visible = false;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        trayIcon.Visible = false;
        trayIcon.Dispose();
        menu.Dispose();
        extractedIcon?.Dispose();
    }
}
