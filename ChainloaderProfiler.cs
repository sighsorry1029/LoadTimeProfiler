using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BepInEx;
using BepInEx.Bootstrap;
using UnityEngine;

namespace LoadTimeProfiler;

internal static class ChainloaderProfiler
{
    private static readonly object Lock = new();
    private static readonly Dictionary<string, (string Name, double Ms)> Initializations = new(StringComparer.Ordinal);
    private static bool _chainloaderActive;
    [ThreadStatic] internal static PluginInitializationState? CurrentPlugin;

    internal static void ResetSession()
    {
        CurrentPlugin = null;
        lock (Lock)
        {
            Initializations.Clear();
            _chainloaderActive = false;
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
        }

        TimelineProfiler.MarkStartup("BepInEx.Chainloader.Start");
    }

    internal static void EndChainloader()
    {
        CurrentPlugin = null;
        lock (Lock)
        {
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

        BepInPlugin? metadata = componentType
            .GetCustomAttributes(typeof(BepInPlugin), inherit: false)
            .OfType<BepInPlugin>()
            .FirstOrDefault();
        return CurrentPlugin = new PluginInitializationState(
            metadata?.GUID ?? componentType.FullName ?? componentType.Name,
            metadata?.Name ?? componentType.Name,
            Stopwatch.GetTimestamp());
    }

    internal static void CompletePlugin(PluginInitializationState? state)
    {
        if (state == null || state.Completed)
        {
            return;
        }

        state.Completed = true;
        if (CurrentPlugin == state) CurrentPlugin = state.Parent;
        double elapsed = (Stopwatch.GetTimestamp() - state.StartTimestamp) * 1000d / Stopwatch.Frequency;
        lock (Lock)
        {
            Initializations.TryGetValue(state.Key, out var previous);
            Initializations[state.Key] = (previous.Name ?? state.DisplayName, previous.Ms + elapsed);
        }
    }

    internal static void AppendStartupReport(ProfileRows rows)
    {
        (string Name, double Ms)[] initializations;
        lock (Lock)
        {
            initializations = Initializations.Values.ToArray();
        }

        rows.Ranking("Plugin initialization", initializations);
    }

    internal sealed class PluginInitializationState
    {
        internal PluginInitializationState(string key, string displayName, long startTimestamp)
        {
            Key = key;
            DisplayName = displayName;
            StartTimestamp = startTimestamp;
        }

        internal string Key { get; }
        internal string DisplayName { get; }
        internal long StartTimestamp { get; }
        internal bool Completed { get; set; }
        internal PluginInitializationState? Parent { get; } = CurrentPlugin;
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

    internal static void Prefix(GameObject __instance, Type componentType, out ChainloaderProfiler.PluginInitializationState? __state)
    {
        ObserveLocalizationPlugin(__instance, componentType);
        __state = ChainloaderProfiler.BeginPlugin(__instance, componentType);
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

    internal static void Postfix(ChainloaderProfiler.PluginInitializationState? __state)
    {
        ChainloaderProfiler.CompletePlugin(__state);
    }

    internal static Exception? Finalizer(ChainloaderProfiler.PluginInitializationState? __state, Exception? __exception)
    {
        ChainloaderProfiler.CompletePlugin(__state);
        return __exception;
    }
}
