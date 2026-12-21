using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;

namespace LoadTimeProfiler;

internal static class DeepLobbyAttributionProfiler
{
    private static readonly object Lock = new();
    private static readonly Harmony InstrumentationHarmony = new(LoadTimeProfilerPatcher.ModGUID + ".deep-lobby-attribution");
    private static readonly MethodBase[] Targets = new[]
    {
        AccessTools.Method(typeof(ObjectDB), "Awake"),
        AccessTools.Method(typeof(ZNetScene), "Awake")
    }.OfType<MethodBase>().ToArray();
    private static readonly Dictionary<MethodBase, PluginIdentity> CallbackOwners = new();
    private static readonly Dictionary<string, (string Name, double Ms)> PluginTimings = new(StringComparer.Ordinal);

    [ThreadStatic]
    private static Stack<(MethodBase Target, int CallbackDepth)>? _activePhases;

    [ThreadStatic]
    private static Stack<CallbackState>? _activeCallbacks;

    internal static void ResetSession()
    {
        lock (Lock)
        {
            PluginTimings.Clear();
        }

        _activePhases?.Clear();
        _activeCallbacks?.Clear();
    }

    internal static void PrepareForActiveSession(MethodBase? activePreparationMethod = null)
    {
        HashSet<MethodBase> blockedMethods = LoadTimeProfilerPatcher.IsDedicatedServer
            ? new HashSet<MethodBase>()
            : GetCurrentMethodBlocklist(activePreparationMethod);
        PluginResolver resolver = PluginResolver.Create();
        HashSet<MethodBase> seenCandidates = new();
        foreach (MethodBase target in Targets)
        {
            Patches? patchInfo;
            try
            {
                patchInfo = Harmony.GetPatchInfo(target);
            }
            catch (Exception ex)
            {
                ProfilerLog.WriteLine($"Deep attribution warning: could not inspect {FormatMethodName(target)}: {ex.Message}");
                continue;
            }

            if (patchInfo == null)
            {
                continue;
            }

            foreach (Patch patch in EnumerateInvocationPatches(patchInfo))
            {
                MethodBase? patchMethod = patch.PatchMethod;
                if (patchMethod == null || !seenCandidates.Add(patchMethod))
                {
                    continue;
                }

                if (!CanInstrument(patchMethod, blockedMethods))
                {
                    continue;
                }

                PluginIdentity identity = resolver.Resolve(patchMethod, patch.owner);
                lock (Lock)
                {
                    if (CallbackOwners.ContainsKey(patchMethod))
                    {
                        continue;
                    }

                    CallbackOwners[patchMethod] = identity;
                }

                try
                {
                    InstrumentationHarmony.Patch(
                        patchMethod,
                        prefix: new HarmonyMethod(typeof(DeepLobbyAttributionProfiler), nameof(ProfiledCallbackPrefix))
                        {
                            priority = int.MaxValue
                        },
                        finalizer: new HarmonyMethod(typeof(DeepLobbyAttributionProfiler), nameof(ProfiledCallbackFinalizer))
                        {
                            priority = int.MinValue
                        });
                }
                catch (Exception ex)
                {
                    lock (Lock)
                    {
                        CallbackOwners.Remove(patchMethod);
                    }

                    ProfilerLog.WriteLine($"Deep attribution warning: could not instrument {FormatMethodName(patchMethod)}: {ex.Message}");
                }
            }
        }
    }

    internal static void BeginTarget(MethodBase target)
    {
        ProfileSession session = LoadTimeProfilerPatcher.IsDedicatedServer
            ? ProfileSession.Startup
            : ProfileSession.Connection;
        if (!Targets.Contains(target) ||
            !TimelineProfiler.IsActive(session))
        {
            return;
        }

        (_activePhases ??= new()).Push((target, _activeCallbacks?.Count ?? 0));
    }

    internal static void EndTarget(MethodBase target)
    {
        // Lifecycle finalizers also run for targets that never opened a deep scope.
        if (!Targets.Contains(target))
        {
            return;
        }

        if (_activePhases == null || _activePhases.Count == 0)
        {
            return;
        }

        var state = _activePhases.Peek();
        if (state.Target != target)
        {
            _activePhases.Clear();
            _activeCallbacks?.Clear();
            return;
        }

        _activePhases.Pop();
        // A nested phase must leave its caller's callbacks available for child-time accounting.
        while (_activeCallbacks != null && _activeCallbacks.Count > state.CallbackDepth)
        {
            _activeCallbacks.Pop();
        }
    }

    internal static bool TryGetCurrentPlugin(out string key, out string name)
    {
        if (_activeCallbacks is { Count: > 0 })
        {
            var identity = _activeCallbacks.Peek().Identity;
            key = identity.Key;
            name = identity.DisplayName;
            return true;
        }
        key = name = "";
        return false;
    }

    internal static void AppendReport(ProfileRows rows)
    {
        (string Name, double Ms)[] plugins;
        lock (Lock)
        {
            plugins = PluginTimings.Values.ToArray();
        }

        rows.Ranking("Mod callbacks", plugins);
    }

    private static void ProfiledCallbackPrefix(MethodBase __originalMethod, out CallbackState? __state)
    {
        __state = null;
        if (_activePhases == null || _activePhases.Count == 0)
        {
            return;
        }

        PluginIdentity identity;
        lock (Lock)
        {
            if (!CallbackOwners.TryGetValue(__originalMethod, out identity))
            {
                return;
            }
        }

        CallbackState state = new(identity, Stopwatch.GetTimestamp());
        (_activeCallbacks ??= new Stack<CallbackState>()).Push(state);
        __state = state;
    }

    private static Exception? ProfiledCallbackFinalizer(CallbackState? __state, Exception? __exception)
    {
        if (__state == null)
        {
            return __exception;
        }

        long elapsedTicks = Math.Max(0L, Stopwatch.GetTimestamp() - __state.StartTimestamp);
        if (TryRemoveActiveCallback(__state) && _activeCallbacks != null && _activeCallbacks.Count > 0)
        {
            _activeCallbacks.Peek().ChildTicks += elapsedTicks;
        }

        long exclusiveTicks = Math.Max(0L, elapsedTicks - __state.ChildTicks);
        double exclusiveMilliseconds = TicksToMilliseconds(exclusiveTicks);
        lock (Lock)
        {
            PluginIdentity identity = __state.Identity;
            PluginTimings.TryGetValue(identity.Key, out var previous);
            PluginTimings[identity.Key] = (previous.Name ?? identity.DisplayName, previous.Ms + exclusiveMilliseconds);
        }

        return __exception;
    }

    private static bool TryRemoveActiveCallback(CallbackState state)
    {
        if (_activeCallbacks == null || _activeCallbacks.Count == 0)
        {
            return false;
        }

        if (ReferenceEquals(_activeCallbacks.Peek(), state))
        {
            _activeCallbacks.Pop();
            return true;
        }

        CallbackState[] callbacks = _activeCallbacks.ToArray();
        int stateIndex = Array.FindIndex(callbacks, candidate => ReferenceEquals(candidate, state));
        if (stateIndex < 0)
        {
            return false;
        }

        _activeCallbacks.Clear();
        for (int i = callbacks.Length - 1; i > stateIndex; i--)
        {
            _activeCallbacks.Push(callbacks[i]);
        }

        return true;
    }

    private static HashSet<MethodBase> GetCurrentMethodBlocklist(MethodBase? activeMethod)
    {
        HashSet<MethodBase> blocked = new();
        if (activeMethod == null)
        {
            return blocked;
        }

        blocked.Add(activeMethod);
        try
        {
            Patches? patchInfo = Harmony.GetPatchInfo(activeMethod);
            if (patchInfo != null)
            {
                foreach (Patch patch in EnumerateInvocationPatches(patchInfo))
                {
                    if (patch.PatchMethod != null)
                    {
                        blocked.Add(patch.PatchMethod);
                    }
                }
            }
        }
        catch
        {
        }

        return blocked;
    }

    private static IEnumerable<Patch> EnumerateInvocationPatches(Patches patches)
    {
        foreach (Patch patch in patches.Prefixes)
        {
            yield return patch;
        }

        foreach (Patch patch in patches.Postfixes)
        {
            yield return patch;
        }

        foreach (Patch patch in patches.Finalizers)
        {
            yield return patch;
        }
    }

    private static bool CanInstrument(MethodBase method, ISet<MethodBase> blockedMethods)
    {
        if (blockedMethods.Contains(method) ||
            method is not MethodInfo methodInfo ||
            method is DynamicMethod ||
            method.DeclaringType == null ||
            method.DeclaringType.ContainsGenericParameters ||
            method.ContainsGenericParameters ||
            method.IsAbstract)
        {
            return false;
        }

        Assembly assembly = method.Module.Assembly;
        if (assembly.IsDynamic || assembly == typeof(DeepLobbyAttributionProfiler).Assembly)
        {
            return false;
        }

        string assemblyName = assembly.GetName().Name ?? string.Empty;
        if (assemblyName.Equals("0Harmony", StringComparison.OrdinalIgnoreCase) ||
            assemblyName.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase) ||
            assemblyName.StartsWith("MonoMod", StringComparison.OrdinalIgnoreCase) ||
            assemblyName.StartsWith("Mono.Cecil", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string typeName = method.DeclaringType.FullName ?? string.Empty;
        if (typeName.StartsWith("HarmonyLib.", StringComparison.Ordinal) ||
            typeName.StartsWith("BepInEx.", StringComparison.Ordinal) ||
            typeName.StartsWith("MonoMod.", StringComparison.Ordinal) ||
            typeName.StartsWith("Mono.Cecil.", StringComparison.Ordinal) ||
            methodInfo.Name.StartsWith("DMD<", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            return methodInfo.GetMethodBody() != null;
        }
        catch
        {
            return false;
        }
    }

    private static string FormatMethodName(MethodBase method)
    {
        return (method.DeclaringType?.FullName ?? "<dynamic>") + "." + method.Name;
    }

    private static double TicksToMilliseconds(long ticks)
    {
        return ticks * 1000d / Stopwatch.Frequency;
    }

    private sealed class PluginResolver
    {
        private readonly Dictionary<Assembly, List<PluginIdentity>> _byAssembly;
        private readonly Dictionary<string, PluginIdentity> _byGuid;

        private PluginResolver(
            Dictionary<Assembly, List<PluginIdentity>> byAssembly,
            Dictionary<string, PluginIdentity> byGuid)
        {
            _byAssembly = byAssembly;
            _byGuid = byGuid;
        }

        internal static PluginResolver Create()
        {
            Dictionary<Assembly, List<PluginIdentity>> byAssembly = new();
            Dictionary<string, PluginIdentity> byGuid = new(StringComparer.Ordinal);
            foreach (PluginInfo pluginInfo in Chainloader.PluginInfos.Values)
            {
                try
                {
                    string guid = pluginInfo.Metadata.GUID;
                    string name = pluginInfo.Metadata.Name;
                    PluginIdentity identity = new(guid, name);
                    byGuid[guid] = identity;

                    BaseUnityPlugin? instance = pluginInfo.Instance;
                    if (instance == null)
                    {
                        continue;
                    }

                    Assembly assembly = instance.GetType().Assembly;
                    if (!byAssembly.TryGetValue(assembly, out List<PluginIdentity> identities))
                    {
                        identities = new List<PluginIdentity>();
                        byAssembly[assembly] = identities;
                    }

                    identities.Add(identity);
                }
                catch
                {
                }
            }

            return new PluginResolver(byAssembly, byGuid);
        }

        internal PluginIdentity Resolve(MethodBase method, string? owner)
        {
            string normalizedOwner = owner ?? string.Empty;
            if (string.IsNullOrWhiteSpace(normalizedOwner))
            {
                normalizedOwner = string.Empty;
            }
            Assembly assembly = method.Module.Assembly;
            if (_byAssembly.TryGetValue(assembly, out List<PluginIdentity> identities))
            {
                if (identities.Count == 1)
                {
                    return identities[0];
                }

                PluginIdentity matching = identities.FirstOrDefault(identity =>
                    string.Equals(identity.Key, normalizedOwner, StringComparison.Ordinal));
                if (!string.IsNullOrEmpty(matching.Key))
                {
                    return matching;
                }

                string assemblyName = assembly.GetName().Name ?? "<unknown assembly>";
                return new PluginIdentity("assembly:" + assembly.FullName, assemblyName);
            }

            if (!string.IsNullOrEmpty(normalizedOwner) && _byGuid.TryGetValue(normalizedOwner, out PluginIdentity ownerIdentity))
            {
                return ownerIdentity;
            }

            string fallbackAssembly = assembly.GetName().Name ?? "<unknown assembly>";
            if (!string.IsNullOrEmpty(normalizedOwner))
            {
                return new PluginIdentity(
                    "owner:" + normalizedOwner + "|assembly:" + fallbackAssembly,
                    normalizedOwner);
            }

            return new PluginIdentity("assembly:" + assembly.FullName, fallbackAssembly);
        }
    }

    private sealed class CallbackState
    {
        internal CallbackState(PluginIdentity identity, long startTimestamp)
        {
            Identity = identity;
            StartTimestamp = startTimestamp;
        }

        internal PluginIdentity Identity { get; }
        internal long StartTimestamp { get; }
        internal long ChildTicks { get; set; }
    }

    private readonly struct PluginIdentity
    {
        internal PluginIdentity(string key, string displayName)
        {
            Key = key;
            DisplayName = displayName;
        }

        internal string Key { get; }
        internal string DisplayName { get; }
    }
}
