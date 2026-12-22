namespace BeatRelay.ModMenu;

public static class LeaderboardNotice
{
    public static string? Message(bool beatLeaderEnabled, bool scoreSaberEnabled)
    {
        if (beatLeaderEnabled && scoreSaberEnabled) return null;
        var missing = beatLeaderEnabled ? "ScoreSaber"
            : scoreSaberEnabled ? "BeatLeader" : "BeatLeader or ScoreSaber";
        return $"Install or enable {missing} to submit scores. BeatRelay will still work as usual.";
    }
}
