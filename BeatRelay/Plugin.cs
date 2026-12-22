using System;
using System.IO;
using System.Reflection;
#if NETFRAMEWORK
using IPA;
using IPA.Logging;
using UnityEngine;
#endif
using BeatRelay.BeatSaber;
using BeatRelay.Config;
using BeatRelay.Diagnostics;
#if NETFRAMEWORK
using BeatRelay.ModMenu;
#endif

namespace BeatRelay;

#if NETFRAMEWORK
[Plugin(RuntimeOptions.SingleStartInit)]
#endif
public sealed class Plugin
{
    public const string Name = "BeatRelay";
    public const string Version = "1.0.0";

    private static Plugin? instance;

    private ConfigManager? configManager;
    private IOverlayLogger? logger;
#if NETFRAMEWORK
    private BeatSaberSessionLogger? sessionLogger;
    private BeatSaberRuntimeCoordinator? runtimeCoordinator;
    private OverlayCustomizerMenuManager? overlayCustomizerMenuManager;
    private GameObject? overlayCustomizerMenuManagerObject;
#endif

    private OverlayConfig? config;

#if NETFRAMEWORK
    public Plugin()
        : this(null, null)
    {
    }
#else
    public Plugin()
        : this(null, null)
    {
    }
#endif

    public Plugin(ConfigManager? configManager, IOverlayLogger? logger)
    {
        this.configManager = configManager;
        this.logger = logger;
        instance = this;
    }

    public static Plugin? Instance => instance;

    public bool IsStarted { get; private set; }

    public OverlayConfig Config => config ?? throw new InvalidOperationException("Plugin has not started.");

#if NETFRAMEWORK
    internal BeatSaberSessionLogger? SessionLogger => sessionLogger;

    internal BeatSaberRuntimeCoordinator? RuntimeCoordinator => runtimeCoordinator;

    internal ConfigManager? ConfigManager => configManager;
#endif

#if NETFRAMEWORK
    [Init]
    public void Init(IPA.Logging.Logger ipaLogger)
    {
        logger ??= new BsipaOverlayLogger(ipaLogger);
    }

    [OnStart]
#endif
    public void OnApplicationStart()
    {
        try
        {
            logger ??= CreateDefaultLogger();
            configManager ??= CreateDefaultConfigManager();
            config = configManager.LoadOrCreate();
            logger = new ConfigurableOverlayLogger(logger, config.DebugLogging);
#if NETFRAMEWORK
            runtimeCoordinator = new BeatSaberRuntimeCoordinator(config, logger);
            overlayCustomizerMenuManagerObject = new GameObject("BeatRelay.CustomizerMenuManager");
            UnityEngine.Object.DontDestroyOnLoad(overlayCustomizerMenuManagerObject);
            overlayCustomizerMenuManager = overlayCustomizerMenuManagerObject.AddComponent<OverlayCustomizerMenuManager>();
            overlayCustomizerMenuManager.Initialize(this, logger);
            sessionLogger = new BeatSaberSessionLogger(logger);
            sessionLogger.Install();
#endif
            IsStarted = true;
            logger.Info("plugin_startup", $"{Name} {Version} started. Enabled={config.Enabled}.");
        }
        catch (Exception ex)
        {
            logger?.Error("plugin_start_failed", ex.ToString());
            throw;
        }
    }

#if NETFRAMEWORK
    [OnExit]
#endif
    public void OnApplicationQuit()
    {
        if (!IsStarted)
        {
            return;
        }

#if NETFRAMEWORK
        overlayCustomizerMenuManager?.Shutdown();
        overlayCustomizerMenuManager = null;
        if (overlayCustomizerMenuManagerObject != null)
        {
            UnityEngine.Object.Destroy(overlayCustomizerMenuManagerObject);
            overlayCustomizerMenuManagerObject = null;
        }

        sessionLogger?.Uninstall();
        sessionLogger = null;
        runtimeCoordinator?.Dispose();
        runtimeCoordinator = null;
#endif
        IsStarted = false;
    }

    private static ConfigManager CreateDefaultConfigManager()
    {
        var userData = Path.Combine(GetBeatSaberRootDirectory(), "UserData");
        return new ConfigManager(userData);
    }

    private static IOverlayLogger CreateDefaultLogger()
    {
#if NETFRAMEWORK
        throw new InvalidOperationException("BSIPA must initialize the plugin logger before startup.");
#else
        var logs = Path.Combine(GetBeatSaberRootDirectory(), "Logs");
        return new OverlayLogger(logs);
#endif
    }

    private static string GetBeatSaberRootDirectory()
    {
#if NETFRAMEWORK
        var pluginPath = Assembly.GetExecutingAssembly().Location;
        var pluginDirectory = Path.GetDirectoryName(pluginPath);
        if (!string.IsNullOrWhiteSpace(pluginDirectory))
        {
            var directory = new DirectoryInfo(pluginDirectory);
            return directory.Parent?.FullName ?? directory.FullName;
        }

        return Environment.CurrentDirectory;
#else
        return AppContext.BaseDirectory;
#endif
    }

}
