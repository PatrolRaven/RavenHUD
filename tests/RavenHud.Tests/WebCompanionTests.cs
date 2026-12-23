using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace RavenHud.Tests;

public class WebCompanionTests
{
    [Fact]
    public async Task Server_ServesHtmlStateSse_AndBlocksPathTraversal()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"RavenHud-web-test-{Guid.NewGuid():N}");
        string assetsDir = Path.Combine(tempRoot, "assets");
        string catalogDir = Path.Combine(assetsDir, "catalog");
        Directory.CreateDirectory(catalogDir);
        string iconPath = Path.Combine(catalogDir, "icon_decisive.png");
        await File.WriteAllBytesAsync(iconPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        await File.WriteAllTextAsync(Path.Combine(tempRoot, "secret.txt"), "forbidden");

        MapCatalog mapCatalog = new();
        mapCatalog.EnsureLoaded(FindRecognitionDir());
        MapEntry? midwich = mapCatalog.FindById("midwich-elementary-school");
        Assert.NotNull(midwich);

        KillerCatalog killerCatalog = new();
        killerCatalog.EnsureLoaded(FindRecognitionDir());
        KillerEntry? killer = killerCatalog.FindById("deathslinger");
        Assert.NotNull(killer);

        using WebCompanionServer server = new(mapCatalog);
        Assert.True(server.Start(allowLan: false, startPort: 0, endPort: 0));
        Assert.InRange(server.Port, 1, 65535);
        Assert.StartsWith("http://127.0.0.1:", server.BaseUrl);

        TeamSnapshot snapshot = new(
            IsDemo: false,
            StateKind: LiveStateKind.Ready,
            BadgeText: "АКТУАЛЬНО · 21:00:00",
            SummaryText: "Тестовый матч",
            Rows:
            [
                new PlayerRow(
                    1,
                    false,
                    [
                        new PerkSlot(PerkSlotState.Perk, "Decisive Strike", [], "ds", 0.92),
                        new PerkSlot(PerkSlotState.Empty, null, [], null, 0),
                        new PerkSlot(PerkSlotState.Unknown, null, [], null, 0),
                        new PerkSlot(PerkSlotState.Perk, "Dead Hard", [], "dh", 0.91)
                    ],
                    "Meg Thomas",
                    "PlayerOne")
            ],
            UpdatedAt: DateTime.UtcNow,
            KillerId: killer!.Id);

        server.PublishState(
            snapshot: snapshot,
            killer: killer,
            map: midwich,
            customMapImagePath: null,
            mapAutoDetected: true,
            mapRotationDegrees: 90,
            mapShowClockDial: true,
            introBoostActive: true,
            russianNames: true,
            highlightKeyPerks: true,
            playerLabelMode: "Both",
            assetsDir: assetsDir,
            mapsDir: null,
            resolveIconPath: s => s.Name == "Decisive Strike" ? iconPath : null,
            translatePerkName: n => n == "Decisive Strike" ? "Осколок решимости" : n);

        try
        {
            using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(5) };

            // 1. GET / -> 200 HTML
            HttpResponseMessage rootRes = await http.GetAsync(server.BaseUrl);
            Assert.Equal(HttpStatusCode.OK, rootRes.StatusCode);
            Assert.Equal("text/html", rootRes.Content.Headers.ContentType?.MediaType);
            string html = await rootRes.Content.ReadAsStringAsync();
            Assert.Contains("RavenHUD", html);
            Assert.Contains("/events", html);

            // 2. GET /api/state -> 200 JSON with killer, map, perks, tacticalTag, introBoost
            HttpResponseMessage stateRes = await http.GetAsync($"{server.BaseUrl}api/state");
            Assert.Equal(HttpStatusCode.OK, stateRes.StatusCode);
            string stateJson = await stateRes.Content.ReadAsStringAsync();
            using (JsonDocument doc = JsonDocument.Parse(stateJson))
            {
                JsonElement root = doc.RootElement;
                Assert.True(root.GetProperty("introBoost").GetBoolean());
                Assert.Equal("Стрелок", root.GetProperty("killer").GetProperty("nameRu").GetString());
                Assert.Equal("midwich-elementary-school", root.GetProperty("map").GetProperty("id").GetString());
                Assert.Equal(90, root.GetProperty("map").GetProperty("rotationDegrees").GetInt32());

                JsonElement firstSlot = root.GetProperty("rows")[0].GetProperty("slots")[0];
                Assert.Equal("Decisive Strike", firstSlot.GetProperty("nameEn").GetString());
                Assert.Equal("ОСК", firstSlot.GetProperty("tacticalTag").GetString());
                Assert.Equal("/assets/perk/icon_decisive.png", firstSlot.GetProperty("iconUrl").GetString());
            }

            // 3. Valid perk icon asset -> 200 OK
            HttpResponseMessage validIconRes = await http.GetAsync($"{server.BaseUrl}assets/perk/icon_decisive.png");
            Assert.Equal(HttpStatusCode.OK, validIconRes.StatusCode);
            byte[] iconBytes = await validIconRes.Content.ReadAsByteArrayAsync();
            Assert.Equal(8, iconBytes.Length);

            // 4. Path traversal attempts -> 400 or 404 (raw TCP socket + URL-encoded)
            int rawStatus = await SendRawHttpGetStatusAsync("127.0.0.1", server.Port, "/assets/perk/../../windows.ini");
            Assert.True(rawStatus is 400 or 404, $"Expected 400 or 404, got {rawStatus}");

            HttpResponseMessage encodedTraversal = await http.GetAsync($"{server.BaseUrl}assets/perk/%2e%2e%2f%2e%2e%2fsecret.txt");
            Assert.True(encodedTraversal.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound);

            // 5. SSE /events initial data frame + live push on PublishState
            using HttpRequestMessage sseReq = new(HttpMethod.Get, $"{server.BaseUrl}events");
            using HttpResponseMessage sseRes = await http.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, sseRes.StatusCode);
            Assert.Equal("text/event-stream", sseRes.Content.Headers.ContentType?.MediaType);
            await using Stream sseStream = await sseRes.Content.ReadAsStreamAsync();
            using StreamReader reader = new(sseStream, Encoding.UTF8);
            string? dataLine = await reader.ReadLineAsync();
            Assert.NotNull(dataLine);
            Assert.StartsWith("data: ", dataLine);
            Assert.Contains("midwich-elementary-school", dataLine);
            await reader.ReadLineAsync(); // blank separator line

            // Push state update -> verify SSE receives updated payload immediately
            TeamSnapshot updatedSnap = snapshot with { BadgeText = "ОБНОВЛЕНО_SSE" };
            server.PublishState(
                snapshot: updatedSnap,
                killer: killer,
                map: midwich,
                customMapImagePath: null,
                mapAutoDetected: true,
                mapRotationDegrees: 180,
                mapShowClockDial: false,
                introBoostActive: false,
                russianNames: true,
                highlightKeyPerks: true,
                playerLabelMode: "Both",
                assetsDir: assetsDir,
                mapsDir: null,
                resolveIconPath: s => s.Name == "Decisive Strike" ? iconPath : null,
                translatePerkName: n => n);
            string? pushedLine = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(pushedLine);
            Assert.Contains("ОБНОВЛЕНО_SSE", pushedLine);

            // 6. Dispose cleanly releases port
            int usedPort = server.Port;
            server.Dispose();
            Assert.False(server.IsRunning);

            using TcpListener rebind = new(IPAddress.Loopback, usedPort);
            rebind.Start();
            rebind.Stop();
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task<int> SendRawHttpGetStatusAsync(string host, int port, string rawPath)
    {
        using TcpClient tcp = new();
        await tcp.ConnectAsync(host, port);
        await using NetworkStream stream = tcp.GetStream();
        byte[] req = Encoding.ASCII.GetBytes($"GET {rawPath} HTTP/1.1\r\nHost: {host}:{port}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(req);
        await stream.FlushAsync();

        using StreamReader reader = new(stream, Encoding.ASCII);
        string? statusLine = await reader.ReadLineAsync();
        Assert.NotNull(statusLine);
        string[] parts = statusLine!.Split(' ');
        return int.Parse(parts[1]);
    }

    private static string FindRecognitionDir()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, "recognition");
            if (File.Exists(Path.Combine(candidate, "maps-catalog.json")))
                return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("recognition directory not found");
    }
}
