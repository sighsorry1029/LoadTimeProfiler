using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using BepInEx.Bootstrap;
using HarmonyLib;
using HarmonyLib.Public.Patching;

namespace LoadTimeProfiler;

// Defer only additive registrations at call sites that discard the replacement.
// Unpatch and all other Harmony callers keep their synchronous UpdateWrapper.
internal static class HarmonyBuilds
{
    private static readonly MethodInfo Manual = AccessTools.DeclaredMethod(typeof(PatchProcessor), nameof(PatchProcessor.Patch), Type.EmptyTypes);
    private static readonly Dictionary<MethodBase, bool> Registrations = new();
    private static int _manual, _recovered, _first;
    private static Action<MethodBase, RuntimeMethodHandle>? _preventInlining;
    private static readonly MethodInfo Loader = AccessTools.DeclaredMethod(typeof(Chainloader), nameof(Chainloader.Start));
    private static readonly Harmony Hooks = new(LoadTimeProfilerPatcher.ModGUID + ".builds");
    private static readonly List<MethodInfo> Targets = new();
    private static readonly Dictionary<MethodBase, Timing> Timings = new();
    private static readonly HashSet<MethodBase> Pending = new();
    private static readonly HashSet<MethodBase> PluginPending = new();
    private static readonly Dictionary<MethodBase, Installed> Snapshots = new();
    private static bool _flushing;
    private static int _pluginDepth;
    private static MethodInfo? _update;
    private static Func<MethodBase, PatchInfo, MethodInfo> _build = null!;
    private static Action<MethodBase, MethodInfo> _register = null!;
    private static object _locker = null!;
    private static bool _measure, _batch, _rewritten;
    private static int _thread, _queued, _flushed, _failures;
    [ThreadStatic] private static int _patchAllDepth;
    [ThreadStatic] private static int _classDepth;

    private sealed class Timing
    {
        internal int Count;
        internal long Total, First;
    }

    internal static void Begin(bool measure, bool batch)
    {
        if (!measure && !batch) return;
        Timings.Clear();
        _first = _recovered = _manual = _queued = _flushed = _failures = 0;
        try
        {
            var functions = typeof(Harmony).Assembly.GetType("HarmonyLib.PatchFunctions", true);
            _update = AccessTools.DeclaredMethod(functions, "UpdateWrapper", new[] { typeof(MethodBase), typeof(PatchInfo) });
            if (_update == null || _update.ReturnType != typeof(MethodInfo))
                throw new MissingMethodException("Harmony UpdateWrapper");
            _locker = AccessTools.DeclaredField(typeof(PatchProcessor), "locker")?.GetValue(null)
                      ?? throw new MissingFieldException("PatchProcessor.locker");
            _thread = Thread.CurrentThread.ManagedThreadId;
            if (batch && !CanOwnBuilds())
            {
                LoadTimeProfilerPatcher.LogWarning("Harmony batching skipped because another patcher controls wrapper creation.");
                batch = false;
            }
            if (!measure && !batch) return;

            Targets.Add(_update);
            Hooks.Patch(_update, prefix: Hook(nameof(Before)), finalizer: Hook(nameof(After)));
            if (batch)
            {
                try { InstallBatch(); }
                catch (Exception ex)
                {
                    LoadTimeProfilerPatcher.LogWarning("Harmony batching unavailable: " + ex.GetBaseException().Message);
                }
            }
            _measure = measure;
        }
        catch (Exception ex)
        {
            LoadTimeProfilerPatcher.LogWarning("Harmony build hooks unavailable: " + ex.GetBaseException().Message);
            End();
        }
    }

    private static HarmonyMethod Hook(string method) => new(typeof(HarmonyBuilds), method);

    private static bool CanOwnBuilds() =>
        !PatchOwners.Contains(Loader, "org.bepinex.patchers.startupaccelerator.delayed_patcher") &&
        !PatchOwners.HasForeign(_update!, Hooks.Id);

    private static void InstallBatch()
    {
        MethodInfo job = AccessTools.DeclaredMethod(typeof(PatchClassProcessor), "ProcessPatchJob");
        MethodInfo register = AccessTools.DeclaredMethod(typeof(PatchManager), "AddReplacementOriginal",
            new[] { typeof(MethodBase), typeof(MethodInfo) });
        if (job == null || register == null || Harmony.GetPatchInfo(job)?.Owners.Count > 0)
            throw new NotSupportedException("Changed class patch processor");
        _build = (Func<MethodBase, PatchInfo, MethodInfo>)Delegate.CreateDelegate(
            typeof(Func<MethodBase, PatchInfo, MethodInfo>), _update!);
        _register = (Action<MethodBase, MethodInfo>)Delegate.CreateDelegate(
            typeof(Action<MethodBase, MethodInfo>), register);
        var patch = AccessTools.DeclaredMethod(typeof(PatchClassProcessor), nameof(PatchClassProcessor.Patch), Type.EmptyTypes);
        if (patch == null) throw new MissingMethodException("PatchClassProcessor.Patch");
        Targets.Add(patch);
        Hooks.Patch(patch, prefix: Hook(nameof(EnterClass)), finalizer: Hook(nameof(LeaveClass)));
        foreach (var type in new[] { typeof(Assembly), typeof(Type) })
        {
            var all = AccessTools.DeclaredMethod(typeof(Harmony), nameof(Harmony.PatchAll), new[] { type });
            if (all == null || all.ReturnType != typeof(void)) throw new MissingMethodException("Harmony.PatchAll");
            Targets.Add(all);
            Hooks.Patch(all, prefix: Hook(nameof(Enter)), finalizer: Hook(nameof(Leave)));
        }
        _rewritten = false;
        Targets.Add(job);
        Hooks.Patch(job, transpiler: Hook(nameof(RouteClassBuild)));
        _batch = _rewritten && CanOwnBuilds();
        if (_batch)
        {
            if (Manual != null && Manual.ReturnType == typeof(MethodInfo) && !PatchOwners.HasForeign(Manual, Hooks.Id))
            {
                Targets.Add(Manual);
                Hooks.Patch(Manual, transpiler: Hook(nameof(RouteClassBuild)));
            }
            _preventInlining = ResolveInliningGuard();
            MemberLookupCache.Begin();
            LoadTimeProfilerPatcher.LogInfo("Experimental Harmony batching active for game patch registration.");
        }
    }

    // Use the same inlining guard that the loaded Mono detour runtime uses on
    // its first Pin. No native handle writes or assumptions about other runtimes.
    private static Action<MethodBase, RuntimeMethodHandle>? ResolveInliningGuard()
    {
        if (Type.GetType("Mono.Runtime") == null) return null;
        try
        {
            var dependency = typeof(Harmony).Assembly.GetReferencedAssemblies()
                .Single(a => a.Name == "MonoMod.RuntimeDetour");
            var assembly = Assembly.Load(dependency);
            var helper = assembly.GetType("MonoMod.RuntimeDetour.DetourHelper", true);
            var platform = helper.GetProperty("Runtime", BindingFlags.Static | BindingFlags.Public)?.GetValue(null);
            var mono = assembly.GetType("MonoMod.RuntimeDetour.Platforms.DetourRuntimeMonoPlatform");
            if (mono == null || platform?.GetType() != mono) return null;
            var guard = AccessTools.DeclaredMethod(mono, "DisableInlining",
                new[] { typeof(MethodBase), typeof(RuntimeMethodHandle) });
            if (guard == null || guard.IsStatic || guard.ReturnType != typeof(void) ||
                PatchOwners.HasAny(guard)) return null;
            return (Action<MethodBase, RuntimeMethodHandle>)Delegate.CreateDelegate(
                typeof(Action<MethodBase, RuntimeMethodHandle>), platform, guard);
        }
        catch (Exception) { return null; }
    }

    private static void Enter(out int __state) => __state = _patchAllDepth++;
    private static void Leave(int __state) => _patchAllDepth = __state;

    private static void EnterClass(Dictionary<Type, MethodInfo>? ___auxilaryMethods, out int __state)
    {
        __state = _classDepth;
        // A cleanup method is entitled to see a build exception synchronously.
        _classDepth = ___auxilaryMethods?.ContainsKey(typeof(HarmonyCleanup)) == true ? 2 : _classDepth + 1;
    }
    private static void LeaveClass(int __state) => _classDepth = __state;

    private static IEnumerable<CodeInstruction> RouteClassBuild(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        var code = instructions.ToList();
        var calls = code.Where(i => i.Calls(_update)).ToArray();
        if (calls.Length == 1 && calls[0].opcode == OpCodes.Call)
        {
            bool manual = __originalMethod == Manual;
            calls[0].operand = AccessTools.DeclaredMethod(typeof(HarmonyBuilds), manual ? nameof(BuildManual) : nameof(BuildClass));
            if (!manual) _rewritten = true;
        }
        return code;
    }

    internal static bool EnterPlugin(UnityEngine.GameObject manager, Type type)
    {
        if (!_batch || _thread != Thread.CurrentThread.ManagedThreadId ||
            !ReferenceEquals(manager, Chainloader.ManagerObject) || !typeof(BepInEx.BaseUnityPlugin).IsAssignableFrom(type))
            return false;
        if (_pluginDepth++ != 0) Flush(false);
        return true;
    }

    internal static void LeavePlugin(bool faulted)
    {
        if (_pluginDepth == 0 || _thread != Thread.CurrentThread.ManagedThreadId) return;
        --_pluginDepth;
        Flush(faulted || !_batch);
    }

    // Only Valheim's managed code. Localization and static initializers are used
    // during registration, even while a single plugin is still being constructed.
    private static bool Eligible(MethodBase method)
    {
        var type = method.DeclaringType;
        return type?.Assembly == typeof(FejdStartup).Assembly && type != typeof(Localization) &&
               !type.IsGenericType && !method.IsGenericMethod && !method.IsAbstract &&
               !(method is ConstructorInfo && method.IsStatic);
    }

    // HarmonyX replaces each array on append. Keep the last observed lists, not
    // the PatchInfo object (which is shared and mutated in place).
    private readonly struct Installed
    {
        internal readonly Patch[] Prefix, Postfix, Finalizer, Transpiler, IL;
        internal Installed(PatchInfo p)
        {
            Prefix = p.prefixes;
            Postfix = p.postfixes;
            Finalizer = p.finalizers;
            Transpiler = p.transpilers;
            IL = p.ilmanipulators;
        }

        internal bool CanAppend(PatchInfo p) =>
            (p.prefixes.Length > Prefix.Length || p.postfixes.Length > Postfix.Length || p.finalizers.Length > Finalizer.Length)
            && Transpiler.Length == p.transpilers.Length && IL.Length == p.ilmanipulators.Length
            && StartsWith(p.transpilers, Transpiler) && StartsWith(p.ilmanipulators, IL)
            && StartsWith(p.prefixes, Prefix) && StartsWith(p.postfixes, Postfix) && StartsWith(p.finalizers, Finalizer);

        internal bool CanRetry(PatchInfo p) =>
            Transpiler.Length == 0 && IL.Length == 0 &&
            ReferenceEquals(p.transpilers, Transpiler) && ReferenceEquals(p.ilmanipulators, IL) &&
            ReferenceEquals(p.prefixes, Prefix) && ReferenceEquals(p.postfixes, Postfix) &&
            ReferenceEquals(p.finalizers, Finalizer);

        private static bool StartsWith(Patch[] current, Patch[] prior)
        {
            if (ReferenceEquals(current, prior)) return true;
            if (prior.Length > current.Length) return false;
            for (int i = 0; i < prior.Length; i++)
                if (!ReferenceEquals(prior[i], current[i])) return false;
            return true;
        }
    }

    // Alongside Unity instance callbacks, these non-component entry points
    // run from Terminal.Awake, active combat, tooltips or incoming RPC dispatch.
    // Other helpers (including static utilities) keep the plugin boundary.
    private static bool LoaderTarget(MethodBase method)
    {
        if (method is not MethodInfo) return false;
        var type = method.DeclaringType;
        if (method.IsStatic)
            return (type == typeof(Terminal) && method.Name == "InitTerminal") ||
                   (type == typeof(ItemDrop.ItemData) && method.Name == "GetTooltip");
        return typeof(UnityEngine.MonoBehaviour).IsAssignableFrom(type) || type == typeof(Attack) ||
               (type == typeof(ZRpc) && method.Name == "HandlePackage") ||
               (type == typeof(ItemDrop.ItemData) && method.Name == "GetTooltip");
    }

    private static MethodInfo? BuildClass(MethodBase original, PatchInfo patchInfo)
    {
        if (_patchAllDepth == 1 && _classDepth == 1 && TryQueue(original, patchInfo)) return null;
        return _build(original, patchInfo);
    }

    // Embedded content managers often register many hooks from a type
    // initializer or a void helper. Only batch a manual registration when the direct caller
    // provably discards every Patch result. A wrapper returned by Harmony
    // is observable, so unknown/inlined callers always use the original build.
    private static MethodInfo? BuildManual(MethodBase original, PatchInfo info)
    {
        if (_batch && _pluginDepth > 0 && !_flushing && _thread == Thread.CurrentThread.ManagedThreadId &&
            Monitor.IsEntered(_locker) && Eligible(original) && LoaderTarget(original) &&
            DiscardsReplacement() && TryQueue(original, info))
        {
            ++_manual;
            return null;
        }
        return _build(original, info);
    }

    private static bool DiscardsReplacement()
    {
        try
        {
            if (PatchOwners.HasForeign(Manual, Hooks.Id)) return false;
            var trace = new StackTrace(false);
            // Require an unbroken Harmony.Patch -> PatchProcessor.Patch path.
            for (int i = 0; i <= 3 && i + 1 < trace.FrameCount; i++)
            {
                var frame = trace.GetFrame(i).GetMethod();
                if (frame?.DeclaringType != typeof(Harmony) || frame.Name != nameof(Harmony.Patch))
                {
                    if (frame?.DeclaringType != null && frame.DeclaringType != typeof(HarmonyBuilds) &&
                        frame.DeclaringType != typeof(PatchProcessor)) return false;
                    continue;
                }
                if (PatchOwners.HasForeign(frame, Hooks.Id)) return false;
                var caller = trace.GetFrame(i + 1).GetMethod();
                if (!(caller is ConstructorInfo && caller.IsStatic) &&
                    !(caller is MethodInfo method && method.ReturnType == typeof(void) &&
                      !method.ContainsGenericParameters && method.GetMethodBody()?.ExceptionHandlingClauses.Count == 0))
                    return false;
                if (caller.DeclaringType == null || caller.Module.Assembly.IsDynamic ||
                    caller.GetPatchInfo() != null) return false;
                if (!Registrations.TryGetValue(caller, out bool discarded))
                    Registrations[caller] = discarded = DiscardsAll(caller);
                return discarded;
            }
        }
        catch (Exception) { /* No readable managed call site. */ }
        return false;
    }

    private static bool DiscardsAll(MethodBase caller)
    {
        var code = PatchProcessor.GetOriginalInstructions(caller);
        bool found = false;
        for (int i = 0; i < code.Count; ++i)
        {
            if (code[i].operand is not MethodInfo m || m.DeclaringType != typeof(Harmony) ||
                m.Name != nameof(Harmony.Patch)) continue;
            if ((code[i].opcode != OpCodes.Call && code[i].opcode != OpCodes.Callvirt) ||
                i + 1 == code.Count || code[i + 1].opcode != OpCodes.Pop) return false;
            found = true;
        }
        return found;
    }

    private static bool TryQueue(MethodBase original, PatchInfo info)
    {
        if (!_batch || _flushing || _thread != Thread.CurrentThread.ManagedThreadId ||
            !Monitor.IsEntered(_locker)) return false;
        bool toLoader = LoaderTarget(original);
        if (!toLoader && _pluginDepth == 0) return false;
        bool first = !Snapshots.TryGetValue(original, out var previous);
        if (first)
        {
            // Only during plugin construction, before the game loop starts.
            // Any IL edit or unknown method shape requires Harmony immediately.
            if (!toLoader || _pluginDepth == 0 || _preventInlining == null || !Eligible(original) ||
                original.ContainsGenericParameters || original.DeclaringType!.IsValueType ||
                info.transpilers.Length != 0 || info.ilmanipulators.Length != 0 ||
                (info.prefixes.Length | info.postfixes.Length | info.finalizers.Length) == 0 ||
                (original.GetMethodImplementationFlags() & (MethodImplAttributes.CodeTypeMask |
                    MethodImplAttributes.InternalCall | MethodImplAttributes.Unmanaged)) != MethodImplAttributes.IL)
                return false;
        }
        else if (!previous.CanAppend(info)) return false;
        if (!CanOwnBuilds())
        {
            _batch = false;
            return false;
        }
        if (first)
        {
            try { _preventInlining!(original, original.MethodHandle); }
            catch (Exception ex)
            {
                _preventInlining = null;
                LoadTimeProfilerPatcher.LogWarning("Restoring immediate first Harmony builds: " + ex.Message);
                return false;
            }
            ++_first;
        }
        Snapshots[original] = new Installed(info);
        if (Pending.Add(original) && !toLoader) PluginPending.Add(original);
        ++_queued;
        return true;
    }

    private struct BuildState
    {
        internal bool Superseded;
        internal long Start;
    }

    private static void Before(MethodBase __0, out BuildState __state)
    {
        __state = default;
        // An ordinary update supersedes pending work even if it fails. Never
        // replay an unpatch or a new transpiler after its caller handled a failure.
        if (Monitor.IsEntered(_locker))
        {
            __state.Superseded = Pending.Remove(__0);
            PluginPending.Remove(__0);
            Snapshots.Remove(__0);
        }
        __state.Start = _measure && _thread == Thread.CurrentThread.ManagedThreadId ? Stopwatch.GetTimestamp() : 0L;
    }

    private static void After(MethodBase __0, PatchInfo __1, MethodInfo? __result, Exception? __exception, BuildState __state)
    {
        if (__exception != null || __result == null)
        {
            if (__state.Superseded)
            {
                _batch = false;
                ++_failures;
                LoadTimeProfilerPatcher.LogError($"Immediate Harmony build superseding deferred registrations failed for {__0}. Batching stopped.");
            }
            return;
        }
        if (__state.Start != 0)
        {
            long ticks = Stopwatch.GetTimestamp() - __state.Start;
            if (!Timings.TryGetValue(__0, out var timing)) Timings[__0] = timing = new Timing();
            if (++timing.Count == 1) timing.First = ticks;
            timing.Total += ticks;
        }
        if (_batch && Monitor.IsEntered(_locker) && Eligible(__0))
            Snapshots[__0] = new Installed(__1);
    }

    private static void Flush(bool all)
    {
        lock (_locker)
        {
            var targets = all ? Pending : PluginPending;
            if (_flushing || targets.Count == 0) return;
            _flushing = true;
            try
            {
                foreach (var method in targets.ToArray())
                {
                    if (!Pending.Remove(method)) continue;
                    PluginPending.Remove(method);
                    try
                    {
                        Apply(method);
                        ++_flushed;
                    }
                    catch (Exception ex)
                    {
                        // Do not edit anyone else's patch list or discard the rest
                        // of this batch. Return to synchronous execution immediately.
                        _batch = false;
                        ++_failures;
                        LoadTimeProfilerPatcher.LogError($"Harmony batch failed for {method.DeclaringType}.{method.Name}: {ex}");
                    }
                }
            }
            finally { _flushing = false; }
        }
    }

    private static void Apply(MethodBase method)
    {
        var current = method.ToPatchInfo();
        var saved = new Installed(current);
        MethodInfo Build() => _build(method, current) ?? throw new InvalidOperationException("Harmony produced no replacement");
        MethodInfo replacement;
        try { replacement = Build(); }
        catch (Exception ex)
        {
            // Stop deferring immediately. Retry only a plain, unchanged build.
            // A transpiler, IL manipulator or nested unpatch must never be replayed.
            _batch = false;
            if (!ReferenceEquals(method.ToPatchInfo(), current) || !saved.CanRetry(current)) throw;
            LoadTimeProfilerPatcher.LogWarning($"Retrying Harmony build for {method.DeclaringType}.{method.Name}: {ex.Message}");
            replacement = Build();
            ++_recovered;
        }
        _register(method, replacement);
    }

    internal static void End()
    {
        if (Targets.Count == 0) return;
        lock (_locker)
        {
            _batch = false;
            Flush(true);
            MemberLookupCache.End();
            _preventInlining = null;
            Registrations.Clear();
            Snapshots.Clear();
            _measure = false;
            _pluginDepth = _patchAllDepth = _classDepth = 0;
            for (int i = Targets.Count - 1; i >= 0; i--)
            {
                try { Hooks.Unpatch(Targets[i], HarmonyPatchType.All, Hooks.Id); }
                catch (Exception ex) { LoadTimeProfilerPatcher.LogWarning("Could not remove Harmony build hook: " + ex.Message); }
            }
            Targets.Clear();
        }
        if (_queued > 0)
            LoadTimeProfilerPatcher.LogInfo($"Harmony batching queued {_queued} updates, flushed {_flushed} methods, failed {_failures}. Manual registrations: {_manual}. First builds deferred: {_first}. Recovered: {_recovered}.");
    }

    private static double Ms(long ticks) => ticks * 1000d / Stopwatch.Frequency;

    internal static void AppendReport(ProfileRows rows)
    {
        if (Timings.Count == 0) return;
        int total = Timings.Values.Sum(t => t.Count);
        long repeats = Timings.Values.Sum(t => t.Total - t.First);
        rows.Fields("harmony", ("count", total), ("rebuilds", total - Timings.Count),
            ("elapsedSeconds", Ms(Timings.Values.Sum(t => t.Total))), ("rebuildSeconds", Ms(repeats)),
            ("queued", _queued), ("flushed", _flushed), ("failed", _failures));
        rows.Table("harmonyBuild", "rebuildSeconds", "elapsedSeconds", "count", "target");
        foreach (var pair in Timings.Where(p => p.Value.Count > 1)
                     .OrderByDescending(p => p.Value.Total - p.Value.First).Take(30))
            rows.Row(Ms(pair.Value.Total - pair.Value.First), Ms(pair.Value.Total), pair.Value.Count,
                pair.Key.DeclaringType?.FullName + "." + pair.Key);
        Timings.Clear();
    }
}

// Read HarmonyX's live lists, without allocating a Patches snapshot and owner
// set on each registration. Never cache a decision across another mod's edit.
internal static class PatchOwners
{
    internal static bool HasAny(MethodBase target) => target.GetPatchInfo() is { } info &&
        (info.prefixes.Length | info.postfixes.Length | info.transpilers.Length |
         info.finalizers.Length | info.ilmanipulators.Length) != 0;

    internal static bool Contains(MethodBase target, string owner) => Check(target.GetPatchInfo(), owner, true);
    internal static bool HasForeign(MethodBase target, string allowed) => Check(target.GetPatchInfo(), allowed, false);

    private static bool Check(PatchInfo? info, string owner, bool match)
    {
        if (info == null) return false;
        return Any(info.prefixes) || Any(info.postfixes) || Any(info.transpilers) ||
               Any(info.finalizers) || Any(info.ilmanipulators);

        bool Any(Patch[] entries)
        {
            foreach (var entry in entries)
                if ((entry.owner == owner) == match) return true;
            return false;
        }
    }
}
