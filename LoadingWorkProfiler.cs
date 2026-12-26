using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;

namespace LoadTimeProfiler;

// All attribution boundaries run on the Unity thread. A background load must
// never inherit a plugin that happens to be running on the main thread.
internal sealed class LoadingWorkProfiler
{
    [ThreadStatic] private static LoadingWorkProfiler? _current;
    private const int ReadyFrames = 3;
    private static readonly Harmony Hooks = new(LoadTimeProfilerPatcher.ModGUID + ".loading-work");
    private readonly ProfileSession _session;
    private readonly List<MethodInfo> _targets = new();
    private readonly Dictionary<string, Totals> _loading = new(StringComparer.Ordinal);
    private Dictionary<string, Totals>? _afterReady;
    private Totals? _update;
    private bool _insideAsset;
    private bool _updatesStarted;
    private bool _detached;
    private int _readyFrames;
    private UnityEngine.Coroutine? _limit;
    private bool _expired;
    private long _hookTicks;
    private long _readyTicks;
    private long _longestGap;

    private LoadingWorkProfiler(ProfileSession session) => _session = session;

    internal static LoadingWorkProfiler? For(ProfileSession session) =>
        _current?._session == session ? _current : null;

    private double _started;
    private ConnectionProfiler? _connection;
    internal static ConnectionProfiler? ActiveConnection => _current is { _detached: false } ? _current._connection : null;

    internal static void Begin(ProfileSession session, double started = 0)
    {
        if (!LoadTimeProfilerPatcher.ProfilingEnabled) return;
        _current?.Stop();
        var window = new LoadingWorkProfiler(session) { _started = started };
        _current = window;
        long start = Stopwatch.GetTimestamp();
        try
        {
            // Both LoadAsset(name) and LoadAsset<T>(name) converge here. Hooking
            // SoftReferenceableAssets instead changes the behaviour of some mods.
            Type? bundle = Type.GetType("UnityEngine.AssetBundle, UnityEngine.AssetBundleModule", false);
            MethodInfo? load = bundle?.GetMethod("LoadAsset", new[] { typeof(string), typeof(Type) });
            if (load == null) throw new MissingMethodException("UnityEngine.AssetBundle", "LoadAsset");
            window.Install(load, nameof(AssetPrefix), nameof(AssetFinalizer));
        }
        catch (Exception ex)
        {
            ProfilerLog.WriteWarning("Synchronous asset timing unavailable: " + ex.Message);
        }
        window._hookTicks += Stopwatch.GetTimestamp() - start;
    }

    // Hosts also run OnNewConnection and PeerInfo when accepting another player.
    // Only the outbound client reaches ClientConnect before RPC registration.
    internal void BeginClientSync()
    {
        if (_connection != null || _detached) return;
        _connection = new ConnectionProfiler(_started);
        long start = Stopwatch.GetTimestamp();
        try { _connection.Install(this); }
        catch (Exception ex)
        {
            _connection.HookErrors++;
            ProfilerLog.WriteWarning("Connection timing incomplete: " + ex.Message);
        }
        long elapsed = Stopwatch.GetTimestamp() - start;
        _connection.SetupMs = Ms(elapsed);
        _hookTicks += elapsed;
    }

    internal static void BeginUpdates()
    {
        var window = _current;
        if (window == null || window._updatesStarted || window._detached) return;
        window._updatesStarted = true;
        long start = Stopwatch.GetTimestamp();
        try
        {
            // A missing or replaced completion hook must not leave every Update instrumented.
            window._limit = ThreadingHelper.Instance.StartCoroutine(window.LimitWorldLoading());
            var seen = new HashSet<MethodInfo>();
            foreach (PluginInfo plugin in Chainloader.PluginInfos.Values.ToArray())
            {
                try
                {
                    // Only registered BepInEx plugin instances, never scene components.
                    var method = FindUpdate(plugin.Instance?.GetType());
                    if (method != null && seen.Add(method) && method.GetMethodBody() != null)
                        window.Install(method, nameof(UpdatePrefix), nameof(UpdateFinalizer));
                }
                catch (Exception ex)
                {
                    ProfilerLog.WriteWarning($"Update timing unavailable for {plugin.Metadata.GUID}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) { ProfilerLog.WriteWarning("Could not start Update timing: " + ex.Message); }
        window._hookTicks += Stopwatch.GetTimestamp() - start;
    }

    private static MethodInfo? FindUpdate(Type? type)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (; type != null && type != typeof(BaseUnityPlugin); type = type.BaseType)
        {
            var method = type.GetMethod("Update", flags, null, Type.EmptyTypes, null);
            if (method != null)
                return method.ReturnType == typeof(void) && !method.ContainsGenericParameters &&
                       !method.IsAbstract ? method : null;
        }
        return null;
    }

    private IEnumerator LimitWorldLoading()
    {
        yield return new UnityEngine.WaitForSecondsRealtime(300f);
        _limit = null;
        if (_current != this || _afterReady != null) yield break;
        _expired = true;
        Detach();
    }

    internal void Install(MethodInfo target, string prefix, string finalizer, Type? probe = null)
    {
        _targets.Add(target);
        probe ??= typeof(LoadingWorkProfiler);
        Hooks.Patch(target, prefix: new HarmonyMethod(probe, prefix),
            finalizer: new HarmonyMethod(probe, finalizer));
    }

    internal void Stop()
    {
        if (_current != this) return;
        _current = null;
        Detach();
    }

    internal void Detach()
    {
        _detached = true;
        if (_limit != null)
        {
            try { ThreadingHelper.Instance.StopCoroutine(_limit); }
            catch (Exception ex) { ProfilerLog.WriteWarning("Could not stop timing timeout: " + ex.Message); }
            _limit = null;
        }
        if (_targets.Count == 0) return;
        long start = Stopwatch.GetTimestamp();
        foreach (MethodInfo target in _targets)
        {
            try { Hooks.Unpatch(target, HarmonyPatchType.All, Hooks.Id); }
            catch (Exception ex) { ProfilerLog.WriteWarning($"Could not remove timing on {target}: {ex.Message}"); }
        }
        _targets.Clear();
        _hookTicks += Stopwatch.GetTimestamp() - start;
    }

    // Freeze the original startup total at OnGenerationFinished. A previously
    // generated world can reach it before Unity runs any plugin's first Update.
    internal bool ObserveReady(Action publish)
    {
        try
        {
            var helper = ThreadingHelper.Instance;
            if (helper == null || !helper.isActiveAndEnabled) return false;
            _afterReady = new(StringComparer.Ordinal);
            if (helper.StartCoroutine(ObserveFrames(publish)) != null) return true;
        }
        catch (Exception ex) { ProfilerLog.WriteWarning("Could not sample post-ready frames: " + ex.Message); }
        _afterReady = null;
        return false;
    }

    private IEnumerator ObserveFrames(Action publish)
    {
        long previous = Stopwatch.GetTimestamp();
        for (int i = 0; i < ReadyFrames; i++)
        {
            yield return null;
            if (_current != this) break;
            long now = Stopwatch.GetTimestamp();
            long gap = now - previous;
            _readyFrames++;
            _readyTicks += gap;
            _longestGap = Math.Max(_longestGap, gap);
            previous = now;
        }
        Stop();
        publish();
    }

    private Totals Get(string key, string name)
    {
        var group = _afterReady ?? _loading;
        if (!group.TryGetValue(key, out Totals value))
            group.Add(key, value = new Totals(name));
        return value;
    }

    private static void UpdatePrefix(BaseUnityPlugin __instance, out Call __state)
    {
        __state = default;
        var window = _current;
        var metadata = window == null ? null : __instance.Info?.Metadata;
        if (window == null || metadata == null) return;
        var owner = window.Get(metadata.GUID, metadata.Name);
        __state = new Call(window, owner);
        window._update = owner;
    }

    private static Exception? UpdateFinalizer(Call __state, Exception? __exception)
    {
        if (__state.Window != null)
        {
            __state.Owner.UpdateTicks += Stopwatch.GetTimestamp() - __state.Start;
            __state.Window._update = __state.Previous;
        }
        return __exception;
    }

    private static void AssetPrefix(out Call __state)
    {
        __state = default;
        var window = _current;
        if (window == null || window._insideAsset) return;
        var owner = window._update;
        if (DeepLobbyAttributionProfiler.TryGetCurrentPlugin(out string key, out string name))
            owner = window.Get(key, name);
        else if (ChainloaderProfiler.CurrentPlugin is { } plugin)
            owner = window.Get(plugin.Identity.Key, plugin.Identity.DisplayName);
        __state = new Call(window, owner ?? window.Get("", "(unattributed)"));
        window._insideAsset = true;
    }

    private static Exception? AssetFinalizer(Call __state, Exception? __exception)
    {
        if (__state.Window != null)
        {
            __state.Owner.AssetTicks += Stopwatch.GetTimestamp() - __state.Start;
            __state.Owner.AssetCalls++;
            __state.Window._insideAsset = false;
        }
        return __exception;
    }

    private readonly struct Call
    {
        internal readonly LoadingWorkProfiler? Window;
        internal readonly Totals Owner;
        internal readonly Totals? Previous;
        internal readonly long Start;

        internal Call(LoadingWorkProfiler window, Totals owner)
        {
            Window = window;
            Owner = owner;
            Previous = window._update;
            Start = Stopwatch.GetTimestamp();
        }
    }

    private sealed class Totals
    {
        internal readonly string Name;
        internal long UpdateTicks;
        internal long AssetTicks;
        internal int AssetCalls;
        internal Totals(string name) => Name = name;
    }

    private static double Ms(long ticks) => ticks * 1000d / Stopwatch.Frequency;

    internal void AppendReport(ProfileRows rows)
    {
        rows.Line("");
        string hooks = _connection == null ? "Update and asset" : "Update, asset and sync";
        rows.Line($"{hooks} hook setup and removal: {ProfileRows.Time(Ms(_hookTicks))}");
        _connection?.AppendReport(rows);
        if (_expired) rows.Line($"{hooks} timing stopped after five minutes of world loading.");
        if (_afterReady != null)
            rows.Line($"After server ready ({_readyFrames} frames): {ProfileRows.Time(Ms(_readyTicks))}    longest interval {ProfileRows.Time(Ms(_longestGap))}");
        AppendRankings(rows, _loading.Values, "");
        if (_afterReady != null) AppendRankings(rows, _afterReady.Values, "After ready ");
    }

    private static void AppendRankings(ProfileRows rows, IEnumerable<Totals> values, string prefix)
    {
        rows.Ranking(prefix + "Plugin Update", values.Select(value => (value.Name, Ms(value.UpdateTicks))));
        rows.Ranking(prefix + "AssetBundle.LoadAsset", values.Select(value =>
            ($"{value.Name} ({value.AssetCalls} calls)", Ms(value.AssetTicks))));
    }
}
