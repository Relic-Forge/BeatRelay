using System;
using System.Collections.Generic;

namespace BeatRelay.UI;

// Zero-width columns are disabled and consume neither space nor a gap.
public sealed class OverlayContentLayout
{
    public double[] Positions { get; }
    public double Width { get; }

    public OverlayContentLayout(IReadOnlyList<double> widths, double gap, double padding, double? nameGap = null)
    {
        Positions = new double[widths.Count];
        var cursor = padding;
        var hasColumn = false;
        for (var i = 0; i < widths.Count; i++)
        {
            Positions[i] = double.NaN;
            if (widths[i] <= 0d) continue;
            if (hasColumn) cursor += i == 1 ? nameGap ?? gap : gap;
            Positions[i] = cursor;
            cursor += widths[i];
            hasColumn = true;
        }

        Width = cursor + padding;
    }

    public static double InterpolatePosition(double collapsed, double expanded, double progress)
    {
        if (double.IsNaN(collapsed)) return double.IsNaN(expanded) ? 0d : expanded;
        if (double.IsNaN(expanded)) return collapsed;
        return collapsed + ((expanded - collapsed) * progress);
    }

    public static double FieldOpacity(bool collapsed, bool expanded, double expansion)
    {
        if (collapsed == expanded) return collapsed ? 1d : 0d;
        return expanded ? expansion : 1d - expansion;
    }
}
