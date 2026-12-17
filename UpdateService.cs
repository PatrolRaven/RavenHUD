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
    bool IsNewer);

public sealed record UpdateProgress(string Stage, double Percent);

public static class UpdateService
{
    public const string RepoOwner = "PatrolRaven";
    public const string RepoName = "RavenHUD";
    public const string AssetName = "RavenHUD-win-x64.zip";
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

            if (root.TryGetProperty("assets", out JsonElement assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement asset in assetsEl.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out JsonElement an) ? an.GetString() ?? "" : "";
                    if (!string.Equals(name, AssetName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    downloadUrl = asset.TryGetProperty("browser_download_url", out JsonElement du) ? du.GetString() : null;
                    assetSize = asset.TryGetProperty("size", out JsonElement sz) && sz.TryGetInt64(out long s) ? s : 0;
                    if (asset.TryGetProperty("digest", out JsonElement dg) && dg.ValueKind == JsonValueKind.String)
                    {
                        string digest = dg.GetString() ?? "";
                        if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                            expectedSha = digest["sha256:".Length..].Trim().ToLowerInvariant();
                    }
                    break;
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
                isNewer);
            return (true, info, "");
        }
        catch (OperationCanceledException)
        {
            return (false, null, "Проверка обновлений отменена.");
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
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

        if (!CanApplyInPlace(out string writeReason))
            return (false, writeReason);

        string exePath = Environment.ProcessPath!;
        string appDir = Path.GetDirectoryName(exePath)!;

        return await DownloadAndStageUpdateAsync(info, appDir, exePath, Environment.ProcessId, launchScript: true, progress, ct);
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

        string safeTag = string.Concat(info.TagName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        string stageRoot = Path.Combine(Path.GetTempPath(), "RavenHud-update", $"{safeTag}-{Guid.NewGuid():N}");
        string zipPath = Path.Combine(stageRoot, AssetName);
        string payloadDir = Path.Combine(stageRoot, "payload");
        string scriptPath = Path.Combine(stageRoot, "apply-update.ps1");

        try
        {
            Directory.CreateDirectory(stageRoot);

            progress?.Report(new UpdateProgress($"Загрузка {info.TagName}…", 0));
            using (HttpClient dlClient = new() { Timeout = TimeSpan.FromMinutes(5) })
            {
                dlClient.DefaultRequestHeaders.UserAgent.ParseAdd($"RavenHUD/{CurrentVersionTag}");
                using HttpResponseMessage response = await dlClient.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();

                long total = response.Content.Headers.ContentLength ?? info.AssetSize;
                await using Stream remote = await response.Content.ReadAsStreamAsync(ct);
                await using FileStream local = File.Create(zipPath);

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
                    progress?.Report(new UpdateProgress($"Загрузка {info.TagName}: {mbDone}{mbTotal}", pct));
                }
            }

            progress?.Report(new UpdateProgress("Проверка целостности SHA-256…", 94));
            if (!string.IsNullOrWhiteSpace(info.ExpectedSha256))
            {
                string actualSha = await ComputeSha256Async(zipPath, ct);
                if (!string.Equals(actualSha, info.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    return (false, "Контрольная сумма SHA-256 архива не совпала. Обновление прервано.");
            }

            progress?.Report(new UpdateProgress("Распаковка обновления…", 97));
            await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, payloadDir, overwriteFiles: true), ct);

            string extractedExe = Path.Combine(payloadDir, "RavenHud.exe");
            if (!File.Exists(extractedExe))
                return (false, "В скачанном архиве не найден RavenHud.exe.");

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
                    await p.WaitForExitAsync(ct);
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
            return (false, ex.Message);
        }
    }

    private static string BuildUpdaterScript(int waitPid, string payloadDir, string targetAppDir, string targetExePath, string stageRoot)
    {
        static string Esc(string s) => s.Replace("'", "''");
        return $$"""
param([switch]$NoRelaunch)
$ErrorActionPreference = 'Stop'
$waitPid = {{waitPid}}
$payload = '{{Esc(payloadDir)}}'
$target = '{{Esc(targetAppDir)}}'
$exe = '{{Esc(targetExePath)}}'
$stage = '{{Esc(stageRoot)}}'

if ($waitPid -gt 0) {
    for ($i = 0; $i -lt 120; $i++) {
        if (-not (Get-Process -Id $waitPid -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 250
    }
}

Start-Sleep -Milliseconds 300

for ($attempt = 0; $attempt -lt 20; $attempt++) {
    try {
        Copy-Item -Path (Join-Path $payload '*') -Destination $target -Recurse -Force
        break
    } catch {
        if ($attempt -eq 19) { throw }
        Start-Sleep -Milliseconds 300
    }
}

if (-not $NoRelaunch -and (Test-Path $exe)) {
    Start-Process -FilePath $exe -WorkingDirectory $target
}

try { Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue } catch {}
""";
    }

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
        catch
        {
        }
    }
}
