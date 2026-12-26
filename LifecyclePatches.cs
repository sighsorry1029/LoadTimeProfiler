using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace LoadTimeProfiler;

internal static class LifecyclePatches
{
    private static readonly List<LifecycleTarget> Targets = BuildTargets();
    private static readonly Dictionary<MethodBase, LifecycleTarget> TargetsByMethod = BuildTargetLookup();

    internal static IEnumerable<MethodBase> GetTargets()
    {
        foreach (LifecycleTarget target in Targets)
        {
            if (!target.DedicatedStartupCompletion || LoadTimeProfilerPatcher.IsDedicatedServer)
            {
                yield return target.Method;
            }
        }
    }

    internal static bool IsStartupCompletionTarget(
        MethodBase method)
    {
        if (!TargetsByMethod.TryGetValue(
                method,
                out LifecycleTarget target))
        {
            return false;
        }

        return LoadTimeProfilerPatcher.IsDedicatedServer
            ? target.DedicatedStartupCompletion
            : target.CompletesStartup;
    }

    private static bool UsesNames(string label) => label is "FejdStartup.SetupObjectDB" or
        "ObjectDB.Awake" or "ObjectDB.UpdateRegisters" or "ZNetScene.Awake" or "Game.SpawnPlayer";

    private static bool UsesTerrain(string label) => label is "WorldGenerator.Initialize" or "ZNet.Start";

    internal static bool IsLoadingBoundary(MethodBase method) =>
        LoadTimeProfilerPatcher.LoadingHooksEnabled && TargetsByMethod.TryGetValue(method, out LifecycleTarget target) &&
        (LoadTimeProfilerPatcher.ObjectNameCacheEnabled && UsesNames(target.Label) ||
         LoadTimeProfilerPatcher.LocalTerrainAccelerationEnabled && UsesTerrain(target.Label) ||
         !LoadTimeProfilerPatcher.IsDedicatedServer && (target.BeginsConnection || target.CompletesConnection ||
          target.AbortsConnection || target.ObservesConnectionLogout || target.Label == "FejdStartup.Awake"));

    private static void EndWorldLoading(bool spawned = false)
    {
        TypeLookupCache.FinishWorld(spawned);
        ObjectNameCache.End(worldOnly: true);
        if (LoadTimeProfilerPatcher.LocalSpawnAccelerationEnabled) LocalSpawn.End();
    }

    internal static void Enter(
        MethodBase method,
        object[] arguments)
    {
        if (!TargetsByMethod.TryGetValue(method, out LifecycleTarget target))
        {
            return;
        }

        bool dedicatedServer = LoadTimeProfilerPatcher.IsDedicatedServer;
        if (!dedicatedServer && LoadTimeProfilerPatcher.LoadingHooksEnabled)
        {
            if (LoadTimeProfilerPatcher.LocalTerrainAccelerationEnabled)
            {
                if (target.Label == "WorldGenerator.Initialize" && arguments.Length == 1 && arguments[0] is World world)
                    LocalTerrain.BeginLakes(world);
                else if (target.Label == "ZNet.Start") LocalTerrain.BeginMap();
            }
            if (target.BeginsConnection)
            {
                if (LoadTimeProfilerPatcher.TypeLookupCacheEnabled) TypeLookupCache.Begin(world: true);
                if (LoadTimeProfilerPatcher.ObjectNameCacheEnabled) ObjectNameCache.Begin(world: true);
                if (LoadTimeProfilerPatcher.LocalSpawnAccelerationEnabled) LocalSpawn.Begin();
            }
            if (target.ObservesConnectionLogout || target.Label == "FejdStartup.Awake")
                EndWorldLoading();
        }
        if (LoadTimeProfilerPatcher.ObjectNameCacheEnabled && UsesNames(target.Label)) ObjectNameCache.Enter();
        if (!LoadTimeProfilerPatcher.ProfilingEnabled) return;
        // Automation can enter LoadMainScene directly. Never reset a running
        // normal transition or install its instrumentation twice.
        bool started = !dedicatedServer && target.BeginsConnection &&
                       TimelineProfiler.BeginConnection(target.Label, target.RestartsConnection);

        if (!dedicatedServer && target.ObservesConnectionLogout)
        {
            // Preserve the failure-decision timeline, but stop profiling game work on logout.
            LoadingWorkProfiler.For(ProfileSession.Connection)?.Detach();
            if (LoadTimeProfilerPatcher.DetailedProfilingEnabled) Observation.CancelConnection("logout");
            ObserveConnectionLogout();
        }
        if (!dedicatedServer && target.Label == "FejdStartup.Awake")
            LoadingWorkProfiler.For(ProfileSession.Connection)?.Detach();

        if (!dedicatedServer && target.MarksFailureDecisionFallback)
        {
            ObserveConnectionErrorDisplay(arguments);
        }

        if (target.StartupMilestone ||
            dedicatedServer && (target.ConnectionMilestone || target.DedicatedStartupCompletion))
        {
            TimelineProfiler.MarkStartup(target.Label);
        }

        if (!dedicatedServer && target.ConnectionMilestone)
        {
            TimelineProfiler.MarkConnection(target.Label);
        }

        if (LoadTimeProfilerPatcher.DetailedProfilingEnabled)
        {
            if (target.Label == "ZNet.ClientConnect")
                LoadingWorkProfiler.For(ProfileSession.Connection)?.BeginClientSync();
            LoadingWorkProfiler.ActiveConnection?.Mark(target.Label);
        }

        if (started)
        {
            DeepLobbyAttributionProfiler.PrepareForActiveSession(method);
        }

        if (target.Label == "ZoneSystem.Start")
            LoadingWorkProfiler.BeginUpdates();
        if (LoadTimeProfilerPatcher.DetailedProfilingEnabled)
            LifecyclePhaseProfiler.BeginTarget(method, target.Label);
        DeepLobbyAttributionProfiler.BeginTarget(method);
    }

    internal static void Exit(
        MethodBase method,
        Exception? exception)
    {
        if (!TargetsByMethod.TryGetValue(
                method,
                out LifecycleTarget target))
        {
            return;
        }

        bool dedicatedServer = LoadTimeProfilerPatcher.IsDedicatedServer;
        bool completesStartup =
            !dedicatedServer && target.CompletesStartup ||
            dedicatedServer && target.DedicatedStartupCompletion;
        if (LoadTimeProfilerPatcher.LocalTerrainAccelerationEnabled && UsesTerrain(target.Label)) LocalTerrain.End();
        if (LoadTimeProfilerPatcher.ObjectNameCacheEnabled && UsesNames(target.Label)) ObjectNameCache.Exit();
        if (!dedicatedServer && (target.CompletesConnection || target.AbortsConnection ||
                                 (target.BeginsConnection || target.ConnectionMilestone) && exception != null))
            EndWorldLoading(spawned: target.CompletesConnection && exception == null);
        if (!LoadTimeProfilerPatcher.ProfilingEnabled)
        {
            if (completesStartup)
            {
                StartupAcceleration.EndStartupScope();
            }

            return;
        }

        DeepLobbyAttributionProfiler.EndTarget(method);
        if (LoadTimeProfilerPatcher.DetailedProfilingEnabled)
        {
            LifecyclePhaseProfiler.EndTarget(method);
            if (target.Label == "ZNet.RPC_PeerInfo")
                LoadingWorkProfiler.ActiveConnection?.Mark("ZNet.RPC_PeerInfo returned");
        }

        if (completesStartup)
        {
            try
            {
                if (exception == null)
                {
                    TimelineProfiler.CompleteStartup(target.Label + " complete");
                }
                else
                {
                    TimelineProfiler.AbortStartup(target.Label + " failed: " + exception.GetType().Name);
                }
            }
            finally
            {
                StartupAcceleration.EndStartupScope();
            }
        }

        if (!dedicatedServer && target.BeginsConnection && exception != null)
        {
            TimelineProfiler.AbortConnection(target.Label + " failed: " + exception.GetType().Name);
        }

        if (!dedicatedServer && target.CompletesConnection)
        {
            if (exception == null)
            {
                TimelineProfiler.CompleteConnection(
                    target.Label + " returned");
            }
            else
            {
                TimelineProfiler.AbortConnection(target.Label + " failed: " + exception.GetType().Name);
            }
        }

        if (!dedicatedServer && target.AbortsConnection)
        {
            TimelineProfiler.CancelConnection(
                target.Label + " status=" + GetConnectionStatus());
        }
    }

    private static List<LifecycleTarget> BuildTargets()
    {
        List<LifecycleTarget> targets = new();

        // Unity messages and private game hooks are resolved against original assemblies.
        // nameof cannot access those private members through an unmodified reference DLL.
        Add(targets, typeof(FejdStartup), "Awake", "FejdStartup.Awake", startup: true);
        Add(targets, typeof(FejdStartup), "SetupGui", "FejdStartup.SetupGui", startup: true);
        Add(targets, typeof(FejdStartup), "SetupObjectDB", "FejdStartup.SetupObjectDB", startup: true);
        Add(targets, typeof(FejdStartup), "Start", "FejdStartup.Start", startup: true, completesStartup: true);

        Add(
            targets,
            typeof(FejdStartup),
            "TransitionToMainScene",
            "FejdStartup.TransitionToMainScene",
            connection: true,
            beginsConnection: true,
            restartsConnection: true);
        Add(targets, typeof(FejdStartup), "LoadMainScene", "FejdStartup.LoadMainScene", connection: true, beginsConnection: true);
        Add(
            targets,
            typeof(FejdStartup),
            "ShowConnectError",
            "FejdStartup.ShowConnectError",
            connection: true,
            marksFailureDecisionFallback: true,
            abortsConnection: true);

        Add(targets, typeof(Game), "Awake", "Game.Awake", connection: true);
        Add(targets, typeof(ZoneSystem), "Awake", "ZoneSystem.Awake", connection: true);
        Add(targets, typeof(ZNet), "Awake", "ZNet.Awake", connection: true);
        Add(targets, typeof(ZNetScene), "Awake", "ZNetScene.Awake", connection: true);
        Add(targets, typeof(ObjectDB), "Awake", "ObjectDB.Awake", connection: true);
        // These two boundaries are also used by accelerators when profiling is off.
        bool detailed = LoadTimeProfilerPatcher.DetailedProfilingEnabled;
        if (detailed || LoadTimeProfilerPatcher.ObjectNameCacheEnabled)
            Add(targets, typeof(ObjectDB), "UpdateRegisters", "ObjectDB.UpdateRegisters", signature: Type.EmptyTypes);
        Add(targets, typeof(Game), "Start", "Game.Start", connection: true);
        Add(targets, typeof(ZoneSystem), "Start", "ZoneSystem.Start", connection: true);
        Add(targets, typeof(DungeonDB), "Start", "DungeonDB.Start", connection: true);
        Add(targets, typeof(ZNet), "Start", "ZNet.Start", connection: true);
        Add(
            targets,
            typeof(ZNet),
            "OnGenerationFinished",
            "ZNet.OnGenerationFinished",
            dedicatedStartupCompletion: true);
        Add(targets, typeof(ZNet), "ClientConnect", "ZNet.ClientConnect", connection: true);
        Add(targets, typeof(ZNet), "OnNewConnection", "ZNet.OnNewConnection", connection: true);
        Add(targets, typeof(ZNet), "RPC_PeerInfo", "ZNet.RPC_PeerInfo", connection: true);
        Add(
            targets,
            typeof(Game),
            nameof(Game.Logout),
            "Game.Logout",
            connection: true,
            observesConnectionLogout: true);
        Add(targets, typeof(Game), nameof(Game.RequestRespawn), "Game.RequestRespawn", connection: true);
        Add(targets, typeof(Game), "SpawnPlayer", "Game.SpawnPlayer", connection: true, completesConnection: true);

        // Include these in lifecycle timing without subdividing the existing Stages.
        if (detailed)
        {
            Add(targets, typeof(ZNet), "RPC_ClientHandshake", "ZNet.RPC_ClientHandshake",
                signature: new[] { typeof(ZRpc), typeof(bool), typeof(string) });
            Add(targets, typeof(ZNet), "SendPeerInfo", "ZNet.SendPeerInfo",
                signature: new[] { typeof(ZRpc), typeof(string) });
        }
        if (detailed || LoadTimeProfilerPatcher.LocalTerrainAccelerationEnabled)
            Add(targets, typeof(WorldGenerator), "Initialize", "WorldGenerator.Initialize", signature: new[] { typeof(World) });
        if (detailed)
        {
            Add(targets, typeof(Minimap), "GenerateWorldMap", "Minimap.GenerateWorldMap", signature: Type.EmptyTypes);
            Add(targets, typeof(Minimap), "LoadMapData", "Minimap.LoadMapData", signature: Type.EmptyTypes);
            Add(targets, typeof(Minimap), "TryLoadMinimapTextureData", "Minimap.TryLoadMinimapTextureData",
                signature: new[] { typeof(int) });
        }

        return targets;
    }

    private static Dictionary<MethodBase, LifecycleTarget> BuildTargetLookup()
    {
        Dictionary<MethodBase, LifecycleTarget> lookup = new();
        foreach (LifecycleTarget target in Targets)
        {
            lookup[target.Method] = target;
        }

        return lookup;
    }

    private static void Add(
        List<LifecycleTarget> targets,
        Type type,
        string methodName,
        string label,
        bool startup = false,
        bool connection = false,
        bool beginsConnection = false,
        bool restartsConnection = false,
        bool completesStartup = false,
        bool dedicatedStartupCompletion = false,
        bool completesConnection = false,
        bool observesConnectionLogout = false,
        bool marksFailureDecisionFallback = false,
        bool abortsConnection = false,
        Type[]? signature = null)
    {
        MethodBase? method = AccessTools.Method(type, methodName, signature);
        if (method == null)
        {
            ProfilerLog.WriteLine("Target warning: could not find " + type.FullName + "." + methodName + ".");
            return;
        }

        targets.Add(new LifecycleTarget(
            method,
            label,
            startup,
            connection,
            beginsConnection,
            restartsConnection,
            completesStartup,
            dedicatedStartupCompletion,
            completesConnection,
            observesConnectionLogout,
            marksFailureDecisionFallback,
            abortsConnection));
    }

    private static void ObserveConnectionLogout()
    {
        if (!TimelineProfiler.IsActive(ProfileSession.Connection))
        {
            return;
        }

        // ServerSync and AzuAntiCheat set ErrorVersion immediately after
        // Game.Logout returns, so this hook records a candidate but never
        // closes the session from the still-benign prefix state.
        try
        {
            if (ZNet.m_loadError)
            {
                const string observation = "Game.Logout WorldLoadError";
                TimelineProfiler.MarkConnectionLogoutCandidate(observation);
                TimelineProfiler.ConfirmConnectionFailureDecision(observation);
                return;
            }

            ZNet.ConnectionStatus status = ZNet.GetConnectionStatus();
            string statusObservation = "Game.Logout status=" + status;
            TimelineProfiler.MarkConnectionLogoutCandidate(statusObservation);
            if (IsTerminalConnectionStatus(status))
            {
                TimelineProfiler.ConfirmConnectionFailureDecision(
                    statusObservation);
            }
        }
        catch (Exception ex)
        {
            TimelineProfiler.MarkConnectionLogoutCandidate(
                "Game.Logout status check failed: " + ex.GetType().Name);
        }
    }

    private static void ObserveConnectionErrorDisplay(object[] arguments)
    {
        if (!TimelineProfiler.IsActive(ProfileSession.Connection))
        {
            return;
        }

        ZNet.ConnectionStatus? suppliedStatus =
            arguments.Length > 0 &&
            arguments[0] is ZNet.ConnectionStatus statusArgument
                ? statusArgument
                : null;
        try
        {
            // FejdStartup.Start calls ShowConnectError(None) on every lobby
            // entry. Only a terminal supplied/current state confirms failure.
            if (ZNet.m_loadError)
            {
                TimelineProfiler.ConfirmConnectionFailureDecision(
                    "FejdStartup.ShowConnectError status=WorldLoadError");
                return;
            }

            if (suppliedStatus.HasValue &&
                IsTerminalConnectionStatus(suppliedStatus.Value))
            {
                TimelineProfiler.ConfirmConnectionFailureDecision(
                    "FejdStartup.ShowConnectError status=" +
                    suppliedStatus.Value);
                return;
            }

            ZNet.ConnectionStatus currentStatus = ZNet.GetConnectionStatus();
            if (IsTerminalConnectionStatus(currentStatus))
            {
                TimelineProfiler.ConfirmConnectionFailureDecision(
                    "FejdStartup.ShowConnectError status=" +
                    currentStatus);
            }
        }
        catch (Exception ex)
        {
            if (suppliedStatus.HasValue &&
                IsTerminalConnectionStatus(suppliedStatus.Value))
            {
                TimelineProfiler.ConfirmConnectionFailureDecision(
                    "FejdStartup.ShowConnectError status=" +
                    suppliedStatus.Value +
                    " (state check failed: " +
                    ex.GetType().Name +
                    ")");
            }
        }
    }

    private static bool IsTerminalConnectionStatus(
        ZNet.ConnectionStatus status)
    {
        return status != ZNet.ConnectionStatus.None &&
               status != ZNet.ConnectionStatus.Connecting &&
               status != ZNet.ConnectionStatus.Connected;
    }

    private static string GetConnectionStatus()
    {
        try
        {
            return ZNet.m_loadError
                ? "WorldLoadError"
                : ZNet.GetConnectionStatus().ToString();
        }
        catch
        {
            return "unknown";
        }
    }

    private sealed class LifecycleTarget
    {
        internal LifecycleTarget(
            MethodBase method,
            string label,
            bool startupMilestone,
            bool connectionMilestone,
            bool beginsConnection,
            bool restartsConnection,
            bool completesStartup,
            bool dedicatedStartupCompletion,
            bool completesConnection,
            bool observesConnectionLogout,
            bool marksFailureDecisionFallback,
            bool abortsConnection)
        {
            Method = method;
            Label = label;
            StartupMilestone = startupMilestone;
            ConnectionMilestone = connectionMilestone;
            BeginsConnection = beginsConnection;
            RestartsConnection = restartsConnection;
            CompletesStartup = completesStartup;
            DedicatedStartupCompletion = dedicatedStartupCompletion;
            CompletesConnection = completesConnection;
            ObservesConnectionLogout = observesConnectionLogout;
            MarksFailureDecisionFallback = marksFailureDecisionFallback;
            AbortsConnection = abortsConnection;
        }

        internal MethodBase Method { get; }
        internal string Label { get; }
        internal bool StartupMilestone { get; }
        internal bool ConnectionMilestone { get; }
        internal bool BeginsConnection { get; }
        internal bool RestartsConnection { get; }
        internal bool CompletesStartup { get; }
        internal bool DedicatedStartupCompletion { get; }
        internal bool CompletesConnection { get; }
        internal bool ObservesConnectionLogout { get; }
        internal bool MarksFailureDecisionFallback { get; }
        internal bool AbortsConnection { get; }
    }
}

internal static class LoadTimeProfilerLifecyclePatch
{
    internal static void Prefix(
        MethodBase __originalMethod,
        object[] __args)
    {
        LifecyclePatches.Enter(
            __originalMethod,
            __args);
    }

    internal static Exception? Finalizer(
        MethodBase __originalMethod,
        Exception? __exception)
    {
        LifecyclePatches.Exit(
            __originalMethod,
            __exception);
        return __exception;
    }
}
