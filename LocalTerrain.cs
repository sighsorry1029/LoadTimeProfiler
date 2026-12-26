extern alias ValheimUtils;
using Vector2i = ValheimUtils::Vector2i;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Threading.Tasks;
using BepInEx.Bootstrap;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using UnityEngine;

namespace LoadTimeProfiler;

// Synchronous scopes inside a private host's WorldGenerator.Initialize and ZNet.Start.
// Only derived point arrays are cached. Publication and save data remain vanilla.
internal static class LocalTerrain
{
    private const string Owner = LoadTimeProfilerPatcher.ModGUID + ".local-terrain";
    // The worker call graph (including the locked river cache) was checked on this
    // Valheim 1.0.32 build. Recheck it before enabling workers on a new game build.
    private static readonly Guid CheckedGenerator = new("b3cf4adf-0876-4019-8324-77f50fd4f5af");
    private static readonly Harmony Hooks = new(Owner);
    private static MethodInfo? _target;
    private static MethodInfo? _findClosest;
    private static PatchInfo? _info;
    private static int _searches;

    private static bool PrivateWorld(World world)
    {
        var net = ZNet.instance;
        return world != null && !world.m_menu && net && !LoadTimeProfilerPatcher.IsDedicatedServer &&
            net.IsServer() && !net.IsDedicated() && !ZNet.IsOpenServer() && net.GetPeers().Count == 0 &&
            !ZNet.m_loadError && ReferenceEquals(world, ZNet.World);
    }

    internal static void BeginLakes(World world)
    {
        if (_target != null) return;
        try
        {
            if (!PrivateWorld(world)) return;
            var search = AccessTools.DeclaredMethod(typeof(WorldGenerator), "FindClosest",
                new[] { typeof(List<Vector2>), typeof(Vector2), typeof(float) });
            var merge = AccessTools.DeclaredMethod(typeof(WorldGenerator), "MergePoints",
                new[] { typeof(List<Vector2>), typeof(float) });
            if (search == null || search.IsStatic || search.ReturnType != typeof(int) ||
                merge == null || merge.IsStatic || merge.ReturnType != typeof(List<Vector2>) ||
                Harmony.GetPatchInfo(search)?.Owners.Count > 0 || Harmony.GetPatchInfo(merge)?.Owners.Count > 0 ||
                !MatchesSearch(PatchProcessor.GetOriginalInstructions(search)) ||
                !MatchesMerge(PatchProcessor.GetOriginalInstructions(merge), search)) return;

            _searches = 0;
            _target = merge;
            _findClosest = search;
            _info = merge.ToPatchInfo();
            Hooks.Patch(merge, prefix: new HarmonyMethod(typeof(LocalTerrain), nameof(MergeLakes)));
        }
        catch (Exception ex)
        {
            End();
            LoadTimeProfilerPatcher.LogWarning("Keeping the original lake search. " + ex.GetBaseException().Message);
        }
    }

    private static bool MatchesSearch(List<CodeInstruction> code) =>
        code.Count == 39 && code[0].opcode == OpCodes.Ldc_I4_M1 && code[2].operand is 99999f &&
        code[9].Calls(typeof(List<Vector2>).GetProperty("Item").GetMethod) &&
        code[11].Calls(AccessTools.DeclaredMethod(typeof(Vector2), "op_Equality")) &&
        code[17].Calls(AccessTools.DeclaredMethod(typeof(Vector2), nameof(Vector2.Distance))) &&
        code[20].IsLdarg(3) && code[21].opcode == OpCodes.Bge_Un &&
        code[23].opcode == OpCodes.Ldloc_1 && code[24].opcode == OpCodes.Bge_Un &&
        code[35].Calls(typeof(List<Vector2>).GetProperty("Count").GetMethod) &&
        code[36].opcode == OpCodes.Blt && code[37].opcode == OpCodes.Ldloc_0;

    private static bool MatchesMerge(List<CodeInstruction> code, MethodInfo search)
    {
        var list = typeof(List<Vector2>);
        var remove = list.GetMethod("RemoveAt");
        var count = list.GetProperty("Count").GetMethod;
        var item = list.GetProperty("Item");
        return code.Count == 56 && code[0].operand is ConstructorInfo ctor && ctor.DeclaringType == list &&
            code[4].opcode == OpCodes.Ldc_I4_0 && code[5].Calls(item.GetMethod) &&
            code[8].opcode == OpCodes.Ldc_I4_0 && code[9].Calls(remove) &&
            code[15].Calls(search) && code[18].opcode == OpCodes.Ldc_I4_M1 &&
            (code[19].opcode == OpCodes.Beq || code[19].opcode == OpCodes.Beq_S) &&
            code[23].Calls(item.GetMethod) && code[24].Calls(AccessTools.DeclaredMethod(typeof(Vector2), "op_Addition")) &&
            code[25].operand is 0.5f && code[26].Calls(AccessTools.DeclaredMethod(typeof(Vector2), "op_Multiply",
                new[] { typeof(Vector2), typeof(float) })) &&
            code[32].Calls(count) && code[33].opcode == OpCodes.Ldc_I4_1 && code[34].opcode == OpCodes.Sub &&
            code[35].Calls(item.GetMethod) && code[36].Calls(item.SetMethod) &&
            code[39].Calls(count) && code[40].opcode == OpCodes.Ldc_I4_1 && code[41].opcode == OpCodes.Sub &&
            code[42].Calls(remove) && code[44].Calls(count) && code[45].opcode == OpCodes.Ldc_I4_0 &&
            (code[46].opcode == OpCodes.Bgt || code[46].opcode == OpCodes.Bgt_S) &&
            code[49].Calls(list.GetMethod("Add")) && code[51].Calls(count) && code[52].opcode == OpCodes.Ldc_I4_0 &&
            (code[53].opcode == OpCodes.Bgt || code[53].opcode == OpCodes.Bgt_S) && code[55].opcode == OpCodes.Ret;
    }

    private static bool MergeLakes(List<Vector2> __0, float __1, ref List<Vector2> __result, bool __runOriginal)
    {
        var info = _info;
        if (!__runOriginal || __1 != 800f || __0 == null || info == null || _findClosest == null ||
            info.prefixes.Length != 1 || info.prefixes[0].owner != Owner || info.postfixes.Length != 0 ||
            info.transpilers.Length != 0 || info.ilmanipulators.Length != 0 || info.finalizers.Length != 0 ||
            Harmony.GetPatchInfo(_findClosest)?.Owners.Count > 0)
            return true;
        try
        {
            var lakes = Cluster(__0, out int searches);
            if (lakes == null) return true;
            __0.Clear();
            _searches += searches;
            __result = lakes;
            return false;
        }
        catch (Exception ex)
        {
            LoadTimeProfilerPatcher.LogWarning("Retrying the original lake merge. " + ex.GetBaseException().Message);
            return true;
        }
    }

    // Validated FindLakes points are within +/-10000. A 1024-unit square is wider
    // than the merge radius, so only its eight neighbors can also contain matches.
    private const int Stride = 24;
    private static int Cell(Vector2 p) => (int)(12f + p.y / 1024f) * Stride + (int)(12f + p.x / 1024f);

    private static List<Vector2>? Cluster(List<Vector2> input, out int searches)
    {
        searches = 0;
        var grid = input.Count < 64 ? null : new List<int>?[Stride * Stride];
        for (int i = 0; i < input.Count; ++i)
        {
            var p = input[i];
            if (!(p.x >= -10000f && p.x <= 10000f && p.y >= -10000f && p.y <= 10000f)) return null;
            if (grid != null) (grid[Cell(p)] ??= new List<int>()).Add(i);
        }

        // Work privately until success. Removing the first point advances a cursor
        // without changing any bucket indices. Removing a match moves the tail
        // into its slot, changing the tie priority of that one point only.
        var points = new List<Vector2>(input);
        var lakes = new List<Vector2>();
        int first = 0;
        while (first < points.Count)
        {
            var center = points[first];
            if (grid == null) points.RemoveAt(0);
            else grid[Cell(center)]!.Remove(first++);
            while (first < points.Count)
            {
                searches++;
                int match = grid == null ? Nearest(points, center, 800f) : NearestInGrid(points, center, grid);
                if (match < 0) break;
                int last = points.Count - 1;
                if (grid != null)
                {
                    grid[Cell(points[match])]!.Remove(match);
                    if (match != last)
                    {
                        var bucket = grid[Cell(points[last])]!;
                        bucket[bucket.IndexOf(last)] = match;
                    }
                }
                center = (center + points[match]) * 0.5f;
                points[match] = points[last];
                points.RemoveAt(last);
            }
            lakes.Add(center);
        }
        return lakes;
    }

    private static int NearestInGrid(List<Vector2> points, Vector2 center, List<int>?[] grid)
    {
        int best = -1;
        float limit = 800f;
        int middle = Cell(center);
        for (int row = middle - Stride; row <= middle + Stride; row += Stride)
        for (int cell = row - 1; cell <= row + 1; cell++)
        {
            var bucket = grid[cell];
            if (bucket == null) continue;
            for (int k = 0; k < bucket.Count; ++k)
            {
                int i = bucket[k];
                var point = points[i];
                if (point == center) continue;
                float distance = Vector2.Distance(center, point);
                if (distance < limit || distance == limit && i < best)
                {
                    best = i;
                    limit = distance;
                }
            }
        }
        return best;
    }

    private static int Nearest(List<Vector2> points, Vector2 center, float limit)
    {
        int best = -1;
        for (int i = 0; i < points.Count; ++i)
        {
            Vector2 p = points[i];
            float bound = limit + 1f;
            float x = p.x - center.x;
            if (x > bound || x < -bound) continue;
            float y = p.y - center.y;
            if (y > bound || y < -bound || p == center) continue;
            float distance = Vector2.Distance(center, p);
            if (distance < limit)
            {
                limit = distance;
                best = i;
            }
        }
        return best;
    }

    internal static void BeginMap()
    {
        if (_target != null) return;
        try
        {
            if (Environment.ProcessorCount < 4 || !PrivateWorld(ZNet.World)) return;
            if (typeof(WorldGenerator).Module.ModuleVersionId != CheckedGenerator)
            {
                LoadTimeProfilerPatcher.LogInfo("Keeping single-threaded biome generation on an unverified game build.");
                return;
            }
            var method = AccessTools.DeclaredMethod(typeof(AltBiomeWorldData), "GenerateBiomePoints", new[] { typeof(World) });
            if (method == null || !method.IsStatic || method.ReturnType != typeof(void)) return;
            var info = method.ToPatchInfo();
            if (info.transpilers.Length != 0 || info.ilmanipulators.Length != 0) return;
            _target = method;
            _info = info;
            Hooks.Patch(method, transpiler: new HarmonyMethod(typeof(LocalTerrain), nameof(InsertMapPass)));
        }
        catch (Exception ex)
        {
            End();
            LoadTimeProfilerPatcher.LogWarning("Keeping the original biome loop. " + ex.GetBaseException().Message);
        }
    }

    private static bool MatchesMap(List<CodeInstruction> c)
    {
        var position = AccessTools.DeclaredMethod(typeof(AltBiomeWorldData), "MapSpaceToWorldSpace", new[] { typeof(float) });
        var convert = AccessTools.DeclaredMethod(typeof(BiomeHelpers), "ToBiomeIndex", new[] { typeof(Heightmap.Biome) });
        var biomes = AccessTools.DeclaredField(typeof(AltBiomeWorldData), nameof(AltBiomeWorldData.PointBiomes));
        var heights = AccessTools.DeclaredField(typeof(AltBiomeWorldData), nameof(AltBiomeWorldData.PointHeights));
        return c.Count == 103 && c[0].operand is 2048 && c[2].opcode == OpCodes.Stloc_0 &&
            c[9].opcode == OpCodes.Ldc_I4_0 && c[9].labels.Count == 0 && c.All(i => i.blocks.Count == 0) &&
            c[18].opcode == OpCodes.Ldloc_2 && c[20].Calls(position) &&
            c[23].opcode == OpCodes.Ldloc_1 && c[25].Calls(position) &&
            c[28].Calls(typeof(Vector2).GetProperty(nameof(Vector2.sqrMagnitude)).GetMethod) &&
            c[29].operand is 110250000f && (c[30].opcode == OpCodes.Ble_Un || c[30].opcode == OpCodes.Ble_Un_S) &&
            c[32].LoadsField(biomes) && Equals(c[35].operand, (int)Heightmap.Biome.Ocean) && c[36].Calls(convert) &&
            c[39].LoadsField(heights) && c[42].operand is -1000f &&
            c[50].operand is 0.02f && c[51].opcode == OpCodes.Ldc_I4_0 &&
            c[52].Calls(AccessTools.DeclaredMethod(typeof(WorldGenerator), nameof(WorldGenerator.GetBiome),
                new[] { typeof(float), typeof(float), typeof(float), typeof(bool) })) &&
            c[55].LoadsField(biomes) && c[59].Calls(convert) && c[62].LoadsField(heights) &&
            c[72].opcode == OpCodes.Ldc_I4_0 && c[73].opcode == OpCodes.Ldc_I4_1 &&
            c[74].Calls(AccessTools.DeclaredMethod(typeof(WorldGenerator), nameof(WorldGenerator.GetBiomeHeight),
                new[] { typeof(Heightmap.Biome), typeof(float), typeof(float), typeof(Color).MakeByRefType(), typeof(bool), typeof(bool) })) &&
            c[81].operand is 2048 && c[82].opcode == OpCodes.Blt && c[88].operand is 2048 && c[89].opcode == OpCodes.Blt &&
            c[90].opcode == OpCodes.Ldloc_0 && c[92].StoresField(AccessTools.DeclaredField(typeof(AltBiomeWorldData), "PointsGenerated"));
    }

    // Retain the original allocation, publication, sector construction and fallback.
    private static IEnumerable<CodeInstruction> InsertMapPass(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var code = instructions.ToList();
        if (!MatchesMap(code)) return code;
        var done = generator.DefineLabel();
        code[90].labels.Add(done);
        code.InsertRange(9, new[] {
            new CodeInstruction(OpCodes.Ldloc_0), new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(LocalTerrain), nameof(TryFill))),
            new CodeInstruction(OpCodes.Brtrue, done)
        });
        return code;
    }

    private static bool WorkerDependency(MethodBase method)
    {
        var type = method.DeclaringType;
        if (type == typeof(WorldGenerator))
            return method.Name is not ("Initialize" or "VersionSetup" or "Pregenerate" or "FindLakes" or
                "PlaceRivers" or "PlaceStreams" or "MergePoints" or "FindClosest");
        if (type == typeof(AltBiomeWorldData))
            return method.Name is "MapSpaceToWorldSpace" or "WorldSpaceToMapSpace" or "get_IsReady";
        return type == typeof(BiomeSector) || type?.Name is "FastNoise" or "DUtils" or "Vector2i" ||
            type?.Name == "Utils" && method.Name == "LerpStep";
    }

    private static bool TryFill(AltBiomeWorldData data, World world)
    {
        const int size = 2048;
        WorldGenerator gen;
        try
        {
            gen = WorldGenerator.instance;
            var info = _info;
            if (info == null || info.transpilers.Length != 1 || info.transpilers[0].owner != Owner ||
                info.ilmanipulators.Length != 0 || !PrivateWorld(world) || gen == null ||
                !ReferenceEquals(gen.m_world, world) || data.Size != size || data.PointsGenerated ||
                world.m_biomeData != null) return false;
            foreach (var method in Harmony.GetAllPatchedMethods())
                if (WorkerDependency(method) && Harmony.GetPatchInfo(method)?.Owners.Count > 0)
                {
                    LoadTimeProfilerPatcher.LogInfo($"Keeping the original biome loop because {method.DeclaringType?.Name}.{method.Name} is patched.");
                    return false;
                }
        }
        catch (Exception ex)
        {
            LoadTimeProfilerPatcher.LogWarning("Keeping the original biome loop. " + ex.GetBaseException().Message);
            return false;
        }
        return FillColumns(data, gen, Math.Min(Environment.ProcessorCount, 8), BiomePointCache.Open(world, gen));
    }

    private static bool FillColumns(AltBiomeWorldData data, WorldGenerator gen, int workers, BiomePointCache? cache)
    {
        int size = data.Size;
        Heightmap.Biome[]? deferred;
        bool hit;
        try
        {
            // On the verified build the unpatched conversion is a pure switch.
            // With a modded conversion retain the original main-thread call order.
            var conversion = AccessTools.DeclaredMethod(typeof(BiomeHelpers), "ToBiomeIndex", new[] { typeof(Heightmap.Biome) });
            if (conversion == null) return false;
            deferred = Harmony.GetPatchInfo(conversion)?.Owners.Count > 0 ? new Heightmap.Biome[size * size] : null;
            hit = cache != null && cache.Restore(data, gen, deferred);
            if (!hit) ComputeColumns(data, gen, workers, deferred);
        }
        catch (Exception ex)
        {
            // Parallel.For has joined all workers. The original loop overwrites every cell.
            LoadTimeProfilerPatcher.LogWarning("Retrying the original biome loop. " + ex.GetBaseException().Message);
            return false;
        }

        // A patched conversion never uses cached indices. Replay every call from
        // raw biome inputs, even on a hit, without swallowing third-party errors.
        if (deferred != null)
            for (int y = 0; y < size; ++y)
                for (int x = 0; x < size; ++x)
                    data.PointBiomes[x, y] = deferred[x * size + y].ToBiomeIndex();
        if (hit) LoadTimeProfilerPatcher.LogInfo("Local terrain: biome cache hit.");
        else
        {
            LoadTimeProfilerPatcher.LogInfo("Local terrain: computed biome columns in parallel.");
            cache?.Store(data, deferred);
        }
        return true;
    }

    private static void ComputeColumns(AltBiomeWorldData data, WorldGenerator gen, int workers, Heightmap.Biome[]? deferred)
    {
        int size = data.Size;
        var axis = new float[size];
        for (int i = 0; i < size; ++i) axis[i] = AltBiomeWorldData.MapSpaceToWorldSpace(i);
        var options = new ParallelOptions { MaxDegreeOfParallelism = workers, TaskScheduler = TaskScheduler.Default };
        Parallel.For(0, size, options, x =>
        {
            float wx = axis[x];
            float xx = wx * wx;
            for (int y = 0; y < size; y++)
            {
                float wy = axis[y];
                Heightmap.Biome biome;
                float height;
                if (xx + wy * wy > 110250000f)
                {
                    biome = Heightmap.Biome.Ocean;
                    height = -1000f;
                }
                else
                {
                    biome = gen.GetBiome(wx, wy);
                    height = gen.GetBiomeHeight(biome, wx, wy, out _);
                }
                if (deferred == null) data.PointBiomes[x, y] = biome.ToBiomeIndex();
                else deferred[x * size + y] = biome;
                data.PointHeights[x, y] = height;
            }
        });
    }

    internal static void End()
    {
        var target = _target;
        if (target == null) return;
        _findClosest = null;
        _info = null;
        _target = null;
        try { Hooks.Unpatch(target, HarmonyPatchType.All, Owner); }
        catch (Exception ex) { LoadTimeProfilerPatcher.LogWarning("Terrain hook cleanup failed. " + ex.GetBaseException().Message); }
        if (_searches > 0)
            LoadTimeProfilerPatcher.LogInfo($"Local terrain: {_searches} lake searches.");
        _searches = 0;
    }
}

// One disposable file for the last private world. All I/O is synchronous and
// outside the column workers. A failed read is overwritten by the full loop.
internal sealed class BiomePointCache
{
    private readonly string _path;
    private readonly byte[] _key;
    internal BiomePointCache(string saveRoot, byte[] key)
    {
        _path = Path.Combine(saveRoot, "LoadTimeProfiler", "cache", "v1", "biome-points.bin");
        _key = key;
    }

    internal static BiomePointCache? Open(World world, WorldGenerator gen)
    {
        try
        {
            if (!BitConverter.IsLittleEndian || Enum.GetUnderlyingType(typeof(Heightmap.BiomeIndex)) != typeof(byte) ||
                Enum.GetUnderlyingType(typeof(Heightmap.Biome)) != typeof(int))
                return null;
            // A replacement generator or secondary noise lookup may have
            // inputs outside the primitive settings included in the key.
            var field = AccessTools.DeclaredField(typeof(WorldGenerator), "m_noiseGen");
            var noise = field?.GetValue(null);
            if (noise == null || noise.GetType() != typeof(ValheimUtils::FastNoise) ||
                gen.GetType() != typeof(WorldGenerator)) return null;
            var lookup = AccessTools.DeclaredField(noise.GetType(), "m_cellularNoiseLookup");
            if (lookup == null || lookup.GetValue(noise) != null) return null;
            // A VTM client can reuse only the test cache. The identity checks
            // below remain identical to the ordinary per-save implementation.
            var isolated = LoadTimeProfilerPatcher.VtmTerrainCacheRoot;
            var root = isolated ?? ValheimUtils::Utils.GetSaveDataPath(ValheimUtils::FileHelpers.FileSource.Local);
            if (string.IsNullOrWhiteSpace(root)) return null;
            var cache = new BiomePointCache(root, Key(world, gen, noise));
            if (isolated != null)
            {
                var file = new FileInfo(cache._path);
                if (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                for (var dir = file.Directory; dir != null; dir = dir.Parent)
                    if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            }
            return cache;
        }
        catch (Exception ex)
        {
            LoadTimeProfilerPatcher.LogWarning("Skipping biome cache lookup. " + ex.GetBaseException().Message);
            return null;
        }
    }

    // Initialization hooks have already run. Fingerprint their actual inputs
    // to the unpatched kernel, including rendered river radii and noise settings.
    private static byte[] Key(World world, WorldGenerator gen, object noise)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        writer.Write("LTP-BiomePoints-1");
        writer.Write(typeof(WorldGenerator).Module.ModuleVersionId.ToByteArray());
        writer.Write(typeof(Vector2i).Module.ModuleVersionId.ToByteArray());
        writer.Write(world.m_uid);
        writer.Write(world.m_seed);
        writer.Write(world.m_worldGenVersion);
        writer.Write(Chainloader.PluginInfos.Count);
        foreach (var plugin in Chainloader.PluginInfos.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            writer.Write(plugin.Key);
            writer.Write(plugin.Value.Metadata.Version.ToString());
            writer.Write((plugin.Value.Instance?.GetType().Module.ModuleVersionId ?? Guid.Empty).ToByteArray());
        }

        void Settings(object source)
        {
            var type = source.GetType();
            foreach (var f in type.GetFields(AccessTools.allDeclared))
            {
                if (f.IsLiteral || !(f.FieldType.IsPrimitive || f.FieldType.IsEnum)) continue;
                writer.Write(f.Name);
                writer.Write(Convert.ToDouble(f.GetValue(source)));
            }
        }
        Settings(gen);
        Settings(noise);
        var grid = (Dictionary<Vector2i, global::WorldGenerator.RiverPoint[]>)
            AccessTools.DeclaredField(typeof(WorldGenerator), "m_riverPoints").GetValue(gen);
        foreach (var cell in grid)
        {
            writer.Write(cell.Key.x);
            writer.Write(cell.Key.y);
            writer.Write(cell.Value.Length);
            foreach (var point in cell.Value)
            {
                writer.Write(point.p.x);
                writer.Write(point.p.y);
                writer.Write(point.w);
                writer.Write(point.w2);
            }
        }
        using var sha = SHA256.Create();
        return sha.ComputeHash(bytes.GetBuffer(), 0, checked((int)bytes.Length));
    }

    internal bool Restore(AltBiomeWorldData data, WorldGenerator gen, Heightmap.Biome[]? deferred)
    {
        try
        {
            if (!File.Exists(_path)) return false;
            using var file = File.OpenRead(_path);
            if (file.Length != _key.Length + (deferred == null ? 5L : 6L) * data.Size * data.Size + 32 ||
                !Matches(file, _key) || !Matches(file, Transfer(file, data, deferred, false))) return false;

            // Sample current generator output as a second check on external changes.
            for (int x = 0; x < data.Size; x += 127)
            for (int y = 0; y < data.Size; y += 127)
            {
                float wx = AltBiomeWorldData.MapSpaceToWorldSpace(x);
                float wy = AltBiomeWorldData.MapSpaceToWorldSpace(y);
                if (wx * wx + wy * wy > 110250000f) continue;
                var biome = gen.GetBiome(wx, wy);
                if (deferred == null ? data.PointBiomes[x, y] != biome.ToBiomeIndex() :
                    deferred[x * data.Size + y] != biome) return false;
                if (data.PointHeights[x, y] != gen.GetBiomeHeight(biome, wx, wy, out _)) return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LoadTimeProfilerPatcher.LogWarning("Recomputing biome cache. " + ex.GetBaseException().Message);
            return false;
        }
    }

    private static bool Matches(Stream file, byte[] expected)
    {
        foreach (byte value in expected)
            if (file.ReadByte() != value) return false;
        return true;
    }

    internal void Store(AltBiomeWorldData data, Heightmap.Biome[]? deferred)
    {
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(_key, 0, _key.Length);
                var checksum = Transfer(file, data, deferred, true);
                file.Write(checksum, 0, checksum.Length);
            }
            if (File.Exists(_path)) File.Replace(temp, _path, null);
            else File.Move(temp, _path);
            LoadTimeProfilerPatcher.LogInfo("Local terrain: biome cache miss, stored.");
        }
        catch (Exception ex)
        {
            LoadTimeProfilerPatcher.LogWarning("Could not store biome cache. " + ex.GetBaseException().Message);
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // Use primitive scratch storage for enum arrays on both CLR and Mono.
    private static byte[] Transfer(Stream file, AltBiomeWorldData data, Heightmap.Biome[]? deferred, bool writing)
    {
        using var sha = SHA256.Create();
        var buffer = new byte[65536];
        void Block(int count)
        {
            if (writing) file.Write(buffer, 0, count);
            else
            {
                int read = 0;
                while (read < count)
                {
                    int n = file.Read(buffer, read, count - read);
                    if (n == 0) throw new EndOfStreamException();
                    read += n;
                }
            }
            sha.TransformBlock(buffer, 0, count, buffer, 0);
        }

        int heightBytes = Buffer.ByteLength(data.PointHeights);
        for (int offset = 0; offset < heightBytes; offset += buffer.Length)
        {
            int count = Math.Min(heightBytes - offset, buffer.Length);
            if (writing) Buffer.BlockCopy(data.PointHeights, offset, buffer, 0, count);
            Block(count);
            if (!writing) Buffer.BlockCopy(buffer, 0, data.PointHeights, offset, count);
        }
        int size = data.Size;
        for (int x = 0; x < size; ++x)
        {
            if (deferred == null)
            {
                if (writing)
                    for (int y = 0; y < size; ++y) buffer[y] = (byte)data.PointBiomes[x, y];
                Block(size);
                if (!writing)
                    for (int y = 0; y < size; ++y) data.PointBiomes[x, y] = (Heightmap.BiomeIndex)buffer[y];
            }
            else
            {
                // The verified generator emits single-biome flags up to 0x200.
                if (writing)
                    for (int y = 0; y < size; ++y)
                    {
                        ushort value = checked((ushort)deferred[x * size + y]);
                        buffer[y * 2] = (byte)value;
                        buffer[y * 2 + 1] = (byte)(value >> 8);
                    }
                Block(size * 2);
                if (!writing)
                    for (int y = 0; y < size; ++y)
                        deferred[x * size + y] = (Heightmap.Biome)(buffer[2 * y] | buffer[2 * y + 1] << 8);
            }
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return sha.Hash;
    }
}
