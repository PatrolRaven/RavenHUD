using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace RavenHud;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\RavenHUD-SingleInstance";
    private const uint HwndBroadcast = 0xFFFF;
    private const int AsfwAny = -1;

    internal static readonly uint ActivateMessage = RegisterWindowMessage("RavenHUD.ActivateExistingInstance");

    private Mutex? instanceMutex;
    private bool ownsMutex;
    private int fatalDialogShown;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out ownsMutex);
        if (!ownsMutex)
        {
            AppLogger.Info("Второй экземпляр RavenHUD обнаружен; активируем существующее окно и завершаемся.");
            TrySignalExistingInstance();
            instanceMutex.Dispose();
            instanceMutex = null;
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        AppLogger.Info($"Запуск RavenHUD {UpdateService.CurrentVersionTag} (PID={Environment.ProcessId}).");

        PreviewWindow window = new();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

        if (instanceMutex is not null)
        {
            if (ownsMutex)
            {
                try { instanceMutex.ReleaseMutex(); } catch (ApplicationException) { }
                ownsMutex = false;
            }
            instanceMutex.Dispose();
            instanceMutex = null;
        }

        base.OnExit(e);
    }

    private static void TrySignalExistingInstance()
    {
        try
        {
            AllowSetForegroundWindow(AsfwAny);
            if (ActivateMessage != 0)
                PostMessage(new nint(HwndBroadcast), ActivateMessage, 0, 0);

            nint existing = FindWindow(null, "RavenHUD");
            if (existing != 0)
            {
                ShowWindow(existing, 9 /* SW_RESTORE */);
                SetForegroundWindow(existing);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Не удалось активировать существующий экземпляр RavenHUD.", ex);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLogger.Fatal("DispatcherUnhandledException", e.Exception);
        if (Interlocked.CompareExchange(ref fatalDialogShown, 1, 0) == 0)
        {
            try
            {
                MessageBox.Show(
                    $"Произошла непредвиденная ошибка:\n{e.Exception.Message}\n\nПодробности записаны в:\n{AppLogger.LogFilePath}",
                    "RavenHUD — ошибка",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
            }
        }
        e.Handled = true;
        Shutdown(1);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        AppLogger.Fatal($"AppDomain.UnhandledException (IsTerminating={e.IsTerminating})", e.ExceptionObject as Exception);
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLogger.Error("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);
}
