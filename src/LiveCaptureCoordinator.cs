using System.Windows.Threading;

namespace RavenHud;

internal sealed record LiveCaptureCallbacks(
    Func<nint> GetHostHwnd,
    Func<bool> IsInitializing,
    Func<bool> IsAutoAttachEnabled,
    Func<bool> IsSoundOnUpdateEnabled,
    Func<TeamSnapshot> GetCurrentSnapshot,
    Func<MapEntry?> GetCurrentMap,
    Func<bool> GetCurrentMapAutoDetected,
    Action<bool> SetMapAutoDetected,
    Func<bool> ClearMapIfConfigured,
    Action<MapEntry> ApplyDetectedMap,
    Action<TeamSnapshot, LiveStateKind> ApplySnapshot,
    Action<LiveStateKind, string> SetLiveStatus,
    Action<string, bool> OnCaptureStartedUi,
    Action<string> OnCaptureStoppedUi,
    Action<List<WindowTarget>, WindowTarget> OnAutoAttachWindowFound,
    Action RefreshUi);

internal sealed class IntroMapScanState
{
    internal const long ScanWindowMs = 14_000;
    internal const long ScanIntervalMs = 1_500;
    internal const int MaxAttempts = 6;
    internal const long BoostDurationMs = 12_000;

    private readonly object sync = new();
    private bool sawLoadingScreen;
    private bool introWindowOpen;
    private bool introMapDetectedInMatch;
    private long introWindowStartTicks;
    private long lastIntroScanTicks;
    private int introAttempts;
    private long introBoostUntilTicks;

    internal void OnLoadingScreen()
    {
        lock (sync)
        {
            sawLoadingScreen = true;
            introWindowOpen = false;
            introMapDetectedInMatch = false;
            introWindowStartTicks = 0;
            lastIntroScanTicks = 0;
            introAttempts = 0;
            introBoostUntilTicks = 0;
        }
    }

    internal void Reset()
    {
        lock (sync)
        {
            sawLoadingScreen = false;
            introWindowOpen = false;
            introMapDetectedInMatch = false;
            introWindowStartTicks = 0;
            lastIntroScanTicks = 0;
            introAttempts = 0;
            introBoostUntilTicks = 0;
        }
    }

    internal bool ShouldScanIntro(ScreenKind screen, bool autoOcrEnabled, bool mapAlreadyDetected, long nowTicks)
    {
        lock (sync)
        {
            if (!autoOcrEnabled || mapAlreadyDetected || introMapDetectedInMatch)
            {
                introWindowOpen = false;
                return false;
            }

            if (screen != ScreenKind.Gameplay)
                return false;

            if (sawLoadingScreen)
            {
                sawLoadingScreen = false;
                introWindowOpen = true;
                introWindowStartTicks = nowTicks;
                lastIntroScanTicks = 0;
                introAttempts = 0;
            }

            if (!introWindowOpen)
                return false;

            if (nowTicks - introWindowStartTicks > ScanWindowMs || introAttempts >= MaxAttempts)
            {
                introWindowOpen = false;
                return false;
            }

            if (lastIntroScanTicks != 0 && nowTicks - lastIntroScanTicks < ScanIntervalMs)
                return false;

            lastIntroScanTicks = nowTicks;
            introAttempts++;
            return true;
        }
    }

    internal void OnMapDetected(bool boostEnabled, long nowTicks, bool activateBoost = true)
    {
        lock (sync)
        {
            introMapDetectedInMatch = true;
            introWindowOpen = false;
            sawLoadingScreen = false;
            if (activateBoost && boostEnabled)
                introBoostUntilTicks = nowTicks + BoostDurationMs;
        }
    }

    internal bool IsIntroBoostActive(bool boostEnabled, long nowTicks)
    {
        lock (sync)
        {
            if (!boostEnabled || introBoostUntilTicks == 0)
                return false;
            if (nowTicks < introBoostUntilTicks)
                return true;
            introBoostUntilTicks = 0;
            return false;
        }
    }

    internal bool ConsumeExpiredBoost(long nowTicks)
    {
        lock (sync)
        {
            if (introBoostUntilTicks == 0 || nowTicks < introBoostUntilTicks)
                return false;
            introBoostUntilTicks = 0;
            return true;
        }
    }
}

internal sealed class LiveCaptureCoordinator : IDisposable
{
    private readonly Dispatcher dispatcher;
    private readonly WindowCaptureService capture;
    private readonly NativeRecognizer recognizer;
    private readonly PlayerOcrService playerOcr;
    private readonly MapOcrService mapOcr;
    private readonly MapCatalog mapCatalog;
    private readonly KillerCatalog killerCatalog;
    private readonly LiveCaptureCallbacks callbacks;
    private readonly IntroMapScanState introState = new();

    private TeamSnapshot latestSnapshotForWorker = TeamSnapshot.Demo;
    private string? currentAssetsDir;
    private string currentPlayerLabelMode = "Both";
    private bool currentMinimapAutoOcr = true;
    private bool currentMinimapIntroBoost = true;
    private bool mapAutoDetectedFlag;

    private int liveProcessing;
    private int autoAttachProbing;
    private long lastLiveFrameTicks;
    private long lastLobbyCheckTicks;
    private long lastMatchDetailsTicks;
    private long lastAutoAttachProbeTicks;
    private int liveCaptureWasInterrupted;
    private TaskCompletionSource<(byte[] Bgra, int Width, int Height)>? pendingFrameCopyTcs;

    private sealed record LiveFrameContext(
        string? AssetsDir,
        string PlayerLabelMode,
        bool MinimapAutoOcr,
        bool MinimapIntroBoost,
        bool MapAlreadyDetected);

    internal LiveCaptureCoordinator(
        Dispatcher dispatcher,
        WindowCaptureService capture,
        NativeRecognizer recognizer,
        PlayerOcrService playerOcr,
        MapOcrService mapOcr,
        MapCatalog mapCatalog,
        KillerCatalog killerCatalog,
        LiveCaptureCallbacks callbacks)
    {
        this.dispatcher = dispatcher;
        this.capture = capture;
        this.recognizer = recognizer;
        this.playerOcr = playerOcr;
        this.mapOcr = mapOcr;
        this.mapCatalog = mapCatalog;
        this.killerCatalog = killerCatalog;
        this.callbacks = callbacks;

        capture.FrameCaptured += OnLiveFrameCaptured;
        capture.CaptureClosed += OnLiveCaptureClosed;
        capture.CaptureError += OnLiveCaptureError;
    }

    internal void SetAssetsDir(string? assetsDir) => Volatile.Write(ref currentAssetsDir, assetsDir);
    internal string? GetAssetsDir() => Volatile.Read(ref currentAssetsDir);
    internal void SetPlayerLabelMode(string mode) => Volatile.Write(ref currentPlayerLabelMode, mode);
    internal void SetMinimapAutoOcr(bool enabled) => Volatile.Write(ref currentMinimapAutoOcr, enabled);
    internal void SetMinimapIntroBoost(bool enabled) => Volatile.Write(ref currentMinimapIntroBoost, enabled);
    internal bool IsIntroBoostActive(bool enabled) => introState.IsIntroBoostActive(enabled, Environment.TickCount64);
    internal void ResetIntroState() => introState.Reset();
    internal void SetMapAutoDetectedFlag(bool detected) => Volatile.Write(ref mapAutoDetectedFlag, detected);
    internal void UpdateLatestSnapshot(TeamSnapshot snapshot) => Volatile.Write(ref latestSnapshotForWorker, snapshot);
    internal void ResetLobbyCheck()
    {
        Volatile.Write(ref lastLobbyCheckTicks, 0);
        Volatile.Write(ref lastMatchDetailsTicks, 0);
    }

    internal async Task<(byte[] Bgra, int Width, int Height)?> CaptureFrameSnapshotAsync(nint targetHwnd, CancellationToken ct = default)
    {
        if (capture.IsCapturing && WindowCaptureService.IsWindowAlive(capture.TargetHandle))
        {
            TaskCompletionSource<(byte[] Bgra, int Width, int Height)> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<(byte[] Bgra, int Width, int Height)>? prev = Interlocked.Exchange(ref pendingFrameCopyTcs, tcs);
            prev?.TrySetCanceled();

            using CancellationTokenSource waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(900);
            using CancellationTokenRegistration reg = waitCts.Token.Register(() => tcs.TrySetCanceled());
            try
            {
                return await tcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Interlocked.CompareExchange(ref pendingFrameCopyTcs, null, tcs);
                if (ct.IsCancellationRequested)
                    return null;
            }
        }

        nint hwnd = capture.IsCapturing && WindowCaptureService.IsWindowAlive(capture.TargetHandle)
            ? capture.TargetHandle
            : targetHwnd;
        return await WindowCaptureService.CaptureSingleFrameAsync(hwnd, 2500, ct).ConfigureAwait(false);
    }

    internal void StartCapture(nint hwnd, string title, bool enableScreenOverlay = true)
    {
        try
        {
            capture.Start(hwnd);
            Volatile.Write(ref lastLiveFrameTicks, Environment.TickCount64);
            Volatile.Write(ref lastLobbyCheckTicks, 0);
            Volatile.Write(ref lastMatchDetailsTicks, 0);
            Volatile.Write(ref liveCaptureWasInterrupted, 0);
            introState.Reset();
            callbacks.OnCaptureStartedUi(title, enableScreenOverlay);
            string? assetsDir = Volatile.Read(ref currentAssetsDir);
            _ = Task.Run(() => recognizer.EnsureLoaded(assetsDir));
        }
        catch (Exception ex)
        {
            callbacks.SetLiveStatus(LiveStateKind.CaptureError, $"Ошибка захвата: {ex.Message}");
        }
    }

    internal void StopCapture()
    {
        capture.Stop();
        Volatile.Write(ref lastLobbyCheckTicks, 0);
        Volatile.Write(ref lastMatchDetailsTicks, 0);
        introState.Reset();
        TeamSnapshot current = callbacks.GetCurrentSnapshot();
        callbacks.OnCaptureStoppedUi("Захват остановлен.");
        if (!current.IsDemo && current.Rows.Length == 0)
            callbacks.SetLiveStatus(LiveStateKind.Waiting, "Захват остановлен.");
        callbacks.RefreshUi();
    }

    internal bool Tick()
    {
        bool needsRefresh = false;
        if (introState.ConsumeExpiredBoost(Environment.TickCount64))
            needsRefresh = true;

        if (capture.IsCapturing)
        {
            nint target = capture.TargetHandle;
            if (!WindowCaptureService.IsWindowAlive(target))
            {
                capture.Stop();
                introState.Reset();
                callbacks.SetMapAutoDetected(false);
                callbacks.OnCaptureStoppedUi("Очищено: окно закрыто.");
                callbacks.ApplySnapshot(TeamSnapshot.Waiting("Очищено: окно закрыто."), LiveStateKind.Waiting);
                return true;
            }

            long silenceMs = Environment.TickCount64 - Volatile.Read(ref lastLiveFrameTicks);
            if (silenceMs > 5000 && Interlocked.CompareExchange(ref liveCaptureWasInterrupted, 1, 0) == 0)
            {
                TeamSnapshot current = callbacks.GetCurrentSnapshot();
                if (!current.IsDemo && current.Rows.Length > 0)
                    callbacks.ApplySnapshot(current.AsStale("Устаревшие данные: прерывание захвата окна."), LiveStateKind.Stale);
                else
                    callbacks.SetLiveStatus(LiveStateKind.Stale, "Прерывание захвата: нет новых кадров > 5 с.");
                return true;
            }
        }
        else if (callbacks.IsAutoAttachEnabled() && !callbacks.IsInitializing())
        {
            long now = Environment.TickCount64;
            if ((lastAutoAttachProbeTicks == 0 || now - lastAutoAttachProbeTicks > 2500)
                && Interlocked.CompareExchange(ref autoAttachProbing, 1, 0) == 0)
            {
                lastAutoAttachProbeTicks = now;
                nint myHwnd = callbacks.GetHostHwnd();
                _ = Task.Run(() =>
                {
                    try
                    {
                        List<WindowTarget> windows = WindowCaptureService.EnumerateVisibleWindows(myHwnd);
                        WindowTarget? dbd = WindowCaptureService.FindDeadByDaylightWindow(windows);
                        if (dbd is not null)
                        {
                            dispatcher.InvokeAsync(() =>
                            {
                                if (capture.IsCapturing || !callbacks.IsAutoAttachEnabled())
                                    return;
                                callbacks.OnAutoAttachWindowFound(windows, dbd);
                                StartCapture(dbd.Handle, dbd.Title);
                            });
                        }
                    }
                    finally
                    {
                        Interlocked.Exchange(ref autoAttachProbing, 0);
                    }
                });
            }
        }

        return needsRefresh;
    }

    internal async Task<TeamSnapshot> EnrichSnapshotWithPlayersAsync(
        TeamSnapshot snapshot,
        NormalizedFrameData? frame,
        IReadOnlyList<(int RowNumber, int Rx, int Ry)>? rowAnchorsOverride = null)
    {
        IReadOnlyList<(int RowNumber, int Rx, int Ry)>? anchors = rowAnchorsOverride ?? frame?.RowAnchors;
        if (!playerOcr.IsAvailable || frame is null || anchors is null || anchors.Count == 0 || snapshot.Rows.Length == 0)
            return snapshot;

        try
        {
            Dictionary<int, PlayerIdentity> identities = await playerOcr.ReadPlayersFromBgraAsync(
                frame.Bgra, frame.Width, frame.Height, anchors);
            if (identities.Count == 0)
                return snapshot;

            PlayerRow[] updatedRows = snapshot.Rows.Select(r =>
            {
                if (identities.TryGetValue(r.RowNumber, out PlayerIdentity id))
                    return r with { CharacterName = id.CharacterName, PlayerName = id.PlayerName };
                return r;
            }).ToArray();

            return snapshot with { Rows = updatedRows };
        }
        catch (Exception ex)
        {
            AppLogger.LogRateLimited("player-ocr-enrich", "Ошибка OCR имён игроков.", ex);
            return snapshot;
        }
    }

    internal async Task<TeamSnapshot> EnrichSnapshotWithKillerAsync(
        TeamSnapshot snapshot,
        NormalizedFrameData? frame)
    {
        if (!playerOcr.IsAvailable || frame is null || frame.RowAnchors.Length == 0 || killerCatalog.Killers.Count == 0)
            return snapshot;

        try
        {
            KillerEntry? killer = await playerOcr.ReadKillerNameFromBgraAsync(
                frame.Bgra, frame.Width, frame.Height, frame.RowAnchors, killerCatalog);
            return killer is not null ? snapshot with { KillerId = killer.Id } : snapshot;
        }
        catch (Exception ex)
        {
            AppLogger.LogRateLimited("killer-ocr-enrich", "Ошибка OCR имени убийцы.", ex);
            return snapshot;
        }
    }

    private void OnLiveCaptureClosed()
    {
        Volatile.Write(ref lastLobbyCheckTicks, 0);
        Volatile.Write(ref lastMatchDetailsTicks, 0);
        introState.Reset();
        dispatcher.InvokeAsync(() =>
        {
            callbacks.SetMapAutoDetected(false);
            callbacks.OnCaptureStoppedUi("Очищено: отслеживаемое окно закрыто.");
            callbacks.ApplySnapshot(TeamSnapshot.Waiting("Очищено: отслеживаемое окно закрыто."), LiveStateKind.Waiting);
        });
    }

    private void OnLiveCaptureError(string error)
    {
        AppLogger.LogRateLimited("wgc-capture-error", $"Ошибка захвата WGC: {error}");
        dispatcher.InvokeAsync(() => callbacks.SetLiveStatus(LiveStateKind.CaptureError, $"Ошибка захвата: {error}"));
    }

    private void OnLiveFrameCaptured(byte[] bgra, int width, int height)
    {
        Volatile.Write(ref lastLiveFrameTicks, Environment.TickCount64);
        TaskCompletionSource<(byte[] Bgra, int Width, int Height)>? copyTcs = Interlocked.Exchange(ref pendingFrameCopyTcs, null);
        if (copyTcs is not null && width > 0 && height > 0)
        {
            int needed = checked(width * height * 4);
            byte[] copy = new byte[needed];
            Buffer.BlockCopy(bgra, 0, copy, 0, Math.Min(needed, bgra.Length));
            copyTcs.TrySetResult((copy, width, height));
        }
        if (Interlocked.CompareExchange(ref liveProcessing, 1, 0) != 0)
        {
            capture.ReleaseBuffer(bgra);
            return;
        }

        LiveFrameContext frameCtx = new(
            AssetsDir: Volatile.Read(ref currentAssetsDir),
            PlayerLabelMode: Volatile.Read(ref currentPlayerLabelMode),
            MinimapAutoOcr: Volatile.Read(ref currentMinimapAutoOcr),
            MinimapIntroBoost: Volatile.Read(ref currentMinimapIntroBoost),
            MapAlreadyDetected: Volatile.Read(ref mapAutoDetectedFlag));

        _ = Task.Run(async () =>
        {
            try
            {
                bool resumedAfterBreak = Interlocked.Exchange(ref liveCaptureWasInterrupted, 0) != 0;

                TeamSnapshot prevSnap = Volatile.Read(ref latestSnapshotForWorker);
                bool hasActiveMatch = !prevSnap.IsDemo && prevSnap.Rows.Length > 0;
                long now = Environment.TickCount64;
                bool checkLobbyReset = hasActiveMatch && now - Volatile.Read(ref lastLobbyCheckTicks) >= 1500;

                RecognitionOutcome outcome = recognizer.RecognizeBgra(
                    bgra, width, height, frameCtx.AssetsDir, "WGC", checkLobbyReset);

                if (outcome.MatchDetails)
                    capture.BoostCaptureRate(5000);
                else if (outcome.Screen is ScreenKind.Loading or ScreenKind.LobbyOrSummary)
                {
                    Volatile.Write(ref lastLobbyCheckTicks, 0);
                    Volatile.Write(ref lastMatchDetailsTicks, 0);
                }
                else if (checkLobbyReset)
                    Volatile.Write(ref lastLobbyCheckTicks, now);

                TeamSnapshot? enrichedSnapshot = outcome.Snapshot;
                bool isNewMatch = enrichedSnapshot is not null && SnapshotMerger.IsNewMatch(prevSnap, enrichedSnapshot);
                long prevMatchDetailsTicks = Volatile.Read(ref lastMatchDetailsTicks);
                bool reopenedAfterGap = prevMatchDetailsTicks > 0 && now - prevMatchDetailsTicks >= 15_000;
                if (outcome.MatchDetails)
                    Volatile.Write(ref lastMatchDetailsTicks, now);

                if (enrichedSnapshot is not null && outcome.NormalizedFrame is not null && playerOcr.IsAvailable)
                {
                    if (!string.Equals(frameCtx.PlayerLabelMode, "Number", StringComparison.OrdinalIgnoreCase))
                    {
                        List<(int RowNumber, int Rx, int Ry)> anchorsToRead = SnapshotMerger.SelectRowAnchorsNeedingOcr(
                            prevSnap, enrichedSnapshot, outcome.NormalizedFrame.RowAnchors, isNewMatch || !hasActiveMatch || reopenedAfterGap);
                        if (anchorsToRead.Count > 0)
                        {
                            enrichedSnapshot = await EnrichSnapshotWithPlayersAsync(enrichedSnapshot, outcome.NormalizedFrame, anchorsToRead);
                            if (!isNewMatch)
                                isNewMatch = SnapshotMerger.IsNewMatch(prevSnap, enrichedSnapshot);
                        }
                    }

                    bool needKillerOcr = isNewMatch || !hasActiveMatch || string.IsNullOrWhiteSpace(prevSnap.KillerId);
                    if (needKillerOcr && outcome.MatchDetails)
                        enrichedSnapshot = await EnrichSnapshotWithKillerAsync(enrichedSnapshot, outcome.NormalizedFrame);
                }

                if (outcome.Screen == ScreenKind.Loading)
                    introState.OnLoadingScreen();
                else if (outcome.Screen == ScreenKind.LobbyOrSummary)
                    introState.Reset();
                else if (isNewMatch)
                    introState.Reset();

                bool mapAlreadyDetectedForFrame = !isNewMatch && outcome.Screen != ScreenKind.Loading && frameCtx.MapAlreadyDetected;
                MapEntry? detectedMap = null;
                if (outcome.MatchDetails && mapOcr.IsAvailable && frameCtx.MinimapAutoOcr && (isNewMatch || !frameCtx.MapAlreadyDetected))
                {
                    string ocrText = await mapOcr.ReadMapStripFromBgraAsync(
                        bgra, width, height, text => mapCatalog.MatchFromOcrText(text) is not null);
                    detectedMap = mapCatalog.MatchFromOcrText(ocrText);
                }
                else if (mapOcr.IsAvailable
                         && introState.ShouldScanIntro(outcome.Screen, frameCtx.MinimapAutoOcr, mapAlreadyDetectedForFrame, now))
                {
                    string introText = await mapOcr.ReadIntroBannerFromBgraAsync(
                        bgra, width, height, text => mapCatalog.MatchFromOcrText(text) is not null);
                    detectedMap = mapCatalog.MatchFromOcrText(introText);
                }

                await dispatcher.InvokeAsync(() =>
                {
                    if (!capture.IsCapturing)
                        return;

                    if (!outcome.Success)
                    {
                        callbacks.SetLiveStatus(LiveStateKind.CaptureError, outcome.StatusText);
                        return;
                    }

                    TeamSnapshot currentSnapshot = callbacks.GetCurrentSnapshot();
                    if (enrichedSnapshot is not null && SnapshotMerger.IsNewMatch(currentSnapshot, enrichedSnapshot))
                    {
                        callbacks.SetMapAutoDetected(false);
                        Volatile.Write(ref lastLobbyCheckTicks, 0);
                    }

                    if (detectedMap is not null && (detectedMap != callbacks.GetCurrentMap() || !callbacks.GetCurrentMapAutoDetected()))
                    {
                        introState.OnMapDetected(frameCtx.MinimapIntroBoost, Environment.TickCount64, activateBoost: true);
                        callbacks.ApplyDetectedMap(detectedMap);
                    }

                    if (enrichedSnapshot is not null)
                    {
                        TeamSnapshot merged = SnapshotMerger.MergeWithPreviousMatchSnapshot(currentSnapshot, enrichedSnapshot);
                        bool isNewData = !SnapshotMerger.SnapshotsHaveSameContent(currentSnapshot, merged);
                        if (isNewData || currentSnapshot.StateKind != merged.StateKind)
                        {
                            callbacks.ApplySnapshot(merged, merged.StateKind);
                            if (isNewData && callbacks.IsSoundOnUpdateEnabled())
                                SoftChime.Play();
                        }
                    }
                    else if (outcome.Screen == ScreenKind.Loading)
                    {
                        callbacks.SetMapAutoDetected(false);
                        bool mapCleared = callbacks.ClearMapIfConfigured();
                        if (!currentSnapshot.IsDemo && currentSnapshot.Rows.Length > 0)
                            callbacks.ApplySnapshot(TeamSnapshot.Waiting("Очищено: обнаружен экран загрузки."), LiveStateKind.Waiting);
                        else
                        {
                            callbacks.SetLiveStatus(LiveStateKind.Waiting, "Экран загрузки · ожидание матча…");
                            if (mapCleared)
                                callbacks.RefreshUi();
                        }
                    }
                    else if (outcome.Screen == ScreenKind.LobbyOrSummary)
                    {
                        callbacks.SetMapAutoDetected(false);
                        bool mapCleared = callbacks.ClearMapIfConfigured();
                        if (!currentSnapshot.IsDemo && currentSnapshot.Rows.Length > 0)
                            callbacks.ApplySnapshot(TeamSnapshot.Waiting("Очищено: обнаружено лобби или итоговый экран."), LiveStateKind.Waiting);
                        else
                        {
                            callbacks.SetLiveStatus(LiveStateKind.Waiting, "Лобби / итоги · ожидание матча…");
                            if (mapCleared)
                                callbacks.RefreshUi();
                        }
                    }
                    else if (resumedAfterBreak && !currentSnapshot.IsDemo && currentSnapshot.Rows.Length > 0)
                    {
                        introState.Reset();
                        callbacks.SetMapAutoDetected(false);
                        callbacks.ApplySnapshot(TeamSnapshot.Waiting("Очищено после прерывания захвата."), LiveStateKind.Waiting);
                    }
                });
            }
            catch (Exception ex)
            {
                AppLogger.LogRateLimited("live-frame-worker", "Ошибка обработки кадра в фоновом потоке.", ex);
            }
            finally
            {
                capture.ReleaseBuffer(bgra);
                Interlocked.Exchange(ref liveProcessing, 0);
            }
        });
    }

    public void Dispose()
    {
        capture.FrameCaptured -= OnLiveFrameCaptured;
        capture.CaptureClosed -= OnLiveCaptureClosed;
        capture.CaptureError -= OnLiveCaptureError;
    }
}
