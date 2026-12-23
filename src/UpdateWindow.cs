using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RavenHud;

public sealed class UpdateWindow : Window
{
    private readonly UpdateInfo info;
    private readonly Action onUpdaterLaunched;
    private readonly TextBlock statusText;
    private readonly ProgressBar progressBar;
    private readonly Button updateButton;
    private readonly Button openGitHubButton;
    private readonly Button closeButton;
    private readonly bool useInstallerFallback;
    private CancellationTokenSource? downloadCts;
    private bool downloading;

    public UpdateWindow(UpdateInfo info, Action onUpdaterLaunched)
    {
        this.info = info;
        this.onUpdaterLaunched = onUpdaterLaunched;
        WindowTheme.ApplyDarkTitleBar(this);

        bool canInPlace = UpdateService.CanApplyInPlace(out string writeReason);
        useInstallerFallback = !canInPlace && info.HasInstaller;

        Title = info.IsNewer ? $"Обновление RavenHUD — {info.TagName}" : "Обновление RavenHUD";
        Width = 540;
        Height = 460;
        MinWidth = 440;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(24, 25, 26));
        Foreground = new SolidColorBrush(Color.FromRgb(234, 230, 223));
        FontFamily = new FontFamily("Segoe UI");
        ResizeMode = ResizeMode.CanResizeWithGrip;

        Brush surface = new SolidColorBrush(Color.FromRgb(26, 27, 28));
        Brush line = new SolidColorBrush(Color.FromRgb(46, 47, 49));
        Brush accent = new SolidColorBrush(Color.FromRgb(214, 180, 131));
        Brush muted = new SolidColorBrush(Color.FromRgb(166, 162, 154));
        Brush warnColor = new SolidColorBrush(Color.FromRgb(229, 107, 111));

        Grid root = new() { Margin = new Thickness(20) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        StackPanel header = new() { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(new TextBlock
        {
            Text = info.IsNewer ? $"Доступна новая версия: {info.TagName}" : $"Установлена актуальная версия ({UpdateService.CurrentVersionTag})",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = info.IsNewer ? accent : Foreground
        });

        long displaySize = useInstallerFallback ? info.InstallerSize : info.AssetSize;
        string sizePart = displaySize > 0 ? $" · {displaySize / (1024.0 * 1024.0):F1} МБ" : "";
        string subtitle = info.IsNewer
            ? $"Текущая: {UpdateService.CurrentVersionTag} → Новая: {info.TagName}{sizePart}"
            : $"Последний релиз на GitHub: {info.TagName}{sizePart}";
        header.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 12,
            Foreground = muted,
            Margin = new Thickness(0, 4, 0, 0)
        });
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        TextBlock notesLabel = new()
        {
            Text = "Что изменилось:",
            FontSize = 12,
            Foreground = muted,
            Margin = new Thickness(0, 0, 0, 6)
        };
        Grid.SetRow(notesLabel, 1);
        root.Children.Add(notesLabel);

        TextBox changelogBox = new()
        {
            Text = string.IsNullOrWhiteSpace(info.Changelog) ? "Описание изменений не указано." : info.Changelog,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = surface,
            Foreground = Foreground,
            BorderBrush = line,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            FontSize = 12.5
        };
        Grid.SetRow(changelogBox, 2);
        root.Children.Add(changelogBox);

        string initialStatus;
        Brush initialStatusBrush = muted;
        bool canRunAutoUpdate;
        string primaryLabel;

        if (useInstallerFallback)
        {
            primaryLabel = "Скачать и запустить установщик";
            if (!info.HasValidInstallerSha256)
            {
                canRunAutoUpdate = false;
                initialStatus = $"Нет прав записи в папку приложения, а у установщика {info.InstallerAssetName} отсутствует SHA-256. Откройте релиз на GitHub для ручной загрузки.";
                initialStatusBrush = warnColor;
            }
            else
            {
                canRunAutoUpdate = true;
                initialStatus = "Нет прав записи в папку приложения (например, Program Files) — будет скачан и запущен установщик с проверкой SHA-256 и запросом UAC.";
                initialStatusBrush = accent;
            }
        }
        else if (!canInPlace)
        {
            primaryLabel = "Обновить сейчас";
            canRunAutoUpdate = false;
            initialStatus = $"{writeReason} Откройте страницу релиза на GitHub для ручной загрузки.";
            initialStatusBrush = warnColor;
        }
        else if (string.IsNullOrWhiteSpace(info.DownloadUrl))
        {
            primaryLabel = "Обновить сейчас";
            canRunAutoUpdate = false;
            initialStatus = $"В релизе {info.TagName} отсутствует архив {UpdateService.AssetName}. Откройте релиз на GitHub.";
            initialStatusBrush = warnColor;
        }
        else if (!info.HasValidZipSha256)
        {
            primaryLabel = info.IsNewer ? "Обновить сейчас" : "Переустановить";
            canRunAutoUpdate = false;
            initialStatus = UpdateService.MissingShaMessage(info);
            initialStatusBrush = warnColor;
        }
        else
        {
            primaryLabel = info.IsNewer ? "Обновить сейчас" : "Переустановить";
            canRunAutoUpdate = true;
            string shaNote = !string.IsNullOrWhiteSpace(info.ShaSource) ? $" ({info.ShaSource})" : "";
            initialStatus = info.IsNewer
                ? $"Настройки и каталог значков в %LOCALAPPDATA% сохранятся. Проверка SHA-256{shaNote}."
                : $"Можно переустановить текущий релиз (SHA-256{shaNote}) или закрыть окно.";
        }

        StackPanel progressPanel = new() { Margin = new Thickness(0, 12, 0, 12) };
        statusText = new TextBlock
        {
            Text = initialStatus,
            FontSize = 11.5,
            Foreground = initialStatusBrush,
            TextWrapping = TextWrapping.Wrap
        };
        progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 6,
            Margin = new Thickness(0, 7, 0, 0),
            Foreground = accent,
            Background = line,
            BorderThickness = new Thickness(0),
            Visibility = Visibility.Collapsed
        };
        progressPanel.Children.Add(statusText);
        progressPanel.Children.Add(progressBar);
        Grid.SetRow(progressPanel, 3);
        root.Children.Add(progressPanel);

        DockPanel actions = new();
        closeButton = MakeButton("Позже", isPrimary: false);
        closeButton.Click += (_, _) =>
        {
            if (downloading)
            {
                downloadCts?.Cancel();
                return;
            }
            Close();
        };
        DockPanel.SetDock(closeButton, Dock.Right);
        actions.Children.Add(closeButton);

        openGitHubButton = MakeButton("Открыть на GitHub", isPrimary: false);
        openGitHubButton.Margin = new Thickness(0, 0, 8, 0);
        openGitHubButton.Click += (_, _) => OpenReleasePage();
        DockPanel.SetDock(openGitHubButton, Dock.Left);
        actions.Children.Add(openGitHubButton);

        updateButton = MakeButton(primaryLabel, isPrimary: info.IsNewer || useInstallerFallback);
        updateButton.Margin = new Thickness(0, 0, 8, 0);
        updateButton.IsEnabled = canRunAutoUpdate;
        updateButton.Click += async (_, _) => await StartUpdateAsync();
        DockPanel.SetDock(updateButton, Dock.Right);
        actions.Children.Add(updateButton);

        Grid.SetRow(actions, 4);
        root.Children.Add(actions);

        Content = root;
        Closing += (_, _) => downloadCts?.Cancel();
    }

    private Button MakeButton(string text, bool isPrimary)
    {
        return new Button
        {
            Content = text,
            Padding = new Thickness(14, 7, 14, 7),
            FontSize = 12.5,
            Cursor = System.Windows.Input.Cursors.Hand,
            Background = isPrimary
                ? new SolidColorBrush(Color.FromRgb(56, 46, 36))
                : new SolidColorBrush(Color.FromRgb(34, 35, 36)),
            Foreground = isPrimary
                ? new SolidColorBrush(Color.FromRgb(234, 214, 178))
                : new SolidColorBrush(Color.FromRgb(234, 230, 223)),
            BorderBrush = isPrimary
                ? new SolidColorBrush(Color.FromRgb(128, 100, 66))
                : new SolidColorBrush(Color.FromRgb(46, 47, 49)),
            BorderThickness = new Thickness(1)
        };
    }

    private void OpenReleasePage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(info.ReleaseUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Не удалось открыть страницу релиза ({info.ReleaseUrl}).", ex);
        }
    }

    private async Task StartUpdateAsync()
    {
        if (downloading)
            return;

        if (!useInstallerFallback && !UpdateService.CanApplyInPlace(out string reason))
        {
            statusText.Text = $"{reason} Откройте страницу релиза на GitHub для ручной загрузки.";
            statusText.Foreground = new SolidColorBrush(Color.FromRgb(229, 107, 111));
            return;
        }

        downloading = true;
        updateButton.IsEnabled = false;
        openGitHubButton.IsEnabled = false;
        closeButton.Content = "Отмена";
        progressBar.Visibility = Visibility.Visible;
        progressBar.Value = 0;
        statusText.Foreground = new SolidColorBrush(Color.FromRgb(214, 180, 131));

        using CancellationTokenSource cts = new();
        downloadCts = cts;
        Progress<UpdateProgress> progress = new(p =>
        {
            statusText.Text = p.Stage;
            progressBar.Value = p.Percent;
        });

        try
        {
            (bool ok, string err) = useInstallerFallback
                ? await UpdateService.DownloadAndLaunchInstallerAsync(info, progress, cts.Token)
                : await UpdateService.DownloadAndLaunchUpdaterAsync(info, progress, cts.Token);

            if (ok)
            {
                statusText.Text = useInstallerFallback
                    ? "Установщик запущен — RavenHUD закроется для завершения обновления."
                    : "Обновление установлено, перезапуск RavenHUD…";
                onUpdaterLaunched();
                Close();
                return;
            }

            statusText.Text = $"Ошибка обновления: {err}";
            statusText.Foreground = new SolidColorBrush(Color.FromRgb(229, 107, 111));
            updateButton.IsEnabled = true;
            openGitHubButton.IsEnabled = true;
            closeButton.Content = "Закрыть";
        }
        finally
        {
            downloading = false;
            if (ReferenceEquals(downloadCts, cts))
                downloadCts = null;
        }
    }
}
