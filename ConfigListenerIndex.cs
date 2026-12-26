using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Configuration;
using HarmonyLib;
using HarmonyLib.Public.Patching;

namespace LoadTimeProfiler;

// Keep BepInEx's event, subscriptions, Save, exception handling and dispatch loop.
// Only narrow the loop's immutable delegate snapshot during startup.
internal static class ConfigListenerIndex
{
    private const string Owner = LoadTimeProfilerPatcher.ModGUID + ".config-listeners";
    private static readonly Harmony Hooks = new(Owner);
    [ThreadStatic] private static Scope? _scope;

    internal static bool IsDispatcher(MethodBase method) =>
        _scope is { DispatchReady: true } scope &&
        (method == scope.Dispatch ||
         method.Name.IndexOf("BepInEx.Configuration.ConfigFile::OnSettingChanged", StringComparison.Ordinal) >= 0);

    private sealed class Scope
    {
        internal readonly Dictionary<ConfigFile, Listeners> Files = new();
        internal readonly Dictionary<MethodInfo, bool> Identities = new();
        internal readonly MethodInfo Add, Dispatch, Changed;
        internal bool AddReady, DispatchReady;
        internal long Skipped;
        internal Scope(MethodInfo add, MethodInfo dispatch, MethodInfo changed)
        {
            Add = add;
            Dispatch = dispatch;
            Changed = changed;
        }
    }

    private sealed class Listeners
    {
        internal Delegate? Snapshot;
        private readonly List<Delegate> _general = new();
        private readonly Dictionary<ConfigEntryBase, (int Position, Delegate Handler)> _specific = new();
        private readonly Dictionary<MethodInfo, bool> _forwarders = new();

        internal void Append(Delegate addition, Scope scope)
        {
            foreach (var listener in addition.GetInvocationList())
            {
                if (listener.Target is ConfigEntryBase entry && listener.Method.DeclaringType == entry.GetType() &&
                    !_specific.ContainsKey(entry))
                {
                    var method = listener.Method;
                    if (!_forwarders.TryGetValue(method, out var verified))
                    {
                        // Read each generic forwarder's IL once per startup.
                        // Select still checks for later patches before every dispatch.
                        if (!scope.Identities.TryGetValue(method, out verified))
                            scope.Identities[method] = verified = ChecksIdentity(method, scope.Changed);
                        _forwarders[method] = verified;
                    }
                    if (verified)
                    {
                        _specific.Add(entry, (_general.Count, listener));
                        continue;
                    }
                }
                // Includes repeated subscriptions. They still run in original order.
                _general.Add(listener);
            }
        }

        internal Delegate[] Select(Scope scope, Delegate original, ConfigEntryBase changed)
        {
            if (_specific.Count == 0) return original.GetInvocationList();
            foreach (var pair in _forwarders)
                if (pair.Value && !Clean(pair.Key)) return original.GetInvocationList();

            if (!_specific.TryGetValue(changed, out var match))
            {
                scope.Skipped += _specific.Count;
                return _general.ToArray();
            }
            var result = new Delegate[_general.Count + 1];
            _general.CopyTo(0, result, 0, match.Position);
            result[match.Position] = match.Handler;
            _general.CopyTo(match.Position, result, match.Position + 1, _general.Count - match.Position);
            scope.Skipped += _specific.Count - 1;
            return result;
        }
    }

    // Only the built-in forwarder that returns immediately unless the same
    // entry changed can be excluded. Other listeners are always observable.
    private static bool ChecksIdentity(MethodInfo method, MethodInfo getter)
    {
        var type = method.DeclaringType;
        if (type == null || !type.IsGenericType || type.GetGenericTypeDefinition() != typeof(ConfigEntry<>) ||
            method.IsStatic || method.ReturnType != typeof(void) || !Clean(method)) return false;
        var code = PatchProcessor.GetOriginalInstructions(method);
        return code.Count > 4 && code[0].IsLdarg(2) && code[1].Calls(getter) && code[2].IsLdarg(0) &&
            (code[3].opcode == OpCodes.Bne_Un_S || code[3].opcode == OpCodes.Bne_Un) &&
            code[3].operand is Label label && code.Any(c => c.opcode == OpCodes.Ret && c.labels.Contains(label));
    }

    private static bool Clean(MethodInfo method)
    {
        var info = method.GetPatchInfo();
        return info == null || (info.prefixes.Length == 0 && info.postfixes.Length == 0 &&
            info.finalizers.Length == 0 && info.ilmanipulators.Length == 0 &&
            (info.transpilers.Length == 0 || (info.transpilers.Length == 1 && info.transpilers[0].owner == Owner)));
    }

    internal static void Begin()
    {
        if (_scope != null) return;
        try
        {
            var add = typeof(ConfigFile).GetEvent(nameof(ConfigFile.SettingChanged)).GetAddMethod();
            var dispatch = AccessTools.DeclaredMethod(typeof(ConfigFile), "OnSettingChanged",
                new[] { typeof(object), typeof(ConfigEntryBase) });
            var getter = typeof(SettingChangedEventArgs).GetProperty(nameof(SettingChangedEventArgs.ChangedSetting)).GetMethod;
            if (dispatch == null || dispatch.IsStatic || !Clean(add) || !Clean(dispatch) || !Clean(getter)) return;
            var body = PatchProcessor.GetOriginalInstructions(getter);
            if (body.Count != 3 || !body[0].IsLdarg(0) || body[1].opcode != OpCodes.Ldfld ||
                body[2].opcode != OpCodes.Ret) return;
            var scope = _scope = new Scope(add, dispatch, getter);
            var hook = new HarmonyMethod(typeof(ConfigListenerIndex), nameof(Redirect));
            Hooks.Patch(add, transpiler: hook);
            Hooks.Patch(dispatch, transpiler: hook);
            if (!scope.AddReady || !scope.DispatchReady)
            {
                End();
                LoadTimeProfilerPatcher.LogWarning("Config listener index skipped because BepInEx dispatch changed.");
            }
        }
        catch (Exception ex)
        {
            End();
            LoadTimeProfilerPatcher.LogWarning("Config listener index unavailable. " + ex.GetBaseException().Message);
        }
    }

    internal static void End()
    {
        var scope = _scope;
        if (scope == null) return;
        _scope = null;
        foreach (var target in new[] { scope.Dispatch, scope.Add })
        {
            try { Hooks.Unpatch(target, HarmonyPatchType.Transpiler, Owner); }
            catch (Exception ex) { LoadTimeProfilerPatcher.LogWarning("Config listener cleanup failed. " + ex.Message); }
        }
        if (scope.Skipped > 0)
            LoadTimeProfilerPatcher.LogInfo($"Config listener index skipped {scope.Skipped} unrelated entry callbacks.");
    }

    private static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        var scope = _scope;
        if (scope == null) return instructions;
        bool add = __originalMethod == scope.Add;
        var original = add ? typeof(Delegate).GetMethod(nameof(Delegate.Combine), new[] { typeof(Delegate), typeof(Delegate) })
            : typeof(Delegate).GetMethod(nameof(Delegate.GetInvocationList), Type.EmptyTypes);
        var code = instructions.ToList();
        int at = code.FindIndex(c => c.Calls(original));
        if (at < 0 || code.Count(c => c.Calls(original)) != 1 || code[at].blocks.Count != 0 ||
            code[at].labels.Count != 0 || !Clean(add ? scope.Add : scope.Dispatch)) return code;
        if (!add && (at < 4 || code[at - 3].opcode != OpCodes.Newobj ||
            code[at - 3].operand is not ConstructorInfo ctor || ctor.DeclaringType != typeof(SettingChangedEventArgs) ||
            code[at - 2].opcode != OpCodes.Stloc_1)) return code;
        code[at] = new CodeInstruction(OpCodes.Ldarg_0);
        if (!add) code.Insert(++at, new CodeInstruction(OpCodes.Ldloc_1));
        code.Insert(at + 1, new CodeInstruction(OpCodes.Call,
            AccessTools.DeclaredMethod(typeof(ConfigListenerIndex), add ? nameof(Combine) : nameof(Select))));
        if (add) scope.AddReady = true;
        else scope.DispatchReady = true;
        return code;
    }

    private static Delegate? Combine(Delegate? previous, Delegate? added, ConfigFile file)
    {
        // The original CompareExchange still decides whether this append wins.
        var combined = Delegate.Combine(previous, added);
        if (_scope is { } scope && added != null && file.GetType() == typeof(ConfigFile))
        {
            try
            {
                if (!scope.Files.TryGetValue(file, out var list) || !ReferenceEquals(previous, list.Snapshot))
                {
                    list = scope.Files[file] = new Listeners();
                    if (previous != null) list.Append(previous, scope);
                }
                list.Append(added, scope);
                list.Snapshot = combined;
            }
            catch (Exception) { scope.Files.Remove(file); }
        }
        return combined;
    }

    private static Delegate[] Select(Delegate listeners, ConfigFile file, SettingChangedEventArgs args)
    {
        var scope = _scope;
        if (scope != null && file.GetType() == typeof(ConfigFile) &&
            scope.Files.TryGetValue(file, out var list) && ReferenceEquals(listeners, list.Snapshot))
        {
            try
            {
                if (Clean(scope.Add) && Clean(scope.Dispatch) && Clean(scope.Changed))
                    return list.Select(scope, listeners, args.ChangedSetting);
            }
            catch (Exception) { scope.Files.Remove(file); }
        }
        // Removal, foreign-thread registration or a different snapshot.
        return listeners.GetInvocationList();
    }
}
