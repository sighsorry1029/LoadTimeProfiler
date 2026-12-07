#if DEBUG
using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;

namespace LoadTimeProfiler;

// Measure synchronous bodies, never Update polling loops or
// iterator factories. These inclusive timings can overlap lifecycle and child rows.
internal static class ReferenceProbes
{
    private static readonly (string Type, string Method, int Arguments)[] Targets =
    {
        ("BossRules.AltarReferenceGenerator", "BuildReferenceConfigurationContent", 3),
        ("CreatureManager.CreatureDomainManager", "CaptureReferenceConfigurationFilesIfNeeded", 0),
        ("DataForge.GeneratedArtifactWriter", "TryWriteReferenceIfReady", 8),
        ("DataForge.ItemOverrideManager", "BuildReferenceArtifactContent", 0),
        ("DataForge.RecipeOverrideManager", "BuildReferenceArtifactContent", 0),
        ("DataForge.PieceOverrideManager", "BuildReferenceArtifactContent", 0),
        ("DataForge.StatusEffectOverrideManager", "BuildReferenceArtifactContent", 0),
        ("DropNSpawn.CharacterDropManager", "EnsureReferenceArtifactsUpToDate", 0),
        ("DropNSpawn.ObjectDropManager", "EnsureReferenceArtifactsUpToDate", 1),
        ("DropNSpawn.SpawnSystemManager", "EnsureReferenceArtifactsUpToDate", 0),
        ("DropNSpawn.SpawnerManager", "EnsureReferenceArtifactsUpToDate", 1),
        ("DropNSpawn.EventManager", "EnsureReferenceConfigurationFileUpToDateLocked", 0),
        ("DropNSpawn.ReferenceRefreshSupport", "ShouldSkipAutoUpdate", 4),
        ("HarnessPrefabs.PrefabRuleStore", "BuildReferenceContent", 2),
        ("LevelNStat.ItemCatalogRuntime", "Build", 3),
        ("LevelNStat.ItemCatalogRuntime", "WriteSnapshot", 0),
        ("LevelNStat.MobCatalogRuntime", "RefreshCatalog", 3),
        ("LevelNStat.MobCatalogRuntime", "WriteSnapshot", 0),
        ("YouAreNotWorthy.RestrictionEvaluator", "BuildResolver", 2),
        ("YouAreNotWorthy.ItemReferenceWriter", "TryWriteIfNeededWithResult", 0)
    };

    private static readonly Harmony Hooks = new(LoadTimeProfilerPatcher.ModGUID + ".reference-timing");
    private static MethodInfo? _patchAll;

    // Only the explicit Assembly overload. Leave caller-sensitive parameterless
    // PatchAll alone and remove our own timing hooks at the Chainloader boundary.
    internal static void BeginStartup()
    {
        try
        {
            _patchAll = typeof(Harmony).GetMethod(nameof(Harmony.PatchAll), new[] { typeof(Assembly) });
            if (_patchAll != null)
                Hooks.Patch(_patchAll, prefix: new HarmonyMethod(typeof(ReferenceProbes), nameof(Begin)),
                    finalizer: new HarmonyMethod(typeof(ReferenceProbes), nameof(PatchAllEnd)));
        }
        catch (Exception ex) { ProfilerLog.WriteWarning("PatchAll timing unavailable: " + ex.Message); }
    }

    internal static void EndStartup()
    {
        if (_patchAll == null) return;
        try { Hooks.Unpatch(_patchAll, HarmonyPatchType.All, Hooks.Id); }
        catch (Exception ex) { ProfilerLog.WriteWarning("PatchAll timing cleanup failed: " + ex.Message); }
        finally { _patchAll = null; }
    }

    private static void PatchAllEnd(Harmony __instance, (long Session, long Start) __state, Exception? __exception)
    {
        if (__state.Session == 0 || __instance == null) return;
        WorkTiming.Record(__state.Session, __instance.Id, "Harmony.PatchAll(Assembly)", Elapsed(__state.Start),
            __exception == null ? "returned" : "exception");
    }

    internal static void Install()
    {
        long session = WorkTiming.CurrentSession;
        long start = Stopwatch.GetTimestamp();
        int installed = 0;
        foreach (var assembly in Chainloader.PluginInfos.Values.Where(p => p.Instance != null)
                     .Select(p => p.Instance.GetType().Assembly).Distinct())
        {
            string name = assembly.GetName().Name;
            foreach (var target in Targets)
            {
                if (!target.Type.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var type = assembly.GetType(target.Type);
                    var method = type?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic |
                                                  BindingFlags.DeclaredOnly)
                        .SingleOrDefault(m => m.Name == target.Method && !m.ContainsGenericParameters &&
                                              m.GetParameters().Length == target.Arguments);
                    bool skipDecision = target.Method == "ShouldSkipAutoUpdate";
                    if (method == null || method.GetMethodBody() == null ||
                        typeof(System.Collections.IEnumerator).IsAssignableFrom(method.ReturnType) ||
                        (skipDecision && (method.ReturnType != typeof(bool) ||
                            method.GetParameters().Any(p => p.ParameterType != typeof(string)))))
                    {
                        ProfilerLog.WriteLine($"Reference timing unavailable: {target.Type}.{target.Method}");
                        continue;
                    }
                    Hooks.Patch(method,
                        prefix: new HarmonyMethod(typeof(ReferenceProbes), nameof(Begin)),
                        finalizer: new HarmonyMethod(typeof(ReferenceProbes), skipDecision ? nameof(Decision) : nameof(End)));
                    installed++;
                }
                catch (Exception ex)
                {
                    ProfilerLog.WriteWarning($"Skipped timing {target.Type}.{target.Method}: {ex.Message}");
                }
            }
        }
        double elapsed = Elapsed(start);
        WorkTiming.Record(session, LoadTimeProfilerPatcher.ModGUID, "reference hook setup", elapsed, "setup");
        ProfilerLog.WriteLine($"Reference timing hooks installed={installed}");
    }

    private static double Elapsed(long start) => (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;

    private static void Begin(out (long Session, long Start) __state)
    {
        long id = WorkTiming.CurrentSession;
        __state = (id, id == 0 ? 0 : Stopwatch.GetTimestamp());
    }

    private static void End(MethodBase __originalMethod, (long Session, long Start) __state, Exception? __exception)
    {
        if (__state.Session == 0) return;
        var type = __originalMethod.DeclaringType!;
        WorkTiming.Record(__state.Session, type.Namespace!, type.Name + "." + __originalMethod.Name,
            Elapsed(__state.Start), __exception == null ? "returned" : "exception");
    }

    private static void Decision((long Session, long Start) __state, bool __result, Exception? __exception)
    {
        if (__state.Session == 0) return;
        // A false decision can have several causes. Do not infer a disk miss.
        WorkTiming.Record(__state.Session, "DropNSpawn", "ReferenceRefreshSupport.ShouldSkipAutoUpdate",
            Elapsed(__state.Start), __exception != null ? "exception" : __result ? "reuse" : "not reused");
    }
}
#endif
