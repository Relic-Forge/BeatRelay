#if NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using BeatRelay.Config;
using BeatRelay.UI;
using UnityEngine;

namespace BeatRelay.BeatSaber;

public sealed partial class InGameOverlayRenderer
{
    private const float DesktopRankSlideSeconds = 0.54f;
    private float desktopSlideDuration = DesktopRankSlideSeconds;
    private int desktopSlideFromRank;
    private static readonly Color ScoreSaberDesktopLocalText = new Color32(0xFF, 0xD2, 0x0A, 0xFF);
    private static readonly Regex DesktopValueTag = new(
        @"<(?:(?:color=(?<color>#[0-9a-f]{6}(?:[0-9a-f]{2})?))|(?:size=(?<size>[0-9]+(?:\.[0-9]+)?)%)|(?<endColor>/color)|/size)>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private readonly Dictionary<(string Text, int FontSize, FontStyle Style, bool RichText), float> desktopRunWidths = new();
    private readonly List<DesktopSlidingRow> desktopSlidingRows = new();
    private string? desktopRankSource;
    private int desktopWindowCount;
    private int desktopLocalRank;
    private float desktopSlideStarted;
    private float desktopSlideOffset;

    // Only the interpolated position and displayed rank change between snapshots.
    private OverlayViewModel? desktopSnapshot;
    private string[][] desktopFields = Array.Empty<string[]>();
    private int[] desktopRanks = Array.Empty<int>();
    private readonly float[] desktopColumnWidths = new float[4];
    private readonly Dictionary<(string Text, int Size), List<(string Text, Color Color, int FontSize)>> desktopRuns = new();
    private DesktopStyles? desktopStyles;

    private sealed class DesktopStyles
    {
        public readonly GUIStyle Source, Rank, Name, Value, Segment;
        public readonly bool ScoreSaber;

        public DesktopStyles(GUIStyle source, bool scoreSaber)
        {
            Source = source;
            ScoreSaber = scoreSaber;
            Rank = new GUIStyle(source)
            {
                fontStyle = FontStyle.BoldAndItalic,
                alignment = scoreSaber ? TextAnchor.MiddleRight : TextAnchor.MiddleCenter,
                richText = false
            };
            Name = new GUIStyle(Rank)
            {
                alignment = TextAnchor.MiddleLeft,
                fontStyle = scoreSaber ? FontStyle.Italic : FontStyle.BoldAndItalic
            };
            Value = new GUIStyle(Rank)
            {
                alignment = TextAnchor.MiddleRight,
                richText = true,
                normal = { textColor = Color.white }
            };
            Segment = new GUIStyle(Value) { richText = false };
        }
    }

    private void DrawDesktopLeaderboard(OverlayConfig currentConfig, OverlayViewModel currentViewModel, float scaled, float entrance)
    {
        const bool expanded = true;
        var scoreSaber = IsScoreSaberViewModel(currentViewModel);
        var showHighlight = currentConfig.GetShowHighlight(expanded);
        var showNames = currentConfig.GetShowNames(expanded);
        var margin = Mathf.Min(28f * scaled, Mathf.Min(Screen.width, Screen.height) * 0.05f);
        var padding = 14f * scaled;
        var desiredSize = 19f * scaled;
        var pitchPerFontPixel = LeaderboardRowStyle.RowPitch(scoreSaber);
        var window = new OverlayRowWindow(currentViewModel.Rows, currentConfig.ExpandedVisiblePlayerCount);
        if (window.Count == 0)
        {
            ResetDesktopRankSlide();
            return;
        }

        var now = Time.unscaledTime;
        var motion = UpdateDesktopRankSlide(currentViewModel, window, now, (float)currentConfig.UpdateIntervalSeconds);
        if (!ReferenceEquals(desktopSnapshot, currentViewModel) || desktopFields.Length != desktopSlidingRows.Count)
        {
            if (desktopFields.Length != desktopSlidingRows.Count)
            {
                desktopFields = new string[desktopSlidingRows.Count][];
                desktopRanks = new int[desktopSlidingRows.Count];
            }
            for (var i = 0; i < desktopFields.Length; i++)
            {
                var row = desktopSlidingRows[i].Row;
                desktopFields[i] = LeaderboardRowStyle.Fields(currentConfig, currentViewModel, row, expanded);
                desktopRanks[i] = row.Rank;
            }
            desktopSnapshot = currentViewModel;
        }
        var formatted = desktopFields;
        var localIndex = currentViewModel.Rows[window.Local].IsLocalPlayer ? window.Above : -1;
        var localPosition = localIndex < 0 ? 0f : desktopSlidingRows[localIndex].Position(motion.Progress, motion.Offset);
        var displayedRank = DisplayedDesktopRank(motion.Progress);
        for (var i = 0; i < formatted.Length; i++)
        {
            var rank = desktopSlidingRows[i].Row.Rank;
            if (localIndex >= 0 && motion.Progress < 1f && desktopSlidingRows[i].Row.Rank > 0)
            {
                // Outgoing rows still carry the previous ordering. Move the local
                // insertion point as each opponent is passed, keeping ranks unique.
                var referenceRank = i < window.Count ? desktopLocalRank : desktopSlideFromRank;
                if (i == localIndex) rank = displayedRank;
                else
                {
                    if (rank > referenceRank) rank--;
                    if (rank >= displayedRank) rank++;
                }
            }
            if (desktopRanks[i] != rank)
            {
                desktopRanks[i] = rank;
                formatted[i][0] = scoreSaber ? "#" + rank.ToString("N0", CultureInfo.InvariantCulture)
                    : rank.ToString(CultureInfo.InvariantCulture);
            }
        }

        var desiredHeight = 2f * padding + window.Count * desiredSize * pitchPerFontPixel;
        var verticalFit = Mathf.Min(1f, (Screen.height - 2f * margin) / desiredHeight);
        padding *= verticalFit;
        var availableWidth = Screen.width - 2f * margin;
        var baseSize = Mathf.Max(1, Mathf.FloorToInt(desiredSize * verticalFit));
        if (desktopStyles == null || !ReferenceEquals(desktopStyles.Source, rowStyle) || desktopStyles.ScoreSaber != scoreSaber)
            desktopStyles = new DesktopStyles(rowStyle!, scoreSaber);
        var rankRowStyle = desktopStyles.Rank;
        var nameStyle = desktopStyles.Name;
        var valueStyle = desktopStyles.Value;
        var segmentStyle = desktopStyles.Segment;
        var valueWidths = desktopColumnWidths;
        float rankWidth, preferredNameWidth, valuesWidth, fieldGap, nameGap, textEdge;
        do
        {
            rankRowStyle.fontSize = nameStyle.fontSize = baseSize;
            valueStyle.fontSize = Mathf.Max(1, Mathf.RoundToInt(baseSize * LeaderboardRowStyle.StatScale(scoreSaber)));
            textEdge = DesktopTextEdgePadding(baseSize);
            fieldGap = baseSize * LeaderboardRowStyle.StatGap(scoreSaber);
            nameGap = showNames ? baseSize * LeaderboardRowStyle.NameGap(scoreSaber) : 0f;
            rankWidth = 0f;
            var minimumNameWidth = showNames
                ? MeasureDesktopRun(LeaderboardRowStyle.NameSample(scoreSaber), nameStyle) - 2f * textEdge
                : 0f;
            preferredNameWidth = minimumNameWidth;
            Array.Clear(valueWidths, 0, valueWidths.Length);
            foreach (var fields in formatted)
            {
                rankWidth = Mathf.Max(rankWidth, MeasureDesktopRun(fields[0], rankRowStyle) - 2f * textEdge);
                if (showNames && fields[1].Length > 0)
                    preferredNameWidth = Mathf.Max(preferredNameWidth, MeasureDesktopRun(fields[1], nameStyle) - 2f * textEdge);
                for (var column = 0; column < valueWidths.Length; column++)
                {
                    var value = fields[column + 2];
                    if (value.Length > 0)
                        valueWidths[column] = Mathf.Max(valueWidths[column], MeasureDesktopValue(value, valueStyle, segmentStyle));
                }
            }

            valuesWidth = 0f;
            for (var column = 0; column < valueWidths.Length; column++)
            {
                if (valueWidths[column] <= 0f) continue;
                valueWidths[column] = Mathf.Max(valueWidths[column], baseSize * LeaderboardRowStyle.MinimumWidth(scoreSaber, column + 2));
                valuesWidth += fieldGap + valueWidths[column];
            }

            var minimumWidth = 2f * padding + rankWidth + nameGap + minimumNameWidth + valuesWidth;
            if (minimumWidth <= availableWidth || baseSize == 1) break;
            baseSize = Mathf.Max(1, Mathf.Min(baseSize - 1, Mathf.FloorToInt(baseSize * availableWidth / minimumWidth)));
        } while (true);

        var rowWidth = Mathf.Min(availableWidth, 2f * padding + rankWidth + nameGap + preferredNameWidth + valuesWidth);
        var rowRight = Screen.width - margin - padding;
        var rowLeft = Screen.width - margin - rowWidth + padding;
        var nameLeft = rowLeft + rankWidth + nameGap;
        var valuesLeft = rowRight - valuesWidth;
        var nameWidth = Mathf.Max(0f, valuesLeft - nameLeft);
        var rowPitch = baseSize * pitchPerFontPixel;
        var rowGap = Mathf.Min(rowPitch * 0.1f, scaled * verticalFit);
        var rowHeight = rowPitch - rowGap;
        var height = 2f * padding + window.Count * rowPitch;
        var panel = new Rect(Screen.width - margin - rowWidth, margin, rowWidth, height);
        EnsureRowTextures();
        var divider = scoreSaber ? scoreSaberDivider : beatLeaderDivider;
        var regularHighlight = scoreSaber ? scoreSaberHighlight : beatLeaderHighlight;
        GUI.Box(panel, GUIContent.none, panelStyle);
        float ApplyArrival(int index, float alpha = 1f)
        {
            var arrival = OverlayRowMotion.Entrance(entrance, index, window.Count);
            GUI.color = new Color(1f, 1f, 1f, arrival * alpha);
            return OverlayRowMotion.EntranceOffset * rowPitch * (1f - arrival);
        }
        var rowsTop = panel.y + padding;
        GUI.BeginGroup(new Rect(0f, rowsTop, Screen.width, window.Count * rowPitch));
        try
        {
            for (var rowIndex = 1; rowIndex < window.Count; rowIndex++)
            {
                var shift = entrance < 1f ? ApplyArrival(rowIndex) : 0f;
                if (divider != null)
                    GUI.DrawTexture(new Rect(rowLeft + shift, rowIndex * rowPitch - rowGap,
                        rowRight - rowLeft, Mathf.Max(1f, rowGap)), divider);
            }

            if (showHighlight)
            {
                var highlight = currentViewModel.NoFailPenaltyActive ? nfHighlight : regularHighlight;
                if (highlight != null && currentViewModel.Rows[window.Local].IsLocalPlayer)
                {
                    var y = localPosition * rowPitch;
                    var outset = Mathf.Min(padding, fieldGap);
                    var verticalInset = Mathf.Max(0f, (rowHeight - rowPitch * LeaderboardRowStyle.HighlightFraction(scoreSaber)) * 0.5f);
                    var shift = entrance < 1f ? ApplyArrival(localIndex) : 0f;
                    GUI.DrawTexture(new Rect(rowLeft + shift - outset, y + verticalInset,
                        rowRight - rowLeft + 2f * outset, rowHeight - 2f * verticalInset), highlight);
                }
            }

            // Draw the local row last so it stays readable as two rows cross.
            var originalColor = Color.white;
            try
            {
                for (var rowIndex = 0; rowIndex < desktopSlidingRows.Count; rowIndex++)
                {
                    if (rowIndex == localIndex) continue;
                    var color = originalColor;
                    if (localIndex >= 0 && motion.Progress < 1f)
                    {
                        var position = desktopSlidingRows[rowIndex].Position(motion.Progress, motion.Offset);
                        color.a *= 1f - 0.82f * Mathf.Clamp01(1f - Mathf.Abs(position - localPosition));
                    }
                    GUI.color = color;
                    DrawRow(rowIndex);
                }
            }
            finally { GUI.color = originalColor; }
            if (localIndex >= 0) DrawRow(localIndex);
        }
        finally
        {
            GUI.EndGroup();
        }

        void DrawRow(int rowIndex)
        {
            var shift = entrance < 1f ? ApplyArrival(rowIndex, GUI.color.a) : 0f;
            var slidingRow = desktopSlidingRows[rowIndex];
            var y = slidingRow.Position(motion.Progress, motion.Offset) * rowPitch;
            var fields = formatted[rowIndex];
            Color identityColor = scoreSaber
                ? slidingRow.Row.IsLocalPlayer ? ScoreSaberDesktopLocalText : new Color32(244, 246, 250, 255)
                : Color.white;
            rankRowStyle.normal.textColor = identityColor;
            nameStyle.normal.textColor = identityColor;
            DrawDesktopText(new Rect(rowLeft + shift - textEdge, y, rankWidth + 2f * textEdge, rowHeight), fields[0], rankRowStyle);
            if (nameWidth > 0f)
                DrawDesktopText(new Rect(nameLeft + shift - textEdge, y, nameWidth + 2f * textEdge, rowHeight), fields[1], nameStyle);

            var x = valuesLeft + shift;
            for (var column = 0; column < valueWidths.Length; column++)
            {
                var columnWidth = valueWidths[column];
                if (columnWidth <= 0f) continue;
                x += fieldGap;
                var value = fields[column + 2];
                var edge = DesktopTextEdgePadding(valueStyle.fontSize);
                var fieldRect = new Rect(x - edge, y, columnWidth + 2f * edge, rowHeight);
                if (value.Length > 0 && LeaderboardRowStyle.CenterColumn(scoreSaber, column + 2))
                    fieldRect.x -= (columnWidth - MeasureDesktopValue(value, valueStyle, segmentStyle)) * 0.5f;
                DrawDesktopValue(fieldRect, value, valueStyle, segmentStyle, column == 0);
                x += columnWidth;
            }
        }
    }

    private void ResetDesktopRankSlide()
    {
        desktopSlidingRows.Clear();
        desktopSnapshot = null;
        desktopFields = Array.Empty<string[]>();
        desktopRanks = Array.Empty<int>();
        desktopRuns.Clear();
        desktopRunWidths.Clear();
        desktopStyles = null;
        desktopRankSource = null;
        desktopWindowCount = 0;
        desktopLocalRank = 0;
        desktopSlideStarted = float.NegativeInfinity;
        desktopSlideOffset = 0f;
    }

    private (float Progress, float Offset) UpdateDesktopRankSlide(OverlayViewModel model, OverlayRowWindow window, float now, float refreshSeconds)
    {
        var local = model.Rows[window.Local];
        var newRank = local.IsLocalPlayer ? local.Rank : 0;
        if (desktopWindowCount != window.Count || desktopRankSource != model.SourceName || newRank <= 0 || desktopLocalRank <= 0)
        {
            desktopSlidingRows.Clear();
            desktopSlideStarted = float.NegativeInfinity;
            desktopSlideOffset = 0f;
            desktopRankSource = model.SourceName;
            desktopWindowCount = window.Count;
            for (var i = 0; i < window.Count; i++)
                desktopSlidingRows.Add(new DesktopSlidingRow(model.Rows[window.Start + i], i, i));
        }
        else if (newRank != desktopLocalRank && window.Count > 1)
        {
            var previousMotion = DesktopRankSlideProgress(now);
            desktopSlideFromRank = DisplayedDesktopRank(previousMotion.Progress);
            desktopSlideDuration = Mathf.Clamp(refreshSeconds, 0.25f, DesktopRankSlideSeconds);
            var previous = desktopSlidingRows.ToArray();
            var matched = new bool[previous.Length];
            var direction = newRank < desktopLocalRank ? 1 : -1;
            var slideDistance = Mathf.Min(window.Count, (float)Math.Abs((long)newRank - desktopLocalRank));
            desktopSlidingRows.Clear();
            desktopSlideStarted = now;
            desktopSlideOffset = 0f;
            for (var i = 0; i < window.Count; i++)
            {
                var row = model.Rows[window.Start + i];
                var start = direction > 0 ? Mathf.Min(-1f, i - slideDistance) : Mathf.Max(window.Count, i + slideDistance);
                for (var p = 0; p < previous.Length; p++)
                {
                    if (matched[p] || !SameDesktopPlayer(previous[p].Row, row)) continue;
                    matched[p] = true;
                    start = previous[p].Position(previousMotion.Progress, previousMotion.Offset);
                    // A centered window can shift around the local player. Let the
                    // rows pass before the viewport settles back on its center slot.
                    if (row.IsLocalPlayer && previous[p].End == i)
                        desktopSlideOffset = -direction * 0.3f;
                    break;
                }
                desktopSlidingRows.Add(new DesktopSlidingRow(row, start, i));
            }

            for (var p = 0; p < previous.Length; p++)
            {
                if (matched[p]) continue;
                var start = previous[p].Position(previousMotion.Progress, previousMotion.Offset);
                if (start <= -1f || start >= window.Count) continue;
                var end = direction > 0 ? Mathf.Max(window.Count, start + slideDistance) : Mathf.Min(-1f, start - slideDistance);
                desktopSlidingRows.Add(new DesktopSlidingRow(previous[p].Row, start, end));
            }
        }
        else
        {
            for (var i = 0; i < window.Count; i++)
            {
                var row = model.Rows[window.Start + i];
                var previous = desktopSlidingRows[i];
                desktopSlidingRows[i] = SameDesktopPlayer(previous.Row, row)
                    ? new DesktopSlidingRow(row, previous.Start, i)
                    : new DesktopSlidingRow(row, i, i);
            }
        }

        desktopLocalRank = newRank;
        var motion = DesktopRankSlideProgress(now);
        if (motion.Progress >= 1f && desktopSlidingRows.Count > window.Count)
            desktopSlidingRows.RemoveRange(window.Count, desktopSlidingRows.Count - window.Count);
        return motion;
    }

    private (float Progress, float Offset) DesktopRankSlideProgress(float now)
    {
        var t = (now - desktopSlideStarted) / desktopSlideDuration;
        if (t >= 1f) return (1f, 0f);
        if (t <= 0f) return (0f, 0f);
        // Soft glide has a slightly longer ease-out than ease-in.
        var rise = Math.Pow(t, 1.6);
        var progress = rise / (rise + Math.Pow(1d - t, 1.92));
        return ((float)progress, desktopSlideOffset * (float)Math.Sin(Math.PI * progress));
    }

    private int DisplayedDesktopRank(float progress) =>
        (int)Math.Floor(desktopSlideFromRank + (desktopLocalRank - (double)desktopSlideFromRank) * progress + 0.5);

    private static bool SameDesktopPlayer(OverlayRowViewModel left, OverlayRowViewModel right)
    {
        if (left.IsLocalPlayer || right.IsLocalPlayer) return left.IsLocalPlayer && right.IsLocalPlayer;
        if (!string.IsNullOrEmpty(left.PlayerId) || !string.IsNullOrEmpty(right.PlayerId))
            return string.Equals(left.PlayerId, right.PlayerId, StringComparison.OrdinalIgnoreCase);
        return left.Rank == right.Rank && string.Equals(left.PlayerName, right.PlayerName, StringComparison.Ordinal);
    }

    private readonly struct DesktopSlidingRow
    {
        public readonly OverlayRowViewModel Row;
        public readonly float Start;
        public readonly float End;

        public DesktopSlidingRow(OverlayRowViewModel row, float start, float end)
        {
            Row = row;
            Start = start;
            End = end;
        }

        public float Position(float progress, float offset) => Mathf.Lerp(Start, End, progress) + offset;
    }

    private void DrawDesktopValue(Rect rect, string text, GUIStyle valueStyle, GUIStyle segmentStyle, bool modifier)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (text.IndexOf("<size=", StringComparison.OrdinalIgnoreCase) < 0)
        {
            DrawDesktopText(rect, text, valueStyle);
            return;
        }

        var runs = ParseDesktopValueRuns(text, valueStyle.fontSize);
        var right = rect.xMax - DesktopTextEdgePadding(valueStyle.fontSize);
        for (var i = runs.Count - 1; i >= 0; i--)
        {
            var run = runs[i];
            segmentStyle.fontSize = run.FontSize;
            segmentStyle.normal.textColor = run.Color;
            var edge = DesktopTextEdgePadding(run.FontSize);
            var width = MeasureDesktopRun(run.Text, segmentStyle);
            var baselineOffset = modifier ? 0f : (valueStyle.fontSize - run.FontSize) * 0.3f;
            DrawDesktopText(new Rect(right + edge - width, rect.y + baselineOffset, width, rect.height), run.Text, segmentStyle);
            right -= width - 2f * edge;
        }
    }

    private float MeasureDesktopValue(string text, GUIStyle valueStyle, GUIStyle segmentStyle)
    {
        if (text.IndexOf("<size=", StringComparison.OrdinalIgnoreCase) < 0)
            return MeasureDesktopRun(text, valueStyle) - 2f * DesktopTextEdgePadding(valueStyle.fontSize);

        var width = 0f;
        foreach (var run in ParseDesktopValueRuns(text, valueStyle.fontSize))
        {
            segmentStyle.fontSize = run.FontSize;
            width += MeasureDesktopRun(run.Text, segmentStyle) - 2f * DesktopTextEdgePadding(run.FontSize);
        }
        return width;
    }

    private List<(string Text, Color Color, int FontSize)> ParseDesktopValueRuns(string text, int baseSize)
    {
        var key = (text, baseSize);
        if (desktopRuns.TryGetValue(key, out var cached)) return cached;

        var runs = new List<(string Text, Color Color, int FontSize)>(3);
        var color = Color.white;
        var fontSize = baseSize;
        var start = 0;
        foreach (Match tag in DesktopValueTag.Matches(text))
        {
            if (tag.Index > start)
            {
                runs.Add((text.Substring(start, tag.Index - start), color, fontSize));
            }

            if (tag.Groups["color"].Success)
            {
                color = ColorUtility.TryParseHtmlString(tag.Groups["color"].Value, out var parsedColor)
                    ? parsedColor
                    : Color.white;
            }
            else if (tag.Groups["endColor"].Success)
            {
                color = Color.white;
            }
            else
            {
                fontSize = float.TryParse(tag.Groups["size"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent)
                    ? Mathf.Max(1, Mathf.RoundToInt(baseSize * (percent / 100f)))
                    : baseSize;
            }

            start = tag.Index + tag.Length;
        }

        if (start < text.Length)
        {
            runs.Add((text.Substring(start), color, fontSize));
        }

        if (desktopRuns.Count >= 256) desktopRuns.Clear();
        desktopRuns.Add(key, runs);
        return runs;
    }

    private static float DesktopTextEdgePadding(int fontSize) => Mathf.Max(4f, Mathf.Ceil(fontSize * 0.16f));

    private float MeasureDesktopRun(string text, GUIStyle style)
    {
        var key = (text, style.fontSize, style.fontStyle, style.richText);
        if (!desktopRunWidths.TryGetValue(key, out var width))
        {
            if (desktopRunWidths.Count >= 256)
            {
                desktopRunWidths.Clear();
            }

            width = DesktopTekoTextRenderer.TryMeasureWidth(text, style, out var measured)
                ? Mathf.Ceil(measured)
                : Mathf.Ceil(style.CalcSize(new GUIContent(text)).x) + 2f * DesktopTextEdgePadding(style.fontSize);
            desktopRunWidths.Add(key, width);
        }

        return width;
    }
}
#endif
