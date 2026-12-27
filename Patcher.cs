using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using BepInEx;
using BepInEx.Logging;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace LoadTimeProfiler;

public static class LoadTimeProfilerPatcher
{
    internal const string ModName = "LoadTimeProfiler";
    internal const string ModVersion = "1.3.10";
    internal const string Author = "sighsorry";
    internal const string ModGUID = Author + ".LoadTimeProfiler";
    internal const string ConfigFileName = ModGUID + ".cfg";
    private static int _bootstrapped;
    private static bool _initialized;
    private static ModConfiguration? _configuration;

    public static IEnumerable<string> TargetDLLs { get; } = new[] { "UnityEngine.CoreModule.dll" };
    internal static ModConfiguration? Configuration => Volatile.Read(ref _configuration);
    internal static ManualLogSource? Log { get; private set; }
    internal static bool ProfilingEnabled { get; private set; } = true;
#if DEBUG
    internal static bool DetailedProfilingEnabled =>
        ProfilingEnabled && (_vtmProfiling ?? Configuration?.StartupSettings.Profiling) == ProfilingMode.Detailed;
#else
    internal static bool DetailedProfilingEnabled => ProfilingEnabled && Configuration?.StartupSettings.DetailedProfilingEnabled == true;
#endif
    internal static bool LocalizationCacheEnabled { get; private set; } = true;
    internal static bool ConfigWriteCoalescingEnabled { get; private set; } = true;
    internal static bool ConfigAutoReloadEnabled { get; private set; }
    internal static float ConnectionTimeoutSeconds { get; private set; } = 120f;
    internal static bool TimeoutProtectionEnabled => ConnectionTimeoutSeconds > 0f;
    internal static bool IsDedicatedServer { get; private set; }
    private static ExperimentalOptimizations _experiments;
    internal static bool HarmonyBatchingEnabled => (_experiments & ExperimentalOptimizations.HarmonyBatching) != 0;
    internal static bool ObjectNameCacheEnabled => (_experiments & ExperimentalOptimizations.ObjectNames) != 0;
    internal static bool LocalSpawnAccelerationEnabled => !IsDedicatedServer && (_experiments & ExperimentalOptimizations.LocalSpawn) != 0;
    internal static bool LocalTerrainAccelerationEnabled => !IsDedicatedServer && (_experiments & ExperimentalOptimizations.LocalTerrain) != 0;

#if DEBUG
    private static ProfilingMode? _vtmProfiling;
    internal static bool VtmProfile => _vtmProfiling.HasValue && ProfilingEnabled;
    internal static bool VtmFast { get; private set; }
    internal static bool AccelerationAllowed => !_vtmProfiling.HasValue || VtmFast;
    internal static string? VtmTerrainCacheRoot { get; private set; }

    // The stock offline host bypasses FejdStartup.LoadMainScene. It calls this
    // once on the main thread just before FastLoadScene, on either role.
    public static void BeginVtmWorld()
    {
        if ((!VtmProfile && !VtmFast) || IsDedicatedServer) return;
        if (!RuntimeEntrypoint.ChainloaderCompleted)
            throw new InvalidOperationException("VTM requested world entry before Chainloader completed.");
        if (VtmProfile && TimelineProfiler.IsActive(ProfileSession.Startup))
        {
            TimelineProfiler.CompleteStartup("VTM world requested");
            if (VtmFast) StartupAcceleration.EndStartupScope();
        }
        if (VtmFast) LifecyclePatches.BeginWorldLoading();
        if (VtmProfile && TimelineProfiler.BeginConnection("VTM.FastLoadScene", false))
            DeepLobbyAttributionProfiler.PrepareForActiveSession();
    }

    // Full observations finish independently of the loading total. The host copies
    // this log as soon as we signal readiness, so include both in that boundary.
    public static bool VtmReportReady() => VtmProfile && ProfilerLog.VtmCompleted &&
        (!DetailedProfilingEnabled || Observation.CurrentSession == 0);
    public static string VtmReportPath() => VtmReportReady() ? ProfilerLog.FilePath : string.Empty;

    // Both the launcher and its isolated role/save paths have to agree. A
    // stray shell environment variable must never opt a Steam process in.
    private static bool IsVtmRun(string rootPath, string[] args, bool server)
    {
        var root = new DirectoryInfo(rootPath);
        string role = server ? "Server" : "Client";
        int marker = Array.IndexOf(args, "-vtm");
        int save = Array.IndexOf(args, "-savedir");
        if (root.Name != role || root.Parent?.Name != "runtime" || root.Parent.Parent?.Name != "GameTest" ||
            marker < 0 || marker + 1 >= args.Length || save < 0 || save + 1 >= args.Length ||
            marker != Array.LastIndexOf(args, "-vtm") || save != Array.LastIndexOf(args, "-savedir"))
            return false;
        var id = args[marker + 1];
        if (id.Length == 0 || id.Length > 80 || id.Any(c => !char.IsLetterOrDigit(c) && c != '-' && c != '_'))
            return false;
        string expected = Path.Combine(root.Parent.Parent.FullName, "saves", id, role);
        return string.Equals(expected, args[save + 1], StringComparison.OrdinalIgnoreCase);
    }

    private static string? TerrainRoot(string rootPath, string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var gameTest = new DirectoryInfo(rootPath).Parent!.Parent!;
        var expected = Path.Combine(gameTest.FullName, "load-cache", "Client");
        if (!string.Equals(expected, path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("VTM terrain cache must be in this project's GameTest/load-cache/Client.");
        return expected;
    }

    private static void ConfigureVtm(string mode, string? acceleration, string? profile, string rootPath, string? terrain)
    {
        // Older launchers only pass the aggregate mode.
        acceleration ??= mode == "Fast" ? "Fast" : "Off";
        profile ??= mode == "Profile" ? "Standard" : "Off";
        if (acceleration is not ("Fast" or "Off"))
            throw new InvalidDataException("VTM_LOADING_ACCELERATION must be Fast or Off.");
        _vtmProfiling = profile switch
        {
            "Off" => ProfilingMode.Off,
            "Standard" => ProfilingMode.Standard,
            "Full" => ProfilingMode.Detailed,
            _ => throw new InvalidDataException("VTM_LOADING_PROFILE must be Off, Standard or Full.")
        };
        VtmFast = acceleration == "Fast";
        ProfilingEnabled = _vtmProfiling != ProfilingMode.Off;
        LocalizationCacheEnabled = false;
        ConfigWriteCoalescingEnabled = false;
        ConfigAutoReloadEnabled = false;
        ConnectionTimeoutSeconds = 0f;
        VtmTerrainCacheRoot = VtmFast && !IsDedicatedServer ? TerrainRoot(rootPath, terrain) : null;
        _experiments = VtmFast ? ExperimentalOptimizations.ObjectNames : ExperimentalOptimizations.None;
        if (VtmTerrainCacheRoot != null) _experiments |= ExperimentalOptimizations.LocalTerrain;
        LogInfo($"VTM mode={mode} profiling={profile} optimizations={_experiments} acceleration={acceleration}.");
    }

#endif
    // BepInEx calls this before Cecil processing. Do not resolve Unity/game types here.
    public static void Initialize()
    {
        if (Interlocked.Exchange(ref _bootstrapped, 1) != 0) return;
        string processName = Paths.ProcessName ?? string.Empty;
        IsDedicatedServer = processName.IndexOf("valheim_server", StringComparison.OrdinalIgnoreCase) >= 0;
        AttachBepInExLogger();
#if DEBUG
        string? mode = Environment.GetEnvironmentVariable("VTM_LOAD_MODE");
        if (mode is "Profile" or "Fast" && IsVtmRun(Paths.GameRootPath, Environment.GetCommandLineArgs(), IsDedicatedServer))
        {
            ConfigureVtm(mode, Environment.GetEnvironmentVariable("VTM_LOADING_ACCELERATION"),
                Environment.GetEnvironmentVariable("VTM_LOADING_PROFILE"), Paths.GameRootPath,
                Environment.GetEnvironmentVariable("VTM_TERRAIN_CACHE_ROOT"));
            // No cfg creation, backup, filtering, file watchers or ConfigManager registration.
            return;
        }
#endif
        try
        {
            ModConfiguration configuration = new(
                Path.Combine(Paths.ConfigPath, ConfigFileName), LogWarning, LogInfo);
            Volatile.Write(ref _configuration, configuration);
            ModSettings startup = configuration.StartupSettings;
            ProfilingEnabled = startup.ProfilingEnabled;
            _experiments = startup.ExperimentalOptimizations;
            ConfigAutoReloadEnabled = startup.ConfigAutoReloadEnabled;
            ConnectionTimeoutSeconds = startup.TimeoutProtectionSeconds;
        }
        catch (Exception ex)
        {
            // Default startup features remain available if logging/configuration setup fails.
            LogError("Could not initialize configuration; startup defaults retained and logging filter disabled: " + ex);
        }

        if (Configuration is ModConfiguration config)
        {
            // Chainloader.Initialize opens the new disk log before BeforeChainloaderStart runs.
            if (config.StartupSettings.LogOutputBackupEnabled)
            {
                try { ProfilerLog.BackupLogOutput(); }
                catch (Exception ex) { LogWarning("Could not back up LogOutput.log: " + ex.Message); }
            }
            try { LogFiltering.Install(config); }
            catch (Exception ex)
            {
                LogFiltering.Dispose();
                LogError("Could not install logging filters; other features remain active: " + ex);
            }
        }
        if (ConfigAutoReloadEnabled)
        {
            try { ConfigAutoReload.Install(); }
            catch (Exception ex) { LogWarning("Config auto reload initialization failed: " + ex.Message); }
        }
        AppDomain.CurrentDomain.ProcessExit += Shutdown;
        AppDomain.CurrentDomain.DomainUnload += Shutdown;
    }

    public static void Patch(AssemblyDefinition assembly)
    {
#if DEBUG
        if (!ProfilingEnabled && !AccelerationAllowed) return;
#endif
        TimelineProfiler.CapturePatcherStart();
        try { InjectRuntimeEntrypoint(assembly); }
        catch (Exception ex) { LogError("Could not inject runtime entrypoint: " + ex); }
    }

    public static void Finish()
    {
        if (Configuration?.StartupSettings.LogFilteringEnabled == true) LogFiltering.CheckForConflicts();
    }

    // Patcher discovery is complete here. Change the effective settings only, never the user's preferences.
    internal static void CheckStartupAccelerator()
    {
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!string.Equals(assembly.GetName().Name, "StartupAccelerator", StringComparison.OrdinalIgnoreCase) ||
                assembly.GetType("StartupAccelerator.StartupAccelerator", false) == null) continue;
            LocalizationCacheEnabled = false;
            ConfigWriteCoalescingEnabled = false;
            _experiments &= ~ExperimentalOptimizations.HarmonyBatching;
            LogInfo("StartupAccelerator detected. Skipping localization caching, config write coalescing and Harmony batching.");
            return;
        }
    }

    internal static void YieldLocalizationCache()
    {
        LocalizationCacheEnabled = false;
        LogInfo("LocalizationCache detected. Disabling LoadTimeProfiler localization caching.");
        StartupAcceleration.StopLocalization();
    }

    internal static void YieldTimeoutProtection()
    {
        ConnectionTimeoutSeconds = 0f;
        LogInfo("TimeoutLimit detected. Disabling LoadTimeProfiler connection and send queue timeout protection.");
        ConnectionStability.StopVanillaTimeout();
    }

    private static void InjectRuntimeEntrypoint(AssemblyDefinition assembly)
    {
        TypeDefinition gameObject = assembly.MainModule.Types.First(type =>
            type.Namespace == "UnityEngine" && type.Name == "GameObject");
        MethodDefinition staticConstructor = gameObject.Methods.First(method => method.IsConstructor && method.IsStatic);
        Instruction chainloaderStart = staticConstructor.Body.Instructions.First(instruction =>
            instruction.OpCode == OpCodes.Call &&
            instruction.Operand is MethodReference reference &&
            reference.DeclaringType.FullName == "BepInEx.Bootstrap.Chainloader" &&
            reference.Name == "Start");

        MethodInfo beforeMethod = typeof(RuntimeEntrypoint).GetMethod(
            nameof(RuntimeEntrypoint.BeforeChainloaderStart),
            BindingFlags.Public | BindingFlags.Static)!;
        MethodInfo afterMethod = typeof(RuntimeEntrypoint).GetMethod(
            nameof(RuntimeEntrypoint.AfterChainloaderStart),
            BindingFlags.Public | BindingFlags.Static)!;
        ILProcessor processor = staticConstructor.Body.GetILProcessor();
        processor.InsertBefore(
            chainloaderStart,
            processor.Create(OpCodes.Call, assembly.MainModule.ImportReference(beforeMethod)));
        processor.InsertAfter(
            chainloaderStart,
            processor.Create(OpCodes.Call, assembly.MainModule.ImportReference(afterMethod)));
    }

    internal static void InitializeProfiler()
    {
        Initialize();
        if (_initialized) return;
        _initialized = true;
        if (ProfilingEnabled)
        {
            ProfilerLog.Initialize();
            TimelineProfiler.BeginStartup(IsDedicatedServer);
            LogInfo("Writing " + (IsDedicatedServer ? "dedicated server startup" : "startup and connection") +
                    " profiles to " + ProfilerLog.FilePath + ".");
        }
        else
        {
            LogInfo("Profiling is disabled; independently enabled acceleration, timeout and logging features remain active.");
        }
    }

    internal static void AttachBepInExLogger()
    {
        if (Log != null) return;
        try { Log = Logger.CreateLogSource(ModName); }
        catch (Exception ex) { WriteConsole("Could not create log source: " + ex.Message); }
    }

    internal static void LogInfo(string message) => WriteLog(LogLevel.Info, message);
    internal static void LogWarning(string message) => WriteLog(LogLevel.Warning, message);
    internal static void LogError(string message) => WriteLog(LogLevel.Error, message);

    private static void WriteLog(LogLevel level, string message)
    {
        try
        {
            if (Log != null) Log.Log(level, message);
            else WriteConsole(message);
        }
        catch { WriteConsole(message); } // An unrelated listener must not abort startup or cfg reload.
    }

    private static void WriteConsole(string message)
    {
        try { System.Console.Error.WriteLine("[" + ModName + "] " + message); }
        catch { }
    }

    private static void Shutdown(object? sender, EventArgs args)
    {
        if (DetailedProfilingEnabled) Observation.Shutdown();
        ConfigAutoReload.Dispose();
        ConfigManagerIntegration.Dispose();
        LogFiltering.Disable();
        Interlocked.Exchange(ref _configuration, null)?.Dispose();
    }
}
