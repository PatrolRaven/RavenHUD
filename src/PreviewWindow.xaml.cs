using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace RavenHud;

public partial class PreviewWindow : Window
{
    private const int DefaultPosition = 7;
    private const double DefaultScale = 100;
    private const double DefaultIconSize = 36;
    private const double DefaultFontSize = 9;
    private const double DefaultOpacity = 88;
    private const int DefaultMapPosition = 2;
    private const double DefaultMapSize = 240;
    private const double DefaultMapOpacity = 88;

    private static readonly (int Seconds, string Label)[] AutoHidePresets =
    [
        (0, "Всегда на экране"),
        (8, "Скрывать через 8 сек"),
        (15, "Скрывать через 15 сек"),
        (30, "Скрывать через 30 сек")
    ];

    private static readonly (string Id, string Label)[] PlayerLabelPresets =
    [
        ("Both", "Персонаж + ник"),
        ("Character", "Только персонаж"),
        ("Player", "Только ник игрока"),
        ("Number", "Только номер (Игрок 1)")
    ];

    private readonly RadioButton[] positionButtons = new RadioButton[9];
    private readonly RadioButton[] mapPositionButtons = new RadioButton[9];
    private readonly NativeRecognizer recognizer = new();
    private readonly MapCatalog mapCatalog = new();
    private readonly KillerCatalog killerCatalog = new();
    private readonly MapOcrService mapOcr = new();
    private readonly PlayerOcrService playerOcr = new();
    private readonly WindowCaptureService capture = new();
    private readonly WebCompanionServer webCompanion;
    private readonly LiveCaptureCoordinator liveCoordinator;
    private readonly TrayController trayController;
    private readonly GlobalHotKey hotKey = new();
    private readonly DispatcherTimer liveTimer;
    private readonly DispatcherTimer settingsSaveTimer;
    private readonly UserSettings settings;

    private WindowEventMonitor? windowEventMonitor;
    private OverlayWindow? overlay;
    private MapOverlayWindow? mapOverlay;
    private FileSystemWatcher? folderWatcher;
    private HwndSource? activationSource;
    private CancellationTokenSource? recognitionCts;
    private CancellationTokenSource? catalogCts;
    private CancellationTokenSource? mapPackCts;
    private CancellationTokenSource? updateCts;
    private UpdateInfo? latestUpdateInfo;
    private TeamSnapshot currentSnapshot = TeamSnapshot.Demo;
    private MapEntry? currentMap;
    private bool currentMapAutoDetected;
    private int position = DefaultPosition;
    private int mapPosition = DefaultMapPosition;
    private bool updatingMapCombo;
    private string? frameName;
    private string? framePath;
    private string? activeWatchFolder;
    private bool overlayHiddenByHotKey;
    private bool initializing = true;
    private bool settingsDirty;
    private long lastSnapshotUpdateTicks;
    private bool startMinimized;
    private Rect lastTargetPhysicalBounds;
    private double lastTargetScaleX = 1.0;
    private double lastTargetScaleY = 1.0;
    private Size lastOverlayPanelDipSize;
    private Size lastMapPanelDipSize;
    private string? lastQrUrl;
    private bool lastPublishedIntroBoost;
    private bool lastAutoHideActive;

    public PreviewWindow()
    {
        InitializeComponent();
        WindowTheme.ApplyDarkTitleBar(this);
        settings = SettingsStore.Load();

        string[] names =
        [
            "Сверху слева", "Сверху по центру", "Сверху справа",
            "Слева по центру", "В центре", "Справа по центру",
            "Снизу слева", "Снизу по центру", "Снизу справа"
        ];
        string[] marks = ["↖", "↑", "↗", "←", "·", "→", "↙", "↓", "↘"];

        position = Math.Clamp(settings.Position, 0, 8);
        for (int i = 0; i < positionButtons.Length; i++)
        {
            RadioButton button = new()
            {
                Content = marks[i], GroupName = "Position", Tag = i, IsChecked = i == position,
                Margin = new Thickness(2), Padding = new Thickness(4), MinHeight = 28, FontSize = 14,
                Style = (Style)FindResource("Option"), ToolTip = names[i]
            };
            AutomationProperties.SetName(button, names[i]);
            button.Checked += (_, _) =>
            {
                position = (int)button.Tag;
                if (!initializing)
                {
                    settings.UseCustomPosition = false;
                    settings.CustomRelX = -1;
                    settings.CustomRelY = -1;
                    DragModeToggle.IsChecked = false;
                    UpdatePositionModeNote();
                    SaveCurrentSettings();
                    Refresh();
                }
            };
            positionButtons[i] = button;
            Positions.Children.Add(button);
        }

        mapPosition = Math.Clamp(settings.MinimapPosition, 0, 8);
        for (int i = 0; i < mapPositionButtons.Length; i++)
        {
            RadioButton mbtn = new()
            {
                Content = marks[i], GroupName = "MapPosition", Tag = i, IsChecked = i == mapPosition,
                Margin = new Thickness(1.5), Padding = new Thickness(3), MinHeight = 25, FontSize = 13,
                Style = (Style)FindResource("Option"), ToolTip = names[i]
            };
            AutomationProperties.SetName(mbtn, "Карта: " + names[i]);
            mbtn.Checked += (_, _) =>
            {
                mapPosition = (int)mbtn.Tag;
                if (!initializing)
                {
                    settings.MinimapUseCustomPos = false;
                    settings.MinimapRelX = -1;
                    settings.MinimapRelY = -1;
                    MapDragModeToggle.IsChecked = false;
                    UpdateMapPositionNote();
                    SaveCurrentSettings();
                    Refresh();
                }
            };
            mapPositionButtons[i] = mbtn;
            MapPositions.Children.Add(mbtn);
        }

        string? recDir = recognizer.FindRecognitionDir();
        mapCatalog.EnsureLoaded(recDir);
        killerCatalog.EnsureLoaded(recDir);
        webCompanion = new WebCompanionServer(mapCatalog);
        ShowMinimapToggle.IsChecked = settings.ShowMinimap;
        MapSizeSlider.Value = Math.Clamp(settings.MinimapSize, MapSizeSlider.Minimum, MapSizeSlider.Maximum);
        MapOpacitySlider.Value = Math.Clamp(settings.MinimapOpacity, MapOpacitySlider.Minimum, MapOpacitySlider.Maximum);
        MapAutoOcrCheck.IsChecked = settings.MinimapAutoOcr;
        MapIntroBoostCheck.IsChecked = settings.MinimapIntroBoost;
        MapShowClockCheck.IsChecked = settings.MinimapShowClock;
        MapClearOnEndCheck.IsChecked = settings.MinimapClearOnMatchEnd;
        SetMapRotationRadio(settings.MinimapRotation);
        currentMap = mapCatalog.FindById(settings.SelectedMapId) ?? mapCatalog.Maps.FirstOrDefault();
        PopulateMapCombo("");
        UpdateMapPositionNote();
        UpdateMapPackStatus();

        Cards.IsChecked = settings.CardsLayout;
        Column.IsChecked = !settings.CardsLayout;
        ThemeClassic.IsChecked = string.Equals(settings.OverlayTheme, "Classic", StringComparison.OrdinalIgnoreCase);
        ThemeGlass.IsChecked = string.Equals(settings.OverlayTheme, "Glass", StringComparison.OrdinalIgnoreCase);
        ThemeContrast.IsChecked = string.Equals(settings.OverlayTheme, "Contrast", StringComparison.OrdinalIgnoreCase);
        if (ThemeClassic.IsChecked != true && ThemeGlass.IsChecked != true && ThemeContrast.IsChecked != true)
            ThemeClassic.IsChecked = true;

        IconSizeSlider.Value = Math.Clamp(settings.IconSize, IconSizeSlider.Minimum, IconSizeSlider.Maximum);
        FontSizeSlider.Value = Math.Clamp(settings.FontSize, FontSizeSlider.Minimum, FontSizeSlider.Maximum);
        Scale.Value = Math.Clamp(settings.Scale, Scale.Minimum, Scale.Maximum);
        HudOpacity.Value = Math.Clamp(settings.HudOpacity, HudOpacity.Minimum, HudOpacity.Maximum);

        HideOnFocusLossCheck.IsChecked = settings.HideOnFocusLoss;
        AutoAttachGameCheck.IsChecked = settings.AutoAttachGame;
        SoundOnUpdateCheck.IsChecked = settings.SoundOnUpdate;
        RussianPerksCheck.IsChecked = settings.RussianPerkNames;
        HighlightKeyPerksCheck.IsChecked = settings.HighlightKeyPerks;
        ShowPerkSummaryCheck.IsChecked = settings.ShowPerkSummary;
        ShowKillerHintCheck.IsChecked = settings.ShowKillerHint;
        HideHeaderCheck.IsChecked = settings.HideOverlayHeader;
        MinimizeToTrayCheck.IsChecked = settings.MinimizeToTray;
        StartWithWindowsCheck.IsChecked = StartupRegistry.IsEnabled();
        WebCompanionToggle.IsChecked = settings.EnableWebCompanion;
        WebCompanionLanCheck.IsChecked = settings.WebCompanionLan;

        foreach ((string _, string label) in PlayerLabelPresets)
            PlayerLabelCombo.Items.Add(label);
        int plIndex = Array.FindIndex(PlayerLabelPresets, p => string.Equals(p.Id, settings.PlayerLabelMode, StringComparison.OrdinalIgnoreCase));
        PlayerLabelCombo.SelectedIndex = plIndex >= 0 ? plIndex : 0;

        foreach ((int sec, string label) in AutoHidePresets)
            AutoHideCombo.Items.Add(label);
        int ahIndex = Array.FindIndex(AutoHidePresets, p => p.Seconds == settings.AutoHideSeconds);
        AutoHideCombo.SelectedIndex = ahIndex >= 0 ? ahIndex : 0;

        foreach (HotKeyPreset preset in GlobalHotKey.Presets)
            HotKeyCombo.Items.Add(preset.Label);
        int hkIndex = Array.FindIndex(GlobalHotKey.Presets, p => string.Equals(p.Id, settings.HotKey, StringComparison.OrdinalIgnoreCase));
        HotKeyCombo.SelectedIndex = hkIndex >= 0 ? hkIndex : 0;

        liveCoordinator = new LiveCaptureCoordinator(
            Dispatcher,
            capture,
            recognizer,
            playerOcr,
            mapOcr,
            mapCatalog,
            killerCatalog,
            new LiveCaptureCallbacks(
                GetHostHwnd: () => new WindowInteropHelper(this).Handle,
                IsInitializing: () => initializing,
                IsAutoAttachEnabled: () => AutoAttachGameCheck.IsChecked == true,
                IsSoundOnUpdateEnabled: () => SoundOnUpdateCheck.IsChecked == true,
                GetCurrentSnapshot: () => currentSnapshot,
                GetCurrentMap: () => currentMap,
                GetCurrentMapAutoDetected: () => currentMapAutoDetected,
                SetMapAutoDetected: SetMapAutoDetected,
                ClearMapIfConfigured: ClearMapIfConfigured,
                ApplyDetectedMap: ApplyDetectedMap,
                ApplySnapshot: ApplySnapshot,
                SetLiveStatus: SetLiveStatus,
                OnCaptureStartedUi: (title, enableScreenOverlay) =>
                {
                    windowEventMonitor?.SetTargetWindow(capture.TargetHandle);
                    CaptureToggleButton.Content = "Остановить захват";
                    if (enableScreenOverlay && ScreenOverlayToggle.IsChecked != true)
                        ScreenOverlayToggle.IsChecked = true;
                    ApplySnapshot(TeamSnapshot.Waiting($"Ожидание Match Details в «{title}»…"), LiveStateKind.Waiting);
                },
                OnCaptureStoppedUi: _ =>
                {
                    windowEventMonitor?.SetTargetWindow(0);
                    CaptureToggleButton.Content = "Начать захват окна";
                },
                OnAutoAttachWindowFound: (windows, dbd) =>
                {
                    TargetWindowCombo.ItemsSource = windows;
                    TargetWindowCombo.SelectedItem = dbd;
                },
                RefreshUi: Refresh));

        hotKey.Pressed += OnHotKeyPressed;

        liveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        liveTimer.Tick += OnLiveTimerTick;
        settingsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        settingsSaveTimer.Tick += (_, _) => FlushPendingSettings();
        liveCoordinator.SetPlayerLabelMode(SelectedPlayerLabelMode());
        liveCoordinator.SetMinimapAutoOcr(MapAutoOcrCheck.IsChecked == true);
        liveCoordinator.SetMinimapIntroBoost(MapIntroBoostCheck.IsChecked == true);
        liveCoordinator.SetAssetsDir(settings.AssetsDir);

        trayController = new TrayController(
            Dispatcher,
            RestoreFromTray,
            OnHotKeyPressed,
            () => ClearMatch(this, new RoutedEventArgs()),
            Close);
        VersionLabel.Text = UpdateService.CurrentVersionTag;
        UpdatePositionModeNote();
        RefreshAssetsReadinessUI();
        initializing = false;

        SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
            {
                activationSource = HwndSource.FromHwnd(hwnd);
                activationSource?.AddHook(ActivationWndProc);
            }
        };
        Loaded += async (_, _) =>
        {
            overlay = new OverlayWindow { Owner = this };
            overlay.PositionDragged += OnOverlayPositionDragged;
            overlay.Show();
            mapOverlay = new MapOverlayWindow { Owner = this };
            mapOverlay.PositionDragged += OnMapPositionDragged;
            mapOverlay.Show();
            hotKey.Attach(this);
            ApplySelectedHotKey();
            windowEventMonitor = new WindowEventMonitor(Dispatcher, OnTrackedWindowEvent);
            windowEventMonitor.Start();
            if (capture.IsCapturing)
                windowEventMonitor.SetTargetWindow(capture.TargetHandle);
            PopulateWindows();
            RefreshAssetsReadinessUI();
            ApplyWebCompanionState(showErrors: false);
            PublishWebCompanionState();
            Refresh();
            liveTimer.Start();
            bool handledCli = await HandleCommandLineArgsAsync();
            if (startMinimized)
            {
                WindowState = WindowState.Minimized;
                trayController.Show();
                Hide();
            }
            if (!handledCli)
            {
                _ = EnsureCatalogOnFirstRunAsync();
                _ = EnsureMapsOnFirstRunAsync();
                _ = CheckForUpdatesAsync(silentIfUpToDate: true);
            }
        };
        Closed += (_, _) =>
        {
            liveTimer.Stop();
            windowEventMonitor?.Dispose();
            windowEventMonitor = null;
            FlushPendingSettings();
            StopWatchingFolder();
            liveCoordinator.Dispose();
            webCompanion.Dispose();
            capture.Dispose();
            hotKey.Dispose();
            activationSource?.RemoveHook(ActivationWndProc);
            activationSource = null;
            CancelAndDisposeCts(ref recognitionCts);
            CancelAndDisposeCts(ref catalogCts);
            CancelAndDisposeCts(ref mapPackCts);
            CancelAndDisposeCts(ref updateCts);
            trayController.Dispose();
            mapOverlay?.Close();
            overlay?.Close();
        };
        LocationChanged += PreviewChanged;
        SizeChanged += PreviewChanged;
        StateChanged += OnWindowStateChanged;
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(Refresh);
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && MinimizeToTrayCheck.IsChecked == true)
        {
            trayController.Show();
            Hide();
        }
        Refresh();
    }

    private nint ActivationWndProc(nint window, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (App.ActivateMessage != 0 && msg == (int)App.ActivateMessage)
        {
            Dispatcher.InvokeAsync(RestoreFromTray);
            handled = true;
        }
        return 0;
    }

    private static CancellationTokenSource ReplaceCts(ref CancellationTokenSource? field)
    {
        CancellationTokenSource next = new();
        CancellationTokenSource? old = Interlocked.Exchange(ref field, next);
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
        return next;
    }

    private static void CancelAndDisposeCts(ref CancellationTokenSource? field)
    {
        CancellationTokenSource? old = Interlocked.Exchange(ref field, null);
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }

    private void RestoreFromTray()
    {
        trayController.Hide();
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Refresh();
    }

    private DiagnosticContext CreateDiagnosticContext() => new(
        HostWindow: this,
        Recognizer: recognizer,
        MapCatalog: mapCatalog,
        KillerCatalog: killerCatalog,
        MapOcr: mapOcr,
        PlayerOcr: playerOcr,
        Capture: capture,
        LiveCoordinator: liveCoordinator,
        Settings: settings,
        GetCurrentSnapshot: () => currentSnapshot,
        GetSelectedHotKeyId: () => GlobalHotKey.Presets[Math.Max(0, HotKeyCombo.SelectedIndex)].Id,
        ApplySelectedHotKey: ApplySelectedHotKey,
        GetScale: () => Scale.Value,
        SetScale: v => Scale.Value = v,
        FlushPendingSettings: FlushPendingSettings,
        CloseHost: Close);

    private async Task<bool> HandleCommandLineArgsAsync()
    {
        bool handled = false;
        string[] args = Environment.GetCommandLineArgs();
        DiagnosticContext? diagCtx = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--frame" && i + 1 < args.Length && File.Exists(args[i + 1]))
            {
                await LoadFrameAsync(args[i + 1], autoRecognize: true);
                handled = true;
            }
            else if (args[i] == "--minimized")
            {
                startMinimized = true;
            }
            else if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                diagCtx ??= CreateDiagnosticContext();
                if (await DiagnosticRunner.TryHandleArgAsync(args, i, diagCtx))
                    handled = true;
            }
        }
        return handled;
    }

    private void SideTabChanged(object sender, RoutedEventArgs e)
    {
        if (OverlayTabPanel is null || MapTabPanel is null || CaptureTabPanel is null || AssetsTabPanel is null)
            return;

        OverlayTabPanel.Visibility = TabOverlay.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        MapTabPanel.Visibility = TabMap.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        CaptureTabPanel.Visibility = TabCapture.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AssetsTabPanel.Visibility = TabAssets.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (TabAssets.IsChecked == true)
            RefreshAssetsReadinessUI();
        if (TabMap.IsChecked == true)
            UpdateMapPackStatus();
    }

    private void PopulateMapCombo(string filter)
    {
        updatingMapCombo = true;
        try
        {
            string q = filter.Trim();
            List<MapEntry> filtered = string.IsNullOrEmpty(q)
                ? [.. mapCatalog.Maps]
                : mapCatalog.Maps.Where(m =>
                    m.NameRu.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || m.NameEn.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || m.RealmRu.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || m.RealmEn.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || m.Aliases.Any(a => a.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();

            MapCombo.ItemsSource = filtered;
            if (currentMap is not null && filtered.Contains(currentMap))
                MapCombo.SelectedItem = currentMap;
            else if (filtered.Count > 0)
                MapCombo.SelectedIndex = 0;
        }
        finally
        {
            updatingMapCombo = false;
        }
    }

    private void SetMapAutoDetected(bool value)
    {
        currentMapAutoDetected = value;
        liveCoordinator.SetMapAutoDetectedFlag(value);
    }

    private void MapSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (initializing)
            return;
        PopulateMapCombo(MapSearchBox.Text);
        if (MapCombo.SelectedItem is MapEntry selected && selected != currentMap)
        {
            currentMap = selected;
            liveCoordinator.ResetIntroState();
            SetMapAutoDetected(false);
            UpdateMapPackStatus();
            SaveCurrentSettings();
            PublishWebCompanionState();
            Refresh();
        }
    }

    private void MapSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (initializing || updatingMapCombo)
            return;
        if (MapCombo.SelectedItem is MapEntry selected)
        {
            currentMap = selected;
            liveCoordinator.ResetIntroState();
            SetMapAutoDetected(false);
            UpdateMapPackStatus();
            SaveCurrentSettings();
            PublishWebCompanionState();
            Refresh();
        }
    }

    private void MapSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (initializing)
            return;
        SaveCurrentSettings();
        PublishWebCompanionState();
        Refresh();
    }

    private void MapDragModeChanged(object sender, RoutedEventArgs e)
    {
        if (initializing)
            return;
        if (MapDragModeToggle.IsChecked == true)
        {
            if (ShowMinimapToggle.IsChecked != true)
                ShowMinimapToggle.IsChecked = true;
            if (ScreenOverlayToggle.IsChecked != true)
                ScreenOverlayToggle.IsChecked = true;
        }
        UpdateMapPositionNote();
        Refresh();
    }

    private void OnMapPositionDragged(Point physicalTopLeft)
    {
        (Rect bounds, double sx, double sy, Size dipSize) = ResolveDragReference(mapOverlay, lastMapPanelDipSize);
        Point rel = OverlayPositioner.ComputeRelativePosition(bounds, dipSize, sx, sy, physicalTopLeft);
        settings.MinimapUseCustomPos = true;
        settings.MinimapCustomX = physicalTopLeft.X;
        settings.MinimapCustomY = physicalTopLeft.Y;
        settings.MinimapRelX = rel.X;
        settings.MinimapRelY = rel.Y;
        UpdateMapPositionNote();
        SaveCurrentSettings();
    }

    private void UpdateMapPositionNote()
    {
        if (MapPositionNote is null)
            return;
        if (MapDragModeToggle.IsChecked == true)
            MapPositionNote.Text = "Тяни карту ЛКМ, потом выключи режим";
        else if (OverlayPositioner.IsRelativePositionValid(settings.MinimapUseCustomPos, settings.MinimapRelX, settings.MinimapRelY))
            MapPositionNote.Text = $"Своя точка: {settings.MinimapRelX * 100:0}% × {settings.MinimapRelY * 100:0}%";
        else if (settings.MinimapUseCustomPos && double.IsFinite(settings.MinimapCustomX) && double.IsFinite(settings.MinimapCustomY))
            MapPositionNote.Text = $"Своя точка: {settings.MinimapCustomX:0}, {settings.MinimapCustomY:0}";
        else
            MapPositionNote.Text = "Привязка по сетке";
    }

    private int SelectedMapRotation()
    {
        if (MapRot90.IsChecked == true) return 90;
        if (MapRot180.IsChecked == true) return 180;
        if (MapRot270.IsChecked == true) return 270;
        return 0;
    }

    private void SetMapRotationRadio(int deg)
    {
        MapRot0.IsChecked = deg == 0;
        MapRot90.IsChecked = deg == 90;
        MapRot180.IsChecked = deg == 180;
        MapRot270.IsChecked = deg == 270;
    }

    private async Task EnsureMapsOnFirstRunAsync()
    {
        string dir = MapCatalog.ResolveMapsDirectory(settings.CustomMapsDir);
        if (mapCatalog.CountCustomMapFiles(dir) >= MapPackDownloader.ExpectedCount)
            return;

        await RunMapPackDownloadAsync(isAutoStartup: true);
    }

    private async void DownloadMapPackClick(object sender, RoutedEventArgs e)
    {
        await RunMapPackDownloadAsync(isAutoStartup: false);
    }

    private async Task RunMapPackDownloadAsync(bool isAutoStartup)
    {
        string dir = MapCatalog.ResolveMapsDirectory(settings.CustomMapsDir);
        CancellationTokenSource cts = ReplaceCts(ref mapPackCts);
        CancellationToken ct = cts.Token;
        DownloadMapsButton.IsEnabled = false;
        MapPackStatus.Text = "Загрузка пака карт Hens333 (45 шт.)…";
        if (!isAutoStartup)
            SetLiveStatus(LiveStateKind.Processing, "Загрузка карт с часами (45 шт.)…");

        try
        {
            Progress<(int done, int total)> progress = new(p =>
            {
                MapPackStatus.Text = $"Загрузка карт: {p.done} / {p.total}…";
            });
            (int downloaded, int existing, int failed, int total) = await MapPackDownloader.EnsureHens333MapsAsync(
                dir, progress, ct);
            mapCatalog.InvalidateCustomMapsCache();
            mapOverlay?.ClearImageCache();
            UpdateMapPackStatus();
            Refresh();
            if (failed > 0)
            {
                string msg = $"Карты: готово {downloaded + existing}/{total} (скачано {downloaded}, было {existing}, ошибок {failed}). Подробности в логе.";
                MapPackStatus.Text = msg;
                if (!isAutoStartup)
                    SetLiveStatus(LiveStateKind.LowConfidence, msg);
            }
            else if (!isAutoStartup)
            {
                SetLiveStatus(LiveStateKind.Ready, $"Карты загружены: {total} шт. (скачано {downloaded}, было {existing}).");
            }
        }
        catch (OperationCanceledException)
        {
            UpdateMapPackStatus();
        }
        catch (Exception ex)
        {
            AppLogger.Error("Ошибка загрузки пака карт.", ex);
            MapPackStatus.Text = $"Ошибка загрузки карт: {ex.Message}";
            if (!isAutoStartup)
                SetLiveStatus(LiveStateKind.CaptureError, $"Ошибка загрузки карт: {ex.Message}");
        }
        finally
        {
            DownloadMapsButton.IsEnabled = true;
        }
    }

    private void PickCustomMapsFolder(object sender, RoutedEventArgs e)
    {
        OpenFolderDialog picker = new()
        {
            Title = "Выберите папку со своими картинками карт (PNG / JPG / WEBP)"
        };
        string existing = MapCatalog.ResolveMapsDirectory(settings.CustomMapsDir);
        if (Directory.Exists(existing))
            picker.InitialDirectory = existing;
        if (picker.ShowDialog(this) != true)
            return;

        settings.CustomMapsDir = picker.FolderName;
        mapCatalog.InvalidateCustomMapsCache();
        mapOverlay?.ClearImageCache();
        SaveCurrentSettings();
        UpdateMapPackStatus();
        Refresh();
    }

    private void OpenCustomMapsFolder(object sender, RoutedEventArgs e)
    {
        string dir = MapCatalog.ResolveMapsDirectory(settings.CustomMapsDir);
        try
        {
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetLiveStatus(LiveStateKind.CaptureError, $"Не удалось открыть папку карт: {ex.Message}");
        }
    }

    private void UpdateMapPackStatus()
    {
        if (MapPackStatus is null)
            return;

        int totalCustom = mapCatalog.CountCustomMapFiles(settings.CustomMapsDir);
        string? matchedImg = currentMap is not null ? mapCatalog.ResolveCustomMapImage(currentMap, settings.CustomMapsDir) : null;
        if (matchedImg is not null)
            MapPackStatus.Text = $"Своя карта активна ({Path.GetFileName(matchedImg)}) · всего файлов: {totalCustom}";
        else if (totalCustom > 0)
            MapPackStatus.Text = $"Встроенная схема · в папке карт {totalCustom} файлов (для этой карты не найдена)";
        else
            MapPackStatus.Text = "Встроенная векторная схема · можно добавить свои PNG/JPG/WEBP";
    }

    private MapOverlayOptions CurrentMapOverlayOptions()
    {
        string? customImg = currentMap is not null ? mapCatalog.ResolveCustomMapImage(currentMap, settings.CustomMapsDir) : null;
        return new MapOverlayOptions(
            Map: currentMap,
            CustomImagePath: customImg,
            IsAutoDetected: currentMapAutoDetected,
            RussianNames: RussianPerksCheck.IsChecked == true,
            Size: MapSizeSlider.Value,
            Opacity: MapOpacitySlider.Value / 100.0,
            RotationDegrees: SelectedMapRotation(),
            ShowClockDial: MapShowClockCheck.IsChecked == true,
            Theme: SelectedOverlayTheme(),
            DragMode: MapDragModeToggle.IsChecked == true && ScreenOverlayToggle.IsChecked == true,
            IntroBoostActive: liveCoordinator.IsIntroBoostActive(MapIntroBoostCheck.IsChecked == true));
    }

    private void ApplyDetectedMap(MapEntry detected)
    {
        currentMap = detected;
        SetMapAutoDetected(true);
        updatingMapCombo = true;
        try
        {
            if (MapCombo.ItemsSource is IEnumerable<MapEntry> items && items.Contains(detected))
                MapCombo.SelectedItem = detected;
        }
        finally
        {
            updatingMapCombo = false;
        }
        UpdateMapPackStatus();
        PublishWebCompanionState();
        Refresh();
    }

    private void DragModeChanged(object sender, RoutedEventArgs e)
    {
        if (initializing)
            return;

        if (DragModeToggle.IsChecked == true && ScreenOverlayToggle.IsChecked != true)
        {
            ScreenOverlayToggle.IsChecked = true;
        }
        UpdatePositionModeNote();
        Refresh();
    }

    private void OnOverlayPositionDragged(Point physicalTopLeft)
    {
        (Rect bounds, double sx, double sy, Size dipSize) = ResolveDragReference(overlay, lastOverlayPanelDipSize);
        Point rel = OverlayPositioner.ComputeRelativePosition(bounds, dipSize, sx, sy, physicalTopLeft);
        settings.UseCustomPosition = true;
        settings.CustomPosX = physicalTopLeft.X;
        settings.CustomPosY = physicalTopLeft.Y;
        settings.CustomRelX = rel.X;
        settings.CustomRelY = rel.Y;
        UpdatePositionModeNote();
        SaveCurrentSettings();
    }

    private (Rect Bounds, double ScaleX, double ScaleY, Size DipSize) ResolveDragReference(OverlayWindowBase? window, Size fallbackDipSize)
    {
        Rect bounds = lastTargetPhysicalBounds;
        double sx = lastTargetScaleX > 0 ? lastTargetScaleX : 1.0;
        double sy = lastTargetScaleY > 0 ? lastTargetScaleY : 1.0;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            sx = dpi.DpiScaleX;
            sy = dpi.DpiScaleY;
            System.Drawing.Rectangle pb = System.Windows.Forms.Screen.PrimaryScreen?.Bounds
                ?? new System.Drawing.Rectangle(0, 0, (int)(SystemParameters.PrimaryScreenWidth * sx), (int)(SystemParameters.PrimaryScreenHeight * sy));
            bounds = new Rect(pb.Left, pb.Top, pb.Width, pb.Height);
        }

        Size dipSize = fallbackDipSize;
        if (dipSize.Width <= 0 || dipSize.Height <= 0)
            dipSize = window is not null ? window.RenderSize : new Size(200, 100);
        return (bounds, sx, sy, dipSize);
    }

    private void UpdatePositionModeNote()
    {
        if (PositionModeNote is null)
            return;

        if (DragModeToggle.IsChecked == true)
            PositionModeNote.Text = "Тяни оверлей ЛКМ, потом выключи режим";
        else if (OverlayPositioner.IsRelativePositionValid(settings.UseCustomPosition, settings.CustomRelX, settings.CustomRelY))
            PositionModeNote.Text = $"Своя точка: {settings.CustomRelX * 100:0}% × {settings.CustomRelY * 100:0}%";
        else if (settings.UseCustomPosition && double.IsFinite(settings.CustomPosX) && double.IsFinite(settings.CustomPosY))
            PositionModeNote.Text = $"Своя точка: {settings.CustomPosX:0}, {settings.CustomPosY:0}";
        else
            PositionModeNote.Text = "Привязка по сетке";
    }

    private void AutoHideChanged(object sender, SelectionChangedEventArgs e)
    {
        if (initializing)
            return;
        SaveCurrentSettings();
        Refresh();
    }

    private void StartWithWindowsChanged(object sender, RoutedEventArgs e)
    {
        if (initializing)
            return;
        bool want = StartWithWindowsCheck.IsChecked == true;
        if (!StartupRegistry.SetEnabled(want, out string err))
        {
            initializing = true;
            StartWithWindowsCheck.IsChecked = !want;
            initializing = false;
            SetLiveStatus(LiveStateKind.CaptureError, err);
            return;
        }
        SaveCurrentSettings();
    }

    private void RefreshAssetsReadinessUI()
    {
        if (CatalogCheckText is null || ReferenceCheckText is null || AssetsBadge is null || SetupBanner is null)
            return;

        string? resolved = recognizer.FindAssetsPath(settings.AssetsDir);
        string assetsDir = resolved ?? NativeRecognizer.GetDefaultAssetsDir();
        string catalogDir = Path.Combine(assetsDir, "catalog");
        int catCount = CountCatalogIcons(catalogDir);
        bool hasRef = File.Exists(Path.Combine(assetsDir, "match-details.png"));

        CatalogCheckText.Text = catCount >= 179
            ? $"✓ Каталог значков: {catCount} / 179"
            : $"○ Каталог значков: {catCount} / 179";
        CatalogCheckText.Foreground = new SolidColorBrush(catCount >= 179
            ? Color.FromRgb(127, 217, 168)
            : Color.FromRgb(239, 195, 136));

        ReferenceCheckText.Text = hasRef
            ? "✓ Эталон Match Details: готов"
            : "○ Эталон Match Details: не выбран";
        ReferenceCheckText.Foreground = new SolidColorBrush(hasRef
            ? Color.FromRgb(127, 217, 168)
            : Color.FromRgb(239, 195, 136));

        AssetsBadge.Text = $"Каталог {catCount}/179 · Эталон {(hasRef ? "✓" : "не выбран")}";
        SetupBanner.Visibility = hasRef ? Visibility.Collapsed : Visibility.Visible;
        if (!hasRef)
        {
            SetupBannerDetail.Text = catCount >= 179
                ? "Каталог из 179 значков готов. Укажите один чистый скриншот Match Details → Players (1080p / 1440p / 4K)."
                : "Каталог загружается автоматически. Также укажите один скриншот Match Details → Players (1080p / 1440p / 4K).";
        }
    }

    private string SelectedOverlayTheme()
    {
        if (ThemeGlass.IsChecked == true) return "Glass";
        if (ThemeContrast.IsChecked == true) return "Contrast";
        return "Classic";
    }

    private string SelectedPlayerLabelMode() =>
        PlayerLabelCombo.SelectedIndex >= 0 && PlayerLabelCombo.SelectedIndex < PlayerLabelPresets.Length
            ? PlayerLabelPresets[PlayerLabelCombo.SelectedIndex].Id
            : "Both";

    private OverlayStyleOptions CurrentOverlayStyle() => new(
        Cards: Cards.IsChecked == true,
        Opacity: HudOpacity.Value / 100.0,
        RequestedScale: Scale.Value / 100.0,
        IconSize: IconSizeSlider.Value,
        FontSize: FontSizeSlider.Value < 6 ? 0 : FontSizeSlider.Value,
        Theme: SelectedOverlayTheme(),
        HideHeader: HideHeaderCheck.IsChecked == true,
        ShowPerkSummary: ShowPerkSummaryCheck.IsChecked == true,
        DragMode: DragModeToggle.IsChecked == true && ScreenOverlayToggle.IsChecked == true,
        PlayerLabelMode: SelectedPlayerLabelMode(),
        ShowKillerHint: ShowKillerHintCheck.IsChecked == true,
        RussianNames: RussianPerksCheck.IsChecked == true);

    private async void CheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        if (latestUpdateInfo is not null && latestUpdateInfo.IsNewer)
        {
            ShowUpdateDialog(latestUpdateInfo);
            return;
        }
        await CheckForUpdatesAsync(silentIfUpToDate: false);
    }

    private async Task CheckForUpdatesAsync(bool silentIfUpToDate)
    {
        CancellationTokenSource cts = ReplaceCts(ref updateCts);
        CancellationToken ct = cts.Token;

        string prevLabel = UpdateButton.Content?.ToString() ?? "Проверить обновления";
        if (!silentIfUpToDate)
        {
            UpdateButton.IsEnabled = false;
            UpdateButton.Content = "Проверка…";
        }

        (bool ok, UpdateInfo? info, string err) = await UpdateService.CheckForUpdateAsync(ct: ct);
        if (ct.IsCancellationRequested)
            return;

        UpdateButton.IsEnabled = true;

        if (!ok || info is null)
        {
            UpdateButton.Content = prevLabel;
            if (!silentIfUpToDate)
                MessageBox.Show(this, $"Не удалось проверить обновления:\n{err}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        latestUpdateInfo = info;
        if (info.IsNewer)
        {
            UpdateButton.Content = $"Доступна {info.TagName}";
            UpdateButton.Background = new SolidColorBrush(Color.FromRgb(56, 46, 36));
            UpdateButton.BorderBrush = new SolidColorBrush(Color.FromRgb(128, 100, 66));
            UpdateButton.Foreground = new SolidColorBrush(Color.FromRgb(234, 214, 178));
            ShowUpdateDialog(info);
        }
        else
        {
            UpdateButton.Content = "Проверить обновления";
            if (!silentIfUpToDate)
                ShowUpdateDialog(info);
        }
    }

    private void ShowUpdateDialog(UpdateInfo info)
    {
        UpdateWindow dlg = new(info, onUpdaterLaunched: () => Dispatcher.InvokeAsync(Close))
        {
            Owner = this
        };
        dlg.ShowDialog();
    }

    private void PreviewChanged(object sender, RoutedEventArgs e)
    {
        SaveCurrentSettings();
        PublishWebCompanionState();
        Refresh();
    }

    private void PreviewChanged(object? sender, EventArgs e) => Refresh();

    private void ApplyCompactPresetClick(object sender, RoutedEventArgs e) =>
        ApplyHudPreset(cards: true, theme: "Glass", iconSize: 30, fontSize: 0, scale: 95, opacity: 75, hideHeader: true, showSummary: true, showKillerHint: true);

    private void ApplyBalancedPresetClick(object sender, RoutedEventArgs e) =>
        ApplyHudPreset(cards: true, theme: "Classic", iconSize: 36, fontSize: 9, scale: 100, opacity: 88, hideHeader: false, showSummary: true, showKillerHint: true);

    private void ApplyReadablePresetClick(object sender, RoutedEventArgs e) =>
        ApplyHudPreset(cards: false, theme: "Contrast", iconSize: 42, fontSize: 11, scale: 105, opacity: 94, hideHeader: false, showSummary: true, showKillerHint: true);

    private void ApplyHudPreset(
        bool cards,
        string theme,
        double iconSize,
        double fontSize,
        double scale,
        double opacity,
        bool hideHeader,
        bool showSummary,
        bool showKillerHint)
    {
        initializing = true;
        try
        {
            Cards.IsChecked = cards;
            Column.IsChecked = !cards;
            ThemeClassic.IsChecked = theme == "Classic";
            ThemeGlass.IsChecked = theme == "Glass";
            ThemeContrast.IsChecked = theme == "Contrast";
            IconSizeSlider.Value = iconSize;
            FontSizeSlider.Value = fontSize;
            Scale.Value = scale;
            HudOpacity.Value = opacity;
            HideHeaderCheck.IsChecked = hideHeader;
            ShowPerkSummaryCheck.IsChecked = showSummary;
            ShowKillerHintCheck.IsChecked = showKillerHint;
        }
        finally
        {
            initializing = false;
        }

        SaveCurrentSettings();
        PublishWebCompanionState();
        Refresh();
    }

    private void SettingsToggleChanged(object sender, RoutedEventArgs e)
    {
        SaveCurrentSettings();
        PublishWebCompanionState();
        Refresh();
    }

    private void PerkLanguageChanged(object sender, RoutedEventArgs e)
    {
        if (initializing)
            return;
        SaveCurrentSettings();
        ApplySnapshot(currentSnapshot, currentSnapshot.StateKind);
    }

    private void HotKeyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (initializing)
            return;
        ApplySelectedHotKey();
        SaveCurrentSettings();
    }

    private void ApplySelectedHotKey()
    {
        int idx = HotKeyCombo.SelectedIndex;
        if (idx < 0 || idx >= GlobalHotKey.Presets.Length)
            return;
        HotKeyPreset preset = GlobalHotKey.Presets[idx];
        (bool ok, string status) = hotKey.Register(preset.Id);
        HotKeyStatus.Text = status;
        HotKeyStatus.Foreground = (Brush)(ok ? FindResource("Muted") : new SolidColorBrush(Color.FromRgb(235, 134, 108)));
    }

    private void OnHotKeyPressed()
    {
        int autoHideSec = AutoHideCombo.SelectedIndex >= 0 && AutoHideCombo.SelectedIndex < AutoHidePresets.Length
            ? AutoHidePresets[AutoHideCombo.SelectedIndex].Seconds
            : 0;
        bool wasAutoHidden = autoHideSec > 0 && !overlayHiddenByHotKey && !currentSnapshot.IsDemo
                             && lastSnapshotUpdateTicks > 0
                             && Environment.TickCount64 - lastSnapshotUpdateTicks > autoHideSec * 1000L;

        if (wasAutoHidden)
        {
            lastSnapshotUpdateTicks = Environment.TickCount64;
            SetLiveStatus(currentSnapshot.StateKind, currentSnapshot.SummaryText);
            Refresh();
            return;
        }

        overlayHiddenByHotKey = !overlayHiddenByHotKey;
        if (overlayHiddenByHotKey)
        {
            SetLiveStatus(LiveStateKind.Waiting, "Оверлей скрыт горячей клавишей");
        }
        else
        {
            lastSnapshotUpdateTicks = Environment.TickCount64;
            SetLiveStatus(currentSnapshot.StateKind, currentSnapshot.SummaryText);
        }
        Refresh();
    }

    private void ScreenOverlayChanged(object sender, RoutedEventArgs e)
    {
        if (overlay is null)
            return;

        bool screenMode = ScreenOverlayToggle.IsChecked == true;
        if (!screenMode && DragModeToggle.IsChecked == true)
            DragModeToggle.IsChecked = false;
        if (!screenMode && MapDragModeToggle.IsChecked == true)
            MapDragModeToggle.IsChecked = false;
        overlay.Owner = screenMode ? null : this;
        overlay.ResetPositionCache();
        if (mapOverlay is not null)
        {
            mapOverlay.Owner = screenMode ? null : this;
            mapOverlay.ResetPositionCache();
        }
        Refresh();
    }

    private async Task EnsureCatalogOnFirstRunAsync()
    {
        string? existingAssets = recognizer.FindAssetsPath(settings.AssetsDir);
        string catalogDir = Path.Combine(existingAssets ?? NativeRecognizer.GetDefaultAssetsDir(), "catalog");
        int count = CountCatalogIcons(catalogDir);
        if (count >= 179)
            return;

        await RunCatalogDownloadAsync(isAutoStartup: true);
    }

    private static int CountCatalogIcons(string catalogDir)
    {
        if (!Directory.Exists(catalogDir))
            return 0;
        return Directory.EnumerateFiles(catalogDir)
            .Count(f => f.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
    }

    private async void DownloadCatalog(object sender, RoutedEventArgs e)
    {
        await RunCatalogDownloadAsync(isAutoStartup: false);
    }

    private async Task RunCatalogDownloadAsync(bool isAutoStartup)
    {
        string? recDir = recognizer.FindRecognitionDir();
        if (recDir is null)
        {
            if (!isAutoStartup)
                SetLiveStatus(LiveStateKind.CaptureError, "Папка recognition/ не найдена рядом с RavenHud.exe.");
            return;
        }

        string assetsDir = recognizer.FindAssetsPath(settings.AssetsDir) ?? NativeRecognizer.GetDefaultAssetsDir();
        CancellationTokenSource cts = ReplaceCts(ref catalogCts);
        CancellationToken ct = cts.Token;
        DownloadCatalogButton.IsEnabled = false;
        SetLiveStatus(LiveStateKind.Processing, isAutoStartup
            ? "Первый запуск: автозагрузка каталога (179 значков)…"
            : "Проверка и загрузка каталога (179 значков)…");

        try
        {
            Progress<(int done, int total)> progress = new(p =>
            {
                SetLiveStatus(LiveStateKind.Processing, $"Загрузка каталога: {p.done} / {p.total}…");
            });
            (int downloaded, int verified, int total) = await CatalogDownloader.EnsureCatalogAsync(
                recDir, assetsDir, progress, ct);
            settings.AssetsDir = assetsDir;
            liveCoordinator.SetAssetsDir(assetsDir);
            SaveCurrentSettings();
            recognizer.Invalidate();
            overlay?.ClearIconCache();
            bool hasRef = File.Exists(Path.Combine(assetsDir, "match-details.png"));
            string hint = hasRef
                ? $"Каталог готов: {total} значков (скачано {downloaded}, проверено {verified})."
                : $"Каталог загружен ({total} значков). Осталось указать один эталон Match Details.";
            SetLiveStatus(LiveStateKind.Ready, hint);
            RefreshAssetsReadinessUI();
            Refresh();
        }
        catch (OperationCanceledException)
        {
            SetLiveStatus(LiveStateKind.Waiting, "Загрузка каталога отменена.");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Ошибка загрузки каталога значков.", ex);
            SetLiveStatus(LiveStateKind.CaptureError, $"Ошибка загрузки каталога: {ex.Message}");
        }
        finally
        {
            DownloadCatalogButton.IsEnabled = true;
        }
    }

    private async void PickLayoutReference(object sender, RoutedEventArgs e)
    {
        OpenFileDialog picker = new()
        {
            Title = "Выберите ваш скриншот Match Details → Players (1080p / 1440p / 4K)",
            Filter = "Изображения (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp"
        };
        if (picker.ShowDialog(this) != true)
            return;

        try
        {
            string assetsDir = !string.IsNullOrWhiteSpace(settings.AssetsDir)
                ? settings.AssetsDir
                : NativeRecognizer.GetDefaultAssetsDir();
            Directory.CreateDirectory(assetsDir);
            string dest = Path.Combine(assetsDir, "match-details.png");

            // Normalize any chosen image format to PNG so both NativeRecognizer and CLI recognize.py can use it.
            using (FileStream fs = File.OpenRead(picker.FileName))
            {
                BitmapDecoder decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                PngBitmapEncoder encoder = new();
                encoder.Frames.Add(BitmapFrame.Create(decoder.Frames[0]));
                using FileStream outFs = File.Create(dest);
                encoder.Save(outFs);
            }

            settings.AssetsDir = assetsDir;
            liveCoordinator.SetAssetsDir(assetsDir);
            SaveCurrentSettings();
            recognizer.Invalidate();
            overlay?.ClearIconCache();
            (bool ok, string msg) = await Task.Run(() => recognizer.EnsureLoaded(assetsDir));
            SetLiveStatus(ok ? LiveStateKind.Ready : LiveStateKind.CaptureError,
                ok ? $"Эталон сохранён и проверен ({msg})." : msg);
            RefreshAssetsReadinessUI();
        }
        catch (Exception ex)
        {
            SetLiveStatus(LiveStateKind.CaptureError, $"Не удалось сохранить эталон: {ex.Message}");
        }
    }

    private async void CaptureLayoutReferenceClick(object sender, RoutedEventArgs e)
    {
        CaptureLayoutButton.IsEnabled = false;
        BannerCaptureLayoutButton.IsEnabled = false;
        try
        {
            nint myHwnd = new WindowInteropHelper(this).Handle;
            nint targetHwnd = 0;
            if (capture.IsCapturing && WindowCaptureService.IsWindowAlive(capture.TargetHandle))
            {
                targetHwnd = capture.TargetHandle;
            }
            else
            {
                List<WindowTarget> windows = WindowCaptureService.EnumerateVisibleWindows(myHwnd);
                WindowTarget? dbd = WindowCaptureService.FindDeadByDaylightWindow(windows);
                if (dbd is not null)
                {
                    targetHwnd = dbd.Handle;
                    TargetWindowCombo.ItemsSource = windows;
                    TargetWindowCombo.SelectedItem = dbd;
                }
                else if (TargetWindowCombo.SelectedItem is WindowTarget selected && WindowCaptureService.IsWindowAlive(selected.Handle))
                {
                    targetHwnd = selected.Handle;
                }
            }

            if (targetHwnd == 0)
            {
                SetLiveStatus(LiveStateKind.CaptureError,
                    "Окно Dead by Daylight (или выбранное окно) не найдено. Откройте игру на вкладке Tab → Match Details → Players и повторите.");
                return;
            }

            SetLiveStatus(LiveStateKind.Processing, "Захват кадра Match Details из окна игры…");
            (byte[] Bgra, int Width, int Height)? frame = await liveCoordinator.CaptureFrameSnapshotAsync(targetHwnd);
            if (frame is null)
            {
                SetLiveStatus(LiveStateKind.CaptureError,
                    "Не удалось захватить кадр из окна игры (проверьте, что окно не свёрнуто).");
                return;
            }

            string assetsDir = !string.IsNullOrWhiteSpace(settings.AssetsDir)
                ? settings.AssetsDir
                : NativeRecognizer.GetDefaultAssetsDir();
            Directory.CreateDirectory(assetsDir);
            string dest = Path.Combine(assetsDir, "match-details.png");
            byte[]? previousRefBytes = File.Exists(dest) ? await File.ReadAllBytesAsync(dest) : null;

            await Task.Run(() =>
            {
                BitmapSource bmp = BitmapSource.Create(
                    frame.Value.Width,
                    frame.Value.Height,
                    96,
                    96,
                    PixelFormats.Bgra32,
                    null,
                    frame.Value.Bgra,
                    frame.Value.Width * 4);
                bmp.Freeze();
                PngBitmapEncoder encoder = new();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using FileStream outFs = File.Create(dest);
                encoder.Save(outFs);
            });

            (bool loaded, string loadMsg, RecognitionOutcome outcome) = await Task.Run(() =>
            {
                recognizer.Invalidate();
                (bool ok, string msg) = recognizer.EnsureLoaded(assetsDir);
                RecognitionOutcome rec = recognizer.RecognizeFile(dest, assetsDir);
                return (ok, msg, rec);
            });

            if (loaded && outcome.MatchDetails && outcome.Snapshot is not null)
            {
                int foundPerks = outcome.Snapshot.Rows.Sum(r =>
                    r.Slots.Count(s => s.State == PerkSlotState.Perk || s.IsSamePerkAlias));
                settings.AssetsDir = assetsDir;
                liveCoordinator.SetAssetsDir(assetsDir);
                SaveCurrentSettings();
                overlay?.ClearIconCache();
                SetLiveStatus(LiveStateKind.Ready,
                    $"Эталон захвачен и подтверждён: найдено {foundPerks}/16 перков.");
                RefreshAssetsReadinessUI();
            }
            else
            {
                if (previousRefBytes is not null)
                    await File.WriteAllBytesAsync(dest, previousRefBytes);
                else if (File.Exists(dest))
                    File.Delete(dest);

                await Task.Run(() =>
                {
                    recognizer.Invalidate();
                    if (previousRefBytes is not null)
                        recognizer.EnsureLoaded(assetsDir);
                });

                string reason = previousRefBytes is not null
                    ? "На захваченном кадре не открыт экран Match Details → Players; выполнен откат к прошлому эталону."
                    : $"На захваченном кадре не открыт экран Match Details → Players ({loadMsg}). Откройте Tab → Match Details → Players в игре и повторите.";
                SetLiveStatus(LiveStateKind.LowConfidence, reason);
                RefreshAssetsReadinessUI();
            }
        }
        catch (Exception ex)
        {
            SetLiveStatus(LiveStateKind.CaptureError, $"Не удалось захватить эталон: {ex.Message}");
        }
        finally
        {
            CaptureLayoutButton.IsEnabled = true;
            BannerCaptureLayoutButton.IsEnabled = true;
        }
    }

    private void PopulateWindows()
    {
        nint myHwnd = new WindowInteropHelper(this).Handle;
        nint selectedHandle = capture.IsCapturing
            ? capture.TargetHandle
            : (TargetWindowCombo.SelectedItem as WindowTarget)?.Handle ?? 0;
        List<WindowTarget> windows = WindowCaptureService.EnumerateVisibleWindows(myHwnd);
        TargetWindowCombo.ItemsSource = windows;

        WindowTarget? dbd = WindowCaptureService.FindDeadByDaylightWindow(windows);
        WindowTarget? match = (capture.IsCapturing ? windows.FirstOrDefault(w => w.Handle == selectedHandle) : null)
                              ?? dbd
                              ?? windows.FirstOrDefault(w => w.Handle == selectedHandle)
                              ?? windows.FirstOrDefault();
        if (match is not null)
            TargetWindowCombo.SelectedItem = match;
    }

    private void RefreshWindowList(object sender, RoutedEventArgs e) => PopulateWindows();

    private void ToggleWindowCapture(object sender, RoutedEventArgs e)
    {
        if (capture.IsCapturing)
        {
            StopWindowCapture();
            return;
        }

        if (TargetWindowCombo.SelectedItem is not WindowTarget target)
        {
            PopulateWindows();
            target = TargetWindowCombo.SelectedItem as WindowTarget ?? default!;
        }
        if (target is null)
        {
            SetLiveStatus(LiveStateKind.CaptureError, "Нет подходящего видимого окна для захвата.");
            return;
        }

        StartCaptureOnHandle(target.Handle, target.Title);
    }

    private void StartCaptureOnHandle(nint hwnd, string title, bool enableScreenOverlay = true) =>
        liveCoordinator.StartCapture(hwnd, title, enableScreenOverlay);

    private void StopWindowCapture() =>
        liveCoordinator.StopCapture();

    private bool ClearMapIfConfigured()
    {
        if (MapClearOnEndCheck.IsChecked != true || currentMap is null)
            return false;

        currentMap = null;
        updatingMapCombo = true;
        try
        {
            MapCombo.SelectedItem = null;
        }
        finally
        {
            updatingMapCombo = false;
        }
        UpdateMapPackStatus();
        return true;
    }

    private void OnTrackedWindowEvent()
    {
        if (ScreenOverlayToggle.IsChecked == true || capture.IsCapturing)
            Refresh();
    }

    private bool IsPerksAutoHidden()
    {
        int autoHideSec = AutoHideCombo.SelectedIndex >= 0 && AutoHideCombo.SelectedIndex < AutoHidePresets.Length
            ? AutoHidePresets[AutoHideCombo.SelectedIndex].Seconds
            : 0;
        return autoHideSec > 0
            && DragModeToggle.IsChecked != true
            && !currentSnapshot.IsDemo
            && lastSnapshotUpdateTicks > 0
            && Environment.TickCount64 - lastSnapshotUpdateTicks > autoHideSec * 1000L;
    }

    private void OnLiveTimerTick(object? sender, EventArgs e)
    {
        bool needsRefresh = liveCoordinator.Tick();
        if (webCompanion.IsRunning)
        {
            bool boostNow = liveCoordinator.IsIntroBoostActive(MapIntroBoostCheck.IsChecked == true);
            if (boostNow != lastPublishedIntroBoost)
                PublishWebCompanionState();
        }

        if (ScreenOverlayToggle.IsChecked == true)
        {
            bool autoHideNow = IsPerksAutoHidden();
            if (autoHideNow != lastAutoHideActive)
            {
                lastAutoHideActive = autoHideNow;
                needsRefresh = true;
            }
        }
        else
        {
            lastAutoHideActive = false;
        }

        if (needsRefresh)
            Refresh();
    }

    private void Refresh()
    {
        if (overlay is null)
            return;

        if (webCompanion.IsRunning)
        {
            bool boostNow = liveCoordinator.IsIntroBoostActive(MapIntroBoostCheck.IsChecked == true);
            if (boostNow != lastPublishedIntroBoost)
                PublishWebCompanionState();
        }

        IconSizeValue.Text = $"{IconSizeSlider.Value:0} px";
        FontSizeValue.Text = FontSizeSlider.Value < 6 ? "Скрыт" : $"{FontSizeSlider.Value:0} px";
        ScaleValue.Text = $"{Scale.Value:0}%";
        OpacityValue.Text = $"{HudOpacity.Value:0}%";
        MapSizeValue.Text = $"{MapSizeSlider.Value:0} px";
        MapOpacityValue.Text = $"{MapOpacitySlider.Value:0}%";
        bool showFrame = Screenshot.IsChecked == true && FrameImage.Source is not null;
        TestBackdrop.Visibility = showFrame ? Visibility.Collapsed : Visibility.Visible;
        FrameImage.Visibility = showFrame ? Visibility.Visible : Visibility.Collapsed;
        Scene.Background = showFrame ? Brushes.Transparent : (Brush)FindResource(Light.IsChecked == true ? "LightScene" : "DarkScene");
        SceneCaption.Text = showFrame ? frameName : $"Тестовый фон · {(Light.IsChecked == true ? "светлый" : "тёмный")}";

        if (overlayHiddenByHotKey)
        {
            overlay.Hide();
            mapOverlay?.Hide();
            return;
        }

        bool screenMode = ScreenOverlayToggle.IsChecked == true;
        if (!screenMode && (WindowState == WindowState.Minimized || !IsVisible))
        {
            overlay.Hide();
            mapOverlay?.Hide();
            return;
        }

        if (screenMode)
        {
            PositionOverlayOnScreenOrTargetWindow();
            return;
        }

        Rect bounds = new(0, 0, Scene.ActualWidth, Scene.ActualHeight);
        if (showFrame && FrameImage.Source is ImageSource image)
            bounds = OverlayPositioner.ComputeImageFitBounds(bounds, image.Width, image.Height);

        if (bounds.Width < 2 || bounds.Height < 2)
        {
            overlay.Hide();
            mapOverlay?.Hide();
            return;
        }

        double margin = OverlayPositioner.ComputePreviewMargin(bounds);
        Size available = OverlayPositioner.ComputePreviewAvailableSize(bounds, margin);
        Size panel = overlay.UpdatePanel(CurrentOverlayStyle(), available);
        Point origin = OverlayPositioner.ComputePreviewOrigin(bounds, margin, available, panel, position);

        if (!overlay.IsVisible)
            overlay.Show();
        overlay.MoveTo(Scene.PointToScreen(origin), topmost: false);

        PositionMinimapInPreview(bounds, margin, available);
    }

    private void PositionMinimapInPreview(Rect bounds, double margin, Size available)
    {
        if (mapOverlay is null)
            return;

        if (ShowMinimapToggle.IsChecked != true)
        {
            mapOverlay.Hide();
            return;
        }

        MapOverlayOptions mapOpts = CurrentMapOverlayOptions();
        double previewCap = OverlayPositioner.ComputePreviewMinimapCap(available);
        MapOverlayOptions clampedOpts = mapOpts with { Size = Math.Min(mapOpts.Size, previewCap) };
        Size mapPanel = mapOverlay.UpdateMap(clampedOpts);

        Point mapOrigin = OverlayPositioner.ComputePreviewOrigin(bounds, margin, available, mapPanel, mapPosition, clampNonNegative: true);

        if (!mapOverlay.IsVisible)
            mapOverlay.Show();
        mapOverlay.MoveTo(Scene.PointToScreen(mapOrigin), topmost: false);
    }

    private void PositionOverlayOnScreenOrTargetWindow()
    {
        if (overlay is null)
            return;

        bool autoHidePerks = IsPerksAutoHidden();
        lastAutoHideActive = autoHidePerks;

        DpiScale previewDpi = VisualTreeHelper.GetDpi(this);
        double targetScaleX = previewDpi.DpiScaleX;
        double targetScaleY = previewDpi.DpiScaleY;
        Rect physicalBounds;

        if (capture.IsCapturing && WindowCaptureService.IsWindowAlive(capture.TargetHandle))
        {
            bool draggingAny = DragModeToggle.IsChecked == true || MapDragModeToggle.IsChecked == true
                || overlay.IsDragging || (mapOverlay?.IsDragging ?? false);
            if (!draggingAny && (WindowCaptureService.IsWindowMinimized(capture.TargetHandle)
                || (HideOnFocusLossCheck.IsChecked == true && !WindowCaptureService.IsWindowFocused(capture.TargetHandle))))
            {
                overlay.Hide();
                mapOverlay?.Hide();
                return;
            }

            double winDpi = WindowCaptureService.GetWindowDpiScale(capture.TargetHandle, previewDpi.DpiScaleX);
            targetScaleX = targetScaleY = winDpi;

            if (!WindowCaptureService.TryGetWindowBounds(capture.TargetHandle, out physicalBounds))
            {
                System.Drawing.Rectangle pb = System.Windows.Forms.Screen.PrimaryScreen?.Bounds
                    ?? new System.Drawing.Rectangle(0, 0, (int)(SystemParameters.PrimaryScreenWidth * winDpi), (int)(SystemParameters.PrimaryScreenHeight * winDpi));
                physicalBounds = new Rect(pb.Left, pb.Top, pb.Width, pb.Height);
            }
        }
        else
        {
            System.Drawing.Rectangle pb = System.Windows.Forms.Screen.PrimaryScreen?.Bounds
                ?? new System.Drawing.Rectangle(0, 0, (int)(SystemParameters.PrimaryScreenWidth * previewDpi.DpiScaleX), (int)(SystemParameters.PrimaryScreenHeight * previewDpi.DpiScaleY));
            physicalBounds = new Rect(pb.Left, pb.Top, pb.Width, pb.Height);
        }

        Size available = OverlayPositioner.ComputeAvailableDipSize(physicalBounds, targetScaleX, targetScaleY);
        lastTargetPhysicalBounds = physicalBounds;
        lastTargetScaleX = targetScaleX;
        lastTargetScaleY = targetScaleY;

        if (autoHidePerks)
        {
            overlay.Hide();
        }
        else if (!overlay.IsDragging)
        {
            Size panel = overlay.UpdatePanel(CurrentOverlayStyle(), available);
            lastOverlayPanelDipSize = panel;
            Point physical = OverlayPositioner.ComputePhysicalPosition(
                physicalBounds, panel, targetScaleX, targetScaleY,
                position, settings.UseCustomPosition, settings.CustomPosX, settings.CustomPosY,
                OverlayPositioner.DefaultScreenMarginDip, settings.CustomRelX, settings.CustomRelY);

            if (!overlay.IsVisible)
                overlay.Show();
            overlay.MoveTo(physical, topmost: true);
        }

        if (mapOverlay is not null)
        {
            if (ShowMinimapToggle.IsChecked != true)
            {
                mapOverlay.Hide();
            }
            else if (!mapOverlay.IsDragging)
            {
                Size mapPanel = mapOverlay.UpdateMap(CurrentMapOverlayOptions());
                lastMapPanelDipSize = mapPanel;
                Point mapPhysical = OverlayPositioner.ComputePhysicalPosition(
                    physicalBounds, mapPanel, targetScaleX, targetScaleY,
                    mapPosition, settings.MinimapUseCustomPos, settings.MinimapCustomX, settings.MinimapCustomY,
                    OverlayPositioner.DefaultScreenMarginDip, settings.MinimapRelX, settings.MinimapRelY);

                if (!mapOverlay.IsVisible)
                    mapOverlay.Show();
                mapOverlay.MoveTo(mapPhysical, topmost: true);
            }
        }
    }

    private void Reset(object sender, RoutedEventArgs e)
    {
        StopWindowCapture();
        Cards.IsChecked = true;
        ThemeClassic.IsChecked = true;
        Dark.IsChecked = true;
        IconSizeSlider.Value = DefaultIconSize;
        FontSizeSlider.Value = DefaultFontSize;
        Scale.Value = DefaultScale;
        HudOpacity.Value = DefaultOpacity;
        settings.UseCustomPosition = false;
        settings.CustomPosX = -1;
        settings.CustomPosY = -1;
        settings.CustomRelX = -1;
        settings.CustomRelY = -1;
        DragModeToggle.IsChecked = false;
        positionButtons[DefaultPosition].IsChecked = true;
        ScreenOverlayToggle.IsChecked = false;
        AutoAttachGameCheck.IsChecked = true;
        HideOnFocusLossCheck.IsChecked = true;
        SoundOnUpdateCheck.IsChecked = false;
        AutoHideCombo.SelectedIndex = 0;
        PlayerLabelCombo.SelectedIndex = 0;
        RussianPerksCheck.IsChecked = true;
        HighlightKeyPerksCheck.IsChecked = true;
        ShowPerkSummaryCheck.IsChecked = true;
        ShowKillerHintCheck.IsChecked = true;
        HideHeaderCheck.IsChecked = false;
        MinimizeToTrayCheck.IsChecked = true;
        HotKeyCombo.SelectedIndex = 0;
        ShowMinimapToggle.IsChecked = true;
        MapSizeSlider.Value = DefaultMapSize;
        MapOpacitySlider.Value = DefaultMapOpacity;
        SetMapRotationRadio(0);
        settings.MinimapUseCustomPos = false;
        settings.MinimapCustomX = -1;
        settings.MinimapCustomY = -1;
        settings.MinimapRelX = -1;
        settings.MinimapRelY = -1;
        MapDragModeToggle.IsChecked = false;
        mapPositionButtons[DefaultMapPosition].IsChecked = true;
        MapAutoOcrCheck.IsChecked = true;
        MapIntroBoostCheck.IsChecked = true;
        MapShowClockCheck.IsChecked = false;
        MapClearOnEndCheck.IsChecked = false;
        WebCompanionToggle.IsChecked = false;
        WebCompanionLanCheck.IsChecked = false;
        overlayHiddenByHotKey = false;
        UpdatePositionModeNote();
        UpdateMapPositionNote();
        UpdateMapPackStatus();
        liveCoordinator.ResetIntroState();
        SetMapAutoDetected(false);
        ApplySnapshot(TeamSnapshot.Demo, LiveStateKind.Demo);
        SaveCurrentSettings();
    }

    private void RestoreDemo(object sender, RoutedEventArgs e)
    {
        liveCoordinator.ResetIntroState();
        SetMapAutoDetected(false);
        ApplySnapshot(TeamSnapshot.Demo, LiveStateKind.Demo);
    }

    private void ClearMatch(object sender, RoutedEventArgs e)
    {
        liveCoordinator.ResetIntroState();
        SetMapAutoDetected(false);
        liveCoordinator.ResetLobbyCheck();
        ApplySnapshot(TeamSnapshot.Waiting("Данные прошлого матча очищены вручную."), LiveStateKind.Waiting);
    }

    private async void OpenFrame(object sender, RoutedEventArgs e)
    {
        OpenFileDialog picker = new()
        {
            Title = "Открыть кадр для предпросмотра",
            Filter = "Изображения (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp"
        };
        if (picker.ShowDialog(this) != true)
            return;

        await LoadFrameAsync(picker.FileName, autoRecognize: true);
    }

    private async Task LoadFrameAsync(string filePath, bool autoRecognize)
    {
        try
        {
            using FileStream stream = File.OpenRead(filePath);
            BitmapSource source = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            FormatConvertedBitmap pixels = new(source, PixelFormats.Bgra32, null, 0);
            int stride = checked(pixels.PixelWidth * 4);
            byte[] buffer = new byte[checked(stride * pixels.PixelHeight)];
            pixels.CopyPixels(buffer, stride, 0);
            FrameImage.Source = BitmapSource.Create(pixels.PixelWidth, pixels.PixelHeight, 96, 96,
                PixelFormats.Bgra32, null, buffer, stride);
            framePath = filePath;
            frameName = Path.GetFileName(filePath);
            Screenshot.IsEnabled = true;
            Screenshot.IsChecked = true;
            RecognizeButton.IsEnabled = true;
            Refresh();

            if (autoRecognize)
                await RecognizeFileAsync(filePath, keepPreviousIfNotMatchDetails: false);
        }
        catch (Exception ex) when (ex is IOException or FileFormatException or UnauthorizedAccessException
                                   or NotSupportedException or OverflowException)
        {
            MessageBox.Show(this, "Не удалось открыть изображение.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RecognizeCurrentFrame(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(framePath))
            await RecognizeFileAsync(framePath, keepPreviousIfNotMatchDetails: false);
    }

    private async Task RecognizeFileAsync(string imagePath, bool keepPreviousIfNotMatchDetails)
    {
        CancellationTokenSource cts = ReplaceCts(ref recognitionCts);
        CancellationToken ct = cts.Token;
        string? assetsDir = liveCoordinator.GetAssetsDir();

        SetLiveStatus(LiveStateKind.Processing, $"Обработка {Path.GetFileName(imagePath)}…");
        RecognizeButton.IsEnabled = false;

        try
        {
            RecognitionOutcome outcome = await Task.Run(() => recognizer.RecognizeFile(imagePath, assetsDir), ct);
            if (ct.IsCancellationRequested)
                return;

            if (outcome.Snapshot is not null)
            {
                TeamSnapshot snapshot = await liveCoordinator.EnrichSnapshotWithPlayersAsync(outcome.Snapshot, outcome.NormalizedFrame);
                snapshot = await liveCoordinator.EnrichSnapshotWithKillerAsync(snapshot, outcome.NormalizedFrame);
                if (mapOcr.IsAvailable && MapAutoOcrCheck.IsChecked == true)
                {
                    string ocrText = await mapOcr.ReadMapStripFromFileAsync(
                        imagePath, text => mapCatalog.MatchFromOcrText(text) is not null);
                    MapEntry? detected = mapCatalog.MatchFromOcrText(ocrText);
                    if (detected is not null)
                        ApplyDetectedMap(detected);
                }
                ApplySnapshot(snapshot, snapshot.StateKind);
            }
            else if (outcome.Screen is ScreenKind.Loading or ScreenKind.LobbyOrSummary)
            {
                SetMapAutoDetected(false);
                bool mapCleared = ClearMapIfConfigured();
                if (!currentSnapshot.IsDemo && currentSnapshot.Rows.Length > 0)
                    ApplySnapshot(TeamSnapshot.Waiting($"Очищено: {outcome.StatusText}."), LiveStateKind.Waiting);
                else if (!keepPreviousIfNotMatchDetails)
                {
                    SetLiveStatus(LiveStateKind.Waiting, outcome.StatusText);
                    if (mapCleared)
                        Refresh();
                }
                else
                {
                    WatchStatus.Text = $"Папка: {activeWatchFolder} · пропуск ({outcome.StatusText})";
                    if (mapCleared)
                        Refresh();
                }
            }
            else if (!keepPreviousIfNotMatchDetails)
            {
                SetLiveStatus(outcome.Success ? LiveStateKind.Waiting : LiveStateKind.CaptureError, outcome.StatusText);
            }
            else
            {
                WatchStatus.Text = $"Папка: {activeWatchFolder} · пропуск ({outcome.StatusText})";
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            RecognizeButton.IsEnabled = !string.IsNullOrWhiteSpace(framePath);
        }
    }

    private void ApplySnapshot(TeamSnapshot snapshot, LiveStateKind statusKind)
    {
        currentSnapshot = snapshot;
        liveCoordinator.UpdateLatestSnapshot(snapshot);
        lastSnapshotUpdateTicks = Environment.TickCount64;
        string? resolvedAssets = recognizer.FindAssetsPath(settings.AssetsDir);
        bool useRussian = RussianPerksCheck.IsChecked == true;
        bool highlight = HighlightKeyPerksCheck.IsChecked == true;
        KillerEntry? killer = killerCatalog.FindById(snapshot.KillerId);
        overlay?.SetTeamData(
            snapshot,
            slot => recognizer.ResolveLocalIconPath(slot, resolvedAssets),
            name => recognizer.TranslatePerkName(name, useRussian),
            highlight,
            killer);
        DemoButton.IsEnabled = !snapshot.IsDemo;
        ClearButton.IsEnabled = !snapshot.IsDemo && snapshot.Rows.Length > 0;
        SetLiveStatus(statusKind, snapshot.SummaryText);
        PublishWebCompanionState();
        Refresh();
    }

    private void WebCompanionSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (initializing)
            return;
        SaveCurrentSettings();
        ApplyWebCompanionState(showErrors: true);
        PublishWebCompanionState();
    }

    private void ApplyWebCompanionState(bool showErrors)
    {
        if (WebCompanionToggle is null || WebCompanionLanCheck is null || WebCompanionInfoPanel is null)
            return;

        bool wantEnabled = WebCompanionToggle.IsChecked == true;
        bool wantLan = WebCompanionLanCheck.IsChecked == true;

        if (!wantEnabled)
        {
            webCompanion.Stop();
            WebCompanionToggle.Content = "Веб-компаньон: выкл.";
            WebCompanionInfoPanel.Visibility = Visibility.Collapsed;
            return;
        }

        if (!webCompanion.IsRunning || webCompanion.AllowLan != wantLan)
        {
            bool started = webCompanion.Start(wantLan);
            if (!started)
            {
                webCompanion.Stop();
                initializing = true;
                WebCompanionToggle.IsChecked = false;
                initializing = false;
                settings.EnableWebCompanion = false;
                SaveCurrentSettings();
                WebCompanionToggle.Content = "Веб-компаньон: выкл.";
                WebCompanionInfoPanel.Visibility = Visibility.Collapsed;
                if (showErrors)
                    SetLiveStatus(LiveStateKind.CaptureError,
                        $"Не удалось запустить веб-компаньон (порты {WebCompanionServer.DefaultPortStart}–{WebCompanionServer.DefaultPortEnd} заняты).");
                return;
            }
        }

        WebCompanionToggle.Content = wantLan ? "Веб-компаньон: Wi-Fi (LAN)" : "Веб-компаньон: локальный";
        WebCompanionUrlText.Text = webCompanion.BaseUrl;
        WebCompanionHintText.Text = wantLan
            ? "Отсканируй камерой телефона в той же Wi-Fi сети"
            : "Открой на 2-м мониторе; для телефона включи доступ по Wi-Fi (LAN)";
        if (!string.Equals(lastQrUrl, webCompanion.BaseUrl, StringComparison.Ordinal))
        {
            lastQrUrl = webCompanion.BaseUrl;
            WebCompanionQrImage.Source = QrCodeGenerator.RenderToBitmapSource(webCompanion.BaseUrl);
        }
        WebCompanionInfoPanel.Visibility = Visibility.Visible;
    }

    private void OpenWebCompanionClick(object sender, RoutedEventArgs e)
    {
        if (!webCompanion.IsRunning || string.IsNullOrWhiteSpace(webCompanion.BaseUrl))
            return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(webCompanion.BaseUrl)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            SetLiveStatus(LiveStateKind.CaptureError, $"Не удалось открыть браузер: {ex.Message}");
        }
    }

    private void CopyWebCompanionUrlClick(object sender, RoutedEventArgs e)
    {
        if (!webCompanion.IsRunning || string.IsNullOrWhiteSpace(webCompanion.BaseUrl))
            return;
        try
        {
            Clipboard.SetText(webCompanion.BaseUrl);
            SetLiveStatus(LiveStateKind.Ready, $"Ссылка скопирована: {webCompanion.BaseUrl}");
        }
        catch (Exception ex)
        {
            SetLiveStatus(LiveStateKind.CaptureError, $"Не удалось скопировать ссылку: {ex.Message}");
        }
    }

    private void PublishWebCompanionState()
    {
        if (initializing || webCompanion is null || !webCompanion.IsRunning)
            return;

        string? resolvedAssets = recognizer.FindAssetsPath(settings.AssetsDir);
        bool useRussian = RussianPerksCheck.IsChecked == true;
        bool highlight = HighlightKeyPerksCheck.IsChecked == true;
        KillerEntry? killer = ShowKillerHintCheck.IsChecked == true
            ? killerCatalog.FindById(currentSnapshot.KillerId)
            : null;
        string? customImg = currentMap is not null
            ? mapCatalog.ResolveCustomMapImage(currentMap, settings.CustomMapsDir)
            : null;
        bool introBoost = liveCoordinator.IsIntroBoostActive(MapIntroBoostCheck.IsChecked == true);
        lastPublishedIntroBoost = introBoost;

        webCompanion.PublishState(
            snapshot: currentSnapshot,
            killer: killer,
            map: ShowMinimapToggle.IsChecked == true ? currentMap : null,
            customMapImagePath: customImg,
            mapAutoDetected: currentMapAutoDetected,
            mapRotationDegrees: SelectedMapRotation(),
            mapShowClockDial: MapShowClockCheck.IsChecked == true,
            introBoostActive: introBoost,
            russianNames: useRussian,
            highlightKeyPerks: highlight,
            playerLabelMode: SelectedPlayerLabelMode(),
            assetsDir: resolvedAssets,
            mapsDir: settings.CustomMapsDir,
            resolveIconPath: slot => recognizer.ResolveLocalIconPath(slot, resolvedAssets),
            translatePerkName: name => recognizer.TranslatePerkName(name, useRussian));
    }

    private void SetLiveStatus(LiveStateKind kind, string text)
    {
        LiveStateLabel.Text = kind switch
        {
            LiveStateKind.Demo => "ДЕМО",
            LiveStateKind.Waiting => "ОЖИДАНИЕ",
            LiveStateKind.Processing => "ОБРАБОТКА",
            LiveStateKind.Ready => "АКТУАЛЬНО",
            LiveStateKind.LowConfidence => "НИЗКАЯ УВЕРЕННОСТЬ",
            LiveStateKind.Stale => "УСТАРЕВШИЕ ДАННЫЕ",
            LiveStateKind.CaptureError => "ОШИБКА ЗАХВАТА",
            _ => "СТАТУС"
        };
        Color statusColor = kind switch
        {
            LiveStateKind.Ready => Color.FromRgb(127, 217, 168),
            LiveStateKind.LowConfidence => Color.FromRgb(242, 182, 90),
            LiveStateKind.Stale or LiveStateKind.CaptureError => Color.FromRgb(224, 122, 95),
            LiveStateKind.Waiting or LiveStateKind.Processing => Color.FromRgb(179, 175, 168),
            _ => Color.FromRgb(239, 195, 136)
        };
        SolidColorBrush brush = new(statusColor);
        brush.Freeze();
        LiveStateLabel.Foreground = brush;
        if (StatusDot is not null)
            StatusDot.Fill = brush;
        RecognitionStatus.Text = text;
    }

    private void ToggleWatchFolder(object sender, RoutedEventArgs e)
    {
        if (folderWatcher is not null)
        {
            StopWatchingFolder();
            return;
        }

        OpenFolderDialog picker = new()
        {
            Title = "Выберите папку скриншотов PNG для автоматического распознавания"
        };
        if (!string.IsNullOrWhiteSpace(settings.WatchFolder) && Directory.Exists(settings.WatchFolder))
            picker.InitialDirectory = settings.WatchFolder;

        if (picker.ShowDialog(this) != true)
            return;

        StartWatchingFolder(picker.FolderName);
    }

    private void StartWatchingFolder(string folderPath)
    {
        StopWatchingFolder();
        try
        {
            FileSystemWatcher watcher = new(folderPath, "*.png")
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite,
                EnableRaisingEvents = true
            };
            watcher.Created += OnNewScreenshotDetected;
            watcher.Renamed += (_, args) =>
            {
                if (string.Equals(Path.GetExtension(args.FullPath), ".png", StringComparison.OrdinalIgnoreCase))
                    OnNewScreenshotDetected(watcher, new FileSystemEventArgs(WatcherChangeTypes.Created, folderPath, args.Name));
            };

            folderWatcher = watcher;
            activeWatchFolder = folderPath;
            settings.WatchFolder = folderPath;
            SaveCurrentSettings();

            WatchFolderButton.Content = "Остановить наблюдение";
            WatchStatus.Text = $"Слежение за PNG: {folderPath}";
            WatchStatus.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Не удалось включить наблюдение за папкой: {ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void StopWatchingFolder()
    {
        if (folderWatcher is not null)
        {
            folderWatcher.EnableRaisingEvents = false;
            folderWatcher.Dispose();
            folderWatcher = null;
        }
        activeWatchFolder = null;
        WatchFolderButton.Content = "Следить за папкой PNG…";
        WatchStatus.Visibility = Visibility.Collapsed;
    }

    private void OnNewScreenshotDetected(object sender, FileSystemEventArgs e)
    {
        string path = e.FullPath;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(250);
            if (folderWatcher is null || !File.Exists(path))
                return;

            await RecognizeFileAsync(path, keepPreviousIfNotMatchDetails: true);
        });
    }

    private void SaveCurrentSettings()
    {
        if (initializing)
            return;

        settings.CardsLayout = Cards.IsChecked == true;
        settings.OverlayTheme = SelectedOverlayTheme();
        settings.IconSize = IconSizeSlider.Value;
        settings.FontSize = FontSizeSlider.Value < 6 ? 0 : FontSizeSlider.Value;
        settings.Scale = Scale.Value;
        settings.HudOpacity = HudOpacity.Value;
        settings.Position = position;
        settings.HideOverlayHeader = HideHeaderCheck.IsChecked == true;
        settings.ShowPerkSummary = ShowPerkSummaryCheck.IsChecked == true;
        settings.ShowKillerHint = ShowKillerHintCheck.IsChecked == true;
        settings.AutoAttachGame = AutoAttachGameCheck.IsChecked == true;
        settings.SoundOnUpdate = SoundOnUpdateCheck.IsChecked == true;
        settings.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
        if (AutoHideCombo.SelectedIndex >= 0 && AutoHideCombo.SelectedIndex < AutoHidePresets.Length)
            settings.AutoHideSeconds = AutoHidePresets[AutoHideCombo.SelectedIndex].Seconds;
        settings.HideOnFocusLoss = HideOnFocusLossCheck.IsChecked == true;
        settings.RussianPerkNames = RussianPerksCheck.IsChecked == true;
        settings.HighlightKeyPerks = HighlightKeyPerksCheck.IsChecked == true;
        settings.PlayerLabelMode = SelectedPlayerLabelMode();
        liveCoordinator.SetPlayerLabelMode(settings.PlayerLabelMode);
        settings.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        if (HotKeyCombo.SelectedIndex >= 0 && HotKeyCombo.SelectedIndex < GlobalHotKey.Presets.Length)
            settings.HotKey = GlobalHotKey.Presets[HotKeyCombo.SelectedIndex].Id;
        settings.ShowMinimap = ShowMinimapToggle.IsChecked == true;
        settings.SelectedMapId = currentMap?.Id;
        settings.MinimapSize = MapSizeSlider.Value;
        settings.MinimapOpacity = MapOpacitySlider.Value;
        settings.MinimapPosition = mapPosition;
        settings.MinimapRotation = SelectedMapRotation();
        settings.MinimapAutoOcr = MapAutoOcrCheck.IsChecked == true;
        liveCoordinator.SetMinimapAutoOcr(settings.MinimapAutoOcr);
        settings.MinimapIntroBoost = MapIntroBoostCheck.IsChecked == true;
        liveCoordinator.SetMinimapIntroBoost(settings.MinimapIntroBoost);
        settings.MinimapShowClock = MapShowClockCheck.IsChecked == true;
        settings.MinimapClearOnMatchEnd = MapClearOnEndCheck.IsChecked == true;
        settings.EnableWebCompanion = WebCompanionToggle.IsChecked == true;
        settings.WebCompanionLan = WebCompanionLanCheck.IsChecked == true;
        settingsDirty = true;
        settingsSaveTimer.Stop();
        settingsSaveTimer.Start();
    }

    private void FlushPendingSettings()
    {
        settingsSaveTimer.Stop();
        if (!settingsDirty)
            return;
        settingsDirty = false;
        SettingsStore.Save(settings);
    }
}
