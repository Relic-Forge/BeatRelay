using BeatRelay.Config;
using BeatRelay.UI;

internal static class GameplayEntranceTests
{
    public static void Run()
    {
        PlaceholderTests.Run();
        var clock = new GameplayEntrance();
        if (clock.Advance(.01, false, 0, 10) != 0 || clock.Advance(.01, false, 9, 10) != 0)
            throw new Exception("A long intro must wait for the first note.");
        var halfway = clock.Advance(.01, false, 9.45, 10);
        if (Math.Abs(halfway - .5f) > 1e-4 || clock.Advance(20, true, 10, 10) != halfway
            || clock.Advance(.01, false, 9.85, 10) != 1 || clock.Advance(.01, false, 0, 10) != 1)
            throw new Exception("Entrance must freeze on pause, finish before the first note and ignore backward seeks.");
        foreach (var note in new[] { 0d, .01d, .2d, .3d })
            if (new GameplayEntrance().Advance(.01, false, -1, note) != 1)
                throw new Exception("Immediate notes must bypass the entrance even during preroll.");
        if (new GameplayEntrance().Advance(.01, false, 12, 10) != 1
            || new GameplayEntrance().Advance(.01, false, 9.9, 10) != 1)
            throw new Exception("Late starts must bypass the entrance.");
        if (OverlayRowMotion.Entrance(.1f, 1, 2) > 1e-6f
            || Math.Abs(OverlayRowMotion.Entrance(.45f, 0, 2) - .815f) > .001f
            || Math.Abs(OverlayRowMotion.Entrance(.55f, 1, 2) - .815f) > .001f)
            throw new Exception("Visible rows must glide 80 ms apart.");
        var restart = new GameplayEntrance();
        if (restart.Advance(.01, false, 0, .6) != 0 || restart.Advance(.01, false, .45, .6) != 1)
            throw new Exception("Restart must fit the entrance into a short intro.");
        var fallback = new GameplayEntrance();
        if (fallback.Advance(10, true, null, null) != 0 || fallback.Advance(.6, false, null, null) != 1)
            throw new Exception("Missing timeline must not block the entrance.");
        foreach (var source in new[] { "BeatLeader", "ScoreSaber" })
        {
            var config = new OverlayConfig();
            var view = GameplayEntrance.CreateView(config, source);
            if (view.Rows.Count != config.BufferedPlayerCount || view.Rows.Count(row => row.IsLocalPlayer) != 1
                || view.Rows.Any(row => row.Accuracy.HasValue || row.Score.HasValue
                    || LeaderboardRowStyle.Fields(config, view, row, true)[0] != "?"))
                throw new Exception($"{source} entrance must preserve the row layout without projecting a score.");
        }
    }
}
