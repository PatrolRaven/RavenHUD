using System.IO;
using System.Net.Http;

namespace RavenHud;

internal static class MapPackDownloader
{
    private const string RawBaseUrl = "https://raw.githubusercontent.com/LucaFontanot/dbd-map-overlay/master/";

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

    public static int ExpectedCount => Hens333Paths.Length;

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        HttpClient c = new() { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("RavenHUD/1.4");
        return c;
    }

    public static async Task<(int Downloaded, int Existing, int Total)> EnsureHens333MapsAsync(
        string mapsDir,
        IProgress<(int done, int total)>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(mapsDir);
        int total = Hens333Paths.Length;
        int downloaded = 0;
        int existing = 0;
        int done = 0;

        using SemaphoreSlim sem = new(4);
        List<Task> tasks = [];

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

                    if (File.Exists(target) && new FileInfo(target).Length > 1024)
                    {
                        Interlocked.Increment(ref existing);
                    }
                    else
                    {
                        string encodedPath = string.Join("/", relPath.Split('/').Select(Uri.EscapeDataString));
                        byte[] bytes = await Http.GetByteArrayAsync(RawBaseUrl + encodedPath, ct);
                        await File.WriteAllBytesAsync(target, bytes, ct);
                        Interlocked.Increment(ref downloaded);
                    }

                    int cur = Interlocked.Increment(ref done);
                    progress?.Report((cur, total));
                }
                finally
                {
                    sem.Release();
                }
            }, ct));
        }

        await Task.WhenAll(tasks);
        return (downloaded, existing, total);
    }
}
