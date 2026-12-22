using System;
using System.Collections.Generic;
using System.Linq;

namespace BeatRelay.ScoreSaber;

public static class ScoreSaberModifierPolicy
{
    private static readonly Dictionary<string, double> ModifierValues = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NF"] = -0.50d,
        ["SS"] = -0.30d,
        ["NB"] = -0.10d,
        ["NO"] = -0.05d,
        ["NA"] = -0.30d,
        ["DA"] = 0.02d,
        ["FS"] = 0.08d,
        ["SF"] = 0d,
        ["GN"] = 0.04d
    };

    public static bool TryResolveScoreModifierMultipliers(
        IReadOnlyList<string>? activeModifiers,
        bool includeNoFailPenalty,
        bool allowPositiveModifiers,
        out double positiveMultiplier,
        out double negativeMultiplier,
        IReadOnlyDictionary<string, double>? realmValues = null)
    {
        positiveMultiplier = 1d;
        negativeMultiplier = 1d;
        var normalized = GetDisplayModifiers(activeModifiers, includeNoFailPenalty);
        if (normalized.Count == 0)
        {
            return false;
        }

        var total = 1d;
        foreach (var modifier in normalized)
        {
            if ((realmValues == null || !realmValues.TryGetValue(modifier, out var value))
                && !ModifierValues.TryGetValue(modifier, out value))
            {
                continue;
            }

            if (value > 0 && !allowPositiveModifiers)
            {
                continue;
            }

            total += value;
        }

        positiveMultiplier = Math.Max(1d, total);
        negativeMultiplier = Math.Max(0d, Math.Min(1d, total));
        return Math.Abs(total - 1d) > 0.0001d;
    }

    public static IReadOnlyList<string> GetDisplayModifiers(IReadOnlyList<string>? activeModifiers, bool includeNoFail)
    {
        if (activeModifiers == null || activeModifiers.Count == 0)
        {
            return Array.Empty<string>();
        }

        return activeModifiers
            .Select(NormalizeModifierToken)
            .Where(modifier => !string.IsNullOrWhiteSpace(modifier))
            .Where(modifier => !string.Equals(modifier, "ZM", StringComparison.OrdinalIgnoreCase))
            .Where(modifier => !string.Equals(modifier, "NF", StringComparison.OrdinalIgnoreCase) || includeNoFail)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList()!;
    }

    private static string? NormalizeModifierToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var token = value!.Trim().ToUpperInvariant().Replace(" ", string.Empty).Replace("-", string.Empty).Replace("_", string.Empty);
        return token switch
        {
            "NOFAIL" or "NOFAILON0ENERGY" => "NF",
            "SLOWER" or "SLOWERSONG" => "SS",
            "NOBOMBS" => "NB",
            "NOWALLS" or "NOOBSTACLES" => "NO",
            "NOARROWS" or "NONOTES" => "NA",
            "DISAPPEARINGARROWS" => "DA",
            "FASTER" or "FASTERSONG" => "FS",
            "SUPERFAST" or "SUPERFASTSONG" or "SFS" => "SF",
            "GHOSTNOTES" => "GN",
            "PRO" or "PROMODE" => "PM",
            "SMALLNOTES" or "SMALLCUBES" => "SC",
            "STRICTANGLES" => "SA",
            "ZEN" or "ZENMODE" => "ZM",
            _ => token
        };
    }
}
