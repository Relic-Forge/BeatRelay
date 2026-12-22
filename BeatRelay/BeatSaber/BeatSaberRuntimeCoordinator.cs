#if NETFRAMEWORK
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BeatRelay.BeatLeader;
using BeatRelay.Config;
using BeatRelay.Diagnostics;
using BeatRelay.ModMenu;
using BeatRelay.Ranking;
using BeatRelay.ScoreSaber;
using BeatRelay.Sessions;
using BeatRelay.UI;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BeatRelay.BeatSaber;

public sealed class BeatSaberRuntimeCoordinator : IDisposable
{
    private const double CollapseBeforeNextNoteSeconds = 1.25d;
    private const double BreakTimelineCheckIntervalSeconds = 0.1d;
    private const int PreviewPageSize = 20;
    private const double ScoreSaberRequestInterval = 0.35d;
    private const int MaxCustomizationPreviewPagesPerMap = 30;
    private const int MaxCustomizationPreviewPagesPerRefresh = 2;
    private readonly BeatLeaderApiClient beatLeaderClient;
    private readonly ScoreSaberApiClient scoreSaberClient;
    private readonly PpCurveCache curves;

    public Task<BeatLeaderApiResult<List<ScoreSaberRealmListItemDto>>> GetScoreSaberRealmsAsync(CancellationToken token)
        => scoreSaberClient.GetScoreSaberRealmsAsync(token);

    private static readonly Regex BeatLeaderReplayPlayerIdPattern = new(@"^(?<id>\d{16,20})-", RegexOptions.Compiled);
    private static readonly Func<object, object?> MissingMemberReader = _ => null;
    private static readonly ConcurrentDictionary<MemberLookupKey, Func<object, object?>> MemberReaders = new();

    private readonly OverlayConfig config;
    private readonly IOverlayLogger logger;
    private readonly IBeatLeaderApiClient apiClient;
    private readonly BeatLeaderOverlaySessionManager sessionManager;
    private InGameOverlayRenderer? overlayRenderer;

    private CancellationTokenSource? sessionCancellation;
    private DateTimeOffset lastOverlaySnapshotUtc = DateTimeOffset.MinValue;
    private DateTimeOffset lastRuntimePageFetchUtc = DateTimeOffset.MinValue;
    private bool sessionActive;
    private bool pageFetchInFlight;
    private bool searchPending;
    private bool isPaused;
    private IReadOnlyList<string> activeModifiers = Array.Empty<string>();
    private IReadOnlyList<double> activeNoteTimes = Array.Empty<double>();
    private IReadOnlyList<BreakWindow> activeBreakWindows = Array.Empty<BreakWindow>();
    private double? activeSongLengthSeconds;
    private double? activeBeatsPerMinute;
    private bool runtimeBeatmapTimelineLoadAttempted;
    private LeaderboardSessionCache? activeLeaderboard;
    private int currentActiveBreakWindowIndex = -1;
    private double lastKnownSongTime;
    private DateTimeOffset lastBreakTimelineCheckUtc = DateTimeOffset.MinValue;
    private bool lastTimelineBreakExpanded;
    private bool hudSuppressedByGame;
    private bool activeReplayMode;
    private bool? replayViewerHidesHud;
    private readonly object customizationPreviewSync = new();
    private readonly Dictionary<string, LeaderboardSessionCache> customizationPreviewCaches = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> customizationPreviewRatingsChecked = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> customizationPreviewReady = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? customizationPreviewCancellation;
    private string? customizationPreviewFetchKey;
    private SampleBeatmapInfo? pendingPreviewMap;
    private string? pendingPreviewKey;
    private float requestedPreviewAccuracy;
    private bool pendingPreviewRefresh;
    private string? failedPreviewKey;
    private float latestPreviewAccuracy = 95f;
    private string? latestPreviewKey;
    private int customizationPreviewGeneration;
    private bool customizationPreviewActive;
    private bool customizationPreviewWorldSuppressed;
    private bool levelFailedWithNoFail;
    private bool sessionStartupInFlight;
    private bool SessionStartingOrActive => sessionStartupInFlight || sessionActive;
    private bool awaitingFirstScore;
    private float entranceProgress = 1f;
    private IReadonlyBeatmapData? pendingScoreData;
    private BeatmapSessionInfo? lastDetectedBeatmap;
    private OverlayViewModel lastRendererViewModel = OverlayViewModel.Hidden();
    private int runtimeReplayContextChecksRemaining;
    private object? cachedRuntimeScoreController;
    private object? cachedAudioTimeSyncController;
    private object? cachedGameplayCoreSceneSetupData;
    private object? cachedLevelScenesTransitionSetupData;
    private object? cachedStandardGameplaySceneSetupData;
    private object? cachedGameplayModifiers;
    private object? cachedPlayerSpecificSettings;

    public event Action? CustomizationPreviewDataApplied;

    public BeatSaberRuntimeCoordinator(OverlayConfig config, IOverlayLogger logger)
    {
        this.config = config ?? throw new ArgumentNullException(nameof(config));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var httpClient = new HttpClient();
        beatLeaderClient = new BeatLeaderApiClient(httpClient, new BeatLeaderRateLimiter(), logger);
        curves = new PpCurveCache(httpClient);
        scoreSaberClient = new ScoreSaberApiClient(httpClient, new BeatLeaderRateLimiter(
            TimeSpan.FromSeconds(ScoreSaberRequestInterval), () => DateTimeOffset.UtcNow, Task.Delay), logger)
        {
            RealmIdProvider = () => config.ScoreSaberRealmId
        };
        apiClient = new LeaderboardApiClientSelector(config, beatLeaderClient, scoreSaberClient);
        sessionManager = new BeatLeaderOverlaySessionManager(
            apiClient,
            new OverlayStateMachine(config),
            logger, curves, () => config.ScoreSaberRealmId);
        overlayRenderer = InGameOverlayRenderer.Create(config, logger);
        SceneManager.activeSceneChanged += OnActiveSceneChanged;
        SceneManager.sceneLoaded += OnSceneLoaded;
        EnsureOverlayInitialized();
    }

    public void StartDetectedSong(BeatmapSessionInfo beatmap)
    {
        if (beatmap == null)
        {
            throw new ArgumentNullException(nameof(beatmap));
        }

        EnsureOverlayInitialized();
        lastDetectedBeatmap = CloneBeatmapSessionInfo(beatmap);
        sessionCancellation?.Cancel();
        sessionCancellation?.Dispose();
        sessionCancellation = new CancellationTokenSource();
        ClearCustomizationPreviewCache();
        ResetRunState();
        activeReplayMode = IsReplaySession(beatmap);
        replayViewerHidesHud = activeReplayMode ? ReadViewerHudPreference() : null;
        beatmap.IsReplayMode = activeReplayMode;
        activeModifiers = ParseActiveModifiers(beatmap.ActiveModifiers);
        overlayRenderer?.Clear();

        var suppressionReason = ResolveSuppressionReason(beatmap);
        if (suppressionReason != OverlaySuppressionReason.None)
        {
            SuppressOverlaySession(suppressionReason);
            return;
        }

        sessionStartupInFlight = true;
        awaitingFirstScore = true;
        activeSongLengthSeconds = beatmap.SongLengthSeconds;
        activeBeatsPerMinute = beatmap.BeatsPerMinute;
        activeNoteTimes = NormalizeNoteTimes(beatmap.NoteTimes ?? Array.Empty<double>(), activeSongLengthSeconds, activeBeatsPerMinute);
        entranceProgress = activeNoteTimes.Count > 0 && GameplayEntrance.StartsImmediately(activeNoteTimes[0]) ? 1f : 0f;
        overlayRenderer?.SetEntranceProgress(entranceProgress);
        overlayRenderer?.SetGameplayActive(true);
        overlayRenderer?.SetHudSuppressed(false);
        overlayRenderer?.SetWorldVisible(true);
        SetRendererViewModel(GameplayEntrance.CreateView(config, apiClient.SourceName, activeModifiers));
        activeBreakWindows = BuildBreakWindows(activeNoteTimes);
        currentActiveBreakWindowIndex = -1;
        lastKnownSongTime = 0d;
        lastBreakTimelineCheckUtc = DateTimeOffset.MinValue;
        lastTimelineBreakExpanded = false;
        runtimeBeatmapTimelineLoadAttempted = false;
        if (config.DebugLogging)
            logger.Info(
                "runtime_note_timing_loaded",
                $"source=session; activeNoteTimes={activeNoteTimes.Count}; lastNoteTime={(activeNoteTimes.Count > 0 ? activeNoteTimes[activeNoteTimes.Count - 1].ToString("0.000") : "none")}; breakWindows={activeBreakWindows.Count}; bpm={(activeBeatsPerMinute.HasValue ? activeBeatsPerMinute.Value.ToString("0.###") : "unknown")}; songLength={(activeSongLengthSeconds.HasValue ? activeSongLengthSeconds.Value.ToString("0.###") : "unknown")}");
        RefreshHudSuppression(scoreController: null);

        if (entranceProgress < 1f) overlayRenderer?.StartCoroutine(PlayEntrance(sessionCancellation.Token));
        _ = StartDetectedSongAsync(beatmap, sessionCancellation.Token);
    }

    private IEnumerator PlayEntrance(CancellationToken token)
    {
        var clock = new GameplayEntrance();
        while (IsCurrentSession(token) && SessionStartingOrActive && clock.Progress < 1f)
        {
            // Do not spend the animation behind the scene transition or wait
            // for the leaderboard request. LateUpdate supplies the song clock.
            yield return null;
            if (!IsCurrentSession(token) || !SessionStartingOrActive || entranceProgress >= 1f) yield break;
            if (isPaused || !IsLikelyGameplayScene(SceneManager.GetActiveScene().name)) continue;
            var now = ReadFloat(cachedAudioTimeSyncController, "songTime", "_songTime");
            var next = clock.Advance(Math.Min(0.05f, Time.unscaledDeltaTime), isPaused, now,
                activeNoteTimes.Count > 0 ? activeNoteTimes[0] : null);
            if (next == entranceProgress) continue;
            entranceProgress = next;
            overlayRenderer?.SetEntranceProgress(next);
        }
    }

    public void Dispose()
    {
        sessionManager.End();
        SceneManager.activeSceneChanged -= OnActiveSceneChanged;
        SceneManager.sceneLoaded -= OnSceneLoaded;
        sessionCancellation?.Cancel();
        sessionCancellation?.Dispose();
        sessionCancellation = null;
        customizationPreviewCancellation?.Cancel();
        customizationPreviewCancellation?.Dispose();
        customizationPreviewCancellation = null;
        overlayRenderer?.Clear();
        if (overlayRenderer != null)
        {
            UnityEngine.Object.Destroy(overlayRenderer.gameObject);
        }
    }

    public void RecordScoreControllerUpdate(object scoreController)
    {
        if (!sessionActive && TryResumeRestartedSession(scoreController))
        {
            return;
        }

        if (scoreController == null) return;
        if (entranceProgress < 1f && awaitingFirstScore &&
            ReadInt(scoreController, "multipliedScore", "_multipliedScore") > 0)
        {
            entranceProgress = 1f;
            overlayRenderer?.SetEntranceProgress(1f);
        }
        if (sessionStartupInFlight && !runtimeBeatmapTimelineLoadAttempted)
        {
            EnsureRuntimeReferences(scoreController);
            RefreshHudSuppression(scoreController);
            EnsureRuntimeTimelineLoaded(scoreController);
        }

        if (!sessionActive)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var effectiveIntervalSeconds = Math.Max(0.25, Math.Min(3.0, config.UpdateIntervalSeconds));
        var overlaySnapshotDue = now - lastOverlaySnapshotUtc >= TimeSpan.FromSeconds(effectiveIntervalSeconds);
        var breakTimelineCheckDue = now - lastBreakTimelineCheckUtc >= TimeSpan.FromSeconds(BreakTimelineCheckIntervalSeconds);
        if (!overlaySnapshotDue && !breakTimelineCheckDue)
        {
            return;
        }

        var sampleStarted = config.DebugLogging
            ? System.Diagnostics.Stopwatch.GetTimestamp()
            : 0L;
        EnsureOverlayInitialized();
        EnsureRuntimeReferences(scoreController);
        if (!activeReplayMode && runtimeReplayContextChecksRemaining > 0)
        {
            runtimeReplayContextChecksRemaining--;
            // BeatLeader sets its replay flag after the level Init, so it is checked here during gameplay.
            // ScoreSaber replays are already caught at Init by their "Replay" game mode.
            if (ExternalReplayState.IsBeatLeaderReplay())
            {
                MarkReplayModeDetected();
            }
        }

        RefreshHudSuppression(scoreController);
        var runState = BuildRunState(scoreController, now);
        if (awaitingFirstScore)
        {
            if (runState.CurrentScore <= 0 && runState.CurrentModifiedScore <= 0)
            {
                lastOverlaySnapshotUtc = now;
                lastBreakTimelineCheckUtc = now;
                return;
            }
            awaitingFirstScore = false;
            overlaySnapshotDue = true;
        }
        var timelineBreakExpanded = IsTimelineBreakExpanded(runState);
        var breakStateChanged = breakTimelineCheckDue && timelineBreakExpanded != lastTimelineBreakExpanded;
        if (breakTimelineCheckDue)
        {
            lastBreakTimelineCheckUtc = now;
            lastTimelineBreakExpanded = timelineBreakExpanded;
        }

        if (!breakStateChanged && !overlaySnapshotDue)
        {
            // Use the existing timeline tick to seek missing opponents independently
            // of the user's visual refresh interval, without redrawing the overlay.
            if (searchPending && !pageFetchInFlight && now - lastRuntimePageFetchUtc >= RuntimeFetchInterval)
            {
                var search = sessionManager.Update(runState, fetchOnly: true);
                searchPending = search.PageToFetch.HasValue;
                if (searchPending) _ = FetchSuggestedPageAsync(search);
            }
            return;
        }

        lastOverlaySnapshotUtc = now;
        var updateStarted = config.DebugLogging
            ? System.Diagnostics.Stopwatch.GetTimestamp()
            : 0L;
        var update = sessionManager.Update(runState);
        SetRendererViewModel(update.ViewModel);
        overlayRenderer?.SetHudSuppressed(hudSuppressedByGame);
        overlayRenderer?.SetWorldVisible(IsLikelyGameplayScene(SceneManager.GetActiveScene().name) && config.Enabled && !hudSuppressedByGame);
        if (config.DebugLogging)
        {
            var updateMilliseconds = ElapsedMilliseconds(updateStarted);
            var totalMilliseconds = ElapsedMilliseconds(sampleStarted);
            logger.Info(
                "runtime_overlay_snapshot",
                $"{FormatViewModel(update.ViewModel)}; modeResolved={update.ViewModel.Mode}; score={runState.CurrentModifiedScore}; progress={runState.SongProgressRatio:0.000}; notes={runState.ScoredNotes}; misses={runState.MissCount}; badCuts={runState.BadCutCount}; songTime={runState.SongTimeSeconds:0.000}; lastNoteTime={GetLastPlannedNoteTime():0.000}; secondsSinceLastNote={runState.SecondsSinceLastNote:0.000}; secondsUntilNextScorableNote={(double.IsPositiveInfinity(runState.SecondsUntilNextScorableNote) ? "Infinity" : runState.SecondsUntilNextScorableNote.ToString("0.000"))}; isInPlannedBreak={runState.IsInPlannedBreak}; isAfterLastNote={runState.IsAfterLastNote}; hasUpcomingScorableNote={runState.HasUpcomingScorableNote}; updateMs={updateMilliseconds:0.###}; totalMs={totalMilliseconds:0.###}");
        }

        searchPending = update.PageToFetch.HasValue;
        if (searchPending)
        {
            _ = FetchSuggestedPageAsync(update);
        }
    }

    private void MarkReplayModeDetected()
    {
        // Replay affects whose score is compared, never the saved layout or timeline.
        activeReplayMode = true;
        replayViewerHidesHud = ReadViewerHudPreference();
        if (config.DebugLogging)
            logger.Info("runtime_replay_mode_detected", "Detected replay during gameplay. Using the configured display mode.");
    }

    public void MarkLevelFailed()
    {
        if (!sessionActive || activeReplayMode)
        {
            return;
        }

        if (!BeatLeaderModifierPolicy.HasNoFail(activeModifiers))
        {
            return;
        }

        if (levelFailedWithNoFail)
        {
            return;
        }

        levelFailedWithNoFail = true;
        lastOverlaySnapshotUtc = DateTimeOffset.MinValue;
        lastRuntimePageFetchUtc = DateTimeOffset.MinValue;
        if (config.DebugLogging)
            logger.Info("runtime_no_fail_penalty_active", "Real level fail detected while No Fail is enabled.");
    }

    public void SetPaused(bool paused)
    {
        EnsureOverlayInitialized();
        isPaused = paused;
        lastOverlaySnapshotUtc = DateTimeOffset.MinValue;
        overlayRenderer?.SetPaused(paused);
        overlayRenderer?.SetWorldVisible(IsLikelyGameplayScene(SceneManager.GetActiveScene().name) && config.Enabled && !hudSuppressedByGame && SessionStartingOrActive);
    }

    public void RefreshOverlayConfiguration()
    {
        EnsureOverlayInitialized();
        overlayRenderer?.Configure(config);
    }

    internal void SetPositionPreview(Pose? pose)
    {
        if (overlayRenderer != null && (customizationPreviewActive || !pose.HasValue))
            overlayRenderer.MenuPreviewPose = pose;
    }

    public void SetCustomizationPreviewVisible(bool visible, OverlayViewModel? previewViewModel = null)
    {
        EnsureOverlayInitialized();
        if (overlayRenderer == null)
        {
            return;
        }

        if (!visible)
        {
            customizationPreviewActive = false;
            ClearCustomizationPreviewCache();
            customizationPreviewWorldSuppressed = false;
            overlayRenderer.SetCustomizationPreviewActive(false);
            if (!SessionStartingOrActive && !isPaused)
            {
                SetRendererViewModel(OverlayViewModel.Hidden());
            }

            overlayRenderer.SetWorldVisible(IsLikelyGameplayScene(SceneManager.GetActiveScene().name) && config.Enabled && !hudSuppressedByGame && SessionStartingOrActive);
            overlayRenderer.SetGameplayActive(IsLikelyGameplayScene(SceneManager.GetActiveScene().name) && SessionStartingOrActive);
            return;
        }

        if (!IsLikelyMenuScene(SceneManager.GetActiveScene().name))
        {
            SetCustomizationPreviewVisible(false);
            return;
        }

        customizationPreviewActive = true;
        overlayRenderer.Configure(config);
        overlayRenderer.SetCustomizationPreviewActive(true);
        overlayRenderer.SetGameplayActive(true);
        overlayRenderer.SetWorldVisible(!customizationPreviewWorldSuppressed);
        overlayRenderer.SetHudSuppressed(false);
        SetRendererViewModel(previewViewModel ?? BuildCustomizationPreviewViewModel(null, 95f, config.PreviewExpanded));
    }

    public void UpdateCustomizationPreview(OverlayViewModel previewViewModel, bool immediate = false)
    {
        EnsureOverlayInitialized();
        if (overlayRenderer == null)
        {
            return;
        }

        if (!customizationPreviewActive || !IsLikelyMenuScene(SceneManager.GetActiveScene().name))
        {
            return;
        }

        overlayRenderer.Configure(config);
        overlayRenderer.SetCustomizationPreviewActive(true);
        overlayRenderer.SetGameplayActive(true);
        overlayRenderer.SetWorldVisible(!customizationPreviewWorldSuppressed);
        overlayRenderer.SetHudSuppressed(false);
        SetRendererViewModel(previewViewModel, immediate);
    }

    public void SetCustomizationPreviewWorldVisible(bool visible)
    {
        EnsureOverlayInitialized();
        if (overlayRenderer == null)
        {
            return;
        }

        if (!customizationPreviewActive || !IsLikelyMenuScene(SceneManager.GetActiveScene().name))
        {
            overlayRenderer.SetWorldVisible(false);
            return;
        }

        customizationPreviewWorldSuppressed = !visible;
        overlayRenderer.SetWorldVisible(visible);
        if (!visible)
        {
            return;
        }

        overlayRenderer.SetCustomizationPreviewActive(true);
        overlayRenderer.SetGameplayActive(true);
        overlayRenderer.SetHudSuppressed(false);
    }

    public OverlayViewModel BuildCustomizationPreviewViewModel(SampleBeatmapInfo? sampleMap, float accuracy, bool expanded)
    {
        sampleMap ??= SampleBeatmapInfo.Fallback;
        latestPreviewAccuracy = accuracy;
        var cacheKey = BuildCustomizationPreviewCacheKey(sampleMap, config.LeaderboardSource);
        latestPreviewKey = cacheKey;
        if (!sampleMap.HasBeatLeaderLookup)
        {
            return BuildCustomizationPreviewViewModel(sampleMap, accuracy, expanded, null);
        }

        lock (customizationPreviewSync)
        {
            if (customizationPreviewReady.Contains(cacheKey) &&
                customizationPreviewCaches.TryGetValue(cacheKey, out var cached))
            {
                return BuildCustomizationPreviewViewModel(sampleMap, accuracy, expanded, cached);
            }

            if (failedPreviewKey == cacheKey)
            {
                return BuildCustomizationPreviewViewModel(sampleMap, accuracy, expanded, null);
            }
        }

        return BuildCustomizationPreviewLoadingViewModel(sampleMap, expanded, accuracy);
    }

    public bool HasCustomizationPreviewCache(SampleBeatmapInfo? sampleMap)
    {
        if (sampleMap == null || !sampleMap.HasBeatLeaderLookup)
        {
            return false;
        }

        lock (customizationPreviewSync)
        {
            return customizationPreviewReady.Contains(BuildCustomizationPreviewCacheKey(sampleMap, config.LeaderboardSource));
        }
    }

    public bool PreviewLookupFailed(SampleBeatmapInfo map)
    {
        lock (customizationPreviewSync)
        {
            return failedPreviewKey == BuildCustomizationPreviewCacheKey(map, config.LeaderboardSource);
        }
    }

    internal int? PreviewReportedMaxScore(SampleBeatmapInfo map)
    {
        if (!map.HasBeatLeaderLookup) return null;
        lock (customizationPreviewSync)
        {
            return customizationPreviewCaches.TryGetValue(BuildCustomizationPreviewCacheKey(map, config.LeaderboardSource), out var cache)
                ? cache.ReportedMaxScore : null;
        }
    }

    public bool TryGetCustomizationPreviewRankInfo(SampleBeatmapInfo? sampleMap, out bool ranked, out double? stars)
    {
        ranked = false;
        stars = null;
        if (sampleMap == null || !sampleMap.HasBeatLeaderLookup)
        {
            return false;
        }

        lock (customizationPreviewSync)
        {
            if (!customizationPreviewCaches.TryGetValue(BuildCustomizationPreviewCacheKey(sampleMap, config.LeaderboardSource), out var cache)
                || cache.FetchedPages.Count == 0 || (cache.Ranked && cache.RankByPp && cache.Curve == null))
            {
                return false;
            }

            ranked = cache.Ranked;
            stars = cache.StarRating;
            return true;
        }
    }

    public OverlayViewModel BuildCustomizationPreviewLoadingViewModel(SampleBeatmapInfo? sampleMap, bool expanded, float accuracy)
    {
        latestPreviewAccuracy = accuracy;
        latestPreviewKey = sampleMap == null ? null : BuildCustomizationPreviewCacheKey(sampleMap, config.LeaderboardSource);
        sampleMap ??= SampleBeatmapInfo.Fallback;
        return new OverlayViewModel
        {
            Mode = expanded ? OverlayMode.Expanded : OverlayMode.Collapsed,
            DisplayName = OverlayStateMachine.PlayerLabel,
            RankText = "--",
            MapContextText = sampleMap.DisplayName,
            MessageText = $"Loading {config.LeaderboardSource} preview...",
            IsPreviewLoading = true,
            SourceName = config.LeaderboardSource,
            Rows = Array.Empty<OverlayRowViewModel>()
        };
    }

    public void RefreshCustomizationPreviewData(SampleBeatmapInfo? sampleMap, float accuracy)
    {
        var scoreSaber = string.Equals(config.LeaderboardSource, "ScoreSaber", StringComparison.OrdinalIgnoreCase);
        var realmId = scoreSaber ? config.ScoreSaberRealmId : (int?)null;
        IBeatLeaderApiClient client = scoreSaber ? scoreSaberClient : beatLeaderClient;
        var cacheKey = sampleMap is { HasBeatLeaderLookup: true }
            ? BuildCustomizationPreviewCacheKey(sampleMap, realmId)
            : null;

        latestPreviewKey = cacheKey;
        CancellationTokenSource? previous;
        CancellationTokenSource? request;
        int generation;
        lock (customizationPreviewSync)
        {
            requestedPreviewAccuracy = accuracy;
            if (string.Equals(cacheKey, customizationPreviewFetchKey, StringComparison.OrdinalIgnoreCase)) return;

            previous = customizationPreviewCancellation;
            pendingPreviewMap = null;
            pendingPreviewRefresh = false;
            failedPreviewKey = null;
            generation = ++customizationPreviewGeneration;
            var needsFetch = cacheKey != null &&
                (!customizationPreviewCaches.TryGetValue(cacheKey, out var cached) ||
                    !customizationPreviewReady.Contains(cacheKey) ||
                    NeedsCustomizationPreviewRatings(cacheKey, cached) ||
                    (cached.Ranked && cached.SupportsPp && cached.Curve == null) ||
                    (cached.FetchedPages.Count < MaxCustomizationPreviewPagesPerMap &&
                        ResolveCustomizationPreviewMissingPage(sampleMap!, accuracy, cached).HasValue));
            request = needsFetch ? new CancellationTokenSource() : null;
            customizationPreviewCancellation = request;
            customizationPreviewFetchKey = needsFetch ? cacheKey : null;
        }

        previous?.Cancel();
        previous?.Dispose();
        if (sampleMap == null || cacheKey == null || request == null) return;
        var token = request.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await BuildCustomizationPreviewCacheAsync(sampleMap, cacheKey, client, realmId, generation, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.Warn("customization_preview_fetch_failed", ex.Message);
            }

            lock (customizationPreviewSync)
            {
                if (token.IsCancellationRequested || generation != customizationPreviewGeneration) return;

                customizationPreviewFetchKey = null;
                if (customizationPreviewCaches.TryGetValue(cacheKey, out var cache) && cache.FetchedPages.Count > 0 &&
                    !(cache.Ranked && cache.RankByPp && cache.Curve == null))
                {
                    customizationPreviewReady.Add(cacheKey);
                }
                else
                {
                    customizationPreviewReady.Remove(cacheKey);
                    failedPreviewKey = cacheKey;
                }

                pendingPreviewMap = sampleMap;
                pendingPreviewKey = cacheKey;
                pendingPreviewRefresh = requestedPreviewAccuracy != accuracy;
            }
        }, CancellationToken.None);
    }

    public void ClearCustomizationPreviewCache()
    {
        CancellationTokenSource? previous;
        lock (customizationPreviewSync)
        {
            previous = customizationPreviewCancellation;
            customizationPreviewCancellation = null;
            customizationPreviewFetchKey = null;
            customizationPreviewGeneration++;
            customizationPreviewCaches.Clear();
            customizationPreviewRatingsChecked.Clear();
            customizationPreviewReady.Clear();
            pendingPreviewRefresh = false;
            failedPreviewKey = null;
            pendingPreviewMap = null;
        }

        previous?.Cancel();
        previous?.Dispose();
    }

    public void ApplyPendingCustomizationPreview()
    {
        if (!customizationPreviewActive || !IsLikelyMenuScene(SceneManager.GetActiveScene().name))
        {
            lock (customizationPreviewSync)
            {
                pendingPreviewMap = null;
                pendingPreviewRefresh = false;
            }

            return;
        }

        SampleBeatmapInfo? map;
        bool refresh;
        float requestedAccuracy;
        lock (customizationPreviewSync)
        {
            map = pendingPreviewMap;
            refresh = pendingPreviewRefresh;
            requestedAccuracy = requestedPreviewAccuracy;
            pendingPreviewMap = null;
            pendingPreviewRefresh = false;
            if (map == null || pendingPreviewKey != latestPreviewKey ||
                pendingPreviewKey != BuildCustomizationPreviewCacheKey(map, config.LeaderboardSource))
            {
                return;
            }
        }

        if (HasCustomizationPreviewCache(map) || PreviewLookupFailed(map))
        {
            UpdateCustomizationPreview(BuildCustomizationPreviewViewModel(map, latestPreviewAccuracy, config.PreviewExpanded));
        }

        CustomizationPreviewDataApplied?.Invoke();
        if (refresh && HasCustomizationPreviewCache(map))
        {
            RefreshCustomizationPreviewData(map, requestedAccuracy);
        }
    }

    private OverlayViewModel BuildCustomizationPreviewViewModel(
        SampleBeatmapInfo sampleMap,
        float accuracy,
        bool expanded,
        LeaderboardSessionCache? sourceCache)
    {
        var clampedAccuracy = Math.Max(0f, Math.Min(100f, accuracy)) / 100d;
        var maxScore = sourceCache?.EffectiveMaxScore ?? sourceCache?.MaxScore ?? sampleMap.LocalMaxScore ?? EstimateMaxScore(sampleMap.NoteCount);
        var currentScore = (int)Math.Round(maxScore * clampedAccuracy, MidpointRounding.AwayFromZero);
        var allowSyntheticRankedPreview = !sampleMap.HasBeatLeaderLookup && sampleMap.AllowRankedPreview;
        var cache = sourceCache != null && sourceCache.FetchedPages.Count > 0
            ? sourceCache
            : BuildSampleLeaderboardCache(sampleMap, maxScore, clampedAccuracy, allowSyntheticRankedPreview, config.LeaderboardSource);
        var pp = EstimatePreviewPp(sampleMap, clampedAccuracy, cache);
        var score = currentScore;
        var baseRank = ResolvePreviewRank(cache, pp.GetValueOrDefault(), score, clampedAccuracy);
        var displayName = OverlayStateMachine.PlayerLabel;
        var localModifiers = sampleMap.HasBeatLeaderLookup ? string.Empty : BuildCustomizationPreviewSampleModifiers(cache);

        return new OverlayViewModel
        {
            Mode = expanded ? OverlayMode.Expanded : OverlayMode.Collapsed,
            DisplayName = displayName,
            RankText = "#" + baseRank.ToString(),
            MapContextText = sampleMap.DisplayName,
            ModifiersText = localModifiers,
            IsRanked = cache.Ranked,
            SupportsPp = cache.SupportsPp,
            SourceName = cache.SourceName,
            ProjectedScore = score,
            Rows = BuildCustomizationPreviewRows(sampleMap, cache, baseRank, pp, clampedAccuracy, score, localModifiers)
        };
    }

    private async Task BuildCustomizationPreviewCacheAsync(
        SampleBeatmapInfo sampleMap,
        string cacheKey,
        IBeatLeaderApiClient client,
        int? realmId,
        int generation,
        CancellationToken cancellationToken)
    {
        LeaderboardSessionCache cache;
        bool needsInitialPage;
        lock (customizationPreviewSync)
        {
            if (generation != customizationPreviewGeneration) return;
            if (!customizationPreviewCaches.TryGetValue(cacheKey, out cache!))
            {
                if (customizationPreviewCaches.Count >= 8)
                {
                    var evicted = customizationPreviewCaches.Keys.First();
                    customizationPreviewCaches.Remove(evicted);
                    customizationPreviewRatingsChecked.Remove(evicted);
                    customizationPreviewReady.Remove(evicted);
                }
                cache = new LeaderboardSessionCache(sampleMap.Hash, sampleMap.Difficulty, sampleMap.Mode);
                customizationPreviewCaches[cacheKey] = cache;
            }

            needsInitialPage = cache.FetchedPages.Count == 0;
        }

        // The Default realm uses one shared curve, independent of the map.
        var defaultCurve = needsInitialPage && realmId == 1
            ? curves.GetAsync(string.Empty, realmId, string.Empty, cancellationToken)
            : null;
        if (needsInitialPage)
        {
            if (!await FetchCustomizationPreviewPageAsync(cache, client, realmId, 1, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            lock (customizationPreviewSync)
            {
                if (generation != customizationPreviewGeneration) return;
                pendingPreviewMap = sampleMap;
                pendingPreviewKey = cacheKey;
            }
        }

        Task? ratings = null;
        Task<PpCurve?>? curve = null;
        lock (customizationPreviewSync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (NeedsCustomizationPreviewRatings(cacheKey, cache))
            {
                ratings = LoadCustomizationPreviewRatingsAsync(sampleMap, cache, cacheKey, cancellationToken);
            }

            if (cache.Ranked && cache.SupportsPp && cache.Curve == null)
            {
                curve = defaultCurve ?? curves.GetAsync(cache.LeaderboardId, realmId, string.Empty, cancellationToken);
            }
        }

        if (ratings != null) await ratings.ConfigureAwait(false);
        if (curve != null && cache.RankByPp)
        {
            await ApplyCustomizationPreviewCurveAsync(cache, curve, cancellationToken).ConfigureAwait(false);
            curve = null;
        }

        var searchBudget = realmId.HasValue ? 12 : MaxCustomizationPreviewPagesPerRefresh;
        for (var i = 0; i < searchBudget; i++)
        {
            int? pageToFetch;
            lock (customizationPreviewSync)
            {
                if (generation != customizationPreviewGeneration || cache.FetchedPages.Count >= MaxCustomizationPreviewPagesPerMap) break;
                pageToFetch = ResolveCustomizationPreviewMissingPage(sampleMap, requestedPreviewAccuracy, cache);
            }

            if (!pageToFetch.HasValue ||
                !await FetchCustomizationPreviewPageAsync(cache, client, realmId, pageToFetch.Value, cancellationToken).ConfigureAwait(false))
            {
                break;
            }
        }

        if (curve != null)
        {
            await ApplyCustomizationPreviewCurveAsync(cache, curve, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ApplyCustomizationPreviewCurveAsync(
        LeaderboardSessionCache cache, Task<PpCurve?> curve, CancellationToken cancellationToken)
    {
        var availableCurve = await curve.ConfigureAwait(false);
        lock (customizationPreviewSync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            cache.Curve = availableCurve;
        }
    }

    private bool NeedsCustomizationPreviewRatings(string cacheKey, LeaderboardSessionCache cache)
    {
        return cache.SourceName == "BeatLeader" &&
            (!cache.MaxScore.HasValue || (cache.Ranked && !cache.StarRating.HasValue)) &&
            !customizationPreviewRatingsChecked.Contains(cacheKey);
    }

    private int? ResolveCustomizationPreviewMissingPage(SampleBeatmapInfo sampleMap, float accuracy, LeaderboardSessionCache cache)
    {
        if (!cache.HasUsableRows) return null;

        var rankByPp = cache.Ranked && cache.RankByPp;
        if (rankByPp && cache.Curve == null) return null;

        var clampedAccuracy = Math.Max(0f, Math.Min(100f, accuracy)) / 100d;
        var maxScore = cache.EffectiveMaxScore ?? cache.MaxScore ?? sampleMap.LocalMaxScore ?? EstimateMaxScore(sampleMap.NoteCount);
        var target = rankByPp
            ? EstimatePreviewPp(sampleMap, clampedAccuracy, cache).GetValueOrDefault()
            : Math.Round(maxScore * clampedAccuracy, MidpointRounding.AwayFromZero);

        var (lowerRank, upperRank) = clampedAccuracy <= 0d && cache.TotalScores > 0
            ? (cache.TotalScores + 1, cache.TotalScores + 1)
            : FindPreviewRankBounds(cache, target, rankByPp);
        if (lowerRank == upperRank)
        {
            var window = BuildPreviewRankSelection(lowerRank, OverlayConfig.MaxVisiblePlayerCount);
            if (window.Count <= 1) return null;

            // The projected local row shifts later display ranks by one.
            return cache.FindFirstMissingPageInRange(window[0], window[window.Count - 1] - 1, reverse: false);
        }

        var firstPage = cache.GetPageForRank(lowerRank);
        var lastPage = Math.Min(GetMaxPreviewPage(cache), cache.GetPageForRank(upperRank));
        if (cache.SourceName == "ScoreSaber" && lastPage > firstPage)
        {
            var middle = firstPage + (lastPage - firstPage) / 2;
            if (!cache.FetchedPages.Contains(middle)) return middle;
        }
        var estimatedPage = EstimatePreviewPage(cache, target, rankByPp);
        if (estimatedPage.HasValue)
        {
            var page = Math.Max(firstPage, Math.Min(lastPage, estimatedPage.Value));
            if (!cache.FetchedPages.Contains(page)) return page;
        }

        return cache.FindFirstMissingPageInRange(lowerRank, upperRank, reverse: false);
    }

    private static (int Lower, int Upper) FindPreviewRankBounds(LeaderboardSessionCache cache, double target, bool rankByPp)
    {
        var lower = 1;
        var upper = cache.TotalScores > 0
            ? cache.TotalScores + 1
            : GetMaxPreviewPage(cache) * Math.Max(1, cache.ItemsPerPage) + 1;
        foreach (var row in cache.ScoresByRank.Values.OrderBy(row => row.Rank))
        {
            var value = rankByPp ? row.Pp.GetValueOrDefault() : row.ModifiedScore;
            if (row.Rank <= 0 || value <= 0d) continue;

            if (target > value)
            {
                upper = row.Rank;
                break;
            }

            lower = row.Rank + 1;
        }

        return (lower, Math.Max(lower, upper));
    }

    private static int? EstimatePreviewPage(LeaderboardSessionCache cache, double target, bool rankByPp)
    {
        var ranges = BuildPreviewPageRanges(cache, rankByPp);
        if (ranges.Count == 0)
        {
            return null;
        }

        var maxPage = GetMaxPreviewPage(cache);
        if (target >= ranges[0].MaxValue)
        {
            return 1;
        }

        for (var i = 0; i < ranges.Count - 1; i++)
        {
            var upper = ranges[i];
            var lower = ranges[i + 1];
            if (target < upper.MinValue && target >= lower.MaxValue)
            {
                var pageSpan = Math.Max(1, lower.Page - upper.Page);
                var valueSpan = Math.Max(0.001d, upper.MinValue - lower.MaxValue);
                var t = Math.Max(0d, Math.Min(1d, (upper.MinValue - target) / valueSpan));
                return ClampPreviewPage(upper.Page + (int)Math.Round(pageSpan * t), maxPage);
            }
        }

        var last = ranges[ranges.Count - 1];
        if (target < last.MinValue)
        {
            var dropPerPage = EstimatePreviewValueDropPerPage(ranges, last);
            var extraPages = Math.Max(1, (int)Math.Ceiling((last.MinValue - target) / dropPerPage));
            return ClampPreviewPage(last.Page + extraPages, maxPage);
        }

        // If the estimate lands on a cached page, search for the missing rows in the rank interval.
        return null;
    }

    private static IReadOnlyList<PreviewPageRange> BuildPreviewPageRanges(LeaderboardSessionCache cache, bool rankByPp)
    {
        return cache.ScoresByRank.Values
            .Where(row => row.Rank > 0 && (!rankByPp || row.Pp.GetValueOrDefault() > 0d))
            .GroupBy(row => cache.GetPageForRank(row.Rank))
            .Select(group =>
            {
                var values = group.Select(row => rankByPp ? row.Pp.GetValueOrDefault() : row.ModifiedScore).ToList();
                return new PreviewPageRange(group.Key, values.Min(), values.Max());
            })
            .OrderBy(range => range.Page)
            .ToList();
    }

    private static double EstimatePreviewValueDropPerPage(IReadOnlyList<PreviewPageRange> ranges, PreviewPageRange fallbackRange)
    {
        if (ranges.Count >= 2)
        {
            var previous = ranges[ranges.Count - 2];
            var last = ranges[ranges.Count - 1];
            var pageSpan = Math.Max(1, last.Page - previous.Page);
            var drop = Math.Max(0.001d, previous.MinValue - last.MinValue);
            return Math.Max(0.25d, drop / pageSpan);
        }

        return Math.Max(0.25d, fallbackRange.MaxValue - fallbackRange.MinValue);
    }

    private static int GetMaxPreviewPage(LeaderboardSessionCache cache)
    {
        if (cache.TotalScores <= 0)
        {
            return Math.Max(1, cache.FetchedPages.DefaultIfEmpty(1).Max() + 1);
        }

        return Math.Max(1, cache.GetPageForRank(cache.TotalScores));
    }

    private static int ClampPreviewPage(int page, int maxPage)
    {
        return Math.Max(1, Math.Min(Math.Max(1, maxPage), page));
    }

    private readonly struct PreviewPageRange
    {
        public PreviewPageRange(int page, double minValue, double maxValue)
        {
            Page = Math.Max(1, page);
            MinValue = Math.Max(0d, minValue);
            MaxValue = Math.Max(MinValue, maxValue);
        }

        public int Page { get; }

        public double MinValue { get; }

        public double MaxValue { get; }
    }

    private async Task<bool> FetchCustomizationPreviewPageAsync(
        LeaderboardSessionCache cache,
        IBeatLeaderApiClient client,
        int? realmId,
        int page,
        CancellationToken cancellationToken)
    {
        lock (customizationPreviewSync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cache.FetchedPages.Contains(page) || cache.FetchedPages.Count >= MaxCustomizationPreviewPagesPerMap)
            {
                return false;
            }
        }

        if (realmId.HasValue && realmId != config.ScoreSaberRealmId) return false;

        var result = await client.GetLeaderboardScoresAsync(
            cache.Hash,
            cache.Difficulty,
            cache.Mode,
            page,
            realmId.HasValue ? BeatLeaderOverlaySessionManager.ScoreSaberPageSize : PreviewPageSize,
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (!result.IsSuccess || result.Value == null)
        {
            logger.Warn("customization_preview_page_fetch_failed", result.ErrorMessage ?? $"Could not fetch preview page {page}.");
            return false;
        }

        var container = result.Value.Container;
        if (container == null || !container.MatchesRequestedRealm(realmId) ||
            !string.Equals(container.SourceName, client.SourceName, StringComparison.OrdinalIgnoreCase) ||
            result.Value.Metadata?.Page != page)
        {
            logger.Warn("customization_preview_page_rejected", "Response belongs to a different provider, realm, or page.");
            return false;
        }

        try
        {
            lock (customizationPreviewSync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                cache.ApplyPage(result.Value);
            }

            return true;
        }
        catch (ArgumentException ex)
        {
            logger.Warn("customization_preview_page_rejected", ex.Message);
            return false;
        }
    }

    private async Task LoadCustomizationPreviewRatingsAsync(
        SampleBeatmapInfo sampleMap, LeaderboardSessionCache cache, string cacheKey, CancellationToken cancellationToken)
    {
        try
        {
            var song = await beatLeaderClient.GetSongByHashAsync(sampleMap.Hash, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!song.IsSuccess || song.Value == null) return;

            var matched = song.Value.ResolveDifficulties()
                .FirstOrDefault(difficulty => ModeMatches(difficulty.ModeName, sampleMap.Mode) && DifficultyMatches(difficulty.DifficultyName, sampleMap.Difficulty));

            lock (customizationPreviewSync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (matched != null)
                {
                    cache.ApplyMaxScore(matched.MaxScore);
                    cache.ApplyDifficultyRatings(matched.Stars, matched.PredictedAcc, matched.PassRating, matched.AccRating, matched.TechRating);
                }

                if (customizationPreviewCaches.TryGetValue(cacheKey, out var current) && ReferenceEquals(cache, current))
                {
                    customizationPreviewRatingsChecked.Add(cacheKey);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Warn("customization_preview_ratings_fetch_failed", ex.Message);
        }
    }

    private IReadOnlyList<OverlayRowViewModel> BuildCustomizationPreviewRows(
        SampleBeatmapInfo sampleMap,
        LeaderboardSessionCache cache,
        int projectedRank,
        double? pp,
        double accuracy,
        int score,
        string localModifiers)
    {
        const int targetRows = OverlayConfig.MaxVisiblePlayerCount;

        var selectedRanks = BuildPreviewRankSelection(projectedRank, targetRows);
        var rows = cache.GetNearbyRows(projectedRank, targetRows + 4)
            .Select(row => ToCustomizationPreviewRow(sampleMap, cache, row, row.Rank >= projectedRank ? row.Rank + 1 : row.Rank))
            .Where(row => selectedRanks.Contains(row.Rank))
            .ToList();

        if (rows.Count < targetRows - 1)
        {
            rows.AddRange(cache.ScoresByRank.Values
                .Select(row => ToCustomizationPreviewRow(sampleMap, cache, row, row.Rank >= projectedRank ? row.Rank + 1 : row.Rank))
                .Where(row => selectedRanks.Contains(row.Rank))
                .Where(row => rows.All(existing => !string.Equals(existing.PlayerId, row.PlayerId, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(row => Math.Abs(row.Rank - projectedRank))
                .Take(targetRows));
        }

        rows.Add(new OverlayRowViewModel
        {
            Rank = projectedRank,
            PlayerName = OverlayStateMachine.PlayerLabel,
            ValueText = OverlayStateMachine.FormatRowPp(cache, pp, isLocalPlayer: true),
            Modifiers = localModifiers,
            Accuracy = accuracy,
            Score = score,
            IsLocalPlayer = true,
            IsProjected = true
        });

        foreach (var rank in selectedRanks)
        {
            if (rank == projectedRank || rows.Any(row => row.Rank == rank))
            {
                continue;
            }

            rows.Add(new OverlayRowViewModel
            {
                Rank = rank,
                PlayerName = BuildPreviewGenericPlayerName(rank),
                ValueText = cache.Ranked ? "--" : string.Empty,
                IsLocalPlayer = false,
                IsProjected = true
            });
        }

        return rows
            .GroupBy(row => row.IsLocalPlayer ? "__local" : (!string.IsNullOrWhiteSpace(row.PlayerId) ? row.PlayerId : row.PlayerName), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(row => row.Rank)
            .Take(targetRows)
            .ToList();
    }

    private static OverlayRowViewModel ToCustomizationPreviewRow(SampleBeatmapInfo sampleMap, LeaderboardSessionCache cache, BeatLeaderScoreRow row, int displayRank)
    {
        return new OverlayRowViewModel
        {
            Rank = displayRank,
            PlayerId = row.PlayerId,
            PlayerName = SanitizeCustomizationPreviewPlayerName(row.PlayerName, displayRank, sampleMap.HasBeatLeaderLookup),
            ValueText = OverlayStateMachine.FormatRowPp(cache, row.Pp, isLocalPlayer: false),
            Modifiers = row.Modifiers,
            Accuracy = cache.DisplayAccuracy(row, sampleMap.LocalMaxScore ?? EstimateMaxScore(sampleMap.NoteCount)),
            Score = row.ModifiedScore > 0 ? row.ModifiedScore : null,
            IsLocalPlayer = false,
            IsProjected = false
        };
    }

    private static string SanitizeCustomizationPreviewPlayerName(string? playerName, int displayRank, bool allowRealLeaderboardName)
    {
        if (allowRealLeaderboardName && !string.IsNullOrWhiteSpace(playerName))
        {
            return playerName!.Trim();
        }

        return BuildPreviewGenericPlayerName(displayRank);
    }

    private static string BuildPreviewGenericPlayerName(int rank)
    {
        return "Player " + Math.Max(1, rank).ToString(CultureInfo.InvariantCulture);
    }

    private static string BuildCustomizationPreviewSampleModifiers(LeaderboardSessionCache cache)
    {
        return string.Equals(cache.SourceName, "ScoreSaber", StringComparison.OrdinalIgnoreCase)
            ? "SF"
            : "BE";
    }

    private static IReadOnlyList<int> BuildPreviewRankSelection(int projectedRank, int count)
    {
        if (count <= 0)
        {
            return Array.Empty<int>();
        }

        var rows = new List<int>();
        var above = Math.Max(0, count / 2);
        var start = Math.Max(1, projectedRank - above);
        var missingAbove = Math.Max(0, above - (projectedRank - start));
        while (rows.Count < count)
        {
            rows.Add(start + rows.Count);
        }

        if (!rows.Contains(projectedRank))
        {
            rows[rows.Count - 1] = projectedRank;
            rows.Sort();
        }

        return rows;
    }

    private static int ResolvePreviewRank(LeaderboardSessionCache cache, double pp, int score, double accuracy)
    {
        if (!cache.HasUsableRows) return 1;
        if (accuracy <= 0d && cache.TotalScores > 0) return cache.TotalScores + 1;

        var rankByPp = cache.Ranked && cache.RankByPp;
        var (lower, upper) = FindPreviewRankBounds(cache, rankByPp ? pp : score, rankByPp);
        return lower == upper || upper > cache.TotalScores ? lower : upper;
    }

    private string BuildCustomizationPreviewCacheKey(SampleBeatmapInfo sampleMap, string leaderboardSource)
    {
        var realmId = string.Equals(leaderboardSource, "ScoreSaber", StringComparison.OrdinalIgnoreCase)
            ? config.ScoreSaberRealmId
            : (int?)null;
        return BuildCustomizationPreviewCacheKey(sampleMap, realmId);
    }

    private static string BuildCustomizationPreviewCacheKey(SampleBeatmapInfo sampleMap, int? realmId)
    {
        var source = realmId.HasValue ? $"ScoreSaber:{realmId.Value}" : "BeatLeader";
        return $"{source}:{sampleMap.Hash}:{sampleMap.Difficulty}:{sampleMap.Mode}";
    }

    private static bool ModeMatches(string? left, string? right)
    {
        return string.Equals(NormalizeToken(left), NormalizeToken(right), StringComparison.OrdinalIgnoreCase);
    }

    private static bool DifficultyMatches(string? left, string? right)
    {
        return string.Equals(NormalizeToken(left), NormalizeToken(right), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return value!.Replace(" ", string.Empty).Replace("+", "Plus")!.Trim();
    }

    private static LeaderboardSessionCache BuildSampleLeaderboardCache(
        SampleBeatmapInfo sampleMap,
        int maxScore,
        double targetAccuracy,
        bool allowRankedPreview,
        string leaderboardSource)
    {
        var estimatedStars = EstimateSampleStars(sampleMap);
        var useScoreSaberCurve = string.Equals(leaderboardSource, "ScoreSaber", StringComparison.OrdinalIgnoreCase);
        var sourceName = useScoreSaberCurve ? "ScoreSaber" : "BeatLeader";
        var cache = new LeaderboardSessionCache(sampleMap.Key, sampleMap.Difficulty, "Standard");
        cache.ApplyPage(new LeaderboardScoresResponse
        {
            Metadata = new LeaderboardMetadata
            {
                Page = 1,
                ItemsPerPage = 100,
                Total = 5000
            },
            Container = new LeaderboardContainer
            {
                LeaderboardId = "sample-" + Math.Abs(sampleMap.Key.GetHashCode()).ToString(),
                Ranked = allowRankedPreview,
                MaxScore = maxScore,
                Stars = allowRankedPreview ? estimatedStars : null,
                SourceName = sourceName,
                RankByPp = !useScoreSaberCurve,
                SupportsPp = allowRankedPreview,
                UsesScoreSaberPpCurve = useScoreSaberCurve
            },
            Data = BuildSampleRows(maxScore, targetAccuracy, sampleMap, estimatedStars, allowRankedPreview, useScoreSaberCurve)
        });

        return cache;
    }

    private static List<BeatLeaderScoreDto> BuildSampleRows(
        int maxScore,
        double targetAccuracy,
        SampleBeatmapInfo sampleMap,
        double estimatedStars,
        bool allowRankedPreview,
        bool useScoreSaberCurve)
    {
        var rows = new List<BeatLeaderScoreDto>();
        const int totalRows = 5000;
        for (var i = 0; i < totalRows; i++)
        {
            var rank = i + 1;
            var topAccuracy = Math.Min(0.9999d, 0.992d + (estimatedStars * 0.00045d));
            var floorAccuracy = 0.015d;
            var t = totalRows <= 1 ? 0d : (double)i / (totalRows - 1);
            var rowAccuracy = Math.Max(floorAccuracy, topAccuracy - (Math.Pow(t, 0.593d) * (topAccuracy - floorAccuracy)));
            var score = Math.Max(1, (int)Math.Round(maxScore * rowAccuracy, MidpointRounding.AwayFromZero));
            var pp = allowRankedPreview ? SyntheticPreviewPp(estimatedStars, rowAccuracy) : 0d;
            rows.Add(new BeatLeaderScoreDto
            {
                Id = rank,
                Rank = rank,
                BaseScore = score,
                ModifiedScore = score,
                Accuracy = rowAccuracy,
                Pp = pp,
                Modifiers = allowRankedPreview
                    ? useScoreSaberCurve
                        ? rank % 7 == 0 ? "SF" : string.Empty
                        : rank % 7 == 0 ? "SF,BE" : rank % 3 == 0 ? "BE" : string.Empty
                    : string.Empty,
                Player = new BeatLeaderPlayerDto
                {
                    Id = "sample-" + rank.ToString(),
                    Name = "Player " + rank.ToString()
                }
            });
        }

        return rows;
    }

    internal static int EstimateMaxScore(int noteCount)
    {
        noteCount = Math.Max(1, noteCount);
        if (noteCount == 1)
        {
            return 115;
        }

        if (noteCount <= 5)
        {
            return 115 * (1 + ((noteCount - 1) * 2));
        }

        if (noteCount <= 13)
        {
            return 115 * (1 + (4 * 2) + ((noteCount - 5) * 4));
        }

        return 115 * (1 + (4 * 2) + (8 * 4) + ((noteCount - 13) * 8));
    }

    private static double EstimateSampleStars(SampleBeatmapInfo sampleMap)
    {
        var durationMinutes = Math.Max(0.5d, sampleMap.DurationSeconds / 60d);
        var notesPerSecond = sampleMap.NoteCount / Math.Max(1d, sampleMap.DurationSeconds);
        var difficultyBonus = sampleMap.Difficulty.IndexOf("ExpertPlus", StringComparison.OrdinalIgnoreCase) >= 0 ? 2.8d
            : sampleMap.Difficulty.IndexOf("Expert", StringComparison.OrdinalIgnoreCase) >= 0 ? 1.6d
            : sampleMap.Difficulty.IndexOf("Hard", StringComparison.OrdinalIgnoreCase) >= 0 ? 0.7d
            : 0.2d;
        var density = Math.Pow(Math.Max(0.1d, notesPerSecond), 1.18d) * 1.35d;
        var lengthBonus = Math.Min(1.4d, durationMinutes * 0.22d);
        return Math.Max(1d, Math.Min(16d, density + difficultyBonus + lengthBonus));
    }

    // Bundled fictional maps only need sample values to demonstrate the layout.
    private static double SyntheticPreviewPp(double stars, double accuracy) => stars * 50d * accuracy;

    private static double? EstimatePreviewPp(SampleBeatmapInfo sampleMap, double accuracy, LeaderboardSessionCache cache)
    {
        if (!cache.Ranked || !cache.SupportsPp) return null;
        if (!sampleMap.HasBeatLeaderLookup) return SyntheticPreviewPp(EstimateSampleStars(sampleMap), accuracy);
        return cache.Curve?.Calculate(accuracy, cache.StarRating.GetValueOrDefault(), cache.PositiveModifiers, false);
    }

    private static double NormalizeAccuracy(double? accuracy)
    {
        var value = accuracy.GetValueOrDefault();
        if (value <= 0d)
        {
            return 0d;
        }

        return value > 1.0001d ? Clamp01(value / 100d) : Clamp01(value);
    }

    private static double Clamp01(double value)
    {
        if (value < 0d)
        {
            return 0d;
        }

        if (value > 1d)
        {
            return 1d;
        }

        return value;
    }

    public void SetMenuPreviewVisible(bool visible)
    {
        EnsureOverlayInitialized();
        if (!visible)
        {
            overlayRenderer?.SetCustomizationPreviewActive(false);
            overlayRenderer?.SetWorldVisible(IsLikelyGameplayScene(SceneManager.GetActiveScene().name) && config.Enabled && !hudSuppressedByGame && SessionStartingOrActive);
            overlayRenderer?.SetGameplayActive(IsLikelyGameplayScene(SceneManager.GetActiveScene().name) && SessionStartingOrActive);
            return;
        }

        SetCustomizationPreviewVisible(false);
    }

    public void HandleGameplayExit(string reason)
    {
        ClearCustomizationPreviewCache();
        EndActiveSession(reason);
    }

    private bool TryResumeRestartedSession(object scoreController)
    {
        if (scoreController == null || sessionStartupInFlight || lastDetectedBeatmap == null)
        {
            return false;
        }

        if (!IsLikelyGameplayScene(SceneManager.GetActiveScene().name))
        {
            return false;
        }

        if (config.DebugLogging)
            logger.Info("runtime_restart_session_resuming", "ScoreController updated while no overlay session was active; restarting from last detected beatmap.");
        StartDetectedSong(CloneBeatmapSessionInfo(lastDetectedBeatmap));
        return true;
    }

    private async Task StartDetectedSongAsync(BeatmapSessionInfo beatmap, CancellationToken cancellationToken)
    {
        // Gameplay hooks enter on Unity's main thread. Retain its synchronization
        // context across I/O before touching renderer objects or runtime state.
        try
        {
            if (!IsCurrentSession(cancellationToken)) return;
            string? resolvedPlayerId = null;
            if (!beatmap.IsReplayMode)
            {
                if (IsScoreSaberMode())
                {
                    resolvedPlayerId = TryResolveScoreSaberPlayerId();
                }
                else
                {
                    var oauthIdentity = await TryResolveBeatLeaderOAuthIdentityAsync(cancellationToken).ConfigureAwait(true);
                    if (!IsCurrentSession(cancellationToken)) return;
                    if (!string.IsNullOrWhiteSpace(oauthIdentity?.Id))
                    {
                        resolvedPlayerId = oauthIdentity!.Id!.Trim();
                    }

                    if (string.IsNullOrWhiteSpace(resolvedPlayerId))
                    {
                        resolvedPlayerId = TryResolveBeatLeaderPlayerIdFromLocalMetadata();
                    }
                }
            }

            var sessionStartedAt = config.DebugLogging ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            var result = await sessionManager.StartAsync(
                beatmap,
                resolvedPlayerId,
                cancellationToken).ConfigureAwait(true);

            if (!IsCurrentSession(cancellationToken)) return;

            if (config.DebugLogging)
                logger.Info("runtime_session_start_result", $"{apiClient.SourceName} {beatmap.Difficulty}/{beatmap.Mode} started={result.IsStarted} rows={result.Cache?.ScoresByRank.Count ?? 0} elapsedMs={ElapsedMilliseconds(sessionStartedAt):0} HUD hidden={hudSuppressedByGame} replay={activeReplayMode}");

            if (!result.IsStarted)
            {
                lastDetectedBeatmap = null;
                SetRendererViewModel(OverlayViewModel.Unavailable(result.ErrorMessage ?? $"{apiClient.SourceName} leaderboard unavailable."));
                overlayRenderer?.SetWorldVisible(false);
                overlayRenderer?.SetGameplayActive(false);
                overlayRenderer?.SetHudSuppressed(false);
                return;
            }

            activeLeaderboard = result.Cache;
            if (awaitingFirstScore)
                SetRendererViewModel(GameplayEntrance.CreateView(config, apiClient.SourceName, activeModifiers, activeLeaderboard));
            if (pendingScoreData != null)
            {
                ApplyRuntimeMaxScore(pendingScoreData);
                pendingScoreData = null;
            }
            sessionActive = true;
            overlayRenderer?.SetGameplayActive(true);
            overlayRenderer?.SetHudSuppressed(hudSuppressedByGame);
            overlayRenderer?.SetWorldVisible(config.Enabled && !hudSuppressedByGame);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (config.DebugLogging)
                logger.Info("runtime_session_cancelled", "Cancelled previous session startup.");
        }
        catch (Exception ex)
        {
            if (!IsCurrentSession(cancellationToken)) return;
            lastDetectedBeatmap = null;
            logger.Error("runtime_session_start_failed", ex.ToString());
            SetRendererViewModel(OverlayViewModel.Hidden());
            overlayRenderer?.SetWorldVisible(false);
            overlayRenderer?.SetGameplayActive(false);
            overlayRenderer?.SetHudSuppressed(false);
        }
        finally
        {
            if (IsCurrentSession(cancellationToken))
            {
                sessionStartupInFlight = false;
                pendingScoreData = null;
            }
        }
    }

    private bool IsCurrentSession(CancellationToken token)
    {
        return !token.IsCancellationRequested
            && sessionCancellation != null
            && sessionCancellation.Token == token;
    }

    private bool IsScoreSaberMode()
    {
        return string.Equals(config.LeaderboardSource, "ScoreSaber", StringComparison.OrdinalIgnoreCase);
    }

    private string? TryResolveScoreSaberPlayerId()
    {
        var configuredPlayerId = Environment.GetEnvironmentVariable("SCORESABER_PLAYER_ID");
        if (IsLikelyScoreSaberPlayerId(configuredPlayerId))
        {
            if (config.DebugLogging)
                logger.Info("runtime_scoresaber_player_id_resolved", "Resolved ScoreSaber player id from SCORESABER_PLAYER_ID.");
            return configuredPlayerId!.Trim();
        }

        var localPlatformId = TryResolveBeatSaberPlatformUserId();
        if (IsLikelyScoreSaberPlayerId(localPlatformId))
        {
            if (config.DebugLogging)
                logger.Info("runtime_scoresaber_player_id_resolved", "Resolved ScoreSaber player id from local Beat Saber platform user id.");
            return localPlatformId!.Trim();
        }

        return null;
    }

    private string? TryResolveBeatSaberPlatformUserId()
    {
        try
        {
            var candidates = new List<object?>();
            foreach (var typeName in new[] { "PlayerDataModel", "PlatformUserModel", "UserInfo" })
            {
                var type = AppDomain.CurrentDomain
                    .GetAssemblies()
                    .Select(assembly => assembly.GetType(typeName, throwOnError: false, ignoreCase: false))
                    .FirstOrDefault(type => type != null);
                if (type == null)
                {
                    continue;
                }

                if (!typeof(UnityEngine.Object).IsAssignableFrom(type))
                {
                    continue;
                }

                var objects = UnityEngine.Resources.FindObjectsOfTypeAll(type);
                if (objects != null)
                {
                    candidates.AddRange(objects.Cast<object?>());
                }
            }

            foreach (var candidate in candidates)
            {
                var userId = ReadStringDeep(candidate, maxDepth: 3, new HashSet<object>(), "userId", "_userId", "platformUserId", "_platformUserId", "platformId", "_platformId");
                if (IsLikelyScoreSaberPlayerId(userId))
                {
                    return userId!.Trim();
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warn("runtime_scoresaber_player_id_unavailable", ex.Message);
        }

        return null;
    }

    private static bool IsLikelyScoreSaberPlayerId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value!.Trim();
        return trimmed.Length >= 8
            && trimmed.Length <= 32
            && trimmed.All(char.IsDigit);
    }

    private async Task<BeatLeaderOAuthIdentityDto?> TryResolveBeatLeaderOAuthIdentityAsync(CancellationToken cancellationToken)
    {
        var accessToken = ResolveBeatLeaderAccessToken();
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return null;
        }

        try
        {
            var result = await sessionManager.ApiClient.GetOAuthIdentityAsync(accessToken!, cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess || result.Value == null)
            {
                return null;
            }

            return result.Value;
        }
        catch (Exception ex)
        {
            logger.Warn("runtime_oauth_identity_failed", ex.Message);
            return null;
        }
    }

    private static string? ResolveBeatLeaderAccessToken()
    {
        var token = Environment.GetEnvironmentVariable("BEATLEADER_ACCESS_TOKEN");
        return string.IsNullOrWhiteSpace(token) ? null : token.Trim();
    }

    private string? TryResolveBeatLeaderPlayerIdFromLocalMetadata()
    {
        var configuredPlayerId = Environment.GetEnvironmentVariable("BEATLEADER_PLAYER_ID");
        if (IsLikelyBeatLeaderPlayerId(configuredPlayerId))
        {
            return configuredPlayerId!.Trim();
        }

        try
        {
            var replaysDirectory = Path.Combine(GetBeatSaberRootDirectory(), "UserData", "BeatLeader", "Replays");
            if (!Directory.Exists(replaysDirectory))
            {
                return null;
            }

            var candidate = Directory.EnumerateFiles(replaysDirectory, "*.bsor", SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .Where(file => file.Exists)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Select(file => BeatLeaderReplayPlayerIdPattern.Match(file.Name))
                .Where(match => match.Success)
                .Select(match => match.Groups["id"].Value)
                .FirstOrDefault(IsLikelyBeatLeaderPlayerId);

            if (!string.IsNullOrWhiteSpace(candidate))
            {
                if (config.DebugLogging)
                    logger.Info("runtime_local_player_id_resolved", "Resolved BeatLeader player id from local replay metadata.");
                return candidate.Trim();
            }
        }
        catch (Exception ex)
        {
            logger.Warn("runtime_local_player_id_unavailable", ex.Message);
        }

        return null;
    }

    private static bool IsLikelyBeatLeaderPlayerId(string? value)
    {
        return !string.IsNullOrWhiteSpace(value)
            && value!.Trim().Length >= 16
            && value.Trim().Length <= 20
            && value.Trim().All(char.IsDigit);
    }

    private static string GetBeatSaberRootDirectory()
    {
        var pluginPath = Assembly.GetExecutingAssembly().Location;
        var pluginDirectory = Path.GetDirectoryName(pluginPath);
        if (!string.IsNullOrWhiteSpace(pluginDirectory))
        {
            var directory = new DirectoryInfo(pluginDirectory);
            return directory.Parent?.FullName ?? directory.FullName;
        }

        return Environment.CurrentDirectory;
    }

    private async Task FetchSuggestedPageAsync(OverlayUpdateResult update)
    {
        if (pageFetchInFlight || sessionCancellation == null || !update.PageToFetch.HasValue)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (now - lastRuntimePageFetchUtc < RuntimeFetchInterval)
        {
            return;
        }

        var token = sessionCancellation.Token;
        lastRuntimePageFetchUtc = now;
        pageFetchInFlight = true;
        try
        {
            await sessionManager.TryFetchSuggestedPageAsync(update, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsCurrentSession(token)) logger.Warn("runtime_page_fetch_failed", ex.Message);
        }
        finally
        {
            if (IsCurrentSession(token)) pageFetchInFlight = false;
        }
    }

    private TimeSpan RuntimeFetchInterval =>
        TimeSpan.FromSeconds(IsScoreSaberMode() ? ScoreSaberRequestInterval : 1d);

    private BeatmapRunState BuildRunState(object scoreController, DateTimeOffset now)
    {
        EnsureRuntimeReferences(scoreController);
        var audioTimeSyncController = cachedAudioTimeSyncController;
        var songTime = ReadFloat(audioTimeSyncController, "songTime", "_songTime") ?? 0f;
        lastKnownSongTime = songTime;
        var songLength = ReadFloat(audioTimeSyncController, "songLength") ?? 0f;
        if (songLength > 0 && !activeSongLengthSeconds.HasValue)
        {
            activeSongLengthSeconds = songLength;
        }

        if (!runtimeBeatmapTimelineLoadAttempted)
        {
            EnsureRuntimeTimelineLoaded(scoreController);
        }
        var progress = songLength > 0 ? Math.Max(0, Math.Min(1, songTime / songLength)) : 0;
        var currentScore = ReadInt(scoreController, "multipliedScore", "_multipliedScore") ?? 0;
        var currentModifiedScore = ReadInt(scoreController, "modifiedScore", "_modifiedScore") ?? 0;
        if (!levelFailedWithNoFail && !activeReplayMode && BeatLeaderModifierPolicy.HasNoFail(activeModifiers))
        {
            // The game latches this even when no score has been earned at the time of failure.
            var energyCounter = ReadMember(scoreController, "_gameEnergyCounter", "gameEnergyCounter");
            if (ReadBool(energyCounter, "_didReach0Energy", "didReach0Energy")
                ?? ShouldInferNoFailPenaltyFromScore(currentScore, currentModifiedScore))
                MarkLevelFailed();
        }

        // Replays may seek backwards. Only use the current frame's score evidence there.
        var failedNoFail = activeReplayMode
            ? ShouldInferNoFailPenaltyFromScore(currentScore, currentModifiedScore)
            : levelFailedWithNoFail;
        var rawMax = ReadInt(scoreController, "immediateMaxPossibleMultipliedScore", "_immediateMaxPossibleMultipliedScore");
        var immediateMaxPossibleValue = rawMax is > 0 ? rawMax.Value
            : ReadInt(scoreController, "immediateMaxPossibleModifiedScore", "_immediateMaxPossibleModifiedScore") ?? 0;
        var accuracyScore = rawMax is > 0 ? currentScore : currentModifiedScore;
        var liveAccuracy = immediateMaxPossibleValue > 0
            ? Math.Max(0, Math.Min(1, (double)accuracyScore / immediateMaxPossibleValue))
            : 0;
        var activeTimelineBreak = TryResolveTimelineBreak(songTime);
        var secondsUntilNextScorableNote = GetSecondsUntilNextScorableNote(songTime);
        var hasUpcomingScorableNote = activeNoteTimes.Count == 0 || !double.IsPositiveInfinity(secondsUntilNextScorableNote);

        return new BeatmapRunState
        {
            CurrentScore = currentScore,
            CurrentModifiedScore = currentModifiedScore,
            Accuracy = liveAccuracy,
            SongProgressRatio = progress,
            ScoredNotes = 0,
            MissCount = 0,
            BadCutCount = 0,
            IsPaused = isPaused,
            IsReplayMode = activeReplayMode,
            HasRecentNotes = false,
            SecondsSinceLastNote = 999,
            SongTimeSeconds = songTime,
            IsInPlannedBreak = activeTimelineBreak.IsExpanded,
            IsAfterLastNote = IsAfterLastNote(songTime),
            HasUpcomingScorableNote = hasUpcomingScorableNote,
            SecondsUntilNextScorableNote = secondsUntilNextScorableNote,
            BreakWindowStartTimeSeconds = activeTimelineBreak.StartTime,
            BreakWindowEndTimeSeconds = activeTimelineBreak.EndTime,
            HasReliableRuntimeBreakDetector = activeBreakWindows.Count > 0,
            IsFailedWithNoFail = failedNoFail,
            ActiveModifiers = activeModifiers
        };
    }

    private bool ShouldInferNoFailPenaltyFromScore(int multipliedScore, int modifiedScore)
    {
        if (!BeatLeaderModifierPolicy.HasNoFail(activeModifiers) || multipliedScore <= 0 || modifiedScore <= 0)
        {
            return false;
        }

        var expectedWithoutNoFail = ResolveBaseGameModifierMultiplier(activeModifiers, includeNoFail: false);
        var expectedWithNoFail = ResolveBaseGameModifierMultiplier(activeModifiers, includeNoFail: true);
        if (Math.Abs(expectedWithoutNoFail - expectedWithNoFail) <= 0.0001d)
        {
            return false;
        }

        var actual = Math.Max(0d, (double)modifiedScore / multipliedScore);
        var distanceToWithoutNoFail = Math.Abs(actual - expectedWithoutNoFail);
        var distanceToWithNoFail = Math.Abs(actual - expectedWithNoFail);
        return distanceToWithNoFail + 0.02d < distanceToWithoutNoFail;
    }

    private static double ResolveBaseGameModifierMultiplier(IReadOnlyList<string> modifiers, bool includeNoFail)
    {
        var multiplier = 1d;
        foreach (var modifier in modifiers.Select(BeatLeaderModifierPolicy.NormalizeModifierToken).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            multiplier += modifier switch
            {
                "NF" when includeNoFail => -0.50d,
                "SS" => -0.30d,
                "NB" => -0.10d,
                "NO" => -0.05d,
                "NA" => -0.30d,
                "DA" => 0.07d,
                "FS" => 0.08d,
                "SF" => 0.10d,
                "GN" => 0.11d,
                _ => 0d
            };
        }

        return Math.Max(0d, multiplier);
    }

    private double GetSecondsUntilNextScorableNote(double songTime)
    {
        if (activeNoteTimes.Count == 0)
        {
            return double.PositiveInfinity;
        }

        for (var i = 0; i < activeNoteTimes.Count; i++)
        {
            var noteTime = activeNoteTimes[i];
            if (noteTime <= songTime)
            {
                continue;
            }

            return Math.Max(0d, noteTime - songTime);
        }

        return double.PositiveInfinity;
    }

    private BreakTimelineState TryResolveTimelineBreak(double songTime)
    {
        if (activeBreakWindows.Count == 0)
        {
            currentActiveBreakWindowIndex = -1;
            return BreakTimelineState.Collapsed;
        }

        for (var i = 0; i < activeBreakWindows.Count; i++)
        {
            var window = activeBreakWindows[i];
            if (songTime < window.StartTime)
            {
                currentActiveBreakWindowIndex = -1;
                return BreakTimelineState.Collapsed;
            }

            if (songTime >= window.StartTime && songTime < window.EndTime)
            {
                currentActiveBreakWindowIndex = i;
                return new BreakTimelineState(
                    songTime < Math.Max(window.StartTime, window.EndTime - CollapseBeforeNextNoteSeconds),
                    window.StartTime,
                    window.EndTime);
            }
        }

        currentActiveBreakWindowIndex = -1;
        return BreakTimelineState.Collapsed;
    }

    private bool IsAfterLastNote(double songTime)
    {
        if (activeNoteTimes.Count == 0)
        {
            return false;
        }

        return songTime >= activeNoteTimes[activeNoteTimes.Count - 1];
    }

    private double GetLastPlannedNoteTime()
    {
        if (activeNoteTimes.Count == 0)
        {
            return -1d;
        }

        return activeNoteTimes[activeNoteTimes.Count - 1];
    }

    private IReadOnlyList<BreakWindow> BuildBreakWindows(IReadOnlyList<double> noteTimes)
    {
        if (noteTimes.Count == 0)
        {
            return Array.Empty<BreakWindow>();
        }

        var minBreakLength = Math.Max(0d, config.ExpandOnBreakSeconds);
        var windows = new List<BreakWindow>();
        var firstNoteTime = noteTimes[0];
        if (firstNoteTime >= minBreakLength)
        {
            windows.Add(new BreakWindow(0d, firstNoteTime));
        }

        for (var i = 0; i < noteTimes.Count - 1; i++)
        {
            var start = noteTimes[i];
            var end = noteTimes[i + 1];
            if (end - start >= minBreakLength)
            {
                windows.Add(new BreakWindow(start, end));
            }
        }

        return windows;
    }

    private void ResetRunState()
    {
        activeLeaderboard = null;
        pendingScoreData = null;
        entranceProgress = 1f;
        awaitingFirstScore = false;
        overlayRenderer?.SetEntranceProgress(1f);
        sessionActive = false;
        searchPending = false;
        pageFetchInFlight = false;
        sessionStartupInFlight = false;
        isPaused = false;
        lastOverlaySnapshotUtc = DateTimeOffset.MinValue;
        lastRuntimePageFetchUtc = DateTimeOffset.MinValue;
        activeModifiers = Array.Empty<string>();
        activeNoteTimes = Array.Empty<double>();
        activeBreakWindows = Array.Empty<BreakWindow>();
        activeSongLengthSeconds = null;
        activeBeatsPerMinute = null;
        hudSuppressedByGame = false;
        activeReplayMode = false;
        replayViewerHidesHud = null;
        levelFailedWithNoFail = false;
        runtimeBeatmapTimelineLoadAttempted = false;
        currentActiveBreakWindowIndex = -1;
        lastKnownSongTime = 0d;
        lastBreakTimelineCheckUtc = DateTimeOffset.MinValue;
        lastTimelineBreakExpanded = false;
        ClearRuntimeReferences();
        overlayRenderer?.SetWorldVisible(false);
        overlayRenderer?.SetHudSuppressed(false);
        overlayRenderer?.SetGameplayActive(false);
    }

    private OverlaySuppressionReason ResolveSuppressionReason(BeatmapSessionInfo beatmap)
    {
        if (!config.Enabled)
        {
            return OverlaySuppressionReason.ModDisabled;
        }

        if (beatmap.IsPracticeMode)
        {
            return OverlaySuppressionReason.Practice;
        }

        if (string.IsNullOrWhiteSpace(beatmap.Hash)
            || string.IsNullOrWhiteSpace(beatmap.Difficulty)
            || string.IsNullOrWhiteSpace(beatmap.Mode))
        {
            return OverlaySuppressionReason.NoLeaderboardLevel;
        }

        if (HasNoTextsAndHuds(activeModifiers))
        {
            return OverlaySuppressionReason.NoTextsAndHuds;
        }

        if (replayViewerHidesHud ?? beatmap.HudSuppressedByGame)
        {
            return OverlaySuppressionReason.NoTextsAndHuds;
        }

        if (BeatLeaderModifierPolicy.IsZenMode(activeModifiers))
        {
            return OverlaySuppressionReason.ZenMode;
        }

        return OverlaySuppressionReason.None;
    }

    private static bool HasNoTextsAndHuds(IReadOnlyList<string>? modifiers)
    {
        return modifiers != null
            && modifiers.Any(mod =>
                string.Equals(mod, "NTH", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mod, "NOHUD", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mod, "NoTextsAndHUDs", StringComparison.OrdinalIgnoreCase));
    }

    private void SuppressOverlaySession(OverlaySuppressionReason reason)
    {
        sessionCancellation?.Cancel();
        sessionCancellation?.Dispose();
        sessionCancellation = null;
        sessionManager.End();
        sessionActive = false;
        searchPending = false;
        pageFetchInFlight = false;
        sessionStartupInFlight = false;
        lastDetectedBeatmap = null;
        lastRuntimePageFetchUtc = DateTimeOffset.MinValue;
        hudSuppressedByGame = false;
        overlayRenderer?.SetWorldVisible(false);
        overlayRenderer?.SetGameplayActive(false);
        overlayRenderer?.SetHudSuppressed(false);
        SetRendererViewModel(OverlayViewModel.Hidden());
        if (reason == OverlaySuppressionReason.ZenMode)
        {
            if (config.DebugLogging)
                logger.Info("runtime_zen_mode_suppressed", "Zen Mode is enabled; BeatRelay session will not load.");
        }

        if (config.DebugLogging)
            logger.Info("runtime_session_skipped", $"Overlay disabled for this session. reason={reason}");
    }

    private static bool IsReplaySession(BeatmapSessionInfo beatmap)
    {
        if (beatmap.IsReplayMode)
        {
            return true;
        }

        return beatmap.ReplayScoreId.GetValueOrDefault() > 0;
    }

    private static bool IsTimelineBreakExpanded(BeatmapRunState runState)
    {
        if (runState == null)
        {
            return false;
        }

        return runState.IsInPlannedBreak;
    }

    private void EnsureRuntimeTimelineLoaded(object scoreController)
    {
        runtimeBeatmapTimelineLoadAttempted = true;

        var beatmapData = ResolveRuntimeBeatmapData(scoreController);
        if (beatmapData == null)
        {
            if (config.DebugLogging)
                logger.Info("runtime_note_timing_runtime_lookup_failed", "source=beatmap_data; reason=not_found");
            return;
        }

        if (beatmapData is IReadonlyBeatmapData playable && IsScoreSaberMode())
        {
            // The entrance can read the notes before the server responds.
            if (activeLeaderboard == null) pendingScoreData = playable;
            else ApplyRuntimeMaxScore(playable);
        }

        var runtimeNoteTimes = NormalizeNoteTimes(
            ExtractRuntimeScorableNoteTimes(beatmapData),
            activeSongLengthSeconds,
            activeBeatsPerMinute);
        if (runtimeNoteTimes.Count == 0)
        {
            if (config.DebugLogging)
                logger.Info("runtime_note_timing_runtime_lookup_failed", "source=beatmap_data; reason=no_scorable_notes");
            return;
        }

        activeNoteTimes = runtimeNoteTimes;
        activeBreakWindows = BuildBreakWindows(activeNoteTimes);
        currentActiveBreakWindowIndex = -1;
        if (config.DebugLogging)
            logger.Info(
                "runtime_note_timing_loaded",
                $"source=beatmap_data; activeNoteTimes={activeNoteTimes.Count}; lastNoteTime={activeNoteTimes[activeNoteTimes.Count - 1]:0.000}; breakWindows={activeBreakWindows.Count}; minBreakSeconds={Math.Max(0d, config.ExpandOnBreakSeconds):0.###}");
    }

    private void ApplyRuntimeMaxScore(IReadonlyBeatmapData playable)
    {
        // Some real ScoreSaber boards (including the bundled Beat Saber map)
        // report maxScore=0. Use the loaded scoring elements once per run.
        if (activeLeaderboard is not { ReportedMaxScore: null, SourceName: "ScoreSaber" } board) return;
        try
        {
            board.ApplyMaxScore(ScoreModel.ComputeMaxMultipliedScoreForBeatmap(playable));
        }
        catch (Exception error)
        {
            logger.Warn("runtime_max_score_unavailable", error.Message);
        }
    }

    private object? ResolveRuntimeBeatmapData(object scoreController)
    {
        var possible = new[]
        {
            ReadMember(scoreController, "_transformedBeatmapData", "transformedBeatmapData"),
            ReadMember(scoreController, "_beatmapData", "beatmapData"),
            ReadMember(ReadMember(scoreController, "_beatmapObjectManager"), "_beatmapData", "beatmapData", "_transformedBeatmapData", "transformedBeatmapData"),
            ReadMember(ReadMember(scoreController, "_gameplayCoreSceneSetupData"), "_transformedBeatmapData", "transformedBeatmapData", "_beatmapData", "beatmapData")
        };

        var directHit = possible.FirstOrDefault(item => item != null && ReadMember(item, "allBeatmapDataItems", "_allBeatmapDataItems") != null);
        if (directHit != null)
        {
            return directHit;
        }

        var setupData = ReadMember(scoreController, "_gameplayCoreSceneSetupData");
        return FindBeatmapDataObject(
            scoreController,
            ReadMember(scoreController, "_beatmapObjectManager"),
            setupData,
            ReadMember(setupData, "_transformedBeatmapData", "transformedBeatmapData"),
            ReadMember(setupData, "_beatmapData", "beatmapData"));
    }

    private static object? FindBeatmapDataObject(params object?[] roots)
    {
        foreach (var root in roots)
        {
            var found = FindBeatmapDataObject(root, new HashSet<object>(), depth: 0);
            if (found != null)
            {
                return found;
            }
        }

        return null;
    }

    private static object? FindBeatmapDataObject(object? source, ISet<object> visited, int depth)
    {
        if (source == null || depth > 6)
        {
            return null;
        }

        var sourceType = source.GetType();
        if (source is string || sourceType.IsPrimitive || !visited.Add(source))
        {
            return null;
        }

        if (ReadMember(source, "allBeatmapDataItems", "_allBeatmapDataItems") != null)
        {
            return source;
        }

        if (source is IEnumerable enumerable)
        {
            var inspected = 0;
            foreach (var item in enumerable)
            {
                var found = FindBeatmapDataObject(item, visited, depth + 1);
                if (found != null)
                {
                    return found;
                }

                inspected++;
                if (inspected >= 3000)
                {
                    break;
                }
            }

            return null;
        }

        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var property in sourceType.GetProperties(Flags))
        {
            if (property.GetIndexParameters().Length != 0 || !ShouldInspectBeatmapMember(property.Name))
            {
                continue;
            }

            try
            {
                var found = FindBeatmapDataObject(property.GetValue(source), visited, depth + 1);
                if (found != null)
                {
                    return found;
                }
            }
            catch
            {
            }
        }

        foreach (var field in sourceType.GetFields(Flags))
        {
            if (!ShouldInspectBeatmapMember(field.Name))
            {
                continue;
            }

            try
            {
                var found = FindBeatmapDataObject(field.GetValue(source), visited, depth + 1);
                if (found != null)
                {
                    return found;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static bool ShouldInspectBeatmapMember(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var lower = name.ToLowerInvariant();
        return lower.Contains("beatmap")
            || lower.Contains("note")
            || lower.Contains("object")
            || lower.Contains("item")
            || lower.Contains("data")
            || lower.Contains("transformed")
            || lower.Contains("setup");
    }

    private static IReadOnlyList<double> ExtractRuntimeScorableNoteTimes(object beatmapData)
    {
        var allItems = ReadMember(beatmapData, "allBeatmapDataItems", "_allBeatmapDataItems") as IEnumerable;
        if (allItems == null)
        {
            var recursiveResults = new List<double>();
            CollectRuntimeNoteTimes(beatmapData, recursiveResults, new HashSet<object>(), depth: 0);
            return recursiveResults
                .Where(time => time >= 0)
                .Distinct()
                .OrderBy(time => time)
                .ToList();
        }

        var results = new List<double>();
        foreach (var item in allItems)
        {
            if (item == null || !IsScorableNoteData(item))
            {
                continue;
            }

            var time = ReadFloat(item, "time", "_time", "beat", "_beat");
            if (time.HasValue && time.Value >= 0)
            {
                results.Add(time.Value);
            }
        }

        return results
            .Distinct()
            .OrderBy(time => time)
            .ToList();
    }

    private static void CollectRuntimeNoteTimes(object? source, ICollection<double> results, ISet<object> visited, int depth)
    {
        if (source == null || depth > 5 || results.Count > 25000)
        {
            return;
        }

        var sourceType = source.GetType();
        if (source is string || sourceType.IsPrimitive || !visited.Add(source))
        {
            return;
        }

        if (IsScorableNoteData(source))
        {
            var noteTime = ReadFloat(source, "time", "_time", "beat", "_beat");
            if (noteTime.HasValue && noteTime.Value >= 0)
            {
                results.Add(noteTime.Value);
            }

            return;
        }

        if (source is IEnumerable enumerable)
        {
            var inspected = 0;
            foreach (var item in enumerable)
            {
                CollectRuntimeNoteTimes(item, results, visited, depth + 1);
                inspected++;
                if (inspected >= 3000)
                {
                    break;
                }
            }

            return;
        }

        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var property in sourceType.GetProperties(Flags))
        {
            if (property.GetIndexParameters().Length != 0 || !ShouldInspectBeatmapMember(property.Name))
            {
                continue;
            }

            try
            {
                CollectRuntimeNoteTimes(property.GetValue(source), results, visited, depth + 1);
            }
            catch
            {
            }
        }

        foreach (var field in sourceType.GetFields(Flags))
        {
            if (!ShouldInspectBeatmapMember(field.Name))
            {
                continue;
            }

            try
            {
                CollectRuntimeNoteTimes(field.GetValue(source), results, visited, depth + 1);
            }
            catch
            {
            }
        }
    }

    private static bool IsScorableNoteData(object item)
    {
        var typeName = item.GetType().Name;
        var lowerTypeName = typeName.ToLowerInvariant();
        if (!lowerTypeName.Contains("note"))
        {
            return false;
        }

        if (lowerTypeName.Contains("bomb"))
        {
            return false;
        }

        if (lowerTypeName.Contains("obstacle") || lowerTypeName.Contains("wall"))
        {
            return false;
        }

        var colorType = ReadInt(item, "colorType", "_colorType", "type", "_type");
        if (colorType.HasValue && colorType.Value >= 0 && colorType.Value <= 1)
        {
            return true;
        }

        var cutDirection = ReadInt(item, "cutDirection", "_cutDirection");
        if (cutDirection.HasValue)
        {
            return true;
        }

        var lineIndex = ReadInt(item, "lineIndex", "_lineIndex", "line", "_line", "x", "_x");
        var lineLayer = ReadInt(item, "lineLayer", "_lineLayer", "y", "_y");
        if (lineIndex.HasValue && lineLayer.HasValue)
        {
            return true;
        }

        if (colorType.HasValue && (colorType.Value < 0 || colorType.Value > 1))
        {
            return false;
        }

        var scoringType = ReadInt(item, "scoringType", "_scoringType", "gameplayType", "_gameplayType");
        if (scoringType.HasValue && scoringType.Value != 0)
        {
            return false;
        }

        return true;
    }

    private static IReadOnlyList<double> NormalizeNoteTimes(IReadOnlyList<double> noteTimes, double? songLengthSeconds, double? beatsPerMinute)
    {
        var cleaned = (noteTimes ?? Array.Empty<double>())
            .Where(time => time >= 0)
            .Distinct()
            .OrderBy(time => time)
            .ToList();
        if (cleaned.Count == 0)
        {
            return cleaned;
        }

        if (!songLengthSeconds.HasValue || songLengthSeconds.Value <= 0 || !beatsPerMinute.HasValue || beatsPerMinute.Value <= 0)
        {
            return cleaned;
        }

        var lastTime = cleaned[cleaned.Count - 1];
        if (lastTime <= songLengthSeconds.Value * 1.15d)
        {
            return cleaned;
        }

        var secondsPerBeat = 60d / beatsPerMinute.Value;
        return cleaned
            .Select(time => time * secondsPerBeat)
            .Where(time => time >= 0)
            .OrderBy(time => time)
            .ToList();
    }

    private void EndActiveSession(string reason)
    {
        if (sessionCancellation != null)
        {
            sessionCancellation.Cancel();
            sessionCancellation.Dispose();
            sessionCancellation = null;
        }

        sessionManager.End();
        ResetRunState();
        SetRendererViewModel(OverlayViewModel.Hidden());
        if (config.DebugLogging)
            logger.Info("runtime_session_exit", $"Overlay session ended ({reason}).");
    }

    // ScoreSaber can copy the recorded player's HUD preference into the
    // transition data. Only BeatRelay uses the local preference during playback.
    private static bool? ReadViewerHudPreference()
    {
        var model = UnityEngine.Object.FindFirstObjectByType<PlayerDataModel>();
        return model == null ? null : model.playerData?.playerSpecificSettings?.noTextsAndHuds;
    }

    private void RefreshHudSuppression(object? scoreController)
    {
        if (scoreController != null)
        {
            EnsureRuntimeReferences(scoreController);
        }

        var suppressed = HasNoTextsAndHuds(activeModifiers)
            || IsNoTextsAndHudsSettingEnabled(cachedGameplayModifiers)
            || (replayViewerHidesHud ?? IsNoTextsAndHudsSettingEnabled(cachedPlayerSpecificSettings));

        if (hudSuppressedByGame == suppressed)
        {
            return;
        }

        hudSuppressedByGame = suppressed;
        overlayRenderer?.SetHudSuppressed(hudSuppressedByGame);
    }

    private void EnsureRuntimeReferences(object scoreController)
    {
        if (ReferenceEquals(cachedRuntimeScoreController, scoreController))
        {
            return;
        }

        cachedRuntimeScoreController = scoreController;
        cachedAudioTimeSyncController = ReadMember(scoreController, "_audioTimeSyncController", "audioTimeSyncController");
        cachedGameplayCoreSceneSetupData = ReadMember(scoreController, "_gameplayCoreSceneSetupData", "gameplayCoreSceneSetupData");
        cachedLevelScenesTransitionSetupData = ReadMember(cachedGameplayCoreSceneSetupData, "_levelScenesTransitionSetupData", "levelScenesTransitionSetupData");
        cachedStandardGameplaySceneSetupData = ReadMember(cachedLevelScenesTransitionSetupData, "_standardGameplaySceneSetupData", "standardGameplaySceneSetupData");
        cachedGameplayModifiers =
            ReadMember(scoreController, "_gameplayModifiers", "gameplayModifiers")
            ?? ReadMember(cachedGameplayCoreSceneSetupData, "_gameplayModifiers", "gameplayModifiers")
            ?? ReadMember(cachedLevelScenesTransitionSetupData, "_gameplayModifiers", "gameplayModifiers")
            ?? ReadMember(cachedStandardGameplaySceneSetupData, "_gameplayModifiers", "gameplayModifiers");
        cachedPlayerSpecificSettings =
            ReadMember(scoreController, "_playerSpecificSettings", "playerSpecificSettings")
            ?? ReadMember(cachedGameplayCoreSceneSetupData, "_playerSpecificSettings", "playerSpecificSettings")
            ?? ReadMember(cachedLevelScenesTransitionSetupData, "_playerSpecificSettings", "playerSpecificSettings")
            ?? ReadMember(cachedStandardGameplaySceneSetupData, "_playerSpecificSettings", "playerSpecificSettings");
    }

    private void ClearRuntimeReferences()
    {
        runtimeReplayContextChecksRemaining = 10;
        cachedRuntimeScoreController = null;
        cachedAudioTimeSyncController = null;
        cachedGameplayCoreSceneSetupData = null;
        cachedLevelScenesTransitionSetupData = null;
        cachedStandardGameplaySceneSetupData = null;
        cachedGameplayModifiers = null;
        cachedPlayerSpecificSettings = null;
    }

    internal static bool IsHudSuppressedByRuntimeSettings(object? scoreController)
    {
        if (scoreController == null)
        {
            return false;
        }

        var gameplayCoreSceneSetupData = ReadMember(scoreController, "_gameplayCoreSceneSetupData", "gameplayCoreSceneSetupData");
        var levelScenesTransitionSetupData = ReadMember(gameplayCoreSceneSetupData, "_levelScenesTransitionSetupData", "levelScenesTransitionSetupData");
        var standardGameplaySceneSetupData = ReadMember(levelScenesTransitionSetupData, "_standardGameplaySceneSetupData", "standardGameplaySceneSetupData");
        var gameplayModifiers =
            ReadMember(scoreController, "_gameplayModifiers", "gameplayModifiers")
            ?? ReadMember(gameplayCoreSceneSetupData, "_gameplayModifiers", "gameplayModifiers")
            ?? ReadMember(levelScenesTransitionSetupData, "_gameplayModifiers", "gameplayModifiers")
            ?? ReadMember(standardGameplaySceneSetupData, "_gameplayModifiers", "gameplayModifiers");

        if (IsNoTextsAndHudsSettingEnabled(gameplayModifiers))
        {
            return true;
        }

        var playerSpecificSettings =
            ReadMember(scoreController, "_playerSpecificSettings", "playerSpecificSettings")
            ?? ReadMember(gameplayCoreSceneSetupData, "_playerSpecificSettings", "playerSpecificSettings")
            ?? ReadMember(levelScenesTransitionSetupData, "_playerSpecificSettings", "playerSpecificSettings")
            ?? ReadMember(standardGameplaySceneSetupData, "_playerSpecificSettings", "playerSpecificSettings");

        return IsNoTextsAndHudsSettingEnabled(playerSpecificSettings);
    }

    private static bool IsNoTextsAndHudsSettingEnabled(object? value)
    {
        return ReadBool(
            value,
            "noTextsAndHuds",
            "_noTextsAndHuds",
            "noTextsAndHUDs",
            "_noTextsAndHUDs",
            "hideTextsAndHuds",
            "_hideTextsAndHuds",
            "hideTextsAndHUDs",
            "_hideTextsAndHUDs",
            "hideTextAndHuds",
            "_hideTextAndHuds",
            "hideTextAndHUDs",
            "_hideTextAndHUDs") == true;
    }

    private void OnActiveSceneChanged(Scene from, Scene to)
    {
        EnsureOverlayInitialized();
        if (!IsLikelyMenuScene(to.name))
        {
            SetCustomizationPreviewVisible(false);
        }

        if (IsLikelyMenuScene(to.name))
        {
            lastDetectedBeatmap = null;
            if (sessionStartupInFlight)
            {
                EndActiveSession("menu");
                return;
            }
        }

        if (!sessionActive && !isPaused)
        {
            return;
        }

        if (IsLikelyGameplayScene(to.name))
        {
            return;
        }

        EndActiveSession("scene:" + (string.IsNullOrWhiteSpace(to.name) ? "(unknown)" : to.name));
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        EnsureOverlayInitialized();
        if (!IsLikelyGameplayScene(scene.name) && !customizationPreviewActive)
        {
            overlayRenderer?.SetWorldVisible(false);
            overlayRenderer?.SetGameplayActive(false);
            overlayRenderer?.SetCustomizationPreviewActive(false);
        }

        if (IsLikelyGameplayScene(scene.name) && (SessionStartingOrActive || isPaused))
        {
            overlayRenderer?.Configure(config);
            overlayRenderer?.SetGameplayActive(true);
            overlayRenderer?.SetHudSuppressed(hudSuppressedByGame);
            overlayRenderer?.SetWorldVisible(config.Enabled && !hudSuppressedByGame);
            if (config.DebugLogging)
                logger.Info("runtime_overlay_respawn_checked", $"Gameplay scene loaded; refreshed overlay renderer for {scene.name}.");
        }
    }

    private void SetRendererViewModel(OverlayViewModel? viewModel, bool immediate = false)
    {
        lastRendererViewModel = viewModel ?? OverlayViewModel.Hidden();
        EnsureOverlayInitialized();
        overlayRenderer?.SetViewModel(lastRendererViewModel, immediate);
    }

    private void EnsureOverlayInitialized()
    {
        var recreated = false;
        var recreateReason = string.Empty;

        if (overlayRenderer == null)
        {
            overlayRenderer = InGameOverlayRenderer.Create(config, logger);
            recreated = true;
            recreateReason = "missing_renderer";
        }
        else
        {
            try
            {
                if (overlayRenderer.gameObject == null)
                {
                    overlayRenderer = InGameOverlayRenderer.Create(config, logger);
                    recreated = true;
                    recreateReason = "missing_game_object";
                }
            }
            catch (MissingReferenceException)
            {
                overlayRenderer = InGameOverlayRenderer.Create(config, logger);
                recreated = true;
                recreateReason = "destroyed_renderer";
            }
        }

        if (overlayRenderer == null)
        {
            return;
        }

        var sceneName = SceneManager.GetActiveScene().name;
        var gameplayScene = IsLikelyGameplayScene(sceneName);
        var menuScene = IsLikelyMenuScene(sceneName);

        if (recreated)
        {
            overlayRenderer.Configure(config);
            overlayRenderer.SetCustomizationPreviewActive(customizationPreviewActive && menuScene);
            overlayRenderer.SetHudSuppressed(hudSuppressedByGame);
            overlayRenderer.SetEntranceProgress(entranceProgress);
            overlayRenderer.SetViewModel(lastRendererViewModel);
            overlayRenderer.SetGameplayActive((gameplayScene && (SessionStartingOrActive || isPaused)) || (menuScene && customizationPreviewActive));
            overlayRenderer.SetWorldVisible(ResolveCurrentWorldVisibility(gameplayScene, menuScene));
            logger.Warn("runtime_overlay_renderer_recreated", $"reason={recreateReason}; scene={sceneName}; sessionActive={sessionActive}; previewActive={customizationPreviewActive}");
        }

        if (!overlayRenderer.gameObject.activeSelf && SessionStartingOrActive)
        {
            overlayRenderer.SetGameplayActive(gameplayScene);
            overlayRenderer.SetWorldVisible(ResolveCurrentWorldVisibility(gameplayScene, menuScene));
        }
    }

    private bool ResolveCurrentWorldVisibility(bool gameplayScene, bool menuScene)
    {
        if (customizationPreviewActive && menuScene)
        {
            return !customizationPreviewWorldSuppressed;
        }

        return gameplayScene && config.Enabled && !hudSuppressedByGame && (SessionStartingOrActive || isPaused);
    }

    private static BeatmapSessionInfo CloneBeatmapSessionInfo(BeatmapSessionInfo source)
    {
        return new BeatmapSessionInfo
        {
            Hash = source.Hash,
            Difficulty = source.Difficulty,
            Mode = source.Mode,
            SongName = source.SongName,
            MapperName = source.MapperName,
            ActiveModifiers = source.ActiveModifiers.ToList(),
            NoteTimes = source.NoteTimes.ToList(),
            RuntimeBeatmapData = source.RuntimeBeatmapData,
            SongLengthSeconds = source.SongLengthSeconds,
            BeatsPerMinute = source.BeatsPerMinute,
            IsReplayMode = source.IsReplayMode,
            IsPracticeMode = source.IsPracticeMode,
            HudSuppressedByGame = source.HudSuppressedByGame,
            ReplayScoreId = source.ReplayScoreId
        };
    }

    private static bool IsLikelyGameplayScene(string sceneName)
    {
        if (string.IsNullOrWhiteSpace(sceneName))
        {
            return false;
        }

        var name = sceneName.Trim();
        return name.IndexOf("GameCore", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Gameplay", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool IsLikelyMenuScene(string sceneName)
    {
        return !string.IsNullOrWhiteSpace(sceneName)
            && sceneName.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static IReadOnlyList<string> ParseActiveModifiers(IReadOnlyList<string>? source)
    {
        if (source == null || source.Count == 0)
        {
            return Array.Empty<string>();
        }

        var values = source
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(BeatLeaderModifierPolicy.NormalizeModifierToken)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return values.Count == 0 ? Array.Empty<string>() : values;
    }

    private static string FormatViewModel(OverlayViewModel viewModel)
    {
        return $"mode={viewModel.Mode}; rank={ValueOrEmpty(viewModel.RankText)}; message={ValueOrEmpty(viewModel.MessageText)}; map={ValueOrEmpty(viewModel.MapContextText)}; rows={viewModel.Rows.Count}";
    }

    private static string ValueOrEmpty(string value)
    {
        return string.IsNullOrWhiteSpace(value) ? "(empty)" : value;
    }

    private static int? ReadInt(object? target, params string[] names)
    {
        var value = ReadMember(target, names);
        if (value == null)
        {
            return null;
        }

        return Convert.ToInt32(value);
    }

    private static float? ReadFloat(object? target, params string[] names)
    {
        var value = ReadMember(target, names);
        if (value == null)
        {
            return null;
        }

        return Convert.ToSingle(value);
    }

    private static bool? ReadBool(object? target, params string[] names)
    {
        var value = ReadMember(target, names);
        if (value == null)
        {
            return null;
        }

        return Convert.ToBoolean(value);
    }

    private static object? ReadMember(object? target, params string[] names)
    {
        if (target == null)
        {
            return null;
        }

        var type = target.GetType();
        foreach (var name in names)
        {
            var reader = MemberReaders.GetOrAdd(
                new MemberLookupKey(type, name),
                static key => CreateMemberReader(key.Type, key.Name));
            if (!ReferenceEquals(reader, MissingMemberReader))
            {
                return reader(target);
            }
        }

        return null;
    }

    private static Func<object, object?> CreateMemberReader(Type type, string name)
    {
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var property = type.GetProperty(name, Flags);
        if (property != null)
        {
            return target => property.GetValue(target);
        }

        var field = type.GetField(name, Flags);
        if (field != null)
        {
            return target => field.GetValue(target);
        }

        return MissingMemberReader;
    }

    private static double ElapsedMilliseconds(long startedTimestamp)
    {
        return (System.Diagnostics.Stopwatch.GetTimestamp() - startedTimestamp)
            * 1000d
            / System.Diagnostics.Stopwatch.Frequency;
    }

    private static string? ReadStringDeep(object? target, int maxDepth, ISet<object> visited, params string[] names)
    {
        if (target == null || maxDepth < 0)
        {
            return null;
        }

        var targetType = target.GetType();
        if (target is string text)
        {
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        if (targetType.IsPrimitive || !visited.Add(target))
        {
            return null;
        }

        foreach (var name in names)
        {
            var value = ReadMember(target, name);
            var valueText = value?.ToString();
            if (!string.IsNullOrWhiteSpace(valueText))
            {
                return valueText!.Trim();
            }
        }

        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var property in targetType.GetProperties(Flags))
        {
            if (property.GetIndexParameters().Length != 0 || !ShouldInspectIdentityMember(property.Name))
            {
                continue;
            }

            try
            {
                var result = ReadStringDeep(property.GetValue(target), maxDepth - 1, visited, names);
                if (!string.IsNullOrWhiteSpace(result))
                {
                    return result;
                }
            }
            catch
            {
            }
        }

        foreach (var field in targetType.GetFields(Flags))
        {
            if (!ShouldInspectIdentityMember(field.Name))
            {
                continue;
            }

            try
            {
                var result = ReadStringDeep(field.GetValue(target), maxDepth - 1, visited, names);
                if (!string.IsNullOrWhiteSpace(result))
                {
                    return result;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static bool ShouldInspectIdentityMember(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var lower = name.ToLowerInvariant();
        return lower.Contains("user")
            || lower.Contains("player")
            || lower.Contains("platform")
            || lower.Contains("id")
            || lower.Contains("profile");
    }

    private readonly struct MemberLookupKey : IEquatable<MemberLookupKey>
    {
        public MemberLookupKey(Type type, string name)
        {
            Type = type;
            Name = name;
        }

        public Type Type { get; }

        public string Name { get; }

        public bool Equals(MemberLookupKey other)
        {
            return ReferenceEquals(Type, other.Type)
                && string.Equals(Name, other.Name, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj)
        {
            return obj is MemberLookupKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return ((Type.GetHashCode() * 397) ^ StringComparer.Ordinal.GetHashCode(Name));
            }
        }
    }

    private readonly struct BreakWindow
    {
        public BreakWindow(double startTime, double endTime)
        {
            StartTime = startTime;
            EndTime = endTime;
        }

        public double StartTime { get; }

        public double EndTime { get; }
    }

    private readonly struct BreakTimelineState
    {
        public BreakTimelineState(bool isExpanded, double startTime, double endTime)
        {
            IsExpanded = isExpanded;
            StartTime = startTime;
            EndTime = endTime;
        }

        public static BreakTimelineState Collapsed { get; } = new(false, 0d, 0d);

        public bool IsExpanded { get; }

        public double StartTime { get; }

        public double EndTime { get; }
    }

    private enum OverlaySuppressionReason
    {
        None,
        ModDisabled,
        Replay,
        Practice,
        NoTextsAndHuds,
        ZenMode,
        NoLeaderboardLevel
    }
}
#endif
