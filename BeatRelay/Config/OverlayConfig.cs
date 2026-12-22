using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BeatRelay.Config;

public sealed class OverlayConfig
{
    public const int MaxVisiblePlayerCount = 5;

    private const string DefaultPositionPreset = "AboveMultiplier";
    private const int CurrentScaleSemanticsVersion = 2;

    private static readonly HashSet<string> PositionPresets = new(StringComparer.OrdinalIgnoreCase)
    {
        "AboveMultiplier",
        "BelowMultiplier",
        "BelowEnergy",
        "AboveCombo",
        "BelowCombo",
        "AboveHighway",
        "UnderEnergy",
        "AboveScore",
        "AboveLane",
        "RightSide"
    };

    public bool Enabled { get; set; } = true;

    public bool EnableDesktopOverlay { get; set; }

    public int ScaleSemanticsVersion { get; set; } = CurrentScaleSemanticsVersion;

    // Legacy single-scale setting retained for migration safety.
    public double OverlayScale { get; set; } = 1.0;

    public double InGameOverlayScale { get; set; } = 1.0;

    public double DesktopOverlayScale { get; set; } = 1.0;

    public double UpdateIntervalSeconds { get; set; } = 1.0;

    public const string AutomaticMode = "Automatic";
    public const string CompactMode = "Always compact";
    public const string ExpandedMode = "Always expanded";
    public string DisplayMode { get; set; } = AutomaticMode;

    // Keep old user files readable without letting a saved false override compact mode.
    public bool AlwaysExpand
    {
        get => DisplayMode == ExpandedMode;
        set
        {
            if (value) DisplayMode = ExpandedMode;
            else if (AlwaysExpand) DisplayMode = AutomaticMode;
        }
    }

    [JsonIgnore]
    public bool AlwaysCompact => DisplayMode == CompactMode;

    public double ExpandOnBreakSeconds { get; set; } = 3.5;

    public int VisiblePlayerCount { get; set; } = 2;

    public int ExpandedVisiblePlayerCount { get; set; } = 4;

    [JsonIgnore]
    public int BufferedPlayerCount => Math.Max(VisiblePlayerCount, ExpandedVisiblePlayerCount);

    public string LeaderboardSource { get; set; } = "BeatLeader";

    public int ScoreSaberRealmId { get; set; } = 1;

    [JsonIgnore]
    public bool PreviewExpanded { get; set; }


    public double BackgroundOpacity { get; set; }

    public bool ShowHighlight { get; set; } = true;

    public bool ShowPp { get; set; } = true;

    public bool ShowModifiers { get; set; } = true;

    public bool ShowNames { get; set; } = true;

    public bool ShowAccuracy { get; set; }

    public bool ShowScore { get; set; }


    public double CollapsedBackgroundOpacity { get; set; }

    public bool CollapsedShowHighlight { get; set; } = true;

    public bool CollapsedShowPp { get; set; } = true;

    public bool CollapsedShowModifiers { get; set; } = true;

    public bool CollapsedShowNames { get; set; } = true;

    public bool CollapsedShowAccuracy { get; set; } = true;

    public bool CollapsedShowScore { get; set; }


    public double ExpandedBackgroundOpacity { get; set; }

    public bool ExpandedShowHighlight { get; set; } = true;

    public bool ExpandedShowPp { get; set; } = true;

    public bool ExpandedShowModifiers { get; set; } = true;

    public bool ExpandedShowNames { get; set; } = true;

    public bool ExpandedShowAccuracy { get; set; } = true;

    public bool ExpandedShowScore { get; set; }

    [JsonIgnore]
    public double NoteGapSeconds
    {
        get => ExpandOnBreakSeconds;
        set => ExpandOnBreakSeconds = value;
    }

    [JsonIgnore]
    public string ManualBeatLeaderPlayerId { get; set; } = string.Empty;

    [JsonIgnore]
    public bool DebugLogging { get; set; }

    [JsonIgnore]
    public bool UseRawPpRank { get; set; }

    [JsonIgnore]
    public bool ExpandedOnPause
    {
        get => AlwaysExpand;
        set => AlwaysExpand = value;
    }

    [JsonIgnore]
    public bool ExpandedOnNoteGap
    {
        get => true;
        set { }
    }

    public string PositionPreset { get; set; } = "AboveHighway";

    [JsonExtensionData]
    public Dictionary<string, JToken>? ExtensionData { get; set; }

    public void Normalize()
    {
        Normalize(migrateLegacyScaleValues: false);
    }

    public void Normalize(bool migrateLegacyScaleValues)
    {
        if (InGameOverlayScale.Equals(1.0) && DesktopOverlayScale.Equals(1.0) && !OverlayScale.Equals(1.0))
        {
            InGameOverlayScale = OverlayScale;
            DesktopOverlayScale = OverlayScale;
        }

        MigrateLegacyValues();
        if (migrateLegacyScaleValues)
        {
            InGameOverlayScale *= 0.5;
        }

        UpdateIntervalSeconds = Clamp(UpdateIntervalSeconds, 0.25, 3.0, 1.0);
        ExpandOnBreakSeconds = Clamp(ExpandOnBreakSeconds, 2.0, 10.0, 3.5);
        OverlayScale = Clamp(OverlayScale, 0.5, 2.0, 1.0);
        InGameOverlayScale = Clamp(InGameOverlayScale, 0.5, 2.0, 1.0);
        DesktopOverlayScale = Clamp(DesktopOverlayScale, 0.5, 2.0, 1.0);
        VisiblePlayerCount = ClampInt(VisiblePlayerCount, 0, MaxVisiblePlayerCount, 4);
        ExpandedVisiblePlayerCount = ClampInt(ExpandedVisiblePlayerCount, 0, MaxVisiblePlayerCount, 4);
        if (DisplayMode != CompactMode && DisplayMode != ExpandedMode) DisplayMode = AutomaticMode;
        LeaderboardSource = NormalizeLeaderboardSource(LeaderboardSource);
        if (ScoreSaberRealmId <= 0) ScoreSaberRealmId = 1;
        BackgroundOpacity = Clamp(BackgroundOpacity, 0.0, 100.0, 88.0);
        CollapsedBackgroundOpacity = Clamp(CollapsedBackgroundOpacity, 0.0, 100.0, 88.0);
        ExpandedBackgroundOpacity = Clamp(ExpandedBackgroundOpacity, 0.0, 100.0, 88.0);
        PositionPreset = NormalizePositionPreset(PositionPreset);
        ScaleSemanticsVersion = CurrentScaleSemanticsVersion;
        EnableDesktopOverlay = EnableDesktopOverlay;
        Enabled = Enabled;
    }

    public double GetEffectiveInGameOverlayScale() => InGameOverlayScale * 2.0;

    public double GetBackgroundOpacity(bool expanded) => expanded ? ExpandedBackgroundOpacity : CollapsedBackgroundOpacity;

    public void SetBackgroundOpacity(bool expanded, double value)
    {
        if (expanded)
        {
            ExpandedBackgroundOpacity = value;
        }
        else
        {
            CollapsedBackgroundOpacity = value;
        }

        BackgroundOpacity = value;
    }

    public bool GetShowHighlight(bool expanded) => expanded ? ExpandedShowHighlight : CollapsedShowHighlight;

    public void SetShowHighlight(bool expanded, bool value)
    {
        if (expanded)
        {
            ExpandedShowHighlight = value;
        }
        else
        {
            CollapsedShowHighlight = value;
        }

        ShowHighlight = value;
    }

    public bool GetShowPp(bool expanded) => expanded ? ExpandedShowPp : CollapsedShowPp;

    public void SetShowPp(bool expanded, bool value)
    {
        if (expanded)
        {
            ExpandedShowPp = value;
        }
        else
        {
            CollapsedShowPp = value;
        }

        ShowPp = value;
    }

    public bool GetShowModifiers(bool expanded) => expanded ? ExpandedShowModifiers : CollapsedShowModifiers;

    public void SetShowModifiers(bool expanded, bool value)
    {
        if (expanded)
        {
            ExpandedShowModifiers = value;
        }
        else
        {
            CollapsedShowModifiers = value;
        }

        ShowModifiers = value;
    }

    public bool GetShowNames(bool expanded) => expanded ? ExpandedShowNames : CollapsedShowNames;

    public void SetShowNames(bool expanded, bool value)
    {
        if (expanded)
        {
            ExpandedShowNames = value;
        }
        else
        {
            CollapsedShowNames = value;
        }

        ShowNames = value;
    }

    public bool GetShowAccuracy(bool expanded) => expanded ? ExpandedShowAccuracy : CollapsedShowAccuracy;

    public void SetShowAccuracy(bool expanded, bool value)
    {
        if (expanded)
        {
            ExpandedShowAccuracy = value;
        }
        else
        {
            CollapsedShowAccuracy = value;
        }

        ShowAccuracy = value;
    }

    public bool GetShowScore(bool expanded) => expanded ? ExpandedShowScore : CollapsedShowScore;

    public void SetShowScore(bool expanded, bool value)
    {
        if (expanded)
        {
            ExpandedShowScore = value;
        }
        else
        {
            CollapsedShowScore = value;
        }

        ShowScore = value;
    }

    private void MigrateLegacyValues()
    {
        if (ExtensionData == null || ExtensionData.Count == 0)
        {
            return;
        }

        if (TryReadDouble("NoteGapSeconds", out var noteGapSeconds))
        {
            ExpandOnBreakSeconds = noteGapSeconds;
        }

        if (TryReadDouble("InGameOverlayScale", out var inGameScale))
        {
            InGameOverlayScale = inGameScale;
        }

        if (TryReadDouble("DesktopOverlayScale", out var desktopScale))
        {
            DesktopOverlayScale = desktopScale;
        }

        if (TryReadString("PositionPreset", out var preset))
        {
            PositionPreset = NormalizePositionPreset(preset);
        }

        if (TryReadString("LeaderboardSource", out var leaderboardSource))
        {
            LeaderboardSource = NormalizeLeaderboardSource(leaderboardSource);
        }

        // Fold the active legacy layout into the one world-space size slider once.
        var sizeKey = AlwaysExpand ? "ExpandedPlayerRowScale" : "CollapsedPlayerRowScale";
        if (TryReadDouble(sizeKey, out var factor) && factor > 0)
            InGameOverlayScale *= Clamp(factor, 0.5, 2.0, 1.0);

        ExtensionData.Clear();
    }

    private bool TryReadDouble(string key, out double value)
    {
        value = 0;
        if (ExtensionData == null || !ExtensionData.TryGetValue(key, out var element))
        {
            return false;
        }

        if (element.Type is JTokenType.Integer or JTokenType.Float)
        {
            value = (double)element;
            return true;
        }

        if (element.Type == JTokenType.String && double.TryParse((string?)element, out value))
        {
            return true;
        }

        return false;
    }

    private bool TryReadString(string key, out string value)
    {
        value = string.Empty;
        if (ExtensionData == null || !ExtensionData.TryGetValue(key, out var element))
        {
            return false;
        }

        if (element.Type == JTokenType.String)
        {
            value = (string?)element ?? string.Empty;
            return true;
        }

        if (element.Type == JTokenType.Null)
        {
            return false;
        }

        value = element.ToString(Formatting.None);
        return !string.IsNullOrWhiteSpace(value);
    }

    private static string NormalizePositionPreset(string? preset)
    {
        if (string.IsNullOrWhiteSpace(preset))
        {
            return DefaultPositionPreset;
        }

        var normalized = preset!.Trim();
        if (normalized.Equals("UpperRight", StringComparison.OrdinalIgnoreCase))
        {
            return DefaultPositionPreset;
        }

        if (normalized.Equals("UnderEnergy", StringComparison.OrdinalIgnoreCase))
        {
            return "BelowEnergy";
        }

        if (normalized.Equals("AboveLane", StringComparison.OrdinalIgnoreCase))
        {
            return "AboveHighway";
        }

        return PositionPresets.Contains(normalized) ? normalized : DefaultPositionPreset;
    }

    private static string NormalizeLeaderboardSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return "BeatLeader";
        }

        return source!.Trim().Equals("ScoreSaber", StringComparison.OrdinalIgnoreCase)
            ? "ScoreSaber"
            : "BeatLeader";
    }

    private static double Clamp(double value, double min, double max, double fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return fallback;
        }

        return value < min ? min : value > max ? max : value;
    }

    private static int ClampInt(int value, int min, int max, int fallback)
    {
        if (min > max)
        {
            return fallback;
        }

        return value < min ? min : value > max ? max : value;
    }
}
