using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RavenHud;

internal sealed record DiagnosticContext(
    Window HostWindow,
    NativeRecognizer Recognizer,
    MapCatalog MapCatalog,
    KillerCatalog KillerCatalog,
    MapOcrService MapOcr,
    PlayerOcrService PlayerOcr,
    WindowCaptureService Capture,
    LiveCaptureCoordinator LiveCoordinator,
    UserSettings Settings,
    Func<TeamSnapshot> GetCurrentSnapshot,
    Func<string> GetSelectedHotKeyId,
    Action ApplySelectedHotKey,
    Func<double> GetScale,
    Action<double> SetScale,
    Action FlushPendingSettings,
    Action CloseHost);

internal static class DiagnosticRunner
{
    private static readonly string[] WgcSequenceFiles =
    [
        "m01-players.png",
        "m01-hud.png",
        "m02-players.png",
        "s01-loading.png",
        "m03-players.png",
        "s02-score.png"
    ];

    internal static async Task<bool> TryHandleArgAsync(string[] args, int index, DiagnosticContext ctx)
    {
        string arg = args[index];
        if (arg == "--wgc-self-test" && index + 1 < args.Length)
        {
            string? framesDir = index + 2 < args.Length && !args[index + 2].StartsWith("--", StringComparison.Ordinal)
                ? args[index + 2]
                : null;
            await RunWgcSelfTestAsync(ctx, args[index + 1], framesDir);
            return true;
        }
        if (arg == "--bench-native" && index + 3 < args.Length)
        {
            await RunNativeBenchmarkAsync(ctx, args[index + 1], args[index + 2], args[index + 3]);
            return true;
        }
        if (arg == "--update-self-test" && index + 1 < args.Length)
        {
            await RunUpdateSelfTestAsync(ctx, args[index + 1]);
            return true;
        }
        if (arg == "--map-ocr-test" && index + 2 < args.Length)
        {
            await RunMapOcrTestAsync(ctx, args[index + 1], args[index + 2]);
            return true;
        }
        if (arg == "--player-ocr-test" && index + 2 < args.Length)
        {
            await RunPlayerOcrTestAsync(ctx, args[index + 1], args[index + 2]);
            return true;
        }
        if (arg == "--killer-ocr-test" && index + 2 < args.Length)
        {
            await RunKillerOcrTestAsync(ctx, args[index + 1], args[index + 2]);
            return true;
        }
        if (arg == "--download-maps-test" && index + 1 < args.Length)
        {
            await RunDownloadMapsTestAsync(ctx, args[index + 1]);
            return true;
        }
        return false;
    }

    private static async Task RunPlayerOcrTestAsync(DiagnosticContext ctx, string imagePath, string reportPath)
    {
        List<string> lines = [];
        try
        {
            lines.Add($"playerOcrAvailable={ctx.PlayerOcr.IsAvailable} file={Path.GetFileName(imagePath)}");
            string? assetsDir = ctx.LiveCoordinator.GetAssetsDir();
            RecognitionOutcome outcome = await Task.Run(() => ctx.Recognizer.RecognizeFile(imagePath, assetsDir));
            lines.Add($"matchDetails={outcome.MatchDetails} elapsedMs={outcome.ElapsedMs} anchors={outcome.NormalizedFrame?.RowAnchors.Length ?? 0}");
            if (outcome.Snapshot is not null && outcome.NormalizedFrame is not null)
            {
                TeamSnapshot enriched = await ctx.LiveCoordinator.EnrichSnapshotWithPlayersAsync(outcome.Snapshot, outcome.NormalizedFrame);
                foreach (PlayerRow row in enriched.Rows)
                    lines.Add($"R{row.RowNumber}: char=\"{row.CharacterName ?? ""}\" player=\"{row.PlayerName ?? ""}\"");
            }
        }
        catch (Exception ex)
        {
            lines.Add($"ERROR: {ex}");
        }
        File.WriteAllLines(reportPath, lines, Encoding.UTF8);
        ctx.CloseHost();
    }

    private static async Task RunKillerOcrTestAsync(DiagnosticContext ctx, string pathOrDir, string reportPath)
    {
        List<string> lines = [];
        try
        {
            lines.Add($"playerOcrAvailable={ctx.PlayerOcr.IsAvailable} killersCatalog={ctx.KillerCatalog.Killers.Count}");
            string? assetsDir = ctx.LiveCoordinator.GetAssetsDir();
            await Task.Run(() => ctx.Recognizer.EnsureLoaded(assetsDir));

            IEnumerable<string> files = Directory.Exists(pathOrDir)
                ? Directory.EnumerateFiles(pathOrDir, "*.png").OrderBy(f => f)
                : File.Exists(pathOrDir) ? [pathOrDir] : [];

            foreach (string file in files)
            {
                RecognitionOutcome outcome = await Task.Run(() => ctx.Recognizer.RecognizeFile(file, assetsDir));
                if (!outcome.MatchDetails || outcome.NormalizedFrame is null || outcome.NormalizedFrame.RowAnchors.Length == 0)
                    continue;

                KillerEntry? killer = await ctx.PlayerOcr.ReadKillerNameFromBgraAsync(
                    outcome.NormalizedFrame.Bgra,
                    outcome.NormalizedFrame.Width,
                    outcome.NormalizedFrame.Height,
                    outcome.NormalizedFrame.RowAnchors,
                    ctx.KillerCatalog);
                int emptyCount = outcome.Snapshot?.Rows.Sum(r => r.Slots.Count(s => s.State == PerkSlotState.Empty)) ?? 0;
                int unknownCount = outcome.Snapshot?.Rows.Sum(r => r.Slots.Count(s => s.State == PerkSlotState.Unknown)) ?? 0;
                lines.Add($"{Path.GetFileName(file)}: killer={killer?.Id ?? "null"} ({killer?.NameEn ?? "-"} / {killer?.NameRu ?? "-"}) empty={emptyCount} unknown={unknownCount}");
            }
        }
        catch (Exception ex)
        {
            lines.Add($"ERROR: {ex}");
        }
        File.WriteAllLines(reportPath, lines, Encoding.UTF8);
        ctx.CloseHost();
    }

    private static async Task RunMapOcrTestAsync(DiagnosticContext ctx, string imagePath, string reportPath)
    {
        List<string> lines = [];
        try
        {
            lines.Add($"ocrAvailable={ctx.MapOcr.IsAvailable} catalogCount={ctx.MapCatalog.Maps.Count}");
            string raw = await ctx.MapOcr.ReadMapStripFromFileAsync(imagePath);
            MapEntry? matched = ctx.MapCatalog.MatchFromOcrText(raw);
            lines.Add($"file={Path.GetFileName(imagePath)}");
            lines.Add($"ocrText={raw.Replace('\r', ' ').Replace('\n', ' ')}");
            lines.Add($"matchedId={matched?.Id ?? "NONE"} matchedEn={matched?.NameEn ?? "NONE"} matchedRu={matched?.NameRu ?? "NONE"}");
        }
        catch (Exception ex)
        {
            lines.Add($"ERROR: {ex}");
        }
        File.WriteAllLines(reportPath, lines, Encoding.UTF8);
        ctx.CloseHost();
    }

    private static async Task RunDownloadMapsTestAsync(DiagnosticContext ctx, string reportPath)
    {
        List<string> lines = [];
        try
        {
            string dir = MapCatalog.ResolveMapsDirectory(ctx.Settings.CustomMapsDir);
            (int dl, int ex, int failed, int total) = await MapPackDownloader.EnsureHens333MapsAsync(dir, null, CancellationToken.None);
            ctx.MapCatalog.InvalidateCustomMapsCache();
            int matched = 0;
            List<string> missing = [];
            foreach (MapEntry map in ctx.MapCatalog.Maps)
            {
                string? img = ctx.MapCatalog.ResolveCustomMapImage(map, dir);
                if (img is not null) matched++;
                else missing.Add(map.Id);
            }
            lines.Add($"dir={dir}");
            lines.Add($"downloaded={dl} existing={ex} failed={failed} total={total}");
            lines.Add($"catalogMaps={ctx.MapCatalog.Maps.Count} matchedImages={matched} missing={string.Join(",", missing)}");
        }
        catch (Exception ex)
        {
            lines.Add($"ERROR: {ex}");
        }
        File.WriteAllLines(reportPath, lines, Encoding.UTF8);
        ctx.CloseHost();
    }

    private static async Task RunUpdateSelfTestAsync(DiagnosticContext ctx, string reportPath)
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
        ctx.CloseHost();
    }

    private static async Task RunNativeBenchmarkAsync(DiagnosticContext ctx, string dirPath, string labelsPath, string reportPath)
    {
        List<string> lines = [];
        try
        {
            string? assetsDir = ctx.LiveCoordinator.GetAssetsDir();
            (bool ok, string msg) = await Task.Run(() => ctx.Recognizer.EnsureLoaded(assetsDir));
            lines.Add($"loaded={ok} msg={msg}");
            if (!ok)
            {
                File.WriteAllLines(reportPath, lines, Encoding.UTF8);
                ctx.CloseHost();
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
                string? assetsDirForFile = ctx.LiveCoordinator.GetAssetsDir();
                RecognitionOutcome res = await Task.Run(() => ctx.Recognizer.RecognizeFile(full, assetsDirForFile));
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
            ctx.CloseHost();
        }
    }

    private static async Task RunWgcSelfTestAsync(DiagnosticContext ctx, string reportPath, string? framesDirOverride)
    {
        List<string> log = [];
        try
        {
            string currentHk = ctx.GetSelectedHotKeyId();
            using GlobalHotKey conflictProbe = new();
            conflictProbe.Attach(ctx.HostWindow);
            (bool conflictOk, string conflictMsg) = conflictProbe.Register(currentHk);
            log.Add($"hotkey_conflict_detected={!conflictOk} msg={conflictMsg}");
            ctx.ApplySelectedHotKey();

            double prevScale = ctx.GetScale();
            ctx.SetScale(95);
            ctx.FlushPendingSettings();
            UserSettings reloaded = SettingsStore.Load();
            log.Add($"settings_saved_scale={reloaded.Scale:0} hotkey={reloaded.HotKey}");
            ctx.SetScale(prevScale);
            ctx.FlushPendingSettings();

            string framesDir = !string.IsNullOrWhiteSpace(framesDirOverride)
                ? framesDirOverride
                : Path.Combine(Path.GetTempPath(), "RavenHud-holdout-yt-1440p");
            string[] sequence = WgcSequenceFiles.Select(f => Path.Combine(framesDir, f)).ToArray();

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
            string? assetsDir = ctx.LiveCoordinator.GetAssetsDir();
            await Task.Run(() => ctx.Recognizer.EnsureLoaded(assetsDir));
            ctx.LiveCoordinator.StartCapture(stageHwnd, stage.Title, enableScreenOverlay: false);
            await Task.Delay(400);

            string[] labels = ["match1_players", "match1_hud_kept", "match2_players_updated", "loading_reset", "match3_players", "scoreboard_reset"];
            for (int step = 0; step < sequence.Length; step++)
            {
                ShowStageFile(sequence[step]);
                await Task.Delay(700);
                TeamSnapshot snap = ctx.GetCurrentSnapshot();
                int named = snap.Rows.Sum(r => r.Slots.Count(s => s.State == PerkSlotState.Perk));
                log.Add($"step={labels[step]} state={snap.StateKind} rows={snap.Rows.Length} named={named} status={snap.SummaryText}");
            }

            stage.Close();
            await Task.Delay(500);
            TeamSnapshot afterClose = ctx.GetCurrentSnapshot();
            log.Add($"after_close state={afterClose.StateKind} rows={afterClose.Rows.Length} capturing={ctx.Capture.IsCapturing}");
        }
        catch (Exception ex)
        {
            log.Add($"ERROR: {ex}");
        }
        finally
        {
            ctx.LiveCoordinator.StopCapture();
            File.WriteAllLines(reportPath, log, Encoding.UTF8);
            ctx.CloseHost();
        }
    }
}
