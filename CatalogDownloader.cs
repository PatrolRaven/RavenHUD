using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RavenHud;

internal static class CatalogDownloader
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    static CatalogDownloader()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("RavenHUD/1.0");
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
        string baseUrl = doc.RootElement.GetProperty("baseUrl").GetString()!.TrimEnd('/') + "/";
        JsonElement perks = doc.RootElement.GetProperty("perks");
        int total = perks.GetArrayLength();

        string catalogDir = Path.Combine(assetsDir, "catalog");
        Directory.CreateDirectory(catalogDir);

        int downloaded = 0;
        int verified = 0;
        int done = 0;

        foreach (JsonElement perk in perks.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            string image = perk.GetProperty("image").GetString()!;
            string expectedHash = perk.GetProperty("sha256").GetString()!;
            string targetPath = Path.Combine(catalogDir, image);

            if (File.Exists(targetPath) && HashMatches(File.ReadAllBytes(targetPath), expectedHash))
            {
                verified++;
                done++;
                progress?.Report((done, total));
                continue;
            }

            string url = baseUrl + Uri.EscapeDataString(image);
            byte[] data = await Http.GetByteArrayAsync(url, cancellationToken);
            if (!HashMatches(data, expectedHash))
                throw new InvalidDataException($"SHA-256 не совпал для {image}.");

            await File.WriteAllBytesAsync(targetPath, data, cancellationToken);
            downloaded++;
            done++;
            progress?.Report((done, total));
        }

        return (downloaded, verified, total);
    }

    private static bool HashMatches(byte[] data, string expectedHex) =>
        string.Equals(Convert.ToHexString(SHA256.HashData(data)), expectedHex, StringComparison.OrdinalIgnoreCase);
}
