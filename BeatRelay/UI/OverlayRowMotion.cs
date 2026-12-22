using System;
using BeatRelay.Config;

namespace BeatRelay.UI;

// Keep a continuous weight per preview slot. A second click starts from the
// current weights, even if the first change hasn't settled yet.
public sealed class OverlayRowMotion
{
    private readonly float[] weights = new float[OverlayConfig.MaxVisiblePlayerCount];
    private readonly float[] starts = new float[OverlayConfig.MaxVisiblePlayerCount];
    private readonly OverlayExpansionTransition clock = new();
    private int target = -1;
    private int local;
    private float startCenter;
    public float Center { get; private set; }
    public float Count { get; private set; }
    public float Above { get; private set; }
    public float Weight(int i) => i >= 0 && i < weights.Length ? weights[i] : 0f;
    public void Reset() => target = -1;

    public bool Advance(OverlayRowWindow window, double delta)
    {
        if (target < 0 || local != window.Local)
        {
            local = window.Local;
            target = window.Count;
            Center = target / 2;
            Count = target;
            Above = window.Above;
            for (var i = 0; i < weights.Length; i++) weights[i] = window.Contains(i) ? 1f : 0f;
            clock.Reset(1);
            return true;
        }
        if (target != window.Count)
        {
            target = window.Count;
            startCenter = Center;
            Array.Copy(weights, starts, weights.Length);
            clock.Reset(0);
        }
        if (clock.Value >= 1d) return false;
        var t = (float)clock.Advance(1, delta, weights.Length);
        Center = startCenter + (target / 2 - startCenter) * t;
        Count = Above = 0;
        for (var i = 0; i < weights.Length; i++)
        {
            var end = window.Contains(i) ? 1f : 0f;
            var order = end > starts[i] ? i : weights.Length - 1 - i;
            weights[i] = starts[i] + (end - starts[i]) * clock.RowProgress(order);
            Count += weights[i];
            if (i < local) Above += weights[i];
        }
        return true;
    }

    public const float EntranceOffset = -1.5f;

    public static float Entrance(float progress, int index, int count)
    {
        if (progress >= 1f) return 1f;
        if (progress <= 0f) return 0f;
        const double stagger = 0.08d;
        var duration = GameplayEntrance.Duration - stagger * (count - 1);
        var t = (progress * GameplayEntrance.Duration - stagger * index) / duration;
        if (t <= 0d) return 0f;
        if (t >= 1d) return 1f;
        return (float)((1d - (1d + 6d * t) * Math.Exp(-6d * t)) / (1d - 7d * Math.Exp(-6d)));
    }
}
