using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RavenHud;

internal static class CatalogDownloader
{
    private const int MaxParallelism = 6;
    private const int MaxAttempts = 3;
    private static readonly int[] RetryDelaysMs = [400, 1000];

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    static CatalogDownloader()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"RavenHUD/{UpdateService.CurrentVersionTag}");
    }

    public static async Task<(int Downloaded, int Verified, int Total)> EnsureCatalogAsync(
        string recognitionDir,
        string assetsDir,
        IProgress<(int done, int total)>? progress,
        CancellationToken cancellationToken)
    {
        string catalogJson = Path.Combine(recognitionDir, "survivor-catalog.json");
        if (!File.Exists(catalogJson))
            throw new FileNotFoundException($"Не найден файл каталога: {catalogJson}");

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(catalogJson, Encoding.UTF8));
        JsonElement root = doc.RootElement;
        string rawBaseUrl = root.TryGetProperty("assetBaseUrl", out JsonElement abu)
            ? abu.GetString()!
            : root.GetProperty("baseUrl").GetString()!;
        string baseUrl = rawBaseUrl.TrimEnd('/') + "/";
        JsonElement perks = root.GetProperty("perks");

        // Deduplicate shared icons (e.g. Halloween pairs sharing one .webp file)
        List<(string Image, string Sha256)> uniqueFiles = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement perk in perks.EnumerateArray())
        {
            string image = perk.GetProperty("image").GetString()!;
            if (seen.Add(image))
                uniqueFiles.Add((image, perk.GetProperty("sha256").GetString()!));
        }

        int total = uniqueFiles.Count;
        string catalogDir = Path.Combine(assetsDir, "catalog");
        Directory.CreateDirectory(catalogDir);

        int downloaded = 0;
        int verified = 0;
        int done = 0;

        using SemaphoreSlim sem = new(MaxParallelism);
        Task[] tasks = uniqueFiles.Select(async item =>
        {
            await sem.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                string targetPath = Path.Combine(catalogDir, item.Image);

                if (File.Exists(targetPath))
                {
                    try
                    {
                        byte[] existing = await File.ReadAllBytesAsync(targetPath, cancellationToken);
                        if (HashMatches(existing, item.Sha256))
                        {
                            Interlocked.Increment(ref verified);
                            int curVerified = Interlocked.Increment(ref done);
                            progress?.Report((curVerified, total));
                            return;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.LogRateLimited($"cat-read-{item.Image}", $"Не удалось прочитать существующий значок {item.Image}; перекачиваем.", ex);
                    }
                }

                string url = baseUrl + Uri.EscapeDataString(item.Image);
                byte[] data = await DownloadWithRetryAsync(url, item.Image, cancellationToken);
                if (!HashMatches(data, item.Sha256))
                    throw new InvalidDataException($"SHA-256 не совпал для {item.Image}.");

                string tmpPath = targetPath + $".{Guid.NewGuid():N}.tmp";
                try
                {
                    await File.WriteAllBytesAsync(tmpPath, data, cancellationToken);
                    File.Move(tmpPath, targetPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tmpPath))
                    {
                        try { File.Delete(tmpPath); } catch { }
                    }
                }

                Interlocked.Increment(ref downloaded);
                int curDone = Interlocked.Increment(ref done);
                progress?.Report((curDone, total));
            }
            finally
            {
                sem.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks);
        return (downloaded, verified, total);
    }

    private static async Task<byte[]> DownloadWithRetryAsync(string url, string label, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                using HttpResponseMessage response = await Http.GetAsync(url, ct);
                if (IsTransientStatus(response.StatusCode) && attempt < MaxAttempts)
                {
                    AppLogger.Warn($"Временная ошибка HTTP {(int)response.StatusCode} при загрузке {label} (попытка {attempt}/{MaxAttempts}).");
                    await Task.Delay(RetryDelaysMs[attempt - 1], ct);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsByteArrayAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < MaxAttempts && ex is HttpRequestException or TaskCanceledException or IOException)
            {
                AppLogger.Warn($"Повтор загрузки {label} (попытка {attempt}/{MaxAttempts}).", ex);
                await Task.Delay(RetryDelaysMs[attempt - 1], ct);
            }
        }

        throw new HttpRequestException($"Не удалось загрузить {label} после {MaxAttempts} попыток.");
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
