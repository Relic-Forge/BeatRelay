using System;
using System.Linq;
using BeatRelay.BeatLeader;
using BeatRelay.BeatSaber;
using BeatRelay.ScoreSaber;

namespace BeatRelay.Ranking;

public sealed class ProjectionEngine
{
    public ProjectionResult Project(BeatmapRunState runState, LeaderboardSessionCache cache, bool useRawPpRank = false)
    {
        if (runState == null)
        {
            throw new ArgumentNullException(nameof(runState));
        }

        if (cache == null)
        {
            throw new ArgumentNullException(nameof(cache));
        }

        if (!cache.HasUsableRows)
        {
            return new ProjectionResult
            {
                Label = string.Empty,
                LiveAccuracy = Clamp01(runState.Accuracy)
            };
        }

        if (runState.CurrentScore <= 0 && runState.CurrentModifiedScore <= 0)
        {
            return new ProjectionResult
            {
                Label = string.Empty,
                LiveAccuracy = Clamp01(runState.Accuracy)
            };
        }

        int projectedFinalScore;
        int rankingScore;
        if (IsScoreSaberCache(cache))
        {
            projectedFinalScore = ComputeScoreSaberRankingScore(runState, cache);
            rankingScore = projectedFinalScore;
        }
        else if (cache.Ranked && cache.MaxScore is > 0 && runState.Accuracy > 0)
        {
            // Ranked BeatLeader ignores positive score bonuses and NF when ordering
            // equal zero-PP runs. Other negative score modifiers still apply.
            var projectedBase = Math.Round(cache.MaxScore.Value * Clamp01(runState.Accuracy), MidpointRounding.AwayFromZero);
            rankingScore = (int)(Math.Max(runState.CurrentScore, projectedBase) * cache.NegativeScoreModifierMultiplier);
        }
        else
        {
            projectedFinalScore = ComputeProjectedScore(runState, cache);
            var knownMaxModifiedScore = ResolveKnownMaxModifiedScore(runState, cache);
            if (knownMaxModifiedScore.HasValue && !IsBeatLeaderUnrankedCache(cache))
            {
                projectedFinalScore = Math.Min(projectedFinalScore, knownMaxModifiedScore.Value);
            }

            rankingScore = ComputeRankingScore(runState, cache, projectedFinalScore);
        }

        var rows = cache.ScoresByRank.Values
            .OrderBy(row => row.Rank)
            .ToList();
        var projectedPp = cache.SupportsPp
            ? EstimateRankedProjectedPp(runState, cache)
            : null;
        var rankingPp = cache.RankByPp && (useRawPpRank || runState.IsFailedWithNoFail)
            ? projectedPp
            : null;
        var usePpRanking = rankingPp.HasValue;
        var insertion = ResolveInsertionRank(
            rows,
            rankingScore,
            rankingPp,
            usePpRanking,
            cache);
        var insertionRank = insertion.Rank;

        var exactCovered = cache.HasCoverageAroundRank(insertionRank, 1);
        return new ProjectionResult
        {
            HasProjection = true,
            ProjectedRank = insertionRank,
            ProjectedFinalScore = rankingScore,
            ProjectedPp = projectedPp,
            RankingPp = rankingPp,
            LiveAccuracy = Clamp01(runState.Accuracy),
            ExactRankCovered = exactCovered && insertion.Exact,
            SuggestedPageToFetch = insertion.SuggestedRankToFetch.HasValue
                ? cache.GetPageForRank(insertion.SuggestedRankToFetch.Value)
                : (exactCovered ? null : cache.GetPageForRank(insertionRank)),
            Label = $"#{insertionRank}",
            NearbyRows = cache.GetNearbyRows(insertionRank, 1)
        };
    }

    private static InsertionRank ResolveInsertionRank(
        System.Collections.Generic.IReadOnlyList<BeatLeader.BeatLeaderScoreRow> rows,
        int projectedFinalScore,
        double? rankingPp,
        bool usePpRanking,
        LeaderboardSessionCache cache)
    {
        // Every row the projection trails (including ties) rules out the ranks
        // above it, even when it came from a distant, short page.
        // Leave missing leading rows visible so the overlay refreshes them.
        var boundary = rows[0].Rank;
        foreach (var row in rows)
        {
            if (IsStrictlyBetter(projectedFinalScore, rankingPp, row, usePpRanking))
            {
                // A hole within an already fetched page should leave room
                // for the remembered opponent while that page refreshes.
                var page = cache.GetPageForRank(boundary);
                return row.Rank == boundary || (page == cache.GetPageForRank(row.Rank) && cache.FetchedPages.Contains(page))
                    ? new InsertionRank(row.Rank, row.Rank == boundary, null)
                    : new InsertionRank(boundary, false, boundary);
            }

            boundary = row.Rank + 1;
        }

        if (cache.TotalScores > 0 && boundary > cache.TotalScores)
        {
            return new InsertionRank(cache.TotalScores + 1, true, null);
        }

        return new InsertionRank(boundary, false, boundary);
    }

    private readonly struct InsertionRank
    {
        public InsertionRank(int rank, bool exact, int? suggestedRankToFetch)
        {
            Rank = rank;
            Exact = exact;
            SuggestedRankToFetch = suggestedRankToFetch;
        }

        public int Rank { get; }

        public bool Exact { get; }

        public int? SuggestedRankToFetch { get; }
    }

    private static int ComputeProjectedScore(BeatmapRunState runState, LeaderboardSessionCache cache)
    {
        var currentScore = ResolveCurrentRankingScore(runState, cache);
        var liveAccuracy = Clamp01(runState.Accuracy);
        if (liveAccuracy <= 0)
        {
            return currentScore;
        }

        if (IsBeatLeaderUnrankedCache(cache))
        {
            return ComputeBeatLeaderUnrankedClassicScore(runState, cache, liveAccuracy);
        }

        var knownMax = ResolveKnownMaxModifiedScore(runState, cache).GetValueOrDefault();
        if (knownMax <= 0)
        {
            return currentScore;
        }

        var projected = (int)Math.Round(knownMax * liveAccuracy, MidpointRounding.AwayFromZero);
        return Math.Max(currentScore, projected);
    }

    // ScoreSaber orders its leaderboard by modified score = unmodified score x (1 + sum of modifier
    // values), and computes pp from modified score / unmodified max. Verified against the game's
    // ScoreController (modifiedScore = multipliedScore x total) and live ScoreSaber leaderboard rows.
    // The modifier total is applied exactly once, to a projection built on the unmodified max.
    private static int ComputeScoreSaberRankingScore(BeatmapRunState runState, LeaderboardSessionCache cache)
    {
        var baseScore = runState.CurrentScore > 0 ? runState.CurrentScore : runState.CurrentModifiedScore;
        var projectedBase = Math.Max(0, baseScore);
        var maxScore = cache.MaxScore.GetValueOrDefault();
        var liveAccuracy = Clamp01(runState.Accuracy);
        if (maxScore > 0)
        {
            // Runtime accuracy is measured before the game's modifier multiplier.
            if (liveAccuracy > 0)
            {
                projectedBase = Math.Max(projectedBase, (int)Math.Round(maxScore * liveAccuracy, MidpointRounding.AwayFromZero));
            }

            projectedBase = Math.Min(projectedBase, maxScore);
        }

        return ApplyScoreModifierMultiplier(projectedBase, cache);
    }

    private static int ComputeRankingScore(BeatmapRunState runState, LeaderboardSessionCache cache, int projectedFinalScore)
    {
        if (IsBeatLeaderUnrankedCache(cache))
        {
            return Math.Max(0, projectedFinalScore);
        }

        return Math.Max(ResolveCurrentRankingScore(runState, cache), projectedFinalScore);
    }

    private static bool IsBeatLeaderUnrankedCache(LeaderboardSessionCache cache)
    {
        return !IsScoreSaberCache(cache)
            && !cache.Ranked;
    }

    private static bool IsScoreSaberCache(LeaderboardSessionCache cache)
    {
        return string.Equals(cache.SourceName, "ScoreSaber", StringComparison.OrdinalIgnoreCase);
    }

    private static int ResolveCurrentRankingScore(BeatmapRunState runState, LeaderboardSessionCache cache)
    {
        if (!IsScoreSaberCache(cache))
        {
            return Math.Max(0, runState.CurrentModifiedScore);
        }

        var baseScore = runState.CurrentScore > 0 ? runState.CurrentScore : runState.CurrentModifiedScore;
        var multiplier = Math.Max(0d, cache.ScoreModifierMultiplier);
        if (Math.Abs(multiplier - 1d) <= 0.0001d)
        {
            return Math.Max(0, baseScore);
        }

        return ApplyScoreModifierMultiplier(baseScore, cache);
    }

    private static int ApplyScoreModifierMultiplier(int score, LeaderboardSessionCache cache)
    {
        var multiplier = Math.Max(0d, cache.ScoreModifierMultiplier);
        if (Math.Abs(multiplier - 1d) <= 0.0001d)
        {
            return Math.Max(0, score);
        }

        return Math.Max(0, (int)Math.Round(score * multiplier, MidpointRounding.AwayFromZero));
    }

    // Accuracy that ScoreSaber's pp curve uses: modified score divided by the *unmodified* max.
    private static double ResolveRankingAccuracy(BeatmapRunState runState, LeaderboardSessionCache cache, int rankingScore)
    {
        var liveAccuracy = Clamp01(runState.Accuracy);
        if (!IsScoreSaberCache(cache))
        {
            return liveAccuracy;
        }

        var maxScore = cache.MaxScore.GetValueOrDefault();
        if (maxScore <= 0 || rankingScore <= 0)
        {
            return liveAccuracy;
        }

        return Clamp01((double)rankingScore / maxScore);
    }

    private static bool HasActiveScoreModifiers(BeatmapRunState runState)
    {
        return BeatLeaderModifierPolicy.GetScoringModifiers(
            runState.ActiveModifiers,
            includeNoFailPenalty: runState.IsFailedWithNoFail).Count > 0;
    }

    private static int? ResolveKnownMaxModifiedScore(BeatmapRunState runState, LeaderboardSessionCache cache)
    {
        return runState.KnownMaxModifiedScore;
    }

    private static int ComputeBeatLeaderUnrankedClassicScore(BeatmapRunState runState, LeaderboardSessionCache cache, double accuracy)
    {
        var maxScore = Math.Max(0, cache.MaxScore.GetValueOrDefault());
        if (maxScore <= 0)
        {
            return ResolveCurrentRankingScore(runState, cache);
        }

        var projectedBaseScore = (int)Math.Round(maxScore * Clamp01(accuracy), MidpointRounding.AwayFromZero);
        if (!HasActiveScoreModifiers(runState))
        {
            return Math.Max(0, projectedBaseScore);
        }

        var positiveMultiplier = Math.Max(1d, cache.PositiveScoreModifierMultiplier);
        var negativeMultiplier = Math.Max(0d, cache.NegativeScoreModifierMultiplier);
        var positiveBonusTarget = (int)((float)Math.Max(0, maxScore - projectedBaseScore) * (float)(positiveMultiplier - 1d));
        var modifiedScore = (int)((projectedBaseScore + positiveBonusTarget) * negativeMultiplier);
        return Math.Max(0, modifiedScore);
    }

    // Both leaderboards keep an earlier score ahead of a later one that ties it, so only a strictly
    // better projection takes a row's place. ScoreSaber rows are ordered by modified score.
    private static bool IsStrictlyBetter(int projectedFinalScore, double? rankingPp, BeatLeader.BeatLeaderScoreRow row, bool usePpRanking)
    {
        if (!usePpRanking)
        {
            return projectedFinalScore > row.ModifiedScore;
        }

        var rowPp = row.Pp.GetValueOrDefault();
        if (rowPp <= 0)
        {
            return rankingPp > 0d || projectedFinalScore > row.ModifiedScore;
        }

        return rankingPp.GetValueOrDefault() > rowPp;
    }

    private static double? EstimateRankedProjectedPp(BeatmapRunState runState, LeaderboardSessionCache cache)
    {
        // BeatLeader already applies the selected mods in its per-map table.
        var accuracy = Clamp01(runState.Accuracy);
        if (!IsScoreSaberCache(cache))
            return runState.IsFailedWithNoFail ? 0d : cache.Curve?.Calculate(accuracy, 0d, false, false);

        var disqualified = runState.IsFailedWithNoFail || runState.ActiveModifiers.Any(mod =>
            BeatLeaderModifierPolicy.NormalizeModifierToken(mod) is "NO" or "NB" or "NA" or "SS");
        return cache.Curve?.Calculate(accuracy * cache.ScoreModifierMultiplier,
            cache.StarRating.GetValueOrDefault(), cache.PositiveModifiers, disqualified);
    }

    private static double Clamp01(double value)
    {
        if (value < 0)
        {
            return 0;
        }

        if (value > 1)
        {
            return 1;
        }

        return value;
    }
}
