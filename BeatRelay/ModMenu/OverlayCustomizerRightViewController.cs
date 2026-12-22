#if NETFRAMEWORK
using System;
using System.ComponentModel;
using System.Globalization;
using BeatRelay.BeatSaber;
using BeatSaberMarkupLanguage.Attributes;
using BeatSaberMarkupLanguage.ViewControllers;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BeatRelay.ModMenu;

[ViewDefinition("BeatRelay.Resources.BSML.OverlayCustomizerRight.bsml")]
internal sealed class OverlayCustomizerRightViewController : BSMLAutomaticViewController, INotifyPropertyChanged
{
    private readonly CustomizerFeedback feedback = new();
    private OverlayCustomizerPreviewContext? previewContext;
    private BeatSaberRuntimeCoordinator? runtimeCoordinator;
    private bool mapSelectorActive;
    private RoundedCoverMesh? coverMesh;

    [UIComponent("ArtistLine")]
    private TextMeshProUGUI? artistLine = null;

    [UIComponent("AccuracyRow")]
    private RectTransform? accuracyRow = null;

    [UIComponent("SelectedMapCard")]
    private RectTransform? selectedMapCard = null;

    [UIComponent("SelectedMapCoverImage")]
    private Image? selectedMapCoverImage = null;

    public new event PropertyChangedEventHandler? PropertyChanged;

    public event Action? DidRequestMapSelection;

    [UIValue("SamplePanelVisible")]
    public bool SamplePanelVisible => !mapSelectorActive;

    public void Initialize(Plugin nextPlugin, OverlayCustomizerPreviewContext nextPreviewContext)
    {
        if (runtimeCoordinator != null)
        {
            runtimeCoordinator.CustomizationPreviewDataApplied -= UpdateSelectedMapRank;
        }

        runtimeCoordinator = nextPlugin.RuntimeCoordinator;
        if (runtimeCoordinator != null)
        {
            runtimeCoordinator.CustomizationPreviewDataApplied += UpdateSelectedMapRank;
        }

        if (previewContext != null)
        {
            previewContext.SelectedMapVisualChanged -= HandleSelectedMapVisualChanged;
            previewContext.Placement.PinnedChanged -= RefreshGamePreviewButton;
            previewContext.PreviewDataRefreshRequested -= UpdateSelectedMapRank;
        }

        previewContext = nextPreviewContext;
        previewContext.SelectedMapVisualChanged += HandleSelectedMapVisualChanged;
        previewContext.Placement.PinnedChanged += RefreshGamePreviewButton;
        previewContext.PreviewDataRefreshRequested += UpdateSelectedMapRank;
        ApplySongVisuals();
        UpdateSelectedMapRank();
        NotifyAll();
    }

    protected override void DidActivate(bool firstActivation, bool addedToHierarchy, bool screenSystemEnabling)
    {
        base.DidActivate(firstActivation, addedToHierarchy, screenSystemEnabling);
        feedback.AttachClickSounds(this);
        if (firstActivation && selectedMapCard != null && selectedMapCoverImage != null)
        {
            // The outer layout sizes the card. Its children keep their authored anchors.
            var layout = selectedMapCard.GetComponent<HorizontalLayoutGroup>();
            if (layout != null) layout.enabled = false;
            selectedMapCoverImage.raycastTarget = false;
            coverMesh = selectedMapCoverImage.gameObject.AddComponent<RoundedCoverMesh>();
            PositionAccuracyControl();
        }

        ApplySongVisuals();
        UpdateSelectedMapRank();
    }

    public void SetMapSelectorActive(bool active)
    {
        if (mapSelectorActive == active)
        {
            return;
        }

        mapSelectorActive = active;
        if (active)
        {
            CancelPendingAccuracyRefresh();
        }

        Notify(nameof(SamplePanelVisible));
        if (!active) ApplySongVisuals();
    }

    [UIValue("SelectedMapTitle")]
    public string SelectedMapTitle => previewContext?.SelectedMap.SongName ?? SampleBeatmapInfo.Fallback.SongName;

    private string SelectedMapAuthor => previewContext?.SelectedMap.SongAuthor ?? SampleBeatmapInfo.Fallback.SongAuthor;

    [UIValue("SelectedMapRankLabel")]
    public string SelectedMapRankLabel { get; private set; } = "Checking...";

    [UIAction("FormatAccuracy")]
    public string FormatAccuracy(float value) => value.ToString("0.#") + "%";

    [UIValue("SampleAccuracy")]
    public float SampleAccuracy
    {
        get => previewContext?.Accuracy ?? 95f;
        set
        {
            if (previewContext == null)
            {
                return;
            }

            var accuracy = Mathf.Clamp(value, 0f, 100f);
            if (Mathf.Approximately(previewContext.Accuracy, accuracy))
            {
                return;
            }

            previewContext.Accuracy = accuracy;
            previewContext.UpdatePreview();
            CancelPendingAccuracyRefresh();
            if (previewContext.SelectedMap.HasBeatLeaderLookup && !mapSelectorActive && isActiveAndEnabled)
            {
                Invoke(nameof(RefreshAccuracyPreview), 0.16f);
            }
        }
    }

    public void CancelPendingAccuracyRefresh()
    {
        CancelInvoke(nameof(RefreshAccuracyPreview));
    }

    private void RefreshAccuracyPreview()
    {
        if (isActiveAndEnabled && !mapSelectorActive)
        {
            previewContext?.RefreshPreview();
        }
    }

    [UIValue("GamePreviewLabel")]
    public string GamePreviewLabel => previewContext?.Placement.Pinned == true ? "Return to close-up" : "Preview in game";

    [UIValue("GamePreviewColor")]
    public string GamePreviewColor => previewContext?.Placement.Pinned == true ? "#25D991" : "#05BDEB";

    [UIAction("ToggleGamePreview")]
    public void ToggleGamePreview()
    {
        if (!mapSelectorActive) previewContext?.Placement.TogglePin();
    }

    private void RefreshGamePreviewButton()
    {
        if (this == null) return;
        Notify(nameof(GamePreviewLabel));
        Notify(nameof(GamePreviewColor));
    }

    [UIAction("SelectPreviewMap")]
    public void SelectPreviewMap()
    {
        DidRequestMapSelection?.Invoke();
    }

    private void NotifyAll()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    private void Notify(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private void HandleSelectedMapVisualChanged()
    {
        ApplySongVisuals();
        Notify(nameof(SelectedMapTitle));
        UpdateSelectedMapRank();
    }

    private void UpdateSelectedMapRank()
    {
        // The runtime coordinator can outlive the view when Unity reloads the menu.
        if (this == null)
        {
            if (runtimeCoordinator != null)
            {
                runtimeCoordinator.CustomizationPreviewDataApplied -= UpdateSelectedMapRank;
            }

            if (previewContext != null)
            {
                previewContext.SelectedMapVisualChanged -= HandleSelectedMapVisualChanged;
                previewContext.Placement.PinnedChanged -= RefreshGamePreviewButton;
                previewContext.PreviewDataRefreshRequested -= UpdateSelectedMapRank;
            }

            return;
        }

        var map = previewContext?.SelectedMap ?? SampleBeatmapInfo.Fallback;
        var ranked = map.AllowRankedPreview;
        double? stars = ranked ? map.EstimatedStars : null;
        var known = !map.HasBeatLeaderLookup || runtimeCoordinator?.TryGetCustomizationPreviewRankInfo(map, out ranked, out stars) == true;
        var status = known ? (ranked ? "Ranked" : "Unranked")
            : runtimeCoordinator?.PreviewLookupFailed(map) == true ? "Sample scores" : "Checking...";
        var rating = known && ranked && stars is > 0d
            ? stars.Value.ToString("0.00", CultureInfo.InvariantCulture)
            : string.Empty;
        var label = status == "Ranked"
            ? rating.Length == 0
                ? "<color=#25F497>Ranked</color>"
                : $"<color=#25F497>Ranked</color> <color=#FFD54F>\u2605</color> <color=#25F497>{rating}</color>"
            : status;
        if (SelectedMapRankLabel != label)
        {
            SelectedMapRankLabel = label;
            Notify(nameof(SelectedMapRankLabel));
        }
    }

    private void PositionAccuracyControl()
    {
        // BSML stretches Title across all remaining space next to a fixed 52-unit slider.
        // Center this pair independently of how wide the parent layout becomes.
        if (accuracyRow == null) return;
        var label = accuracyRow.Find("Title") as RectTransform;
        var slider = accuracyRow.GetComponentInChildren<HMUI.RangeValuesTextSlider>(true);
        if (label == null || slider == null) return;

        var track = (RectTransform)slider.transform;
        label.anchorMin = track.anchorMin = new Vector2(0.5f, 0f);
        label.anchorMax = track.anchorMax = new Vector2(0.5f, 1f);
        label.pivot = new Vector2(1f, 0.5f);
        label.anchoredPosition = new Vector2(-13f, 0f);
        label.sizeDelta = new Vector2(19f, 0f);
        label.GetComponent<TextMeshProUGUI>().alignment = TextAlignmentOptions.Right;
        track.pivot = new Vector2(0f, 0.5f);
        track.anchoredPosition = new Vector2(-10f, 0f);
        track.sizeDelta = new Vector2(42f, 0f);
    }

    private void ApplySongVisuals()
    {
        if (artistLine != null)
        {
            // A short TMP ellipsis box can discard the entire first line. Keep
            // vertical overflow and shorten only names wider than the column.
            var artist = SelectedMapAuthor;
            var width = artistLine.rectTransform.rect.width;
            if (width > 0 && artistLine.GetPreferredValues(artist).x > width)
            {
                var elements = StringInfo.ParseCombiningCharacters(artist);
                var low = 0;
                var high = elements.Length;
                while (low + 1 < high)
                {
                    var mid = (low + high) / 2;
                    if (artistLine.GetPreferredValues(artist.Substring(0, elements[mid]) + "\u2026").x <= width)
                        low = mid;
                    else
                        high = mid;
                }

                artist = artist.Substring(0, elements[low]) + "\u2026";
            }

            artistLine.text = artist;
        }

        if (coverMesh != null)
        {
            coverMesh.SetCover(previewContext?.SelectedMapCoverSprite);
        }
    }
}
#endif
