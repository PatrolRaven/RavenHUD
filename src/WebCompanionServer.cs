using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading.Channels;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RavenHud;

internal sealed class WebCompanionServer : IDisposable
{
    internal const int DefaultPortStart = 27410;
    internal const int DefaultPortEnd = 27420;
    private static readonly TimeSpan SseKeepAliveInterval = TimeSpan.FromSeconds(20);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.Cyrillic)
    };

    private static readonly string[] VirtualAdapterKeywords =
    [
        "vethernet", "hyper-v", "wsl", "vmware", "virtualbox", "virtual",
        "loopback", "npcap", "tap-", "wireguard", "zerotier", "tailscale",
        "hamachi", "docker", "bluetooth", "tunnel", "teredo", "isatap"
    ];

    private static readonly HashSet<string> AllowedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".webp", ".png", ".jpg", ".jpeg"
    };

    private sealed class SseClient : IDisposable
    {
        private readonly TcpClient tcp;
        private readonly Channel<string> channel;
        private int closed;

        internal SseClient(long id, TcpClient tcp)
        {
            Id = id;
            this.tcp = tcp;
            channel = Channel.CreateBounded<string>(new BoundedChannelOptions(16)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });
        }

        internal long Id { get; }
        internal ChannelReader<string> Reader => channel.Reader;

        internal bool TryEnqueue(string payload) =>
            Volatile.Read(ref closed) == 0 && channel.Writer.TryWrite(payload);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0)
                return;
            channel.Writer.TryComplete();
            try { tcp.Close(); } catch { }
            try { tcp.Dispose(); } catch { }
        }
    }

    private sealed record CachedMapFrames(long LastWriteUtcTicks, byte[][] PngFrames);

    private readonly MapCatalog mapCatalog;
    private readonly object stateSync = new();
    private readonly ConcurrentDictionary<long, SseClient> sseClients = new();
    private readonly ConcurrentDictionary<string, CachedMapFrames> mapFrameCache = new(StringComparer.OrdinalIgnoreCase);

    private TcpListener? listener;
    private CancellationTokenSource? serverCts;
    private Task? acceptTask;
    private long nextClientId;
    private string? catalogDir;
    private string? customMapsDir;
    private string currentStateJson = BuildInitialEmptyJson();
    private byte[] currentStateBytes = Encoding.UTF8.GetBytes(BuildInitialEmptyJson());
    private int disposed;

    internal WebCompanionServer(MapCatalog mapCatalog)
    {
        this.mapCatalog = mapCatalog;
    }

    internal bool IsRunning => listener is not null;
    internal bool AllowLan { get; private set; }
    internal int Port { get; private set; }
    internal string BaseUrl { get; private set; } = "";

    internal bool Start(bool allowLan, int startPort = DefaultPortStart, int endPort = DefaultPortEnd, IPAddress? bindOverride = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        Stop();

        IPAddress bindAddr = bindOverride ?? (allowLan ? IPAddress.Any : IPAddress.Loopback);
        TcpListener? bound = null;
        int boundPort = 0;

        if (startPort == 0)
        {
            TcpListener probe = new(bindAddr, 0);
            probe.Start();
            bound = probe;
            boundPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        else
        {
            for (int p = startPort; p <= endPort; p++)
            {
                TcpListener candidate = new(bindAddr, p);
                try
                {
                    candidate.Start();
                    bound = candidate;
                    boundPort = p;
                    break;
                }
                catch (SocketException)
                {
                    try { candidate.Stop(); } catch { }
                }
            }
        }

        if (bound is null)
            return false;

        string hostForUrl = allowLan && bindOverride is null
            ? ResolvePreferredLanIpv4() ?? "localhost"
            : "127.0.0.1";

        AllowLan = allowLan;
        Port = boundPort;
        BaseUrl = $"http://{hostForUrl}:{boundPort}/";
        listener = bound;
        serverCts = new CancellationTokenSource();
        CancellationToken ct = serverCts.Token;
        acceptTask = Task.Run(() => AcceptLoopAsync(bound, ct), ct);
        return true;
    }

    internal void Stop()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref serverCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        TcpListener? current = Interlocked.Exchange(ref listener, null);
        if (current is not null)
        {
            try { current.Stop(); } catch { }
        }

        foreach (KeyValuePair<long, SseClient> pair in sseClients)
        {
            if (sseClients.TryRemove(pair.Key, out SseClient? client))
                client.Dispose();
        }

        Task? task = Interlocked.Exchange(ref acceptTask, null);
        if (task is not null)
        {
            try { task.Wait(TimeSpan.FromMilliseconds(350)); } catch { }
        }

        Port = 0;
        BaseUrl = "";
    }

    internal void PublishState(
        TeamSnapshot snapshot,
        KillerEntry? killer,
        MapEntry? map,
        string? customMapImagePath,
        bool mapAutoDetected,
        int mapRotationDegrees,
        bool mapShowClockDial,
        bool introBoostActive,
        bool russianNames,
        bool highlightKeyPerks,
        string playerLabelMode,
        string? assetsDir,
        string? mapsDir,
        Func<PerkSlot, string?>? resolveIconPath,
        Func<string, string>? translatePerkName)
    {
        string? resolvedCatalog = !string.IsNullOrWhiteSpace(assetsDir)
            ? Path.GetFullPath(Path.Combine(assetsDir, "catalog"))
            : null;
        string? resolvedMapsDir = MapCatalog.ResolveMapsDirectory(mapsDir);

        string[] mapFrameUrls = [];
        if (map is not null && !string.IsNullOrWhiteSpace(customMapImagePath) && File.Exists(customMapImagePath))
        {
            byte[][]? extracted = GetOrExtractMapPngFrames(customMapImagePath);
            if (extracted is { Length: >= 2 })
            {
                string escId = Uri.EscapeDataString(map.Id);
                mapFrameUrls = Enumerable.Range(0, extracted.Length)
                    .Select(i => $"/assets/map/{escId}/frame/{i}")
                    .ToArray();
            }
            else
            {
                mapFrameUrls = [$"/assets/map/{Uri.EscapeDataString(map.Id)}"];
            }
        }

        var stateObj = new
        {
            updatedAt = (snapshot.UpdatedAt ?? DateTime.UtcNow).ToUniversalTime().ToString("O"),
            isDemo = snapshot.IsDemo,
            stateKind = snapshot.StateKind.ToString(),
            badgeText = snapshot.BadgeText,
            summaryText = snapshot.SummaryText,
            russianNames,
            highlightKeyPerks,
            playerLabelMode,
            introBoost = introBoostActive,
            killer = killer is null ? null : new
            {
                id = killer.Id,
                nameEn = killer.NameEn,
                nameRu = killer.NameRu,
                speed = killer.Speed,
                terrorRadius = killer.TerrorRadius,
                tipRu = killer.TipRu
            },
            map = map is null ? null : new
            {
                id = map.Id,
                nameEn = map.NameEn,
                nameRu = map.NameRu,
                realmEn = map.RealmEn,
                realmRu = map.RealmRu,
                anchor12Ru = map.Anchor12Ru,
                notesRu = map.NotesRu,
                shape = map.Shape,
                mainPos = map.MainPos,
                shackPos = map.ShackPos,
                rotationDegrees = mapRotationDegrees,
                showClockDial = mapShowClockDial,
                autoDetected = mapAutoDetected,
                frameUrls = mapFrameUrls
            },
            rows = snapshot.Rows.Select(row => new
            {
                rowNumber = row.RowNumber,
                inferred = row.Inferred,
                characterName = row.CharacterName,
                playerName = row.PlayerName,
                slots = row.Slots.Select(slot =>
                {
                    PerkCategory cat = PerkCategories.Classify(slot);
                    string? accent = PerkCategories.AccentColor(cat);
                    string? tag = PerkCategories.TacticalTag(slot);
                    string? localIcon = resolveIconPath?.Invoke(slot);
                    string? iconUrl = !string.IsNullOrWhiteSpace(localIcon) && File.Exists(localIcon)
                        ? $"/assets/perk/{Uri.EscapeDataString(Path.GetFileName(localIcon))}"
                        : null;
                    string enName = slot.State switch
                    {
                        PerkSlotState.Perk => slot.Name ?? "",
                        PerkSlotState.Candidate when slot.CanonicalAlias is not null => slot.CanonicalAlias,
                        PerkSlotState.Candidate when slot.CandidateNames.Length > 0 => string.Join(" / ", slot.CandidateNames),
                        _ => ""
                    };
                    string ruName = slot.FormatTitle(translatePerkName);
                    return new
                    {
                        state = slot.State.ToString(),
                        nameEn = enName,
                        nameRu = ruName,
                        displayTitle = slot.FormatTitle(n => translatePerkName?.Invoke(n) ?? n),
                        shortLabel = slot.FormatShortLabel(n => translatePerkName?.Invoke(n) ?? n),
                        category = cat.ToString(),
                        accentColor = accent,
                        tacticalTag = tag,
                        iconUrl
                    };
                }).ToArray()
            }).ToArray()
        };

        string json = JsonSerializer.Serialize(stateObj, JsonOptions);
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        bool changed;
        lock (stateSync)
        {
            catalogDir = resolvedCatalog;
            customMapsDir = resolvedMapsDir;
            changed = !string.Equals(currentStateJson, json, StringComparison.Ordinal);
            currentStateJson = json;
            currentStateBytes = bytes;
        }

        if (changed && !sseClients.IsEmpty)
        {
            foreach (SseClient client in sseClients.Values)
                client.TryEnqueue(json);
        }
    }

    internal static string? ResolvePreferredLanIpv4()
    {
        try
        {
            var candidates = new List<(string Ip, int Score)>();
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                string desc = $"{nic.Name} {nic.Description}".ToLowerInvariant();
                if (VirtualAdapterKeywords.Any(k => desc.Contains(k, StringComparison.Ordinal)))
                    continue;

                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); }
                catch { continue; }

                bool hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(g.Address));

                foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    byte[] b = uni.Address.GetAddressBytes();
                    if (b[0] == 127 || (b[0] == 169 && b[1] == 254))
                        continue; // Loopback or APIPA link-local

                    int subnetScore = (b[0] == 192 && b[1] == 168) ? 30
                        : b[0] == 10 ? 20
                        : (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ? 15
                        : 0;
                    if (subnetScore == 0)
                        continue;

                    int nicScore = nic.NetworkInterfaceType switch
                    {
                        NetworkInterfaceType.Wireless80211 => 12,
                        NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet => 10,
                        _ => 2
                    };
                    int gwScore = hasGateway ? 20 : 0;
                    candidates.Add((uni.Address.ToString(), subnetScore + nicScore + gwScore));
                }
            }

            return candidates.OrderByDescending(c => c.Score).Select(c => c.Ip).FirstOrDefault();
        }
        catch (Exception ex)
        {
            AppLogger.LogRateLimited("web-lan-ip", "Не удалось определить локальный LAN IPv4.", ex);
            return null;
        }
    }

    private async Task AcceptLoopAsync(TcpListener activeListener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await activeListener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        bool handedOffToSse = false;
        try
        {
            client.NoDelay = true;
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            NetworkStream stream = client.GetStream();

            string? requestLine = await ReadHttpHeaderBlockAsync(stream, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(requestLine))
            {
                await WriteStatusAsync(stream, 400, "Bad Request", "Invalid HTTP request.", ct).ConfigureAwait(false);
                return;
            }

            string[] parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                await WriteStatusAsync(stream, 400, "Bad Request", "Malformed request line.", ct).ConfigureAwait(false);
                return;
            }

            string method = parts[0].ToUpperInvariant();
            string rawTarget = parts[1];
            if (method is not ("GET" or "HEAD"))
            {
                await WriteStatusAsync(stream, 405, "Method Not Allowed", "Read-only server: only GET is allowed.", ct).ConfigureAwait(false);
                return;
            }

            int qIdx = rawTarget.IndexOf('?');
            string rawPath = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;

            if (rawPath == "/" || rawPath == "/index.html")
            {
                await WriteBytesAsync(stream, 200, "OK", "text/html; charset=utf-8", CompanionHtmlBytes, method == "HEAD", ct).ConfigureAwait(false);
                return;
            }

            if (rawPath == "/api/state")
            {
                byte[] jsonBytes;
                lock (stateSync)
                    jsonBytes = currentStateBytes;
                await WriteBytesAsync(stream, 200, "OK", "application/json; charset=utf-8", jsonBytes, method == "HEAD", ct).ConfigureAwait(false);
                return;
            }

            if (rawPath == "/events" && method == "GET")
            {
                handedOffToSse = true;
                await HandleSseClientAsync(client, stream, ct).ConfigureAwait(false);
                return;
            }

            if (rawPath.StartsWith("/assets/perk/", StringComparison.Ordinal))
            {
                string rawKey = rawPath["/assets/perk/".Length..];
                await HandlePerkAssetAsync(stream, rawKey, method == "HEAD", ct).ConfigureAwait(false);
                return;
            }

            if (rawPath.StartsWith("/assets/map/", StringComparison.Ordinal))
            {
                string rest = rawPath["/assets/map/".Length..];
                await HandleMapAssetAsync(stream, rest, method == "HEAD", ct).ConfigureAwait(false);
                return;
            }

            await WriteStatusAsync(stream, 404, "Not Found", "Not found.", ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
        catch (Exception ex)
        {
            AppLogger.LogRateLimited("web-companion-client", "Ошибка обработки HTTP-запроса веб-компаньона.", ex);
        }
        finally
        {
            if (!handedOffToSse)
            {
                try { client.Dispose(); } catch { }
            }
        }
    }

    private async Task HandleSseClientAsync(TcpClient tcp, NetworkStream stream, CancellationToken ct)
    {
        long id = Interlocked.Increment(ref nextClientId);
        SseClient sseClient = new(id, tcp);
        sseClients[id] = sseClient;
        try
        {
            string headers =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: text/event-stream; charset=utf-8\r\n" +
                "Cache-Control: no-cache, no-transform\r\n" +
                "Connection: close\r\n" +
                "X-Accel-Buffering: no\r\n" +
                "Access-Control-Allow-Origin: *\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
            await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);

            string initialJson;
            lock (stateSync)
                initialJson = currentStateJson;
            await WriteSseEventAsync(stream, initialJson, ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                using CancellationTokenSource pingTimerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pingTimerCts.CancelAfter(SseKeepAliveInterval);
                try
                {
                    if (!await sseClient.Reader.WaitToReadAsync(pingTimerCts.Token).ConfigureAwait(false))
                        break;

                    while (sseClient.Reader.TryRead(out string? nextJson))
                    {
                        await WriteSseEventAsync(stream, nextJson, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    byte[] pingBytes = Encoding.ASCII.GetBytes(": ping\n\n");
                    await stream.WriteAsync(pingBytes, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
        finally
        {
            sseClients.TryRemove(id, out _);
            sseClient.Dispose();
        }
    }

    private static async Task WriteSseEventAsync(NetworkStream stream, string jsonPayload, CancellationToken ct)
    {
        byte[] payload = Encoding.UTF8.GetBytes($"data: {jsonPayload}\n\n");
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task HandlePerkAssetAsync(NetworkStream stream, string rawKey, bool headOnly, CancellationToken ct)
    {
        if (!TryValidateSingleSegmentKey(rawKey, out string fileName))
        {
            await WriteStatusAsync(stream, 400, "Bad Request", "Invalid asset key.", ct).ConfigureAwait(false);
            return;
        }

        string? activeCatalogDir;
        lock (stateSync)
            activeCatalogDir = catalogDir;

        if (string.IsNullOrWhiteSpace(activeCatalogDir) || !Directory.Exists(activeCatalogDir))
        {
            await WriteStatusAsync(stream, 404, "Not Found", "Catalog unavailable.", ct).ConfigureAwait(false);
            return;
        }

        string fullRoot = Path.GetFullPath(activeCatalogDir);
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        string candidate = Path.GetFullPath(Path.Combine(fullRoot, fileName));
        if (!candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate))
        {
            await WriteStatusAsync(stream, 404, "Not Found", "Asset not found.", ct).ConfigureAwait(false);
            return;
        }

        byte[] data = await File.ReadAllBytesAsync(candidate, ct).ConfigureAwait(false);
        string contentType = DetectImageContentType(candidate, data);
        await WriteBytesAsync(stream, 200, "OK", contentType, data, headOnly, ct).ConfigureAwait(false);
    }

    private async Task HandleMapAssetAsync(NetworkStream stream, string rest, bool headOnly, CancellationToken ct)
    {
        string[] segs = rest.Split('/', StringSplitOptions.None);
        string rawMapId;
        int? frameIndex = null;

        if (segs.Length == 1)
        {
            rawMapId = segs[0];
        }
        else if (segs.Length == 3 && segs[1] == "frame")
        {
            rawMapId = segs[0];
            if (!int.TryParse(segs[2], out int idx) || idx < 0 || idx > 16)
            {
                await WriteStatusAsync(stream, 400, "Bad Request", "Invalid frame index.", ct).ConfigureAwait(false);
                return;
            }
            frameIndex = idx;
        }
        else
        {
            await WriteStatusAsync(stream, 400, "Bad Request", "Invalid map route.", ct).ConfigureAwait(false);
            return;
        }

        if (!TryValidateMapId(rawMapId, out string mapId))
        {
            await WriteStatusAsync(stream, 400, "Bad Request", "Invalid map id.", ct).ConfigureAwait(false);
            return;
        }

        MapEntry? map = mapCatalog.FindById(mapId);
        if (map is null)
        {
            await WriteStatusAsync(stream, 404, "Not Found", "Map not found.", ct).ConfigureAwait(false);
            return;
        }

        string? mapsDir;
        lock (stateSync)
            mapsDir = customMapsDir;

        string? mapFile = mapCatalog.ResolveCustomMapImage(map, mapsDir);
        if (string.IsNullOrWhiteSpace(mapFile) || !File.Exists(mapFile))
        {
            await WriteStatusAsync(stream, 404, "Not Found", "Map image not found.", ct).ConfigureAwait(false);
            return;
        }

        if (frameIndex.HasValue)
        {
            byte[][]? frames = GetOrExtractMapPngFrames(mapFile);
            if (frames is null || frameIndex.Value >= frames.Length)
            {
                await WriteStatusAsync(stream, 404, "Not Found", "Map frame not found.", ct).ConfigureAwait(false);
                return;
            }
            await WriteBytesAsync(stream, 200, "OK", "image/png", frames[frameIndex.Value], headOnly, ct).ConfigureAwait(false);
            return;
        }

        byte[] data = await File.ReadAllBytesAsync(mapFile, ct).ConfigureAwait(false);
        string contentType = DetectImageContentType(mapFile, data);
        await WriteBytesAsync(stream, 200, "OK", contentType, data, headOnly, ct).ConfigureAwait(false);
    }

    private byte[][]? GetOrExtractMapPngFrames(string mapFilePath)
    {
        try
        {
            long ticks = File.GetLastWriteTimeUtc(mapFilePath).Ticks;
            if (mapFrameCache.TryGetValue(mapFilePath, out CachedMapFrames? cached) && cached.LastWriteUtcTicks == ticks)
                return cached.PngFrames;

            using FileStream fs = File.OpenRead(mapFilePath);
            BitmapDecoder decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count < 2)
            {
                byte[][] empty = [];
                mapFrameCache[mapFilePath] = new CachedMapFrames(ticks, empty);
                return empty;
            }

            int canvasW = decoder.Frames[0].PixelWidth;
            int canvasH = decoder.Frames[0].PixelHeight;
            if (canvasW <= 0 || canvasH <= 0)
                return [];

            int stride = canvasW * 4;
            byte[] canvas = new byte[stride * canvasH];
            List<(byte[] Pixels, int Delay)> held = [];

            for (int i = 0; i < decoder.Frames.Count; i++)
            {
                BitmapFrame frame = decoder.Frames[i];
                int left = 0, top = 0, delay = 0, disposal = 0;
                if (frame.Metadata is BitmapMetadata meta)
                {
                    left = ReadMetaInt(meta, "/imgdesc/Left");
                    top = ReadMetaInt(meta, "/imgdesc/Top");
                    delay = ReadMetaInt(meta, "/grctlext/Delay");
                    disposal = ReadMetaInt(meta, "/grctlext/Disposal");
                }

                byte[] savedBeforeFrame = disposal == 2 ? (byte[])canvas.Clone() : [];
                FormatConvertedBitmap bgra = new(frame, PixelFormats.Bgra32, null, 0);
                int fw = bgra.PixelWidth;
                int fh = bgra.PixelHeight;
                int fStride = fw * 4;
                byte[] fPixels = new byte[fStride * fh];
                bgra.CopyPixels(fPixels, fStride, 0);

                for (int y = 0; y < fh; y++)
                {
                    int dy = top + y;
                    if (dy < 0 || dy >= canvasH) continue;
                    for (int x = 0; x < fw; x++)
                    {
                        int dx = left + x;
                        if (dx < 0 || dx >= canvasW) continue;
                        int sIdx = y * fStride + x * 4;
                        byte a = fPixels[sIdx + 3];
                        if (a == 0) continue;
                        int dIdx = dy * stride + dx * 4;
                        if (a == 255)
                        {
                            canvas[dIdx] = fPixels[sIdx];
                            canvas[dIdx + 1] = fPixels[sIdx + 1];
                            canvas[dIdx + 2] = fPixels[sIdx + 2];
                            canvas[dIdx + 3] = 255;
                        }
                        else
                        {
                            int invA = 255 - a;
                            canvas[dIdx] = (byte)((fPixels[sIdx] * a + canvas[dIdx] * invA) / 255);
                            canvas[dIdx + 1] = (byte)((fPixels[sIdx + 1] * a + canvas[dIdx + 1] * invA) / 255);
                            canvas[dIdx + 2] = (byte)((fPixels[sIdx + 2] * a + canvas[dIdx + 2] * invA) / 255);
                            canvas[dIdx + 3] = (byte)Math.Min(255, a + (canvas[dIdx + 3] * invA) / 255);
                        }
                    }
                }

                if (delay >= 50)
                    held.Add(((byte[])canvas.Clone(), delay));

                if (disposal == 2 && savedBeforeFrame.Length == canvas.Length)
                    canvas = savedBeforeFrame;
            }

            List<byte[]> selected = held.Select(h => h.Pixels).Take(2).ToList();
            if (selected.Count < 2)
                return [];

            byte[][] pngs = selected.Select(px => EncodeBgraToPng(px, canvasW, canvasH, maxDim: 520)).ToArray();
            mapFrameCache[mapFilePath] = new CachedMapFrames(ticks, pngs);
            return pngs;
        }
        catch (Exception ex)
        {
            AppLogger.LogRateLimited("web-map-frames", $"Не удалось извлечь кадры карты ({mapFilePath}).", ex);
            return null;
        }
    }

    private static byte[] EncodeBgraToPng(byte[] bgra, int width, int height, int maxDim)
    {
        BitmapSource src = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, width * 4);
        int maxSide = Math.Max(width, height);
        if (maxSide > maxDim)
        {
            double scale = (double)maxDim / maxSide;
            src = new TransformedBitmap(src, new ScaleTransform(scale, scale));
        }
        src.Freeze();
        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(src));
        using MemoryStream ms = new();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static int ReadMetaInt(BitmapMetadata meta, string query)
    {
        try
        {
            object? val = meta.GetQuery(query);
            return val is null ? 0 : Convert.ToInt32(val);
        }
        catch
        {
            return 0;
        }
    }

    private static bool TryValidateSingleSegmentKey(string rawKey, out string decoded)
    {
        decoded = "";
        if (string.IsNullOrWhiteSpace(rawKey) || rawKey.IndexOfAny(['/', '\\']) >= 0)
            return false;

        try { decoded = Uri.UnescapeDataString(rawKey); }
        catch { return false; }

        if (string.IsNullOrWhiteSpace(decoded)
            || decoded.Contains("..", StringComparison.Ordinal)
            || decoded.IndexOfAny(['/', '\\', ':', '\0']) >= 0
            || !string.Equals(decoded, Path.GetFileName(decoded), StringComparison.Ordinal))
            return false;

        string ext = Path.GetExtension(decoded);
        return AllowedImageExtensions.Contains(ext);
    }

    private static bool TryValidateMapId(string rawId, out string decoded)
    {
        decoded = "";
        if (string.IsNullOrWhiteSpace(rawId) || rawId.IndexOfAny(['/', '\\']) >= 0)
            return false;

        try { decoded = Uri.UnescapeDataString(rawId); }
        catch { return false; }

        return !string.IsNullOrWhiteSpace(decoded)
               && !decoded.Contains("..", StringComparison.Ordinal)
               && decoded.IndexOfAny(['/', '\\', ':', '\0']) < 0;
    }

    private static string DetectImageContentType(string path, byte[] data)
    {
        if (data.Length >= 4 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F')
            return "image/gif";

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => "application/octet-stream"
        };
    }

    private static async Task<string?> ReadHttpHeaderBlockAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read <= 0)
                break;
            total += read;
            if (IndexOfHeaderEnd(buffer, total) >= 0)
                break;
        }
        if (total == 0)
            return null;

        string raw = Encoding.ASCII.GetString(buffer, 0, total);
        int lineEnd = raw.IndexOf('\n');
        return (lineEnd >= 0 ? raw[..lineEnd] : raw).TrimEnd('\r', '\n');
    }

    private static int IndexOfHeaderEnd(byte[] buf, int len)
    {
        for (int i = 0; i <= len - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteStatusAsync(NetworkStream stream, int code, string reason, string bodyText, CancellationToken ct)
    {
        byte[] body = Encoding.UTF8.GetBytes(bodyText);
        await WriteBytesAsync(stream, code, reason, "text/plain; charset=utf-8", body, headOnly: false, ct).ConfigureAwait(false);
    }

    private static async Task WriteBytesAsync(
        NetworkStream stream,
        int code,
        string reason,
        string contentType,
        byte[] body,
        bool headOnly,
        CancellationToken ct)
    {
        string headers =
            $"HTTP/1.1 {code} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-cache\r\n" +
            "Connection: close\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (!headOnly && body.Length > 0)
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string BuildInitialEmptyJson() =>
        JsonSerializer.Serialize(new
        {
            updatedAt = DateTime.UtcNow.ToString("O"),
            isDemo = true,
            stateKind = "Demo",
            badgeText = "ДЕМО",
            summaryText = "Четыре игрока и тестовые значки перков.",
            russianNames = true,
            highlightKeyPerks = true,
            playerLabelMode = "Both",
            introBoost = false,
            killer = (object?)null,
            map = (object?)null,
            rows = Array.Empty<object>()
        }, JsonOptions);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        Stop();
    }

    private static readonly byte[] CompanionHtmlBytes = Encoding.UTF8.GetBytes(CompanionHtml);

    private const string CompanionHtml = """
<!DOCTYPE html>
<html lang="ru">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover"/>
<title>RavenHUD · Веб-компаньон</title>
<style>
  :root {
    --bg: #0f1114;
    --panel: #171a1f;
    --card: #1d2128;
    --line: #2d323b;
    --ink: #f4efe6;
    --muted: #9fa4ad;
    --accent: #efc388;
    --ready: #7fd9a8;
    --warn: #f2b65a;
    --err: #e07a5f;
    --anti: #e56b6f;
    --exh: #f4c95d;
    --sup: #6ad49b;
  }
  * { box-sizing: border-box; margin: 0; padding: 0; }
  body {
    background: radial-gradient(circle at top right, #1b222a 0%, var(--bg) 55%);
    color: var(--ink);
    font-family: "Segoe UI", system-ui, -apple-system, sans-serif;
    min-height: 100vh;
    padding: 12px 14px 20px;
  }
  .topbar {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    background: var(--panel);
    border: 1px solid var(--line);
    border-radius: 10px;
    padding: 10px 14px;
    margin-bottom: 12px;
  }
  .brand { display: flex; align-items: center; gap: 10px; min-width: 0; }
  .dot { width: 9px; height: 9px; border-radius: 50%; background: var(--accent); flex-shrink: 0; }
  .title { font-weight: 700; font-size: 15px; letter-spacing: .3px; }
  .badge {
    font-size: 11px; font-weight: 700; padding: 3px 8px; border-radius: 999px;
    background: #272b33; color: var(--accent); border: 1px solid #3c414d;
  }
  .summary { color: var(--muted); font-size: 12.5px; margin-top: 2px; word-break: break-word; }
  .conn { font-size: 11.5px; color: var(--muted); display: flex; align-items: center; gap: 6px; }
  .conn-dot { width: 7px; height: 7px; border-radius: 50%; background: var(--warn); }
  .conn-dot.ok { background: var(--ready); }

  .layout {
    display: grid;
    grid-template-columns: minmax(0, 1.65fr) minmax(280px, 1fr);
    gap: 12px;
    align-items: start;
  }
  @media (max-width: 860px) {
    .layout { grid-template-columns: 1fr; }
  }

  .killer-card {
    display: none;
    background: linear-gradient(90deg, rgba(66,22,30,.92), rgba(34,19,24,.92));
    border: 1px solid #c95b66;
    border-radius: 10px;
    padding: 10px 13px;
    margin-bottom: 12px;
  }
  .killer-card.show { display: block; }
  .killer-head { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin-bottom: 4px; }
  .killer-name { font-weight: 700; font-size: 15px; color: #ffd9dd; }
  .killer-stats { font-size: 12px; font-weight: 600; color: #f2a5ac; }
  .killer-tip { font-size: 12.5px; color: #efe7e8; line-height: 1.35; }

  .team-grid {
    display: grid;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    gap: 10px;
  }
  @media (max-width: 620px) {
    .team-grid { grid-template-columns: 1fr; }
  }

  .player-card {
    background: var(--panel);
    border: 1px solid var(--line);
    border-radius: 10px;
    padding: 10px 11px;
  }
  .player-head {
    display: flex; align-items: baseline; justify-content: space-between;
    gap: 8px; margin-bottom: 9px;
  }
  .player-name { font-weight: 700; font-size: 13.5px; color: var(--ink); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .player-sub { font-size: 11.5px; color: var(--muted); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }

  .perks-row {
    display: grid;
    grid-template-columns: repeat(4, minmax(0, 1fr));
    gap: 6px;
  }
  .perk-cell {
    display: flex; flex-direction: column; align-items: center; gap: 4px;
    background: var(--card);
    border: 1px solid #2b303a;
    border-radius: 8px;
    padding: 6px 4px;
    position: relative;
    min-width: 0;
  }
  .perk-cell.cat-AntiTunnel { border-color: rgba(229,107,111,.78); background: rgba(70,28,33,.34); }
  .perk-cell.cat-Exhaustion { border-color: rgba(244,201,93,.78); background: rgba(74,59,24,.32); }
  .perk-cell.cat-Support { border-color: rgba(106,212,155,.78); background: rgba(24,62,44,.32); }

  .perk-icon-wrap {
    width: 46px; height: 46px;
    display: flex; align-items: center; justify-content: center;
    position: relative;
  }
  .perk-icon-wrap img {
    width: 44px; height: 44px; object-fit: contain; display: block;
    filter: drop-shadow(0 2px 4px rgba(0,0,0,.65));
  }
  .perk-placeholder {
    width: 34px; height: 34px;
    border: 1.5px solid #49505e;
    transform: rotate(45deg);
    display: flex; align-items: center; justify-content: center;
    background: #14171c;
  }
  .perk-placeholder span {
    transform: rotate(-45deg);
    font-size: 13px; font-weight: 700; color: var(--muted);
  }
  .tac-badge {
    position: absolute; top: 3px; right: 3px;
    font-size: 9px; font-weight: 800; line-height: 1;
    padding: 2px 3.5px; border-radius: 4px;
    background: rgba(15,17,20,.92); color: var(--ink); border: 1px solid rgba(255,255,255,.25);
  }
  .perk-cell.cat-AntiTunnel .tac-badge { color: #ffb3b5; border-color: var(--anti); }
  .perk-cell.cat-Exhaustion .tac-badge { color: #ffe8a3; border-color: var(--exh); }
  .perk-cell.cat-Support .tac-badge { color: #a7f0c7; border-color: var(--sup); }

  .perk-name {
    font-size: 10.5px; line-height: 1.2; text-align: center; color: #e2ddd4;
    display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical;
    overflow: hidden; word-break: break-word; min-height: 25px;
  }

  .map-panel {
    background: var(--panel);
    border: 1px solid var(--line);
    border-radius: 10px;
    padding: 11px 12px;
  }
  .map-panel.boost {
    border: 1.8px solid #ffcc66;
    box-shadow: 0 0 18px rgba(255,204,102,.18);
  }
  .map-head {
    display: flex; align-items: center; justify-content: space-between; gap: 8px; margin-bottom: 9px;
  }
  .map-title { font-weight: 700; font-size: 14px; }
  .map-realm { font-size: 11.5px; color: var(--muted); }
  .map-pill {
    font-size: 10.5px; font-weight: 700; padding: 2px 7px; border-radius: 5px;
    background: #252931; color: var(--muted); border: 1px solid var(--line); white-space: nowrap;
  }
  .map-pill.start { background: #4b3618; color: #ffe08a; border-color: #ffcc66; }

  .map-frames {
    display: grid;
    grid-template-columns: 1fr;
    gap: 8px;
  }
  .map-frames.dual {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
  @media (max-width: 420px) {
    .map-frames.dual { grid-template-columns: 1fr; }
  }
  .map-frame-box {
    position: relative;
    background: #101215;
    border: 1px solid #2b303a;
    border-radius: 8px;
    aspect-ratio: 1 / 1;
    overflow: hidden;
    display: flex; align-items: center; justify-content: center;
  }
  .map-frame-box img {
    width: 100%; height: 100%; object-fit: contain; display: block;
    transition: transform .2s ease;
  }
  .floor-tag {
    position: absolute; top: 6px; left: 6px; z-index: 2;
    font-size: 11px; font-weight: 800; padding: 2px 6px; border-radius: 4px;
    background: rgba(16,18,21,.9); border: 1px solid #efc388; color: #ffe08a;
  }
  .floor-tag.f2 { border-color: #5dd3d9; color: #8cf0f4; }
  .anchor-box {
    margin-top: 9px;
    background: #13161b;
    border: 1px solid rgba(239,195,136,.42);
    border-radius: 7px;
    padding: 7px 9px;
    font-size: 12px;
    line-height: 1.35;
    color: #f3ede4;
  }
  .anchor-box b { color: #ffcc66; }
  .empty-state {
    background: var(--panel);
    border: 1px dashed var(--line);
    border-radius: 10px;
    padding: 20px;
    text-align: center;
    color: var(--muted);
    font-size: 13px;
  }
</style>
</head>
<body>
  <header class="topbar">
    <div class="brand">
      <span id="statusDot" class="dot"></span>
      <div>
        <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;">
          <span class="title">RavenHUD</span>
          <span id="stateBadge" class="badge">ПОДКЛЮЧЕНИЕ</span>
        </div>
        <div id="summaryText" class="summary">Ожидание данных…</div>
      </div>
    </div>
    <div class="conn">
      <span id="connDot" class="conn-dot"></span>
      <span id="connText">SSE</span>
    </div>
  </header>

  <main class="layout">
    <section>
      <div id="killerCard" class="killer-card">
        <div class="killer-head">
          <span id="killerName" class="killer-name"></span>
          <span id="killerStats" class="killer-stats"></span>
        </div>
        <div id="killerTip" class="killer-tip"></div>
      </div>
      <div id="teamGrid" class="team-grid"></div>
      <div id="teamEmpty" class="empty-state" style="display:none;"></div>
    </section>

    <aside id="mapPanel" class="map-panel" style="display:none;">
      <div class="map-head">
        <div style="min-width:0;">
          <div id="mapTitle" class="map-title"></div>
          <div id="mapRealm" class="map-realm"></div>
        </div>
        <span id="mapPill" class="map-pill">КАРТА</span>
      </div>
      <div id="mapFrames" class="map-frames"></div>
      <div id="mapAnchor" class="anchor-box" style="display:none;"></div>
    </aside>
  </main>

<script>
(function(){
  const el = id => document.getElementById(id);
  const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
  let lastJson = '';
  let sseOk = false;

  function stateColor(kind){
    if (kind === 'Ready') return '#7fd9a8';
    if (kind === 'LowConfidence') return '#f2b65a';
    if (kind === 'Stale' || kind === 'CaptureError') return '#e07a5f';
    if (kind === 'Waiting' || kind === 'Processing') return '#8c96a0';
    return '#efc388';
  }

  function formatPlayer(row, mode){
    const ch = row.characterName || '';
    const pl = row.playerName || '';
    const num = 'Игрок ' + row.rowNumber;
    if (mode === 'Number') return { main: num, sub: '' };
    if (mode === 'Character') return { main: ch || num, sub: '' };
    if (mode === 'Player') return { main: pl || ch || num, sub: '' };
    if (ch && pl) return { main: pl, sub: ch };
    return { main: ch || pl || num, sub: '' };
  }

  function renderClockDialOnlySvg(){
    let dial = '<circle cx="100" cy="100" r="85" fill="none" stroke="rgba(239,195,136,0.34)" stroke-width="1.2"/>';
    for (let h = 1; h <= 12; h++){
      const a = ((h % 12) * 30 - 90) * Math.PI / 180;
      const x = 100 + 85 * Math.cos(a), y = 100 + 85 * Math.sin(a);
      const is12 = h === 12, is6 = h === 6;
      const fill = is12 ? '#4b3618' : is6 ? '#15383e' : '#171a1f';
      const stroke = is12 ? '#ffcc66' : is6 ? '#5dd3d9' : '#4a4f5a';
      const txt = is12 ? '▲12' : String(h);
      const rx = is12 ? 15 : 10;
      dial += `<rect x="${(x-rx).toFixed(1)}" y="${(y-9).toFixed(1)}" width="${rx*2}" height="18" rx="9" fill="${fill}" stroke="${stroke}" stroke-width="1.2"/>`;
      dial += `<text x="${x.toFixed(1)}" y="${(y+3.5).toFixed(1)}" text-anchor="middle" font-size="9.5" font-weight="700" fill="${is12 ? '#ffe08a' : is6 ? '#8cf0f4' : '#e6e1d8'}">${txt}</text>`;
    }
    return `<svg viewBox="0 0 200 200" style="position:absolute;inset:0;width:100%;height:100%;pointer-events:none;">${dial}</svg>`;
  }

  function renderClockSvg(map){
    const rot = Number(map.rotationDegrees || 0);
    const angle = h => ((h % 12) * 30 + rot - 90) * Math.PI / 180;
    const pt = (h, r) => h <= 0 ? [100, 100] : [100 + r * Math.cos(angle(h)), 100 + r * Math.sin(angle(h))];
    const [mx, my] = pt(map.mainPos, 46);
    const [sx, sy] = pt(map.shackPos, 50);
    let dial = '<circle cx="100" cy="100" r="84" fill="none" stroke="rgba(239,195,136,0.28)" stroke-width="1.2"/>';
    for (let h = 1; h <= 12; h++){
      const a = ((h % 12) * 30 - 90) * Math.PI / 180;
      const x = 100 + 84 * Math.cos(a), y = 100 + 84 * Math.sin(a);
      const is12 = h === 12, is6 = h === 6;
      const fill = is12 ? '#4b3618' : is6 ? '#15383e' : '#171a1f';
      const stroke = is12 ? '#ffcc66' : is6 ? '#5dd3d9' : '#4a4f5a';
      const txt = is12 ? '▲12' : String(h);
      const rx = is12 ? 15 : 10;
      dial += `<rect x="${(x-rx).toFixed(1)}" y="${(y-9).toFixed(1)}" width="${rx*2}" height="18" rx="9" fill="${fill}" stroke="${stroke}" stroke-width="1.2"/>`;
      dial += `<text x="${x.toFixed(1)}" y="${(y+3.5).toFixed(1)}" text-anchor="middle" font-size="9.5" font-weight="700" fill="${is12 ? '#ffe08a' : is6 ? '#8cf0f4' : '#e6e1d8'}">${txt}</text>`;
    }
    let marks = `<rect x="40" y="40" width="120" height="120" rx="10" fill="rgba(34,47,42,0.45)" stroke="rgba(125,156,132,0.55)" stroke-width="1.4"/>`;
    marks += `<rect x="${(mx-24).toFixed(1)}" y="${(my-10).toFixed(1)}" width="48" height="20" rx="4" fill="#5c462a" stroke="#efc388"/><text x="${mx.toFixed(1)}" y="${(my+3.5).toFixed(1)}" text-anchor="middle" font-size="9.5" font-weight="700" fill="#f7e1be">${map.shape === 'indoor' ? 'ЦЕНТР' : 'МЭЙН'}</text>`;
    if (map.shackPos >= 0){
      marks += `<rect x="${(sx-25).toFixed(1)}" y="${(sy-9).toFixed(1)}" width="50" height="18" rx="4" fill="#243b3e" stroke="#75b8be"/><text x="${sx.toFixed(1)}" y="${(sy+3.5).toFixed(1)}" text-anchor="middle" font-size="9" font-weight="700" fill="#cbebef">ЛАЧУГА</text>`;
    }
    return `<svg viewBox="0 0 200 200" style="width:100%;height:100%;display:block;">${marks}${dial}</svg>`;
  }

  function render(state){
    el('statusDot').style.background = stateColor(state.stateKind);
    el('stateBadge').textContent = state.badgeText || state.stateKind || '';
    el('summaryText').textContent = state.summaryText || '';

    const kCard = el('killerCard');
    if (state.killer && !state.isDemo){
      kCard.classList.add('show');
      el('killerName').textContent = state.russianNames ? (state.killer.nameRu || state.killer.nameEn) : (state.killer.nameEn || state.killer.nameRu);
      el('killerStats').textContent = [state.killer.speed, state.killer.terrorRadius].filter(Boolean).join(' · ');
      el('killerTip').textContent = state.killer.tipRu || '';
    } else {
      kCard.classList.remove('show');
    }

    const grid = el('teamGrid');
    const empty = el('teamEmpty');
    const rows = Array.isArray(state.rows) ? state.rows : [];
    if (rows.length === 0){
      grid.innerHTML = '';
      empty.style.display = 'block';
      empty.textContent = state.summaryText || 'Ожидание экрана Match Details…';
    } else {
      empty.style.display = 'none';
      grid.innerHTML = rows.map(row => {
        const lbl = formatPlayer(row, state.playerLabelMode || 'Both');
        const slotsHtml = (row.slots || []).map(slot => {
          const catClass = state.highlightKeyPerks && slot.category && slot.category !== 'None' ? 'cat-' + slot.category : '';
          const tagHtml = state.highlightKeyPerks && slot.tacticalTag ? `<span class="tac-badge">${esc(slot.tacticalTag)}</span>` : '';
          const title = state.russianNames ? (slot.nameRu || slot.displayTitle || slot.nameEn) : (slot.nameEn || slot.displayTitle || slot.nameRu);
          const iconHtml = slot.iconUrl
            ? `<img src="${esc(slot.iconUrl)}" alt="${esc(title)}" loading="lazy"/>`
            : `<div class="perk-placeholder"><span>${slot.state === 'Empty' ? '—' : slot.state === 'Demo' ? '◆' : '?'}</span></div>`;
          const text = slot.state === 'Empty' ? 'Пусто' : (title || (slot.state === 'Demo' ? 'Тест' : '?'));
          return `<div class="perk-cell ${catClass}" title="${esc(title)}">${tagHtml}<div class="perk-icon-wrap">${iconHtml}</div><div class="perk-name">${esc(text)}</div></div>`;
        }).join('');
        return `<article class="player-card"><div class="player-head"><span class="player-name">${esc(lbl.main)}</span><span class="player-sub">${esc(lbl.sub)}</span></div><div class="perks-row">${slotsHtml}</div></article>`;
      }).join('');
    }

    const mPanel = el('mapPanel');
    if (!state.map){
      mPanel.style.display = 'none';
    } else {
      mPanel.style.display = 'block';
      mPanel.classList.toggle('boost', !!state.introBoost);
      el('mapTitle').textContent = state.russianNames ? (state.map.nameRu || state.map.nameEn) : (state.map.nameEn || state.map.nameRu);
      el('mapRealm').textContent = state.russianNames ? (state.map.realmRu || state.map.realmEn) : (state.map.realmEn || state.map.realmRu);
      const pill = el('mapPill');
      pill.classList.toggle('start', !!state.introBoost);
      const rot = Number(state.map.rotationDegrees || 0);
      const basePill = state.introBoost ? 'СТАРТ' : (state.map.autoDetected ? 'АВТО' : 'КАРТА');
      pill.textContent = rot !== 0 ? `${basePill} · ${rot}°` : basePill;

      const frames = Array.isArray(state.map.frameUrls) ? state.map.frameUrls : [];
      const box = el('mapFrames');
      box.classList.toggle('dual', frames.length >= 2);
      const dialOverlay = state.map.showClockDial ? renderClockDialOnlySvg() : '';
      const imgPad = state.map.showClockDial ? 'padding:10%;' : '';
      if (frames.length >= 2){
        box.innerHTML = frames.slice(0, 2).map((u, i) =>
          `<div class="map-frame-box" style="${imgPad}"><span class="floor-tag ${i === 1 ? 'f2' : ''}">${i === 0 ? '1Э' : '2Э'}</span><img src="${esc(u)}" alt="${i === 0 ? '1Э' : '2Э'}" style="transform:rotate(${rot}deg);"/>${dialOverlay}</div>`
        ).join('');
      } else if (frames.length === 1){
        box.innerHTML = `<div class="map-frame-box" style="${imgPad}"><img src="${esc(frames[0])}" alt="Карта" style="transform:rotate(${rot}deg);"/>${dialOverlay}</div>`;
      } else {
        box.innerHTML = `<div class="map-frame-box">${renderClockSvg(state.map)}</div>`;
      }

      const anchorBox = el('mapAnchor');
      const anchorText = state.map.anchor12Ru || state.map.notesRu || '';
      if (anchorText){
        anchorBox.style.display = 'block';
        anchorBox.innerHTML = `<b>▲ 12ч:</b> ${esc(anchorText)}`;
      } else {
        anchorBox.style.display = 'none';
      }
    }
  }

  function applyRaw(raw){
    if (!raw || raw === lastJson) return;
    lastJson = raw;
    try { render(JSON.parse(raw)); } catch {}
  }

  async function pollOnce(){
    try {
      const res = await fetch('/api/state', { cache: 'no-store' });
      if (res.ok) applyRaw(await res.text());
    } catch {}
  }

  function connectSse(){
    if (!window.EventSource){
      setInterval(pollOnce, 1500);
      return;
    }
    const es = new EventSource('/events');
    es.onopen = () => {
      sseOk = true;
      el('connDot').classList.add('ok');
      el('connText').textContent = 'SSE · онлайн';
    };
    es.onmessage = ev => applyRaw(ev.data);
    es.onerror = () => {
      sseOk = false;
      el('connDot').classList.remove('ok');
      el('connText').textContent = 'Переподключение…';
    };
    setInterval(() => { if (!sseOk) pollOnce(); }, 2500);
  }

  pollOnce();
  connectSse();
})();
</script>
</body>
</html>
""";
}
