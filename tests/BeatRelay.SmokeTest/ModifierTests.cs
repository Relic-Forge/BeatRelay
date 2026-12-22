using BeatRelay.BeatLeader;
using BeatRelay.BeatSaber;
using BeatRelay.Config;
using BeatRelay.Ranking;
using BeatRelay.Sessions;
using BeatRelay.UI;
using Newtonsoft.Json.Linq;

internal static class ModifierTests
{
    public static async Task RunAsync()
    {
        await CheckFailedRankMovementAsync(ranked: true);
        await CheckFailedRankMovementAsync(ranked: false);
        await CheckOnlyFailedScoresAsync();
        await CheckAsync(null, true, "NF", 900000, 900000, 900, 0);
        await CheckAsync(null, false, "NF", 900000, 450000, null, null);
        await CheckAsync(null, false, "NF,FS,NB", 736000, 391000, null, null, true);
        await CheckAsync(null, false, "NF,GN,Ghost Notes", 904000, 452000, null, null);
        await CheckAsync(null, false, "NF,SC", 450000, 0, null, null);
        foreach (var realm in new[] { 1, 2 })
        {
            await CheckAsync(realm, true, "NF", 900000, 450000, 405, realm == 1 ? 202.5 : 0);
            await CheckAsync(realm, true, "NF,NB,FS", 810000, 360000, realm == 1 ? 364.5 : 0, realm == 1 ? 162 : 0);
            await CheckAsync(realm, true, "NF,FS", 972000, 522000, 437.4, realm == 1 ? 234.9 : 0, true);
        }
    }

    private static async Task CheckFailedRankMovementAsync(bool ranked)
    {
        // The Clock Strikes 12 Expert+ has 32 zero-PP scores across a page
        // boundary. Use the same base scores on a larger board in both modes.
        int[] scores = [882047, 814451, 808649, 801988, 774771, 763747, 757785, 754297,
            735355, 725644, 710557, 703209, 683778, 663328, 660859, 650866,
            634244, 627576, 607005, 605672, 595879, 584035, 576563, 562929,
            543822, 501495, 489665, 471220, 463090, 272700, 213878, 34588];
        const int passed = 8980, maxScore = 1054515;
        var total = passed + scores.Length;
        var api = new FakeBeatLeaderApiClient();
        api.PageHandler = page =>
        {
            var size = api.LeaderboardRequestCounts.Last();
            var response = new LeaderboardScoresResponse
            {
                Metadata = new LeaderboardMetadata { Page = page, Total = total, ItemsPerPage = size },
                Container = new LeaderboardContainer { LeaderboardId = "nf", MaxScore = maxScore }
            };
            for (var rank = (page - 1) * size + 1; rank <= Math.Min(page * size, total); rank++)
            {
                if (rank <= passed)
                    response.Data.Add(Row(rank, 600000, ranked ? 300 : 0));
                else
                {
                    var score = scores[rank - passed - 1];
                    var row = Row(rank, ranked ? score : score / 2, 0);
                    row.Modifiers = "NF";
                    row.BaseScore = score;
                    response.Data.Add(row);
                }
            }
            return Task.FromResult(BeatLeaderApiResult<LeaderboardScoresResponse>.Success(response, System.Net.HttpStatusCode.OK));
        };
        var manager = new BeatLeaderOverlaySessionManager(api,
            new OverlayStateMachine(new OverlayConfig()), new NullOverlayLogger());
        var map = new BeatmapSessionInfo { Hash = "ABCDEF", Mode = "Standard", Difficulty = "ExpertPlus", ActiveModifiers = ["NF"] };
        var cache = (await manager.StartAsync(map, null, default)).Cache ?? throw new Exception("Missing NF cache");
        var initialRequests = api.LeaderboardRequests.Count;
        await SeekAsync(800000, passed + 5);
        await SeekAsync(480000, passed + 28);
        await SeekAsync(814451, passed + 3); // Existing ties stay ahead.
        await SeekAsync(30000, total + 1);
        await SeekAsync(900000, passed + 1);

        async Task SeekAsync(int score, int expected)
        {
            var state = new BeatmapRunState
            {
                CurrentScore = score / 2, CurrentModifiedScore = score / 4, SongProgressRatio = .5,
                Accuracy = (double)score / maxScore, ActiveModifiers = map.ActiveModifiers, IsFailedWithNoFail = true
            };
            while (true)
            {
                var update = manager.Update(state);
                if (update.Projection?.ProjectedRank == expected && update.ViewModel.RankText == $"#{expected}"
                    && cache.ScoresByRank.ContainsKey(Math.Min(total, expected))) return;
                if (api.LeaderboardRequests.Count - initialRequests >= 2 || !await manager.TryFetchSuggestedPageAsync(update, default))
                    throw new Exception($"BeatLeader ranked={ranked} failed NF stalled at {update.ViewModel.RankText}, expected #{expected}.");
            }
        }
    }

    private static async Task CheckOnlyFailedScoresAsync()
    {
        var api = new FakeBeatLeaderApiClient();
        var page = new LeaderboardScoresResponse
        {
            Metadata = new LeaderboardMetadata { Page = 1, Total = 2, ItemsPerPage = 10 },
            Container = new LeaderboardContainer { LeaderboardId = "nf", MaxScore = 1000000 },
            Data = { Row(1, 850000, 0), Row(2, 700000, 0) }
        };
        api.Pages[1] = page;
        var song = new BeatLeaderSongResponse();
        song.Difficulties.Add(new BeatLeaderMapDifficultyDto
        {
            DifficultyName = "ExpertPlus", ModeName = "Standard", Status = 3,
            ExtraData = new Dictionary<string, JToken> { ["modifierValues"] = JObject.Parse("""{"nf":-1}""") }
        });
        api.SongHandler = () => Task.FromResult(BeatLeaderApiResult<BeatLeaderSongResponse>.Success(song, System.Net.HttpStatusCode.OK));
        var manager = new BeatLeaderOverlaySessionManager(api,
            new OverlayStateMachine(new OverlayConfig()), new NullOverlayLogger());
        var map = new BeatmapSessionInfo { Hash = "ABCDEF", Mode = "Standard", Difficulty = "ExpertPlus", ActiveModifiers = ["NF"] };
        var cache = (await manager.StartAsync(map, null, default)).Cache ?? throw new Exception("Missing NF-only cache");
        cache.ApplyScannedPage(page);
        var result = manager.Update(new BeatmapRunState
        {
            CurrentScore = 400000, CurrentModifiedScore = 200000, Accuracy = .8, SongProgressRatio = .5,
            ActiveModifiers = map.ActiveModifiers, IsFailedWithNoFail = true
        }).Projection;
        if (!cache.Ranked || result?.ProjectedPp != 0 || result.ProjectedFinalScore != 800000 || result.ProjectedRank != 2)
            throw new Exception("A zero-PP page must retain the ranked NF score tie-breaker.");
    }

    private static async Task CheckAsync(int? realm, bool ranked, string mods,
        int before, int failed, double? beforePp, double? failedPp, bool custom = false)
    {
        var source = realm.HasValue ? "ScoreSaber" : "BeatLeader";
        var api = new FakeBeatLeaderApiClient { SourceNameValue = source };
        var byPp = ranked && realm == null;
        var values = JObject.Parse("""{"fs":0.2,"gn":0.04,"nb":-0.2,"sc":-0.5}""");
        if (custom) values["nf"] = -0.375;
        api.Pages[1] = new LeaderboardScoresResponse
        {
            Metadata = new LeaderboardMetadata { Page = 1, Total = 3, ItemsPerPage = 3 },
            Container = new LeaderboardContainer
            {
                LeaderboardId = "mods", SourceName = source, RealmId = realm, Ranked = ranked,
                RankByPp = byPp, PositiveModifiers = custom, MaxScore = 1000000, Stars = 10.685333512,
                ExtraData = new Dictionary<string, JToken> { ["modifierValues"] = values },
                ScoreSaberModifierValues = new Dictionary<string, double> { ["FS"] = .08 }
            },
            Data =
            {
                Row(1, 800000, byPp ? 800 : 0),
                Row(2, byPp ? 950000 : 600000, 0),
                Row(3, 300000, 0)
            }
        };
        var manager = new BeatLeaderOverlaySessionManager(api,
            new OverlayStateMachine(new OverlayConfig()), new NullOverlayLogger());
        var map = new BeatmapSessionInfo
        {
            Hash = "ABCDEF", Mode = "Standard", Difficulty = "Expert", ActiveModifiers = mods.Split(',')
        };
        var cache = (await manager.StartAsync(map, null, default)).Cache ?? throw new Exception("Missing test cache");
        cache.Curve = realm switch
        {
            null => PpCurve.ParseBeatLeader("""{"points":[[0,0],[1,1000]]}"""),
            1 => PpCurve.ParseScoreSaber("""{"curve":[[0,0],[1,1]]}""", 1),
            _ => PpCurve.ParseScoreSaber("""{"curve":[[0,0],[1,1]],"maxPP":450}""", 2)
        };
        Check(false, before, beforePp);
        Check(true, failed, failedPp);
        Check(true, failed, failedPp);
        Check(false, before, beforePp);
        Check(true, failed, failedPp);
        if (!ranked)
        {
            await manager.StartAsync(map, null, default);
            Check(false, before, beforePp);
            Check(true, failed, failedPp);
        }

        void Check(bool failedNow, int score, double? pp)
        {
            var result = manager.Update(new BeatmapRunState
            {
                CurrentScore = 450000, CurrentModifiedScore = failedNow ? 225000 : 450000,
                Accuracy = .9, SongProgressRatio = .5, ActiveModifiers = map.ActiveModifiers,
                IsFailedWithNoFail = failedNow
            }).Projection;
            var expectedRank = byPp ? (failedNow ? 3 : 1) : score > 800000 ? 1 : score > 600000 ? 2 : score > 300000 ? 3 : 4;
            if (result?.ProjectedFinalScore != score || result.ProjectedRank != expectedRank
                || Math.Abs((result.ProjectedPp ?? -1) - (pp ?? -1)) > .0001)
                throw new Exception($"{source} realm {realm} {mods} failed={failedNow} expected {score}/#{expectedRank}/{pp}pp, got {result?.ProjectedFinalScore}/#{result?.ProjectedRank}/{result?.ProjectedPp}pp");
        }
    }

    private static BeatLeaderScoreDto Row(int rank, int score, double pp) => new()
    {
        Id = rank, Rank = rank, ModifiedScore = score, Pp = pp,
        Player = new BeatLeaderPlayerDto { Id = rank.ToString(), Name = $"Player {rank}" }
    };
}
