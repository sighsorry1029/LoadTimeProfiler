using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;

namespace LoadTimeProfiler;

internal static class StartupAcceleration
{
    private static readonly object Lock = new();
    private static readonly Harmony Harmony =
        new(LoadTimeProfilerPatcher.ModGUID + ".startup-acceleration");
    private static readonly Dictionary<ConfigFile, TrackedConfig> TrackedConfigs =
        new(ReferenceComparer<ConfigFile>.Instance);

    private static bool _installed;
    private static bool _scopeActive;
    private static bool _boundaryInstalled;
    private static bool _localizationInstalled;
    private static bool _localizationAdaptersInstalled;
    private static bool _localizationAdapterScopeStarted;
    private static bool _configHooksInstalled;
    private static MethodInfo? _configSaveMethod;
    private static bool _configCompatibilityBypassed;
    private static MethodInfo? _configReloadMethod;
    private static bool _menuArmed;
    private static volatile int _menuThread;

    internal static void InstallBeforeChainloader()
    {
        lock (Lock)
        {
            if (_installed)
            {
                return;
            }

            _installed = true;
        }

        bool accelerationRequested =
            LoadTimeProfilerPatcher.StartupAccelerationEnabled;
        bool boundaryRequired =
            LoadTimeProfilerPatcher.ProfilingEnabled ||
            accelerationRequested;
        if (boundaryRequired)
        {
            _boundaryInstalled =
                InstallChainloaderSafetyFinalizer();
        }

        if (!accelerationRequested)
        {
            return;
        }

        if (LoadTimeProfilerPatcher.LocalizationCacheEnabled)
        {
            _localizationInstalled =
                LocalizationAcceleration.Install(Harmony);
            _localizationAdaptersInstalled =
                LocalizationAdapterRegistry.InstallBeforeChainloader();
        }

        if (LoadTimeProfilerPatcher.ConfigWriteCoalescingEnabled)
        {
            _configHooksInstalled = InstallConfigHooks();
            if (_configHooksInstalled && _boundaryInstalled && !LoadTimeProfilerPatcher.IsDedicatedServer)
                InstallMenuConfigHooks();
        }
    }

    internal static void BeginLoadHooks()
    {
        if (!_boundaryInstalled) return;
        if (LoadTimeProfilerPatcher.TypeLookupCacheEnabled && RuntimeHookInstaller.IsStartupCompletionHookActive())
            TypeLookupCache.Begin(world: false);
        if (_scopeActive && !LoadTimeProfilerPatcher.IsDedicatedServer &&
            RuntimeHookInstaller.IsStartupCompletionHookActive())
            ConfigListenerIndex.Begin();
        HarmonyBuilds.Begin(LoadTimeProfilerPatcher.DetailedProfilingEnabled, LoadTimeProfilerPatcher.HarmonyBatchingEnabled);
    }

    internal static void BeginChainloader()
    {
        lock (Lock)
        {
            _configCompatibilityBypassed = false;
            TrackedConfigs.Clear();
            _scopeActive =
                LoadTimeProfilerPatcher.ConfigWriteCoalescingEnabled &&
                _boundaryInstalled &&
                _configHooksInstalled;
        }

        _localizationAdapterScopeStarted = false;
        if (_localizationAdaptersInstalled &&
            _boundaryInstalled &&
            RuntimeHookInstaller.StartupCompletionHookInstalled)
        {
            LocalizationAdapterRegistry.BeginStartupScope();
            _localizationAdapterScopeStarted = true;
        }
        else if (_localizationAdaptersInstalled)
        {
            LocalizationAdapterRegistry.AbortStartupScope();
            ProfilerLog.WriteWarning(
                "External localization producer acceleration stayed fail-open because an exception-safe startup boundary was unavailable.");
        }

        if (LoadTimeProfilerPatcher.StartupAccelerationEnabled &&
            !_boundaryInstalled)
        {
            ProfilerLog.WriteWarning(
                "Startup acceleration scopes were not started because the Chainloader safety boundary is unavailable.");
        }
    }

    internal static void EndChainloader()
    {
        try { HarmonyBuilds.End(); }
        finally { FlushConfigs(); }
    }

    internal static void AfterChainloaderStart()
    {
        if (_localizationInstalled)
        {
            LocalizationAcceleration.FinalizeLoadedCompatibility();
        }

        if ((_localizationAdapterScopeStarted || LoadTimeProfilerPatcher.TypeLookupCacheEnabled || LoadTimeProfilerPatcher.ObjectNameCacheEnabled) &&
            !RuntimeHookInstaller.IsStartupCompletionHookActive())
        {
            ProfilerLog.WriteWarning(
                "Startup caches stopped because the startup completion hook was removed.");
            AbortStartupScope();
            return;
        }

        if (_boundaryInstalled && LoadTimeProfilerPatcher.ObjectNameCacheEnabled)
            ObjectNameCache.Begin(world: false);

        _menuArmed = _configReloadMethod != null && !_configCompatibilityBypassed;
        if (!_menuArmed || !RuntimeHookInstaller.IsStartupCompletionHookActive())
            ConfigListenerIndex.End();

        if (_localizationAdaptersInstalled &&
            _localizationAdapterScopeStarted)
        {
            LocalizationAdapterRegistry.AfterChainloaderStart();
        }
    }

    internal static void EndStartupScope()
    {
        EndMenuWrites();
        ObjectNameCache.End();
        TypeLookupCache.End();
        if (_localizationAdaptersInstalled &&
            _localizationAdapterScopeStarted)
        {
            _localizationAdapterScopeStarted = false;
            try
            {
                LocalizationAdapterRegistry.EndStartupScope();
            }
            catch (Exception ex)
            {
                ProfilerLog.WriteWarning(
                    "Localization adapter startup cleanup warning: " +
                    ex.GetBaseException().Message);
            }
        }
    }

    internal static void AbortStartupScope()
    {
        EndMenuWrites();
        ObjectNameCache.End();
        TypeLookupCache.End();
        if (_localizationAdaptersInstalled)
        {
            _localizationAdapterScopeStarted = false;
            try
            {
                LocalizationAdapterRegistry.AbortStartupScope();
            }
            catch (Exception ex)
            {
                ProfilerLog.WriteWarning(
                    "Localization adapter abort cleanup warning: " +
                    ex.GetBaseException().Message);
            }
        }
    }

    internal static void ConfigConstructed(ConfigFile config)
    {
        lock (Lock)
        {
            if (!_scopeActive || _menuThread != 0 || TrackedConfigs.ContainsKey(config))
            {
                return;
            }

            TrackedConfigs.Add(config, new TrackedConfig());
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool BeforeConfigSave(
        ConfigFile config,
        out ConfigSaveState state)
    {
        state = default;
        bool menu;
        lock (Lock)
        {
            if (!_scopeActive || !TrackedConfigs.TryGetValue(config, out TrackedConfig? tracked))
            {
                return true;
            }

            state = new ConfigSaveState(tracked, tracked.Generation);
            menu = _menuThread != 0;
            if (menu && Thread.CurrentThread.ManagedThreadId != _menuThread) return true;
        }

        if (HasForeignPatchOwner(_configSaveMethod, Harmony.Id, out string owners))
        {
            bool logWarning;
            lock (Lock)
            {
                logWarning = !_configCompatibilityBypassed;
                _configCompatibilityBypassed = true;
            }

            if (logWarning)
            {
                ProfilerLog.WriteWarning(
                    "Config write coalescing stopped fail-open because ConfigFile.Save has foreign Harmony ownership: " +
                    owners + ".");
            }

            return true;
        }

        lock (Lock)
        {
            if (_configCompatibilityBypassed)
            {
                return true;
            }
        }

        if (!IsAutomaticConfigSave(menu, out bool direct))
        {
            return true;
        }

        lock (Lock)
        {
            if (!_scopeActive || !TrackedConfigs.TryGetValue(config, out TrackedConfig? tracked) ||
                !ReferenceEquals(state.Owner, tracked))
            {
                return true;
            }

            if (menu && !tracked.HasPendingWrites && !tracked.CaptureFile(config)) return true;
            tracked.HasPendingWrites = true;
            if (direct) ++tracked.DirectSaves;
            tracked.Generation++;
            state = new ConfigSaveState(tracked, tracked.Generation);
            return false;
        }
    }

    internal static void ConfigSaveCompleted(
        ConfigFile config,
        bool originalRan,
        ConfigSaveState state)
    {
        if (!originalRan || !state.Tracked)
        {
            return;
        }

        lock (Lock)
        {
            if (_scopeActive &&
                TrackedConfigs.TryGetValue(config, out TrackedConfig? tracked) &&
                ReferenceEquals(state.Owner, tracked) &&
                tracked.Generation == state.Generation)
            {
                // A successful explicit save already persisted every pending
                // Bind/setting update for this file.
                tracked.HasPendingWrites = false;
            }
        }
    }

    // A second, synchronous window strictly inside the first client menu Awake.
    // Do not keep Chainloader writes pending until a scene happens to load.
    private static void InstallMenuConfigHooks()
    {
        try
        {
            var awake = AccessTools.DeclaredMethod(typeof(FejdStartup), "Awake", Type.EmptyTypes);
            var reload = AccessTools.DeclaredMethod(typeof(ConfigFile), nameof(ConfigFile.Reload), Type.EmptyTypes);
            if (awake == null || reload == null || HasForeignPatchOwner(reload, Harmony.Id, out _)) return;
            Harmony.Patch(reload,
                prefix: new HarmonyMethod(typeof(StartupAcceleration), nameof(BeforeReload)) { priority = int.MaxValue });
            Harmony.Patch(awake,
                prefix: new HarmonyMethod(typeof(StartupAcceleration), nameof(MenuPrefix)) { priority = int.MaxValue },
                finalizer: new HarmonyMethod(typeof(StartupAcceleration), nameof(MenuFinalizer)) { priority = int.MinValue });
            _configReloadMethod = reload;
        }
        catch (Exception ex)
        {
            ProfilerLog.WriteWarning("Menu config batching disabled: " + ex.GetBaseException().Message);
        }
    }

    private static void MenuPrefix(MethodBase __originalMethod, out bool __state)
    {
        __state = false;
        if (!_menuArmed) return;
        _menuArmed = false;
        try
        {
            var save = Harmony.GetPatchInfo(_configSaveMethod);
            if (save?.Prefixes.Any(p => p.owner == Harmony.Id) != true ||
                !save.Postfixes.Any(p => p.owner == Harmony.Id) ||
                Harmony.GetPatchInfo(__originalMethod)?.Finalizers.Any(p => p.owner == Harmony.Id) != true ||
                Harmony.GetPatchInfo(_configReloadMethod)?.Prefixes.Any(p => p.owner == Harmony.Id) != true ||
                HasForeignPatchOwner(_configReloadMethod, Harmony.Id, out _) ||
                HasForeignPatchOwner(_configSaveMethod, Harmony.Id, out _)) return;

            // Restrict the second window to existing plugin-owned files. Ad-hoc
            // configs constructed and reread by other menu callbacks stay immediate.
            __state = BeginMenuWrites(Chainloader.PluginInfos.Values.Select(p => p.Instance?.Config).ToArray());
        }
        catch (Exception ex)
        {
            ProfilerLog.WriteWarning("Menu config batching skipped: " + ex.GetBaseException().Message);
        }
    }

    private static bool BeginMenuWrites(ConfigFile?[] files)
    {
        lock (Lock)
        {
            if (_scopeActive || _configCompatibilityBypassed || LoadTimeProfilerPatcher.IsDedicatedServer ||
                !LoadTimeProfilerPatcher.ConfigWriteCoalescingEnabled) return false;
            foreach (var file in files)
                if (file != null) TrackedConfigs[file] = new TrackedConfig();
            _menuThread = Thread.CurrentThread.ManagedThreadId;
            _scopeActive = true;
            return true;
        }
    }

    private static void BeforeReload(ConfigFile __instance)
    {
        if (_menuThread == 0) return;
        lock (Lock)
        {
            if (!TrackedConfigs.TryGetValue(__instance, out var tracked) || !tracked.HasPendingWrites) return;
            // An external editor may have replaced the file since the last Bind.
            // Let Reload consume the edit instead of flushing stale values over it.
            if (!tracked.Unchanged(__instance))
            {
                tracked.HasPendingWrites = false;
                return;
            }
        }
        // Never hold our lock while calling BepInEx. An explicit Save goes
        // through the original and clears only the generation it persisted.
        __instance.Save();
    }

    private static void MenuFinalizer(bool __state)
    {
        if (__state) EndMenuWrites();
    }

    private static void EndMenuWrites()
    {
        _menuArmed = false;
        ConfigListenerIndex.End();
        if (_menuThread != 0) FlushConfigs();
    }

    private static bool InstallConfigHooks()
    {
        try
        {
            ConstructorInfo? constructor = AccessTools.DeclaredConstructor(
                typeof(ConfigFile),
                new[] { typeof(string), typeof(bool), typeof(BepInPlugin) });
            MethodInfo? save = AccessTools.DeclaredMethod(typeof(ConfigFile), nameof(ConfigFile.Save));
            MethodInfo? constructorPostfix = AccessTools.DeclaredMethod(
                typeof(ConfigCoalescingPatch),
                nameof(ConfigCoalescingPatch.ConstructorPostfix));
            MethodInfo? savePrefix = AccessTools.DeclaredMethod(
                typeof(ConfigCoalescingPatch),
                nameof(ConfigCoalescingPatch.SavePrefix));
            MethodInfo? savePostfix = AccessTools.DeclaredMethod(
                typeof(ConfigCoalescingPatch),
                nameof(ConfigCoalescingPatch.SavePostfix));
            if (constructor == null ||
                save == null ||
                constructorPostfix == null ||
                savePrefix == null ||
                savePostfix == null)
            {
                throw new MissingMethodException("Required ConfigFile constructor/save methods were not found.");
            }

            if (HasForeignPatchOwner(save, Harmony.Id, out string owners))
            {
                ProfilerLog.WriteWarning(
                    "Startup config write coalescing disabled because ConfigFile.Save already has foreign Harmony ownership: " +
                    owners + ".");
                return false;
            }

            _configSaveMethod = save;
            Harmony.Patch(
                constructor,
                postfix: new HarmonyMethod(constructorPostfix) { priority = int.MinValue });
            Harmony.Patch(
                save,
                prefix: new HarmonyMethod(savePrefix) { priority = int.MaxValue },
                postfix: new HarmonyMethod(savePostfix) { priority = int.MaxValue });
            return true;
        }
        catch (Exception ex)
        {
            ProfilerLog.WriteWarning("Startup config write coalescing disabled: " + ex);
            return false;
        }
    }

    private static bool InstallChainloaderSafetyFinalizer()
    {
        try
        {
            MethodInfo? target = AccessTools.DeclaredMethod(typeof(Chainloader), nameof(Chainloader.Start));
            MethodInfo? finalizer = AccessTools.DeclaredMethod(
                typeof(StartupAccelerationBoundaryPatch),
                nameof(StartupAccelerationBoundaryPatch.Finalizer));
            if (target == null || finalizer == null)
            {
                throw new MissingMethodException("Chainloader.Start safety boundary was not found.");
            }

            Harmony.Patch(
                target,
                finalizer: new HarmonyMethod(finalizer) { priority = int.MinValue });
            return true;
        }
        catch (Exception ex)
        {
            ProfilerLog.WriteWarning(
                "Startup acceleration warning: Chainloader exception safety finalizer was not installed: " + ex);
            return false;
        }
    }

    private static void FlushConfigs()
    {
        List<KeyValuePair<ConfigFile, TrackedConfig>> configs;
        bool menu;
        lock (Lock)
        {
            if (!_scopeActive && TrackedConfigs.Count == 0)
            {
                return;
            }

            _scopeActive = false;
            menu = _menuThread != 0;
            _menuThread = 0;
            configs = TrackedConfigs.ToList();
            TrackedConfigs.Clear();
        }

        long combined = 0, direct = 0;
        int writes = 0;
        foreach (KeyValuePair<ConfigFile, TrackedConfig> pair in configs)
        {
            ConfigFile config = pair.Key;
            TrackedConfig tracked = pair.Value;
            combined += tracked.Generation;
            direct += tracked.DirectSaves;
            if (!tracked.HasPendingWrites)
            {
                continue;
            }
            if (menu && !tracked.Unchanged(config))
            {
                ProfilerLog.WriteWarning("Skipped deferred menu write to a changed file: " + config.ConfigFilePath);
                continue;
            }

            long session = WorkTiming.CurrentSession;
            long started = session == 0 ? 0 : Stopwatch.GetTimestamp();
            bool failed = false;
            try
            {
                config.Save();
                writes++;
            }
            catch (Exception ex)
            {
                failed = true;
                ProfilerLog.WriteWarning(
                    "Config coalescing flush warning for " + config.ConfigFilePath + ": " + ex.Message);
            }
            if (session != 0)
                WorkTiming.Record(session, LoadTimeProfilerPatcher.ModGUID, "coalesced config flush",
                    (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency, failed ? "exception" : "returned");
        }
        if (combined > 0)
            LoadTimeProfilerPatcher.LogInfo($"{(menu ? "Menu" : "Startup")} config batching deferred {combined} automatic saves, flushed {writes} files. {direct} recognized by direct caller.");
    }

    private static bool IsSaveFrame(MethodBase method) =>
        method.DeclaringType == typeof(ConfigFile) &&
        method.Name.IndexOf("Save", StringComparison.Ordinal) >= 0 ||
        method.Name.IndexOf("ConfigFile::Save", StringComparison.Ordinal) >= 0;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAutomaticConfigSave(bool menu, out bool direct)
    {
        // Unity Mono can read individual frames. Verify the Save wrapper above
        // BeforeConfigSave and SavePrefix before trusting its immediate caller.
        // A setter in the menu still needs the full path back to Bind.
        direct = new StackFrame(3, false).GetMethod() is { } save && IsSaveFrame(save) &&
                 new StackFrame(4, false).GetMethod() is { } caller &&
                 (caller.DeclaringType == typeof(ConfigFile) && caller.Name == nameof(ConfigFile.Bind) ||
                  !menu && ConfigListenerIndex.IsDispatcher(caller));
        if (direct) return true;

        var trace = new StackTrace(skipFrames: 2, fNeedFileInfo: false);
        bool foundSaveFrame = false;
        bool inChange = false;
        for (int i = 0; i < trace.FrameCount; ++i)
        {
            MethodBase? method = trace.GetFrame(i)?.GetMethod();
            if (method == null)
            {
                continue;
            }

            if (!foundSaveFrame)
            {
                foundSaveFrame = IsSaveFrame(method);
                continue;
            }

            Type? declaringType = method.DeclaringType;
            string? declaringNamespace = declaringType?.Namespace;
            if (declaringType == typeof(ConfigCoalescingPatch) ||
                declaringType == typeof(StartupAcceleration) ||
                declaringNamespace == "HarmonyLib" ||
                declaringNamespace?.StartsWith("System.Reflection", StringComparison.Ordinal) == true)
            {
                continue;
            }

            // A transpiled ConfigFile dispatcher appears as a MonoMod dynamic
            // method on Unity Mono. It still has to reach Bind for a menu save.
            if (ConfigListenerIndex.IsDispatcher(method))
            {
                if (!menu) return true;
                inChange = true;
                continue;
            }
            if (declaringType == typeof(ConfigFile))
            {
                if (method.Name != "OnSettingChanged")
                    return method.Name.IndexOf("Bind", StringComparison.Ordinal) >= 0;
                if (!menu) return true;
                inChange = true;
                continue;
            }

            // Constructing or hydrating an entry in Bind can itself trigger
            // OnSettingChanged. A direct setter or a user callback is a barrier.
            if (inChange && (declaringType == typeof(ConfigEntryBase) ||
                declaringType?.IsGenericType == true && declaringType.GetGenericTypeDefinition() == typeof(ConfigEntry<>)))
                continue;
            return false;
        }

        return false;
    }

    private static bool HasForeignPatchOwner(
        MethodBase? method,
        string allowedOwner,
        out string owners)
    {
        owners = string.Empty;
        if (method == null)
        {
            owners = "target unavailable";
            return true;
        }

        try
        {
            if (!PatchOwners.HasForeign(method, allowedOwner)) return false;
            Patches? patches = Harmony.GetPatchInfo(method);
            if (patches == null)
            {
                return false;
            }

            string[] foreignOwners = patches.Owners
                .Where(owner => !string.Equals(owner, allowedOwner, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(owner => owner, StringComparer.Ordinal)
                .ToArray();
            if (foreignOwners.Length == 0)
            {
                return false;
            }

            owners = string.Join(", ", foreignOwners);
            return true;
        }
        catch (Exception ex)
        {
            owners = "inspection failed (" + ex.GetType().Name + ")";
            return true;
        }
    }

    private sealed class TrackedConfig
    {
        internal bool HasPendingWrites { get; set; }
        internal long DirectSaves;
        internal long Generation { get; set; }
        private (long Size, DateTime Time) _file;

        // Only two metadata reads per dirty menu file, never one per binding.
        private static (long, DateTime)? Revision(ConfigFile config)
        {
            try
            {
                var file = new FileInfo(config.ConfigFilePath);
                return (file.Exists ? file.Length : -1, file.LastWriteTimeUtc);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        internal bool CaptureFile(ConfigFile config)
        {
            if (Revision(config) is not { } file) return false;
            _file = file;
            return true;
        }

        internal bool Unchanged(ConfigFile config) => Revision(config) == _file;
    }

    internal readonly struct ConfigSaveState
    {
        internal ConfigSaveState(object owner, long generation)
        {
            Owner = owner;
            Generation = generation;
            Tracked = true;
        }

        internal object? Owner { get; }
        internal long Generation { get; }
        internal bool Tracked { get; }
    }
}

internal static class ConfigCoalescingPatch
{
    internal static void ConstructorPostfix(ConfigFile __instance)
    {
        StartupAcceleration.ConfigConstructed(__instance);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool SavePrefix(
        ConfigFile __instance,
        out StartupAcceleration.ConfigSaveState __state)
    {
        return StartupAcceleration.BeforeConfigSave(__instance, out __state);
    }

    internal static void SavePostfix(
        ConfigFile __instance,
        bool __runOriginal,
        StartupAcceleration.ConfigSaveState __state)
    {
        StartupAcceleration.ConfigSaveCompleted(__instance, __runOriginal, __state);
    }
}

internal static class StartupAccelerationBoundaryPatch
{
    internal static Exception? Finalizer(Exception? __exception)
    {
        try
        {
            StartupAcceleration.EndChainloader();
        }
        catch (Exception ex)
        {
            ProfilerLog.WriteLine("Startup acceleration cleanup warning: " + ex);
        }

        if (__exception != null)
        {
            RuntimeEntrypoint.HandleChainloaderFailure(__exception);
        }

        return __exception;
    }
}

internal sealed class ReferenceComparer<T> : IEqualityComparer<T>
    where T : class
{
    internal static readonly ReferenceComparer<T> Instance = new();

    public bool Equals(T? x, T? y)
    {
        return ReferenceEquals(x, y);
    }

    public int GetHashCode(T obj)
    {
        return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }
}
