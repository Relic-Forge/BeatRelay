using System;
using System.Collections.Generic;

namespace BeatRelay.UI;

// Rows are sorted and shared by both layouts. Even-sized windows favor the next player to beat.
public readonly struct OverlayRowWindow
{
    public int Start { get; }
    public int Count { get; }
    public int Local { get; }
    public int Above => Count == 0 ? 0 : Local - Start;
    public int Below => Count == 0 ? 0 : Count - Above - 1;

    public OverlayRowWindow(IReadOnlyList<OverlayRowViewModel> rows, int requested)
    {
        var local = 0;
        while (local < rows.Count && !rows[local].IsLocalPlayer) local++;
        Local = local == rows.Count ? 0 : local;
        Count = Math.Min(rows.Count, Math.Max(0, requested));
        Start = StartIndex(Local, rows.Count, Count);
    }

    public static int StartIndex(int local, int available, int count) =>
        Math.Max(0, Math.Min(local - count / 2, available - count));

    // Rank changes move the highlight through the window. At the top or
    // bottom of the leaderboard the whole window must not follow it.
    public float LocalOffset => Count / 2 - Above;

    public float RowOffset(int index, OverlayRowWindow expanded, float progress) =>
        Local - index + LocalOffset + (expanded.LocalOffset - LocalOffset) * progress;

    public bool Contains(int i) => i >= Start && i < Start + Count;

    public float Opacity(int index, OverlayRowWindow expanded, float rowProgress)
    {
        var compact = Contains(index);
        var full = expanded.Contains(index);
        if (compact == full) return compact ? 1f : 0f;
        return full ? rowProgress : 1f - rowProgress;
    }

    // BeatLeader moves three units across a 5.2-unit row. Retrace the path
    // on collapse so changing direction halfway never jumps across the row.
    public const float EntryOffset = -3f / 5.2f;

    public float Slide(int index, OverlayRowWindow expanded, float rowProgress)
    {
        if (index == Local || Contains(index) == expanded.Contains(index)) return 0f;
        return EntryOffset * (1f - Opacity(index, expanded, rowProgress));
    }
}
