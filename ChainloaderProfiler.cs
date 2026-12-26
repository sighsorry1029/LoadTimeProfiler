using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace LoadTimeProfiler;

internal static class ChainloaderProfiler
{
    private static readonly object Lock = new();
    private static readonly Harmony PluginStartHarmony = new(LoadTimeProfilerPatcher.ModGUID + ".plugin-start");
    private static readonly Dictionary<string, MutableTiming> Initializations = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, MutableTiming> Starts = new(StringComparer.Ordinal);
    private static readonly Dictionary<MethodBase, PluginIdentity> StartMethods = new();
    private static bool _chainloaderActive;
    [ThreadStatic] internal static PluginInitializationState? CurrentPlugin;
    private static long _chainloaderStarted;
    private static double _preChainloaderMilliseconds;
    private static double _chainloaderMilliseconds;
    private static long _startSetupTicks;

    internal static void ResetSession()
    {
        CurrentPlugin = null;
        lock (Lock)
        {
            Initializations.Clear();
            Starts.Clear();
            _chainloaderActive = false;
            _chainloaderStarted = 0L;
            _preChainloaderMilliseconds = 0d;
            _chainloaderMilliseconds = 0d;
            _startSetupTicks = 0L;
        }
    }

    internal static void BeginChainloader()
    {
        if (!LoadTimeProfilerPatcher.ProfilingEnabled)
        {
            return;
        }

        lock (Lock)
        {
            _chainloaderActive = true;
            _chainloaderStarted = Stopwatch.GetTimestamp();
            _preChainloaderMilliseconds = TimelineProfiler.GetElapsedSincePatcherStart();
        }

        TimelineProfiler.MarkStartup("BepInEx.Chainloader.Start");
    }

    internal static void EndChainloader()
    {
        CurrentPlugin = null;
        long end = Stopwatch.GetTimestamp();
        lock (Lock)
        {
            if (_chainloaderStarted > 0L)
            {
                _chainloaderMilliseconds = TicksToMilliseconds(end - _chainloaderStarted);
                _chainloaderStarted = 0L;
            }

            _chainloaderActive = false;
        }

        TimelineProfiler.MarkStartup("BepInEx.Chainloader.Start complete");
    }

    internal static PluginInitializationState? BeginPlugin(GameObject gameObject, Type componentType)
    {
        if (!LoadTimeProfilerPatcher.ProfilingEnabled || !typeof(BaseUnityPlugin).IsAssignableFrom(componentType))
        {
            return null;
        }

        lock (Lock)
        {
            if (!_chainloaderActive || !ReferenceEquals(gameObject, Chainloader.ManagerObject))
            {
                return null;
            }
        }

        return CurrentPlugin = new PluginInitializationState(componentType, ResolveIdentity(componentType), Stopwatch.GetTimestamp());
    }

    internal static void CompletePlugin(PluginInitializationState? state)
    {
        if (state == null || state.Completed)
        {
            return;
        }

        state.Completed = true;
        if (CurrentPlugin == state) CurrentPlugin = state.Parent;
        double elapsed = TicksToMilliseconds(Stopwatch.GetTimestamp() - state.StartTimestamp);
        lock (Lock)
        {
            Add(Initializations, state.Identity.Key, state.Identity, elapsed);
        }

        if (!LoadTimeProfilerPatcher.DetailedProfilingEnabled) return;
        long setupStarted = Stopwatch.GetTimestamp();
        try
        {
            InstrumentStart(state.ComponentType, state.Identity);
        }
        finally
        {
            long elapsedTicks = Stopwatch.GetTimestamp() - setupStarted;
            lock (Lock) _startSetupTicks += elapsedTicks;
        }
    }

    internal static void AppendStartupReport(ProfileRows rows)
    {
        TimingSnapshot[] initializations;
        TimingSnapshot[] starts;
        double preChainloaderMilliseconds;
        double chainloaderMilliseconds;
        double startSetupMilliseconds;
        lock (Lock)
        {
            initializations = Initializations.Values.Select(value => value.Snapshot()).ToArray();
            starts = Starts.Values.Select(value => value.Snapshot()).ToArray();
            preChainloaderMilliseconds = _preChainloaderMilliseconds;
            chainloaderMilliseconds = _chainloaderMilliseconds;
            startSetupMilliseconds = TicksToMilliseconds(_startSetupTicks);
        }

        rows.Ranking("Plugin initialization", initializations.Select(t => (t.Identity.DisplayName, t.ElapsedMilliseconds)));
        if (!LoadTimeProfilerPatcher.DetailedProfilingEnabled) return;
        rows.Ranking("Plugin Start", starts.Select(t => (t.Identity.DisplayName, t.ElapsedMilliseconds)));
        double initializationTotal = initializations.Sum(value => value.ElapsedMilliseconds);
        double chainloaderRemainder = Math.Max(0d, chainloaderMilliseconds - initializationTotal);
        rows.Fields("chainloader", ("beforeSeconds", preChainloaderMilliseconds), ("elapsedSeconds", chainloaderMilliseconds),
            ("otherSeconds", chainloaderRemainder), ("pluginStartSetupSeconds", startSetupMilliseconds));

        HarmonyBuilds.AppendReport(rows);
        rows.Table("plugin", "elapsedSeconds", "count", "firstSeconds", "maxSeconds", "phase", "name", "guid");
        var timings = initializations.Select(t => (Timing: t, Phase: "construction"))
            .Concat(starts.Select(t => (Timing: t, Phase: "Start")));
        foreach (var entry in timings.OrderByDescending(item => item.Timing.ElapsedMilliseconds))
        {
            TimingSnapshot timing = entry.Timing;
            rows.Row(timing.ElapsedMilliseconds, timing.Count, timing.FirstMilliseconds, timing.MaxMilliseconds,
                entry.Phase, timing.Identity.DisplayName, timing.Identity.Key);
        }
    }

    private static void InstrumentStart(Type componentType, PluginIdentity identity)
    {
        MethodInfo? start = componentType.GetMethod(
            "Start",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
            binder: null,
            types: Type.EmptyTypes,
            modifiers: null);
        if (start == null || start.IsAbstract || start.ContainsGenericParameters)
        {
            return;
        }

        lock (Lock)
        {
            if (StartMethods.ContainsKey(start))
            {
                return;
            }

            StartMethods[start] = identity;
        }

        try
        {
            HarmonyMethod prefix = new(typeof(ChainloaderProfiler), nameof(ProfiledStartPrefix))
            {
                priority = int.MaxValue
            };
            HarmonyMethod finalizer = new(typeof(ChainloaderProfiler), nameof(ProfiledStartFinalizer))
            {
                priority = int.MinValue
            };
            PluginStartHarmony.Patch(start, prefix: prefix, finalizer: finalizer);
        }
        catch (Exception ex)
        {
            lock (Lock)
            {
                StartMethods.Remove(start);
            }

            ProfilerLog.WriteLine($"Instrumentation warning: could not profile plugin Start '{componentType.FullName}': {ex.Message}");
        }
    }

    private static void ProfiledStartPrefix(out long __state)
    {
        __state = 0L;
        if (!LoadTimeProfilerPatcher.ProfilingEnabled || !TimelineProfiler.IsActive(ProfileSession.Startup))
        {
            return;
        }

        __state = Stopwatch.GetTimestamp();
    }

    private static Exception? ProfiledStartFinalizer(MethodBase __originalMethod, long __state, Exception? __exception)
    {
        if (__state <= 0L)
        {
            return __exception;
        }

        long ended = Stopwatch.GetTimestamp();
        double elapsed = TicksToMilliseconds(ended - __state);
        lock (Lock)
        {
            if (StartMethods.TryGetValue(__originalMethod, out PluginIdentity identity))
            {
                Add(Starts, identity.Key, identity, elapsed);
            }
        }

        return __exception;
    }

    private static PluginIdentity ResolveIdentity(Type componentType)
    {
        BepInPlugin? metadata = componentType
            .GetCustomAttributes(typeof(BepInPlugin), inherit: false)
            .OfType<BepInPlugin>()
            .FirstOrDefault();
        string guid = metadata?.GUID ?? componentType.FullName ?? componentType.Name;
        string name = metadata?.Name ?? componentType.Name;
        return new PluginIdentity(guid, name);
    }

    private static void Add(
        Dictionary<string, MutableTiming> timings,
        string key,
        PluginIdentity identity,
        double elapsedMilliseconds)
    {
        if (!timings.TryGetValue(key, out MutableTiming timing))
        {
            timing = new MutableTiming(identity);
            timings[key] = timing;
        }

        timing.Add(elapsedMilliseconds);
    }

    private static double TicksToMilliseconds(long ticks)
    {
        return ticks * 1000d / Stopwatch.Frequency;
    }

    internal sealed class PluginInitializationState
    {
        internal PluginInitializationState(Type componentType, PluginIdentity identity, long startTimestamp)
        {
            ComponentType = componentType;
            Identity = identity;
            StartTimestamp = startTimestamp;
        }

        internal PluginInitializationState? Parent { get; } = CurrentPlugin;
        internal Type ComponentType { get; }
        internal PluginIdentity Identity { get; }
        internal long StartTimestamp { get; }
        internal bool Completed { get; set; }
    }

    internal readonly struct PluginIdentity
    {
        internal PluginIdentity(string key, string displayName)
        {
            Key = key;
            DisplayName = displayName;
        }

        internal string Key { get; }
        internal string DisplayName { get; }
    }

    private sealed class MutableTiming
    {
        internal MutableTiming(PluginIdentity identity)
        {
            Identity = identity;
        }

        private PluginIdentity Identity { get; }
        private int Count { get; set; }
        private double ElapsedMilliseconds { get; set; }
        private double FirstMilliseconds { get; set; }
        private double MaxMilliseconds { get; set; }

        internal void Add(double elapsedMilliseconds)
        {
            if (Count == 0) FirstMilliseconds = elapsedMilliseconds;
            MaxMilliseconds = Math.Max(MaxMilliseconds, elapsedMilliseconds);
            Count++;
            ElapsedMilliseconds += elapsedMilliseconds;
        }

        internal TimingSnapshot Snapshot()
        {
            return new TimingSnapshot(Identity, Count, ElapsedMilliseconds, FirstMilliseconds, MaxMilliseconds);
        }
    }

    private readonly struct TimingSnapshot
    {
        internal TimingSnapshot(PluginIdentity identity, int count, double elapsedMilliseconds, double firstMilliseconds, double maxMilliseconds)
        {
            Identity = identity;
            Count = count;
            ElapsedMilliseconds = elapsedMilliseconds;
            FirstMilliseconds = firstMilliseconds;
            MaxMilliseconds = maxMilliseconds;
        }

        internal PluginIdentity Identity { get; }
        internal int Count { get; }
        internal double ElapsedMilliseconds { get; }
        internal double FirstMilliseconds { get; }
        internal double MaxMilliseconds { get; }
    }
}

internal static class LoadTimeProfilerPluginInitializationPatch
{
    internal static void LocalizationDiscoveryPrefix(
        GameObject __instance,
        Type componentType)
    {
        ObserveLocalizationPlugin(__instance, componentType);
    }

    internal struct Boundary
    {
        internal ChainloaderProfiler.PluginInitializationState? Timing;
        internal bool Batch;
    }

    internal static void Prefix(GameObject __instance, Type componentType, out Boundary __state)
    {
        __state = default;
        __state.Batch = HarmonyBuilds.EnterPlugin(__instance, componentType);
        ObserveLocalizationPlugin(__instance, componentType);
        if (LoadTimeProfilerPatcher.ProfilingEnabled)
            __state.Timing = ChainloaderProfiler.BeginPlugin(__instance, componentType);
    }

    private static void ObserveLocalizationPlugin(
        GameObject gameObject,
        Type componentType)
    {
        try
        {
            LocalizationAdapterRegistry.ObservePluginComponent(
                gameObject,
                componentType);
        }
        catch (Exception ex)
        {
            ProfilerLog.WriteLine(
                "Localization adapter plugin boundary warning: " +
                ex.GetBaseException().Message);
        }
    }

    internal static void Postfix(Boundary __state)
    {
        ChainloaderProfiler.CompletePlugin(__state.Timing);
    }

    internal static Exception? Finalizer(Boundary __state, Exception? __exception)
    {
        if (__state.Batch) HarmonyBuilds.LeavePlugin(__exception != null);
        ChainloaderProfiler.CompletePlugin(__state.Timing);
        return __exception;
    }
}
