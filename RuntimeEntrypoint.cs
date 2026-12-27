using System;
using System.Collections.Generic;
using BepInEx.Bootstrap;

namespace LoadTimeProfiler;

public static class RuntimeEntrypoint
{
    private static bool _chainloaderStarted;
#if DEBUG
    internal static bool ChainloaderCompleted { get; private set; }
#endif

    public static void BeforeChainloaderStart()
    {
        try
        {
            LoadTimeProfilerPatcher.InitializeProfiler();
            LogFiltering.InstallPluginOwnership();
            LoadTimeProfilerPatcher.AttachBepInExLogger();
            try { LoadTimeProfilerPatcher.CheckStartupAccelerator(); }
            catch (Exception ex) { LoadTimeProfilerPatcher.LogWarning("StartupAccelerator detection failed: " + ex.Message); }

            bool detailed = LoadTimeProfilerPatcher.DetailedProfilingEnabled;
            long started = detailed ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            RuntimeHookInstaller.Install();
            if (detailed)
            {
                ReferenceProbes.BeginStartup();
                WorkTiming.Record(WorkTiming.CurrentSession, LoadTimeProfilerPatcher.ModGUID, "runtime hook setup",
                    (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000d / System.Diagnostics.Stopwatch.Frequency, "setup");
            }

#if DEBUG
            if (LoadTimeProfilerPatcher.AccelerationAllowed)
#endif
            {
                StartupAcceleration.InstallBeforeChainloader();
                ConnectionStability.InstallBeforeChainloader();
                StartupAcceleration.BeginChainloader();
            }

            if (LoadTimeProfilerPatcher.ProfilingEnabled)
            {
                if (RuntimeHookInstaller.StartupCompletionHookInstalled)
                    LoadingWorkProfiler.Begin(ProfileSession.Startup);
                ChainloaderProfiler.BeginChainloader();
            }

#if DEBUG
            if (!LoadTimeProfilerPatcher.AccelerationAllowed)
            {
                if (detailed) HarmonyBuilds.Begin(measure: true, batch: false);
            }
            else
#endif
                StartupAcceleration.BeginLoadHooks();
            _chainloaderStarted = true;
        }
        catch (Exception ex)
        {
            LoadingWorkProfiler.For(ProfileSession.Startup)?.Stop();
            try
            {
                StartupAcceleration.EndChainloader();
            }
            catch (Exception cleanupException)
            {
                ProfilerLog.WriteLine(
                    "Startup acceleration cleanup after initialization failure also failed: " +
                    cleanupException);
            }
            finally
            {
                StartupAcceleration.AbortStartupScope();
            }

            ReferenceProbes.EndStartup();
            RuntimeHookInstaller.RemovePluginConstructionHook();
            ProfilerLog.WriteLine("Runtime hook initialization failed: " + ex);
            LoadTimeProfilerPatcher.LogError("Runtime hook initialization failed: " + ex.Message);
        }
    }

    // Chainloader registers each GUID immediately before AddComponent invokes the plugin's Awake.
    // Repeat once after loading in case a third party delayed the construction hook.
    internal static void CheckPluginConflicts()
    {
        if (LoadTimeProfilerPatcher.LocalizationCacheEnabled &&
            Chainloader.PluginInfos.ContainsKey("com.maxsch.valheim.LocalizationCache"))
            LoadTimeProfilerPatcher.YieldLocalizationCache();
        if (LoadTimeProfilerPatcher.TimeoutProtectionEnabled &&
            Chainloader.PluginInfos.ContainsKey("com.maxsch.valheim.TimeoutLimit"))
            LoadTimeProfilerPatcher.YieldTimeoutProtection();
    }

    public static void AfterChainloaderStart()
    {
        HarmonyBuilds.End();
        try { CheckPluginConflicts(); }
        catch (Exception ex) { LoadTimeProfilerPatcher.LogWarning("Plugin compatibility check failed: " + ex.Message); }
        bool prepareServerAttribution =
            LoadTimeProfilerPatcher.ProfilingEnabled &&
            _chainloaderStarted &&
            LoadTimeProfilerPatcher.IsDedicatedServer;
        try
        {
            StartupAcceleration.EndChainloader();
        }
        catch (Exception ex)
        {
            ProfilerLog.WriteWarning("Startup acceleration completion failed: " + ex);
        }

        try
        {
            StartupAcceleration.AfterChainloaderStart();
        }
        catch (Exception ex)
        {
            ProfilerLog.WriteWarning("Localization adapter reconciliation failed: " + ex);
        }

        try
        {
            if (_chainloaderStarted &&
                LoadTimeProfilerPatcher.ProfilingEnabled)
            {
                ChainloaderProfiler.EndChainloader();
            }
        }
        catch (Exception ex)
        {
            ProfilerLog.WriteLine("Chainloader completion measurement failed: " + ex);
        }
        finally
        {
            _chainloaderStarted = false;
            ReferenceProbes.EndStartup();
            RuntimeHookInstaller.RemovePluginConstructionHook();
        }

#if DEBUG
        ChainloaderCompleted = true;
#endif
        if (LoadTimeProfilerPatcher.DetailedProfilingEnabled)
        {
            try { ReferenceProbes.Install(); }
            catch (Exception ex) { ProfilerLog.WriteWarning("Reference timing unavailable: " + ex.Message); }
        }
        if (LoadingWorkProfiler.For(ProfileSession.Startup) is { } work &&
            !RuntimeHookInstaller.IsStartupCompletionHookActive())
            work.Stop();
        if (LoadTimeProfilerPatcher.TimeoutProtectionEnabled)
        {
            try
            {
                ConnectionStability.InstallLoadedModIntegrations();
            }
            catch (Exception ex)
            {
                ProfilerLog.WriteLine("Connection stability integration failed: " + ex);
                LoadTimeProfilerPatcher.LogWarning(
                    "Connection stability integration failed: " + ex.Message);
            }
        }

        if (prepareServerAttribution)
        {
            try
            {
                DeepLobbyAttributionProfiler.PrepareForActiveSession();
            }
            catch (Exception ex)
            {
                ProfilerLog.WriteLine("Dedicated server attribution preparation failed: " + ex);
            }
        }

        // Begin watching after the startup config-save scope has been flushed.
        ConfigAutoReload.Start();
        RegisterModSettings();
    }

    private static void RegisterModSettings()
    {
        ModConfiguration? configuration = LoadTimeProfilerPatcher.Configuration;
        if (configuration == null) return;

        var mods = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (configuration.StartupSettings.LogFilteringEnabled)
            {
                foreach (var info in Chainloader.PluginInfos.Values)
                {
                    if (info.Instance == null || info.Metadata.GUID == LoadTimeProfilerPatcher.ModGUID) continue;
                    mods[info.Metadata.GUID] = info.Metadata.Name;
                }
            }
            configuration.EnsureModEntries(LogFiltering.ConflictName == null ? mods : null);
        }
        catch (Exception ex)
        {
            LoadTimeProfilerPatcher.LogWarning("Could not populate [Logging.Mods]. Existing rules remain available: " + ex.Message);
        }

        ConfigManagerIntegration.TryRegister(configuration, mods);
    }

    internal static void HandleChainloaderFailure(Exception exception)
    {
        if (!_chainloaderStarted)
        {
            return;
        }

        try
        {
            if (LoadTimeProfilerPatcher.ProfilingEnabled)
            {
                try
                {
                    ChainloaderProfiler.EndChainloader();
                }
                catch (Exception measurementException)
                {
                    ProfilerLog.WriteLine(
                        "Chainloader failure measurement cleanup failed: " + measurementException);
                }

                TimelineProfiler.AbortStartup(
                    "BepInEx.Chainloader.Start failed: " + exception.GetType().Name);
            }
        }
        catch (Exception cleanupException)
        {
            ProfilerLog.WriteLine(
                "Chainloader failure report cleanup failed: " + cleanupException);
        }
        finally
        {
            _chainloaderStarted = false;
            ReferenceProbes.EndStartup();
            RuntimeHookInstaller.RemovePluginConstructionHook();
            StartupAcceleration.AbortStartupScope();
        }
    }
}
