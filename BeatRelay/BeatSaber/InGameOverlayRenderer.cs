#if NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text;
using BeatRelay.BeatLeader;
using BeatRelay.Config;
using BeatRelay.Diagnostics;
using BeatRelay.UI;
using TMPro;
using UnityEngine;
using DesktopTextureKey = (string, int, int, int, bool, UnityEngine.FontStyle, UnityEngine.TextAnchor, UnityEngine.Color);

namespace BeatRelay.BeatSaber;

public sealed partial class InGameOverlayRenderer : MonoBehaviour
{
    private const int MaxWorldLines = OverlayConfig.MaxVisiblePlayerCount;
    private const float WorldRowScale = 1.8f;
    private const float WorldBodyFontSize = 0.39f;
    private const float WorldRowNameX = 0.17f;
    private const float WorldRowTextYOffset = -0.012f;
    private const float WorldRowExpandedValueX = 0.72f;
    private const float WorldBackgroundZ = 0.000f;
    private const float WorldHighlightZ = -0.002f;
    private const float WorldTextZ = -0.006f;
    private const int WorldTextSortingOrder = 100;
    private const float NoFailHighlightWaveSeconds = 0.9f;
    private const string DefaultWorldPositionPreset = "AboveMultiplier";
    private static readonly Color WorldBackgroundTextureColor = new(0.02f, 0.025f, 0.035f, 1f);
    private static readonly Color BeatLeaderWash = new(0.70f, 0f, 0.70f, LeaderboardRowStyle.BeatLeaderWashAlpha);
    private static readonly Color ScoreSaberWash = new(1f, 210f / 255f, 10f / 255f, LeaderboardRowStyle.ScoreSaberWashAlpha);
    private static readonly Color WorldNoFailHighlightColor = new(0.72f, 0.20f, 0.24f, 0.95f);
    private readonly object sync = new();

    private OverlayConfig config = new();
    private OverlayViewModel viewModel = OverlayViewModel.Hidden();
    private bool showInWorld;
    private bool gameplayActive;
    private bool hudSuppressed;
    private bool customizationPreviewActive;
    private GameObject? worldRoot;
    private TMP_Text[]? worldLines;
    private TMP_Text[]? worldNameLines;
    private TMP_Text[]? worldValueLines;
    private GameObject? worldBackgroundObject;
    private GameObject? worldHighlightObject;
    private Mesh? worldQuadMesh;
    private GameObject[]? worldRowContainers;
    private Texture2D? worldPanelBackgroundTexture;
    private GameObject[]? worldDividers;
    private Texture2D? scoreSaberDivider;
    private Texture2D? beatLeaderDivider;
    private Texture2D? scoreSaberHighlight;
    private Texture2D? beatLeaderHighlight;
    private Texture2D? nfHighlight;
    private Texture2D? worldNoFailHighlightTexture;
    private bool forceWorldTextRefresh = true;
    private GUIStyle? panelStyle;
    private GUIStyle? rowStyle;
    private Texture2D? desktopPanelBackgroundTexture;
    private bool checkedPreferredFontAvailability;
    private bool preferredFontAvailable;
    private float? lastConfiguredScale;
    private float? lastConfiguredDesktopBackgroundOpacity;
    private readonly OverlayExpansionTransition expansionTransition = new();
    private readonly OverlayRowMotion compactMotion = new();
    private readonly OverlayRowMotion fullMotion = new();
    private float entranceProgress = 1f;

    public void SetEntranceProgress(float progress)
    {
        progress = Mathf.Clamp01(progress);
        if (entranceProgress == progress) return;
        entranceProgress = progress;
        forceWorldTextRefresh = true;
    }
    private readonly Dictionary<string, float> worldTextWidths = new(StringComparer.Ordinal);
    private readonly Dictionary<TMP_Text, WorldValueReveal> worldValueReveals = new();
    private float expansionBlend;
    private float targetExpansionBlend;
    private TMP_FontAsset? worldLinkedFont;
    private Material? worldLinkedFontMaterial;
    private bool worldTextPrewarmed;
    private IOverlayLogger? logger;
    private bool worldFontSelectionLogged;
    private bool desktopFontSelectionLogged;
    private bool desktopOverlayWasRendering;
    private string lastViewModelSignature = string.Empty;
    private float? noFailHighlightWaveStartTime;
    private bool countersPlusPositionLogged;
    private Transform? cachedCountersPlusBaseHud;
    private float cachedCountersPlusHudWidth = 3.2f;
    private float cachedCountersPlusHudHeight;
    private float cachedCountersPlusHudDepth = 7f;
    private float nextCountersPlusHudScanTime;
    private float nextWorldOverlayRecoveryLogTime;
    private float nextWorldOverlayRebuildAllowedTime;
    private long rendererRefreshCount;
    private double rendererRefreshTotalMilliseconds;
    private double rendererRefreshMaxMilliseconds;
    private float nextRendererPerformanceLogTime;
    private const float CountersPlusHudScanIntervalSeconds = 1.5f;

    public static InGameOverlayRenderer Create(OverlayConfig config, IOverlayLogger? logger = null)
    {
        var gameObject = new GameObject("BeatRelayRenderer");
        UnityEngine.Object.DontDestroyOnLoad(gameObject);
        var renderer = gameObject.AddComponent<InGameOverlayRenderer>();
        renderer.logger = logger;
        renderer.Configure(config);
        return renderer;
    }

    public void Configure(OverlayConfig overlayConfig)
    {
        if (overlayConfig == null)
        {
            throw new ArgumentNullException(nameof(overlayConfig));
        }

        lock (sync)
        {
            config = overlayConfig;
            desktopSnapshot = null;
            forceWorldTextRefresh = true;
            lastViewModelSignature = string.Empty;
        }

        RefreshBehaviourEnabled();
    }
    public void SetCustomizationPreviewActive(bool active)
    {
        lock (sync)
        {
            if (customizationPreviewActive != active)
            {
                compactMotion.Reset();
                fullMotion.Reset();
                forceWorldTextRefresh = true;
            }

            customizationPreviewActive = active;
            if (!active) MenuPreviewPose = null;
        }

        RefreshBehaviourEnabled();
    }

    public void SetViewModel(OverlayViewModel nextViewModel, bool immediate = false)
    {
        var normalizedViewModel = nextViewModel ?? OverlayViewModel.Hidden();
        lock (sync)
        {
            var previousMode = viewModel.Mode;
            var wasNoFailPenaltyActive = viewModel.NoFailPenaltyActive;

            var nextSignature = BuildViewModelSignature(normalizedViewModel, config);
            if (!customizationPreviewActive && string.Equals(nextSignature, lastViewModelSignature, StringComparison.Ordinal))
            {
                return;
            }

            viewModel = normalizedViewModel;
            desktopSnapshot = null;
            lastViewModelSignature = nextSignature;
            forceWorldTextRefresh = true;
            if (!wasNoFailPenaltyActive && viewModel.NoFailPenaltyActive)
            {
                noFailHighlightWaveStartTime = Time.time;
            }

            targetExpansionBlend = viewModel.Mode == OverlayMode.Expanded ? 1f : 0f;
            if (previousMode != viewModel.Mode)
            {
                forceWorldTextRefresh = true;
            }

            if (immediate || previousMode == OverlayMode.Hidden)
            {
                expansionTransition.Reset(targetExpansionBlend);
                expansionBlend = targetExpansionBlend;
            }
        }
    }

    public void SetPaused(bool paused)
    {
        lock (sync)
        {
            if (config.AlwaysCompact || viewModel.Mode == OverlayMode.Hidden) return;
            // A pause before the first hit has no new score snapshot on resume.
            targetExpansionBlend = paused || viewModel.Mode == OverlayMode.Expanded ? 1f : 0f;
            // Resume must process the next gameplay snapshot even if the score is unchanged.
            lastViewModelSignature = string.Empty;
            forceWorldTextRefresh = true;
        }
    }

    public void SetWorldVisible(bool visible)
    {
        var changed = false;
        lock (sync)
        {
            changed = showInWorld != visible;
            showInWorld = visible;
        }

        if (changed && !visible)
        {
            HideWorldOverlay();
        }

        RefreshBehaviourEnabled();
    }

    public void SetGameplayActive(bool active)
    {
        var shouldHide = false;
        lock (sync)
        {
            var wasActive = gameplayActive;
            gameplayActive = active;
            if (active)
            {
                if (!wasActive)
                {
                    worldTextPrewarmed = false;
                }
            }
            if (!active)
            {
                showInWorld = false;
                worldTextPrewarmed = false;
                shouldHide = !customizationPreviewActive;
            }
        }

        if (shouldHide)
        {
            HideWorldOverlay();
        }

        RefreshBehaviourEnabled();
    }

    public void SetHudSuppressed(bool suppressed)
    {
        var changed = false;
        lock (sync)
        {
            changed = hudSuppressed != suppressed;
            hudSuppressed = suppressed;
        }

        if (changed && suppressed)
        {
            HideWorldOverlay();
        }

        RefreshBehaviourEnabled();
    }

    public void Clear()
    {
        lock (sync)
        {
            viewModel = OverlayViewModel.Hidden();
            lastViewModelSignature = string.Empty;
            showInWorld = false;
            gameplayActive = false;
            panelStyle = null;
            rowStyle = null;
            ResetDesktopRankSlide();
            DesktopTekoTextRenderer.Clear();
            DestroyTexture(ref desktopPanelBackgroundTexture);
            if (worldNoFailHighlightTexture != null)
            {
                UnityEngine.Object.Destroy(worldNoFailHighlightTexture);
                worldNoFailHighlightTexture = null;
            }

            lastConfiguredScale = null;
            lastConfiguredDesktopBackgroundOpacity = null;
            expansionTransition.Reset(0d);
            entranceProgress = 1f;
            compactMotion.Reset();
            fullMotion.Reset();
            expansionBlend = 0f;
            targetExpansionBlend = 0f;
            DestroyWorldFontMaterials();
            worldLinkedFont = null;
            worldFontSelectionLogged = false;
            worldTextPrewarmed = false;
            noFailHighlightWaveStartTime = null;
            countersPlusPositionLogged = false;
            cachedCountersPlusBaseHud = null;
            cachedCountersPlusHudWidth = 3.2f;
            cachedCountersPlusHudHeight = 0f;
            cachedCountersPlusHudDepth = 7f;
            nextCountersPlusHudScanTime = 0f;
            HideWorldOverlay();
        }

        RefreshBehaviourEnabled();
    }

    private void OnDestroy()
    {
        // The world panel is its own DontDestroyOnLoad root, so it must be torn down explicitly.
        ResetWorldOverlay();
        DesktopTekoTextRenderer.Clear();
        DestroyTexture(ref desktopPanelBackgroundTexture);
        DestroyTexture(ref worldPanelBackgroundTexture);
        DestroyTexture(ref scoreSaberDivider);
        DestroyTexture(ref beatLeaderDivider);
        DestroyTexture(ref scoreSaberHighlight);
        DestroyTexture(ref beatLeaderHighlight);
        DestroyTexture(ref nfHighlight);
        DestroyTexture(ref worldNoFailHighlightTexture);
        DestroyWorldFontMaterials();
    }

    private static void DestroyTexture(ref Texture2D? texture)
    {
        if (texture != null)
        {
            UnityEngine.Object.Destroy(texture);
            texture = null;
        }
    }

    private void LateUpdate()
    {
        // After a failure the panel is rebuilt from scratch; wait briefly before trying again so an
        // error that repeats every frame does not rebuild the whole panel every frame.
        if (Time.unscaledTime < nextWorldOverlayRebuildAllowedTime)
        {
            return;
        }

        try
        {
            UpdateWorldOverlay();
        }
        catch (MissingReferenceException ex)
        {
            RecoverWorldOverlay("missing_reference", ex.Message);
        }
        catch (NullReferenceException ex)
        {
            RecoverWorldOverlay("null_reference", ex.Message);
        }
        catch (Exception ex)
        {
            RecoverWorldOverlay("unexpected_exception", ex.Message);
        }
    }

    private void RefreshBehaviourEnabled()
    {
        bool shouldBeEnabled;
        lock (sync)
        {
            shouldBeEnabled = config.Enabled
                && (customizationPreviewActive || (gameplayActive && !hudSuppressed));
            if (shouldBeEnabled && !enabled)
            {
                forceWorldTextRefresh = true;
            }
        }

        if (enabled == shouldBeEnabled)
        {
            return;
        }

        if (!shouldBeEnabled)
        {
            HideWorldOverlay();
            if (desktopOverlayWasRendering)
            {
                desktopOverlayWasRendering = false;
                ResetDesktopRankSlide();
                DesktopTekoTextRenderer.Clear();
            }
        }

        enabled = shouldBeEnabled;
    }

    private void UpdateWorldOverlay()
    {
        OverlayConfig currentConfig;
        OverlayViewModel currentViewModel;
        bool currentShowInWorld;
        bool currentGameplayActive;
        bool currentHudSuppressed;
        bool currentCustomizationPreviewActive;
        bool currentForceWorldTextRefresh;
        lock (sync)
        {
            currentConfig = config;
            currentViewModel = viewModel;
            currentShowInWorld = showInWorld;
            currentGameplayActive = gameplayActive;
            currentHudSuppressed = hudSuppressed;
            currentCustomizationPreviewActive = customizationPreviewActive;
            currentForceWorldTextRefresh = forceWorldTextRefresh;
        }

        if (!currentCustomizationPreviewActive && !currentGameplayActive)
        {
            return;
        }

        var previousExpansionBlend = expansionBlend;
        expansionBlend = (float)expansionTransition.Advance(targetExpansionBlend, Time.unscaledDeltaTime,
            currentViewModel.Rows.Count);
        currentForceWorldTextRefresh |= previousExpansionBlend != expansionBlend;
        if (currentCustomizationPreviewActive)
        {
            EnsureWorldOverlay();
            if (!IsWorldOverlayUsable())
            {
                ResetWorldOverlay();
                EnsureWorldOverlay();
            }

            if (!IsWorldOverlayUsable())
            {
                return;
            }

            var shouldShowPreview = currentConfig.Enabled && currentShowInWorld && currentViewModel.Mode != OverlayMode.Hidden;
            SetActiveIfChanged(worldRoot, shouldShowPreview);
            if (!shouldShowPreview)
            {
                return;
            }

            PositionWorldPanelForCustomizationPreview(currentConfig);
            if (!worldTextPrewarmed)
            {
                PrewarmWorldTextMeshes();
                worldTextPrewarmed = true;
            }

            if (currentViewModel.IsPreviewLoading)
            {
                DrawPreviewSkeleton(currentConfig, currentViewModel);
                return;
            }

            var previewAnimationActive = HasWorldAnimationInProgress();
            previewAnimationActive |= compactMotion.Advance(new OverlayRowWindow(currentViewModel.Rows, currentConfig.VisiblePlayerCount), Time.unscaledDeltaTime);
            previewAnimationActive |= fullMotion.Advance(new OverlayRowWindow(currentViewModel.Rows, currentConfig.ExpandedVisiblePlayerCount), Time.unscaledDeltaTime);
            if (currentForceWorldTextRefresh || previewAnimationActive)
            {
                var renderStarted = currentConfig.DebugLogging
                    ? System.Diagnostics.Stopwatch.GetTimestamp()
                    : 0L;
                ApplyWorldText(currentConfig, currentViewModel);
                if (currentConfig.DebugLogging)
                {
                    RecordRendererPerformance(renderStarted, "customizer");
                }
                lock (sync)
                {
                    forceWorldTextRefresh = false;
                }
            }

            return;
        }

        EnsureWorldOverlay();
        if (!IsWorldOverlayUsable())
        {
            ResetWorldOverlay();
            EnsureWorldOverlay();
        }

        if (!IsWorldOverlayUsable())
        {
            return;
        }

        var shouldShow = currentGameplayActive && !currentHudSuppressed && currentShowInWorld && currentConfig.Enabled && currentViewModel.Mode != OverlayMode.Hidden;
        SetActiveIfChanged(worldRoot, shouldShow);
        if (!shouldShow)
        {
            return;
        }

        PositionWorldPanel(currentConfig);
        if (!worldTextPrewarmed)
        {
            PrewarmWorldTextMeshes();
            worldTextPrewarmed = true;
        }
        var animationActive = HasWorldAnimationInProgress();
        if (currentForceWorldTextRefresh || animationActive)
        {
            var renderStarted = currentConfig.DebugLogging
                ? System.Diagnostics.Stopwatch.GetTimestamp()
                : 0L;
            ApplyWorldText(currentConfig, currentViewModel);
            if (currentConfig.DebugLogging)
            {
                RecordRendererPerformance(renderStarted, "gameplay");
            }
            lock (sync)
            {
                forceWorldTextRefresh = false;
            }
        }
    }

    private void RecordRendererPerformance(long startedTimestamp, string mode)
    {
        var elapsedMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - startedTimestamp)
            * 1000d
            / System.Diagnostics.Stopwatch.Frequency;
        rendererRefreshCount++;
        rendererRefreshTotalMilliseconds += elapsedMilliseconds;
        rendererRefreshMaxMilliseconds = Math.Max(rendererRefreshMaxMilliseconds, elapsedMilliseconds);

        if (!config.DebugLogging || Time.unscaledTime < nextRendererPerformanceLogTime)
        {
            return;
        }

        nextRendererPerformanceLogTime = Time.unscaledTime + 30f;
        var averageMilliseconds = rendererRefreshCount <= 0
            ? 0d
            : rendererRefreshTotalMilliseconds / rendererRefreshCount;
        logger?.Info(
            "performance_renderer_summary",
            $"mode={mode}; refreshes={rendererRefreshCount}; averageMs={averageMilliseconds:0.###}; maxMs={rendererRefreshMaxMilliseconds:0.###}");
        rendererRefreshCount = 0;
        rendererRefreshTotalMilliseconds = 0d;
        rendererRefreshMaxMilliseconds = 0d;
    }

    private void RecoverWorldOverlay(string reason, string detail)
    {
        ResetWorldOverlay();
        nextWorldOverlayRebuildAllowedTime = Time.unscaledTime + 0.5f;
        lock (sync)
        {
            forceWorldTextRefresh = true;
            worldTextPrewarmed = false;
        }

        if (Time.unscaledTime >= nextWorldOverlayRecoveryLogTime)
        {
            nextWorldOverlayRecoveryLogTime = Time.unscaledTime + 2f;
            logger?.Warn("runtime_world_overlay_recovered", $"reason={reason}; detail={detail}");
        }
    }

    private void OnGUI()
    {
        if (Event.current != null && Event.current.type != EventType.Repaint)
        {
            return;
        }

        var previousMatrix = GUI.matrix;
        GUI.matrix = Matrix4x4.identity;

        OverlayConfig currentConfig;
        OverlayViewModel currentViewModel;
        bool currentGameplayActive;
        bool currentHudSuppressed;
        bool currentCustomizationPreviewActive;
        lock (sync)
        {
            currentConfig = config;
            currentViewModel = viewModel;
            currentGameplayActive = gameplayActive;
            currentHudSuppressed = hudSuppressed;
            currentCustomizationPreviewActive = customizationPreviewActive;
        }

        var shouldRenderDesktop = currentGameplayActive
            && !currentHudSuppressed
            && currentConfig.Enabled
            && currentConfig.EnableDesktopOverlay
            && currentViewModel.Mode != OverlayMode.Hidden;
        if (!shouldRenderDesktop)
        {
            if (desktopOverlayWasRendering)
            {
                desktopOverlayWasRendering = false;
                ResetDesktopRankSlide();
                DesktopTekoTextRenderer.Clear();
            }

            GUI.matrix = previousMatrix;
            return;
        }

        desktopOverlayWasRendering = true;
        var arrival = currentCustomizationPreviewActive ? 1f : OverlayRowMotion.Entrance(entranceProgress, 0, 1);
        if (arrival <= 0f)
        {
            GUI.matrix = previousMatrix;
            return;
        }
        var scaled = (float)Math.Max(0.5, currentConfig.DesktopOverlayScale);
        EnsureStyles(scaled, GetBackgroundOpacity01(currentConfig, expanded: true));
        var oldColor = GUI.color;
        var oldContent = GUI.contentColor;
        var oldBackground = GUI.backgroundColor;
        var oldDepth = GUI.depth;
        try
        {
            GUI.depth = -1000;
            GUI.color = new Color(1f, 1f, 1f, arrival);
            GUI.contentColor = Color.white;
            GUI.backgroundColor = Color.white;
            DrawDesktopLeaderboard(currentConfig, currentViewModel, scaled, currentCustomizationPreviewActive ? 1f : entranceProgress);
        }
        finally
        {
            GUI.matrix = previousMatrix;
            GUI.color = oldColor;
            GUI.contentColor = oldContent;
            GUI.backgroundColor = oldBackground;
            GUI.depth = oldDepth;
        }
    }

    private void EnsureWorldOverlay()
    {
        if (IsWorldOverlayUsable())
        {
            return;
        }

        ResetWorldOverlay();

        worldRoot = new GameObject("BeatRelayWorldPanel");
        UnityEngine.Object.DontDestroyOnLoad(worldRoot);
        worldRoot.SetActive(false);
        worldLines = new TMP_Text[MaxWorldLines];
        worldNameLines = new TMP_Text[MaxWorldLines];
        worldValueLines = new TMP_Text[MaxWorldLines];
        worldRowContainers = new GameObject[MaxWorldLines];
        worldPanelBackgroundTexture = MakeTexture(WorldBackgroundTextureColor);
        EnsureRowTextures();
        worldDividers = new GameObject[MaxWorldLines];

        worldBackgroundObject = CreateWorldQuad("Background", worldRoot.transform, worldPanelBackgroundTexture, new Color(1f, 1f, 1f, 0.88f), WorldTextSortingOrder - 3);
        worldHighlightObject = CreateWorldQuad("LocalHighlight", worldRoot.transform, beatLeaderHighlight, Color.white, WorldTextSortingOrder - 2);
        worldHighlightObject.SetActive(false);
        if (QuadMaterialSource == "legacy")
        {
            logger?.Warn("world_overlay_no_glow_unavailable", $"Panel uses the {QuadMaterialSource} material; it may glow under bloom.");
        }

        for (var i = 0; i < worldLines.Length; i++)
        {
            var rowContainer = new GameObject("Row" + i);
            rowContainer.transform.SetParent(worldRoot.transform, false);
            rowContainer.transform.localPosition = Vector3.zero;
            worldRowContainers[i] = rowContainer;
            var divider = CreateWorldQuad("Divider", rowContainer.transform, beatLeaderDivider, Color.white, WorldTextSortingOrder - 1);
            divider.SetActive(false);
            worldDividers[i] = divider;

            var lineObject = new GameObject("Line" + i);
            lineObject.transform.SetParent(rowContainer.transform, false);
            lineObject.transform.localPosition = new Vector3(0f, 0f, WorldTextZ);
            var textMesh = lineObject.AddComponent<TextMeshPro>();
            var rectTransform = textMesh.rectTransform;
            rectTransform.anchorMin = new Vector2(0f, 1f);
            rectTransform.anchorMax = new Vector2(0f, 1f);
            rectTransform.pivot = new Vector2(0f, 1f);
            rectTransform.sizeDelta = new Vector2(1.35f, 0.12f);
            textMesh.alignment = TextAlignmentOptions.TopLeft;
            textMesh.fontSize = WorldBodyFontSize;
            SetTextWrapping(textMesh, noWrap: true);
            textMesh.overflowMode = TextOverflowModes.Overflow;
            textMesh.richText = false;
            textMesh.color = Color.white;
            textMesh.raycastTarget = false;
            ConfigureWorldTextRenderer(textMesh);
            worldLines[i] = textMesh;

            var nameObject = new GameObject("Line" + i + "Name");
            nameObject.transform.SetParent(rowContainer.transform, false);
            nameObject.transform.localPosition = new Vector3(WorldRowNameX, 0f, WorldTextZ);
            var nameText = nameObject.AddComponent<TextMeshPro>();
            var nameRectTransform = nameText.rectTransform;
            nameRectTransform.anchorMin = new Vector2(0f, 1f);
            nameRectTransform.anchorMax = new Vector2(0f, 1f);
            nameRectTransform.pivot = new Vector2(0f, 1f);
            nameRectTransform.sizeDelta = new Vector2(0.46f, 0.12f);
            nameText.alignment = TextAlignmentOptions.TopLeft;
            nameText.fontSize = WorldBodyFontSize;
            SetTextWrapping(nameText, noWrap: true);
            nameText.overflowMode = TextOverflowModes.Ellipsis;
            nameText.richText = false;
            nameText.color = Color.white;
            nameText.raycastTarget = false;
            ConfigureWorldTextRenderer(nameText);
            nameText.gameObject.SetActive(false);
            worldNameLines[i] = nameText;

            var valueObject = new GameObject("Line" + i + "Value");
            valueObject.transform.SetParent(rowContainer.transform, false);
            valueObject.transform.localPosition = new Vector3(WorldRowExpandedValueX, 0f, WorldTextZ);
            var valueText = valueObject.AddComponent<TextMeshPro>();
            var valueRectTransform = valueText.rectTransform;
            valueRectTransform.anchorMin = new Vector2(0f, 1f);
            valueRectTransform.anchorMax = new Vector2(0f, 1f);
            valueRectTransform.pivot = new Vector2(1f, 1f);
            valueRectTransform.sizeDelta = new Vector2(0.26f, 0.12f);
            valueText.alignment = TextAlignmentOptions.TopRight;
            valueText.fontSize = WorldBodyFontSize;
            SetTextWrapping(valueText, noWrap: true);
            valueText.overflowMode = TextOverflowModes.Overflow;
            valueText.richText = true;
            valueText.color = Color.white;
            valueText.raycastTarget = false;
            ConfigureWorldTextRenderer(valueText);
            valueText.gameObject.SetActive(false);
            worldValueLines[i] = valueText;
        }

        ApplyWorldFont();
    }

    private bool IsWorldOverlayUsable()
    {
        if (!IsUnityObjectAlive(worldRoot)
            || !IsUnityObjectAlive(worldBackgroundObject)
            || !IsUnityObjectAlive(worldHighlightObject)
            || worldLines == null
            || worldNameLines == null
            || worldValueLines == null
            || worldDividers == null
            || worldRowContainers == null
            || worldLines.Length != MaxWorldLines
            || worldNameLines.Length != MaxWorldLines
            || worldValueLines.Length != MaxWorldLines
            || worldRowContainers.Length != MaxWorldLines)
        {
            return false;
        }

        for (var i = 0; i < MaxWorldLines; i++)
        {
            if (!IsUnityObjectAlive(worldLines[i])
                || !IsUnityObjectAlive(worldNameLines[i])
                || !IsUnityObjectAlive(worldValueLines[i])
                || !IsUnityObjectAlive(worldDividers[i])
                || !IsUnityObjectAlive(worldRowContainers[i]))
            {
                return false;
            }
        }

        return true;
    }

    private void ResetWorldOverlay()
    {
        worldTextWidths.Clear();
        worldValueReveals.Clear();
        // Each quad owns a material created at runtime; destroying the GameObject does not free it.
        DestroyQuadMaterial(previewSkeleton);
        previewSkeleton = null;
        DestroyTexture(ref skeletonTexture);
        DestroyQuadMaterial(worldBackgroundObject);
        DestroyQuadMaterial(worldHighlightObject);
        if (worldDividers != null)
            foreach (var divider in worldDividers) DestroyQuadMaterial(divider);
        if (IsUnityObjectAlive(worldRoot))
        {
            UnityEngine.Object.Destroy(worldRoot);
        }

        if (worldQuadMesh != null) UnityEngine.Object.Destroy(worldQuadMesh);
        worldQuadMesh = null;
        worldRoot = null;
        worldLines = null;
        worldNameLines = null;
        worldValueLines = null;
        worldBackgroundObject = null;
        worldHighlightObject = null;
        worldRowContainers = null;
        DestroyTexture(ref worldPanelBackgroundTexture);
        worldDividers = null;
        worldTextPrewarmed = false;
        forceWorldTextRefresh = true;
    }

    private static void DestroyQuadMaterial(GameObject? quad)
    {
        if (!IsUnityObjectAlive(quad))
        {
            return;
        }

        var renderer = quad!.GetComponent<MeshRenderer>();
        if (renderer != null && renderer.sharedMaterial != null)
        {
            UnityEngine.Object.Destroy(renderer.sharedMaterial);
        }
    }

    private static bool IsUnityObjectAlive(UnityEngine.Object? unityObject)
    {
        return unityObject != null;
    }

    private void HideWorldOverlay()
    {
        if (worldLines != null)
        {
            for (var i = 0; i < worldLines.Length; i++)
            {
                var line = worldLines[i];
                if (line == null)
                {
                    continue;
                }

                ClearAndHideWorldLine(line);
            }
        }

        if (worldValueLines != null)
        {
            for (var i = 0; i < worldValueLines.Length; i++)
            {
                var line = worldValueLines[i];
                if (line == null)
                {
                    continue;
                }

                ClearAndHideWorldLine(line);
            }
        }

        if (worldNameLines != null)
        {
            for (var i = 0; i < worldNameLines.Length; i++)
            {
                var line = worldNameLines[i];
                if (line == null)
                {
                    continue;
                }

                ClearAndHideWorldLine(line);
            }
        }

        if (worldBackgroundObject != null)
        {
            SetActiveIfChanged(worldBackgroundObject, false);
        }

        if (worldHighlightObject != null)
        {
            SetActiveIfChanged(worldHighlightObject, false);
        }

        if (worldRoot != null)
        {
            SetActiveIfChanged(worldRoot, false);
        }
    }

    private void PositionWorldPanel(OverlayConfig currentConfig)
    {
        if (worldRoot == null)
        {
            return;
        }

        if (worldRoot.transform.parent != null)
        {
            worldRoot.transform.SetParent(null, true);
        }

        if (TryResolveCountersPlusWorldPose(currentConfig.PositionPreset, out var countersPlusPosition, out var countersPlusRotation))
        {
            worldRoot.transform.position = countersPlusPosition;
            worldRoot.transform.rotation = countersPlusRotation;
        }
        else
        {
            worldRoot.transform.position = GetWorldPosition(currentConfig);
            worldRoot.transform.rotation = GetWorldRotation(currentConfig);
        }

        worldRoot.transform.localScale = Vector3.one * (float)Math.Max(1.0, Math.Min(4.0, currentConfig.GetEffectiveInGameOverlayScale()));
    }

    internal static readonly Pose CloseupPose = new(new Vector3(0f, 1.70f, 3.35f), Quaternion.identity);
    internal Pose? MenuPreviewPose { get; set; }

    private void PositionWorldPanelForCustomizationPreview(OverlayConfig currentConfig)
    {
        if (worldRoot == null)
        {
            return;
        }

        if (worldRoot.transform.parent != null)
        {
            worldRoot.transform.SetParent(null, true);
        }

        var pose = MenuPreviewPose ?? CloseupPose;
        worldRoot.transform.SetPositionAndRotation(pose.position, pose.rotation);
        worldRoot.transform.localScale = Vector3.one * (float)Math.Max(1.0, Math.Min(4.0, currentConfig.GetEffectiveInGameOverlayScale()));
    }

    private static Vector3 GetWorldPosition(OverlayConfig currentConfig)
    {
        if (TryResolveWorldPreset(currentConfig.PositionPreset, out var presetPosition, out _))
        {
            return presetPosition;
        }

        TryResolveWorldPreset(DefaultWorldPositionPreset, out presetPosition, out _);
        return presetPosition;
    }

    private static Quaternion GetWorldRotation(OverlayConfig currentConfig)
    {
        if (TryResolveWorldPreset(currentConfig.PositionPreset, out _, out var presetRotation))
        {
            return presetRotation;
        }

        TryResolveWorldPreset(DefaultWorldPositionPreset, out _, out presetRotation);
        return presetRotation;
    }

    private bool TryResolveCountersPlusWorldPose(string preset, out Vector3 position, out Quaternion rotation)
    {
        position = default;
        rotation = default;

        if (!TryGetCachedBaseHudPose(out var baseHud, out var hudWidth, out var hudHeight, out var hudDepth))
        {
            return false;
        }

        var anchor = ResolveCountersPlusAnchor(preset, hudWidth, hudHeight);
        position = HudPose(baseHud, anchor, hudHeight, hudDepth).position;
        rotation = baseHud.rotation;

        if (!countersPlusPositionLogged)
        {
            countersPlusPositionLogged = true;
            logger?.Info(
                "runtime_countersplus_position_resolved",
                $"preset={preset}; hudWidth={hudWidth:0.###}; hudHeight={hudHeight:0.###}; hudDepth={hudDepth:0.###}; anchor=({anchor.x:0.###},{anchor.y:0.###}); world=({position.x:0.###},{position.y:0.###},{position.z:0.###})");
        }

        return true;
    }

    internal static Pose ResolvePreviewPose(string preset, Transform hud, Transform combo)
    {
        var panel = combo.position;
        var anchor = ResolveCountersPlusAnchor(preset, Mathf.Abs(panel.x), panel.y);
        return HudPose(hud, anchor, panel.y, panel.z);
    }

    private static Pose HudPose(Transform baseHud, Vector2 anchor, float hudHeight, float hudDepth)
    {
        var origin = baseHud.position + baseHud.forward * hudDepth;
        origin.y = baseHud.position.y + hudHeight;
        return new Pose(origin + baseHud.right * anchor.x + Vector3.up * anchor.y, baseHud.rotation);
    }

    private bool TryGetCachedBaseHudPose(out Transform baseHud, out float hudWidth, out float hudHeight, out float hudDepth)
    {
        if (cachedCountersPlusBaseHud != null)
        {
            baseHud = cachedCountersPlusBaseHud;
            hudWidth = cachedCountersPlusHudWidth;
            hudHeight = cachedCountersPlusHudHeight;
            hudDepth = cachedCountersPlusHudDepth;
            return true;
        }

        var now = Time.unscaledTime;
        if (now < nextCountersPlusHudScanTime)
        {
            baseHud = null!;
            hudWidth = cachedCountersPlusHudWidth;
            hudHeight = cachedCountersPlusHudHeight;
            hudDepth = cachedCountersPlusHudDepth;
            return false;
        }

        nextCountersPlusHudScanTime = now + CountersPlusHudScanIntervalSeconds;
        if (!TryFindBaseHudPose(out baseHud, out hudWidth, out hudHeight, out hudDepth))
        {
            return false;
        }

        cachedCountersPlusBaseHud = baseHud;
        cachedCountersPlusHudWidth = hudWidth;
        cachedCountersPlusHudHeight = hudHeight;
        cachedCountersPlusHudDepth = hudDepth;
        return true;
    }

    private static bool TryFindBaseHudPose(out Transform baseHud, out float hudWidth, out float hudHeight, out float hudDepth)
    {
        baseHud = null!;
        hudWidth = 3.2f;
        hudHeight = 0f;
        hudDepth = 7f;

        MonoBehaviour? coreHud = null;
        foreach (var behaviour in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
        {
            if (behaviour == null || behaviour.gameObject == null)
            {
                continue;
            }

            if (behaviour.gameObject.activeInHierarchy && behaviour.gameObject.scene.isLoaded
                && behaviour.GetType().Name.IndexOf("CoreGameHUDController", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                coreHud = behaviour;
                break;
            }
        }

        if (coreHud == null)
        {
            return false;
        }

        baseHud = coreHud.transform;
        foreach (var behaviour in coreHud.GetComponentsInChildren<MonoBehaviour>(true))
        {
            if (behaviour == null)
            {
                continue;
            }

            if (behaviour.GetType().Name.IndexOf("ComboUIController", StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            var comboPosition = behaviour.transform.position;
            hudWidth = Mathf.Abs(comboPosition.x);
            hudHeight = comboPosition.y;
            hudDepth = comboPosition.z;
            break;
        }

        return true;
    }

    private static Vector2 ResolveCountersPlusAnchor(string preset, float hudWidth, float hudHeight)
    {
        const float ComboOffset = 0f;
        const float MultiplierOffset = 0f;
        const float BelowEnergyOffset = -1.5f;
        const float AboveHighwayOffset = 0.75f;
        const int BeatRelayDistance = -1;
        const float DistanceModifier = 1f;

        var normalized = string.IsNullOrWhiteSpace(preset) ? "AboveMultiplier" : preset.Trim();
        var offsetY = -0.75f * (BeatRelayDistance * DistanceModifier);
        var x = hudWidth <= 0.001f ? 3.2f : hudWidth;
        var y = 0f;

        switch (normalized)
        {
            case "BelowCombo":
                x = -x;
                y = 1.15f - ComboOffset + offsetY;
                break;
            case "AboveCombo":
                x = -x;
                y = 2f + ComboOffset + ((offsetY * -1f) + 0.75f);
                break;
            case "BelowMultiplier":
                y = 1.05f - MultiplierOffset + offsetY;
                break;
            case "AboveMultiplier":
            case "ReplaceMultiplier":
                y = 2f + MultiplierOffset + ((offsetY * -1f) + 0.75f);
                break;
            case "BelowEnergy":
            case "UnderEnergy":
                x = 0f;
                y = BelowEnergyOffset + offsetY;
                break;
            case "AboveHighway":
            case "AboveLane":
                x = 0f;
                y = 2.5f + ((offsetY * -1f) + AboveHighwayOffset);
                break;
            default:
                y = 2f + MultiplierOffset + ((offsetY * -1f) + 0.75f);
                break;
        }

        return new Vector2(x, y - hudHeight);
    }

    private static bool TryResolveWorldPreset(string preset, out Vector3 position, out Quaternion rotation)
    {
        var normalized = string.IsNullOrWhiteSpace(preset) ? "AboveMultiplier" : preset.Trim();
        switch (normalized)
        {
            case "AboveMultiplier":
            case "ReplaceMultiplier":
                position = new Vector3(1.55f, 1.82f, 1.65f);
                rotation = Quaternion.Euler(4f, -18f, 0f);
                return true;
            case "BelowMultiplier":
                position = new Vector3(1.55f, 1.18f, 1.65f);
                rotation = Quaternion.Euler(-2f, -18f, 0f);
                return true;
            case "UnderEnergy":
            case "BelowEnergy":
                position = new Vector3(0f, 0.76f, 1.86f);
                rotation = Quaternion.Euler(-3f, 0f, 0f);
                return true;
            case "BelowCombo":
                position = new Vector3(-1.28f, 1.16f, 1.78f);
                rotation = Quaternion.Euler(-2f, 16f, 0f);
                return true;
            case "AboveCombo":
                position = new Vector3(-1.28f, 1.78f, 1.78f);
                rotation = Quaternion.Euler(4f, 16f, 0f);
                return true;
            case "AboveScore":
                position = new Vector3(0f, 2.06f, 1.86f);
                rotation = Quaternion.Euler(5f, 0f, 0f);
                return true;
            case "AboveLane":
            case "AboveHighway":
                // Use the same lane height and default HUD depth even before
                // CoreGameHUDController is available, or if a replay replaces it.
                position = new Vector3(0f, ResolveCountersPlusAnchor(normalized, 3.2f, 0f).y, 7f);
                rotation = Quaternion.identity;
                return true;
            case "RightSide":
                position = new Vector3(2.12f, 1.36f, 1.08f);
                rotation = Quaternion.Euler(0f, -40f, 0f);
                return true;
            default:
                position = new Vector3(1.05f, 1.4f, 1.2f);
                rotation = Quaternion.Euler(1f, 25f, 0f);
                return true;
        }
    }

    private void ApplyWorldText(OverlayConfig currentConfig, OverlayViewModel currentViewModel)
    {
        if (worldLines == null || worldNameLines == null || worldValueLines == null) return;
        if (previewSkeleton != null && previewSkeleton.activeSelf)
        {
            previewSkeleton.SetActive(false);
            foreach (var container in worldRowContainers!) container.SetActive(true);
        }

        var progress = GetEasedExpansionBlend();
        const float rowScale = WorldRowScale;
        var rowCount = Math.Min(currentViewModel.Rows.Count, worldLines.Length);
        var compact = new OverlayRowWindow(currentViewModel.Rows, currentConfig.VisiblePlayerCount);
        var full = new OverlayRowWindow(currentViewModel.Rows, currentConfig.ExpandedVisiblePlayerCount);
        var preview = customizationPreviewActive;
        float CompactWeight(int i) => preview ? compactMotion.Weight(i) : compact.Contains(i) ? 1f : 0f;
        float FullWeight(int i) => preview ? fullMotion.Weight(i) : full.Contains(i) ? 1f : 0f;
        var entrance = preview ? 1f : entranceProgress;
        var entryWindow = currentConfig.AlwaysExpand ? full : compact;
        float Arrival(int i) => OverlayRowMotion.Entrance(entrance, i - entryWindow.Start, entryWindow.Count);
        float Opacity(int i) => Mathf.Lerp(CompactWeight(i), FullWeight(i), expansionTransition.RowProgress(i))
            * Arrival(i);
        var scoreSaber = IsScoreSaberViewModel(currentViewModel);
        var collapsedFields = new string[rowCount][];
        var expandedFields = new string[rowCount][];
        var collapsedWidths = new double[6];
        var expandedWidths = new double[6];
        for (var r = 0; r < rowCount; r++)
        {
            var row = currentViewModel.Rows[r];
            collapsedFields[r] = BuildWorldFields(currentConfig, currentViewModel, row, false);
            expandedFields[r] = BuildWorldFields(currentConfig, currentViewModel, row, true);
            for (var column = 0; column < 6; column++)
            {
                var measureLine = column == 0 ? worldLines[r]
                    : column == 1 ? worldNameLines[r] : worldValueLines[r];
                var bold = scoreSaber && column != 1;
                float ColumnWidth(string text, float scale)
                {
                    if (string.IsNullOrEmpty(text)) return 0f;
                    var body = WorldBodyFontSize * scale;
                    var size = column < 2 ? body : body * LeaderboardRowStyle.StatScale(scoreSaber);
                    var minimum = column == 1
                        ? MeasureWorldText(measureLine, LeaderboardRowStyle.NameSample(scoreSaber), body)
                        : body * 0.1f * LeaderboardRowStyle.MinimumWidth(scoreSaber, column);
                    return Math.Max(MeasureWorldText(measureLine, text, size, bold, column >= 2), minimum);
                }
                if (CompactWeight(r) > 0f && (column < 2 || row.IsLocalPlayer))
                    collapsedWidths[column] = Math.Max(collapsedWidths[column], ColumnWidth(collapsedFields[r][column], rowScale));
                if (FullWeight(r) > 0f)
                    expandedWidths[column] = Math.Max(expandedWidths[column], ColumnWidth(expandedFields[r][column], rowScale));
            }
        }

        const double padding = 0.045d;
        const float em = WorldBodyFontSize * 0.1f;
        var gap = em * LeaderboardRowStyle.StatGap(scoreSaber);
        var nameGap = em * LeaderboardRowStyle.NameGap(scoreSaber);
        var collapsedLayout = new OverlayContentLayout(collapsedWidths, gap * rowScale, padding, nameGap * rowScale);
        var expandedLayout = new OverlayContentLayout(expandedWidths, gap * rowScale, padding, nameGap * rowScale);
        var collapsedWidth = (float)collapsedLayout.Width;
        var expandedWidth = (float)expandedLayout.Width;
        var width = Mathf.Lerp(collapsedWidth, expandedWidth, progress);
        var left = -width * 0.5f;
        const float center = 0f;
        var statSize = WorldBodyFontSize * rowScale * LeaderboardRowStyle.StatScale(scoreSaber);
        var rowSpacing = em * rowScale * LeaderboardRowStyle.RowPitch(scoreSaber);
        var textY = WorldRowTextYOffset * rowScale;
        var rowCenter = -rowSpacing * 0.5f;
        var linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
        var above = preview ? Mathf.Lerp(compactMotion.Above, fullMotion.Above, progress) : Mathf.Lerp(compact.Above, full.Above, progress);
        var visibleCount = preview ? Mathf.Lerp(compactMotion.Count, fullMotion.Count, progress) : Mathf.Lerp(compact.Count, full.Count, progress);
        // Use the center slot of each layout as the stable anchor. The window
        // stays put when a rank change runs out of opponents above or below.
        var anchorY = -((preview ? compactMotion.Center : currentConfig.VisiblePlayerCount / 2) + 0.5f) * rowSpacing;
        var centerSlot = preview ? Mathf.Lerp(compactMotion.Center, fullMotion.Center, progress)
            : Mathf.Lerp(compact.Count / 2, full.Count / 2, progress);
        var panelTop = anchorY + (centerSlot + Mathf.Min(1f, visibleCount) * 0.5f) * rowSpacing;
        var height = 0.05f + visibleCount * rowSpacing;
        var highlightPresence = Mathf.Lerp(currentConfig.GetShowHighlight(false) ? 1f : 0f, currentConfig.GetShowHighlight(true) ? 1f : 0f, progress);
        if (worldBackgroundObject != null)
        {
            SetActiveIfChanged(worldBackgroundObject, visibleCount > 0.001f);
            var opacity = Mathf.Lerp(GetBackgroundOpacity01(currentConfig, false), GetBackgroundOpacity01(currentConfig, true), progress);
            ApplyWorldQuadColor(worldBackgroundObject, new Color(1f, 1f, 1f, opacity * OverlayRowMotion.Entrance(entrance, 0, 1)));
            worldBackgroundObject.transform.localScale = new Vector3(width, height, 1f);
        }

        var foundHighlight = false;
        var measuredCenter = false;
        for (var i = 0; i < worldLines.Length; i++)
        {
            var rankLine = worldLines[i];
            var nameLine = worldNameLines[i];
            var valueLine = worldValueLines[i];
            if (worldRowContainers != null) worldRowContainers[i].transform.localPosition = Vector3.zero;
            var divider = worldDividers![i];
            var rowIndex = i;
            var rowProgress = expansionTransition.RowProgress(rowIndex);
            var rowAlpha = Opacity(rowIndex);
            var dividerAlpha = Mathf.Min(rowAlpha, Opacity(rowIndex + 1));
            var drawDivider = dividerAlpha > 0.001f;
            SetActiveIfChanged(divider, drawDivider);
            if (rowIndex >= rowCount || rowAlpha <= 0.001f)
            {
                ClearAndHideWorldLine(rankLine);
                ClearAndHideWorldLine(nameLine);
                ClearAndHideWorldLine(valueLine);
                continue;
            }

            var row = currentViewModel.Rows[rowIndex];
            var from = collapsedFields[rowIndex];
            var to = expandedFields[rowIndex];
            Color baseColor = scoreSaber ? new Color32(244, 246, 250, 255) : Color.white;
            if (scoreSaber && row.IsLocalPlayer)
                baseColor = new Color32(255, 210, 10, 255);
            if (linear) baseColor = baseColor.linear;
            baseColor.a = rowAlpha;
            float ColumnX(int column, float textWidth)
            {
                var alignment = LeaderboardRowStyle.CenterColumn(scoreSaber, column) ? 0.5d : 1d;
                return (float)OverlayContentLayout.InterpolatePosition(
                    collapsedLayout.Positions[column] + alignment * (collapsedWidths[column] - textWidth),
                    expandedLayout.Positions[column] + alignment * (expandedWidths[column] - textWidth), progress);
            }
            var rankX = left + ColumnX(0, MeasureWorldText(rankLine, to[0], WorldBodyFontSize * rowScale, scoreSaber));
            SetWorldColumn(rankLine, to[0], rankX, textY, WorldBodyFontSize * rowScale, baseColor, scoreSaber);
            // Anchor the wash and dividers to the digit's actual center, independent of TMP font metrics.
            if (!measuredCenter)
            {
                measuredCenter = true;
                rankLine.ForceMeshUpdate(ignoreActiveState: false, forceTextReparsing: true);
                var info = rankLine.textInfo;
                if (info.characterCount > 0)
                {
                    var digit = info.characterInfo[info.characterCount - 1];
                    rowCenter = textY + (digit.topLeft.y + digit.bottomLeft.y) * 0.5f;
                }
            }
            var offset = compact.Local - rowIndex + centerSlot - above;
            var slide = entrance < 1f
                ? OverlayRowMotion.EntranceOffset * rowSpacing * (1f - Arrival(rowIndex))
                : row.IsLocalPlayer ? 0f : OverlayRowWindow.EntryOffset * rowSpacing * (1f - rowAlpha);
            var y = anchorY - rowCenter + offset * rowSpacing;
            if (worldRowContainers != null) worldRowContainers[i].transform.localPosition = new Vector3(slide, y, 0f);
            if (drawDivider)
            {
                ApplyWorldQuadColor(divider, new Color(1f, 1f, 1f, dividerAlpha));
                divider.GetComponent<MeshRenderer>().sharedMaterial.mainTexture = scoreSaber ? scoreSaberDivider : beatLeaderDivider;
                divider.transform.localPosition = new Vector3(center, rowCenter - rowSpacing * 0.5f, -0.001f);
                divider.transform.localScale = new Vector3(width - 0.035f, (scoreSaber ? 0.0014f : 0.0022f) * rowScale, 1f);
            }
            var inCompact = CompactWeight(rowIndex) > 0f;
            var inFull = FullWeight(rowIndex) > 0f;
            var shared = inCompact && inFull;
            var nameAlpha = rowAlpha * (shared
                ? Mathf.Lerp(string.IsNullOrEmpty(from[1]) ? 0f : 1f, string.IsNullOrEmpty(to[1]) ? 0f : 1f, rowProgress)
                : (inFull ? to[1] : from[1]).Length > 0 ? 1f : 0f);
            var nameX = left + (float)OverlayContentLayout.InterpolatePosition(collapsedLayout.Positions[1], expandedLayout.Positions[1], progress);
            SetWorldColumn(nameLine, string.IsNullOrEmpty(to[1]) ? from[1] : to[1], nameX, textY, WorldBodyFontSize * rowScale, new Color(baseColor.r, baseColor.g, baseColor.b, nameAlpha));

            if (!worldValueReveals.TryGetValue(valueLine, out var reveal))
            {
                reveal = new WorldValueReveal();
                worldValueReveals.Add(valueLine, reveal);
                var capturedReveal = reveal;
                // TMP can rebuild after layout. Apply colors and baseline alignment on every fresh mesh.
                valueLine.OnPreRenderText += info => ApplyWorldValueReveal(info, capturedReveal);
            }

            reveal.Spans.Clear();
            reveal.Linear = linear;
            reveal.CenterY = rowCenter - textY;
            var builder = new StringBuilder();
            for (var column = 2; column < 6; column++)
            {
                var wasVisible = inCompact && row.IsLocalPlayer && !string.IsNullOrEmpty(from[column]);
                var willBeVisible = inFull && !string.IsNullOrEmpty(to[column]);
                if (!wasVisible && !willBeVisible) continue;
                var columnText = willBeVisible ? to[column] : from[column];
                var x = Math.Max(0f, ColumnX(column, MeasureWorldText(valueLine, columnText, statSize, scoreSaber, richText: true)));
                builder.Append("<pos=").Append((100d * x / width).ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture)).Append("%>");
                var spanStart = builder.Length;
                builder.Append(columnText);
                // New rows already move as a unit. On shared rows slide newly visible
                // stats together, keeping the local rank and name in place.
                var alpha = shared ? (float)OverlayContentLayout.FieldOpacity(wasVisible, willBeVisible, rowProgress) : 1f;
                var shift = shared && wasVisible != willBeVisible
                    ? rowSpacing * OverlayRowWindow.EntryOffset * (willBeVisible ? 1f - rowProgress : rowProgress) : 0f;
                reveal.Spans.Add(new WorldValueSpan(spanStart, builder.Length, rowAlpha * alpha, shift, column == 2));
            }

            valueLine.richText = true;
            valueLine.rectTransform.sizeDelta = new Vector2(width, 0.12f);
            SetWorldColumn(valueLine, builder.ToString(), left, textY, statSize, Color.white, scoreSaber, richText: true);
            if (valueLine.gameObject.activeSelf) valueLine.ForceMeshUpdate(ignoreActiveState: false, forceTextReparsing: true);

            if (row.IsLocalPlayer && worldHighlightObject != null && highlightPresence > 0.001f)
            {
                foundHighlight = true;
                SetActiveIfChanged(worldHighlightObject, true);
                worldHighlightObject.transform.localPosition = new Vector3(center + slide, y + rowCenter, WorldHighlightZ);
                worldHighlightObject.transform.localScale = new Vector3(width - 0.03f, rowSpacing * LeaderboardRowStyle.HighlightFraction(scoreSaber), 1f);
                ApplyLocalHighlightVisual(worldHighlightObject, currentViewModel.NoFailPenaltyActive, highlightPresence * rowAlpha, scoreSaber);
            }
        }

        if (worldBackgroundObject != null)
        {
            worldBackgroundObject.transform.localPosition = new Vector3(center, panelTop - (height - 0.05f) * 0.5f, WorldBackgroundZ);
        }
        if (!foundHighlight && worldHighlightObject != null) SetActiveIfChanged(worldHighlightObject, false);
    }

    private float MeasureWorldText(TMP_Text line, string text, float size, bool bold = false, bool richText = false)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        var key = $"{line.font?.GetInstanceID()}|{size:R}|{bold}|{richText}|{text}";
        if (worldTextWidths.TryGetValue(key, out var width)) return width;
        line.fontSize = size;
        line.fontStyle = bold ? FontStyles.Bold | FontStyles.Italic : FontStyles.Italic;
        line.richText = richText;
        width = line.GetPreferredValues(text, float.PositiveInfinity, float.PositiveInfinity).x;
        if (worldTextWidths.Count >= 1024) worldTextWidths.Clear();
        worldTextWidths[key] = width;
        return width;
    }

    private static void SetWorldColumn(TMP_Text line, string text, float x, float y, float size, Color color, bool bold = false, bool richText = false)
    {
        if (string.IsNullOrEmpty(text) || color.a <= 0f)
        {
            ClearAndHideWorldLine(line);
            return;
        }

        SetActiveIfChanged(line.gameObject, true);
        line.transform.localPosition = new Vector3(x, y, WorldTextZ);
        line.fontSize = size;
        line.color = color;
        line.richText = richText;
        line.fontStyle = bold ? FontStyles.Bold | FontStyles.Italic : FontStyles.Italic;
        // Top alignment depends on the tallest glyph (including fallback fonts
        // and pipes in usernames). Rank and name instead share a fixed baseline.
        SetStableWorldLineText(line, text, richText ? TextAlignmentOptions.TopLeft : TextAlignmentOptions.BaselineLeft,
            TextOverflowModes.Overflow, noWrap: true);
    }

    private static string[] BuildWorldFields(OverlayConfig config, OverlayViewModel model, OverlayRowViewModel row, bool expanded)
        => LeaderboardRowStyle.Fields(config, model, row, expanded);

    private sealed class WorldValueReveal
    {
        public readonly List<WorldValueSpan> Spans = new();
        public bool Linear;
        public float CenterY;
    }

    private readonly struct WorldValueSpan
    {
        public WorldValueSpan(int start, int end, float opacity, float shift, bool modifier)
        { Start = start; End = end; Opacity = opacity; Shift = shift; Modifier = modifier; }
        public readonly int Start;
        public readonly int End;
        public readonly float Opacity;
        public readonly float Shift;
        public readonly bool Modifier;
        public bool Contains(int index) => index >= Start && index < End;
    }

    private static void ApplyWorldValueReveal(TMP_TextInfo info, WorldValueReveal reveal)
    {
        float? modifierShift = null, statShift = null;
        for (var i = 0; i < info.characterCount; i++)
        {
            var character = info.characterInfo[i];
            if (!character.isVisible) continue;
            foreach (var span in reveal.Spans)
            {
                if (!span.Contains(character.index)) continue;
                // Move each group as a unit so commas, decimals and small suffixes keep their baseline.
                var shift = reveal.CenterY - (character.topLeft.y + character.bottomLeft.y) * 0.5f;
                if (span.Modifier) modifierShift ??= shift;
                else if (char.IsDigit(character.character)) statShift ??= shift;
                break;
            }
        }

        for (var i = 0; i < info.characterCount; i++)
        {
            var character = info.characterInfo[i];
            if (!character.isVisible) continue;
            foreach (var span in reveal.Spans)
            {
                if (!span.Contains(character.index)) continue;
                var mesh = info.meshInfo[character.materialReferenceIndex];
                var first = character.vertexIndex;
                for (var v = 0; v < 4; v++)
                {
                    mesh.vertices[first + v].x += span.Shift;
                    mesh.vertices[first + v].y += (span.Modifier ? modifierShift : statShift) ?? 0f;
                    var color = mesh.colors32[first + v];
                    // World TMP passes tag colors straight to the shader as vertex data.
                    // In a linear project the display conversion would otherwise lighten them twice.
                    if (reveal.Linear) color = ((Color)color).linear;
                    color.a = (byte)Mathf.RoundToInt(color.a * span.Opacity);
                    mesh.colors32[first + v] = color;
                }
                break;
            }
        }
    }

    private void EnsureRowTextures()
    {
        if (scoreSaberDivider != null) return;
        scoreSaberDivider = MakeDivider(new Color(1f, 1f, 1f, 0.17f), false);
        beatLeaderDivider = MakeDivider(new Color(0.40f, 0.60f, 1f, 0.55f), true);
        scoreSaberHighlight = MakeRowWash(ScoreSaberWash, true, 0.18f);
        beatLeaderHighlight = MakeRowWash(BeatLeaderWash, false);
        nfHighlight = MakeRowWash(WorldNoFailHighlightColor, true);
    }

    private static Texture2D MakeDivider(Color tint, bool feather)
    {
        const int width = 128;
        var texture = new Texture2D(width, 1, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
        for (var i = 0; i < width; i++)
        {
            var color = tint;
            var edge = Math.Min(i, width - 1 - i) / (float)width;
            color.a *= Mathf.Clamp01(edge * (feather ? 7f : 55f));
            texture.SetPixel(i, 0, color);
        }
        texture.Apply(false, true);
        return texture;
    }

    private static Texture2D MakeRowWash(Color tint, bool rounded, float skew = 0f)
    {
        const int width = 512, height = 48;
        var texture = new Texture2D(width, height, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
        var pixels = new Color32[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var color = tint;
            var dx = Math.Min(x, width - 1 - x);
            var dy = Math.Min(y, height - 1 - y);
            if (rounded)
            {
                // ScoreSaber's ImageView has a 0.9-unit corner on a 5.8-unit high, skewed fill.
                var radius = skew == 0f ? 6f : height * 0.9f / 5.8f;
                var edge = Math.Min(x - skew * y, width - 1 - x - skew * (height - 1 - y));
                var u = Math.Max(0f, radius - edge);
                var v = Math.Max(0f, radius - dy);
                color.a *= Mathf.Clamp01(radius + 0.5f - Mathf.Sqrt(u * u + v * v));
            }
            else color.a *= Mathf.Clamp01(dx / 45f);
            pixels[y * width + x] = color;
        }
        texture.SetPixels32(pixels);
        texture.Apply(false, true);
        return texture;
    }

    private void ApplyLocalHighlightVisual(GameObject highlightObject, bool noFailPenaltyActive, float opacity, bool scoreSaber)
    {
        var renderer = highlightObject.GetComponent<MeshRenderer>();
        if (renderer == null || renderer.sharedMaterial == null)
        {
            return;
        }

        var elapsed = noFailHighlightWaveStartTime.HasValue ? Time.time - noFailHighlightWaveStartTime.Value : NoFailHighlightWaveSeconds;
        var wave = noFailPenaltyActive && elapsed < NoFailHighlightWaveSeconds;
        renderer.sharedMaterial.mainTexture = wave
            ? UpdateNoFailHighlightTexture(Mathf.Clamp01(elapsed / NoFailHighlightWaveSeconds), scoreSaber)
            : scoreSaber ? scoreSaberHighlight : beatLeaderHighlight;

        // ScoreSaber uses a 10% gold UI wash. A world mesh blends in linear light, where
        // a 0.10 contribution over black displays as 35% brightness. Match the UI contribution
        // without changing the desktop texture or the opacity of the No Fail flash.
        var strength = scoreSaber && QualitySettings.activeColorSpace == ColorSpace.Linear
            ? Mathf.GammaToLinearSpace(ScoreSaberWash.a) / ScoreSaberWash.a : 1f;
        if (wave) strength = Mathf.Lerp(strength, 1f, Mathf.Sin(elapsed / NoFailHighlightWaveSeconds * Mathf.PI));
        renderer.sharedMaterial.color = new Color(1f, 1f, 1f, opacity * strength);
    }

    private Texture2D UpdateNoFailHighlightTexture(float phase, bool scoreSaber)
    {
        const int Width = 64;
        if (worldNoFailHighlightTexture == null)
        {
            worldNoFailHighlightTexture = new Texture2D(Width, 1, TextureFormat.RGBA32, mipChain: false)
            {
                name = "BL_NoFailHighlightWave",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
        }

        var center = Mathf.Lerp(-0.20f, 1.20f, phase);
        var pixels = new Color[Width];
        for (var x = 0; x < Width; x++)
        {
            var t = Width <= 1 ? 0f : (float)x / (Width - 1);
            var intensity = Mathf.Clamp01(1f - (Mathf.Abs(t - center) / 0.22f));
            intensity *= Mathf.Sin(phase * Mathf.PI);
            pixels[x] = Color.Lerp(scoreSaber ? ScoreSaberWash : BeatLeaderWash, WorldNoFailHighlightColor, intensity);
        }

        worldNoFailHighlightTexture.SetPixels(pixels);
        worldNoFailHighlightTexture.Apply(updateMipmaps: false, makeNoLongerReadable: false);
        return worldNoFailHighlightTexture;
    }

    private void PrewarmWorldTextMeshes()
    {
        if (worldLines == null)
        {
            return;
        }

        for (var i = 0; i < worldLines.Length; i++)
        {
            var line = worldLines[i];
            if (line == null)
            {
                continue;
            }

            line.gameObject.SetActive(true);
            line.text = " ";
            ApplyWorldLineTypography(line, i <= 1);
            line.ForceMeshUpdate(ignoreActiveState: true, forceTextReparsing: true);
        }

        if (worldNameLines != null)
        {
            for (var i = 0; i < worldNameLines.Length; i++)
            {
                var line = worldNameLines[i];
                if (line == null)
                {
                    continue;
                }

                line.gameObject.SetActive(true);
                line.text = " ";
                ApplyWorldLineTypography(line, false);
                line.ForceMeshUpdate(ignoreActiveState: true, forceTextReparsing: true);
            }
        }

        if (worldValueLines != null)
        {
            for (var i = 0; i < worldValueLines.Length; i++)
            {
                var line = worldValueLines[i];
                if (line == null)
                {
                    continue;
                }

                line.gameObject.SetActive(true);
                line.text = " ";
                ApplyWorldLineTypography(line, false);
                line.ForceMeshUpdate(ignoreActiveState: true, forceTextReparsing: true);
            }
        }
    }

    private static void SetStableWorldLineText(
        TMP_Text line,
        string text,
        TextAlignmentOptions alignment,
        TextOverflowModes overflow,
        bool noWrap)
    {
        if (line == null)
        {
            return;
        }

        var normalizedText = text ?? string.Empty;
        var textChanged = !string.Equals(line.text, normalizedText, StringComparison.Ordinal);
        var desiredWordWrapping = !noWrap;
        var desiredPivot = alignment == TextAlignmentOptions.TopRight
            ? new Vector2(1f, 1f)
            : new Vector2(0f, 1f);
        var rectTransform = line.rectTransform;
        var layoutChanged = line.alignment != alignment
            || line.overflowMode != overflow
            || line.enableWordWrapping != desiredWordWrapping
            || rectTransform.pivot != desiredPivot;

        if (!textChanged && !layoutChanged)
        {
            return;
        }

        if (line.alignment != alignment)
        {
            line.alignment = alignment;
        }

        if (line.overflowMode != overflow)
        {
            line.overflowMode = overflow;
        }

        if (line.enableWordWrapping != desiredWordWrapping)
        {
            line.enableWordWrapping = desiredWordWrapping;
        }

        if (rectTransform.pivot != desiredPivot)
        {
            rectTransform.pivot = desiredPivot;
        }

        if (textChanged)
        {
            line.text = normalizedText;
        }

        line.SetVerticesDirty();
        line.SetLayoutDirty();
    }

    private static void ClearTextIfNeeded(TMP_Text line)
    {
        if (!string.IsNullOrEmpty(line.text))
        {
            line.text = string.Empty;
        }
    }

    private static void ClearAndHideWorldLine(TMP_Text? line)
    {
        if (line == null)
        {
            return;
        }

        ClearTextIfNeeded(line);
        SetActiveIfChanged(line.gameObject, false);
    }

    private static void SetActiveIfChanged(GameObject? gameObject, bool active)
    {
        if (gameObject != null && gameObject.activeSelf != active)
        {
            gameObject.SetActive(active);
        }
    }

    // Player names come from the leaderboards, so a name like "<color=#00000000>x" must not be parsed
    // as a tag by the desktop renderers (IMGUI rich text and the GDI colour-tag parser). A zero-width
    // space after each "<" breaks tag matching without changing how the name looks.
    private static void ConfigureWorldTextRenderer(TMP_Text line)
    {
        var renderer = line.GetComponent<MeshRenderer>();
        if (renderer != null)
        {
            renderer.sortingOrder = WorldTextSortingOrder;
        }
    }

    private static void SetTextWrapping(TMP_Text line, bool noWrap)
    {
        line.enableWordWrapping = !noWrap;
    }

    private void EnsureStyles(float scale, float backgroundOpacity)
    {
        backgroundOpacity = Mathf.Clamp01(backgroundOpacity);
        if (panelStyle != null
            && lastConfiguredScale.HasValue
            && lastConfiguredDesktopBackgroundOpacity.HasValue
            && Mathf.Abs(lastConfiguredScale.Value - scale) < 0.001f
            && Mathf.Abs(lastConfiguredDesktopBackgroundOpacity.Value - backgroundOpacity) < 0.001f)
        {
            return;
        }

        lastConfiguredScale = scale;
        lastConfiguredDesktopBackgroundOpacity = backgroundOpacity;
        var titleFont = ResolvePreferredFont(Mathf.RoundToInt(19 * scale), FontStyle.Bold);
        var bodyFont = ResolvePreferredFont(Mathf.RoundToInt(14 * scale), FontStyle.Italic);
        var rowFont = ResolvePreferredFont(Mathf.RoundToInt(19 * scale), FontStyle.BoldAndItalic);

        DestroyTexture(ref desktopPanelBackgroundTexture);
        desktopPanelBackgroundTexture = MakeTexture(new Color(0.02f, 0.025f, 0.035f, backgroundOpacity));
        panelStyle = new GUIStyle(GUI.skin.box)
        {
            normal =
            {
                background = desktopPanelBackgroundTexture
            }
        };
        rowStyle = new GUIStyle(GUI.skin.label)
        {
            font = rowFont,
            fontSize = Mathf.RoundToInt(19 * scale),
            fontStyle = SafeGuiFontStyle(rowFont, FontStyle.BoldAndItalic),
            alignment = TextAnchor.MiddleLeft,
            normal = { textColor = Color.white },
            clipping = TextClipping.Clip,
            wordWrap = false
        };
        LogDesktopFontSelectionOnce(titleFont, bodyFont, rowFont);
    }

    private static FontStyle SafeGuiFontStyle(Font? font, FontStyle desired)
    {
        return font != null && font.dynamic ? desired : FontStyle.Normal;
    }

    private Font? ResolvePreferredFont(int fontSize, FontStyle style)
    {
        var bundled = TekoFontProvider.GetFont(fontSize, style);
        if (bundled != null)
        {
            return bundled;
        }

        EnsurePreferredFontAvailability();
        if (!preferredFontAvailable)
        {
            return ResolveFallbackFont();
        }

        try
        {
            var preferred = Font.CreateDynamicFontFromOSFont(
                new[] { "Teko", "Teko Medium", "Teko SemiBold", "Teko Regular", "Teko-Medium", "Teko-SemiBold", "Teko-Regular" },
                Math.Max(12, fontSize));
            if (preferred != null && preferred.dynamic)
            {
                return preferred;
            }
        }
        catch
        {
        }

        return ResolveFallbackFont();
    }

    private void ApplyWorldFont()
    {
        if (worldLines == null)
        {
            return;
        }

        for (var i = 0; i < worldLines.Length; i++)
        {
            var line = worldLines[i];
            if (line == null)
            {
                continue;
            }

            ApplyWorldLineTypography(line, i <= 1);

            if (worldValueLines != null && i < worldValueLines.Length && worldValueLines[i] != null)
            {
                ApplyWorldLineTypography(worldValueLines[i], false);
            }

            if (worldNameLines != null && i < worldNameLines.Length && worldNameLines[i] != null)
            {
                ApplyWorldLineTypography(worldNameLines[i], false);
            }
        }
    }

    private void ApplyWorldLineTypography(TMP_Text line, bool useBold)
    {
        if (line == null)
        {
            return;
        }

        var desiredStyle = useBold ? FontStyles.Bold : FontStyles.Italic;
        if (line.fontStyle != desiredStyle)
        {
            line.fontStyle = desiredStyle;
        }
    }

    private void ResolveWorldTmpFonts()
    {
        if (worldLinkedFont != null)
        {
            return;
        }

        try
        {
            var allFonts = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
            // Prefer a linked Medium face so TMP style links can resolve Bold/Italic variants.
            worldLinkedFont ??= allFonts.FirstOrDefault(font =>
                IsTekoWeight(font, "Medium")
                && HasAnyStyleLinks(font)
                && IsUsableTmpFont(font));
            worldLinkedFont ??= allFonts.FirstOrDefault(font => IsTekoWeight(font, "Regular") && HasAnyStyleLinks(font) && IsUsableTmpFont(font));
            worldLinkedFont ??= allFonts.FirstOrDefault(font => IsTekoWeight(font, "Medium") && IsUsableTmpFont(font));

            if (worldLinkedFont == null)
            {
                worldLinkedFont = allFonts.FirstOrDefault(font =>
                    IsTekoFont(font)
                    && IsUsableTmpFont(font)
                    && font.name.IndexOf("Bold", StringComparison.OrdinalIgnoreCase) < 0
                    && font.name.IndexOf("Italic", StringComparison.OrdinalIgnoreCase) < 0);
            }

            if (worldLinkedFont == null)
            {
                var renderedUiText = Resources.FindObjectsOfTypeAll<TextMeshProUGUI>()
                    .FirstOrDefault(text => text != null && text.font != null && text.fontSharedMaterial != null);
                worldLinkedFont = IsUsableTmpFont(renderedUiText?.font) ? renderedUiText?.font : null;
                var uiMaterial = IsCurvedTextMaterial(renderedUiText?.fontSharedMaterial) ? null : renderedUiText?.fontSharedMaterial;
                worldLinkedFontMaterial = CreateReadableFontMaterial(renderedUiText?.font, "Linked", uiMaterial);
            }

            worldLinkedFontMaterial ??= CreateReadableFontMaterial(worldLinkedFont, "Linked");
        }
        catch
        {
            worldLinkedFont = null;
            DestroyWorldFontMaterials();
        }
    }

    private void DestroyWorldFontMaterials()
    {
        if (worldLinkedFontMaterial != null)
        {
            UnityEngine.Object.Destroy(worldLinkedFontMaterial);
            worldLinkedFontMaterial = null;
        }
    }

    private static bool IsTekoWeight(TMP_FontAsset? font, string weight)
    {
        return IsTekoFont(font)
            && font!.name.IndexOf(weight, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool IsTekoFont(TMP_FontAsset? font)
    {
        return font != null
            && font.name.IndexOf("Teko", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool IsUsableTmpFont(TMP_FontAsset? font)
    {
        try
        {
            return font != null
                && font.atlasTexture != null
                && font.material != null;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasAnyStyleLinks(TMP_FontAsset? font)
    {
        if (font == null)
        {
            return false;
        }

        return font.fontWeightTable.Any(entry => entry.regularTypeface != null || entry.italicTypeface != null);
    }

    private static Material? CreateReadableFontMaterial(TMP_FontAsset? font, string weightName, Material? preferredSourceMaterial = null)
    {
        var sourceMaterial = preferredSourceMaterial ?? font?.material ?? ResolveBeatSaberUiFontMaterial(font);
        if (sourceMaterial == null)
        {
            return null;
        }

        var material = new Material(sourceMaterial)
        {
            name = "BeatRelay_Teko_" + weightName + "_Runtime"
        };

        // Imported mod font materials can carry transparent face colors. Keep the atlas/shader,
        // but make the glyph face opaque so TMP vertex colors control the final row colors.
        if (material.HasProperty("_FaceColor"))
        {
            material.SetColor("_FaceColor", Color.white);
        }

        if (material.HasProperty("_Color"))
        {
            material.SetColor("_Color", Color.white);
        }

        if (material.HasProperty("_ZWrite"))
        {
            material.SetFloat("_ZWrite", 0f);
        }

        if (material.HasProperty("_ZTestMode"))
        {
            material.SetFloat("_ZTestMode", (float)UnityEngine.Rendering.CompareFunction.Always);
        }

        material.color = Color.white;
        material.renderQueue = 4000;
        return material;
    }

    private static Material? ResolveBeatSaberUiFontMaterial(TMP_FontAsset? font)
    {
        try
        {
            var fontAtlas = font?.atlasTexture;
            var materials = Resources.FindObjectsOfTypeAll<Material>();
            if (fontAtlas != null)
            {
                var matchingAtlasMaterial = materials.FirstOrDefault(material =>
                    material != null
                    && material.mainTexture == fontAtlas
                    && material.shader != null
                    && material.shader.name.IndexOf("TextMeshPro", StringComparison.OrdinalIgnoreCase) >= 0
                    && !IsCurvedTextMaterial(material));
                if (matchingAtlasMaterial != null)
                {
                    return matchingAtlasMaterial;
                }
            }

            var tekoMaterial = materials.FirstOrDefault(material =>
                material != null
                && string.Equals(material.name, "Teko-Medium SDF", StringComparison.Ordinal)
                && material.mainTexture != null
                && string.Equals(material.mainTexture.name, "Teko-Medium SDF Atlas", StringComparison.Ordinal));
            if (tekoMaterial != null)
            {
                return tekoMaterial;
            }

            return materials.FirstOrDefault(material =>
                material != null
                && material.mainTexture != null
                && material.shader != null
                && material.shader.name.IndexOf("TextMeshPro", StringComparison.OrdinalIgnoreCase) >= 0
                && !IsCurvedTextMaterial(material)
                && material.name.IndexOf("SDF", StringComparison.OrdinalIgnoreCase) >= 0);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsCurvedTextMaterial(Material? material)
    {
        if (material == null)
        {
            return false;
        }

        var materialName = material.name ?? string.Empty;
        var shaderName = material.shader != null ? material.shader.name : string.Empty;
        return materialName.IndexOf("Curved", StringComparison.OrdinalIgnoreCase) >= 0
            || shaderName.IndexOf("Curved", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private Material? ResolveReadableMaterialForFont(TMP_FontAsset font, Material? preferredMaterial)
    {
        if (preferredMaterial != null && preferredMaterial.mainTexture == font.atlasTexture)
        {
            return preferredMaterial;
        }

        var readableMaterial = CreateReadableFontMaterial(font, "Matched");
        if (readableMaterial != null)
        {
            return readableMaterial;
        }

        return font.material;
    }

    private void LogWorldFontSelectionOnce(TMP_Text line, bool useBold, TMP_FontAsset selectedFont, Material? selectedMaterial)
    {
        if (worldFontSelectionLogged || logger == null)
        {
            return;
        }

        worldFontSelectionLogged = true;
        var selectedMaterialName = selectedMaterial != null ? selectedMaterial.name : "(null)";
        var selectedShaderName = selectedMaterial?.shader != null ? selectedMaterial.shader.name : "(null)";
        var selectedTextureName = selectedMaterial?.mainTexture != null ? selectedMaterial.mainTexture.name : "(null)";
        var fontAtlasName = selectedFont.atlasTexture != null ? selectedFont.atlasTexture.name : "(null)";
        var atlasMismatch = selectedMaterial != null && selectedFont.atlasTexture != null && selectedMaterial.mainTexture != selectedFont.atlasTexture;

        logger.Info(
            "world_overlay_font_probe",
            $"one_shot; line={line.name}; role={(useBold ? "bold" : "medium")}; font={selectedFont.name}; fontAtlas={fontAtlasName}; material={selectedMaterialName}; matShader={selectedShaderName}; matTexture={selectedTextureName}; atlasMismatch={atlasMismatch}; curved={IsCurvedTextMaterial(selectedMaterial)}");
    }

    private void EnsurePreferredFontAvailability()
    {
        if (checkedPreferredFontAvailability)
        {
            return;
        }

        checkedPreferredFontAvailability = true;
        try
        {
            var installedFonts = Font.GetOSInstalledFontNames();
            if (installedFonts == null || installedFonts.Length == 0)
            {
                preferredFontAvailable = false;
                return;
            }

            preferredFontAvailable = installedFonts.Any(IsTekoOsFontName);
        }
        catch
        {
            preferredFontAvailable = false;
        }
    }

    private static bool IsTekoOsFontName(string? name)
    {
        return !string.IsNullOrWhiteSpace(name)
            && name!.Trim().StartsWith("Teko", StringComparison.OrdinalIgnoreCase);
    }

    private void LogDesktopFontSelectionOnce(params Font?[] fonts)
    {
        if (desktopFontSelectionLogged || logger == null)
        {
            return;
        }

        desktopFontSelectionLogged = true;
        var parts = fonts
            .Select((font, index) => font == null
                ? $"{index}=(null)"
                : $"{index}={font.name};dynamic={font.dynamic}")
            .ToArray();
        logger.Info("desktop_overlay_font_probe", string.Join("; ", parts));
    }

    private static Font? ResolveFallbackFont()
    {
        try
        {
            var dynamicArial = Font.CreateDynamicFontFromOSFont(new[] { "Arial", "Segoe UI" }, 16);
            if (dynamicArial != null && dynamicArial.dynamic)
            {
                return dynamicArial;
            }
        }
        catch
        {
        }

        try
        {
            var builtin = Resources.GetBuiltinResource<Font>("Arial.ttf");
            return builtin != null && builtin.dynamic ? builtin : null;
        }
        catch
        {
            return null;
        }
    }

    private static void DrawDesktopText(Rect rect, string text, GUIStyle? style, bool preferBitmapRenderer = true)
    {
        if (preferBitmapRenderer && style != null && DesktopTekoTextRenderer.TryDraw(rect, text, style))
        {
            return;
        }

        GUI.Label(rect, text, style);
    }

    private static class DesktopTekoTextRenderer
    {
        private const int MaxCachedTextTextures = 96;
        private static readonly Dictionary<DesktopTextureKey, Texture2D> Cache = new();
        private static readonly Queue<DesktopTextureKey> CacheOrder = new();
        private static readonly object Sync = new();
        private static System.Drawing.Text.PrivateFontCollection? regularCollection;
        private static System.Drawing.Text.PrivateFontCollection? semiBoldCollection;
        private static System.Drawing.FontFamily? regularFamily;
        private static System.Drawing.FontFamily? semiBoldFamily;
        private static bool attemptedLoad;
        private static readonly Regex ColorTagPattern = new(@"<color=(?<color>#[0-9a-fA-F]{6}(?:[0-9a-fA-F]{2})?)>|</color>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static bool TryDraw(Rect rect, string text, GUIStyle style)
        {
            if (string.IsNullOrEmpty(text) || rect.width <= 1f || rect.height <= 1f)
            {
                return true;
            }

            if (!EnsureLoaded())
            {
                return false;
            }

            var width = Mathf.Max(1, Mathf.CeilToInt(rect.width));
            var height = Mathf.Max(1, Mathf.CeilToInt(rect.height));
            var fontSize = Mathf.Max(1, style.fontSize);
            var color = style.normal.textColor;
            DesktopTextureKey key = (text, width, height, fontSize, style.richText, style.fontStyle, style.alignment, color);

            Texture2D? texture;
            lock (Sync)
            {
                if (!Cache.TryGetValue(key, out texture) || texture == null)
                {
                    texture = CreateTexture(width, height, text, style, color);
                    if (texture == null)
                    {
                        return false;
                    }

                    Cache[key] = texture;
                    CacheOrder.Enqueue(key);
                    TrimCache();
                }
            }

            GUI.DrawTexture(rect, texture, ScaleMode.StretchToFill, alphaBlend: true);
            return true;
        }

        public static void Clear()
        {
            lock (Sync)
            {
                foreach (var texture in Cache.Values)
                {
                    if (texture != null)
                    {
                        UnityEngine.Object.Destroy(texture);
                    }
                }

                Cache.Clear();
                CacheOrder.Clear();
            }
        }

        private static void TrimCache()
        {
            while (Cache.Count > MaxCachedTextTextures && CacheOrder.Count > 0)
            {
                var oldestKey = CacheOrder.Dequeue();
                if (!Cache.TryGetValue(oldestKey, out var texture))
                {
                    continue;
                }

                Cache.Remove(oldestKey);
                if (texture != null)
                {
                    UnityEngine.Object.Destroy(texture);
                }
            }
        }

        public static bool TryMeasureWidth(string text, GUIStyle style, out float width)
        {
            width = 0f;
            if (string.IsNullOrEmpty(text) || !EnsureLoaded())
            {
                return false;
            }

            try
            {
                using var bitmap = new System.Drawing.Bitmap(1, 1, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using var graphics = System.Drawing.Graphics.FromImage(bitmap);
                graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                using var font = CreateDrawingFont(style);
                if (style.richText && TryParseRichColorSegments(text, style.normal.textColor, out var segments))
                {
                    width = MeasureSegmentsWidth(graphics, font, segments) + (GetEdgePadding(style) * 2f);
                }
                else
                {
                    using var format = CreateStringFormat(style);
                    width = graphics.MeasureString(text, font, int.MaxValue, format).Width + (GetEdgePadding(style) * 2f);
                }

                return width > 0f;
            }
            catch
            {
                width = 0f;
                return false;
            }
        }

        private static bool EnsureLoaded()
        {
            if (regularFamily != null && semiBoldFamily != null)
            {
                return true;
            }

            if (attemptedLoad)
            {
                return regularFamily != null || semiBoldFamily != null;
            }

            attemptedLoad = true;
            try
            {
                var regularPath = TekoFontProvider.GetFontFilePath(FontStyle.Normal);
                if (!string.IsNullOrWhiteSpace(regularPath) && System.IO.File.Exists(regularPath))
                {
                    regularCollection = new System.Drawing.Text.PrivateFontCollection();
                    regularCollection.AddFontFile(regularPath);
                    regularFamily = regularCollection.Families.FirstOrDefault();
                }

                var semiBoldPath = TekoFontProvider.GetFontFilePath(FontStyle.Bold);
                if (!string.IsNullOrWhiteSpace(semiBoldPath) && System.IO.File.Exists(semiBoldPath))
                {
                    semiBoldCollection = new System.Drawing.Text.PrivateFontCollection();
                    semiBoldCollection.AddFontFile(semiBoldPath);
                    semiBoldFamily = semiBoldCollection.Families.FirstOrDefault();
                }

                semiBoldFamily ??= regularFamily;
                regularFamily ??= semiBoldFamily;
            }
            catch
            {
            }

            return regularFamily != null || semiBoldFamily != null;
        }

        private static Texture2D? CreateTexture(int width, int height, string text, GUIStyle style, Color color)
        {
            try
            {
                using var bitmap = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
                using (var font = CreateDrawingFont(style))
                {
                    graphics.Clear(System.Drawing.Color.Transparent);
                    graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                    graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    // The bundled Teko faces are upright. Match TMP's synthetic italic slant.
                    if ((style.fontStyle is FontStyle.Italic or FontStyle.BoldAndItalic) && !font.Italic)
                    {
                        using var shear = new System.Drawing.Drawing2D.Matrix(1, 0, -0.17f, 1, height * 0.085f, 0);
                        graphics.Transform = shear;
                    }
                    var edgePadding = GetEdgePadding(style);
                    var drawWidth = Math.Max(1f, width - (edgePadding * 2f));
                    if (style.richText && TryParseRichColorSegments(text, color, out var segments))
                    {
                        DrawRichColorSegments(graphics, font, segments, style, edgePadding, drawWidth, height);
                    }
                    else
                    {
                        using var brush = new System.Drawing.SolidBrush(ToDrawingColor(color));
                        using var format = CreateStringFormat(style);
                        graphics.DrawString(text, font, brush, new System.Drawing.RectangleF(edgePadding, 0f, drawWidth, height), format);
                    }
                }

                // Copy the bitmap in one block. Bitmap.GetPixel is a native GDI+ call per pixel,
                // which stalls the main thread (and VR frames) for every new string drawn.
                var rowBytes = width * 4;
                var raw = new byte[rowBytes * height];
                var bounds = new System.Drawing.Rectangle(0, 0, width, height);
                var bitmapData = bitmap.LockBits(bounds, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    for (var y = 0; y < height; y++)
                    {
                        // GDI+ rows run top-down; Unity textures run bottom-up.
                        var sourceRow = IntPtr.Add(bitmapData.Scan0, (height - y - 1) * bitmapData.Stride);
                        System.Runtime.InteropServices.Marshal.Copy(sourceRow, raw, y * rowBytes, rowBytes);
                    }
                }
                finally
                {
                    bitmap.UnlockBits(bitmapData);
                }

                // Format32bppArgb stores each pixel as B, G, R, A bytes.
                var pixels = new Color32[width * height];
                for (var i = 0; i < pixels.Length; i++)
                {
                    var offset = i * 4;
                    pixels[i] = new Color32(raw[offset + 2], raw[offset + 1], raw[offset], raw[offset + 3]);
                }

                var texture = new Texture2D(width, height, TextureFormat.RGBA32, mipChain: false);
                texture.name = "BL_DesktopTekoText";
                texture.wrapMode = TextureWrapMode.Clamp;
                texture.filterMode = FilterMode.Bilinear;
                texture.SetPixels32(pixels);
                texture.Apply(updateMipmaps: false, makeNoLongerReadable: true);
                return texture;
            }
            catch
            {
                return null;
            }
        }

        private static System.Drawing.Font CreateDrawingFont(GUIStyle style)
        {
            var useSemiBold = style.fontStyle is FontStyle.Bold or FontStyle.BoldAndItalic;
            var family = (useSemiBold ? semiBoldFamily : regularFamily) ?? semiBoldFamily ?? regularFamily;
            if (family == null)
            {
                throw new InvalidOperationException("Teko font family was not loaded.");
            }

            var wantsItalic = style.fontStyle is FontStyle.Italic or FontStyle.BoldAndItalic;
            var drawingStyle = wantsItalic && family.IsStyleAvailable(System.Drawing.FontStyle.Italic)
                ? System.Drawing.FontStyle.Italic
                : System.Drawing.FontStyle.Regular;

            return new System.Drawing.Font(family, Mathf.Max(1, style.fontSize), drawingStyle, System.Drawing.GraphicsUnit.Pixel);
        }

        private static bool TryParseRichColorSegments(string text, Color defaultColor, out List<RichColorSegment> segments)
        {
            segments = new List<RichColorSegment>();
            if (string.IsNullOrEmpty(text) || text.IndexOf("<color=", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }

            var currentColor = defaultColor;
            var position = 0;
            foreach (Match match in ColorTagPattern.Matches(text))
            {
                if (match.Index > position)
                {
                    segments.Add(new RichColorSegment(text.Substring(position, match.Index - position), currentColor));
                }

                if (match.Value.StartsWith("</color>", StringComparison.OrdinalIgnoreCase))
                {
                    currentColor = defaultColor;
                }
                else
                {
                    var colorText = match.Groups["color"].Value;
                    currentColor = ColorUtility.TryParseHtmlString(colorText, out var parsedColor) ? parsedColor : defaultColor;
                }

                position = match.Index + match.Length;
            }

            if (position < text.Length)
            {
                segments.Add(new RichColorSegment(text.Substring(position), currentColor));
            }

            segments.RemoveAll(segment => string.IsNullOrEmpty(segment.Text));
            return segments.Count > 0;
        }

        private static float MeasureSegmentsWidth(
            System.Drawing.Graphics graphics,
            System.Drawing.Font font,
            IReadOnlyList<RichColorSegment> segments)
        {
            var width = 0f;
            using var format = CreateSegmentStringFormat();
            foreach (var segment in segments)
            {
                width += graphics.MeasureString(segment.Text, font, int.MaxValue, format).Width;
            }

            return width;
        }

        private static void DrawRichColorSegments(
            System.Drawing.Graphics graphics,
            System.Drawing.Font font,
            IReadOnlyList<RichColorSegment> segments,
            GUIStyle style,
            float edgePadding,
            float drawWidth,
            float height)
        {
            var totalWidth = MeasureSegmentsWidth(graphics, font, segments);
            var x = style.alignment switch
            {
                TextAnchor.UpperCenter or TextAnchor.MiddleCenter or TextAnchor.LowerCenter => edgePadding + Math.Max(0f, (drawWidth - totalWidth) * 0.5f),
                TextAnchor.UpperRight or TextAnchor.MiddleRight or TextAnchor.LowerRight => edgePadding + Math.Max(0f, drawWidth - totalWidth),
                _ => edgePadding
            };
            var y = style.alignment switch
            {
                TextAnchor.MiddleLeft or TextAnchor.MiddleCenter or TextAnchor.MiddleRight => Math.Max(0f, (height - font.Height) * 0.5f),
                TextAnchor.LowerLeft or TextAnchor.LowerCenter or TextAnchor.LowerRight => Math.Max(0f, height - font.Height),
                _ => 0f
            };

            using var format = CreateSegmentStringFormat();
            foreach (var segment in segments)
            {
                var segmentWidth = graphics.MeasureString(segment.Text, font, int.MaxValue, format).Width;
                using var brush = new System.Drawing.SolidBrush(ToDrawingColor(segment.Color));
                graphics.DrawString(segment.Text, font, brush, new System.Drawing.RectangleF(x, y, Math.Max(1f, segmentWidth + 2f), height), format);
                x += segmentWidth;
            }
        }

        private static System.Drawing.StringFormat CreateSegmentStringFormat()
        {
            var format = (System.Drawing.StringFormat)System.Drawing.StringFormat.GenericTypographic.Clone();
            format.FormatFlags |= System.Drawing.StringFormatFlags.NoClip;
            format.Trimming = System.Drawing.StringTrimming.None;
            format.Alignment = System.Drawing.StringAlignment.Near;
            format.LineAlignment = System.Drawing.StringAlignment.Near;
            return format;
        }

        private static float GetEdgePadding(GUIStyle style)
        {
            return Mathf.Max(4f, Mathf.Ceil(style.fontSize * 0.16f));
        }

        private static System.Drawing.StringFormat CreateStringFormat(GUIStyle style)
        {
            var format = (System.Drawing.StringFormat)System.Drawing.StringFormat.GenericTypographic.Clone();
            format.FormatFlags |= System.Drawing.StringFormatFlags.NoClip;
            format.Trimming = System.Drawing.StringTrimming.None;
            format.Alignment = style.alignment switch
            {
                TextAnchor.UpperCenter or TextAnchor.MiddleCenter or TextAnchor.LowerCenter => System.Drawing.StringAlignment.Center,
                TextAnchor.UpperRight or TextAnchor.MiddleRight or TextAnchor.LowerRight => System.Drawing.StringAlignment.Far,
                _ => System.Drawing.StringAlignment.Near
            };
            format.LineAlignment = style.alignment switch
            {
                TextAnchor.MiddleLeft or TextAnchor.MiddleCenter or TextAnchor.MiddleRight => System.Drawing.StringAlignment.Center,
                TextAnchor.LowerLeft or TextAnchor.LowerCenter or TextAnchor.LowerRight => System.Drawing.StringAlignment.Far,
                _ => System.Drawing.StringAlignment.Near
            };
            return format;
        }

        private static System.Drawing.Color ToDrawingColor(Color color)
        {
            return System.Drawing.Color.FromArgb(
                Mathf.RoundToInt(Mathf.Clamp01(color.a) * 255f),
                Mathf.RoundToInt(Mathf.Clamp01(color.r) * 255f),
                Mathf.RoundToInt(Mathf.Clamp01(color.g) * 255f),
                Mathf.RoundToInt(Mathf.Clamp01(color.b) * 255f));
        }

        private readonly struct RichColorSegment
        {
            public RichColorSegment(string text, Color color)
            {
                Text = text;
                Color = color;
            }

            public string Text { get; }

            public Color Color { get; }
        }
    }

    private static bool IsScoreSaberViewModel(OverlayViewModel model) => LeaderboardRowStyle.IsScoreSaber(model);

    private static Texture2D MakeTexture(Color color)
    {
        var texture = new Texture2D(1, 1);
        texture.SetPixel(0, 0, color);
        texture.Apply();
        return texture;
    }

    private static float GetBackgroundOpacity01(OverlayConfig currentConfig, bool expanded)
    {
        return Mathf.Clamp01((float)(currentConfig.GetBackgroundOpacity(expanded) / 100.0));
    }

    private static void ApplyWorldQuadColor(GameObject quad, Color color)
    {
        var renderer = quad.GetComponent<MeshRenderer>();
        var material = renderer != null ? renderer.sharedMaterial : null;
        if (material != null && material.color != color)
        {
            material.color = color;
        }
    }

    private GameObject CreateWorldQuad(string name, Transform parent, Texture2D? texture, Color color, int sortingOrder)
    {
        // World panels have no CanvasRenderer to provide UI vertex colors or clipping data.
        // Supply an explicit white stream on a shared, collider-free mesh.
        if (worldQuadMesh == null)
        {
            worldQuadMesh = new Mesh
            {
                name = "BeatRelay row",
                vertices = new[] { new Vector3(-.5f, -.5f), new Vector3(-.5f, .5f), new Vector3(.5f, .5f), new Vector3(.5f, -.5f) },
                uv = new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right },
                colors = new[] { Color.white, Color.white, Color.white, Color.white },
                triangles = new[] { 0, 1, 2, 0, 2, 3 }
            };
            worldQuadMesh.RecalculateNormals();
        }
        var quad = new GameObject(name);
        quad.transform.SetParent(parent, false);
        quad.AddComponent<MeshFilter>().sharedMesh = worldQuadMesh;
        var renderer = quad.AddComponent<MeshRenderer>();
        renderer.sharedMaterial = CreateWorldQuadMaterial(texture, color);
        renderer.sortingOrder = sortingOrder;
        return quad;
    }

    internal static string QuadMaterialSource { get; private set; } = "none";

    private static Material CreateWorldQuadMaterial(Texture2D? texture, Color color)
    {
        var material = CreateNoGlowQuadMaterial() ?? CreateLegacyQuadMaterial();
        material.color = color;
        if (texture != null)
        {
            material.mainTexture = texture;
        }

        if (material.HasProperty("_ZWrite"))
        {
            material.SetFloat("_ZWrite", 0f);
        }

        material.renderQueue = 3000;
        return material;
    }

    private static Material? CreateNoGlowQuadMaterial()
    {
        // Custom/CustomUI depends on the game's canvas state. Use a standalone UI shader
        // for MeshRenderers and leave the framebuffer alpha (Beat Saber's bloom mask) alone.
        var shader = Shader.Find("UI/Default") ?? Canvas.GetDefaultCanvasMaterial()?.shader;
        if (shader == null) return null;
        var material = new Material(shader) { name = "BeatRelay_Quad_RGB" };
        material.SetFloat("_ColorMask", (float)(UnityEngine.Rendering.ColorWriteMask.All
            & ~UnityEngine.Rendering.ColorWriteMask.Alpha));
        material.SetFloat("_StencilComp", (float)UnityEngine.Rendering.CompareFunction.Always);
        material.DisableKeyword("UNITY_UI_CLIP_RECT");
        material.DisableKeyword("UNITY_UI_ALPHACLIP");
        QuadMaterialSource = "UIDefaultRgb";
        return material;
    }

    private static Material CreateLegacyQuadMaterial()
    {
        var shader = Shader.Find("Unlit/Transparent")
            ?? Shader.Find("Sprites/Default")
            ?? Shader.Find("Legacy Shaders/Transparent/Diffuse")
            ?? Shader.Find("Standard");
        if (shader == null)
        {
            throw new InvalidOperationException("Could not resolve a Unity shader for the overlay quad.");
        }

        QuadMaterialSource = "legacy";
        return new Material(shader);
    }

    private bool HasWorldAnimationInProgress()
    {
        return OverlayExpansionTransition.IsInProgress(expansionBlend, targetExpansionBlend);
    }

    private float GetEasedExpansionBlend()
    {
        return expansionBlend;
    }

    private static string BuildViewModelSignature(OverlayViewModel viewModel, OverlayConfig currentConfig)
    {
        if (viewModel == null)
        {
            return string.Empty;
        }

        var expanded = viewModel.Mode == OverlayMode.Expanded;
        var showAccuracy = currentConfig.GetShowAccuracy(expanded);
        var showPp = LeaderboardRowStyle.ShowPp(currentConfig, viewModel, expanded);
        var showScore = currentConfig.GetShowScore(expanded);
        var builder = new StringBuilder(256);
        builder.Append((int)viewModel.Mode).Append('|')
            .Append(currentConfig.GetShowNames(expanded)).Append('|')
            .Append(showAccuracy).Append('|')
            .Append(showPp).Append('|')
            .Append(showScore).Append('|')
            .Append(currentConfig.GetShowModifiers(expanded)).Append('|')
            .Append(currentConfig.GetShowHighlight(expanded)).Append('|')
            .Append(currentConfig.GetBackgroundOpacity(expanded).ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append('|')
            .Append(viewModel.DisplayName).Append('|')
            .Append(viewModel.RankText).Append('|')
            .Append(viewModel.MovementText).Append('|')
            .Append(viewModel.MessageText).Append('|')
            .Append(viewModel.MapContextText).Append('|')
            .Append(viewModel.ModifiersText).Append('|')
            .Append(viewModel.IsRanked).Append('|')
            .Append(viewModel.SupportsPp).Append('|')
            .Append(viewModel.SourceName).Append('|')
            .Append(showScore ? viewModel.ProjectedScore?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty : string.Empty).Append('|')
            .Append(viewModel.AnimateRankChange).Append('|')
            .Append(viewModel.NoFailPenaltyActive);

        foreach (var row in viewModel.Rows)
        {
            builder.Append("||")
                .Append(row.Rank).Append('|')
                .Append(row.PlayerId).Append('|')
                .Append(row.PlayerName).Append('|')
                .Append(showPp ? row.ValueText : string.Empty).Append('|')
                .Append(row.Modifiers).Append('|')
                .Append(showAccuracy ? row.Accuracy?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty : string.Empty).Append('|')
                .Append(showScore ? row.Score?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty : string.Empty).Append('|')
                .Append(row.IsLocalPlayer).Append('|')
                .Append(row.IsProjected);
        }

        return builder.ToString();
    }
}
#endif
