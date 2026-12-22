#if NETFRAMEWORK
using System;
using System.Reflection;

namespace BeatRelay.BeatSaber;

// Reads replay state from the BeatLeader and ScoreSaber mods by reflection, so BeatRelay
// works whether or not either mod is installed. Verified against BeatLeader 0.10.0 and
// ScoreSaber 3.3.23:
// - BeatLeader: ReplayerLauncher.IsStartedAsReplay (public static) is set *after* the level's
//   Init runs and cleared when the level finishes, so it can only be read during gameplay.
// - ScoreSaber: ReplayStateRegistry.IsPlaybackEnabled (internal static) is set before Init,
//   and ScoreSaber replays launch with gameMode "Replay".
internal static class ExternalReplayState
{
    public const string ScoreSaberReplayGameMode = "Replay";

    private static bool resolved;
    private static MethodInfo? beatLeaderIsStartedAsReplay;
    private static MethodInfo? beatLeaderLaunchData;
    private static MethodInfo? scoreSaberIsPlaybackEnabled;

    public static bool IsBeatLeaderReplay()
    {
        Resolve();
        try
        {
            // LaunchData is null outside a replay, which guards against a stale flag.
            return beatLeaderIsStartedAsReplay?.Invoke(null, null) is true
                && beatLeaderLaunchData?.Invoke(null, null) != null;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsScoreSaberPlaybackEnabled()
    {
        Resolve();
        try
        {
            return scoreSaberIsPlaybackEnabled?.Invoke(null, null) is true;
        }
        catch
        {
            return false;
        }
    }

    private static void Resolve()
    {
        // First called from a level Init postfix, after every plugin has loaded.
        if (resolved)
        {
            return;
        }

        resolved = true;
        const string launcher = "BeatLeader.Replayer.ReplayerLauncher";
        beatLeaderIsStartedAsReplay = OptionalGetter("BeatLeader", launcher, "IsStartedAsReplay");
        beatLeaderLaunchData = OptionalGetter("BeatLeader", launcher, "LaunchData");
        scoreSaberIsPlaybackEnabled = OptionalGetter("ScoreSaber",
            "ScoreSaber.Features.Replays.ReplayStateRegistry", "IsPlaybackEnabled");
    }

    // Missing mods and version-specific replay APIs are normal. Probe only
    // loaded assemblies, without triggering a loader request or Harmony warning.
    private static MethodInfo? OptionalGetter(string assemblyName, string typeName, string property)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name != assemblyName) continue;
                return assembly.GetType(typeName, throwOnError: false)?.GetProperty(property, flags)?.GetGetMethod(true);
            }
        }
        catch (Exception ex) when (ex is TypeLoadException || ex is System.IO.FileNotFoundException
            || ex is System.IO.FileLoadException || ex is AmbiguousMatchException)
        {
            // An incompatible optional API must not prevent the other provider from working.
        }
        return null;
    }
}
#endif
