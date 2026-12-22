namespace BeatRelay.Diagnostics;

public sealed class ConfigurableOverlayLogger : IOverlayLogger
{
    private readonly IOverlayLogger innerLogger;
    private readonly bool debugEnabled;

    public ConfigurableOverlayLogger(IOverlayLogger innerLogger, bool debugEnabled)
    {
        this.innerLogger = innerLogger ?? throw new System.ArgumentNullException(nameof(innerLogger));
        this.debugEnabled = debugEnabled;
    }

    public void Info(string eventName, string message)
    {
        if (!debugEnabled && eventName != "plugin_startup")
        {
            return;
        }

        innerLogger.Info(eventName, message);
    }

    internal static bool IsVerbose(IOverlayLogger logger) =>
        logger is not ConfigurableOverlayLogger configured || configured.debugEnabled;

    public void Warn(string eventName, string message)
    {
        innerLogger.Warn(eventName, message);
    }

    public void Error(string eventName, string message)
    {
        innerLogger.Error(eventName, message);
    }
}
