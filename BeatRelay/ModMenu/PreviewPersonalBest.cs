#if NETFRAMEWORK
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace BeatRelay.ModMenu;

internal static class PreviewPersonalBest
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo? PlayerDataField = typeof(StandardLevelDetailView).GetField("_playerData", PrivateInstance);
    private static readonly FieldInfo? LoaderField = typeof(StandardLevelDetailView).GetField("_beatmapDataLoader", PrivateInstance);
    private static readonly FieldInfo? CacheField = typeof(BeatmapDataLoader).GetField("_lastUsedBeatmapDataCache", PrivateInstance);
    private static readonly FieldInfo? CachedKeyField = typeof(LastUsedBeatmapDataCache).GetField("_beatmapKey", PrivateInstance);
    private static readonly FieldInfo? CachedModifiersField = typeof(LastUsedBeatmapDataCache).GetField("_gameplayModifiers", PrivateInstance);

    internal static (int? Score, int? MaxScore) Read(BeatmapKey key)
    {
        try
        {
            return ReadStats(key);
        }
        catch (System.Exception error)
        {
            Debug.LogWarning("[BeatRelay] Preview personal best unavailable: " + error.Message);
            return (null, null);
        }
    }

    private static (int? Score, int? MaxScore) ReadStats(BeatmapKey key)
    {
        if (!key.IsValid()) return (null, null);

        var detailView = Resources.FindObjectsOfTypeAll<StandardLevelDetailView>()
            .FirstOrDefault(view => view.isActiveAndEnabled);
        if (detailView == null || PlayerDataField?.GetValue(detailView) is not PlayerData playerData)
        {
            return (null, null);
        }

        var stats = playerData.TryGetPlayerLevelStatsData(in key);
        int? personalBest = stats is { validScore: true, highScore: > 0 } ? stats.highScore : null;
        return (personalBest, ReadCachedMaxScore(detailView, key));
    }

    private static int? ReadCachedMaxScore(StandardLevelDetailView detailView, BeatmapKey key)
    {
        // The menu's note totals lack the scoring types and order needed for an exact maximum.
        if (LoaderField?.GetValue(detailView) is not BeatmapDataLoader loader ||
            CacheField?.GetValue(loader) is not LastUsedBeatmapDataCache cache ||
            cache.cachedReadonlyBeatmapData == null ||
            CachedKeyField?.GetValue(cache) is not BeatmapKey cachedKey || !cachedKey.Equals(key) ||
            CachedModifiersField == null)
        {
            return null;
        }

        if (CachedModifiersField.GetValue(cache) is GameplayModifiers modifiers &&
            !modifiers.AreValuesEqual(GameplayModifiers.noModifiers))
        {
            return null;
        }

        var maxScore = ScoreModel.ComputeMaxMultipliedScoreForBeatmap(cache.cachedReadonlyBeatmapData);
        return maxScore > 0 ? maxScore : null;
    }
}
#endif
