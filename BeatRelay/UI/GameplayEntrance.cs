using System;
using System.Collections.Generic;
using BeatRelay.BeatLeader;
using BeatRelay.Config;
using BeatRelay.Ranking;
using BeatRelay.ScoreSaber;

namespace BeatRelay.UI;

// A new clock belongs to each run. It never seeks backwards with a replay.
public sealed class GameplayEntrance
{
    public const double Duration = 0.8d;
    private const double SettleBeforeNote = 0.15d;
    private const double MinimumLead = 0.3d;
    public static bool StartsImmediately(double? firstNoteSeconds) => firstNoteSeconds <= MinimumLead;

    private double elapsed;
    private double? start;
    public float Progress { get; private set; }

    public float Advance(double deltaSeconds, bool paused, double? songSeconds, double? firstNoteSeconds)
    {
        if (paused || Progress >= 1f) return Progress;
        if (StartsImmediately(firstNoteSeconds)) return Progress = 1f;
        if (songSeconds is double now && firstNoteSeconds is double first)
        {
            // Skip instant starts and replay seeks. Short intros can compress the glide.
            if (!start.HasValue && first - now <= MinimumLead) return Progress = 1f;
            var finish = first - SettleBeforeNote;
            if (now >= finish) return Progress = 1f;
            start ??= Math.Max(now, finish - Duration);
            var fraction = (now - start.Value) / (finish - start.Value);
            return Progress = Math.Max(Progress, (float)Math.Min(1d, fraction));
        }

        // Give LateUpdate a moment to supply timing. Without it, avoid sliding
        // across a potentially immediate first note.
        elapsed += Math.Max(0d, deltaSeconds);
        if (elapsed >= 0.10d) Progress = 1f;
        return Progress;
    }

    public static OverlayViewModel CreateView(
        OverlayConfig config,
        string source,
        IReadOnlyList<string>? activeModifiers = null,
        LeaderboardSessionCache? cache = null)
    {
        var modifiers = string.Equals(source, "ScoreSaber", StringComparison.OrdinalIgnoreCase)
            ? ScoreSaberModifierPolicy.GetDisplayModifiers(activeModifiers, includeNoFail: false)
            : BeatLeaderModifierPolicy.GetDisplayModifiers(activeModifiers, includeNoFail: false);
        var localModifiers = string.Join(",", modifiers);
        var count = config.BufferedPlayerCount;
        var rows = new OverlayRowViewModel[count];
        for (var i = 0; i < count; i++)
        {
            var local = i == count / 2;
            rows[i] = new OverlayRowViewModel
            {
                Rank = -1,
                IsLocalPlayer = local,
                PlayerName = local ? OverlayStateMachine.PlayerLabel : "--",
                Modifiers = local ? localModifiers : string.Empty
            };
        }
        return new OverlayViewModel
        {
            Mode = config.AlwaysExpand ? OverlayMode.Expanded : OverlayMode.Collapsed,
            SourceName = source,
            IsRanked = cache?.Ranked == true,
            SupportsPp = cache is { SupportsPp: true, LeaderboardId.Length: > 0 },
            DisplayName = OverlayStateMachine.PlayerLabel,
            Rows = rows
        };
    }
}
