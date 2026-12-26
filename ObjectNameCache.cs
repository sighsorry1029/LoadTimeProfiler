using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoadTimeProfiler;

// Share names only within one synchronous registration or spawn call. In particular,
// never keep a name across Unity frames, between world loads, or on worker threads.
internal static class ObjectNameCache
{
    private static readonly Harmony Hooks = new(LoadTimeProfilerPatcher.ModGUID + ".object-names");
    private static Func<Object, string> _native = null!;
    private static MethodInfo _read = null!;
    private static MethodInfo[] _methods = Array.Empty<MethodInfo>();
    private static bool _redirected;

    private const int IndexBits = 16, Ways = 4;
    [ThreadStatic] private static Scope? _scope;
    private sealed class Scope
    {
        internal readonly (GameObject? Target, string? Name)[] Entries = new (GameObject?, string?)[1 << IndexBits];
        internal bool World;
        internal int Depth, Hits, Misses, Collisions, Evictions;
    }

    internal static void Begin(bool world)
    {
        if (_scope != null) return;
        try
        {
            var property = typeof(Object).GetProperty(nameof(Object.name));
            var getter = property.GetMethod;
            var setter = property.SetMethod;
            _read = AccessTools.DeclaredMethod(typeof(Object), "GetName", Type.EmptyTypes);
            var write = AccessTools.DeclaredMethod(typeof(Object), "SetName", new[] { typeof(string) });
            _methods = new[] { getter, setter, _read, write };
            if (_methods.Any(m => m == null || m.IsStatic) || _read.ReturnType != typeof(string) ||
                write.ReturnType != typeof(void) || HasConflict())
                throw new NotSupportedException("Unity object name methods have changed or are already patched.");

            _native = (Func<Object, string>)Delegate.CreateDelegate(typeof(Func<Object, string>), _read);
            _redirected = false;
            _scope = new Scope { World = world };
            // Watch the native bridge, including renames through Transform or any other Component.
            Hooks.Patch(write, prefix: new HarmonyMethod(typeof(ObjectNameCache), nameof(Invalidate)));
            Hooks.Patch(getter, transpiler: new HarmonyMethod(typeof(ObjectNameCache), nameof(Redirect)));
            if (!_redirected) throw new NotSupportedException("Unrecognized Unity name getter.");
        }
        catch (Exception ex)
        {
            End();
            LoadTimeProfilerPatcher.LogWarning("Object name cache unavailable. " + ex.GetBaseException().Message);
        }
    }

    private static bool HasConflict() =>
        _methods.Any(m => PatchOwners.HasForeign(m, Hooks.Id));

    private static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        // Unity's debug getter stores the result in a local before returning it.
        // Preserve that control flow and replace only its unique managed bridge call.
        int index = code.FindIndex(c => c.Calls(_read));
        if (index > 0 && code[index - 1].IsLdarg(0) && code[index].opcode == OpCodes.Call &&
            code.Count(c => c.Calls(_read)) == 1 && code.All(c => c.blocks.Count == 0))
        {
            code[index].operand = AccessTools.DeclaredMethod(typeof(ObjectNameCache), nameof(Read));
            _redirected = true;
        }
        return code;
    }

    internal static void Enter()
    {
        if (_scope is not { } scope) return;
        if (scope.Depth == 0)
        {
            try
            {
                if (HasConflict() || _methods[3].GetPatchInfo()?.prefixes.Length is not (> 0))
                {
                    End();
                    return;
                }
            }
            catch (Exception ex)
            {
                End();
                LoadTimeProfilerPatcher.LogWarning("Object name hooks could not be verified. " + ex.Message);
                return;
            }
        }
        ++scope.Depth;
    }

    internal static void Exit()
    {
        if (_scope is { Depth: > 0 } scope && --scope.Depth == 0)
            Array.Clear(scope.Entries, 0, scope.Entries.Length);
    }

    // Unity hands out runs of even IDs. Use high product bits to spread those
    // runs over four-entry buckets without increasing the table's footprint.
    private static int FirstSlot(int id) =>
        (int)(unchecked((uint)id * 2654435769u) >> (32 - IndexBits)) & ~(Ways - 1);

    private static string Read(Object obj)
    {
        if (_scope is not { Depth: > 0 } scope || obj is not GameObject target) return _native(obj);
        int id = target.GetInstanceID();
        if (id == 0) return _native(obj); // A destroyed wrapper must still use Unity's normal exception path.
        var entries = scope.Entries;
        int first = FirstSlot(id), slot = first;
        while (true)
        {
            ref var entry = ref entries[slot];
            if (ReferenceEquals(entry.Target, target))
            {
                ++scope.Hits;
                return entry.Name!;
            }
            if (entry.Target is null) break;
            if (slot == first) ++scope.Collisions;
            if (++slot == first + Ways)
            {
                slot = first + (scope.Evictions++ & (Ways - 1));
                break;
            }
        }
        var name = _native(obj);
        ++scope.Misses;
        entries[slot] = (target, name);
        return name;
    }

    private static void Invalidate(Object __instance)
    {
        if (_scope is not { Depth: > 0 } scope) return;
        if (__instance is Component component && component) __instance = component.gameObject;
        // A bucket stays packed, and a rename invalidates all wrappers for that ID.
        if (__instance is GameObject go)
            Array.Clear(scope.Entries, FirstSlot(go.GetInstanceID()), Ways);
    }

    internal static void End(bool worldOnly = false)
    {
        if (_scope is not { } scope || worldOnly && !scope.World) return;
        _scope = null;
        foreach (var method in new[] { _methods[0], _methods[3] })
        {
            try { Hooks.Unpatch(method, HarmonyPatchType.All, Hooks.Id); }
            catch (Exception ex) { LoadTimeProfilerPatcher.LogWarning("Object name cache cleanup failed. " + ex.Message); }
        }
        if (LoadTimeProfilerPatcher.ProfilingEnabled || Environment.GetEnvironmentVariable("LOADTIMEPROFILER_NAME_STATS") == "1")
            LoadTimeProfilerPatcher.LogInfo($"Object name cache ({(scope.World ? "world" : "startup")}): {scope.Hits} hits, {scope.Misses} misses, {scope.Collisions} first-slot collisions, {scope.Evictions} evictions.");
    }
}
