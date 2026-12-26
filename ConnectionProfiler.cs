using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;

namespace LoadTimeProfiler;

// One main-thread connection attempt. Never deserialize, rewind, or copy a packet.
internal sealed class ConnectionProfiler
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public |
        BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private readonly Dictionary<Type, FieldInfo?> _names = new();
    private readonly HashSet<Type> _parsers = new();
    private readonly List<Receive> _calls = new();
    private readonly double _start;
    private double? _connected, _handshake, _sent, _peer, _returned, _respawn;
    private Receive? _active;
    private int _skipped;
    internal int HookErrors { get; set; }
    private bool _saveHook;
    internal double SetupMs { get; set; }

    internal ConnectionProfiler(double started) => _start = started;
    private static double Now => Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency;

    internal void Mark(string label)
    {
        switch (label)
        {
            case "ZNet.OnNewConnection": _connected ??= Now; break;
            case "ZNet.RPC_ClientHandshake": _handshake ??= Now; break;
            case "ZNet.SendPeerInfo": _sent ??= Now; break;
            case "ZNet.RPC_PeerInfo": _peer ??= Now; break;
            case "ZNet.RPC_PeerInfo returned": _returned ??= Now; break;
            case "Game.RequestRespawn": _respawn ??= Now; break;
        }
    }

    internal void Install(LoadingWorkProfiler window)
    {
        // Look for both merged copies and shared ServerSync, independently of timeout protection.
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic) continue;
            try
            {
                Type? type = assembly.GetType("ServerSync.ConfigSync", false);
                if (type == null || _names.ContainsKey(type)) continue;
                var rpc = type.GetMethod("RPC_FromServerConfigSync", Instance, null,
                    new[] { typeof(ZRpc), typeof(ZPackage) }, null);
                if (rpc == null || rpc.ReturnType != typeof(void) || rpc.ContainsGenericParameters ||
                    rpc.GetMethodBody() == null)
                {
                    _skipped++;
                    continue;
                }
                var name = type.GetField("Name", Instance);
                window.Install(rpc, nameof(ReceivePrefix), nameof(ReceiveFinalizer), typeof(ConnectionProfiler));
                _names.Add(type, name?.FieldType == typeof(string) ? name : null);
                var parse = type.GetMethod("ReadConfigsFromPackage", Instance, null, new[] { typeof(ZPackage) }, null);
                if (parse != null && !parse.ContainsGenericParameters && parse.GetMethodBody() != null)
                {
                    window.Install(parse, nameof(PartPrefix), nameof(PartFinalizer), typeof(ConnectionProfiler));
                    _parsers.Add(type);
                }
            }
            catch (Exception ex)
            {
                HookErrors++;
                ProfilerLog.WriteWarning($"ServerSync timing incomplete for {assembly.GetName().Name}: {ex.Message}");
            }
        }
        if (_names.Count == 0) return;
        var save = typeof(ConfigFile).GetMethod(nameof(ConfigFile.Save), Type.EmptyTypes);
        if (save == null) return;
        window.Install(save, nameof(PartPrefix), nameof(PartFinalizer), typeof(ConnectionProfiler));
        _saveHook = true;
    }

    private static void ReceivePrefix(object __instance, MethodBase __originalMethod, ZPackage __1, out Receive? __state)
    {
        __state = null;
        var attempt = LoadingWorkProfiler.ActiveConnection;
        var type = __originalMethod.DeclaringType;
        if (attempt == null || type == null || !attempt._names.TryGetValue(type, out var field)) return;
        try
        {
            string id = field?.GetValue(__instance) as string ?? type.Assembly.GetName().Name;
            __state = new Receive(id, type, __1.Size(), attempt._active);
            attempt._active = __state;
        }
        catch (Exception) { attempt._skipped++; } // Never interfere with a malformed packet.
    }

    private static void ReceiveFinalizer(Receive? __state, Exception? __exception)
    {
        var attempt = LoadingWorkProfiler.ActiveConnection;
        if (__state != null && attempt != null && attempt._active == __state)
        {
            __state.End = Now;
            __state.Threw = __exception != null;
            attempt._active = __state.Parent;
            attempt._calls.Add(__state);
        }
    }

    // Read and Save are inclusive subsets of a receive, not additional stages.
    private static void PartPrefix(MethodBase __originalMethod, out double? __state)
    {
        var call = LoadingWorkProfiler.ActiveConnection?._active;
        __state = call != null && (__originalMethod.DeclaringType == typeof(ConfigFile) ||
            __originalMethod.DeclaringType == call.Source) ? Now : null;
    }

    private static void PartFinalizer(MethodBase __originalMethod, double? __state)
    {
        var call = LoadingWorkProfiler.ActiveConnection?._active;
        if (call == null || !__state.HasValue || __state.Value < call.Start) return;
        if (__originalMethod.DeclaringType == typeof(ConfigFile))
        {
            call.Save += Now - __state.Value;
            call.Saves++;
        }
        else
        {
            call.Parse += Now - __state.Value;
            call.Parses++;
        }
    }

    private sealed class Receive
    {
        internal readonly string Name;
        internal readonly Type Source;
        internal readonly int Bytes;
        internal readonly Receive? Parent;
        internal readonly double Start = Now;
        internal double End, Parse, Save;
        internal int Parses, Saves;
        internal bool Threw;
        internal double Duration => End - Start;

        internal Receive(string name, Type source, int bytes, Receive? parent)
        {
            Name = name;
            Source = source;
            Bytes = bytes;
            Parent = parent;
        }
    }

    private string Phase(double start)
    {
        if (start >= _respawn) return "afterRespawnRequest";
        if (start >= _returned) return "afterPeerInfo";
        if (start >= _peer) return "insidePeerInfo";
        return _connected.HasValue && start >= _connected ? "beforePeerInfo" : "unclassified";
    }

    // Clip outermost calls to the actual boundaries. Missing or inverted markers
    // (host, cancellation, etc.) do not represent a zero-second interval.
    private double? Busy(double? from, double? to)
    {
        if (_names.Count == 0 || !(from <= to)) return null;
        return _calls.Where(c => c.Parent == null).Sum(c =>
            Math.Max(0, Math.Min(c.End, to.Value) - Math.Max(c.Start, from.Value)));
    }

    internal void AppendReport(ProfileRows rows)
    {
        double? before = Busy(_connected, _peer);
        double? after = Busy(_returned, _respawn);
        rows.Line($"ServerSync: {_calls.Count} packets, {_names.Count} receive hooks, {_skipped} skipped, {HookErrors} hook errors. Setup: {ProfileRows.Time(SetupMs)}");
        if (before.HasValue)
            rows.Line($"OnNewConnection to PeerInfo: {ProfileRows.Time((_peer - _connected)!.Value)}    observed ServerSync: {ProfileRows.Time(before.Value)}");
        if (after.HasValue)
            rows.Line($"PeerInfo return to RequestRespawn: {ProfileRows.Time((_respawn - _returned)!.Value)}    observed ServerSync: {ProfileRows.Time(after.Value)}");

        rows.Fields("connection", ("syncSetupSeconds", SetupMs),
            ("receiveHooks", _names.Count), ("parseHooks", _parsers.Count), ("saveHook", _saveHook),
            ("skipped", _skipped), ("hookErrors", HookErrors), ("packets", _calls.Count), ("bytes", _calls.Sum(c => (long)c.Bytes)),
            ("onNewConnectionSeconds", _connected - _start), ("clientHandshakeSeconds", _handshake - _start),
            ("sendPeerInfoSeconds", _sent - _start), ("firstReceiveSeconds", _calls.Min(c => (double?)c.Start) - _start),
            ("lastReceiveEndSeconds", _calls.Max(c => (double?)c.End) - _start),
            ("peerInfoSeconds", _peer - _start), ("peerInfoReturnSeconds", _returned - _start),
            ("requestRespawnSeconds", _respawn - _start), ("peerInfoDurationSeconds", _returned - _peer),
            ("beforeSyncSeconds", before), ("beforeOtherSeconds", _peer - _connected - before),
            ("insideSyncSeconds", Busy(_peer, _returned)),
            ("afterSyncSeconds", after), ("afterOtherSeconds", _respawn - _returned - after));

        rows.Ranking("ServerSync receive", _calls.GroupBy(c => c.Name).Select(g => (g.Key, g.Sum(c => c.Duration))));
        rows.Table("configSync", "name", "assembly", "phase", "packets", "bytes", "receiveSeconds", "maxSeconds",
            "parses", "parseSeconds", "saves", "saveSeconds", "exceptions", "firstSeconds", "lastEndSeconds");
        foreach (var group in _calls.GroupBy(c => (c.Name, c.Source, Phase: Phase(c.Start)))
                     .OrderByDescending(g => g.Sum(c => c.Duration)))
        {
            bool parse = _parsers.Contains(group.Key.Source);
            rows.Row(group.Key.Name, group.Key.Source.Assembly.GetName().Name, group.Key.Phase,
                group.Count(), group.Sum(c => (long)c.Bytes), group.Sum(c => c.Duration), group.Max(c => c.Duration),
                parse ? group.Sum(c => c.Parses) : null, parse ? group.Sum(c => c.Parse) : null,
                _saveHook ? group.Sum(c => c.Saves) : null, _saveHook ? group.Sum(c => c.Save) : null,
                group.Count(c => c.Threw), group.Min(c => c.Start) - _start, group.Max(c => c.End) - _start);
        }
    }
}
