#if NETFRAMEWORK
namespace BeatRelay.Diagnostics;

internal sealed class BsipaOverlayLogger : IOverlayLogger
{
    private readonly IPA.Logging.Logger logger;

    public BsipaOverlayLogger(IPA.Logging.Logger logger)
    {
        this.logger = logger ?? throw new System.ArgumentNullException(nameof(logger));
    }

    public void Info(string eventName, string message)
    {
        // Keep issue triage and opt-in timings without including row snapshots or player data.
        if (eventName is "plugin_startup" or "runtime_session_start_result" or "runtime_session_skipped"
            or "runtime_no_fail_penalty_active" or "scoresaber_request"
            or "session_scan_page_fetched" or "session_page_fetched"
            or "performance_menu_registration" or "performance_renderer_summary"
            or "session_hooks_install" or "session_hooks_uninstall")
            logger.Info($"[{eventName}] {message}");
    }

    public void Warn(string eventName, string message) => logger.Warn($"[{eventName}] {message}");

    public void Error(string eventName, string message) => logger.Error($"[{eventName}] {message}");
}
#endif
