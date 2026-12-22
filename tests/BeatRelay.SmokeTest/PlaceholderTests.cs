using BeatRelay.BeatLeader;
using BeatRelay.Config;
using BeatRelay.Ranking;
using BeatRelay.UI;

internal static class PlaceholderTests
{
    public static void Run()
    {
        var config = new OverlayConfig
        {
            CollapsedShowPp = true,
            ExpandedShowPp = false,
            ExpandedShowModifiers = false
        };
        var activeModifiers = new[] { "Super Fast Song", "No Fail", "disappearing arrows" };
        foreach (var source in new[] { "BeatLeader", "ScoreSaber" })
        {
            var ppColumn = source == "BeatLeader" ? 4 : 5;
            var unknown = GameplayEntrance.CreateView(config, source, activeModifiers);
            var unrankedCache = Cache(source, ranked: false, supportsPp: false);
            var unranked = GameplayEntrance.CreateView(config, source, activeModifiers, unrankedCache);
            var rankedCache = Cache(source, ranked: true, supportsPp: true);
            var ranked = GameplayEntrance.CreateView(config, source, activeModifiers, rankedCache);

            if (LocalFields(config, unknown)[ppColumn].Length != 0 || LocalFields(config, unranked)[ppColumn].Length != 0)
                throw new Exception($"{source} must hide the PP placeholder until PP support is confirmed.");

            var gameplayFields = LocalFields(config, ranked);
            if (!gameplayFields[ppColumn].Contains("---.--pp", StringComparison.Ordinal)
                || !gameplayFields[2].Contains(">SF,DA<", StringComparison.Ordinal)
                || ranked.Rows.Any(row => !row.IsLocalPlayer && row.Modifiers.Length != 0))
                throw new Exception($"{source} must show the PP placeholder and applicable local modifiers.");

            var failed = new OverlayViewModel { SourceName = source, NoFailPenaltyActive = true };
            var local = new OverlayRowViewModel { Rank = 12, IsLocalPlayer = true, Modifiers = "NF" };
            if (!LeaderboardRowStyle.Fields(config, failed, local, false)[2].Contains(">NF<"))
                throw new Exception($"{source} must show the No Fail penalty in Gameplay by default.");
            var disabled = new OverlayConfig { CollapsedShowModifiers = false };
            if (LeaderboardRowStyle.Fields(disabled, failed, local, false)[2].Length != 0)
                throw new Exception($"{source} should honor a saved opt-out.");
            var breakFields = LocalFields(config, ranked, expanded: true);
            if (breakFields[ppColumn].Length != 0 || breakFields[2].Length != 0)
                throw new Exception($"{source} entrance fields must respect Gameplay and Breaks toggles.");
        }
    }

    private static string[] LocalFields(OverlayConfig config, OverlayViewModel view, bool expanded = false) =>
        LeaderboardRowStyle.Fields(config, view, view.Rows.Single(row => row.IsLocalPlayer), expanded);

    private static LeaderboardSessionCache Cache(string source, bool ranked, bool supportsPp)
    {
        var cache = new LeaderboardSessionCache("hash", "ExpertPlus", "Standard");
        cache.ApplyPage(new LeaderboardScoresResponse
        {
            Metadata = new LeaderboardMetadata { Page = 1, ItemsPerPage = 10 },
            Container = new LeaderboardContainer
            {
                SourceName = source,
                LeaderboardId = "100",
                Ranked = ranked,
                SupportsPp = supportsPp
            }
        });
        return cache;
    }
}
