using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RavenHud;

public sealed record UpdateInfo(
    string TagName,
    Version ParsedVersion,
    string Title,
    string Changelog,
    string ReleaseUrl,
    string? PublishedAt,
    string? DownloadUrl,
    long AssetSize,
    string? ExpectedSha256,
    bool IsNewer,
    string? InstallerAssetName = null,
    string? InstallerDownloadUrl = null,
    long InstallerSize = 0,
    string? InstallerExpectedSha256 = null,
    string? ShaSource = null)
{
    public bool HasInstaller => !string.IsNullOrWhiteSpace(InstallerDownloadUrl);
    public bool HasValidZipSha256 => UpdateService.IsValidSha256Hex(ExpectedSha256);
    public bool HasValidInstallerSha256 => UpdateService.IsValidSha256Hex(InstallerExpectedSha256);
}

public sealed record UpdateProgress(string Stage, double Percent);

public static class UpdateService
{
    public const string RepoOwner = "PatrolRaven";
    public const string RepoName = "RavenHUD";
    public const string AssetName = "RavenHUD-win-x64.zip";
    private const string ZipShaAssetName = "RavenHUD-win-x64.zip.sha256";
    private const string SumsAssetName = "SHA256SUMS.txt";
    private const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    public static Version CurrentVersion { get; } = ReadCurrentVersion();

    public static string CurrentVersionTag => $"v{CurrentVersion.Major}.{CurrentVersion.Minor}.{Math.Max(0, CurrentVersion.Build)}";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        HttpClient client = new() { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"RavenHUD/{CurrentVersionTag}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static Version ReadCurrentVersion()
    {
        Version? v = Assembly.GetExecutingAssembly().GetName().Version;
        if (v is null)
            return new Version(1, 0, 0);
        return new Version(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));
    }

    public static bool IsValidSha256Hex(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        string trimmed = value.Trim();
        if (trimmed.Length != 64)
            return false;
        foreach (char c in trimmed)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }
        return true;
    }

    public static string? ParseSha256FromSumsText(string? content, string targetFileName)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        string[] lines = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string line in lines)
        {
            if (line.StartsWith('#'))
                continue;

            string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1 && IsValidSha256Hex(parts[0]))
                return parts[0].ToLowerInvariant();

            if (parts.Length >= 2 && IsValidSha256Hex(parts[0]))
            {
                string filePart = parts[^1].TrimStart('*');
                if (string.Equals(Path.GetFileName(filePart), targetFileName, StringComparison.OrdinalIgnoreCase))
                    return parts[0].ToLowerInvariant();
            }
        }
        return null;
    }

    public static Version? ParseTagVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return null;

        string cleaned = tag.Trim();
        if (cleaned.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[1..];
        int dash = cleaned.IndexOf('-');
        if (dash >= 0)
            cleaned = cleaned[..dash];

        string[] parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return null;
        if (!int.TryParse(parts[0], out int major) || !int.TryParse(parts[1], out int minor))
            return null;
        int patch = parts.Length >= 3 && int.TryParse(parts[2], out int p) ? p : 0;
        return new Version(major, minor, patch);
    }

    public static async Task<(bool Ok, UpdateInfo? Info, string Error)> CheckForUpdateAsync(
        Version? overrideCurrentVersion = null,
        CancellationToken ct = default)
    {
        Version baseline = overrideCurrentVersion ?? CurrentVersion;
        try
        {
            using HttpResponseMessage response = await Http.GetAsync(LatestReleaseApiUrl, ct);
            if (!response.IsSuccessStatusCode)
                return (false, null, $"GitHub API вернул HTTP {(int)response.StatusCode}");

            await using Stream stream = await response.Content.ReadAsStreamAsync(ct);
            using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            JsonElement root = doc.RootElement;

            string tagName = root.TryGetProperty("tag_name", out JsonElement tagEl) ? tagEl.GetString() ?? "" : "";
            Version? latestVer = ParseTagVersion(tagName);
            if (latestVer is null)
                return (false, null, $"Не удалось разобрать версию релиза: '{tagName}'");

            string title = root.TryGetProperty("name", out JsonElement nameEl) && !string.IsNullOrWhiteSpace(nameEl.GetString())
                ? nameEl.GetString()!
                : tagName;
            string body = root.TryGetProperty("body", out JsonElement bodyEl)
                ? (bodyEl.GetString() ?? "").Trim()
                : "";
            string htmlUrl = root.TryGetProperty("html_url", out JsonElement urlEl)
                ? urlEl.GetString() ?? $"https://github.com/{RepoOwner}/{RepoName}/releases/latest"
                : $"https://github.com/{RepoOwner}/{RepoName}/releases/latest";
            string? publishedAt = root.TryGetProperty("published_at", out JsonElement pubEl) ? pubEl.GetString() : null;

            string? downloadUrl = null;
            long assetSize = 0;
            string? expectedSha = null;
            string? shaSource = null;

            string? installerName = null;
            string? installerUrl = null;
            long installerSize = 0;
            string? installerSha = null;

            string? zipShaFileUrl = null;
            string? installerShaFileUrl = null;
            string? sumsFileUrl = null;

            if (root.TryGetProperty("assets", out JsonElement assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement asset in assetsEl.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out JsonElement an) ? an.GetString() ?? "" : "";
                    string? url = asset.TryGetProperty("browser_download_url", out JsonElement du) ? du.GetString() : null;
                    long size = asset.TryGetProperty("size", out JsonElement sz) && sz.TryGetInt64(out long s) ? s : 0;
                    string? digestSha = ReadDigestSha256(asset);

                    if (string.Equals(name, AssetName, StringComparison.OrdinalIgnoreCase))
                    {
                        downloadUrl = url;
                        assetSize = size;
                        if (digestSha is not null)
                        {
                            expectedSha = digestSha;
                            shaSource = "GitHub digest";
                        }
                    }
                    else if (name.StartsWith("RavenHUD-Setup-", StringComparison.OrdinalIgnoreCase)
                             && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        installerName = name;
                        installerUrl = url;
                        installerSize = size;
                        installerSha = digestSha;
                    }
                    else if (string.Equals(name, ZipShaAssetName, StringComparison.OrdinalIgnoreCase))
                    {
                        zipShaFileUrl = url;
                    }
                    else if (name.StartsWith("RavenHUD-Setup-", StringComparison.OrdinalIgnoreCase)
                             && name.EndsWith(".exe.sha256", StringComparison.OrdinalIgnoreCase))
                    {
                        installerShaFileUrl = url;
                    }
                    else if (string.Equals(name, SumsAssetName, StringComparison.OrdinalIgnoreCase))
                    {
                        sumsFileUrl = url;
                    }
                }
            }

            // Fallback: fetch dedicated checksum asset when GitHub API digest is missing.
            if (!IsValidSha256Hex(expectedSha) && !string.IsNullOrWhiteSpace(zipShaFileUrl))
            {
                string? text = await TryFetchTextAsync(zipShaFileUrl, ct);
                string? parsed = ParseSha256FromSumsText(text, AssetName);
                if (IsValidSha256Hex(parsed))
                {
                    expectedSha = parsed;
                    shaSource = ZipShaAssetName;
                }
            }

            if (!string.IsNullOrWhiteSpace(installerName)
                && !IsValidSha256Hex(installerSha)
                && !string.IsNullOrWhiteSpace(installerShaFileUrl))
            {
                string? text = await TryFetchTextAsync(installerShaFileUrl, ct);
                string? parsed = ParseSha256FromSumsText(text, installerName);
                if (IsValidSha256Hex(parsed))
                    installerSha = parsed;
            }

            if ((!IsValidSha256Hex(expectedSha) || (!string.IsNullOrWhiteSpace(installerName) && !IsValidSha256Hex(installerSha)))
                && !string.IsNullOrWhiteSpace(sumsFileUrl))
            {
                string? sumsText = await TryFetchTextAsync(sumsFileUrl, ct);
                if (!IsValidSha256Hex(expectedSha))
                {
                    string? parsedZip = ParseSha256FromSumsText(sumsText, AssetName);
                    if (IsValidSha256Hex(parsedZip))
                    {
                        expectedSha = parsedZip;
                        shaSource = SumsAssetName;
                    }
                }
                if (!string.IsNullOrWhiteSpace(installerName) && !IsValidSha256Hex(installerSha))
                {
                    string? parsedSetup = ParseSha256FromSumsText(sumsText, installerName);
                    if (IsValidSha256Hex(parsedSetup))
                        installerSha = parsedSetup;
                }
            }

            bool isNewer = latestVer > baseline;
            UpdateInfo info = new(
                tagName,
                latestVer,
                title,
                body,
                htmlUrl,
                publishedAt,
                downloadUrl,
                assetSize,
                expectedSha,
                isNewer,
                installerName,
                installerUrl,
                installerSize,
                installerSha,
                shaSource);
            return (true, info, "");
        }
        catch (OperationCanceledException)
        {
            return (false, null, "Проверка обновлений отменена.");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Ошибка проверки обновлений на GitHub.", ex);
            return (false, null, ex.Message);
        }
    }

    private static string? ReadDigestSha256(JsonElement asset)
    {
        if (!asset.TryGetProperty("digest", out JsonElement dg) || dg.ValueKind != JsonValueKind.String)
            return null;
        string digest = dg.GetString() ?? "";
        if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            return null;
        string candidate = digest["sha256:".Length..].Trim().ToLowerInvariant();
        return IsValidSha256Hex(candidate) ? candidate : null;
    }

    private static async Task<string?> TryFetchTextAsync(string url, CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage resp = await Http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                AppLogger.Warn($"Не удалось скачать файл контрольных сумм ({url}): HTTP {(int)resp.StatusCode}.");
                return null;
            }
            return await resp.Content.ReadAsStringAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Ошибка загрузки файла контрольных сумм ({url}).", ex);
            return null;
        }
    }

    public static bool CanApplyInPlace(out string reason)
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            reason = "Не удалось определить путь к текущему исполняемому файлу.";
            return false;
        }

        string exeName = Path.GetFileName(exePath);
        if (!string.Equals(exeName, "RavenHud.exe", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Запущена сборка через dotnet; автозамена работает для собранного RavenHud.exe.";
            return false;
        }

        string appDir = Path.GetDirectoryName(exePath)!;
        try
        {
            string probe = Path.Combine(appDir, $".ravenhud-write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            reason = "";
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.LogOnce("update-write-check", $"Нет прав записи в папку приложения ({appDir}).", ex, level: "INFO");
            reason = $"Нет прав записи в папку приложения ({appDir}): {ex.Message}";
            return false;
        }
    }

    public static async Task<(bool Ok, string Error)> DownloadAndLaunchUpdaterAsync(
        UpdateInfo info,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.DownloadUrl))
            return (false, $"В релизе {info.TagName} отсутствует файл {AssetName}.");

        if (!IsValidSha256Hex(info.ExpectedSha256))
            return (false, MissingShaMessage(info));

        if (!CanApplyInPlace(out string writeReason))
            return (false, writeReason);

        string exePath = Environment.ProcessPath!;
        string appDir = Path.GetDirectoryName(exePath)!;

        return await DownloadAndStageUpdateAsync(info, appDir, exePath, Environment.ProcessId, launchScript: true, progress, ct);
    }

    public static async Task<(bool Ok, string Error)> DownloadAndLaunchInstallerAsync(
        UpdateInfo info,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.InstallerDownloadUrl) || string.IsNullOrWhiteSpace(info.InstallerAssetName))
            return (false, $"В релизе {info.TagName} отсутствует установщик RavenHUD-Setup-*.exe.");

        if (!IsValidSha256Hex(info.InstallerExpectedSha256))
            return (false, MissingShaMessage(info));

        string safeTag = SanitizeFileName(info.TagName);
        string safeInstallerName = SanitizeFileName(info.InstallerAssetName);
        string stageRoot = Path.Combine(Path.GetTempPath(), "RavenHud-update", $"{safeTag}-setup-{Guid.NewGuid():N}");
        string installerPath = Path.Combine(stageRoot, safeInstallerName);

        try
        {
            Directory.CreateDirectory(stageRoot);
            await DownloadFileAsync(info.InstallerDownloadUrl, info.InstallerSize, info.TagName, installerPath, progress, ct);

            progress?.Report(new UpdateProgress("Проверка целостности SHA-256…", 95));
            string actualSha = await ComputeSha256Async(installerPath, ct);
            if (!string.Equals(actualSha, info.InstallerExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteDir(stageRoot);
                AppLogger.Error($"SHA-256 установщика {safeInstallerName} не совпал (ожидался {info.InstallerExpectedSha256}, получен {actualSha}).");
                return (false, "Контрольная сумма SHA-256 установщика не совпала. Запуск отменён.");
            }

            progress?.Report(new UpdateProgress("Запуск установщика (может появиться запрос UAC)…", 100));
            ProcessStartInfo psi = new()
            {
                FileName = installerPath,
                UseShellExecute = true,
                WorkingDirectory = stageRoot
            };
            Process.Start(psi);
            return (true, "");
        }
        catch (OperationCanceledException)
        {
            TryDeleteDir(stageRoot);
            return (false, "Загрузка установщика отменена.");
        }
        catch (Exception ex)
        {
            TryDeleteDir(stageRoot);
            AppLogger.Error("Ошибка загрузки или запуска установщика обновления.", ex);
            return (false, ex.Message);
        }
    }

    public static async Task<(bool Ok, string Error)> DownloadAndStageUpdateAsync(
        UpdateInfo info,
        string targetAppDir,
        string targetExePath,
        int waitPid,
        bool launchScript,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.DownloadUrl))
            return (false, $"В релизе {info.TagName} отсутствует файл {AssetName}.");

        if (!IsValidSha256Hex(info.ExpectedSha256))
            return (false, MissingShaMessage(info));

        string safeTag = SanitizeFileName(info.TagName);
        string stageRoot = Path.Combine(Path.GetTempPath(), "RavenHud-update", $"{safeTag}-{Guid.NewGuid():N}");
        string zipPath = Path.Combine(stageRoot, AssetName);
        string payloadDir = Path.Combine(stageRoot, "payload");
        string scriptPath = Path.Combine(stageRoot, "apply-update.ps1");

        try
        {
            Directory.CreateDirectory(stageRoot);
            await DownloadFileAsync(info.DownloadUrl, info.AssetSize, info.TagName, zipPath, progress, ct);

            progress?.Report(new UpdateProgress("Проверка целостности SHA-256…", 94));
            string actualSha = await ComputeSha256Async(zipPath, ct);
            if (!string.Equals(actualSha, info.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteDir(stageRoot);
                AppLogger.Error($"SHA-256 архива {AssetName} не совпал (ожидался {info.ExpectedSha256}, получен {actualSha}).");
                return (false, "Контрольная сумма SHA-256 архива не совпала. Обновление прервано.");
            }

            progress?.Report(new UpdateProgress("Распаковка обновления…", 97));
            await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, payloadDir, overwriteFiles: true), ct);

            string extractedExe = Path.Combine(payloadDir, "RavenHud.exe");
            if (!File.Exists(extractedExe))
            {
                TryDeleteDir(stageRoot);
                return (false, "В скачанном архиве не найден RavenHud.exe.");
            }

            string psScript = BuildUpdaterScript(waitPid, payloadDir, targetAppDir, targetExePath, stageRoot);
            await File.WriteAllTextAsync(scriptPath, psScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);

            if (launchScript)
            {
                progress?.Report(new UpdateProgress("Перезапуск RavenHUD…", 100));
                ProcessStartInfo psi = new()
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetTempPath()
                };
                Process.Start(psi);
            }
            else
            {
                // Synchronous verification path (used only by automated self-test in temp folder)
                ProcessStartInfo psi = new()
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" -NoRelaunch",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetTempPath()
                };
                using Process? p = Process.Start(psi);
                if (p is not null)
                {
                    await p.WaitForExitAsync(ct);
                    if (p.ExitCode != 0)
                        return (false, $"Скрипт обновления завершился с кодом {p.ExitCode} (выполнен откат).");
                }
            }

            return (true, "");
        }
        catch (OperationCanceledException)
        {
            TryDeleteDir(stageRoot);
            return (false, "Загрузка обновления отменена.");
        }
        catch (Exception ex)
        {
            TryDeleteDir(stageRoot);
            AppLogger.Error("Ошибка подготовки обновления RavenHUD.", ex);
            return (false, ex.Message);
        }
    }

    internal static string MissingShaMessage(UpdateInfo info) =>
        $"В релизе {info.TagName} отсутствует контрольная сумма SHA-256 ({ZipShaAssetName} / {SumsAssetName}). " +
        $"Автообновление отключено из соображений безопасности — загрузите релиз вручную на GitHub ({info.ReleaseUrl}).";

    private static async Task DownloadFileAsync(
        string url,
        long expectedSize,
        string tagName,
        string targetPath,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct)
    {
        progress?.Report(new UpdateProgress($"Загрузка {tagName}…", 0));
        using HttpClient dlClient = new() { Timeout = TimeSpan.FromMinutes(5) };
        dlClient.DefaultRequestHeaders.UserAgent.ParseAdd($"RavenHUD/{CurrentVersionTag}");
        using HttpResponseMessage response = await dlClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        long total = response.Content.Headers.ContentLength ?? expectedSize;
        await using Stream remote = await response.Content.ReadAsStreamAsync(ct);
        await using FileStream local = File.Create(targetPath);

        byte[] buffer = new byte[81920];
        long downloaded = 0;
        int read;
        while ((read = await remote.ReadAsync(buffer, ct)) > 0)
        {
            await local.WriteAsync(buffer.AsMemory(0, read), ct);
            downloaded += read;
            double pct = total > 0 ? Math.Min(92.0, downloaded * 92.0 / total) : 50.0;
            string mbDone = (downloaded / (1024.0 * 1024.0)).ToString("F1");
            string mbTotal = total > 0 ? $" / {total / (1024.0 * 1024.0):F1} МБ" : " МБ";
            progress?.Report(new UpdateProgress($"Загрузка {tagName}: {mbDone}{mbTotal}", pct));
        }
    }

    internal static string BuildUpdaterScript(int waitPid, string payloadDir, string targetAppDir, string targetExePath, string stageRoot)
    {
        static string Esc(string s) => s.Replace("'", "''");
        string logPath = Path.Combine(AppLogger.LogDirectory, "updater.log");
        return $$"""
param([switch]$NoRelaunch, [int]$MaxAttempts = 20)
$ErrorActionPreference = 'Stop'
$waitPid = {{waitPid}}
$payload = '{{Esc(payloadDir)}}'
$target = '{{Esc(targetAppDir)}}'
$exe = '{{Esc(targetExePath)}}'
$stage = '{{Esc(stageRoot)}}'
$backup = Join-Path $stage 'backup'
$logFile = '{{Esc(logPath)}}'

function Write-UpdaterLog([string]$msg) {
    try {
        $dir = Split-Path -Parent $logFile
        if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        $ts = Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff'
        Add-Content -LiteralPath $logFile -Value "$ts [UPDATER] $msg" -Encoding UTF8
    } catch {}
}

if ($waitPid -gt 0) {
    for ($i = 0; $i -lt 120; $i++) {
        if (-not (Get-Process -Id $waitPid -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 250
    }
}

Start-Sleep -Milliseconds 300

$payloadRoot = [System.IO.Path]::GetFullPath($payload).TrimEnd('\')
$payloadFiles = Get-ChildItem -LiteralPath $payloadRoot -Recurse -File
$backedUp = New-Object System.Collections.Generic.List[string]
$createdFiles = New-Object System.Collections.Generic.List[string]
$createdSet = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)

try {
    if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force }
    New-Item -ItemType Directory -Path $backup -Force | Out-Null

    foreach ($file in $payloadFiles) {
        $rel = $file.FullName.Substring($payloadRoot.Length + 1)
        $dst = Join-Path $target $rel
        if (Test-Path -LiteralPath $dst -PathType Leaf) {
            $bak = Join-Path $backup $rel
            $bakDir = Split-Path -Parent $bak
            if ($bakDir -and -not (Test-Path -LiteralPath $bakDir)) { New-Item -ItemType Directory -Path $bakDir -Force | Out-Null }
            Copy-Item -LiteralPath $dst -Destination $bak -Force
            $backedUp.Add($rel)
        }
    }

    for ($attempt = 0; $attempt -lt $MaxAttempts; $attempt++) {
        try {
            foreach ($file in $payloadFiles) {
                $rel = $file.FullName.Substring($payloadRoot.Length + 1)
                $dst = Join-Path $target $rel
                $dstDir = Split-Path -Parent $dst
                if ($dstDir -and -not (Test-Path -LiteralPath $dstDir)) { New-Item -ItemType Directory -Path $dstDir -Force | Out-Null }
                if (-not (Test-Path -LiteralPath $dst -PathType Leaf) -and $createdSet.Add($rel)) {
                    $createdFiles.Add($rel)
                }
                Copy-Item -LiteralPath $file.FullName -Destination $dst -Force
            }
            Write-UpdaterLog "Update applied successfully ($($payloadFiles.Count) files, backup=$($backedUp.Count))."
            break
        } catch {
            if ($attempt -eq ($MaxAttempts - 1)) { throw }
            Start-Sleep -Milliseconds 300
        }
    }
} catch {
    $updateErr = $_.Exception.Message
    Write-UpdaterLog "Update failed: $updateErr. Starting rollback from backup ($($backedUp.Count) files)..."
    foreach ($rel in $backedUp) {
        try {
            $bak = Join-Path $backup $rel
            $dst = Join-Path $target $rel
            if (Test-Path -LiteralPath $bak -PathType Leaf) {
                $dstDir = Split-Path -Parent $dst
                if ($dstDir -and -not (Test-Path -LiteralPath $dstDir)) { New-Item -ItemType Directory -Path $dstDir -Force | Out-Null }
                Copy-Item -LiteralPath $bak -Destination $dst -Force
            }
        } catch {
            Write-UpdaterLog "Rollback restore failed for '$rel': $($_.Exception.Message)"
        }
    }
    foreach ($rel in $createdFiles) {
        try {
            $dst = Join-Path $target $rel
            if (Test-Path -LiteralPath $dst -PathType Leaf) {
                Remove-Item -LiteralPath $dst -Force -ErrorAction SilentlyContinue
            }
        } catch {}
    }
    Write-UpdaterLog "Rollback complete."
    try { Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue } catch {}
    exit 1
}

if (-not $NoRelaunch -and (Test-Path -LiteralPath $exe)) {
    Start-Process -FilePath $exe -WorkingDirectory $target
}

try { Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue } catch {}
""";
    }

    private static string SanitizeFileName(string value) =>
        string.Concat(value.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using FileStream fs = File.OpenRead(path);
        byte[] hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            AppLogger.LogRateLimited("update-stage-cleanup", $"Не удалось удалить временную папку обновления ({path}).", ex);
        }
    }
}
