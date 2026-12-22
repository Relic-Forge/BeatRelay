#if NETFRAMEWORK
using System;
using System.Collections;
using System.Collections.Generic;
using System.Net.Http;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BeatRelay.Config;
using BeatSaberMarkupLanguage.Attributes;
using BeatSaberMarkupLanguage.Components.Settings;
using BeatSaberMarkupLanguage.ViewControllers;
using HMUI;
using IPA.Loader;
using UnityEngine;
using UnityEngine.UI;

namespace BeatRelay.ModMenu;

[ViewDefinition("BeatRelay.Resources.BSML.OverlayCustomizerLeft.bsml")]
internal sealed class OverlayCustomizerLeftViewController : BSMLAutomaticViewController, INotifyPropertyChanged
{
    private Plugin? plugin;
    private OverlayCustomizerPreviewContext? previewContext;
    private SettingsPage page;
    private readonly CustomizerFeedback feedback = new();

    [UIComponent("MainPage")] private RectTransform? mainPage = null;
    [UIComponent("LayoutPage")] private RectTransform? layoutPage = null;
    [UIComponent("AdvancedPage")] private RectTransform? advancedPage = null;
    [UIComponent("HeaderContent")] private RectTransform? headerContent = null;
    [UIComponent("SettingsTitle")] private RectTransform? settingsTitle = null;
    [UIComponent("LeaderboardNotice")] private Image? leaderboardNotice = null;
    private bool noticeVisible;
    [UIComponent("UpdateRow")] private RectTransform? updateRow = null;
    [UIComponent("UpdateMessage")] private TMPro.TextMeshProUGUI? updateMessage = null;
    private static readonly ReleaseCheck Releases = new(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(6) }, Plugin.Version);
    private Coroutine? headerLoop;
    private CanvasGroup? headerGroup;

    private bool settingsReady;
    private bool refreshingBindings;
    private Dictionary<int, string> scoreSaberRealmNames = new();
    private bool loadingScoreSaberRealms;
    private bool scoreSaberRealmListLoaded;

    private enum SettingsPage { Main, Layout, Advanced }

    private static Sprite? beatLeaderGradientSprite;
    private static Sprite? scoreSaberGradientSprite;

    [UIComponent("BeatLeaderButton")]
    private NoTransitionsButton? beatLeaderButton = null;

    [UIComponent("ScoreSaberButton")]
    private NoTransitionsButton? scoreSaberButton = null;

    [UIComponent("PositionDropdown")] private DropDownListSetting? positionDropdown = null;
    [UIComponent("SizeSlider")] private SliderSetting? sizeSlider = null;
    private PositionPreview? positionPreview;

    [UIComponent("ScoreSaberRealmDropdown")]
    private DropDownListSetting? scoreSaberRealmDropdown = null; // Set by BSML.

    public new event PropertyChangedEventHandler? PropertyChanged;

    public void Initialize(Plugin nextPlugin, OverlayCustomizerPreviewContext nextPreviewContext)
    {
        plugin = nextPlugin;
        page = SettingsPage.Main;
        if (previewContext != null) previewContext.LayoutChanged -= UpdatePreviewButtons;
        previewContext = nextPreviewContext;
        previewContext.LayoutChanged += UpdatePreviewButtons;
        ApplyLeaderboardButtonGradients();
        NotifyAll();
    }

    protected override void DidActivate(bool firstActivation, bool addedToHierarchy, bool screenSystemEnabling)
    {
        base.DidActivate(firstActivation, addedToHierarchy, screenSystemEnabling);
        feedback.AttachClickSounds(this);
        if (plugin?.RuntimeCoordinator != null && previewContext != null)
        {
            if (positionPreview == null) positionPreview = gameObject.AddComponent<PositionPreview>();
            positionPreview.Bind(positionDropdown?.Dropdown, sizeSlider?.Slider, plugin.RuntimeCoordinator, Config, previewContext);
        }
        settingsReady = true;
        RefreshHeader();
        NotifyAll();
        ApplyLeaderboardButtonGradients();
        RefreshScoreSaberRealmDropdown();
        if (ScoreSaberSelected)
        {
            _ = LoadScoreSaberRealmsAsync();
        }
    }

    internal void ClosePositionPreview() => positionPreview?.Close();

    protected override void DidDeactivate(bool removedFromHierarchy, bool screenSystemDisabling)
    {
        ClosePositionPreview();
        settingsReady = false;
        RefreshHeader();
        feedback.Reset(this);
        base.DidDeactivate(removedFromHierarchy, screenSystemDisabling);
    }

    private void RefreshLeaderboardNotice()
    {
        if (leaderboardNotice == null) return;
        static bool Enabled(string id)
        {
            var metadata = PluginManager.GetPluginFromId(id);
            return metadata != null && PluginManager.IsEnabled(metadata);
        }

        var message = LeaderboardNotice.Message(Enabled("BeatLeader"), Enabled("ScoreSaber"));
        noticeVisible = message != null;
        leaderboardNotice.gameObject.SetActive(noticeVisible);
        if (message == null) return;

        // Leave Settings centered even when the badge is visible.
        var layout = leaderboardNotice.GetComponent<LayoutElement>() ?? leaderboardNotice.gameObject.AddComponent<LayoutElement>();
        layout.ignoreLayout = true;
        var rect = leaderboardNotice.rectTransform;
        rect.anchorMin = rect.anchorMax = new Vector2(1f, 0.5f);
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = new Vector2(5.5f, 5.5f);
        rect.anchoredPosition = new Vector2(-4.5f, 0f);
        leaderboardNotice.raycastTarget = true;
        var hint = leaderboardNotice.GetComponent<HoverHint>();
        if (hint != null) hint.text = message;
    }

    private void RefreshHeader()
    {
        if (headerLoop != null) StopCoroutine(headerLoop);
        headerLoop = null;
        if (headerContent == null || settingsTitle == null || updateRow == null || updateMessage == null) return;
        if (settingsReady && MainPageVisible) RefreshLeaderboardNotice();
        settingsTitle.gameObject.SetActive(true);
        updateRow.gameObject.SetActive(false);
        if (headerGroup != null) SetHeaderOpacity(1f);
        if (settingsReady && MainPageVisible && isActiveAndEnabled)
            headerLoop = StartCoroutine(ShowReleaseNotice());
    }

    private IEnumerator ShowReleaseNotice()
    {
        var check = Releases.GetUpdateAsync();
        while (!check.IsCompleted) yield return null;
        if (check.Status != TaskStatus.RanToCompletion || check.Result == null) yield break;

        updateMessage!.text = $"Update available: {Plugin.Version} \u2192 {check.Result}";
        headerGroup = headerContent!.GetComponent<CanvasGroup>() ?? headerContent.gameObject.AddComponent<CanvasGroup>();
        var showingUpdate = false;
        while (true)
        {
            yield return new WaitForSecondsRealtime(showingUpdate ? 6f : 3.5f);
            yield return FadeHeader(false);
            showingUpdate = !showingUpdate;
            settingsTitle!.gameObject.SetActive(!showingUpdate);
            if (leaderboardNotice != null) leaderboardNotice.gameObject.SetActive(noticeVisible && !showingUpdate);
            updateRow!.gameObject.SetActive(showingUpdate);
            yield return FadeHeader(true);
        }
    }

    private IEnumerator FadeHeader(bool show)
    {
        const float duration = 0.3f;
        for (var elapsed = 0f; elapsed < duration; elapsed += Time.unscaledDeltaTime)
        {
            var alpha = Mathf.SmoothStep(0f, 1f, elapsed / duration);
            SetHeaderOpacity(show ? alpha : 1f - alpha);
            yield return null;
        }
        SetHeaderOpacity(show ? 1f : 0f);
    }

    private void SetHeaderOpacity(float opacity)
    {
        headerGroup!.alpha = opacity;
        headerGroup.interactable = headerGroup.blocksRaycasts = opacity >= 0.9f;
    }

    [UIAction("OpenRelease")]
    public void OpenRelease() => Application.OpenURL(ReleaseCheck.LatestUrl);

    private bool BeatLeaderSelected => !ScoreSaberSelected;

    [UIValue("ScoreSaberSelected")]
    public bool ScoreSaberSelected => Config.LeaderboardSource.Equals("ScoreSaber", StringComparison.OrdinalIgnoreCase);

    [UIValue("ScoreSaberRealmId")]
    public int ScoreSaberRealmId
    {
        get => Config.ScoreSaberRealmId;
        set
        {
            if (value != Config.ScoreSaberRealmId && scoreSaberRealmNames.ContainsKey(value))
            {
                ApplyConfig(config => config.ScoreSaberRealmId = value, refreshData: true);
            }
        }
    }

    [UIValue("ScoreSaberRealmIds")]
    public int[] ScoreSaberRealmIds => scoreSaberRealmNames.Keys.Append(ScoreSaberRealmId).Distinct().OrderBy(id => id).ToArray();

    [UIAction("FormatScoreSaberRealm")]
    public string FormatScoreSaberRealm(object value)
    {
        if (value is not int id) return string.Empty;
        if (scoreSaberRealmNames.TryGetValue(id, out var name))
        {
            return name;
        }

        return scoreSaberRealmListLoaded ? $"Realm {id} (unavailable)" : id == 1 ? "Default" : $"Realm {id}";
    }

    [UIValue("BeatLeaderModeColor")]
    public string BeatLeaderModeColor => Config.LeaderboardSource.Equals("BeatLeader", StringComparison.OrdinalIgnoreCase)
        ? "#F150CF"
        : "#6E5870";

    [UIValue("ScoreSaberModeColor")]
    public string ScoreSaberModeColor => Config.LeaderboardSource.Equals("ScoreSaber", StringComparison.OrdinalIgnoreCase)
        ? "#FFE246"
        : "#7A6E45";

    [UIValue("MainPageVisible")]
    public bool MainPageVisible => page == SettingsPage.Main;

    [UIValue("LayoutPageVisible")]
    public bool LayoutPageVisible => page == SettingsPage.Layout;

    [UIValue("AdvancedPageVisible")]
    public bool AdvancedPageVisible => page == SettingsPage.Advanced;

    [UIAction("OpenLayout")]
    public void OpenLayout() => ShowPage(SettingsPage.Layout);

    [UIAction("OpenAdvanced")]
    public void OpenAdvanced() => ShowPage(SettingsPage.Advanced);

    [UIAction("BackToSettings")]
    public void BackToSettings()
    {
        previewContext?.ResetLayout();
        ShowPage(SettingsPage.Main);
    }

    private void ShowPage(SettingsPage nextPage)
    {
        if (page == nextPage) return;
        previewContext?.Placement.DismissAutomatic();
        page = nextPage;
        RefreshHeader();
        Notify(nameof(MainPageVisible));
        Notify(nameof(LayoutPageVisible));
        Notify(nameof(AdvancedPageVisible));
        var incoming = page == SettingsPage.Main ? mainPage : page == SettingsPage.Layout ? layoutPage : advancedPage;
        feedback.SlideIn(this, incoming, forward: page != SettingsPage.Main);
    }

    [UIValue("GameplayPreviewColor")]
    public string GameplayPreviewColor => Config.PreviewExpanded ? "#333B51" : "#146B99";

    [UIValue("BreakPreviewColor")]
    public string BreakPreviewColor => Config.PreviewExpanded ? "#146B99" : "#333B51";

    [UIValue("GameplayAppearance")]
    public bool GameplayAppearance => !Config.PreviewExpanded;

    [UIValue("BreakAppearance")]
    public bool BreakAppearance => Config.PreviewExpanded;

    private void UpdatePreviewButtons()
    {
        Notify(nameof(GameplayPreviewColor));
        Notify(nameof(BreakPreviewColor));
        Notify(nameof(GameplayAppearance));
        Notify(nameof(BreakAppearance));
    }

    [UIAction("PreviewGameplay")]
    public void PreviewGameplay() => SelectLayout(false);

    [UIAction("PreviewBreaks")]
    public void PreviewBreaks() => SelectLayout(true);

    private void SelectLayout(bool expanded) =>
        previewContext?.ShowLayout(expanded);

    [UIValue("CollapsedBackgroundOpacity")]
    public float CollapsedBackgroundOpacity
    {
        get => (float)Config.GetBackgroundOpacity(expanded: false);
        set => ApplyConfig(config => config.SetBackgroundOpacity(expanded: false, value), previewExpanded: false);
    }

    [UIValue("CollapsedShowHighlight")]
    public bool CollapsedShowHighlight
    {
        get => Config.GetShowHighlight(expanded: false);
        set => ApplyConfig(config => config.SetShowHighlight(expanded: false, value), previewExpanded: false);
    }

    [UIValue("CollapsedShowPp")]
    public bool CollapsedShowPp
    {
        get => Config.GetShowPp(expanded: false);
        set => ApplyConfig(config => config.SetShowPp(expanded: false, value), previewExpanded: false);
    }

    [UIValue("CollapsedShowModifiers")]
    public bool CollapsedShowModifiers
    {
        get => Config.GetShowModifiers(expanded: false);
        set => ApplyConfig(config => config.SetShowModifiers(expanded: false, value), previewExpanded: false);
    }

    [UIValue("CollapsedShowNames")]
    public bool CollapsedShowNames
    {
        get => Config.GetShowNames(expanded: false);
        set => ApplyConfig(config => config.SetShowNames(expanded: false, value), previewExpanded: false);
    }

    [UIValue("CollapsedShowAccuracy")]
    public bool CollapsedShowAccuracy
    {
        get => Config.GetShowAccuracy(expanded: false);
        set => ApplyConfig(config => config.SetShowAccuracy(expanded: false, value), previewExpanded: false);
    }

    [UIValue("CollapsedShowScore")]
    public bool CollapsedShowScore
    {
        get => Config.GetShowScore(expanded: false);
        set => ApplyConfig(config => config.SetShowScore(expanded: false, value), previewExpanded: false);
    }

    [UIValue("ExpandedBackgroundOpacity")]
    public float ExpandedBackgroundOpacity
    {
        get => (float)Config.GetBackgroundOpacity(expanded: true);
        set => ApplyConfig(config => config.SetBackgroundOpacity(expanded: true, value), previewExpanded: true);
    }

    [UIValue("ExpandedShowHighlight")]
    public bool ExpandedShowHighlight
    {
        get => Config.GetShowHighlight(expanded: true);
        set => ApplyConfig(config => config.SetShowHighlight(expanded: true, value), previewExpanded: true);
    }

    [UIValue("ExpandedShowPp")]
    public bool ExpandedShowPp
    {
        get => Config.GetShowPp(expanded: true);
        set => ApplyConfig(config => config.SetShowPp(expanded: true, value), previewExpanded: true);
    }

    [UIValue("ExpandedShowModifiers")]
    public bool ExpandedShowModifiers
    {
        get => Config.GetShowModifiers(expanded: true);
        set => ApplyConfig(config => config.SetShowModifiers(expanded: true, value), previewExpanded: true);
    }

    [UIValue("ExpandedShowNames")]
    public bool ExpandedShowNames
    {
        get => Config.GetShowNames(expanded: true);
        set => ApplyConfig(config => config.SetShowNames(expanded: true, value), previewExpanded: true);
    }

    [UIValue("ExpandedShowAccuracy")]
    public bool ExpandedShowAccuracy
    {
        get => Config.GetShowAccuracy(expanded: true);
        set => ApplyConfig(config => config.SetShowAccuracy(expanded: true, value), previewExpanded: true);
    }

    [UIValue("ExpandedShowScore")]
    public bool ExpandedShowScore
    {
        get => Config.GetShowScore(expanded: true);
        set => ApplyConfig(config => config.SetShowScore(expanded: true, value), previewExpanded: true);
    }

    [UIValue("Enabled")]
    public bool Enabled
    {
        get => Config.Enabled;
        set => ApplyConfig(config => config.Enabled = value);
    }

    [UIValue("EnableDesktopOverlay")]
    public bool EnableDesktopOverlay
    {
        get => Config.EnableDesktopOverlay;
        set => ApplyConfig(config => config.EnableDesktopOverlay = value);
    }

    [UIValue("PositionPreset")]
    public string PositionPreset
    {
        get => Config.PositionPreset;
        set => ApplyConfig(config => config.PositionPreset = string.IsNullOrWhiteSpace(value) ? "AboveMultiplier" : value);
    }

    [UIValue("PositionPresets")]
    public IReadOnlyList<string> PositionPresets { get; } = new[]
    {
        "BelowCombo",
        "AboveCombo",
        "BelowMultiplier",
        "AboveMultiplier",
        "BelowEnergy",
        "AboveHighway"
    };

    [UIAction("FormatPositionPreset")]
    public string FormatPositionPreset(object value)
    {
        var text = value?.ToString() ?? string.Empty;
        return text switch
        {
            "BelowCombo" => "Below Combo",
            "AboveCombo" => "Above Combo",
            "BelowMultiplier" => "Below Multiplier",
            "AboveMultiplier" => "Above Multiplier",
            "BelowEnergy" => "Below Energy",
            "AboveHighway" => "Over Highway",
            _ => text
        };
    }

    [UIValue("InGameOverlayScale")]
    public float InGameOverlayScale
    {
        get => (float)Config.InGameOverlayScale;
        set => ApplyConfig(config =>
        {
            if (!Mathf.Approximately((float)config.InGameOverlayScale, value))
                previewContext?.Placement.Begin();
            config.InGameOverlayScale = value;
        });
    }

    [UIValue("DesktopOverlayScale")]
    public float DesktopOverlayScale
    {
        get => (float)Config.DesktopOverlayScale;
        set => ApplyConfig(config => config.DesktopOverlayScale = value);
    }

    [UIValue("UpdateIntervalSeconds")]
    public float UpdateIntervalSeconds
    {
        get => (float)Config.UpdateIntervalSeconds;
        set => ApplyConfig(config => config.UpdateIntervalSeconds = value);
    }

    [UIValue("DisplayModes")]
    public IReadOnlyList<string> DisplayModes { get; } = new[]
    {
        OverlayConfig.AutomaticMode,
        OverlayConfig.CompactMode,
        OverlayConfig.ExpandedMode
    };

    [UIValue("DisplayMode")]
    public string DisplayMode
    {
        get => Config.DisplayMode;
        set => ApplyConfig(config => config.DisplayMode = value, resetPreview: true);
    }

    [UIValue("AutomaticModeSelected")]
    public bool AutomaticModeSelected => Config.DisplayMode == OverlayConfig.AutomaticMode;

    [UIValue("ExpandOnBreakSeconds")]
    public float ExpandOnBreakSeconds
    {
        get => (float)Config.ExpandOnBreakSeconds;
        set => ApplyConfig(config => config.ExpandOnBreakSeconds = value);
    }

    [UIValue("MainVisiblePlayerCount")]
    public int MainVisiblePlayerCount
    {
        get => Config.AlwaysExpand ? ExpandedVisiblePlayerCount : VisiblePlayerCount;
        set
        {
            if (Config.AlwaysExpand)
            {
                ExpandedVisiblePlayerCount = value;
            }
            else
            {
                VisiblePlayerCount = value;
            }
        }
    }

    [UIValue("VisiblePlayerCount")]
    public int VisiblePlayerCount
    {
        get => Config.VisiblePlayerCount;
        set => ApplyConfig(config =>
        {
            if (config.VisiblePlayerCount != value) previewContext?.Placement.ExtendIfActive();
            config.VisiblePlayerCount = value;
        }, previewExpanded: false);
    }

    [UIValue("ExpandedVisiblePlayerCount")]
    public int ExpandedVisiblePlayerCount
    {
        get => Config.ExpandedVisiblePlayerCount;
        set => ApplyConfig(config =>
        {
            if (config.ExpandedVisiblePlayerCount != value) previewContext?.Placement.ExtendIfActive();
            config.ExpandedVisiblePlayerCount = value;
        }, previewExpanded: true);
    }

    [UIAction("FormatIdentity")]
    public string FormatIdentity(object value) => value?.ToString() ?? string.Empty;

    [UIAction("SelectBeatLeader")]
    public void SelectBeatLeader()
    {
        if (!BeatLeaderSelected)
        {
            ApplyConfig(config => config.LeaderboardSource = "BeatLeader", refreshData: true);
        }
    }

    [UIAction("SelectScoreSaber")]
    public void SelectScoreSaber()
    {
        if (!ScoreSaberSelected)
        {
            ApplyConfig(config => config.LeaderboardSource = "ScoreSaber", refreshData: true);
        }

        _ = LoadScoreSaberRealmsAsync();
    }

    private async Task LoadScoreSaberRealmsAsync()
    {
        var coordinator = plugin?.RuntimeCoordinator;
        if (coordinator == null || loadingScoreSaberRealms || scoreSaberRealmListLoaded)
        {
            return;
        }

        loadingScoreSaberRealms = true;
        if (scoreSaberRealmDropdown != null) scoreSaberRealmDropdown.Interactable = false;
        try
        {
            var result = await coordinator.GetScoreSaberRealmsAsync(CancellationToken.None);
            if (result.IsSuccess && result.Value != null)
            {
                var names = new Dictionary<int, string>();
                foreach (var realm in result.Value)
                {
                    if (realm != null && realm.Id > 0 && !string.IsNullOrWhiteSpace(realm.Name))
                    {
                        names[realm.Id] = realm.Name!.Trim();
                    }
                }

                scoreSaberRealmNames = names;
                scoreSaberRealmListLoaded = names.Count > 0;
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[BeatRelay] Failed to load ScoreSaber realms: " + ex.Message);
        }
        finally
        {
            loadingScoreSaberRealms = false;
            if (this != null)
            {
                RefreshScoreSaberRealmDropdown();
            }
        }
    }

    private void RefreshScoreSaberRealmDropdown()
    {
        if (scoreSaberRealmDropdown == null)
        {
            return;
        }

        var ids = ScoreSaberRealmIds;
        scoreSaberRealmDropdown.Values = ids;
        scoreSaberRealmDropdown.UpdateChoices();
        scoreSaberRealmDropdown.ReceiveValue();
        scoreSaberRealmDropdown.Interactable = !loadingScoreSaberRealms && scoreSaberRealmListLoaded && ids.Length > 1;
    }

    [UIAction("ConfirmResetDefaults")]
    public void ConfirmResetDefaults()
    {
        if (plugin == null)
        {
            return;
        }

        var defaults = new OverlayConfig();
        plugin.Config.LeaderboardSource = defaults.LeaderboardSource;
        plugin.Config.ScoreSaberRealmId = defaults.ScoreSaberRealmId;
        plugin.Config.DisplayMode = defaults.DisplayMode;
        plugin.Config.ShowPp = defaults.ShowPp;
        plugin.Config.ShowModifiers = defaults.ShowModifiers;
        plugin.Config.ShowNames = defaults.ShowNames;
        plugin.Config.ShowAccuracy = defaults.ShowAccuracy;
        plugin.Config.ShowScore = defaults.ShowScore;
        plugin.Config.BackgroundOpacity = defaults.BackgroundOpacity;
        plugin.Config.ShowHighlight = defaults.ShowHighlight;
        plugin.Config.CollapsedBackgroundOpacity = defaults.CollapsedBackgroundOpacity;
        plugin.Config.CollapsedShowHighlight = defaults.CollapsedShowHighlight;
        plugin.Config.CollapsedShowPp = defaults.CollapsedShowPp;
        plugin.Config.CollapsedShowModifiers = defaults.CollapsedShowModifiers;
        plugin.Config.CollapsedShowNames = defaults.CollapsedShowNames;
        plugin.Config.CollapsedShowAccuracy = defaults.CollapsedShowAccuracy;
        plugin.Config.CollapsedShowScore = defaults.CollapsedShowScore;
        plugin.Config.ExpandedBackgroundOpacity = defaults.ExpandedBackgroundOpacity;
        plugin.Config.ExpandedShowHighlight = defaults.ExpandedShowHighlight;
        plugin.Config.ExpandedShowPp = defaults.ExpandedShowPp;
        plugin.Config.ExpandedShowModifiers = defaults.ExpandedShowModifiers;
        plugin.Config.ExpandedShowNames = defaults.ExpandedShowNames;
        plugin.Config.ExpandedShowAccuracy = defaults.ExpandedShowAccuracy;
        plugin.Config.ExpandedShowScore = defaults.ExpandedShowScore;
        plugin.Config.Enabled = defaults.Enabled;
        plugin.Config.EnableDesktopOverlay = defaults.EnableDesktopOverlay;
        plugin.Config.OverlayScale = defaults.OverlayScale;
        plugin.Config.InGameOverlayScale = defaults.InGameOverlayScale;
        plugin.Config.DesktopOverlayScale = defaults.DesktopOverlayScale;
        plugin.Config.UpdateIntervalSeconds = defaults.UpdateIntervalSeconds;
        plugin.Config.ExpandOnBreakSeconds = defaults.ExpandOnBreakSeconds;
        plugin.Config.VisiblePlayerCount = defaults.VisiblePlayerCount;
        plugin.Config.ExpandedVisiblePlayerCount = defaults.ExpandedVisiblePlayerCount;
        plugin.Config.PositionPreset = defaults.PositionPreset;
        CommitAndRefresh(previewExpanded: null, resetPreview: true, refreshData: true);
        RefreshScoreSaberRealmDropdown();
    }

    private OverlayConfig Config => plugin?.Config ?? new OverlayConfig();

    private void ApplyConfig(
        Action<OverlayConfig> apply,
        bool? previewExpanded = null,
        bool resetPreview = false,
        bool refreshData = false)
    {
        if (plugin == null || !settingsReady || refreshingBindings)
        {
            return;
        }

        apply(plugin.Config);
        CommitAndRefresh(previewExpanded, resetPreview, refreshData);
    }

    private void CommitAndRefresh(bool? previewExpanded, bool resetPreview, bool refreshData)
    {
        if (plugin == null)
        {
            return;
        }

        plugin.Config.Normalize();
        plugin.ConfigManager?.Save(plugin.Config);
        plugin.RuntimeCoordinator?.RefreshOverlayConfiguration();
        if (resetPreview)
        {
            previewContext?.ResetLayout();
        }
        else if (previewExpanded is bool expanded)
        {
            previewContext?.ShowLayout(expanded);
        }
        else if (!refreshData)
        {
            previewContext?.UpdatePreview();
        }

        if (refreshData)
        {
            previewContext?.RefreshPreview();
        }

        ApplyLeaderboardButtonGradients();
        NotifyAll();
    }

    private void NotifyAll()
    {
        // Applying a bound Unity toggle value can fire its change callback.
        refreshingBindings = true;
        try
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
        finally
        {
            refreshingBindings = false;
        }
    }

    private void Notify(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private void ApplyLeaderboardButtonGradients()
    {
        EnsureGradientSprites();
        ApplyButtonBackground(
            beatLeaderButton,
            BeatLeaderSelected ? beatLeaderGradientSprite : null,
            BeatLeaderSelected ? Color.white : new Color(0.11f, 0.14f, 0.19f, 1f));
        ApplyButtonBackground(
            scoreSaberButton,
            ScoreSaberSelected ? scoreSaberGradientSprite : null,
            ScoreSaberSelected ? Color.white : new Color(0.17f, 0.13f, 0.09f, 1f));
    }

    private static void ApplyButtonBackground(NoTransitionsButton? button, Sprite? sprite, Color color)
    {
        if (button == null)
        {
            return;
        }

        var image = button.targetGraphic as Image ?? button.GetComponent<Image>();
        if (image == null)
        {
            return;
        }

        image.sprite = sprite;
        image.type = sprite == null ? Image.Type.Sliced : Image.Type.Simple;
        image.color = color;
    }

    private static void EnsureGradientSprites()
    {
        beatLeaderGradientSprite ??= CreateGradientSprite(
            "BL_LeaderboardButton_BeatLeader",
            new Color32(0xC8, 0x22, 0x95, 0xFF),
            new Color32(0x7B, 0x20, 0xED, 0xFF));
        scoreSaberGradientSprite ??= CreateGradientSprite(
            "BL_LeaderboardButton_ScoreSaber",
            new Color32(0xFF, 0xDD, 0x18, 0xFF),
            new Color32(0xE7, 0xAE, 0x00, 0xFF));
    }

    private static Sprite CreateGradientSprite(string name, Color32 left, Color32 right)
    {
        const int Width = 64;
        const int Height = 16;
        var texture = new Texture2D(Width, Height, TextureFormat.RGBA32, mipChain: false)
        {
            name = name,
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear
        };

        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var t = Width <= 1 ? 0f : x / (float)(Width - 1);
                texture.SetPixel(x, y, Color.Lerp(left, right, t));
            }
        }

        texture.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return Sprite.Create(texture, new Rect(0f, 0f, Width, Height), new Vector2(0.5f, 0.5f), 100f);
    }
}
#endif
