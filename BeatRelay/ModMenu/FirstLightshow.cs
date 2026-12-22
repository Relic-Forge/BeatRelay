#if NETFRAMEWORK
using System;
using System.Collections.Generic;
using BeatRelay.UI;
using UnityEngine;

namespace BeatRelay.ModMenu;

// Only the scenery detached into BeatRelay's preview is touched. Cache the
// native fixture hierarchy while inactive, before removing gameplay scripts.
internal sealed class FirstLightshow
{
    private static readonly Color Red = new(1f, 0.035f, 0.075f);
    private static readonly Color Blue = new(0.02f, 0.63f, 1f);
    private readonly List<(Transform Pivot, float Depth, bool Inner, float RestAngle, TubeBloomPrePassLight[] Tubes)> rings = new();
    private readonly List<(Transform Pivot, Quaternion RestPose, float Depth, float Side, bool Rear, TubeBloomPrePassLight[] Tubes)> lasers = new();
    private readonly List<(TubeBloomPrePassLight Tube, Color Hue, bool Horizon)> scenery = new();
    private float lastProgress = -1f;

    public FirstLightshow(Transform visuals)
    {
        foreach (Transform root in visuals)
        {
            if (root.name.StartsWith("RotatingLasersPair", StringComparison.Ordinal))
            {
                // Four pairs along the lane at 35, 40, 45 and 50 metres.
                var depth = Mathf.InverseLerp(35f, 50f, root.localPosition.z);
                AddLaser(root.Find("BaseL"), depth, -1f, false);
                AddLaser(root.Find("BaseR"), depth, 1f, false);
            }
            else if (root.name.StartsWith("DoubleColorLaser", StringComparison.Ordinal))
            {
                // The rear fan is ordered by depth, not the suffix in the scene.
                var depth = Mathf.InverseLerp(50f, 90f, root.localPosition.z);
                AddLaser(root, depth, Mathf.Sign(root.localPosition.x), true);
            }
            else if (root.name != "SmallTrackLaneRings" && root.name != "BigTrackLaneRings")
            {
                foreach (var tube in root.GetComponentsInChildren<TubeBloomPrePassLight>(true))
                    scenery.Add((tube, tube.color, root.name == "FrontLights"));
            }
        }
    }

    private void AddLaser(Transform pivot, float depth, float side, bool rear)
    {
        if (pivot == null) return;
        lasers.Add((pivot, pivot.localRotation, depth, side, rear,
            pivot.GetComponentsInChildren<TubeBloomPrePassLight>(true)));
    }

    public void AddRing(Transform pivot, bool inner, int index, int count)
    {
        var depth = index / Mathf.Max(1f, count - 1);
        var rest = 45f + (inner ? index * 5f : 0f);
        var tubes = inner ? Array.Empty<TubeBloomPrePassLight>()
            : pivot.GetComponentsInChildren<TubeBloomPrePassLight>(true);
        rings.Add((pivot, depth, inner, rest, tubes));
    }

    public void Apply(PositionStageMotion cue, float progress)
    {
        // Stop updating all 45 rings once the tunnel has settled.
        if (lastProgress != progress)
        {
            foreach (var ring in rings)
            {
                var angle = ring.RestAngle + cue.RingOffset(ring.Depth, ring.Inner);
                ring.Pivot.localRotation = Quaternion.Euler(0f, 0f, angle);
                if (ring.Tubes.Length == 0) continue;
                var intensity = cue.RingIntensity(ring.Depth);
                foreach (var tube in ring.Tubes) SetLight(tube, Blue, intensity);
            }
            lastProgress = progress;
        }

        foreach (var fixture in lasers)
        {
            float intensity;
            if (fixture.Rear)
            {
                var rear = cue.Rear(fixture.Depth);
                fixture.Pivot.localRotation = Quaternion.Euler(0f, rear.Yaw * fixture.Side, 0f) * fixture.RestPose;
                intensity = rear.Intensity;
            }
            else
            {
                var pair = cue.Pair(fixture.Depth);
                fixture.Pivot.localRotation = fixture.RestPose *
                    Quaternion.Euler(0f, pair.Yaw * fixture.Side, pair.Tilt * fixture.Side);
                intensity = pair.Intensity;
            }

            // Opposite banks trade sides so each crossover has both colors.
            var warm = (fixture.Side < 0f) != fixture.Rear;
            var hue = warm ? Color.Lerp(Blue, Red, cue.RedMix) : Blue;
            foreach (var tube in fixture.Tubes) SetLight(tube, hue, intensity);
        }
        foreach (var light in scenery)
            SetLight(light.Tube, light.Hue, light.Horizon ? cue.HorizonIntensity : cue.RailIntensity);
    }

    private static void SetLight(TubeBloomPrePassLight tube, Color color, float intensity)
    {
        color.a = intensity;
        if (tube.color != color) tube.color = color;
    }
}
#endif
