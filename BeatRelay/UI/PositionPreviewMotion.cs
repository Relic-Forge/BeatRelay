using System;

namespace BeatRelay.UI;

// Negative time is the lobby side of the handoff. From zero to one the
// existing lightshow plays on its own clock, independently of overlay easing.
public sealed class PositionPreviewMotion
{
    public const float Duration = 1.0f;
    public const float ReturnDuration = 0.62f;
    public const float Hold = 3.5f;
    public const float SelectionDuration = 0.45f;
    public const float LobbyFade = 0.22f;
    private float phase = -LobbyFade;
    private float remaining;
    private bool returning;
    private float startTravel;
    private float startPhase = -LobbyFade;

    public event Action? PinnedChanged;
    public bool Pinned { get; private set; }
    public bool Requested => remaining > 0f;

    public float Progress => Math.Max(0f, phase);
    public bool ShowingStage => phase > 0f || (phase == 0f && !returning);
    public bool Finished => phase <= -LobbyFade;
    public float BackdropOpacity { get; private set; }
    public float Travel { get; private set; }
    public float Elapsed { get; private set; }
    public float ExitBlend { get; private set; }

    public void Advance(bool selecting, float deltaTime)
    {
        var onStage = ShowingStage;
        if (Pinned || (selecting && Requested)) remaining = Hold;
        else if (phase == 1f) remaining = Math.Max(0f, remaining - deltaTime);

        var nextReturning = remaining <= 0f;
        if (returning != nextReturning)
        {
            returning = nextReturning;
            startPhase = phase;
            startTravel = Travel;
        }

        Elapsed += deltaTime;
        ExitBlend = Clamp(ExitBlend + (returning ? 1f : -1f) * deltaTime / 0.18f);
        var duration = onStage ? (returning ? ReturnDuration : Duration) : 1f;
        var next = phase + (returning ? -deltaTime : deltaTime) / duration;
        phase = Math.Max(-LobbyFade, Math.Min(1f, next));

        // Native scenery is switched with SetActive. Always cover that exact
        // frame, including when a long frame skips across phase zero.
        if (onStage != ShowingStage)
            phase = 0f;
        BackdropOpacity = 1f - Ease(Math.Abs(phase) / (ShowingStage ? 0.20f : LobbyFade));

        if (returning)
        {
            // An interrupted entrance has less time left before the lobby takes over.
            var span = Math.Min(0.87f, startPhase + LobbyFade);
            Travel = span <= 0f ? 0f : startTravel * (1f - Exponential((startPhase - phase) / span));
        }
        else
        {
            var begin = Math.Max(startPhase, -0.09f);
            var span = Math.Min(0.94f, Math.Max(0.01f, 1f - begin));
            Travel = startTravel + (1f - startTravel) * Exponential((phase - begin) / span);
        }
    }

    public void Begin() => remaining = Hold;

    public void ExtendIfActive()
    {
        if (Requested) Begin();
    }

    public void TogglePin()
    {
        Pinned = !Pinned;
        remaining = Pinned ? Hold : 0f;
        PinnedChanged?.Invoke();
    }

    public void DismissAutomatic()
    {
        if (!Pinned) remaining = 0f;
    }

    public void Reset()
    {
        remaining = 0f;
        startPhase = phase = -LobbyFade;
        startTravel = Travel = Elapsed = ExitBlend = BackdropOpacity = 0f;
        returning = false;
        if (Pinned)
        {
            Pinned = false;
            PinnedChanged?.Invoke();
        }
    }

    // A critically damped exponential gives the overlay a short acceleration
    // and a long, soft landing. Normalize to stop exactly on the destination.
    public static float Exponential(float t)
    {
        if (t <= 0f) return 0f;
        if (t >= 1f) return 1f;
        const double speed = 7.5;
        var x = speed * t;
        return (float)((1d - (1d + x) * Math.Exp(-x)) / (1d - (1d + speed) * Math.Exp(-speed)));
    }

    private static float Clamp(float t) => Math.Max(0f, Math.Min(1f, t));

    public static float Ease(float t)
    {
        t = Clamp(t);
        return t * t * (3f - 2f * t);
    }
}
