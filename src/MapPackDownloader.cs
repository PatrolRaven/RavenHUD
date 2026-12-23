using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace RavenHud;

internal static class MapPackDownloader
{
    // Pinned commit SHA verified against LucaFontanot/dbd-map-overlay (2026-10-24)
    internal const string PinnedCommitSha = "8b0f9ad13f3abbc6b039c5a579e1d3e66eb20f46";
    private const string RawPinnedBaseUrl = $"https://raw.githubusercontent.com/LucaFontanot/dbd-map-overlay/{PinnedCommitSha}/";
    private const string RawFallbackBaseUrl = "https://raw.githubusercontent.com/LucaFontanot/dbd-map-overlay/master/";

    private const int MaxParallelism = 4;
    private const int MaxAttempts = 3;
    private static readonly int[] RetryDelaysMs = [400, 1000];

    // 45 clock callout maps by Hens333 hosted in LucaFontanot/dbd-map-overlay (Apache-2.0)
    private static readonly string[] Hens333Paths =
    [
        "maps/Hens333/Autohaven Wreckers/Azarov\u2019s Resting Place.webp",
        "maps/Hens333/Autohaven Wreckers/Blood Lodge.webp",
        "maps/Hens333/Autohaven Wreckers/Gas Heaven.webp",
        "maps/Hens333/Autohaven Wreckers/Wreckers' Yard.webp",
        "maps/Hens333/Autohaven Wreckers/Wretched Shop.webp",
        "maps/Hens333/Backwater Swamp/Grim Pantry.webp",
        "maps/Hens333/Backwater Swamp/The Pale Rose.webp",
        "maps/Hens333/Coldwind Farm/Fractured Cowshed.webp",
        "maps/Hens333/Coldwind Farm/Rancid Abbatoir.webp",
        "maps/Hens333/Coldwind Farm/Rotten Fields.webp",
        "maps/Hens333/Coldwind Farm/The Thompson House.webp",
        "maps/Hens333/Coldwind Farm/Torment Creek.webp",
        "maps/Hens333/Crotus Prenn Asylum/Disturbed Ward.webp",
        "maps/Hens333/Crotus Prenn Asylum/Father Campbell's Chapel.webp",
        "maps/Hens333/Dvarka Deepwood/Nostromo Wreckage.webp",
        "maps/Hens333/Dvarka Deepwood/Toba Landing.webp",
        "maps/Hens333/Forsaken Boneyard/Dead Sands.webp",
        "maps/Hens333/Forsaken Boneyard/Eyrie of Crows.webp",
        "maps/Hens333/Gideon Meat Plant/The Game.webp",
        "maps/Hens333/Grave of Glenvale/Dead Dawg Saloon.webp",
        "maps/Hens333/Haddonfield/Lampkin Lane.webp",
        "maps/Hens333/Hawkins National Laboratory/The Underground Complex.webp",
        "maps/Hens333/L\u00E9ry's Memorial Institute/Treatment Theatre.webp",
        "maps/Hens333/Ormond/Mount Ormond Resort.webp",
        "maps/Hens333/Ormond/Ormond Lake Mine.webp",
        "maps/Hens333/Raccoon City/Raccoon City Police Station East Wing.webp",
        "maps/Hens333/Raccoon City/Raccoon City Police Station West Wing.webp",
        "maps/Hens333/Red Forest/Mother's Dwelling.webp",
        "maps/Hens333/Red Forest/Temple of Purgation.webp",
        "maps/Hens333/Silent Hill/Midwich Elementary School.webp",
        "maps/Hens333/Sleepless District/Tricksters Delusion.webp",
        "maps/Hens333/Springwood/Badham Preschool.webp",
        "maps/Hens333/The Decimated Borgo/Forgotten Ruins.webp",
        "maps/Hens333/The Decimated Borgo/The Shattered Square.webp",
        "maps/Hens333/The MacMillan Estate/Coal Tower.webp",
        "maps/Hens333/The MacMillan Estate/Groaning Storehouse.webp",
        "maps/Hens333/The MacMillan Estate/Ironworks Of Misery.webp",
        "maps/Hens333/The MacMillan Estate/Shelter Woods.webp",
        "maps/Hens333/The MacMillan Estate/Suffocation Pit.webp",
        "maps/Hens333/Withered Isle/Fallen Refuge.webp",
        "maps/Hens333/Withered Isle/Freddy Fazbear's Pizza.webp",
        "maps/Hens333/Withered Isle/Garden of Joy.webp",
        "maps/Hens333/Withered Isle/Greenville Square.webp",
        "maps/Hens333/Yamaoka Estate/Family Residence.webp",
        "maps/Hens333/Yamaoka Estate/Sanctum of Wrath.webp"
    ];

    // Optional per-file SHA-256 verification table (enforced when an entry is present).
    private static readonly Dictionary<string, string> ExpectedSha256ByPath = new(StringComparer.OrdinalIgnoreCase);

    public static int ExpectedCount => Hens333Paths.Length;

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        HttpClient c = new() { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"RavenHUD/{UpdateService.CurrentVersionTag}");
        return c;
    }

    public static async Task<(int Downloaded, int Existing, int Failed, int Total)> EnsureHens333MapsAsync(
        string mapsDir,
        IProgress<(int done, int total)>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(mapsDir);
        int total = Hens333Paths.Length;
        int downloaded = 0;
        int existing = 0;
        int failed = 0;
        int done = 0;

        using SemaphoreSlim sem = new(MaxParallelism);
        List<Task> tasks = new(total);

        foreach (string relPath in Hens333Paths)
        {
            tasks.Add(Task.Run(async () =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    string fileName = Path.GetFileName(relPath).Replace('\u2019', '\'');
                    string target = Path.Combine(mapsDir, fileName);

                    if (await IsExistingFileValidAsync(target, relPath, ct))
                    {
                        Interlocked.Increment(ref existing);
                    }
                    else
                    {
                        string encodedPath = string.Join("/", relPath.Split('/').Select(Uri.EscapeDataString));
                        byte[] bytes = await DownloadWithFallbackAndRetryAsync(encodedPath, fileName, ct);

                        if (!IsValidImagePayload(bytes, relPath, out string integrityErr))
                            throw new InvalidDataException(integrityErr);

                        string tmpPath = target + $".{Guid.NewGuid():N}.tmp";
                        try
                        {
                            await File.WriteAllBytesAsync(tmpPath, bytes, ct);
                            File.Move(tmpPath, target, overwrite: true);
                        }
                        finally
                        {
                            if (File.Exists(tmpPath))
                            {
                                try { File.Delete(tmpPath); } catch { }
                            }
                        }

                        Interlocked.Increment(ref downloaded);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    AppLogger.Warn($"Не удалось загрузить карту '{relPath}'.", ex);
                }
                finally
                {
                    int cur = Interlocked.Increment(ref done);
                    progress?.Report((cur, total));
                    sem.Release();
                }
            }, ct));
        }

        await Task.WhenAll(tasks);
        return (downloaded, existing, failed, total);
    }

    private static async Task<bool> IsExistingFileValidAsync(string targetPath, string relPath, CancellationToken ct)
    {
        if (!File.Exists(targetPath))
            return false;

        try
        {
            FileInfo info = new(targetPath);
            if (info.Length <= 1024)
                return false;

            if (ExpectedSha256ByPath.TryGetValue(relPath, out string? expectedSha))
            {
                byte[] existingBytes = await File.ReadAllBytesAsync(targetPath, ct);
                return HashMatches(existingBytes, expectedSha);
            }

            byte[] header = new byte[12];
            await using FileStream fs = File.OpenRead(targetPath);
            int read = await fs.ReadAsync(header.AsMemory(0, 12), ct);
            return read >= 12 && IsValidImageHeader(header.AsSpan(0, read));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.LogRateLimited($"map-check-{relPath}", $"Ошибка проверки локальной карты '{targetPath}'.", ex);
            return false;
        }
    }

    private static async Task<byte[]> DownloadWithFallbackAndRetryAsync(string encodedPath, string label, CancellationToken ct)
    {
        (byte[]? data, bool notFound) = await TryDownloadWithRetryAsync(RawPinnedBaseUrl + encodedPath, label, ct);
        if (data is not null)
            return data;

        if (notFound)
        {
            AppLogger.LogOnce(
                "map-pack-master-fallback",
                $"Файл '{label}' не найден по commit SHA {PinnedCommitSha}; выполняется fallback на ветку master.");
            (byte[]? fallbackData, _) = await TryDownloadWithRetryAsync(RawFallbackBaseUrl + encodedPath, $"{label} (master)", ct);
            if (fallbackData is not null)
                return fallbackData;
        }

        throw new HttpRequestException($"Не удалось скачать карту '{label}'.");
    }

    private static async Task<(byte[]? Data, bool NotFound)> TryDownloadWithRetryAsync(string url, string label, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                using HttpResponseMessage response = await Http.GetAsync(url, ct);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    return (null, true);

                if (IsTransientStatus(response.StatusCode) && attempt < MaxAttempts)
                {
                    AppLogger.Warn($"Временная ошибка HTTP {(int)response.StatusCode} при загрузке карты '{label}' (попытка {attempt}/{MaxAttempts}).");
                    await Task.Delay(RetryDelaysMs[attempt - 1], ct);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                return (await response.Content.ReadAsByteArrayAsync(ct), false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < MaxAttempts && ex is HttpRequestException or TaskCanceledException or IOException)
            {
                AppLogger.Warn($"Повтор загрузки карты '{label}' (попытка {attempt}/{MaxAttempts}).", ex);
                await Task.Delay(RetryDelaysMs[attempt - 1], ct);
            }
        }
        return (null, false);
    }

    private static bool IsValidImagePayload(byte[] bytes, string relPath, out string error)
    {
        error = "";
        if (bytes.Length <= 1024 || !IsValidImageHeader(bytes))
        {
            error = $"Файл карты '{relPath}' повреждён или не является поддерживаемым изображением ({bytes.Length} Б).";
            return false;
        }

        if (ExpectedSha256ByPath.TryGetValue(relPath, out string? expectedSha) && !HashMatches(bytes, expectedSha))
        {
            error = $"Контрольная сумма SHA-256 не совпала для карты '{relPath}'.";
            return false;
        }

        return true;
    }

    // Allows WebP, PNG, JPEG, and GIF (e.g., Midwich Elementary School.webp is stored as GIF89a upstream).
    internal static bool IsValidImageHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
            return false;

        bool isWebp = data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F'
                      && data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P';
        bool isPng = data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47;
        bool isJpeg = data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;
        bool isGif = data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8'
                     && (data[4] == '7' || data[4] == '9') && data[5] == 'a';
        return isWebp || isPng || isJpeg || isGif;
    }

    private static bool IsTransientStatus(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private static bool HashMatches(byte[] data, string expectedHex) =>
        string.Equals(Convert.ToHexString(SHA256.HashData(data)), expectedHex, StringComparison.OrdinalIgnoreCase);
}
