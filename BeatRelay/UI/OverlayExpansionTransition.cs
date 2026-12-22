using System;
using BeatRelay.Config;

namespace BeatRelay.UI;

public sealed class OverlayExpansionTransition
{
    // BeatLeader's AbstractScoresTable starts rows 16 ms apart. AbstractScoreRow
    // lerps toward its goal at 12/s. Integrate that decay in real time so the
    // timing remains consistent across headsets and while the game is paused.
    public const double RowDelay = 0.016d;
    public const double DurationSeconds = 0.40d;
    private const double RowDuration = DurationSeconds - (OverlayConfig.MaxVisiblePlayerCount - 1) * RowDelay;
    private static readonly double Normalizer = 1d - Math.Exp(-12d * RowDuration);
    private readonly double[] rowStarts = new double[OverlayConfig.MaxVisiblePlayerCount];
    private readonly double[] rowValues = new double[OverlayConfig.MaxVisiblePlayerCount];
    private double start;
    private double target;
    private double elapsed;
    public double Value { get; private set; }

    public void Reset(double value)
    {
        Value = start = target = Clamp01(value);
        elapsed = DurationSeconds;
        for (var i = 0; i < rowValues.Length; i++) rowValues[i] = rowStarts[i] = Value;
    }

    public float RowProgress(int index) =>
        (float)(index >= 0 && index < rowValues.Length ? rowValues[index] : Value);

    public double Advance(double nextTarget, double unscaledDeltaTime, int rowCount = 1)
    {
        nextTarget = Clamp01(nextTarget);
        if (nextTarget != target)
        {
            Array.Copy(rowValues, rowStarts, rowValues.Length);
            start = Value;
            target = nextTarget;
            elapsed = 0d;
        }

        if (double.IsNaN(unscaledDeltaTime) || unscaledDeltaTime <= 0d || Value == target)
        {
            return Value;
        }

        elapsed = Math.Min(DurationSeconds, elapsed + unscaledDeltaTime);
        var last = Math.Max(0, Math.Min(rowCount, rowValues.Length) - 1);
        var opening = target > start;
        for (var i = 0; i < rowValues.Length; i++)
        {
            var order = i > last ? 0 : opening ? i : last - i;
            var time = Math.Max(0d, elapsed - order * RowDelay);
            var t = (1d - Math.Exp(-12d * time)) / Normalizer;
            rowValues[i] = time >= RowDuration - 1e-9d ? target : rowStarts[i] + (target - rowStarts[i]) * t;
        }

        // Let the panel follow the wave, keeping the final frame until all rows settle.
        var duration = RowDuration + last * RowDelay;
        var blend = (1d - Math.Exp(-12d * elapsed)) / (1d - Math.Exp(-12d * duration));
        Value = elapsed >= duration - 1e-9d ? target : start + (target - start) * blend;
        return Value;
    }

    public static bool IsInProgress(double current, double target)
    {
        return Clamp01(current) != Clamp01(target);
    }

    private static double Clamp01(double value)
    {
        if (double.IsNaN(value) || value <= 0d)
        {
            return 0d;
        }

        if (value >= 1d || double.IsPositiveInfinity(value))
        {
            return 1d;
        }

        return value;
    }
}
