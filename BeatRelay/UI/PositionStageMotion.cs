using System;
using static BeatRelay.UI.PositionPreviewMotion;

namespace BeatRelay.UI;

// One clock for the tunnel, fixtures and HUD. Depth runs from the nearest
// fixture (0) to the horizon (1) within each bank.
public readonly struct PositionStageMotion
{
    public const float Start = 0.025f;

    private readonly float time;
    private readonly float exit;
    private readonly float accent;
    private readonly float idle;
    public readonly float HudOpacity;
    public readonly float RailIntensity;
    public readonly float HorizonIntensity;
    public readonly float RedMix;

    public PositionStageMotion(float progress, float elapsed, float exitBlend)
    {
        time = progress;
        exit = Ease(exitBlend);
        accent = 1f - exit;
        idle = Ease((progress - 0.78f) / 0.22f) * (float)Math.Sin(elapsed * 1.42);
        HudOpacity = Ease((progress - 0.49f) / 0.40f);
        HorizonIntensity = Ease((progress - Start) / 0.12f)
            * (0.48f + 0.48f * Pulse(progress, 0.04f, 0.14f, 0.33f) * accent + 0.04f * idle);
        RailIntensity = Ease((progress - 0.27f) / 0.12f)
            * (0.46f + 0.45f * Pulse(progress, 0.27f, 0.39f, 0.55f) * accent + 0.035f * idle);
        RedMix = Ease((progress - 0.39f) / 0.19f) * (0.80f + 0.20f * accent);
    }

    private static float Pulse(float t, float start, float peak, float end) =>
        t < peak ? Ease((t - start) / (peak - start)) : Ease((end - t) / (end - peak));

    // The light runs towards the player. The mechanical twist answers it
    // in the opposite direction, with a small overshoot before locking.
    public float RingIntensity(float depth)
    {
        var arrival = time - (0.08f + 0.23f * (1f - depth));
        return Ease(arrival / 0.07f) * (0.42f + accent *
            (0.54f * Pulse(arrival, 0f, 0.07f, 0.22f) + 0.26f * Pulse(time - depth * 0.12f, 0.50f, 0.63f, 0.78f)));
    }

    public float RingOffset(float depth, bool inner)
    {
        var t = time - 0.25f - 0.27f * depth - (inner ? 0f : 0.035f);
        var turn = 1f - Ease(t / 0.33f);
        var settle = Pulse(t, 0.24f, 0.32f, 0.435f) * accent;
        return inner ? 146f * turn - 6f * settle : -104f * turn + 4f * settle;
    }

    // The First's BaseL/R pivot around local Y. Each laser already inclines
    // towards the lane, so passing 90 degrees opens the pair outwards.
    public (float Yaw, float Tilt, float Intensity) Pair(float depth)
    {
        var t = time - 0.095f * (1f - depth);
        var open = Ease((t - 0.16f) / 0.27f);
        var cross = Ease((t - 0.43f) / 0.22f);
        var settle = Ease((t - 0.65f) / 0.25f);
        var spread = 38f * depth;
        var yaw = 54f + 76f * open - 142f * cross + (19f + spread) * settle;
        var tilt = -12f + 24f * open - 19f * cross + (2f + 12f * depth) * settle;
        // Fold into the distance on the way back instead of replaying the hit.
        yaw += (78f - yaw) * exit * (1f - settle);
        tilt *= 1f - exit * (1f - settle);
        var intensity = Ease((t - 0.16f) / 0.12f) *
            (0.42f + accent * (0.25f * Pulse(t, 0.19f, 0.36f, 0.50f)
            + 0.46f * Pulse(t, 0.47f, 0.63f, 0.85f)) + 0.035f * idle);
        return (yaw + 4.5f * idle, tilt, intensity);
    }

    // Back fixtures have opposed beam halves on one transform. Keep the
    // native forward pitch and swing each assembly once, around stage up.
    public (float Yaw, float Intensity) Rear(float depth)
    {
        var t = time - (1f - depth) * 0.12f;
        var fan = Ease((t - 0.12f) / 0.31f);
        var cross = Ease((t - 0.43f) / 0.20f);
        var settle = Ease((t - 0.63f) / 0.24f);
        var yaw = -23f + 42f * fan - 61f * cross + (27f + 25f * depth) * settle;
        yaw += (-23f - yaw) * exit * (1f - settle);
        var intensity = Ease((t - 0.04f) / 0.10f) *
            (0.35f + accent * (0.42f * Pulse(t, 0.04f, 0.16f, 0.34f)
            + 0.43f * Pulse(t, 0.45f, 0.63f, 0.82f)) - 0.03f * idle);
        return (yaw - 3f * idle, intensity);
    }
}
