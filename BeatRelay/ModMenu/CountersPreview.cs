#if NETFRAMEWORK
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using BeatRelay.UI;
using BeatSaberMarkupLanguage;
using HMUI;
using IPA.Loader;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace BeatRelay.ModMenu;

// Only the loaded plugin's settings are read. No gameplay installer, tutorial
// scene, custom counter or shared Counters+ canvas is started in the lobby.
internal sealed class CountersPreview
{
    private readonly Settings profile;
    private readonly Transform root;
    private readonly Vector3 comboPosition;
    private readonly Dictionary<int, Panel> panels = new();
    private readonly List<GameObject> replaced = new();
    private readonly Dictionary<string, Color> colors = new();
    private TMP_Text? points, accuracy, rank, pb;
    private int decimals, pbDecimals;
    private Color better, normal;
    private bool relative, hideFirst;
    private float previous = -1;
    private int? maximum;
    private float nextLookup;

    // Read the live BSIPA config proxy once, including changes since launch.
    // Counters+ uses enum and Color properties rather than their JSON strings.
    private readonly struct Settings
    {
        private readonly object value;
        public Settings(object value) => this.value = value;
        private object Read(string name) => value.GetType().GetProperty(name)?.GetValue(value)
            ?? throw new MissingMemberException(value.GetType().Name, name);
        public Settings Child(string name) => new(Read(name));
        public T Get<T>(string name) => (T)Read(name);
        public string Name(string name) => Read(name).ToString();
        public bool Enabled => Get<bool>("Enabled");
        public string Mode => Name("Mode");
        public int Precision => Mathf.Clamp(Get<int>("DecimalPrecision"), 0, 6);
    }

    internal static CountersPreview? TryCreate(Transform hud, Transform combo, OverlayCustomizerPreviewContext preview)
    {
        GameObject? group = null;
        try
        {
            var plugin = PluginManager.GetPluginFromId("Counters+");
            if (plugin == null || !PluginManager.IsEnabled(plugin)) return null;
            var type = plugin.Assembly.GetType("CountersPlus.Plugin");
            var config = type?.GetProperty("MainConfig", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null);
            if (config == null) return null;
            var profile = new Settings(config);
            if (!profile.Enabled) return null;

            group = new GameObject("BeatRelay Counters+ preview");
            group.SetActive(false);
            group.transform.SetParent(hud, false);
            var counters = new CountersPreview(group.transform, combo.position, profile);
            counters.Build(hud, combo, preview.SelectedMap);
            counters.UpdateValues(preview);
            foreach (var graphic in group.GetComponentsInChildren<Graphic>(true)) graphic.raycastTarget = false;
            group.SetActive(true);
            foreach (var panel in counters.replaced) panel.SetActive(false);
            return counters;
        }
        catch (Exception error)
        {
            if (group != null) Object.Destroy(group);
            Debug.LogWarning("[BeatRelay] Using the native preview HUD. Counters+ preview unavailable: " + error.Message);
            return null;
        }
    }

    private CountersPreview(Transform root, Vector3 comboPosition, Settings profile)
    {
        this.root = root;
        this.comboPosition = comboPosition;
        this.profile = profile;
    }

    private sealed class Panel
    {
        public RectTransform Rect = null!;
        public float Scale, Spacing, Width, Height;
    }

    private Panel GetPanel(Settings config)
    {
        var canvases = profile.Child("HUDConfig");
        var others = canvases.Get<IList>("OtherCanvasSettings");
        var id = config.Get<int>("CanvasID");
        if (id < 0 || id >= others.Count) id = -1;
        if (panels.TryGetValue(id, out var panel)) return panel;
        var settings = id == -1 ? canvases.Child("MainCanvasSettings") : new Settings(others[id]!);
        var parented = settings.Get<bool>("ParentedToBaseGameHUD");
        var match = settings.Get<bool>("MatchBaseGameHUDDepth");
        var position = settings.Get<Vector3>("Position");
        var rotation = settings.Get<Vector3>("Rotation");
        if (match) position.z = comboPosition.z;
        var orientation = Quaternion.Euler(rotation);
        if (id == -1 && parented)
        {
            // Counters+ SoftParent mirrors the main canvas Z offset and follows
            // the native HUD's orientation while keeping its height world-up.
            var hud = root.parent;
            position = hud.position - hud.right * position.x + hud.forward * position.z + Vector3.up * comboPosition.y;
            orientation = hud.rotation * Quaternion.Inverse(Quaternion.Euler(rotation.x, rotation.y, -rotation.z));
        }
        var size = settings.Get<float>("Size");
        var scale = settings.Get<float>("PositionScale");
        if (!(size > 0 && scale > 0)) throw new InvalidOperationException("Invalid Counters+ canvas scale.");
        var go = new GameObject("Preview " + settings.Name("Name"), typeof(RectTransform), typeof(Canvas));
        go.layer = LayerMask.NameToLayer("UI");
        var rect = (RectTransform)go.transform;
        rect.SetPositionAndRotation(position, orientation);
        rect.localScale = Vector3.one / size;
        rect.SetParent(root, true);
        var canvas = go.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.WorldSpace;
        rect.sizeDelta = new Vector2(100, 50);
        go.AddComponent<CurvedCanvasSettings>().SetRadius(settings.Get<float>("CurveRadius"));
        var energy = root.parent.Find("EnergyPanel").GetComponent<Canvas>();
        if (settings.Get<bool>("IgnoreShockwaveEffect") && energy != null)
        {
            go.layer = energy.gameObject.layer;
            canvas.sortingLayerID = energy.sortingLayerID;
            canvas.sortingOrder = energy.sortingOrder;
        }

        var useHud = parented && (id == -1 || match);
        panel = new Panel
        {
            Rect = rect, Scale = scale, Spacing = settings.Get<float>("DistanceModifier"),
            Width = useHud ? Mathf.Abs(comboPosition.x) : 3.2f, Height = useHud ? comboPosition.y : 0f
        };
        panels.Add(id, panel);
        return panel;
    }

    private Vector2 Anchor(Settings config, Panel panel)
    {
        var (x, y) = CounterPreviewLayout.Anchor(config.Name("Position"), config.Get<int>("Distance"),
            panel.Spacing, panel.Width, panel.Height, profile.Get<float>("ComboOffset"), profile.Get<float>("MultiplierOffset"));
        return new Vector2(x, y) * panel.Scale;
    }

    private TMP_Text Text(Settings config, string value, float size, float dy = 0, float dx = 0)
    {
        var panel = GetPanel(config);
        var italic = profile.Get<bool>("ItalicText");
        if (italic) dx -= Mathf.Abs(dx) * 0.72f;
        var text = BeatSaberUI.CreateText(panel.Rect, value, Anchor(config, panel) + new Vector2(dx, dy));
        text.rectTransform.sizeDelta = new Vector2(2, 2);
        text.enableWordWrapping = false;
        text.overflowMode = TextOverflowModes.Overflow;
        text.alignment = TextAlignmentOptions.Center;
        text.fontStyle = italic ? FontStyles.Italic : FontStyles.Normal;
        text.fontSize = size;
        return text;
    }

    private void Pair(Settings config, string label, string value, float dy = 0)
    {
        Text(config, label, 3, dy);
        Text(config, value, 4, dy - 4);
    }

    private void Build(Transform hud, Transform combo, SampleBeatmapInfo map)
    {
        if (profile.Get<bool>("HideCombo")) replaced.Add(combo.gameObject);
        var multiplier = hud.Find("RightPanel/MultiplierCanvas");
        if (profile.Get<bool>("HideMultiplier")) replaced.Add(multiplier.gameObject);

        var score = profile.Child("ScoreConfig");
        if (score.Enabled) AddScore(score, hud.Find("LeftPanel/ScoreCanvas"));
        var best = profile.Child("PBConfig");
        if (best.Enabled)
        {
            var underScore = score.Enabled && best.Get<bool>("UnderScore");
            pb = Text(underScore ? score : best, "", best.Get<int>("TextSize"), underScore ? -5.55f : 0);
            pb.alignment = TextAlignmentOptions.Top;
            relative = best.Mode == "Relative";
            hideFirst = best.Get<bool>("HideFirstScore");
            better = best.Get<Color>("BetterColor");
            normal = best.Get<Color>("DefaultColor");
            pbDecimals = best.Precision;
        }

        var progress = profile.Child("ProgressConfig");
        if (progress.Enabled) AddProgress(progress, hud.Find("RightPanel/SongProgressCanvas"), multiplier, map);
        var missed = profile.Child("MissedConfig");
        if (missed.Enabled) Pair(missed, "Misses", "0");
        AddSamples(map);
    }

    private void AddScore(Settings config, Transform source)
    {
        // Keep the original inactive until the entire optional HUD is ready.
        // Preserve the native spacing of the three score elements when grouping them.
        var panel = GetPanel(config);
        TMP_Text Copy(string name, Transform parent)
        {
            var clone = Object.Instantiate(source.Find(name).GetComponent<TMP_Text>(), parent, true);
            clone.gameObject.SetActive(true);
            clone.enabled = true;
            if (!profile.Get<bool>("ItalicText"))
            {
                clone.fontStyle = FontStyles.Normal;
                var pos = clone.transform.localPosition;
                clone.transform.localPosition = new Vector3(0, pos.y, pos.z);
            }
            return clone;
        }

        points = Copy("ScoreText", panel.Rect);
        accuracy = Copy("RelativeScoreText", points.transform);
        rank = Copy("ImmediateRankText", points.transform);
        points.transform.localPosition = Anchor(config, panel) + Vector2.up * (1.91666f * 3);
        points.transform.localRotation = Quaternion.identity;
        accuracy.gameObject.SetActive(config.Mode != "RankOnly");
        rank.gameObject.SetActive(config.Mode != "ScoreOnly" && config.Get<bool>("DisplayRank"));
        accuracy.color = Color.white;
        decimals = config.Precision;
        if (config.Get<bool>("CustomRankColors"))
            foreach (var grade in new[] { "SS", "S", "A", "B", "C", "D", "E" })
                colors.Add(grade, config.Get<Color>(grade + "Color"));
        replaced.Add(source.gameObject);
    }

    private void AddProgress(Settings config, Transform source, Transform multiplier, SampleBeatmapInfo map)
    {
        var panel = GetPanel(config);
        replaced.Add(source.gameObject);
        if (config.Mode == "BaseGame")
        {
            var timer = (RectTransform)Object.Instantiate(source, panel.Rect, true);
            timer.gameObject.SetActive(true);
            timer.anchoredPosition3D = Anchor(config, panel) - Vector2.up * (0.25f * panel.Scale);
            timer.localRotation = Quaternion.identity;
            void SetTime(string key, int seconds)
            {
                var path = "ProgressText/" + key + "/" + key;
                timer.Find(path + "Minutes").GetComponent<TMP_Text>().text = (seconds / 60).ToString();
                timer.Find(path + "Seconds").GetComponent<TMP_Text>().text = (seconds % 60).ToString("00");
            }
            SetTime("Progress", (int)(0.4f * map.DurationSeconds));
            SetTime("Duration", (int)map.DurationSeconds);
            return;
        }

        var left = config.Get<bool>("ProgressTimeLeft");
        var text = Text(config, CounterPreviewLayout.Progress(config.Mode, map.DurationSeconds, map.BeatsPerMinute, left), 4);
        if (config.Mode == "Percent") return;
        foreach (var image in multiplier.GetComponentsInChildren<Image>(true))
        {
            if (image.sprite == null || image.sprite.name != "Circle") continue;
            for (var i = 0; i < 2; i++)
            {
                var go = new GameObject("Progress ring", typeof(RectTransform), typeof(Image));
                go.layer = panel.Rect.gameObject.layer;
                var ring = go.GetComponent<Image>();
                ring.rectTransform.SetParent(panel.Rect, false);
                ring.rectTransform.anchoredPosition = text.rectTransform.anchoredPosition;
                ring.rectTransform.sizeDelta = Vector2.one * 11.75f;
                ring.sprite = image.sprite;
                ring.color = new Color(1, 1, 1, i == 0 ? 0.05f : 1f);
                ring.type = Image.Type.Filled;
                ring.fillMethod = Image.FillMethod.Radial360;
                ring.fillOrigin = (int)Image.Origin360.Top;
                ring.fillAmount = i == 0 ? 1f : left && config.Get<bool>("IncludeRing") ? 0.6f : 0.4f;
            }
            break;
        }
    }

    // These counters require gameplay events. Use representative readings at
    // the same 40% song position as the native preview progress bar.
    private void AddSamples(SampleBeatmapInfo map)
    {
        var count = Mathf.Clamp(Mathf.RoundToInt(map.NoteCount * 0.4f), 0, map.NoteCount);
        var notes = profile.Child("NoteConfig");
        if (notes.Enabled)
        {
            var percent = notes.Get<bool>("ShowPercentage") ? " - " + Number(100, notes.Precision) + "%" : "";
            Pair(notes, "Notes", count + " / " + count + percent);
        }
        var remaining = profile.Child("NotesLeftConfig");
        if (remaining.Enabled)
        {
            var value = (map.NoteCount - count).ToString();
            if (remaining.Get<bool>("LabelAboveCount")) Pair(remaining, "Notes Remaining", value);
            else Text(remaining, "Notes Remaining: " + value, 2);
        }
        var speed = profile.Child("SpeedConfig");
        if (speed.Enabled)
        {
            var split = speed.Mode is "SplitBoth" or "SplitAverage";
            var both = speed.Mode is "SplitBoth" or "Both";
            string Reading(float a, float b) => split ? Number(a, speed.Precision) + " | " + Number(b, speed.Precision)
                : Number((a + b) / 2, speed.Precision);
            if (speed.Mode != "Top5Sec") Pair(speed, "Average Speed", Reading(5.1f, 5.7f));
            if (both || speed.Mode == "Top5Sec")
                Pair(speed, "Recent Top Speed", Reading(12.6f, 13.2f), both ? -GetPanel(speed).Scale : 0);
        }

        var spin = profile.Child("SpinometerConfig");
        if (spin.Enabled) Pair(spin, "Spinometer", spin.Mode switch
        {
            "SplitAverage" => "315 | 347", "Highest" => "517", _ => "331"
        });
        var fails = profile.Child("FailsConfig");
        if (fails.Enabled) Pair(fails, fails.Get<bool>("ShowRestartsInstead") ? "Restarts" : "Fails", "0");
        var cut = profile.Child("CutConfig");
        if (cut.Enabled)
        {
            Text(cut, "Average Cut", 3);
            var split = cut.Get<bool>("SeparateSaberCounts");
            var components = cut.Get<bool>("SeparateCutValues");
            var precision = Mathf.Clamp(cut.Get<int>("AveragePrecision"), 0, 6);
            var offset = GetPanel(cut).Scale * 0.2f;
            void Average(float center, int side, TextAlignmentOptions align)
            {
                var value = components ? Number(69.5f, precision) + "\n" + Number(29.5f, precision) + "\n" + Number(center, precision)
                    : Number(99 + center, precision);
                var label = Text(cut, value, 4, -offset, side * offset);
                label.lineSpacing = -26;
                label.alignment = align;
            }
            if (split)
            {
                Average(10.2f, -1, TextAlignmentOptions.TopRight);
                Average(10.8f, 1, TextAlignmentOptions.TopLeft);
            }
            else Average(10.5f, 0, TextAlignmentOptions.Top);
        }
    }

    private static string Number(float value, int precision) => value.ToString("F" + precision, CultureInfo.InvariantCulture);

    public void UpdateValues(OverlayCustomizerPreviewContext preview)
    {
        // Map metadata can arrive while the preview is pinned. Only retry a
        // missing maximum, and never make a leaderboard request from here.
        var percent = preview.Accuracy;
        if (maximum == null && Time.unscaledTime >= nextLookup)
        {
            maximum = preview.PreviewMaximum;
            nextLookup = Time.unscaledTime + 0.5f;
            if (maximum != null) previous = -1;
        }
        if (percent == previous) return;
        previous = percent;
        if (points != null && accuracy != null && rank != null)
        {
            var max = maximum ?? BeatSaber.BeatSaberRuntimeCoordinator.EstimateMaxScore(preview.SelectedMap.NoteCount);
            // The timer is 40% through the map, so points are a running sample.
            points.text = Math.Round(max * 0.4d * percent / 100d).ToString("0", CultureInfo.InvariantCulture);
            accuracy.text = Number(percent, decimals) + "%";
            var grade = CounterPreviewLayout.Rank(percent);
            rank.text = grade;
            rank.color = colors.TryGetValue(grade == "SSS" ? "SS" : grade, out var color) ? color : Color.white;
        }
        if (pb == null) return;
        var best = CounterPreviewLayout.PersonalBest(preview.PersonalBestScore, maximum);
        if (best == null && !hideFirst && preview.PersonalBestScore == null && maximum != null)
            best = 0f;
        pb.text = best.HasValue ? "PB: " + Number(best.Value, pbDecimals) + "%" : "PB: --";
        var comparison = relative ? percent : 0.4f * percent;
        pb.color = best == null ? normal : comparison >= best.Value ? better : Color.Lerp(Color.white, normal, comparison / best.Value);
    }
}
#endif
