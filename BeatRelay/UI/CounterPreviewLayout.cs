using System;
using System.Globalization;

namespace BeatRelay.UI;

// Counters+ 2.3.11 CanvasUtility anchors are in HUD units, before PositionScale.
// The native score and progress groups each have their own additional offset.
public static class CounterPreviewLayout
{
    public static (float X, float Y) Anchor(string position, int distance, float spacing,
        float width, float height, float comboOffset, float multiplierOffset)
    {
        var step = 0.75f * distance * spacing;
        return position switch
        {
            "BelowCombo" => (-width, 1.15f - comboOffset - step - height),
            "AboveCombo" => (-width, 2.75f + comboOffset + step - height),
            "BelowMultiplier" => (width, 1.05f - multiplierOffset - step - height),
            "AboveMultiplier" => (width, 2.75f + multiplierOffset + step - height),
            "BelowEnergy" => (0, -1.5f - step - height),
            "AboveHighway" => (0, 3.25f + step - height),
            _ => throw new ArgumentException("Unknown Counters+ position", nameof(position))
        };
    }

    public static string Rank(float percent) =>
        percent >= 100 ? "SSS" : percent >= 90 ? "SS" : percent >= 80 ? "S" :
        percent >= 65 ? "A" : percent >= 50 ? "B" : percent >= 35 ? "C" : percent >= 20 ? "D" : "E";

    public static float? PersonalBest(int? score, int? maximum) =>
        score is > 0 && maximum is > 0 && score <= maximum ? 100f * score.Value / maximum.Value : null;

    public static string Progress(string mode, float seconds, float bpm, bool remaining)
    {
        var fraction = remaining ? 0.6f : 0.4f;
        var time = fraction * seconds;
        var whole = (int)time;
        return mode switch
        {
            "Percent" => remaining ? "60%" : "40%",
            "TimeInBeats" => (Math.Round(time * bpm / 15d) / 4d).ToString("F2", CultureInfo.InvariantCulture),
            _ => string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", whole / 60, whole % 60)
        };
    }
}
