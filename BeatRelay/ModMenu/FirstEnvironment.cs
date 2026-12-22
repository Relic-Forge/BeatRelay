#if NETFRAMEWORK
using System;
using System.Globalization;
using System.Reflection;
using BeatRelay.BeatSaber;
using BeatRelay.UI;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace BeatRelay.ModMenu;

// The 1.40.8 scene is authored under a single inactive root. Keep its installers,
// score listeners, camera effects and global lighting setup out of the menu.
internal sealed class FirstEnvironment
{
    public const string Key = "DefaultEnvironment";
    private readonly GameObject visuals;
    private readonly Transform hud;
    private readonly Transform combo;
    private readonly CanvasGroup hudOpacity;
    private readonly FirstLightshow lightshow;
    private float lastAccuracy = -1f;
    private readonly TMP_Text accuracy;
    private readonly TMP_Text rank;
    private readonly TMP_Text score;
    private CountersPreview? counters;
    private bool prepared;

    public FirstEnvironment(Scene scene)
    {
        var roots = scene.GetRootGameObjects();
        if (scene.name != Key || roots.Length != 1 || roots[0].name != "Environment" || roots[0].activeSelf)
            throw new InvalidOperationException("Unexpected The First scene layout.");

        var environment = roots[0].transform;
        hud = Require(environment, "BasicGameHUD");
        combo = Require(hud, "LeftPanel/ComboPanel");
        hudOpacity = hud.GetComponent<CanvasGroup>() ?? hud.gameObject.AddComponent<CanvasGroup>();
        hudOpacity.alpha = 0f;
        Text(combo, "ComboCanvas/NumText").text = "128";
        var scores = Require(hud, "LeftPanel/ScoreCanvas");
        accuracy = Text(scores, "RelativeScoreText");
        rank = Text(scores, "ImmediateRankText");
        score = Text(scores, "ScoreText");

        visuals = new GameObject("BeatRelay position preview");
        visuals.SetActive(false);
        SceneManager.MoveGameObjectToScene(visuals, scene);
        for (var i = environment.childCount - 1; i >= 0; --i)
        {
            var child = environment.GetChild(i);
            if (IsScenery(child.name)) child.SetParent(visuals.transform, false);
        }

        // Use the game's own ring prefabs, count and spacing. The two sets twist in opposite directions.
        lightshow = new FirstLightshow(visuals.transform);
        foreach (var manager in visuals.GetComponentsInChildren<TrackLaneRingsManager>(true))
        {
            var prefab = Field<TrackLaneRing>(manager, "_trackLaneRingPrefab");
            var count = Field<int>(manager, "_ringCount");
            var step = Field<float>(manager, "_ringPositionStep");
            var small = manager.name == "SmallTrackLaneRings";
            for (var i = 0; i < count; i++)
            {
                var ring = Object.Instantiate(prefab, manager.transform, false).transform;
                ring.localPosition = Vector3.forward * (step * i);
                lightshow.AddRing(ring, small, i, count);
            }
        }

        // Remove behaviours before activating, including those with an Awake method
        // (which simply setting enabled=false would still allow to run).
        foreach (var component in visuals.GetComponentsInChildren<MonoBehaviour>(true))
        {
            if (component == null) continue;
            if (component is Graphic graphic)
            {
                graphic.raycastTarget = false;
                continue;
            }

            if (component is CanvasScaler || component is ParametricBoxController ||
                component is Parametric3SliceSpriteController || component is TubeBloomPrePassLight) continue;

            if (component.GetType().Name == "Mirror")
            {
                var material = Field<Material>(component, "_noMirrorMaterial");
                if (material != null) component.GetComponent<MeshRenderer>().sharedMaterial = material;
            }
            Object.Destroy(component);
        }

        // The menu can supply a colored reflection probe to The First's metallic
        // scenery. Neutralize reflections on these preview renderers only.
        var properties = new MaterialPropertyBlock();
        foreach (var renderer in visuals.GetComponentsInChildren<MeshRenderer>(true))
        {
            var material = renderer.sharedMaterial;
            if (material == null || material.name is not ("GridFakeMirror" or "TrackConstruction" or "NearBuilding" or "BackColumns"))
                continue;
            renderer.GetPropertyBlock(properties);
            properties.SetFloat("_ReflectionProbeGrayscale", 1f);
            properties.SetFloat("_ReflectionProbeIntensity", 0.12f);
            renderer.SetPropertyBlock(properties);
        }

        foreach (var collider in visuals.GetComponentsInChildren<Collider>(true)) collider.enabled = false;
        foreach (var animator in visuals.GetComponentsInChildren<Animator>(true)) animator.enabled = false;
        foreach (var director in visuals.GetComponentsInChildren<UnityEngine.Playables.PlayableDirector>(true))
            director.enabled = false;
        foreach (var item in new[] { "Collider", "SaberBurnMarksParticles", "SaberBurnMarksArea", "Feet" })
            Require(visuals.transform, "PlayersPlace/" + item).gameObject.SetActive(false);

        var multiplier = Require(hud, "RightPanel/MultiplierCanvas");
        foreach (var text in multiplier.GetComponentsInChildren<TMP_Text>(true))
            if (text.name == "NumText") text.text = "8";
        Require(multiplier, "AnimationCircle").gameObject.SetActive(false);
        var time = Require(hud, "RightPanel/SongProgressCanvas");
        Require(time, "Slider").gameObject.SetActive(false);
        Text(time, "ProgressText/Progress/ProgressMinutes").text = "1";
        Text(time, "ProgressText/Progress/ProgressSeconds").text = "12";
        Text(time, "ProgressText/Duration/DurationMinutes").text = "3";
        Text(time, "ProgressText/Duration/DurationSeconds").text = "00";
        SetFill(time, "Progress", 0.4f);
        SetFill(hud, "EnergyPanel/EnergyBarWrapper/EnergyBar", 0.83f);
    }

    public Pose Position(string preset) => InGameOverlayRenderer.ResolvePreviewPose(preset, hud, combo);

    public void Show(OverlayCustomizerPreviewContext preview)
    {
        // Wait until the gameplay behaviours have been stripped from the native
        // panels. Keep the resulting widgets for subsequent position changes.
        if (!prepared)
        {
            prepared = true;
            counters = CountersPreview.TryCreate(hud, combo, preview);
        }
        hudOpacity.alpha = 0f;
        lightshow.Apply(default, 0f);
        visuals.SetActive(true);
    }

    public void SetReveal(PositionPreviewMotion motion, OverlayCustomizerPreviewContext preview)
    {
        var cue = new PositionStageMotion(motion.Progress, motion.Elapsed, motion.ExitBlend);
        lightshow.Apply(cue, motion.Progress);
        if (hudOpacity.alpha != cue.HudOpacity) hudOpacity.alpha = cue.HudOpacity;

        var percent = preview.Accuracy;
        counters?.UpdateValues(preview);
        if (lastAccuracy == percent) return;
        lastAccuracy = percent;
        score.text = Math.Round(320000 * percent / 100d).ToString("0", CultureInfo.InvariantCulture);
        accuracy.text = percent.ToString("0.00", CultureInfo.InvariantCulture) + "%";
        rank.text = CounterPreviewLayout.Rank(percent);
    }

    public void Hide()
    {
        if (visuals != null) visuals.SetActive(false);
    }

    private static bool IsScenery(string name) =>
        name is "BasicGameHUD" or "TrackMirror" or "TrackConstruction" or "PlayersPlace" or
            "BackColumns" or "SmallTrackLaneRings" or "BigTrackLaneRings" or "FrontLights" or
            "NeonTubeL" or "NeonTubeR" or "DustPS" ||
        name.StartsWith("NearBuilding", StringComparison.Ordinal) ||
        name.StartsWith("DoubleColorLaser", StringComparison.Ordinal) ||
        name.StartsWith("RotatingLasersPair", StringComparison.Ordinal);

    private static Transform Require(Transform parent, string path) =>
        parent.Find(path) ?? throw new InvalidOperationException("Missing environment object " + path);

    private static TMP_Text Text(Transform parent, string path) =>
        Require(parent, path).GetComponent<TMP_Text>() ?? throw new InvalidOperationException("Missing HUD text " + path);

    private static T Field<T>(object owner, string name) =>
        (T)(owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(owner)
            ?? throw new InvalidOperationException("Missing environment field " + name));

    private static void SetFill(Transform parent, string path, float fraction)
    {
        var rect = (RectTransform)Require(parent, path);
        rect.anchorMax = new Vector2(fraction, 1f);
        rect.GetComponent<Image>().fillAmount = 1f;
    }
}
#endif
