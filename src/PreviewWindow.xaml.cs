using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace RavenHud;

public partial class PreviewWindow : Window
{
    private const int DefaultPosition = 7;
    private const double DefaultScale = 100;
    private const double DefaultIconSize = 36;
    private const double DefaultFontSize = 9;
    private const double DefaultOpacity = 88;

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
    private readonly MapOcrService mapOcr = new();
    private readonly PlayerOcrService playerOcr = new();
    private readonly WindowCaptureService capture = new();
    private readonly GlobalHotKey hotKey = new();
    private readonly DispatcherTimer liveTimer;
    private readonly UserSettings settings;

    private OverlayWindow? overlay;
    private MapOverlayWindow? mapOverlay;
    private WinForms.NotifyIcon? trayIcon;
    private FileSystemWatcher? folderWatcher;
    private CancellationTokenSource? recognitionCts;
    private CancellationTokenSource? catalogCts;
    private CancellationTokenSource? mapPackCts;
    private CancellationTokenSource? updateCts;
    private UpdateInfo? latestUpdateInfo;
    private TeamSnapshot currentSnapshot = TeamSnapshot.Demo;
    private MapEntry? currentMap;
    private bool currentMapAutoDetected;
    private int position = DefaultPosition;
    private int mapPosition = 2;
    private bool updatingMapCombo;
    private string? frameName;
    private string? framePath;
    private string? activeWatchFolder;
    private bool overlayHiddenByHotKey;
    private bool initializing = true;
    private int liveProcessing;
    private long lastLiveFrameTicks;
    private long lastAutoAttachProbeTicks;
    private long lastSnapshotUpdateTicks;
    private bool liveCaptureWasInterrupted;
    private bool startMinimized;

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
                    MapDragModeToggle.IsChecked = false;
                    UpdateMapPositionNote();
                    SaveCurrentSettings();
                    Refresh();
                }
            };
            mapPositionButtons[i] = mbtn;
            MapPositions.Children.Add(mbtn);
        }

        mapCatalog.EnsureLoaded(recognizer.FindRecognitionDir());
        ShowMinimapToggle.IsChecked = settings.ShowMinimap;
        MapSizeSlider.Value = Math.Clamp(settings.MinimapSize, MapSizeSlider.Minimum, MapSizeSlider.Maximum);
        MapOpacitySlider.Value = Math.Clamp(settings.MinimapOpacity, MapOpacitySlider.Minimum, MapOpacitySlider.Maximum);
        MapAutoOcrCheck.IsChecked = settings.MinimapAutoOcr;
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
        HideHeaderCheck.IsChecked = settings.HideOverlayHeader;
        MinimizeToTrayCheck.IsChecked = settings.MinimizeToTray;
        StartWithWindowsCheck.IsChecked = StartupRegistry.IsEnabled();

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

        capture.FrameCaptured += OnLiveFrameCaptured;
        capture.CaptureClosed += OnLiveCaptureClosed;
        capture.CaptureError += OnLiveCaptureError;
        hotKey.Pressed += OnHotKeyPressed;

        liveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        liveTimer.Tick += OnLiveTimerTick;

        SetupTrayIcon();
        VersionLabel.Text = UpdateService.CurrentVersionTag;
        UpdatePositionModeNote();
        RefreshAssetsReadinessUI();
        initializing = false;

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
            PopulateWindows();
            RefreshAssetsReadinessUI();
            Refresh();
            liveTimer.Start();
            bool handledCli = await HandleCommandLineArgsAsync();
            if (startMinimized && trayIcon is not null)
            {
                WindowState = WindowState.Minimized;
                trayIcon.Visible = true;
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
            StopWatchingFolder();
            capture.Dispose();
            hotKey.Dispose();
            recognitionCts?.Cancel();
            catalogCts?.Cancel();
            mapPackCts?.Cancel();
            updateCts?.Cancel();
            if (trayIcon is not null)
            {
                trayIcon.Visible = false;
                trayIcon.Dispose();
                trayIcon = null;
            }
            mapOverlay?.Close();
            overlay?.Close();
        };
        LocationChanged += PreviewChanged;
        SizeChanged += PreviewChanged;
        StateChanged += OnWindowStateChanged;
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(Refresh);
    }

    private void SetupTrayIcon()
    {
        WinForms.ContextMenuStrip menu = new();
        menu.Items.Add("Открыть RavenHUD", null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
        menu.Items.Add("Показать / скрыть оверлей", null, (_, _) => Dispatcher.Invoke(OnHotKeyPressed));
        menu.Items.Add("Очистить матч", null, (_, _) => Dispatcher.Invoke(() => ClearMatch(this, new RoutedEventArgs())));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => Dispatcher.Invoke(Close));

        System.Drawing.Icon? appIcon = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
                appIcon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
        }
        catch { }

        trayIcon = new WinForms.NotifyIcon
        {
            Text = "RavenHUD",
            Icon = appIcon ?? System.Drawing.SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = false
        };
        trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && MinimizeToTrayCheck.IsChecked == true && trayIcon is not null)
        {
            trayIcon.Visible = true;
            Hide();
        }
        Refresh();
    }

    private void RestoreFromTray()
    {
        if (trayIcon is not null)
            trayIcon.Visible = false;
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Refresh();
    }

    private async Task<bool> HandleCommandLineArgsAsync()
    {
        bool handled = false;
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--frame" && i + 1 < args.Length && File.Exists(args[i + 1]))
            {
                await LoadFrameAsync(args[i + 1], autoRecognize: true);
                handled = true;
            }
            else if (args[i] == "--wgc-self-test" && i + 1 < args.Length)
            {
                await RunWgcSelfTestAsync(args[i + 1]);
                handled = true;
            }
            else if (args[i] == "--bench-native" && i + 3 < args.Length)
            {
                await RunNativeBenchmarkAsync(args[i + 1], args[i + 2], args[i + 3]);
                handled = true;
            }
            else if (args[i] == "--update-self-test" && i + 1 < args.Length)
            {
                await RunUpdateSelfTestAsync(args[i + 1]);
                handled = true;
            }
            else if (args[i] == "--map-ocr-test" && i + 2 < args.Length)
            {
                await RunMapOcrTestAsync(args[i + 1], args[i + 2]);
                handled = true;
            }
            else if (args[i] == "--player-ocr-test" && i + 2 < args.Length)
            {
                await RunPlayerOcrTestAsync(args[i + 1], args[i + 2]);
                handled = true;
            }
            else if (args[i] == "--download-maps-test" && i + 1 < args.Length)
            {
                await RunDownloadMapsTestAsync(args[i + 1]);
                handled = true;
            }
            else if (args[i] == "--minimized")
            {
                startMinimized = true;
            }
        }
        return handled;
    }

    private async Task RunPlayerOcrTestAsync(string imagePath, string reportPath)
    {
        List<string> lines = [];
        try
        {
            lines.Add($"playerOcrAvailable={playerOcr.IsAvailable} file={Path.GetFileName(imagePath)}");
            RecognitionOutcome outcome = await Task.Run(() => recognizer.RecognizeFile(imagePath, settings.AssetsDir));
            lines.Add($"matchDetails={outcome.MatchDetails} elapsedMs={outcome.ElapsedMs} anchors={outcome.NormalizedFrame?.RowAnchors.Length ?? 0}");
            if (outcome.Snapshot is not null && outcome.NormalizedFrame is not null)
            {
                TeamSnapshot enriched = await EnrichSnapshotWithPlayersAsync(outcome.Snapshot, outcome.NormalizedFrame);
                foreach (PlayerRow row in enriched.Rows)
                    lines.Add($"R{row.RowNumber}: char=\"{row.CharacterName ?? ""}\" player=\"{row.PlayerName ?? ""}\"");
            }
        }
        catch (Exception ex)
        {
            lines.Add($"ERROR: {ex}");
        }
        File.WriteAllLines(reportPath, lines, Encoding.UTF8);
        Close();
    }

    private async Task<TeamSnapshot> EnrichSnapshotWithPlayersAsync(TeamSnapshot snapshot, NormalizedFrameData? frame)
    {
        if (!playerOcr.IsAvailable || frame is null || frame.RowAnchors.Length == 0 || snapshot.Rows.Length == 0)
            return snapshot;

        try
        {
            Dictionary<int, PlayerIdentity> identities = await playerOcr.ReadPlayersFromBgraAsync(
                frame.Bgra, frame.Width, frame.Height, frame.RowAnchors);
            if (identities.Count == 0)
                return snapshot;

            PlayerRow[] updatedRows = snapshot.Rows.Select(r =>
            {
                if (identities.TryGetValue(r.RowNumber, out PlayerIdentity id))
                    return r with { CharacterName = id.CharacterName, PlayerName = id.PlayerName };
                return r;
            }).ToArray();

            return snapshot with { Rows = updatedRows };
        }
        catch
        {
            return snapshot;
        }
    }

    private async Task RunMapOcrTestAsync(string imagePath, string reportPath)
    {
        List<string> lines = [];
        try
        {
            lines.Add($"ocrAvailable={mapOcr.IsAvailable} catalogCount={mapCatalog.Maps.Count}");
            string raw = await mapOcr.ReadMapStripFromFileAsync(imagePath);
            MapEntry? matched = mapCatalog.MatchFromOcrText(raw);
            lines.Add($"file={Path.GetFileName(imagePath)}");
            lines.Add($"ocrText={raw.Replace('\r', ' ').Replace('\n', ' ')}");
            lines.Add($"matchedId={matched?.Id ?? "NONE"} matchedEn={matched?.NameEn ?? "NONE"} matchedRu={matched?.NameRu ?? "NONE"}");
        }
        catch (Exception ex)
        {
            lines.Add($"ERROR: {ex}");
        }
        File.WriteAllLines(reportPath, lines, Encoding.UTF8);
        Close();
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

    private void MapSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (initializing)
            return;
        PopulateMapCombo(MapSearchBox.Text);
        if (MapCombo.SelectedItem is MapEntry selected && selected != currentMap)
        {
            currentMap = selected;
            currentMapAutoDetected = false;
            UpdateMapPackStatus();
            SaveCurrentSettings();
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
            currentMapAutoDetected = false;
            UpdateMapPackStatus();
            SaveCurrentSettings();
            Refresh();
        }
    }

    private void MapSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (initializing)
            return;
        SaveCurrentSettings();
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
        settings.MinimapUseCustomPos = true;
        settings.MinimapCustomX = physicalTopLeft.X;
        settings.MinimapCustomY = physicalTopLeft.Y;
        UpdateMapPositionNote();
        SaveCurrentSettings();
    }

    private void UpdateMapPositionNote()
    {
        if (MapPositionNote is null)
            return;
        if (MapDragModeToggle.IsChecked == true)
            MapPositionNote.Text = "Тяни карту ЛКМ, потом выключи режим";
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

    private async Task RunDownloadMapsTestAsync(string reportPath)
    {
        List<string> lines = [];
        try
        {
            string dir = MapCatalog.ResolveMapsDirectory(settings.CustomMapsDir);
            (int dl, int ex, int total) = await MapPackDownloader.EnsureHens333MapsAsync(dir, null, CancellationToken.None);
            int matched = 0;
            List<string> missing = [];
            foreach (MapEntry map in mapCatalog.Maps)
            {
                string? img = mapCatalog.ResolveCustomMapImage(map, dir);
                if (img is not null) matched++;
                else missing.Add(map.Id);
            }
            lines.Add($"dir={dir}");
            lines.Add($"downloaded={dl} existing={ex} total={total}");
            lines.Add($"catalogMaps={mapCatalog.Maps.Count} matchedImages={matched} missing={string.Join(",", missing)}");
        }
        catch (Exception ex)
        {
            lines.Add($"ERROR: {ex}");
        }
        File.WriteAllLines(reportPath, lines, Encoding.UTF8);
        Close();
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
        mapPackCts?.Cancel();
        mapPackCts = new CancellationTokenSource();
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
            (int downloaded, int existing, int total) = await MapPackDownloader.EnsureHens333MapsAsync(
                dir, progress, mapPackCts.Token);
            mapOverlay?.ClearImageCache();
            UpdateMapPackStatus();
            Refresh();
            if (!isAutoStartup)
                SetLiveStatus(LiveStateKind.Ready, $"Карты загружены: {total} шт. (скачано {downloaded}, было {existing}).");
        }
        catch (OperationCanceledException)
        {
            UpdateMapPackStatus();
        }
        catch (Exception ex)
        {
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
            DragMode: MapDragModeToggle.IsChecked == true && ScreenOverlayToggle.IsChecked == true);
    }

    private void ApplyDetectedMap(MapEntry detected)
    {
        currentMap = detected;
        currentMapAutoDetected = true;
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
        settings.UseCustomPosition = true;
        settings.CustomPosX = physicalTopLeft.X;
        settings.CustomPosY = physicalTopLeft.Y;
        UpdatePositionModeNote();
        SaveCurrentSettings();
    }

    private void UpdatePositionModeNote()
    {
        if (PositionModeNote is null)
            return;

        if (DragModeToggle.IsChecked == true)
            PositionModeNote.Text = "Тяни оверлей ЛКМ, потом выключи режим";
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
        PlayerLabelMode: SelectedPlayerLabelMode());

    private async Task RunUpdateSelfTestAsync(string reportPath)
    {
        List<string> lines = [];
        try
        {
            lines.Add($"currentVersion={UpdateService.CurrentVersionTag}");
            (bool okCur, UpdateInfo? curInfo, string errCur) = await UpdateService.CheckForUpdateAsync();
            lines.Add($"liveCheckOk={okCur} tag={curInfo?.TagName} isNewerForCurrent={curInfo?.IsNewer} shaPresent={!string.IsNullOrWhiteSpace(curInfo?.ExpectedSha256)} notesLen={curInfo?.Changelog.Length ?? 0} err={errCur}");

            (bool okOld, UpdateInfo? oldInfo, string errOld) = await UpdateService.CheckForUpdateAsync(new Version(0, 9, 0));
            lines.Add($"oldVersionCheckOk={okOld} tag={oldInfo?.TagName} isNewerFor090={oldInfo?.IsNewer} assetSize={oldInfo?.AssetSize} err={errOld}");

            if (okOld && oldInfo is not null && !string.IsNullOrWhiteSpace(oldInfo.DownloadUrl))
            {
                string sandboxDir = Path.Combine(Path.GetTempPath(), $"RavenHud-update-sandbox-{Guid.NewGuid():N}");
                Directory.CreateDirectory(sandboxDir);
                File.WriteAllText(Path.Combine(sandboxDir, "RavenHud.exe"), "old-placeholder");
                try
                {
                    (bool stageOk, string stageErr) = await UpdateService.DownloadAndStageUpdateAsync(
                        oldInfo,
                        sandboxDir,
                        Path.Combine(sandboxDir, "RavenHud.exe"),
                        waitPid: 0,
                        launchScript: false,
                        progress: null);
                    long replacedSize = File.Exists(Path.Combine(sandboxDir, "RavenHud.exe"))
                        ? new FileInfo(Path.Combine(sandboxDir, "RavenHud.exe")).Length
                        : 0;
                    bool hasRuJson = File.Exists(Path.Combine(sandboxDir, "recognition", "perk-names-ru.json"));
                    lines.Add($"sandboxSwapOk={stageOk} replacedExeBytes={replacedSize} hasRuJson={hasRuJson} err={stageErr}");
                }
                finally
                {
                    try { Directory.Delete(sandboxDir, recursive: true); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            lines.Add($"ERROR: {ex}");
        }

        File.WriteAllLines(reportPath, lines, Encoding.UTF8);
        Close();
    }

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
        updateCts?.Cancel();
        updateCts = new CancellationTokenSource();
        CancellationToken ct = updateCts.Token;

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

    private async Task RunNativeBenchmarkAsync(string dirPath, string labelsPath, string reportPath)
    {
        List<string> lines = [];
        try
        {
            (bool ok, string msg) = await Task.Run(() => recognizer.EnsureLoaded(settings.AssetsDir));
            lines.Add($"loaded={ok} msg={msg}");
            if (!ok)
            {
                File.WriteAllLines(reportPath, lines, Encoding.UTF8);
                Close();
                return;
            }

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(labelsPath, Encoding.UTF8));
            int pos = 0, neg = 0, fp = 0, fn = 0, expectedRows = 0, missedRows = 0;
            int known = 0, named = 0, correct = 0, aliasTotal = 0, aliasOk = 0;
            long totalMs = 0;
            int frameCount = 0;

            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                string file = item.GetProperty("file").GetString()!;
                bool expectMd = item.GetProperty("matchDetails").GetBoolean();
                string full = Path.Combine(dirPath, file);
                RecognitionOutcome res = await Task.Run(() => recognizer.RecognizeFile(full, settings.AssetsDir));
                totalMs += res.ElapsedMs;
                frameCount++;

                if (expectMd) pos++; else neg++;
                if (res.MatchDetails && !expectMd) { fp++; lines.Add($"FP: {file}"); }
                if (!res.MatchDetails && expectMd) { fn++; lines.Add($"FN: {file}"); }
                if (!expectMd) continue;

                JsonElement truthRows = item.GetProperty("rows");
                Dictionary<int, PerkSlot[]> actualRows = res.Snapshot?.Rows.ToDictionary(r => r.RowNumber, r => r.Slots) ?? [];

                foreach (JsonProperty rp in truthRows.EnumerateObject())
                {
                    int rowNum = int.Parse(rp.Name);
                    expectedRows++;
                    if (!actualRows.TryGetValue(rowNum, out PerkSlot[]? actualSlots))
                    {
                        missedRows++;
                        actualSlots = Enumerable.Repeat(new PerkSlot(PerkSlotState.Unknown, null, [], null, 0), 4).ToArray();
                    }
                    int sIdx = 0;
                    foreach (JsonElement truthSlot in rp.Value.EnumerateArray())
                    {
                        PerkSlot actual = actualSlots[sIdx++];
                        if (truthSlot.ValueKind == JsonValueKind.Array)
                        {
                            known++;
                            aliasTotal++;
                            HashSet<string> expectedSet = truthSlot.EnumerateArray().Select(x => x.GetString() ?? "").ToHashSet();
                            if (actual.CandidateNames.Length > 0 && expectedSet.SetEquals(actual.CandidateNames))
                                aliasOk++;
                        }
                        else if (truthSlot.ValueKind == JsonValueKind.String)
                        {
                            string truth = truthSlot.GetString()!;
                            if (truth.Length > 0)
                            {
                                known++;
                                if (actual.State == PerkSlotState.Perk && !string.IsNullOrWhiteSpace(actual.Name))
                                {
                                    named++;
                                    if (string.Equals(actual.Name, truth, StringComparison.Ordinal))
                                        correct++;
                                    else
                                        lines.Add($"WRONG: {file} R{rowNum}S{sIdx} truth={truth} pred={actual.Name} sc={actual.Score}");
                                }
                            }
                        }
                    }
                }
            }

            double acc = named > 0 ? (double)correct / named * 100 : 0;
            double cov = known > 0 ? (double)named / known * 100 : 0;
            double avgMs = frameCount > 0 ? (double)totalMs / frameCount : 0;
            lines.Add($"SUMMARY pos={pos} neg={neg} fp={fp} fn={fn} rows={expectedRows - missedRows}/{expectedRows} acc={correct}/{named} ({acc:F2}%) cov={named}/{known} ({cov:F2}%) alias={aliasOk}/{aliasTotal} avgMs={avgMs:F1}");
        }
        catch (Exception ex)
        {
            lines.Add($"ERROR: {ex}");
        }
        finally
        {
            File.WriteAllLines(reportPath, lines, Encoding.UTF8);
            Close();
        }
    }

    private async Task RunWgcSelfTestAsync(string reportPath)
    {
        List<string> log = [];
        try
        {
            string currentHk = GlobalHotKey.Presets[Math.Max(0, HotKeyCombo.SelectedIndex)].Id;
            using GlobalHotKey conflictProbe = new();
            conflictProbe.Attach(this);
            (bool conflictOk, string conflictMsg) = conflictProbe.Register(currentHk);
            log.Add($"hotkey_conflict_detected={!conflictOk} msg={conflictMsg}");
            ApplySelectedHotKey();

            double prevScale = Scale.Value;
            Scale.Value = 95;
            UserSettings reloaded = SettingsStore.Load();
            log.Add($"settings_saved_scale={reloaded.Scale:0} hotkey={reloaded.HotKey}");
            Scale.Value = prevScale;

            string[] sequence =
            [
                @"C:\Users\georg\AppData\Local\Temp\RavenHud-holdout-yt-1440p\m01-players.png",
                @"C:\Users\georg\AppData\Local\Temp\RavenHud-holdout-yt-1440p\m01-hud.png",
                @"C:\Users\georg\AppData\Local\Temp\RavenHud-holdout-yt-1440p\m02-players.png",
                @"C:\Users\georg\AppData\Local\Temp\RavenHud-holdout-yt-1440p\s01-loading.png",
                @"C:\Users\georg\AppData\Local\Temp\RavenHud-holdout-yt-1440p\m03-players.png",
                @"C:\Users\georg\AppData\Local\Temp\RavenHud-holdout-yt-1440p\s02-score.png"
            ];

            Image stageImage = new() { Stretch = Stretch.Fill };
            Window stage = new()
            {
                Title = "RavenHUD WGC Stage",
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                Left = 0,
                Top = 0,
                Width = SystemParameters.PrimaryScreenWidth,
                Height = SystemParameters.PrimaryScreenHeight,
                Background = Brushes.Black,
                ShowInTaskbar = false,
                Content = stageImage
            };

            void ShowStageFile(string p)
            {
                BitmapImage bmp = new();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(p, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                stageImage.Source = bmp;
            }

            ShowStageFile(sequence[1]);
            stage.Show();
            await Task.Delay(300);

            nint stageHwnd = new WindowInteropHelper(stage).Handle;
            await Task.Run(() => recognizer.EnsureLoaded(settings.AssetsDir));
            StartCaptureOnHandle(stageHwnd, stage.Title, enableScreenOverlay: false);
            await Task.Delay(400);

            string[] labels = ["match1_players", "match1_hud_kept", "match2_players_updated", "loading_reset", "match3_players", "scoreboard_reset"];
            for (int step = 0; step < sequence.Length; step++)
            {
                ShowStageFile(sequence[step]);
                await Task.Delay(700);
                int named = currentSnapshot.Rows.Sum(r => r.Slots.Count(s => s.State == PerkSlotState.Perk));
                log.Add($"step={labels[step]} state={currentSnapshot.StateKind} rows={currentSnapshot.Rows.Length} named={named} status={currentSnapshot.SummaryText}");
            }

            stage.Close();
            await Task.Delay(500);
            log.Add($"after_close state={currentSnapshot.StateKind} rows={currentSnapshot.Rows.Length} capturing={capture.IsCapturing}");
        }
        catch (Exception ex)
        {
            log.Add($"ERROR: {ex}");
        }
        finally
        {
            StopWindowCapture();
            File.WriteAllLines(reportPath, log, Encoding.UTF8);
            Close();
        }
    }

    private void PreviewChanged(object sender, RoutedEventArgs e)
    {
        SaveCurrentSettings();
        Refresh();
    }

    private void PreviewChanged(object? sender, EventArgs e) => Refresh();

    private void SettingsToggleChanged(object sender, RoutedEventArgs e)
    {
        SaveCurrentSettings();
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
        if (mapOverlay is not null)
            mapOverlay.Owner = screenMode ? null : this;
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
        catalogCts?.Cancel();
        catalogCts = new CancellationTokenSource();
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
                recDir, assetsDir, progress, catalogCts.Token);
            settings.AssetsDir = assetsDir;
            SaveCurrentSettings();
            recognizer.Invalidate();
            bool hasRef = File.Exists(Path.Combine(assetsDir, "match-details.png"));
            string hint = hasRef
                ? $"Каталог готов: {total} значков (скачано {downloaded}, проверено {verified})."
                : $"Каталог загружен ({total} значков). Осталось указать один эталон Match Details.";
            SetLiveStatus(LiveStateKind.Ready, hint);
            RefreshAssetsReadinessUI();
        }
        catch (OperationCanceledException)
        {
            SetLiveStatus(LiveStateKind.Waiting, "Загрузка каталога отменена.");
        }
        catch (Exception ex)
        {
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
            SaveCurrentSettings();
            recognizer.Invalidate();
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

    private void StartCaptureOnHandle(nint hwnd, string title, bool enableScreenOverlay = true)
    {
        try
        {
            capture.Start(hwnd);
            lastLiveFrameTicks = Environment.TickCount64;
            liveCaptureWasInterrupted = false;
            CaptureToggleButton.Content = "Остановить захват";
            if (enableScreenOverlay && ScreenOverlayToggle.IsChecked != true)
                ScreenOverlayToggle.IsChecked = true;
            ApplySnapshot(TeamSnapshot.Waiting($"Ожидание Match Details в «{title}»…"), LiveStateKind.Waiting);
            _ = Task.Run(() => recognizer.EnsureLoaded(settings.AssetsDir));
        }
        catch (Exception ex)
        {
            SetLiveStatus(LiveStateKind.CaptureError, $"Ошибка захвата: {ex.Message}");
        }
    }

    private void StopWindowCapture()
    {
        capture.Stop();
        CaptureToggleButton.Content = "Начать захват окна";
        if (!currentSnapshot.IsDemo && currentSnapshot.Rows.Length == 0)
            SetLiveStatus(LiveStateKind.Waiting, "Захват остановлен.");
        Refresh();
    }

    private void OnLiveCaptureClosed()
    {
        Dispatcher.InvokeAsync(() =>
        {
            CaptureToggleButton.Content = "Начать захват окна";
            ApplySnapshot(TeamSnapshot.Waiting("Очищено: отслеживаемое окно закрыто."), LiveStateKind.Waiting);
        });
    }

    private void OnLiveCaptureError(string error)
    {
        Dispatcher.InvokeAsync(() => SetLiveStatus(LiveStateKind.CaptureError, $"Ошибка захвата: {error}"));
    }

    private void OnLiveFrameCaptured(byte[] bgra, int width, int height)
    {
        Volatile.Write(ref lastLiveFrameTicks, Environment.TickCount64);
        if (Interlocked.CompareExchange(ref liveProcessing, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                bool resumedAfterBreak = liveCaptureWasInterrupted;
                liveCaptureWasInterrupted = false;
                RecognitionOutcome outcome = recognizer.RecognizeBgra(bgra, width, height, settings.AssetsDir, "WGC");
                TeamSnapshot? enrichedSnapshot = outcome.Snapshot;
                if (enrichedSnapshot is not null && outcome.NormalizedFrame is not null && playerOcr.IsAvailable)
                    enrichedSnapshot = await EnrichSnapshotWithPlayersAsync(enrichedSnapshot, outcome.NormalizedFrame);
                MapEntry? detectedMap = null;
                if (outcome.MatchDetails && mapOcr.IsAvailable && settings.MinimapAutoOcr)
                {
                    string ocrText = await mapOcr.ReadMapStripFromBgraAsync(bgra, width, height);
                    detectedMap = mapCatalog.MatchFromOcrText(ocrText);
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    if (!capture.IsCapturing)
                        return;

                    if (!outcome.Success)
                    {
                        SetLiveStatus(LiveStateKind.CaptureError, outcome.StatusText);
                        return;
                    }

                    if (detectedMap is not null && detectedMap != currentMap)
                        ApplyDetectedMap(detectedMap);

                    if (enrichedSnapshot is not null)
                    {
                        TeamSnapshot merged = MergeWithPreviousMatchSnapshot(currentSnapshot, enrichedSnapshot);
                        bool isNewData = !SnapshotsHaveSameContent(currentSnapshot, merged);
                        if (isNewData || currentSnapshot.StateKind != merged.StateKind)
                        {
                            ApplySnapshot(merged, merged.StateKind);
                            if (isNewData && SoundOnUpdateCheck.IsChecked == true)
                                SoftChime.Play();
                        }
                    }
                    else if (outcome.Screen == ScreenKind.Loading)
                    {
                        if (MapClearOnEndCheck.IsChecked == true)
                        {
                            currentMap = null;
                            currentMapAutoDetected = false;
                        }
                        if (!currentSnapshot.IsDemo && currentSnapshot.Rows.Length > 0)
                            ApplySnapshot(TeamSnapshot.Waiting("Очищено: обнаружен экран загрузки."), LiveStateKind.Waiting);
                        else
                            SetLiveStatus(LiveStateKind.Waiting, "Экран загрузки · ожидание матча…");
                    }
                    else if (outcome.Screen == ScreenKind.LobbyOrSummary)
                    {
                        if (MapClearOnEndCheck.IsChecked == true)
                        {
                            currentMap = null;
                            currentMapAutoDetected = false;
                        }
                        if (!currentSnapshot.IsDemo && currentSnapshot.Rows.Length > 0)
                            ApplySnapshot(TeamSnapshot.Waiting("Очищено: обнаружено лобби или итоговый экран."), LiveStateKind.Waiting);
                        else
                            SetLiveStatus(LiveStateKind.Waiting, "Лобби / итоги · ожидание матча…");
                    }
                    else if (resumedAfterBreak && !currentSnapshot.IsDemo && currentSnapshot.Rows.Length > 0)
                    {
                        ApplySnapshot(TeamSnapshot.Waiting("Очищено после прерывания захвата."), LiveStateKind.Waiting);
                    }
                });
            }
            finally
            {
                Interlocked.Exchange(ref liveProcessing, 0);
            }
        });
    }

    private void OnLiveTimerTick(object? sender, EventArgs e)
    {
        if (capture.IsCapturing)
        {
            nint target = capture.TargetHandle;
            if (!WindowCaptureService.IsWindowAlive(target))
            {
                capture.Stop();
                CaptureToggleButton.Content = "Начать захват окна";
                ApplySnapshot(TeamSnapshot.Waiting("Очищено: окно закрыто."), LiveStateKind.Waiting);
                return;
            }

            long silenceMs = Environment.TickCount64 - Volatile.Read(ref lastLiveFrameTicks);
            if (silenceMs > 5000 && !liveCaptureWasInterrupted)
            {
                liveCaptureWasInterrupted = true;
                if (!currentSnapshot.IsDemo && currentSnapshot.Rows.Length > 0)
                    ApplySnapshot(currentSnapshot.AsStale("Устаревшие данные: прерывание захвата окна."), LiveStateKind.Stale);
                else
                    SetLiveStatus(LiveStateKind.Stale, "Прерывание захвата: нет новых кадров > 5 с.");
            }
        }
        else if (AutoAttachGameCheck.IsChecked == true && !initializing)
        {
            long now = Environment.TickCount64;
            if (lastAutoAttachProbeTicks == 0 || now - lastAutoAttachProbeTicks > 2500)
            {
                lastAutoAttachProbeTicks = now;
                nint myHwnd = new WindowInteropHelper(this).Handle;
                List<WindowTarget> windows = WindowCaptureService.EnumerateVisibleWindows(myHwnd);
                WindowTarget? dbd = WindowCaptureService.FindDeadByDaylightWindow(windows);
                if (dbd is not null)
                {
                    TargetWindowCombo.ItemsSource = windows;
                    TargetWindowCombo.SelectedItem = dbd;
                    StartCaptureOnHandle(dbd.Handle, dbd.Title);
                }
            }
        }

        if (ScreenOverlayToggle.IsChecked == true || capture.IsCapturing)
            Refresh();
    }

    private void Refresh()
    {
        if (overlay is null)
            return;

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
        {
            double fit = Math.Min(bounds.Width / image.Width, bounds.Height / image.Height);
            double width = image.Width * fit;
            double height = image.Height * fit;
            bounds = new Rect((bounds.Width - width) / 2, (bounds.Height - height) / 2, width, height);
        }

        if (bounds.Width < 2 || bounds.Height < 2)
        {
            overlay.Hide();
            mapOverlay?.Hide();
            return;
        }

        double margin = Math.Min(20, Math.Min(bounds.Width, bounds.Height) * .07);
        Size available = new(bounds.Width - 2 * margin, bounds.Height - 2 * margin);
        Size panel = overlay.UpdatePanel(CurrentOverlayStyle(), available);
        Point origin = new(
            bounds.X + margin + (available.Width - panel.Width) * (position % 3) / 2,
            bounds.Y + margin + (available.Height - panel.Height) * (position / 3) / 2);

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
        double previewCap = Math.Max(150, Math.Min(available.Width * 0.48, available.Height * 0.72));
        MapOverlayOptions clampedOpts = mapOpts with { Size = Math.Min(mapOpts.Size, previewCap) };
        Size mapPanel = mapOverlay.UpdateMap(clampedOpts);

        Point mapOrigin = new(
            bounds.X + margin + Math.Max(0, available.Width - mapPanel.Width) * (mapPosition % 3) / 2,
            bounds.Y + margin + Math.Max(0, available.Height - mapPanel.Height) * (mapPosition / 3) / 2);

        if (!mapOverlay.IsVisible)
            mapOverlay.Show();
        mapOverlay.MoveTo(Scene.PointToScreen(mapOrigin), topmost: false);
    }

    private static TeamSnapshot MergeWithPreviousMatchSnapshot(TeamSnapshot current, TeamSnapshot incoming)
    {
        if (current.IsDemo || current.Rows.Length == 0 || incoming.Rows.Length == 0)
            return incoming;

        Dictionary<int, PlayerRow> curByRow = current.Rows.ToDictionary(r => r.RowNumber);
        Dictionary<int, PlayerRow> incByRow = incoming.Rows.ToDictionary(r => r.RowNumber);

        // Detect if incoming is a genuinely different match (2+ confident slots disagree)
        int disagreements = 0;
        foreach ((int rowNum, PlayerRow incRow) in incByRow)
        {
            if (!curByRow.TryGetValue(rowNum, out PlayerRow? curRow))
                continue;
            int count = Math.Min(curRow.Slots.Length, incRow.Slots.Length);
            for (int s = 0; s < count; s++)
            {
                PerkSlot cs = curRow.Slots[s];
                PerkSlot ins = incRow.Slots[s];
                if (IsConfidentSlot(cs) && IsConfidentSlot(ins) && !SameSlotIdentity(cs, ins))
                    disagreements++;
            }
        }
        if (disagreements >= 2)
            return incoming;

        // Same match: merge slot-by-slot and name-by-name so hover tooltips in Tab never erase known perks/names
        int[] allRowNums = curByRow.Keys.Union(incByRow.Keys).OrderBy(n => n).ToArray();
        List<PlayerRow> mergedRows = [];
        int namedCount = 0;
        int candidateCount = 0;
        int emptyCount = 0;
        int totalSlots = 0;

        foreach (int rowNum in allRowNums)
        {
            bool hasCur = curByRow.TryGetValue(rowNum, out PlayerRow? curRow);
            bool hasInc = incByRow.TryGetValue(rowNum, out PlayerRow? incRow);

            if (hasCur && !hasInc)
            {
                mergedRows.Add(curRow!);
                CountSlots(curRow!.Slots, ref namedCount, ref candidateCount, ref emptyCount, ref totalSlots);
                continue;
            }
            if (!hasCur && hasInc)
            {
                mergedRows.Add(incRow!);
                CountSlots(incRow!.Slots, ref namedCount, ref candidateCount, ref emptyCount, ref totalSlots);
                continue;
            }

            int slotLen = Math.Max(curRow!.Slots.Length, incRow!.Slots.Length);
            PerkSlot[] mergedSlots = new PerkSlot[slotLen];
            int incKnown = incRow.Slots.Count(IsConfidentSlot);
            int curKnown = curRow.Slots.Count(IsConfidentSlot);
            bool rowLooksOccluded = incKnown < curKnown;

            for (int s = 0; s < slotLen; s++)
            {
                PerkSlot? cs = s < curRow.Slots.Length ? curRow.Slots[s] : null;
                PerkSlot? ins = s < incRow.Slots.Length ? incRow.Slots[s] : null;
                if (cs is null) mergedSlots[s] = ins!;
                else if (ins is null) mergedSlots[s] = cs;
                else if (ins.State == PerkSlotState.Unknown && cs.State != PerkSlotState.Unknown)
                    mergedSlots[s] = cs;
                else if (IsConfidentSlot(ins) && (!IsConfidentSlot(cs) || ins.Score >= cs.Score - 0.02))
                    mergedSlots[s] = ins;
                else
                    mergedSlots[s] = cs;
            }

            string? charName = PickBetterName(curRow.CharacterName, incRow.CharacterName, rowLooksOccluded);
            string? playerName = PickBetterName(curRow.PlayerName, incRow.PlayerName, rowLooksOccluded);
            PlayerRow mergedRow = new(rowNum, curRow.Inferred && incRow.Inferred, mergedSlots, charName, playerName);
            mergedRows.Add(mergedRow);
            CountSlots(mergedSlots, ref namedCount, ref candidateCount, ref emptyCount, ref totalSlots);
        }

        int resolved = namedCount + candidateCount + emptyCount;
        bool lowConf = resolved < (int)Math.Ceiling(totalSlots * 0.75);
        LiveStateKind stateKind = lowConf ? LiveStateKind.LowConfidence : LiveStateKind.Ready;
        DateTime ts = incoming.UpdatedAt ?? DateTime.Now;
        string details = $"{namedCount}/{totalSlots} перков";
        if (candidateCount > 0) details += $" · {candidateCount} общ.";
        if (emptyCount > 0) details += $" · {emptyCount} пуст.";
        string badge = lowConf
            ? $"НИЗК. УВЕР. · {namedCount}/{totalSlots} · {ts:HH:mm:ss}"
            : $"{namedCount}/{totalSlots} · {ts:HH:mm:ss}";
        string status = lowConf
            ? $"Низкая уверенность ({details})"
            : $"Обновлено {ts:HH:mm:ss} · {details}";

        return new TeamSnapshot(false, stateKind, badge, status, mergedRows.ToArray(), ts);
    }

    private static bool IsConfidentSlot(PerkSlot s) => s.State is PerkSlotState.Perk or PerkSlotState.Candidate;

    private static bool SameSlotIdentity(PerkSlot a, PerkSlot b)
    {
        if (a.State != b.State) return false;
        if (a.State == PerkSlotState.Perk)
            return string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        if (a.State == PerkSlotState.Candidate)
            return string.Equals(a.TemplateId, b.TemplateId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.CanonicalAlias, b.CanonicalAlias, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    private static string? PickBetterName(string? existing, string? incoming, bool rowLooksOccluded)
    {
        if (string.IsNullOrWhiteSpace(existing))
            return string.IsNullOrWhiteSpace(incoming) ? null : incoming;
        if (string.IsNullOrWhiteSpace(incoming))
            return existing;
        if (rowLooksOccluded)
            return existing;
        return incoming.Length >= existing.Length ? incoming : existing;
    }

    private static void CountSlots(PerkSlot[] slots, ref int named, ref int cand, ref int empty, ref int total)
    {
        foreach (PerkSlot s in slots)
        {
            total++;
            if (s.State == PerkSlotState.Perk || s.IsSamePerkAlias) named++;
            else if (s.State == PerkSlotState.Candidate) cand++;
            else if (s.State == PerkSlotState.Empty) empty++;
        }
    }

    private static bool SnapshotsHaveSameContent(TeamSnapshot a, TeamSnapshot b)
    {
        if (a.IsDemo != b.IsDemo || a.Rows.Length != b.Rows.Length)
            return false;
        for (int i = 0; i < a.Rows.Length; i++)
        {
            PlayerRow ra = a.Rows[i];
            PlayerRow rb = b.Rows[i];
            if (ra.RowNumber != rb.RowNumber
                || !string.Equals(ra.CharacterName, rb.CharacterName, StringComparison.Ordinal)
                || !string.Equals(ra.PlayerName, rb.PlayerName, StringComparison.Ordinal)
                || ra.Slots.Length != rb.Slots.Length)
                return false;
            for (int s = 0; s < ra.Slots.Length; s++)
            {
                if (ra.Slots[s].State != rb.Slots[s].State
                    || !string.Equals(ra.Slots[s].Name, rb.Slots[s].Name, StringComparison.Ordinal))
                    return false;
            }
        }
        return true;
    }

    private void PositionOverlayOnScreenOrTargetWindow()
    {
        if (overlay is null)
            return;

        int autoHideSec = AutoHideCombo.SelectedIndex >= 0 && AutoHideCombo.SelectedIndex < AutoHidePresets.Length
            ? AutoHidePresets[AutoHideCombo.SelectedIndex].Seconds
            : 0;
        bool autoHidePerks = autoHideSec > 0
            && DragModeToggle.IsChecked != true
            && !currentSnapshot.IsDemo
            && lastSnapshotUpdateTicks > 0
            && Environment.TickCount64 - lastSnapshotUpdateTicks > autoHideSec * 1000L;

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

        double dipWidth = physicalBounds.Width / targetScaleX;
        double dipHeight = physicalBounds.Height / targetScaleY;
        double margin = 24;
        Size available = new(Math.Max(100, dipWidth - 2 * margin), Math.Max(100, dipHeight - 2 * margin));

        if (autoHidePerks)
        {
            overlay.Hide();
        }
        else if (!overlay.IsDragging)
        {
            Size panel = overlay.UpdatePanel(CurrentOverlayStyle(), available);
            double panelPhysW = panel.Width * targetScaleX;
            double panelPhysH = panel.Height * targetScaleY;

            Point physical;
            bool customInBounds = settings.UseCustomPosition
                && settings.CustomPosX >= physicalBounds.Left - 80
                && settings.CustomPosX < physicalBounds.Right - 40
                && settings.CustomPosY >= physicalBounds.Top - 40
                && settings.CustomPosY < physicalBounds.Bottom - 40;
            if (customInBounds)
            {
                double clampedX = Math.Clamp(settings.CustomPosX, physicalBounds.Left, Math.Max(physicalBounds.Left, physicalBounds.Right - panelPhysW));
                double clampedY = Math.Clamp(settings.CustomPosY, physicalBounds.Top, Math.Max(physicalBounds.Top, physicalBounds.Bottom - panelPhysH));
                physical = new Point(clampedX, clampedY);
            }
            else
            {
                double dipX = margin + Math.Max(0, available.Width - panel.Width) * (position % 3) / 2;
                double dipY = margin + Math.Max(0, available.Height - panel.Height) * (position / 3) / 2;
                physical = new Point(physicalBounds.Left + dipX * targetScaleX, physicalBounds.Top + dipY * targetScaleY);
            }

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
                double mapPhysW = mapPanel.Width * targetScaleX;
                double mapPhysH = mapPanel.Height * targetScaleY;

                Point mapPhysical;
                bool mapCustomInBounds = settings.MinimapUseCustomPos
                    && settings.MinimapCustomX >= physicalBounds.Left - 80
                    && settings.MinimapCustomX < physicalBounds.Right - 40
                    && settings.MinimapCustomY >= physicalBounds.Top - 40
                    && settings.MinimapCustomY < physicalBounds.Bottom - 40;
                if (mapCustomInBounds)
                {
                    double clampedX = Math.Clamp(settings.MinimapCustomX, physicalBounds.Left, Math.Max(physicalBounds.Left, physicalBounds.Right - mapPhysW));
                    double clampedY = Math.Clamp(settings.MinimapCustomY, physicalBounds.Top, Math.Max(physicalBounds.Top, physicalBounds.Bottom - mapPhysH));
                    mapPhysical = new Point(clampedX, clampedY);
                }
                else
                {
                    double mDipX = margin + Math.Max(0, available.Width - mapPanel.Width) * (mapPosition % 3) / 2;
                    double mDipY = margin + Math.Max(0, available.Height - mapPanel.Height) * (mapPosition / 3) / 2;
                    mapPhysical = new Point(physicalBounds.Left + mDipX * targetScaleX, physicalBounds.Top + mDipY * targetScaleY);
                }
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
        HideHeaderCheck.IsChecked = false;
        MinimizeToTrayCheck.IsChecked = true;
        HotKeyCombo.SelectedIndex = 0;
        overlayHiddenByHotKey = false;
        UpdatePositionModeNote();
        ApplySnapshot(TeamSnapshot.Demo, LiveStateKind.Demo);
        SaveCurrentSettings();
    }

    private void RestoreDemo(object sender, RoutedEventArgs e)
    {
        ApplySnapshot(TeamSnapshot.Demo, LiveStateKind.Demo);
    }

    private void ClearMatch(object sender, RoutedEventArgs e)
    {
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
        recognitionCts?.Cancel();
        recognitionCts = new CancellationTokenSource();
        CancellationToken ct = recognitionCts.Token;

        SetLiveStatus(LiveStateKind.Processing, $"Обработка {Path.GetFileName(imagePath)}…");
        RecognizeButton.IsEnabled = false;

        try
        {
            RecognitionOutcome outcome = await Task.Run(() => recognizer.RecognizeFile(imagePath, settings.AssetsDir), ct);
            if (ct.IsCancellationRequested)
                return;

            if (outcome.Snapshot is not null)
            {
                TeamSnapshot snapshot = await EnrichSnapshotWithPlayersAsync(outcome.Snapshot, outcome.NormalizedFrame);
                if (mapOcr.IsAvailable && MapAutoOcrCheck.IsChecked == true)
                {
                    string ocrText = await mapOcr.ReadMapStripFromFileAsync(imagePath);
                    MapEntry? detected = mapCatalog.MatchFromOcrText(ocrText);
                    if (detected is not null)
                        ApplyDetectedMap(detected);
                }
                ApplySnapshot(snapshot, snapshot.StateKind);
            }
            else if (outcome.Screen is ScreenKind.Loading or ScreenKind.LobbyOrSummary && !currentSnapshot.IsDemo && currentSnapshot.Rows.Length > 0)
            {
                ApplySnapshot(TeamSnapshot.Waiting($"Очищено: {outcome.StatusText}."), LiveStateKind.Waiting);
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
        finally
        {
            RecognizeButton.IsEnabled = !string.IsNullOrWhiteSpace(framePath);
        }
    }

    private void ApplySnapshot(TeamSnapshot snapshot, LiveStateKind statusKind)
    {
        currentSnapshot = snapshot;
        lastSnapshotUpdateTicks = Environment.TickCount64;
        string? resolvedAssets = recognizer.FindAssetsPath(settings.AssetsDir);
        bool useRussian = RussianPerksCheck.IsChecked == true;
        bool highlight = HighlightKeyPerksCheck.IsChecked == true;
        overlay?.SetTeamData(
            snapshot,
            slot => recognizer.ResolveLocalIconPath(slot, resolvedAssets),
            name => recognizer.TranslatePerkName(name, useRussian),
            highlight);
        DemoButton.IsEnabled = !snapshot.IsDemo;
        ClearButton.IsEnabled = !snapshot.IsDemo && snapshot.Rows.Length > 0;
        SetLiveStatus(statusKind, snapshot.SummaryText);
        Refresh();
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
        settings.AutoAttachGame = AutoAttachGameCheck.IsChecked == true;
        settings.SoundOnUpdate = SoundOnUpdateCheck.IsChecked == true;
        settings.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
        if (AutoHideCombo.SelectedIndex >= 0 && AutoHideCombo.SelectedIndex < AutoHidePresets.Length)
            settings.AutoHideSeconds = AutoHidePresets[AutoHideCombo.SelectedIndex].Seconds;
        settings.HideOnFocusLoss = HideOnFocusLossCheck.IsChecked == true;
        settings.RussianPerkNames = RussianPerksCheck.IsChecked == true;
        settings.HighlightKeyPerks = HighlightKeyPerksCheck.IsChecked == true;
        settings.PlayerLabelMode = SelectedPlayerLabelMode();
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
        settings.MinimapShowClock = MapShowClockCheck.IsChecked == true;
        settings.MinimapClearOnMatchEnd = MapClearOnEndCheck.IsChecked == true;
        SettingsStore.Save(settings);
    }
}
