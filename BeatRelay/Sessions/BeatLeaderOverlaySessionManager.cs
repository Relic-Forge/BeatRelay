using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BeatRelay.BeatLeader;
using BeatRelay.BeatSaber;
using BeatRelay.Diagnostics;
using BeatRelay.Ranking;
using BeatRelay.ScoreSaber;
using BeatRelay.UI;

namespace BeatRelay.Sessions;

public sealed class BeatLeaderOverlaySessionManager
{
    private const int DefaultPageSize = 10;
    internal const int ScoreSaberPageSize = 100;
    private int SessionPageSize => apiClient.SourceName == "ScoreSaber" ? ScoreSaberPageSize : DefaultPageSize;
    private const int BeatLeaderScanPageSize = 100;

    private readonly IBeatLeaderApiClient apiClient;
    private readonly OverlayStateMachine stateMachine;
    private readonly IOverlayLogger logger;
    private readonly bool verbose;
    private readonly object pageFetchSync = new();
    private readonly HashSet<string> pagesInFlight = new();
    private readonly HashSet<int> scannedRankPages = new();
    private readonly Dictionary<string, DateTimeOffset> failedPageRetryAfterUtc = new();

    // All runtime callers enter on Unity's context. Preserve it across I/O so
    // cache commits and gameplay reads are serialized on that same thread.
    private long sessionGeneration;
    private LeaderboardSessionCache? cache;
    private LeaderboardSessionCache? retainedCache;
    private string activeCacheKey = string.Empty;
    private string retainedCacheKey = string.Empty;
    private double normalNegativeMultiplier = 1d;
    private bool failedNoFailRatingsApplied;

    private readonly PpCurveCache? curves;
    private readonly Func<int>? selectedRealm;

    public IBeatLeaderApiClient ApiClient => apiClient;

    public BeatLeaderOverlaySessionManager(
        IBeatLeaderApiClient apiClient,
        OverlayStateMachine stateMachine,
        IOverlayLogger logger,
        PpCurveCache? curves = null,
        Func<int>? selectedRealm = null)
    {
        this.curves = curves;
        this.selectedRealm = selectedRealm;
        this.apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        this.stateMachine = stateMachine ?? throw new ArgumentNullException(nameof(stateMachine));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        verbose = ConfigurableOverlayLogger.IsVerbose(logger);
    }

    public async Task<OverlaySessionStartResult> StartAsync(
        BeatmapSessionInfo beatmap,
        string? playerId,
        CancellationToken cancellationToken)
    {
        if (beatmap == null)
        {
            throw new ArgumentNullException(nameof(beatmap));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var nextCacheKey = BuildSessionCacheKey(beatmap, apiClient.SourceName)
            + (apiClient.SourceName == "ScoreSaber" ? ":" + selectedRealm?.Invoke() : "")
            + ":" + string.Join(",", beatmap.ActiveModifiers.OrderBy(m => m));
        End();
        var generation = sessionGeneration;
        failedNoFailRatingsApplied = false;
        var reusableCache = retainedCache != null
            && string.Equals(retainedCacheKey, nextCacheKey, StringComparison.OrdinalIgnoreCase)
            ? retainedCache
            : null;

        if (reusableCache == null)
        {
            retainedCache = null;
            retainedCacheKey = string.Empty;
        }

        LeaderboardScoresResponse? firstPageValue = null;
        LeaderboardSessionCache sessionCache;
        if (reusableCache != null)
        {
            sessionCache = reusableCache;
            if (verbose)
                logger.Info("session_cache_reused", $"Reused cached {apiClient.SourceName} leaderboard data for {beatmap.Hash}/{beatmap.Difficulty}/{beatmap.Mode}.");
        }
        else
        {
            var firstPage = await apiClient.GetLeaderboardScoresAsync(
                beatmap.Hash,
                beatmap.Difficulty,
                beatmap.Mode,
                page: 1,
                count: SessionPageSize,
                cancellationToken).ConfigureAwait(true);

            EnsureCurrentSession(generation, cancellationToken);
            if (!firstPage.IsSuccess || firstPage.Value == null)
            {
                logger.Warn("session_start_failed", firstPage.ErrorMessage ?? $"{apiClient.SourceName} leaderboard unavailable.");
                return OverlaySessionStartResult.NotStarted($"{apiClient.SourceName} leaderboard unavailable for this map");
            }

            firstPageValue = firstPage.Value;

            sessionCache = new LeaderboardSessionCache(beatmap.Hash, beatmap.Difficulty, beatmap.Mode);
            try
            {
                sessionCache.ApplyPage(firstPageValue);
            }
            catch (ArgumentException ex)
            {
                logger.Warn("session_cache_rejected", ex.Message);
                return OverlaySessionStartResult.NotStarted($"{apiClient.SourceName} response was missing required leaderboard data");
            }
        }

        cache = sessionCache;
        activeCacheKey = nextCacheKey;
        retainedCache = null;
        retainedCacheKey = string.Empty;
        if (reusableCache == null && !sessionCache.Ranked && !IsScoreSaberCache(sessionCache))
        {
            await TryLoadUnrankedBottomPageAsync(sessionCache, cancellationToken).ConfigureAwait(true);
        }

        EnsureCurrentSession(generation, cancellationToken);
        Task<PpCurve?>? RequestCurve() => curves != null && sessionCache.SupportsPp
            ? curves.GetAsync(sessionCache.LeaderboardId, sessionCache.RealmId,
                string.Join(",", BeatLeaderModifierPolicy.GetDisplayModifiers(beatmap.ActiveModifiers, false).OrderBy(m => m)),
                cancellationToken)
            : null;
        var curveTask = RequestCurve();
        if (!IsScoreSaberCache(sessionCache))
            await TryLoadDifficultyRatingsAsync(beatmap, sessionCache, cancellationToken).ConfigureAwait(true);
        EnsureCurrentSession(generation, cancellationToken);
        if (firstPageValue != null && !IsScoreSaberCache(sessionCache))
        {
            TryApplyLeaderboardContainerScoreModifiers(firstPageValue.Container, beatmap.ActiveModifiers, sessionCache, includeNoFailPenalty: false);
            if (firstPageValue.Container != null && firstPageValue.Container.TryResolveScoreModifierMultipliers(
                new[] { "NF" }, out _, out var nfMultiplier))
                sessionCache.BeatLeaderNoFailPenalty = 1d - nfMultiplier;
        }
        normalNegativeMultiplier = sessionCache.NegativeScoreModifierMultiplier;
        TryApplyScoreSaberScoreModifiers(sessionCache, beatmap.ActiveModifiers, includeNoFailPenalty: false);

        var resolvedPlayerId = beatmap.IsReplayMode || string.IsNullOrWhiteSpace(playerId) ? null : playerId!.Trim();
        if (!string.IsNullOrWhiteSpace(resolvedPlayerId) &&
            !(IsScoreSaberCache(sessionCache) && sessionCache.ScoresByRank.Values.Any(row =>
                string.Equals(row.PlayerId, resolvedPlayerId, StringComparison.OrdinalIgnoreCase))))
        {
            await TryLoadPlayerBestPageAsync(beatmap, resolvedPlayerId!, cancellationToken).ConfigureAwait(true);
        }

        EnsureCurrentSession(generation, cancellationToken);
        curveTask ??= RequestCurve();
        if (curveTask != null)
        {
            var curve = await curveTask.ConfigureAwait(true);
            EnsureCurrentSession(generation, cancellationToken);
            sessionCache.Curve = curve;
            if (curve == null)
            {
                logger.Warn("curve_unavailable", $"No PP curve for {sessionCache.SourceName} {sessionCache.LeaderboardId}.");
                if (sessionCache.RankByPp)
                    return OverlaySessionStartResult.NotStarted("BeatLeader PP unavailable for this map");
            }
        }
        if (beatmap.IsReplayMode)
        {
            stateMachine.StartReplaySession(sessionCache);
        }
        else
        {
            stateMachine.StartSession(sessionCache, resolvedPlayerId);
        }
        if (verbose)
            logger.Info("session_started", $"Started {sessionCache.SourceName} {beatmap.Hash}/{beatmap.Difficulty}/{beatmap.Mode}; pages={sessionCache.FetchedPages.Count}.");
        return OverlaySessionStartResult.Started(sessionCache);
    }

    public OverlayUpdateResult Update(BeatmapRunState runState, bool fetchOnly = false)
    {
        ApplyRuntimeDifficultyRatings(runState);
        var update = stateMachine.Update(runState, fetchOnly);
        if (!update.ForcePageRefresh
            && TryResolveBackgroundScanPage(runState, update.Projection, out var scanPage, out var broadScan))
        {
            return update.WithPageFetch(
                scanPage,
                fetchPageSize: broadScan ? BeatLeaderScanPageSize : (cache?.ItemsPerPage ?? SessionPageSize),
                mergeFetchedPageAsScan: broadScan);
        }

        return update;
    }

    public async Task<bool> TryFetchSuggestedPageAsync(OverlayUpdateResult updateResult, CancellationToken cancellationToken)
    {
        if (updateResult == null)
        {
            throw new ArgumentNullException(nameof(updateResult));
        }

        if (cache == null || updateResult.PageToFetch == null)
        {
            return false;
        }

        return await TryFetchPageAsync(
            updateResult.PageToFetch.Value,
            cancellationToken,
            updateResult.ForcePageRefresh,
            updateResult.FetchPageSize ?? cache.ItemsPerPage,
            updateResult.MergeFetchedPageAsScan).ConfigureAwait(true);
    }

    public void End()
    {
        Interlocked.Increment(ref sessionGeneration);
        if (cache != null)
        {
            if (failedNoFailRatingsApplied && !IsScoreSaberCache(cache))
                cache.ApplyScoreModifierMultipliers(cache.PositiveScoreModifierMultiplier, normalNegativeMultiplier);
            retainedCache = cache;
            retainedCacheKey = activeCacheKey;
        }
        cache = null;
        activeCacheKey = string.Empty;
        failedNoFailRatingsApplied = false;
        lock (pageFetchSync)
        {
            pagesInFlight.Clear();
            scannedRankPages.Clear();
            failedPageRetryAfterUtc.Clear();
        }

        stateMachine.EndSession();
    }

    private void EnsureCurrentSession(long generation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (generation != Interlocked.Read(ref sessionGeneration))
            throw new OperationCanceledException("The leaderboard session was replaced or ended.", token);
    }

    private static string BuildSessionCacheKey(BeatmapSessionInfo beatmap, string sourceName)
    {
        return $"{NormalizeToken(sourceName)}:{beatmap.Hash.Trim().ToLowerInvariant()}:{NormalizeToken(beatmap.Difficulty)}:{NormalizeToken(beatmap.Mode)}";
    }

    private async Task TryLoadPlayerBestPageAsync(
        BeatmapSessionInfo beatmap,
        string playerId,
        CancellationToken cancellationToken)
    {
        var generation = sessionGeneration;
        var pb = await apiClient.GetPlayerBestAsync(
            "general",
            playerId,
            beatmap.Hash,
            beatmap.Difficulty,
            beatmap.Mode,
            cancellationToken).ConfigureAwait(true);

        EnsureCurrentSession(generation, cancellationToken);
        if (!pb.IsSuccess || pb.Value == null || pb.Value.Rank <= 0 || cache == null)
        {
            return;
        }

        cache.ApplyScore(pb.Value);
        var centerRank = Math.Max(1, pb.Value.Rank);
        var page = cache.GetPageForRank(centerRank);
        if (page > 1 && !cache.FetchedPages.Contains(page))
        {
            await TryFetchPageAsync(page, cancellationToken, count: cache.ItemsPerPage).ConfigureAwait(true);
        }

    }

    private async Task TryLoadUnrankedBottomPageAsync(LeaderboardSessionCache sessionCache, CancellationToken cancellationToken)
    {
        if (sessionCache.Ranked || sessionCache.TotalScores <= 0)
        {
            return;
        }

        var bottomPage = sessionCache.GetPageForRank(sessionCache.TotalScores);
        if (bottomPage <= 1 || sessionCache.FetchedPages.Contains(bottomPage))
        {
            return;
        }

        await TryFetchPageAsync(bottomPage, cancellationToken).ConfigureAwait(true);
    }

    private async Task<bool> TryFetchPageAsync(
        int page,
        CancellationToken cancellationToken,
        bool forceRefresh = false,
        int count = DefaultPageSize,
        bool mergeAsScan = false)
    {
        var generation = sessionGeneration;
        cancellationToken.ThrowIfCancellationRequested();
        var sessionCache = cache;
        if (sessionCache == null || page < 1 || count < 1)
        {
            return false;
        }

        var fetchKey = BuildFetchKey(page, count, mergeAsScan);
        lock (pageFetchSync)
        {
            var now = DateTimeOffset.UtcNow;
            if (!ReferenceEquals(cache, sessionCache)
                || (!forceRefresh && !mergeAsScan && sessionCache.FetchedPages.Contains(page))
                || (!forceRefresh && mergeAsScan && scannedRankPages.Contains(page))
                || pagesInFlight.Contains(fetchKey)
                || (failedPageRetryAfterUtc.TryGetValue(fetchKey, out var retryAfterUtc) && now < retryAfterUtc))
            {
                return false;
            }

            pagesInFlight.Add(fetchKey);
        }

        try
        {
            var result = await apiClient.GetLeaderboardScoresAsync(
                sessionCache.Hash,
                sessionCache.Difficulty,
                sessionCache.Mode,
                page,
                count,
                cancellationToken).ConfigureAwait(true);

            EnsureCurrentSession(generation, cancellationToken);
            if (!result.IsSuccess || result.Value == null)
            {
                logger.Warn("session_page_fetch_failed", result.ErrorMessage ?? $"Could not fetch page {page}.");
                RememberPageFetchFailure(fetchKey);
                return false;
            }

            if (!ReferenceEquals(cache, sessionCache))
            {
                return false;
            }

            try
            {
                if (mergeAsScan)
                {
                    sessionCache.ApplyScannedPage(result.Value);
                    lock (pageFetchSync)
                    {
                        scannedRankPages.Add(page);
                    }

                    if (verbose)
                        logger.Info("session_scan_page_fetched", $"Scanned leaderboard page {page} at {count} rows.");
                }
                else
                {
                    sessionCache.ApplyPage(result.Value);
                    if (verbose)
                        logger.Info("session_page_fetched", $"Fetched leaderboard page {page}.");
                }

                return true;
            }
            catch (ArgumentException ex)
            {
                logger.Warn("session_page_rejected", ex.Message);
                RememberPageFetchFailure(fetchKey);
                return false;
            }
        }
        finally
        {
            lock (pageFetchSync)
            {
                if (generation == sessionGeneration) pagesInFlight.Remove(fetchKey);
            }
        }
    }

    private void RememberPageFetchFailure(string fetchKey)
    {
        lock (pageFetchSync)
        {
            failedPageRetryAfterUtc[fetchKey] = DateTimeOffset.UtcNow.AddSeconds(IsScoreSaberCache(cache) ? 3 : 8);
        }
    }

    private bool TryResolveBackgroundScanPage(
        BeatmapRunState runState,
        ProjectionResult? projection,
        out int page,
        out bool broadScan)
    {
        page = 0;
        broadScan = false;
        var sessionCache = cache;
        if (sessionCache == null || projection?.ProjectedRank == null || projection.ExactRankCovered
            || sessionCache.TotalScores <= sessionCache.ItemsPerPage
            || (!runState.IsReplayMode && runState.SongProgressRatio < 0.04 && runState.ScoredNotes < 20))
        {
            return false;
        }

        // Recompute both bounds on each update. A seek can reverse the search,
        // and a tiny score difference can span thousands of tied ranks.
        var first = projection.ProjectedRank.Value;
        // An isolated last score can establish last place without providing
        // the opponents immediately above it. Fill that gap from the end.
        if (first == sessionCache.TotalScores + 1 && !IsScoreSaberCache(sessionCache))
        {
            first = Math.Max(1, sessionCache.TotalScores - 1);
        }
        var last = sessionCache.LastMissingRankBeforeNextRow(first);
        if (last < first)
        {
            return false;
        }

        broadScan = !IsScoreSaberCache(sessionCache);
        var size = broadScan ? BeatLeaderScanPageSize : sessionCache.ItemsPerPage;
        var lowerPage = (first - 1) / size + 1;
        var upperPage = (last - 1) / size + 1;
        page = lowerPage + (upperPage - lowerPage) / 2;
        if (broadScan && runState.IsFailedWithNoFail)
        {
            // Failed runs cluster at the bottom on both BeatLeader boards.
            // Probe from that end first, doubling the distance until bounded.
            var rowsBelow = sessionCache.TotalScores - last;
            page = Math.Max(page, upperPage - Math.Max(0, rowsBelow / size - 1));
        }
        else if (broadScan && upperPage > lowerPage &&
                 TryEstimateScanRank(sessionCache, projection, first, last, out var estimate))
        {
            // Only choose a probe here. Actual leaderboard rows still decide rank.
            // Bound the probe on skewed curves. With no lower score sample,
            // avoid pushing a nearby estimate far down a very large board.
            var inset = (upperPage - lowerPage) / 4;
            var minPage = last == sessionCache.TotalScores ? lowerPage : lowerPage + inset;
            page = Math.Max(minPage, Math.Min(upperPage - inset, (estimate - 1) / size + 1));
        }
        else if (broadScan && last == sessionCache.TotalScores)
        {
            page = Math.Min(upperPage, Math.Max(lowerPage, (lowerPage - 1) * 2));
        }
        lock (pageFetchSync)
        {
            var key = BuildFetchKey(page, size, broadScan);
            return !(broadScan ? scannedRankPages.Contains(page) : sessionCache.FetchedPages.Contains(page))
                && !(failedPageRetryAfterUtc.TryGetValue(key, out var retry) && DateTimeOffset.UtcNow < retry);
        }
    }

    private static bool TryEstimateScanRank(LeaderboardSessionCache session, ProjectionResult projection,
        int first, int last, out int estimate)
    {
        estimate = 0;
        var rows = session.ScoresByRank;
        if (!rows.TryGetValue(first - 1, out var above)) return false;
        var byPp = projection.RankingPp.HasValue;
        double Value(BeatLeaderScoreRow row) => byPp ? row.Pp.GetValueOrDefault() : row.ModifiedScore;
        var target = projection.RankingPp ?? projection.ProjectedFinalScore.GetValueOrDefault();
        if (!rows.TryGetValue(last + 1, out var below))
        {
            // No lower bound yet. Only extrapolate from a full page on big boards.
            // Keep the nearby search for small losses and flat or sparse samples.
            if (last < 2000 || !rows.TryGetValue(first - BeatLeaderScanPageSize, out var prior))
                return false;
            below = above;
            above = prior;
        }
        var high = Value(above);
        var low = Value(below);
        if (high <= low || (byPp && low <= 0)) return false;
        var predicted = above.Rank + (below.Rank - above.Rank) * ((high - target) / (high - low));
        if (below.Rank < first && predicted < first + BeatLeaderScanPageSize * 2) return false;
        estimate = (int)Math.Min(last, Math.Max(first, predicted));
        return true;
    }

    private static string BuildFetchKey(int page, int count, bool mergeAsScan)
    {
        return (mergeAsScan ? "scan:" : "page:") + count.ToString() + ":" + page.ToString();
    }

    private async Task TryLoadDifficultyRatingsAsync(
        BeatmapSessionInfo beatmap,
        LeaderboardSessionCache sessionCache,
        CancellationToken cancellationToken)
    {
        var generation = sessionGeneration;
        try
        {
            var song = await apiClient.GetSongByHashAsync(beatmap.Hash, cancellationToken).ConfigureAwait(true);
            EnsureCurrentSession(generation, cancellationToken);
            if (!song.IsSuccess || song.Value == null)
            {
                logger.Warn("session_difficulty_fetch_failed", song.ErrorMessage ?? "BeatLeader map response was empty.");
                return;
            }

            var difficulties = song.Value.ResolveDifficulties();
            if (difficulties.Count == 0)
            {
                logger.Warn("session_difficulty_fetch_failed", "BeatLeader map response did not include difficulties.");
                return;
            }

            var matched = difficulties
                .FirstOrDefault(difficulty =>
                    ModeMatches(difficulty.ModeName, beatmap.Mode) &&
                    DifficultyMatches(difficulty.DifficultyName, beatmap.Difficulty));

            if (matched == null)
            {
                matched = difficulties
                    .FirstOrDefault(difficulty => ModeMatches(difficulty.ModeName, beatmap.Mode));
            }

            if (matched == null)
            {
                logger.Warn("session_difficulty_match_failed", $"No BeatLeader difficulty matched {beatmap.Difficulty}/{beatmap.Mode}; candidates={string.Join(",", difficulties.Select(d => $"{d.DifficultyName}/{d.ModeName}"))}.");
                return;
            }

            // On an all-NF board the map may be the only evidence of ranked
            // scoring. Its -1 NF value zeros PP, never the score tie-breaker.
            if (matched.Status == 3 && DifficultyMatches(matched.DifficultyName, beatmap.Difficulty))
                sessionCache.MarkBeatLeaderRanked();
            sessionCache.ApplyMaxScore(matched.MaxScore);
            ResolveDifficultyRatings(matched, beatmap.ActiveModifiers, includeNoFailPenalty: false).ApplyTo(sessionCache);
            if (verbose)
                logger.Info(
                    "session_difficulty_ratings_applied",
                    $"source=map_hash_difficulty; difficulty={matched.DifficultyName}/{matched.ModeName}; ranked={sessionCache.Ranked}; maxScore={sessionCache.MaxScore?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(none)"}; stars={sessionCache.StarRating?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? "(none)"}; pass={sessionCache.PassRating?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? "(none)"}; acc={sessionCache.AccRating?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? "(none)"}; tech={sessionCache.TechRating?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? "(none)"}; modifierMultiplier={sessionCache.ModifierMultiplier:0.###}.");
            LogScoreModifierState(
                "session_difficulty_modifier_values_applied",
                "source=map_hash_difficulty",
                beatmap.ActiveModifiers,
                sessionCache);
            failedNoFailRatingsApplied = false;

            if (matched.TryResolveScoreModifierMultipliers(new[] { "NF" }, out _, out var nfMultiplier))
            {
                sessionCache.BeatLeaderNoFailPenalty = 1d - nfMultiplier;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            EnsureCurrentSession(generation, cancellationToken);
            logger.Warn("session_difficulty_fetch_failed", ex.Message);
        }
    }

    private static DifficultyRatingSnapshot ResolveDifficultyRatings(BeatLeaderMapDifficultyDto difficulty, IReadOnlyList<string> activeModifiers, bool includeNoFailPenalty)
    {
        var stars = difficulty.Stars;
        var predictedAcc = difficulty.PredictedAcc;
        var passRating = difficulty.PassRating;
        var accRating = difficulty.AccRating;
        var techRating = difficulty.TechRating;
        var modifierMultiplier = 1d;
        var scoringModifiers = BeatLeaderModifierPolicy.GetScoringModifiers(activeModifiers, includeNoFailPenalty);
        var scoreModifierMultiplier = 1d;
        var positiveScoreModifierMultiplier = 1d;
        var negativeScoreModifierMultiplier = 1d;
        if (difficulty.TryResolveScoreModifierMultipliers(scoringModifiers, out var positiveMultiplier, out var negativeMultiplier))
        {
            positiveScoreModifierMultiplier = positiveMultiplier;
            negativeScoreModifierMultiplier = negativeMultiplier;
            scoreModifierMultiplier = positiveMultiplier * negativeMultiplier;
        }

        if (difficulty.TryResolveModifierRatings(scoringModifiers, out var modifierRatings))
        {
            stars = modifierRatings.Stars ?? stars;
            predictedAcc = modifierRatings.PredictedAcc ?? predictedAcc;
            passRating = modifierRatings.PassRating ?? passRating;
            accRating = modifierRatings.AccRating ?? accRating;
            techRating = modifierRatings.TechRating ?? techRating;
            modifierMultiplier = modifierRatings.Multiplier;
        }

        return new DifficultyRatingSnapshot(stars, predictedAcc, passRating, accRating, techRating, modifierMultiplier, scoreModifierMultiplier, positiveScoreModifierMultiplier, negativeScoreModifierMultiplier);
    }

    private void TryApplyLeaderboardContainerScoreModifiers(
        LeaderboardContainer? container,
        IReadOnlyList<string> activeModifiers,
        LeaderboardSessionCache sessionCache,
        bool includeNoFailPenalty)
    {
        if (container == null || activeModifiers == null || activeModifiers.Count == 0)
        {
            return;
        }

        var scoringModifiers = BeatLeaderModifierPolicy.GetScoringModifiers(activeModifiers, includeNoFailPenalty);
        if (scoringModifiers.Count == 0)
        {
            return;
        }

        if (!container.TryResolveScoreModifierMultipliers(scoringModifiers, out var positiveMultiplier, out var negativeMultiplier))
        {
            return;
        }

        sessionCache.ApplyScoreModifierMultipliers(positiveMultiplier, negativeMultiplier);
        if (verbose)
            logger.Info(
                "session_score_modifier_values_applied",
                $"source=leaderboard_container; mods={string.Join(",", scoringModifiers)}; positive={positiveMultiplier:0.####}; negative={negativeMultiplier:0.####}; total={positiveMultiplier * negativeMultiplier:0.####}.");
    }

    private void LogScoreModifierState(
        string eventName,
        string source,
        IReadOnlyList<string> activeModifiers,
        LeaderboardSessionCache sessionCache)
    {
        if (!verbose) return;
        var scoringModifiers = BeatLeaderModifierPolicy.GetScoringModifiers(activeModifiers, includeNoFailPenalty: false);
        if (scoringModifiers.Count == 0)
        {
            return;
        }

        logger.Info(
            eventName,
            $"{source}; mods={string.Join(",", scoringModifiers)}; ranked={sessionCache.Ranked}; maxScore={sessionCache.MaxScore?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(none)"}; positive={sessionCache.PositiveScoreModifierMultiplier:0.####}; negative={sessionCache.NegativeScoreModifierMultiplier:0.####}; total={sessionCache.ScoreModifierMultiplier:0.####}.");
    }

    private void ApplyRuntimeDifficultyRatings(BeatmapRunState runState)
    {
        if (cache == null || runState == null)
        {
            return;
        }

        if (failedNoFailRatingsApplied == runState.IsFailedWithNoFail)
            return;

        failedNoFailRatingsApplied = runState.IsFailedWithNoFail;
        if (IsScoreSaberCache(cache))
            TryApplyScoreSaberScoreModifiers(cache, runState.ActiveModifiers, failedNoFailRatingsApplied);
        else if (!cache.Ranked)
        {
            // BeatLeader sums negative modifiers. On ranked maps NF zeros PP only.
            var penalty = failedNoFailRatingsApplied ? cache.BeatLeaderNoFailPenalty : 0d;
            cache.ApplyScoreModifierMultipliers(cache.PositiveScoreModifierMultiplier, normalNegativeMultiplier - penalty);
        }
    }

    private void TryApplyScoreSaberScoreModifiers(
        LeaderboardSessionCache sessionCache,
        IReadOnlyList<string> activeModifiers,
        bool includeNoFailPenalty)
    {
        if (!IsScoreSaberCache(sessionCache))
        {
            return;
        }

        if (!ScoreSaberModifierPolicy.TryResolveScoreModifierMultipliers(
                activeModifiers,
                includeNoFailPenalty,
                sessionCache.PositiveModifiers,
                out var positiveMultiplier,
                out var negativeMultiplier, sessionCache.ScoreSaberModifierValues))
        {
            sessionCache.ApplyScoreModifierMultipliers(1d, 1d);
            return;
        }

        sessionCache.ApplyScoreModifierMultipliers(positiveMultiplier, negativeMultiplier);
        if (verbose)
            logger.Info(
                "session_scoresaber_modifier_values_applied",
                $"mods={string.Join(",", activeModifiers ?? Array.Empty<string>())}; positiveEnabled={sessionCache.PositiveModifiers}; positive={positiveMultiplier:0.####}; negative={negativeMultiplier:0.####}; total={positiveMultiplier * negativeMultiplier:0.####}.");
    }

    private static bool IsScoreSaberCache(LeaderboardSessionCache? sessionCache)
    {
        return string.Equals(sessionCache?.SourceName, "ScoreSaber", StringComparison.OrdinalIgnoreCase);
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

    private readonly struct DifficultyRatingSnapshot
    {
        public DifficultyRatingSnapshot(
            double? stars,
            double? predictedAcc,
            double? passRating,
            double? accRating,
            double? techRating,
            double modifierMultiplier,
            double scoreModifierMultiplier,
            double positiveScoreModifierMultiplier,
            double negativeScoreModifierMultiplier)
        {
            Stars = stars;
            PredictedAcc = predictedAcc;
            PassRating = passRating;
            AccRating = accRating;
            TechRating = techRating;
            ModifierMultiplier = modifierMultiplier;
            ScoreModifierMultiplier = scoreModifierMultiplier;
            PositiveScoreModifierMultiplier = positiveScoreModifierMultiplier;
            NegativeScoreModifierMultiplier = negativeScoreModifierMultiplier;
        }

        private double? Stars { get; }

        private double? PredictedAcc { get; }

        private double? PassRating { get; }

        private double? AccRating { get; }

        private double? TechRating { get; }

        private double ModifierMultiplier { get; }

        private double ScoreModifierMultiplier { get; }

        private double PositiveScoreModifierMultiplier { get; }

        private double NegativeScoreModifierMultiplier { get; }

        public void ApplyTo(LeaderboardSessionCache sessionCache)
        {
            sessionCache.ApplyDifficultyRatings(
                Stars,
                PredictedAcc,
                PassRating,
                AccRating,
                TechRating,
                ModifierMultiplier,
                ScoreModifierMultiplier,
                PositiveScoreModifierMultiplier,
                NegativeScoreModifierMultiplier);
        }
    }
}
