using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;

internal static class TypeLookupTests
{
    private const BindingFlags Fields = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
    private static IEnumerable<CodeInstruction> OtherPatch(IEnumerable<CodeInstruction> code) => code;

    internal static void Run()
    {
        var cache = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "LoadTimeProfiler")
            .GetType("LoadTimeProfiler.TypeLookupCache", true);
        var target = typeof(AccessTools).GetMethod(nameof(AccessTools.TypeByName), new[] { typeof(string) });
        var reader = typeof(AccessTools).GetMethod(nameof(AccessTools.GetTypesFromAssembly), new[] { typeof(Assembly) });
        void Begin(bool world) => cache.GetMethod("Begin", Fields).Invoke(null, new object[] { world });
        void End(bool worldOnly = false) => cache.GetMethod("End", Fields).Invoke(null, new object[] { worldOnly });
        IEnumerator FinishSpawn(object scope) =>
            (IEnumerator)cache.GetMethod("EndNextFrame", Fields).Invoke(null, new[] { scope });
        object Scope() => cache.GetField("_scope", Fields).GetValue(null);
        int Count() => ((IDictionary)Scope().GetType().GetField("Index", Fields).GetValue(Scope())).Count;
        void Check(bool value, string error) { if (!value) throw new InvalidOperationException(error); }
        bool Attached(MethodInfo method) => Harmony.GetPatchInfo(method)?.Transpilers.Any(p => p.PatchMethod.DeclaringType == cache) == true;
        var other = new Harmony("tests.lookup.other");
        var marker = new HarmonyMethod(typeof(TypeLookupTests), nameof(OtherPatch));
        string[] names = { "System.String", "HarmonyLib.AccessTools", "TypeLookupTests", "Assembly", "Nested", "Missing.LtpLookup",
            typeof(TypeLookupTests).AssemblyQualifiedName, typeof(Nested).FullName, typeof(Also.Nested).FullName,
            typeof(Dictionary<,>).FullName, "Nonexistent.Namespace.Nested", @"Missing.Escaped\+Nested" };
        Type[] baseline = names.Select(AccessTools.TypeByName).ToArray();
        try
        {
            Begin(false);
            Check(Scope() != null && Attached(target) && Attached(reader), "Harmony search pattern was not installed");
            object startup = Scope();
            End(true);
            Check(ReferenceEquals(startup, Scope()), "World cleanup stopped startup");
            var saved = (IDictionary)startup.GetType().GetField("_types", Fields).GetValue(startup);
            var fixture = typeof(TypeLookupTests).Assembly;
            Type[] original = fixture.GetTypes();
            Type[] copy = AccessTools.GetTypesFromAssembly(fixture);
            copy[0] = null;
            Check(saved.Contains(fixture) && original.SequenceEqual(AccessTools.GetTypesFromAssembly(fixture)),
                "Assembly type list was not cached or shared a mutable array");
            var partial = new PartialAssembly();
            Check(AccessTools.GetTypesFromAssembly(partial).SequenceEqual(new[] { typeof(Nested) }) &&
                AccessTools.GetTypesFromAssembly(partial).Length == 2 && !saved.Contains(partial), "Partial type list was retained");
            int before = Count();
            Exception failure = null;
            var worker = new Thread(() =>
            {
                try { Check(AccessTools.TypeByName("TypeLookupTests") == typeof(TypeLookupTests), "Worker lookup changed"); }
                catch (Exception ex) { failure = ex; }
            });
            worker.Start();
            worker.Join();
            if (failure != null) throw failure;
            Check(Count() == before, "Worker populated the main-thread cache");
            Check(names.Select(AccessTools.TypeByName).SequenceEqual(baseline) && Count() > 0, "Lookup order or results changed");

            var assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName("LookupFixture"), AssemblyBuilderAccess.Run);
            var module = assembly.DefineDynamicModule("Types");
            module.DefineType("First.Name").CreateType();
            const string late = "Missing.LtpLookup";
            Check(AccessTools.TypeByName(late) == null, "Expected an initial miss");
            Type added = module.DefineType(late).CreateType();
            Check(AccessTools.TypeByName(late) == added, "Late dynamic type hidden by stale index");
            Check(AccessTools.GetTypesFromAssembly(assembly).Contains(added) && !saved.Contains(assembly), "Dynamic types were cached");
            End();
            Check(!Attached(target) && !Attached(reader) && Scope() == null, "Startup hook leaked");

            Begin(true);
            object world = Scope();
            Begin(true);
            Check(world != null && ReferenceEquals(world, Scope()) && !ReferenceEquals(startup, world), "World phase duplicated or reused");
            IEnumerator delayed = FinishSpawn(world);
            Check(delayed.MoveNext() && ReferenceEquals(world, Scope()) && Attached(target), "Cache ended inside the spawn frame");
            Begin(true);
            object replacement = Scope();
            Check(replacement != null && !ReferenceEquals(world, replacement), "A new load inherited the pending end");
            Check(!delayed.MoveNext() && ReferenceEquals(replacement, Scope()), "An old spawn detached the next world's hooks");
            delayed = FinishSpawn(replacement);
            Check(delayed.MoveNext() && !delayed.MoveNext() && Scope() == null && !Attached(target) && !Attached(reader),
                "World hooks leaked into gameplay");
            Begin(true);
            cache.GetMethod("FinishWorld", Fields).Invoke(null, new object[] { false });
            Check(Scope() == null && !Attached(target) && !Attached(reader), "Failed connection deferred type cleanup");
            Begin(true);
            other.Patch(target, transpiler: marker);
            int count = Count();
            Check(names.Select(AccessTools.TypeByName).SequenceEqual(baseline.Select((t, i) => names[i] == late ? added : t))
                && Count() == count, "A later transpiler did not regain the original search");
            End(true);
            Begin(false);
            Check(Scope() == null && !Attached(target) && Harmony.GetPatchInfo(target).Transpilers.Any(p => p.owner == other.Id),
                "Pre-existing foreign transpiler was ignored or removed");
            other.UnpatchSelf();
            other.Patch(reader, transpiler: marker);
            Begin(true);
            Check(Scope() == null && !Attached(reader) && Harmony.GetPatchInfo(reader).Transpilers.Any(p => p.owner == other.Id),
                "Pre-existing type reader was ignored or removed");
        }
        finally
        {
            End();
            other.UnpatchSelf();
        }
        CheckBatchRules(cache.Assembly);
    }

    private class Also { internal class Nested { } }

    private static void CheckBatchRules(Assembly product)
    {
        var builds = product.GetType("LoadTimeProfiler.HarmonyBuilds", true);
        var camera = typeof(GameCamera).GetMethod("LateUpdate", Fields);
        var info = new PatchInfo();
        bool Rule(string name, params object[] args) => (bool)builds.GetMethod(name, Fields).Invoke(null, args);
        var installed = builds.GetNestedType("Installed", BindingFlags.NonPublic);
        object Snapshot() => Activator.CreateInstance(installed, Fields, null, new object[] { info }, null);
        bool Appends(object prior) => (bool)installed.GetMethod("CanAppend", Fields).Invoke(prior, new object[] { info });
        Patch Hook(string name) => new Patch(new HarmonyMethod(typeof(TypeLookupTests), name), 0, "fixture");
        var original = Snapshot();
        info.prefixes = new[] { Hook(nameof(InspectCamera)) };
        if (!Rule("Eligible", camera) || !Appends(original)) throw new Exception("Expected a camera callback");
        var prior = Snapshot();
        info.postfixes = new[] { Hook(nameof(InspectCamera)) };
        if (!Appends(prior)) throw new Exception("Additional postfix was rejected");
        info.prefixes = new[] { Hook(nameof(SkipCamera)) };
        if (Appends(prior)) throw new Exception("Replacing a prefix must force a build");
        prior = Snapshot();
        info.transpilers = new[] { Hook(nameof(OtherPatch)) };
        info.finalizers = new[] { Hook(nameof(InspectCamera)) };
        if (Appends(prior)) throw new Exception("A new transpiler was delayed");
        prior = Snapshot();
        info.transpilers = new[] { Hook(nameof(OtherPatch)) };
        info.postfixes = new[] { info.postfixes[0], Hook(nameof(InspectCamera)) };
        if (Appends(prior)) throw new Exception("Same-count transpiler replacement was delayed");
        prior = Snapshot();
        info.ilmanipulators = new[] { Hook(nameof(OtherPatch)) };
        info.prefixes = new[] { info.prefixes[0], Hook(nameof(InspectCamera)) };
        if (Appends(prior)) throw new Exception("IL manipulator change was delayed");
    }

    private static void InspectCamera(GameCamera __instance) { }
    private static bool SkipCamera() => false;
    private sealed class PartialAssembly : Assembly
    {
        private int _attempts;
        public override string FullName => "Test.Partial";
        public override Type[] GetTypes()
        {
            if (++_attempts == 1)
                throw new ReflectionTypeLoadException(new[] { typeof(Nested), null }, new Exception[] { new TypeLoadException() });
            return new[] { typeof(Nested), typeof(TypeLookupTests) };
        }
    }

    private sealed class Nested { }
}
