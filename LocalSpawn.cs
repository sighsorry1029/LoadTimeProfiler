extern alias ValheimUtils;
using Vector2s = ValheimUtils::Vector2s;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using UnityEngine;

namespace LoadTimeProfiler;

// The original logout branch owns the area check, terrain query, profile and result.
internal static class LocalSpawn
{
    private const float VanillaWait = 8f, MinimumWait = 2f, ProbeInterval = 0.25f;
    private const string Owner = LoadTimeProfilerPatcher.ModGUID + ".local-spawn";
    private static Scope? _scope;

    private sealed class Scope
    {
        internal readonly Harmony Hooks = new(Owner);
        internal readonly MethodInfo Target = AccessTools.DeclaredMethod(typeof(Game), "FindSpawnPoint",
            new[] { typeof(Vector3).MakeByRefType(), typeof(bool).MakeByRefType(), typeof(float) });
        internal readonly MethodInfo Ground = AccessTools.DeclaredMethod(typeof(ZoneSystem), "GetGroundHeight",
            new[] { typeof(Vector3), typeof(float).MakeByRefType() });
        internal readonly MethodInfo Area = AccessTools.DeclaredMethod(typeof(ZNetScene), nameof(ZNetScene.IsAreaReady),
            new[] { typeof(Vector3) });
        internal PatchInfo[] Guards = Array.Empty<PatchInfo>();
        internal bool Wired, Disabled, Sampled;
        internal float NextProbe = MinimumWait, Height, EarlyAt;
        internal Vector3 Point;
        internal int Frame;
        internal MethodInfo? ZoneUpdate;
        internal PatchInfo? UpdateInfo;
        internal Func<ZoneSystem, Vector3, bool>? LoadZone;
        internal PatchInfo[] ZoneGuards = Array.Empty<PatchInfo>();
        internal int LogoutFrame = -1, ExtraZones;
        internal Vector3 LogoutPoint;
    }

    internal static void Begin()
    {
        if (_scope != null || LoadTimeProfilerPatcher.IsDedicatedServer) return;
        try
        {
            var scope = new Scope();
            if (scope.Target == null || scope.Target.IsStatic || scope.Target.ReturnType != typeof(bool) ||
                scope.Area == null || scope.Ground == null) return;
            // Only the last three methods are invoked by our extra probes. IsAreaReady
            // remains exclusively in the original branch, including all its mod checks.
            scope.Guards = new[] { scope.Target, scope.Ground,
                AccessTools.DeclaredMethod(typeof(ZoneSystem), nameof(ZoneSystem.IsActiveAreaLoaded), Type.EmptyTypes),
                AccessTools.DeclaredMethod(typeof(ZoneSystem), nameof(ZoneSystem.IsZoneLoaded), new[] { typeof(Vector3) })
            }.Select(m => m.ToPatchInfo()).ToArray();
            if (!Compatible(scope, installed: false))
            {
                LoadTimeProfilerPatcher.LogInfo("Local spawn kept the original wait because another mod patches spawn or readiness.");
                return;
            }
            _scope = scope;
            scope.Hooks.Patch(scope.Target, transpiler: new HarmonyMethod(typeof(LocalSpawn), nameof(Rewrite)));
            if (!scope.Wired || !Compatible(scope, installed: true))
            {
                End();
                LoadTimeProfilerPatcher.LogWarning("Local spawn kept the original wait because the logout-point checks changed.");
                return;
            }
            TryEnableZoneLoading(scope);
        }
        catch (Exception ex)
        {
            End();
            LoadTimeProfilerPatcher.LogWarning("Local spawn unavailable. " + ex.GetBaseException().Message);
        }
    }

    internal static void End()
    {
        var scope = _scope;
        if (scope == null) return;
        _scope = null;
        try { scope.Hooks.Unpatch(scope.Target, HarmonyPatchType.Transpiler, Owner); }
        catch (Exception ex) { LoadTimeProfilerPatcher.LogWarning("Local spawn cleanup failed. " + ex.GetBaseException().Message); }
        if (scope.ZoneUpdate != null)
        {
            try { scope.Hooks.Unpatch(scope.ZoneUpdate, HarmonyPatchType.Postfix, Owner); }
            catch (Exception ex) { LoadTimeProfilerPatcher.LogWarning("Local zone cleanup failed. " + ex.GetBaseException().Message); }
        }
        if (scope.ExtraZones > 0)
            LoadTimeProfilerPatcher.LogInfo($"Loaded {scope.ExtraZones} existing local zones between normal updates.");
        if (scope.EarlyAt > 0f && Player.m_localPlayer)
            LoadTimeProfilerPatcher.LogInfo($"Local logout-point spawn completed at {scope.EarlyAt:F2} of {VanillaWait:F2} game seconds.");
    }

    // Use otherwise idle updates for one already-generated local zone. Never advance
    // the game's timer: TTL, ghost generation and object spawning keep their cadence.
    private static void TryEnableZoneLoading(Scope scope)
    {
        try
        {
            var update = AccessTools.DeclaredMethod(typeof(ZoneSystem), "Update", Type.EmptyTypes);
            var create = AccessTools.DeclaredMethod(typeof(ZoneSystem), "CreateLocalZones", new[] { typeof(Vector3) });
            if (update == null || create == null || create.IsStatic || create.ReturnType != typeof(bool)) return;
            scope.UpdateInfo = update.ToPatchInfo();
            if (scope.UpdateInfo.transpilers.Length != 0 || scope.UpdateInfo.ilmanipulators.Length != 0) return;
            scope.ZoneGuards = new[] { create, AccessTools.DeclaredMethod(typeof(ZoneSystem), "PokeLocalZone"),
                AccessTools.DeclaredMethod(typeof(ZoneSystem), "IsZoneGenerated"),
                AccessTools.DeclaredMethod(typeof(ZoneSystem), nameof(ZoneSystem.GetZone)),
                AccessTools.DeclaredMethod(typeof(ZoneSystem), nameof(ZoneSystem.GetZonePos)),
                AccessTools.DeclaredMethod(typeof(ZoneSystem), nameof(ZoneSystem.ZonesWithinRadius)),
                AccessTools.DeclaredMethod(typeof(ZoneSystem), "SpawnZone") }.Select(m => m.ToPatchInfo()).ToArray();
            if (!CanLoadZones(scope.ZoneGuards)) return;
            scope.LoadZone = (Func<ZoneSystem, Vector3, bool>)Delegate.CreateDelegate(typeof(Func<ZoneSystem, Vector3, bool>), create);
            scope.ZoneUpdate = update;
            scope.Hooks.Patch(update, postfix: new HarmonyMethod(typeof(LocalSpawn), nameof(LoadExistingZone)));
        }
        catch (Exception ex)
        {
            scope.LoadZone = null;
            LoadTimeProfilerPatcher.LogWarning("Keeping normal zone loading. " + ex.GetBaseException().Message);
        }
    }

    private static bool CanLoadZones(PatchInfo[] guards)
    {
        foreach (var info in guards)
            if (info.prefixes.Length != 0 || info.postfixes.Length != 0 || info.transpilers.Length != 0 ||
                info.finalizers.Length != 0 || info.ilmanipulators.Length != 0) return false;
        return true;
    }

    private static void LoadExistingZone(ZoneSystem __instance, bool __runOriginal, float ___m_updateTimer,
        HashSet<Vector2s> ___m_generatedZones, SimulationDistance ___m_simulationDistance)
    {
        var scope = _scope;
        if (scope == null || scope.Disabled || scope.LoadZone == null || !__runOriginal ||
            scope.LogoutFrame != Time.frameCount || !(___m_updateTimer > 0f && ___m_updateTimer <= 0.1f)) return;
        scope.LogoutFrame = -1;
        try
        {
            var net = ZNet.instance;
            var game = Game.instance;
            var point = scope.LogoutPoint;
            if (!net || !net.IsServer() || net.IsDedicated() || ZNet.IsOpenServer() || net.GetPeers().Count != 0 ||
                ZNet.m_loadError || ZNet.GetConnectionStatus() != ZNet.ConnectionStatus.Connected ||
                !game || !game.WaitingForRespawn() || game.InIntro(true) || Player.m_localPlayer ||
                !net.GetReferencePosition().Equals(point) || scope.UpdateInfo == null ||
                scope.UpdateInfo.transpilers.Length != 0 || scope.UpdateInfo.ilmanipulators.Length != 0 ||
                !ReferenceEquals(__instance, ZoneSystem.instance) || !__instance.LocationsGenerated ||
                !Compatible(scope, installed: true) || !CanLoadZones(scope.ZoneGuards) || __instance.IsActiveAreaLoaded()) return;
            var profile = game.GetPlayerProfile();
            if (profile.m_firstSpawn || !profile.HaveLogoutPoint() || !profile.GetLogoutPoint().Equals(point)) return;

            // CreateLocalZones may try more than one tile. If any could trigger
            // generation, leave the entire pass to the original update.
            var center = ZoneSystem.GetZone(point);
            int radius = ___m_simulationDistance.NearSimulationDistance;
            if (radius < 0 || radius > 8) return;
            for (int y = center.y - radius; y <= center.y + radius; ++y)
            for (int x = center.x - radius; x <= center.x + radius; ++x)
            {
                var zone = new Vector2s(x, y);
                if ((___m_simulationDistance.IsClassic || __instance.ZonesWithinRadius(center, zone, radius)) &&
                    !___m_generatedZones.Contains(zone)) return;
            }
            if (scope.LoadZone(__instance, point)) ++scope.ExtraZones;
        }
        catch (Exception ex)
        {
            scope.LoadZone = null;
            LoadTimeProfilerPatcher.LogWarning("Stopped early zone loading. " + ex.GetBaseException().Message);
        }
    }

    private static bool Compatible(Scope scope, bool installed)
    {
        for (int i = 0; i < scope.Guards.Length; i++)
        {
            var info = scope.Guards[i];
            // A prefix that owns a special spawn can still skip the entire original
            // method. Never interfere with it or rewrite the result it supplies.
            if (i != 0 && (info.prefixes.Length != 0 || info.postfixes.Length != 0)) return false;
            if (info.finalizers.Length != 0 || info.ilmanipulators.Length != 0) return false;
            if (i == 0 && installed)
            {
                if (info.transpilers.Length != 1 || info.transpilers[0].owner != Owner) return false;
            }
            else if (info.transpilers.Length != 0) return false;
        }
        return true;
    }

    private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
    {
        var scope = _scope;
        if (scope == null || !Compatible(scope, installed: true)) return instructions;
        var code = instructions.ToList();
        var first = AccessTools.DeclaredField(typeof(Game), "m_firstSpawn");
        var duration = AccessTools.DeclaredField(typeof(Game), nameof(Game.m_respawnLoadDuration));
        int i = code.FindIndex(c => c.LoadsField(duration));
        // Verify the 1.0.32 logout branch. The second load belongs to the bed path.
        if (first == null || first.IsStatic || first.FieldType != typeof(bool) ||
            i != 26 || code.Count <= i + 10 || code.Count(c => c.LoadsField(duration)) != 2 ||
            !code[10].LoadsField(AccessTools.DeclaredField(typeof(Game), "m_respawnAfterDeath")) ||
            code[11].opcode != OpCodes.Brtrue || code[15].opcode != OpCodes.Brfalse ||
            !code[14].Calls(AccessTools.DeclaredMethod(typeof(PlayerProfile), nameof(PlayerProfile.HaveLogoutPoint))) ||
            !code[18].Calls(AccessTools.DeclaredMethod(typeof(PlayerProfile), nameof(PlayerProfile.GetLogoutPoint))) ||
            code[19].opcode != OpCodes.Stloc_1 || code[21].opcode != OpCodes.Ldloc_1 ||
            !code[22].Calls(AccessTools.DeclaredMethod(typeof(ZNet), nameof(ZNet.SetReferencePosition))) ||
            !code[23].IsLdarg(0) || !code[24].LoadsField(AccessTools.DeclaredField(typeof(Game), "m_respawnWait")) ||
            !code[25].IsLdarg(0) || code[27].opcode != OpCodes.Ble_Un || code[29].opcode != OpCodes.Ldloc_1 ||
            !code[30].Calls(scope.Area) || code[31].opcode != OpCodes.Brfalse ||
            code[27].operand is not Label waitExit || code[31].operand is not Label areaExit ||
            !code.Any(c => c.labels.Contains(waitExit) && c.labels.Contains(areaExit)) ||
            code[33].opcode != OpCodes.Ldloc_1 ||
            !code[35].Calls(scope.Ground) || (code[36].opcode != OpCodes.Brtrue_S && code[36].opcode != OpCodes.Brtrue) ||
            code.Skip(23).Take(5).Any(c => c.labels.Count != 0 || c.blocks.Count != 0)) return code;

        // Leave the original wait on the stack for ble.un. Pass a copy to the helper.
        code.InsertRange(i + 1, new[] {
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldfld, first), new CodeInstruction(OpCodes.Ldloc_1),
            new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(LocalSpawn), nameof(Duration)))
        });
        code.Insert(i - 1, new CodeInstruction(OpCodes.Dup));
        scope.Wired = true;
        return code;
    }

    private static bool CanProbe(float waited, float original, bool firstSpawn, float nextProbe) =>
        firstSpawn && original == VanillaWait && waited >= nextProbe && waited < original;

    private static float Duration(float waited, float original, Game game, bool firstSpawn, Vector3 point)
    {
        var scope = _scope;
        if (scope == null || scope.Disabled) return original;
        scope.EarlyAt = 0f;
        if (scope.LoadZone != null && firstSpawn && original == VanillaWait && waited < original)
        {
            scope.LogoutFrame = Time.frameCount;
            scope.LogoutPoint = point;
        }
        if (!CanProbe(waited, original, firstSpawn, scope.NextProbe)) return original;
        scope.NextProbe = waited + ProbeInterval;
        try
        {
            ZNet net = ZNet.instance;
            if (!net || !net.IsServer() || net.IsDedicated() || ZNet.IsOpenServer() || net.GetPeers().Count != 0 ||
                ZNet.m_loadError || !ReferenceEquals(game, Game.instance) || Player.m_localPlayer ||
                !game.WaitingForRespawn() || game.InIntro(true) || game.GetPlayerProfile().m_firstSpawn ||
                !Compatible(scope, installed: true))
            {
                scope.Disabled = true;
                return original;
            }

            // An early failed vanilla ground ray would clear the saved logout point.
            // Require stable live terrain across frames before exposing the vanilla checks.
            ZoneSystem zones = ZoneSystem.instance;
            if (!zones || !ZNetScene.instance || !zones.IsZoneLoaded(point) || !zones.IsActiveAreaLoaded() ||
                !zones.GetGroundHeight(point, out float height) || float.IsNaN(height) || float.IsInfinity(height))
            {
                scope.Sampled = false;
                return original;
            }
            bool stable = scope.Sampled && scope.Frame != Time.frameCount && scope.Point.Equals(point) && scope.Height == height;
            scope.Sampled = true;
            scope.Frame = Time.frameCount;
            scope.Point = point;
            scope.Height = height;
            if (!stable) return original;
            scope.EarlyAt = waited;
            return MinimumWait;
        }
        catch (Exception ex)
        {
            scope.Disabled = true;
            LoadTimeProfilerPatcher.LogWarning("Keeping the original local spawn wait. " + ex.GetBaseException().Message);
            return original;
        }
    }
}
