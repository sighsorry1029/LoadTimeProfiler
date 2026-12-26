using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Mono.Cecil;
using MonoMod.Utils;

namespace LoadTimeProfiler;

// Standalone CLR process, no game or plugin initialization.
internal static class LoadTimeProfilerPatcher
{
    public const string ModGUID = "tests.loadtimeprofiler";
    public static void LogWarning(string text) => Console.WriteLine(text);
    public static void LogInfo(string text) => Console.WriteLine(text);
}

internal static class MemberLookupTests
{
    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, request) =>
        {
            string file = Path.Combine(args[0], new AssemblyName(request.Name).Name + ".dll");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        };
        try { Run(); return 0; }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private class Example
    {
        public Example() { }
        public Example(int i) => Number = i;
        public int Number;
        public static string Name = "";
        public int Read(int i) => i;
        public int Read(string s) => s.Length;
        public int Read(ref int i) => i;
        public T Read<T>(T value) => value;
        private void Extra() { }
    }
    private static class Other { public class Example { public int Number = 1; } }
    private static int _checks;
    private static void Check(bool value, string reason)
    {
        if (!value) throw new Exception(reason);
        _checks++;
    }
    private static void Observe() { }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run()
    {
        var resolver = AccessTools.DeclaredMethod(typeof(ReflectionHelper), "_ResolveReflection",
            new[] { typeof(MemberReference), typeof(Module[]) });
        var matcher = AccessTools.DeclaredMethod(typeof(MonoMod.Utils.Extensions), "Is",
            new[] { typeof(MemberReference), typeof(MemberInfo) });
        var cache = (IDictionary)AccessTools.Field(typeof(ReflectionHelper), "ResolveReflectionCache").GetValue(null);
        var other = new Harmony("tests.member.foreign");
        var prefix = new HarmonyMethod(typeof(MemberLookupTests), nameof(Observe));
        object? Scope() => AccessTools.Field(typeof(MemberLookupCache), "_scope").GetValue(null);
        IDictionary Index(string name) => (IDictionary)AccessTools.Field(Scope()!.GetType(), name).GetValue(Scope());
        bool Installed() => Harmony.GetPatchInfo(resolver)?.Transpilers.Any(p => p.PatchMethod.DeclaringType == typeof(MemberLookupCache)) == true;
        using var module = ModuleDefinition.CreateModule("LookupTests", ModuleKind.Dll);
        var flags = (BindingFlags)(-1);
        var declared = typeof(Example);
        var references = declared.GetMethods(flags).Cast<MethodBase>().Concat(declared.GetConstructors(flags))
            .Where(m => m.DeclaringType == declared).Select(m => (MemberReference)module.ImportReference(m))
            .Concat(declared.GetFields(flags).Select(f => module.ImportReference(f))).ToList();
        references.Add(module.ImportReference(typeof(Other.Example).GetField("Number")));
        references.Add(module.ImportReference(typeof(List<int>).GetMethod("Add")));
        references.Add(module.ImportReference(declared.GetMethods().Single(m => m.IsGenericMethod).MakeGenericMethod(typeof(object))));
        references.Add(module.ImportReference(typeof(int[,]).GetMethod("Get")));
        references.Add(new MethodReference("Read", module.TypeSystem.Int32, module.ImportReference(declared)));
        var wrongType = new MethodReference("Read", module.TypeSystem.Int32, module.ImportReference(declared));
        wrongType.Parameters.Add(new ParameterDefinition(module.TypeSystem.Double));
        references.Add(wrongType);
        references.Add(new FieldReference("DoesNotExist", module.TypeSystem.Int32, module.ImportReference(declared)));
        MemberInfo? Resolve(MemberReference m)
        {
            // Exercise MonoMod's actual search for each sample, even when it already has a weak result.
            lock (cache) cache.Clear();
            return m.ResolveReflection();
        }
        var baseline = references.Select(Resolve).ToArray();
        Check(baseline.Count(m => m == null) == 3, "Fixture lookup does not match runtime");
        try
        {
            MemberLookupCache.Begin();
            Check(Installed() && Scope() != null, "Member index did not attach");
            MemberLookupCache.Begin();
            for (int i = 0; i < references.Count; i++)
                Check(Equals(baseline[i], Resolve(references[i])), "Different member: " + references[i]);
            Check(Index("Methods").Contains(declared) && Index("Fields").Contains(declared), "Missing index");
            Check(Index("Fields").Contains(typeof(Other.Example)), "Different declaring type conflated");
            Check(!Index("Methods").Contains(typeof(List<int>)), "Generic type indexed");
            Check(!Index("Methods").Contains(typeof(int[,])), "Array search intercepted");

            // Check the array passed to MonoMod, including ordering when several
            // overloads have the same arity. GetMember("*", ...) would expand it.
            void VerifyTable(Type type, string kind, params string[] names)
            {
                MemberInfo[] all = kind == "Methods" ? (MemberInfo[])type.GetMethods(flags) : type.GetFields(flags);
                Check(all.Length >= 32, "Small table fixture");
                var read = AccessTools.DeclaredMethod(typeof(MemberLookupCache), kind);
                for (int i = 0; i < names.Length; ++i)
                {
                    string name = names[i];
                    MemberReference request = kind == "Methods"
                        ? new MethodReference(name, module.TypeSystem.Void, module.ImportReference(type))
                        : new FieldReference(name, module.TypeSystem.Int32, module.ImportReference(type));
                    var candidates = (MemberInfo[])read.Invoke(null, new object[] { type, flags, request });
                    Check(candidates.SequenceEqual(all.Where(m => m.Name == name)), "Candidate order: " + name);
                    var table = Index(kind)[type]!;
                    Check((AccessTools.Field(table.GetType(), "_first").GetValue(table) != null) == (i >= 2),
                        "Unexpected promotion for " + type + ": " + i);
                }
            }
            VerifyTable(typeof(string), "Methods", "IndexOf", "Clone", "IndexOf", "Index*", "indexof", "", "Clone");
            VerifyTable(typeof(OpCodes), "Fields", "Ldarg_0", "Ldc_I4", "Ldc_*", "Ldarg_0", "ldarg_0", "missing");

            var late = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName("Dynamic"), AssemblyBuilderAccess.Run)
                .DefineDynamicModule("Types").DefineType("Dynamic.Example").CreateType();
            var lookup = AccessTools.DeclaredMethod(typeof(MemberLookupCache), "Methods");
            lookup.Invoke(null, new object[] { late, flags, references[0] });
            Check(!Index("Methods").Contains(late), "Dynamic type indexed");

            var workerRef = module.ImportReference(typeof(DateTime).GetMethod("AddDays"));
            Exception? failure = null;
            var worker = new Thread(() =>
            {
                try { Check(Equals(Resolve(workerRef), typeof(DateTime).GetMethod("AddDays")), "Worker result"); }
                catch (Exception ex) { failure = ex; }
            });
            worker.Start();
            worker.Join();
            if (failure != null) throw failure;
            Check(!Index("Methods").Contains(typeof(DateTime)), "Worker entered index");
            other.Patch(resolver, prefix: prefix);
            Check(Equals(Resolve(workerRef), typeof(DateTime).GetMethod("AddDays")) &&
                !Index("Methods").Contains(typeof(DateTime)), "Late resolver ownership ignored");
            other.Unpatch(resolver, HarmonyPatchType.Prefix, other.Id);
            other.Patch(matcher, prefix: prefix);
            Check(Equals(Resolve(workerRef), typeof(DateTime).GetMethod("AddDays")) &&
                !Index("Methods").Contains(typeof(DateTime)), "Late matcher ownership ignored");
            MemberLookupCache.End();
            Check(Scope() == null && !Installed(), "Index retained");
            MemberLookupCache.Begin();
            Check(Scope() == null && !Installed(), "Attached over a modified predicate");
            other.Unpatch(matcher, HarmonyPatchType.Prefix, other.Id);
            other.Patch(resolver, prefix: prefix);
            MemberLookupCache.Begin();
            Check(Scope() == null && !Installed(), "Attached over an existing resolver patch");
            other.Unpatch(resolver, HarmonyPatchType.Prefix, other.Id);
            MemberLookupCache.Begin();
            Check(Installed() && Equals(Resolve(workerRef), typeof(DateTime).GetMethod("AddDays")) &&
                Index("Methods").Contains(typeof(DateTime)), "Fresh scope unavailable after foreign patches");
        }
        finally
        {
            MemberLookupCache.End();
            other.Unpatch(matcher, HarmonyPatchType.Prefix, other.Id);
            other.Unpatch(resolver, HarmonyPatchType.Prefix, other.Id);
        }
        Console.WriteLine("Member lookup tests passed: " + _checks);
    }
}
