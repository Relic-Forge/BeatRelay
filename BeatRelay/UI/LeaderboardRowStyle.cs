using System;
using System.Globalization;
using System.Linq;
using BeatRelay.BeatLeader;
using BeatRelay.Config;
using BeatRelay.ScoreSaber;

namespace BeatRelay.UI;

// Both renderers and the settings preview consume the same six columns.
// Names are plain text. Only the four stat columns contain markup.
public static class LeaderboardRowStyle
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly char[] ModSeparators = { ',', ';', ' ', '+' };

    public static bool IsScoreSaber(OverlayViewModel model) =>
        string.Equals(model.SourceName, "ScoreSaber", StringComparison.OrdinalIgnoreCase);

    public static bool ShowPp(OverlayConfig config, OverlayViewModel model, bool expanded) =>
        model.SupportsPp && config.GetShowPp(expanded) && (model.IsRanked || IsScoreSaber(model));

    // ScoreSaber 3.5.4 LeaderboardScoreRowView / StatChip and BeatLeader 0.10 ScoreRow.
    // Normalize both providers' UI units to the rank/name font size for desktop and world TMP.
    public const float BodySize = 3.4f;
    public const float ScoreSaberWashAlpha = 0.10f;
    public const float BeatLeaderWashAlpha = 0.30f;
    public static float RowPitch(bool ss) => (ss ? 6.6f : 5.2f) / BodySize;
    public static float HighlightFraction(bool ss) => ss ? (6.6f - 2f * 0.4f) / 6.6f : 1f;
    public static float NameGap(bool ss) => (ss ? 1.1f : 1.3f) / BodySize;
    public static float StatGap(bool ss) => (ss ? 1.5f : 1.3f) / BodySize;
    public static float StatScale(bool ss) => ss ? 3.25f / BodySize : 1f;
    public static string NameSample(bool ss) => ss ? "Player 8888" : "Player 888";

    // BeatLeader sizes columns to visible rows. ScoreSaber uses fixed slots for numeric stats.
    // Neither overlay reserves unused leading digits in the rank column.
    public static float MinimumWidth(bool ss, int column) => !ss ? 0f : column switch
    {
        3 => 10.6f / BodySize,
        4 => 8.6f / BodySize,
        5 => 10f / BodySize,
        _ => 0f
    };

    public static bool CenterColumn(bool ss, int column) =>
        ss ? column == 2 : column == 0 || column == 3 || column == 4;

    // Modifier type is 2.95 relative to 3.25 for ScoreSaber, 2.4 relative to 3.4 for BeatLeader.
    private static readonly string ScoreSaberModifierSize = (295f / 3.25f).ToString("0.###", Invariant);
    private static readonly string BeatLeaderModifierSize = (240f / BodySize).ToString("0.###", Invariant);

    public static string[] Fields(OverlayConfig config, OverlayViewModel model, OverlayRowViewModel row, bool expanded)
    {
        var ss = IsScoreSaber(model);
        var fields = new[] { "", "", "", "", "", "" };
        fields[0] = row.Rank == -1 ? "?" : ss ? "#" + row.Rank.ToString("N0", Invariant)
            : row.Rank.ToString(Invariant);
        if (config.GetShowNames(expanded))
        {
            var name = string.IsNullOrWhiteSpace(row.PlayerName)
                ? (row.IsLocalPlayer ? model.DisplayName : "Unknown Player") : row.PlayerName.Trim();
            if (name.Length > 15)
            {
                var elements = new StringInfo(name);
                if (elements.LengthInTextElements > 15)
                    name = elements.SubstringByTextElements(0, 12) + "...";
            }
            fields[1] = name;
        }

        if (config.GetShowModifiers(expanded) && !string.IsNullOrWhiteSpace(row.Modifiers))
        {
            var codes = row.Modifiers.Split(ModSeparators, StringSplitOptions.RemoveEmptyEntries);
            var mods = ss ? ScoreSaberModifierPolicy.GetDisplayModifiers(codes, true)
                : BeatLeaderModifierPolicy.GetDisplayModifiers(codes, model.NoFailPenaltyActive || !row.IsLocalPlayer);
            // API-supplied modifier tokens must never become TMP markup.
            var text = string.Join(",", mods.Where(m => m.Length <= 6 && m.All(char.IsLetterOrDigit)));
            if (text.Length != 0)
                fields[2] = Tint(ss ? "#3EACE3" : "#999999", $"<size={(ss ? ScoreSaberModifierSize : BeatLeaderModifierSize)}%>{text}</size>");
        }

        if (row.Rank == -1)
        {
            // Reserve the familiar columns without inventing a starting score.
            if (config.GetShowAccuracy(expanded)) fields[ss ? 4 : 3] = Tint("#9CA8BC", "--.--%");
            if (ShowPp(config, model, expanded)) fields[ss ? 5 : 4] = Tint("#9CA8BC", "---.--pp");
            if (config.GetShowScore(expanded)) fields[ss ? 3 : 5] = Tint("#9CA8BC", "--- ---");
            return fields;
        }

        if (config.GetShowAccuracy(expanded) && row.Accuracy is double accuracy && !double.IsNaN(accuracy))
        {
            var ratio = Math.Min(1d, Math.Max(0d, accuracy > 1.0001d ? accuracy / 100d : accuracy));
            var percent = (ratio * 100d).ToString("0.00", Invariant);
            fields[ss ? 4 : 3] = ss ? Tint("#E5B80B", percent + "%")
                : Tint(AccuracyColor(ratio), percent + "<size=70%>%</size>");
        }

        if (ShowPp(config, model, expanded) && !string.IsNullOrWhiteSpace(row.ValueText))
        {
            var pp = row.ValueText;
            if (pp.EndsWith("pp", StringComparison.OrdinalIgnoreCase) &&
                double.TryParse(pp.Substring(0, pp.Length - 2), NumberStyles.Number, Invariant, out var value))
            {
                fields[ss ? 5 : 4] = ss ? Tint("#847BFF", value.ToString("N2", Invariant) + "pp")
                    : Tint("#B856FF", value.ToString("F2", Invariant) + "<size=70%>pp</size>");
            }
            else fields[ss ? 5 : 4] = Tint("#9CA8BC", "--");
        }

        if (config.GetShowScore(expanded) && (row.Score ?? (row.IsLocalPlayer ? model.ProjectedScore : null)) is int score)
        {
            var text = score.ToString("N0", Invariant);
            fields[ss ? 3 : 5] = Tint(ss ? "#F4F6FA" : "#FFFFFF", ss ? text : text.Replace(',', ' '));
        }

        return fields;
    }

    private static string Tint(string color, string text) => $"<color={color}>{text}</color>";

    private static string AccuracyColor(double ratio)
    {
        var t = Math.Pow(ratio, 14d);
        int Channel(double low, double high) => (int)Math.Round(255d * (low + (high - low) * t));
        return $"#{Channel(.93, 1):X2}{Channel(1, .39):X2}{Channel(.62, .28):X2}";
    }
}
