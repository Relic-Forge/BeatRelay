using System.Net;
using BeatRelay.BeatLeader;
using BeatRelay.BeatSaber;
using BeatRelay.Config;
using BeatRelay.Ranking;
using BeatRelay.Sessions;
using BeatRelay.UI;

internal static class RankJumpTests
{
    public static async Task RunAsync()
    {
        foreach (var (source, byPp) in new[] { ("ScoreSaber", false), ("BeatLeader", false), ("BeatLeader", true) })
        {
            var curve = byPp ? PpCurve.ParseBeatLeader("""{"points":[[0,0],[0.9,500],[1,1000]]}""") : null;
            var client = new FakeBeatLeaderApiClient { SourceNameValue = source };
            client.PageHandler = page =>
            {
                var size = client.LeaderboardRequestCounts.Last();
                if (source == "ScoreSaber" && size != 100)
                    throw new Exception("ScoreSaber searches must request 100 scores per page.");
                const int total = 9_003;
                var response = new LeaderboardScoresResponse
                {
                    Metadata = new LeaderboardMetadata { Page = page, ItemsPerPage = size, Total = total },
                    Container = new LeaderboardContainer
                    {
                        LeaderboardId = "dense", SourceName = source, MaxScore = 1_000_000,
                        Ranked = source == "ScoreSaber" || byPp, RankByPp = byPp
                    }
                };
                for (var rank = (page - 1) * size + 1; rank <= Math.Min(total, page * size); rank++)
                {
                    response.Data.Add(new BeatLeaderScoreDto
                    {
                        Id = rank, Rank = rank, ModifiedScore = byPp ? 900_000 : 1_000_000 - (rank + 1) / 2,
                        Pp = curve?.Calculate((1_000_000 - (rank + 1) / 2) / 1_000_000d, 0d, false, false),
                        Player = new BeatLeaderPlayerDto { Id = $"p{rank}", Name = $"Player {rank}" }
                    });
                }
                return Task.FromResult(BeatLeaderApiResult<LeaderboardScoresResponse>.Success(response, HttpStatusCode.OK));
            };

            var manager = new BeatLeaderOverlaySessionManager(client,
                new OverlayStateMachine(new OverlayConfig()), new NullOverlayLogger());
            var start = await manager.StartAsync(new BeatmapSessionInfo
            {
                Hash = "ABCDEF", Difficulty = "ExpertPlus", Mode = "Standard"
            }, null, CancellationToken.None);
            if (!start.IsStarted) throw new Exception($"Could not start {source} jump test.");
            start.Cache!.Curve = curve;

            // Every pair ties. At less than 0.5% below the top score, the
            // player can still fall thousands of ranks or rewind across gaps.
            await SeekAsync(9, false);
            await SeekAsync(7_345, false, source == "ScoreSaber" ? 7 : 5);
            await SeekAsync(1_235, true);
            await SeekAsync(7_345, true, 0);
            await SeekAsync(9_003, true);
            if (source == "BeatLeader")
            {
                await SeekAsync(101, false, 3);
                await SeekAsync(303, false, 3);
                await SeekAsync(475, false, 3);
                await SeekAsync(7_347, false, 0);
                await SeekAsync(475, true, 0);
            }

            async Task SeekAsync(int expected, bool replay, int budget = 14)
            {
                var score = 1_000_000 - (expected - 1) / 2;
                var state = new BeatmapRunState
                {
                    CurrentScore = score, CurrentModifiedScore = score, Accuracy = score / 1_000_000d,
                    SongProgressRatio = replay ? 0.01 : 0.5, ScoredNotes = replay ? 5 : 100,
                    IsReplayMode = replay, HasRecentNotes = true
                };
                for (var i = 0; ; i++)
                {
                    var update = manager.Update(state, fetchOnly: i > 0);
                    if (update.Projection?.ProjectedRank == expected &&
                        start.Cache!.ScoresByRank.ContainsKey(expected)) return;
                    if (i >= budget || !await manager.TryFetchSuggestedPageAsync(update, CancellationToken.None))
                        throw new Exception($"{source} stalled at {update.Projection?.ProjectedRank} seeking {expected} after {i} requests.");
                }
            }
        }
    }
}
