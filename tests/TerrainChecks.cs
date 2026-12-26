using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using UnityEngine;

namespace LoadTimeProfiler;

// Only the lifecycle entry points depend on these members. The tests link the
// unmodified terrain source and invoke the kernels with isolated managed data.
internal static class LoadTimeProfilerPatcher
{
    internal const string ModGUID = "test.terrain";
    internal static bool IsDedicatedServer => false;
    internal static string? VtmTerrainCacheRoot => null;
    internal static void LogInfo(string message) { }
    internal static void LogWarning(string message) => throw new InvalidOperationException(message);
}

// The Unity player is not running here. Deliberately shadow the two native
// noise entry points for the grid kernel only. Lake tests use global::WorldGenerator.
internal sealed class WorldGenerator
{
    public bool SampleOnly;
    public int Bias;
    public static WorldGenerator instance => throw new NotSupportedException();
    public World m_world => throw new NotSupportedException();
    public Heightmap.Biome GetBiome(float x, float y) =>
        x < y ? Heightmap.Biome.Mountain : Heightmap.Biome.Meadows;
    public float GetBiomeHeight(Heightmap.Biome biome, float x, float y, out Color color)
    {
        if (SampleOnly && ((x - 6) / 12 + 1024) % 127 != 0) throw new Exception("Cache was not reused.");
        color = default;
        return x + y * 2f + Bias;
    }
}

// Heightmap implements IMonoUpdater with default interface methods, unavailable
// on desktop .NET Framework. These data-only fixtures exercise our loop, not noise.
internal static class Heightmap
{
    public enum Biome { Meadows = 1, Mountain = 4, Ocean = 256 }
    public enum BiomeIndex : byte { Meadows = 1, Mountain = 3, Ocean = 8 }
}

internal static class BiomeHelpers
{
    public static Action<Heightmap.Biome>? Observe;
    public static Heightmap.BiomeIndex ToBiomeIndex(this Heightmap.Biome biome)
    {
        Observe?.Invoke(biome);
        return biome switch
        {
            Heightmap.Biome.Meadows => Heightmap.BiomeIndex.Meadows,
            Heightmap.Biome.Mountain => Heightmap.BiomeIndex.Mountain,
            Heightmap.Biome.Ocean => Heightmap.BiomeIndex.Ocean,
            _ => throw new ArgumentOutOfRangeException(nameof(biome))
        };
    }
}

internal sealed class AltBiomeWorldData
{
    public readonly int Size;
    public readonly float[,] PointHeights;
    public readonly Heightmap.BiomeIndex[,] PointBiomes;
    public bool PointsGenerated => false;
    public static float MapSpaceToWorldSpace(float value) => (value - 1024f) * 12f + 6f;
    public AltBiomeWorldData(int size)
    {
        Size = size;
        PointHeights = new float[size, size];
        PointBiomes = new Heightmap.BiomeIndex[size, size];
    }
}

internal static class TerrainChecks
{
    private static int Main(string[] paths)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, request) =>
        {
            var file = new AssemblyName(request.Name).Name + ".dll";
            foreach (var path in paths)
            {
                var candidate = Path.Combine(path, file);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };
        try
        {
            CheckLakes();
            CheckBiomes();
            return 0;
        }
        catch (Exception ex)
        {
            System.Console.WriteLine(ex);
            return 1;
        }
    }

    private static MethodInfo Method(string name) => typeof(LocalTerrain).GetMethod(name,
        BindingFlags.NonPublic | BindingFlags.Static) ?? throw new MissingMethodException(name);

    private static void Require(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }

    private static void CheckLakes()
    {
        const BindingFlags nonpublic = BindingFlags.NonPublic | BindingFlags.Instance;
        var wg = (global::WorldGenerator)FormatterServices.GetUninitializedObject(typeof(global::WorldGenerator));
        var search = typeof(global::WorldGenerator).GetMethod("FindClosest", nonpublic);
        var merge = typeof(global::WorldGenerator).GetMethod("MergePoints", nonpublic);
        var il = PatchProcessor.GetOriginalInstructions(merge);
        bool Matches() => (bool)Method("MatchesMerge").Invoke(null, new object[] { il, search });
        Require(Matches(), "Original MergePoints is not recognized");
        il[25] = new CodeInstruction(OpCodes.Ldc_R4, 0.25f);
        Require(!Matches(), "Unfamiliar midpoint policy was accepted");

        var cluster = Method("Cluster");
        var clock = new Stopwatch();
        int comparisons = 0;
        void Compare(List<Vector2> input)
        {
            var values = new List<Vector2>(input);
            clock.Restart();
            var reference = (List<Vector2>)merge.Invoke(wg, new object[] { values, 800f });
            var native = clock.Elapsed;
            var args = new object[] { input, 0 };
            clock.Restart();
            var test = (List<Vector2>)cluster.Invoke(null, args);
            var indexed = clock.Elapsed;
            Require(test.Count == reference.Count, "Lake count differs at trial " + comparisons);
            for (int i = 0; i < test.Count; i++)
                Require(test[i].x.Equals(reference[i].x) && test[i].y.Equals(reference[i].y),
                    "Center or order differs at trial " + comparisons + " / " + i);
            if (input.Count > 4000)
                System.Console.WriteLine($"points={input.Count}, lakes={test.Count}, searches={args[1]}, original={native.TotalMilliseconds:F1} ms, grid={indexed.TotalMilliseconds:F1} ms");
            comparisons++;
        }

        Compare(new List<Vector2>());
        Compare(new List<Vector2> { Vector2.zero });
        for (int seed = 0; seed < 128; ++seed)
        {
            var rng = new System.Random(seed);
            var points = new List<Vector2>
            {
                Vector2.zero, new(0f, 800f), new(0f, -800f), new(1e-6f, 0f),
                new(500f, 0f), new(-500f, 0f), new(10000f, 10000f), new(-10000f, -10000f),
                new(1024f, 0f), new(1024f, 0f), new(1023.99994f, 0f), new(1024.0001f, 0f)
            };
            while (points.Count < seed * 3 + 12)
                points.Add(new Vector2(rng.Next(-10000, 10001), rng.Next(-10000, 10001)));
            Compare(points);
        }
        foreach (int seed in new[] { 0, 1234, 317667 })
        {
            var rng = new System.Random(seed);
            var points = new List<Vector2>();
            for (int y = -10000; y <= 10000; y += 128)
            for (int x = -10000; x <= 10000; x += 128)
                if (x * x + y * y <= 100000000 && rng.Next(100) < 44)
                    points.Add(new Vector2(x, y));
            Compare(points);
        }
        foreach (float invalid in new[] { float.NaN, float.PositiveInfinity, -10001f, 10001f })
        {
            var input = new List<Vector2> { Vector2.zero, new(invalid, 0f) };
            Require(cluster.Invoke(null, new object[] { input, 0 }) == null && input.Count == 2, "Unsafe input was modified");
        }
        System.Console.WriteLine($"PASS {comparisons} comparisons with original MergePoints and invalid input checks.");
    }

    private static Heightmap.Biome SyntheticBiome(float x, float y) =>
        x < y ? Heightmap.Biome.Mountain : Heightmap.Biome.Meadows;

    private static int _mainThread, _converted, _size;
    private static void ObserveConversion(Heightmap.Biome __0)
    {
        Require(Environment.CurrentManagedThreadId == _mainThread, "Modified conversion executed off the main thread");
        float x = AltBiomeWorldData.MapSpaceToWorldSpace(_converted % _size);
        float y = AltBiomeWorldData.MapSpaceToWorldSpace(_converted / _size);
        Require(__0 == (x*x + y*y > 110250000f ? Heightmap.Biome.Ocean : SyntheticBiome(x, y)), "Conversion order changed");
        ++_converted;
    }

    private static void CheckBiomes()
    {
        var wg = new WorldGenerator();
        var convert = AccessTools.DeclaredMethod(typeof(BiomeHelpers), "ToBiomeIndex", new[] { typeof(Heightmap.Biome) });
        var registration = convert.ToPatchInfo();
        var fill = Method("FillColumns");
        string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "private saves");
        string file = Path.Combine(root, "LoadTimeProfiler", "cache", "v1", "biome-points.bin");
        var cache = new BiomePointCache(root, new byte[32]);
        try
        {
            _mainThread = Environment.CurrentManagedThreadId;
            _size = 2048;
            var data = new AltBiomeWorldData(_size);
            foreach (var (workers, modded, hit) in new[] {
                (4, false, false), (6, false, false), (8, false, false), (8, false, true),
                (8, true, false), (8, true, true) })
            {
                if (modded && BiomeHelpers.Observe == null)
                {
                    BiomeHelpers.Observe = ObserveConversion;
                    registration.prefixes = new[] { new Patch(new HarmonyMethod(BiomeHelpers.Observe.Method), 0, "other-mod") };
                }
                wg.SampleOnly = hit;
                _converted = 0;
                Array.Clear(data.PointHeights, 0, data.PointHeights.Length);
                Array.Clear(data.PointBiomes, 0, data.PointBiomes.Length);
                var watch = Stopwatch.StartNew();
                Require((bool)fill.Invoke(null, new object?[] { data, wg, workers, workers == 8 ? cache : null }), "Columns were not computed");
                watch.Stop();
                Require(_converted == (modded ? _size * _size : 0), "Conversion count changed");
                for (int j = 0; j < _size; ++j)
                for (int i = 0; i < _size; ++i)
                {
                    float x = AltBiomeWorldData.MapSpaceToWorldSpace(i);
                    float y = AltBiomeWorldData.MapSpaceToWorldSpace(j);
                    bool ocean = x*x + y*y > 110250000f;
                    Require(data.PointHeights[i,j] == (ocean ? -1000f : x + y * 2f), "Height changed");
                    Require(data.PointBiomes[i,j] == (ocean ? Heightmap.BiomeIndex.Ocean : x < y ? Heightmap.BiomeIndex.Mountain : Heightmap.BiomeIndex.Meadows),
                        "Biome changed");
                }
                System.Console.WriteLine($"PASS workers={workers} modded={modded} hit={hit} synthetic cells={_size * _size}, {watch.Elapsed.TotalMilliseconds:F1} ms");
            }
            wg.SampleOnly = false;
            var raw = new Heightmap.Biome[_size * _size];
            Require(File.Exists(file), "Biome cache missing from the local save directory.");
            Require(new BiomePointCache(root, new byte[32]).Restore(data, wg, raw),
                "A new cache instance did not reuse the last world.");
            Require(!new BiomePointCache(root + "-other", new byte[32]).Restore(data, wg, raw),
                "A different save directory reused the first world's cache.");
            Require(!cache.Restore(data, wg, null), "Raw biome cache used as indices.");
            byte[] changed = new byte[32];
            changed[0] = 1;
            Require(!new BiomePointCache(root, changed).Restore(data, wg, raw),
                "Wrong cache key accepted.");
            wg.Bias = 1;
            Require(!cache.Restore(data, wg, raw), "Generator changes missed.");
            wg.Bias = 0;
            using (var stream = File.Open(file, FileMode.Open, FileAccess.ReadWrite))
            {
                stream.Position = 111;
                var value = stream.ReadByte();
                stream.Position--;
                stream.WriteByte((byte)(value ^ 1));
            }
            Require(!cache.Restore(data, wg, raw), "Corrupt cache accepted.");
            using (var stream = File.OpenWrite(file)) stream.SetLength(128);
            Require(!cache.Restore(data, wg, raw), "Truncated cache accepted.");
            System.Console.WriteLine("PASS cache invalidation and integrity checks.");
        }
        finally
        {
            registration.prefixes = Array.Empty<Patch>();
            BiomeHelpers.Observe = null;
        }
    }
}
