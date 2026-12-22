#if NETFRAMEWORK
using BeatRelay.Config;
using BeatRelay.UI;
using UnityEngine;

namespace BeatRelay.BeatSaber;

public sealed partial class InGameOverlayRenderer
{
    private GameObject? previewSkeleton;
    private Texture2D? skeletonTexture;
    private int skeletonKey;

    // One reusable quad for the menu only. No dummy players enter the ranking
    // model, and the pulse changes only material alpha while the request runs.
    private void DrawPreviewSkeleton(OverlayConfig settings, OverlayViewModel model)
    {
        var expanded = model.Mode == OverlayMode.Expanded;
        var count = expanded ? settings.ExpandedVisiblePlayerCount : settings.VisiblePlayerCount;
        var names = settings.GetShowNames(expanded);
        var stats = (settings.GetShowAccuracy(expanded) ? 1 : 0) +
                    (settings.GetShowPp(expanded) ? 1 : 0) +
                    (settings.GetShowScore(expanded) ? 1 : 0);
        var key = count * 16 + stats * 4 + (names ? 2 : 0) + (expanded ? 1 : 0);
        if (previewSkeleton == null)
        {
            previewSkeleton = CreateWorldQuad("Preview loading", worldRoot!.transform, null, Color.white, WorldTextSortingOrder);
            previewSkeleton.SetActive(false);
        }

        if (!previewSkeleton.activeSelf)
        {
            foreach (var container in worldRowContainers!) container.SetActive(false);
            SetActiveIfChanged(worldHighlightObject, false);
            SetActiveIfChanged(worldBackgroundObject, false);
            previewSkeleton.SetActive(true);
        }

        if (count == 0)
        {
            previewSkeleton.transform.localScale = Vector3.zero;
            return;
        }

        if (skeletonTexture == null || skeletonKey != key)
        {
            DestroyTexture(ref skeletonTexture);
            skeletonTexture = BuildSkeletonTexture(count, names, stats, expanded);
            previewSkeleton.GetComponent<MeshRenderer>().sharedMaterial.mainTexture = skeletonTexture;
            skeletonKey = key;
        }

        var em = WorldBodyFontSize * 0.1f;
        var pitch = LeaderboardRowStyle.RowPitch(LeaderboardRowStyle.IsScoreSaber(model));
        var size = em * WorldRowScale;
        var anchorY = -(settings.VisiblePlayerCount / 2 + 0.5f) * em *
                      WorldRowScale * pitch;
        var center = anchorY + (count / 2 - (count - 1) * 0.5f) * size * pitch;
        previewSkeleton.transform.localPosition = new Vector3(0f, center, WorldTextZ);
        previewSkeleton.transform.localScale = new Vector3(size * skeletonTexture.width / 24f, size * pitch * count, 1f);
        var pulse = 0.35f + 0.09f * Mathf.Sin(Time.unscaledTime * 4.5f);
        ApplyWorldQuadColor(previewSkeleton, new Color(0.69f, 0.77f, 0.88f, pulse));
    }

    private static Texture2D BuildSkeletonTexture(int count, bool names, int stats, bool expanded)
    {
        const int rowHeight = 44;
        var valueStart = names ? 164 : 48;
        var width = valueStart + stats * 72;
        var height = count * rowHeight;
        var pixels = new Color32[width * height];
        for (var row = 0; row < count; row++)
        {
            var y = height - rowHeight * row - rowHeight / 2;
            var local = row == count / 2;
            Bar(4, y, 31);
            if (names) Bar(48, y, local ? 42 : 98 - (row * 17 % 38));
            if (expanded || local)
                for (var i = 0; i < stats; i++) Bar(valueStart + i * 72, y, 60);
        }

        var texture = new Texture2D(width, height, TextureFormat.RGBA32, false)
            { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        texture.SetPixels32(pixels);
        texture.Apply(false, true);
        return texture;

        void Bar(int left, int center, int length)
        {
            const int radius = 4;
            for (var y = -8; y < 8; y++)
            for (var x = 0; x < length; x++)
            {
                var dx = Mathf.Max(0f, radius - 0.5f - Mathf.Min(x, length - x - 1));
                var dy = Mathf.Max(0f, Mathf.Abs(y + 0.5f) - (8 - radius));
                var alpha = Mathf.Clamp01(radius + 0.5f - Mathf.Sqrt(dx * dx + dy * dy));
                pixels[(center + y) * width + left + x] = new Color32(255, 255, 255, (byte)(255 * alpha));
            }
        }
    }
}
#endif
