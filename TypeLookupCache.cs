using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using HarmonyLib.Public.Patching;

namespace LoadTimeProfiler;

// Keep Type.GetType, the two FirstOrDefault predicates and missing-name diagnostics in Harmony.
internal static class TypeLookupCache
{
    private static readonly Harmony Hooks = new(LoadTimeProfilerPatcher.ModGUID + ".type-lookup");
    private static readonly MethodInfo Lookup = typeof(AccessTools).GetMethod(nameof(AccessTools.TypeByName), new[] { typeof(string) });
    private static readonly MethodInfo All = typeof(AccessTools).GetMethod(nameof(AccessTools.AllTypes), Type.EmptyTypes);
    private static readonly MethodInfo FromAssembly = typeof(AccessTools).GetMethod(nameof(AccessTools.GetTypesFromAssembly), new[] { typeof(Assembly) });
    private static volatile Scope? _scope;

    private sealed class Scope
    {
        internal readonly Thread Owner = Thread.CurrentThread;
        internal readonly Dictionary<Assembly, Names> Index = new();
        private readonly Dictionary<Assembly, Type[]> _types = new();
        internal bool World, Redirected, ReaderInstalled, Searching, Ending;

        internal Type[] Read(Assembly assembly)
        {
            if (!_types.TryGetValue(assembly, out Type[] types))
            {
                types = assembly.GetTypes(); // On partial loads propagate to Harmony's original catch block.
                _types.Add(assembly, types);
            }
            return types;
        }
    }

    private sealed class Names
    {
        private readonly Dictionary<string, Type> _first;
        private readonly Dictionary<string, List<Type>>? _others;

        internal Names(Type[] types)
        {
            _first = new(types.Length, StringComparer.Ordinal);
            foreach (Type type in types)
            {
                string key = Leaf(type.Name);
                if (!_first.ContainsKey(key)) _first.Add(key, type);
                else
                {
                    _others ??= new(StringComparer.Ordinal);
                    if (!_others.TryGetValue(key, out var others)) _others.Add(key, others = new List<Type>());
                    others.Add(type);
                }
            }
        }

        // Mono can spend much longer formatting FullName for every mod type than
        // enumerating the types. Only format candidates, in their original order.
        internal Type? Match(string key, string name, bool simple)
        {
            if (!_first.TryGetValue(key, out Type first)) return null;
            if ((simple ? first.Name : first.FullName) == name) return first;
            if (_others != null && _others.TryGetValue(key, out var others))
                foreach (var other in others)
                    if ((simple ? other.Name : other.FullName) == name) return other;
            return null;
        }
    }

    private static string Leaf(string name)
    {
        int split = Math.Max(name.LastIndexOf('.'), name.LastIndexOf('+'));
        return split < 0 ? name : name.Substring(split + 1);
    }

    internal static void Begin(bool world)
    {
        if (_scope is { Ending: true }) End(worldOnly: true);
        if (_scope != null) return; // TransitionToMainScene and LoadMainScene may both fire.
        try
        {
            Patches? patches = Harmony.GetPatchInfo(Lookup);
            if ((patches != null && (patches.Transpilers.Count != 0 || patches.ILManipulators.Count != 0)) ||
                Harmony.GetPatchInfo(FromAssembly)?.Owners.Count > 0)
                return;

            var scope = new Scope { World = world };
            _scope = scope;
            Hooks.Patch(FromAssembly, transpiler: new HarmonyMethod(typeof(TypeLookupCache), nameof(RedirectReader)));
            if (scope.ReaderInstalled)
                Hooks.Patch(Lookup, transpiler: new HarmonyMethod(typeof(TypeLookupCache), nameof(Redirect)));
            if (!scope.Redirected)
            {
                End();
                LoadTimeProfilerPatcher.LogWarning("Type lookup cache skipped because the Harmony search pattern was unavailable.");
            }
        }
        catch (Exception ex)
        {
            End();
            LoadTimeProfilerPatcher.LogWarning("Type lookup cache unavailable. " + ex.GetBaseException().Message);
        }
    }

    // SpawnPlayer returns inside FixedUpdate. Mods can still resolve optional types
    // in the rest of that update and the first player Update on the same frame.
    internal static void FinishWorld(bool spawned)
    {
        if (_scope is not { World: true } scope) return;
        if (spawned)
        {
            if (scope.Ending) return;
            try
            {
                if (BepInEx.ThreadingHelper.Instance.StartCoroutine(EndNextFrame(scope)) != null) return;
            }
            catch (Exception ex)
            {
                LoadTimeProfilerPatcher.LogWarning("Ending the type cache immediately. " + ex.GetBaseException().Message);
            }
        }
        End(worldOnly: true);
    }

    private static System.Collections.IEnumerator EndNextFrame(Scope scope)
    {
        scope.Ending = true;
        yield return null;
        // A logout, failed connection or new load can arrive before this continuation.
        if (ReferenceEquals(scope, _scope)) End(worldOnly: true);
    }

    internal static void End(bool worldOnly = false)
    {
        Scope? scope = _scope;
        if (scope == null || (worldOnly && !scope.World)) return;
        _scope = null; // Even a failed detach must leave old wrappers on Harmony's own enumeration.
        foreach (MethodInfo target in new[] { Lookup, FromAssembly })
        {
            try
            {
                if (Harmony.GetPatchInfo(target)?.Transpilers.Any(t => t.owner == Hooks.Id) == true)
                    Hooks.Unpatch(target, HarmonyPatchType.Transpiler, Hooks.Id);
            }
            catch (Exception ex) { LoadTimeProfilerPatcher.LogWarning("Type lookup cleanup failed. " + ex.GetBaseException().Message); }
        }
    }

    // Runtime assemblies have stable type lists. Dynamic and custom Assembly implementations need not.
    private static bool Stable(Assembly assembly) =>
        assembly != null && assembly.GetType() == typeof(Harmony).Assembly.GetType() && !assembly.IsDynamic;

    private static Type[] ReadTypes(Assembly assembly)
    {
        Scope? scope = _scope;
        if (scope == null || scope.Owner != Thread.CurrentThread || scope.Searching || !Stable(assembly))
            return assembly.GetTypes();

        scope.Searching = true;
        // GetTypesFromAssembly returns a mutable array. Never let another caller change our copy.
        try { return (Type[])scope.Read(assembly).Clone(); }
        finally { scope.Searching = false; }
    }

    private static IEnumerable<CodeInstruction> RedirectReader(IEnumerable<CodeInstruction> instructions)
    {
        Scope? scope = _scope;
        if (scope == null || scope.ReaderInstalled || scope.Owner != Thread.CurrentThread) return instructions;
        var code = instructions.ToList();
        var read = typeof(Assembly).GetMethod(nameof(Assembly.GetTypes), Type.EmptyTypes);
        var calls = code.Where(op => op.Calls(read)).ToArray();
        if (calls.Length == 1 && calls[0].opcode == OpCodes.Callvirt && FromAssembly.ReturnType == typeof(Type[]))
        {
            calls[0].opcode = OpCodes.Call;
            calls[0].operand = AccessTools.DeclaredMethod(typeof(TypeLookupCache), nameof(ReadTypes));
            scope.ReaderInstalled = true;
        }
        return code;
    }

    private static IEnumerable<Type> FindFull(string name) => Find(name, simple: false);
    private static IEnumerable<Type> FindSimple(string name) => Find(name, simple: true);

    private static IEnumerable<Type> Find(string name, bool simple)
    {
        Scope? scope = _scope;
        if (scope == null || scope.Owner != Thread.CurrentThread || scope.Searching || string.IsNullOrEmpty(name) ||
            name.IndexOf('\\') >= 0) // Escaped reflection names retain Harmony's exact enumeration.
            return AccessTools.AllTypes();
        // A mod can change how types are enumerated after the loading phase has begun.
        PatchInfo? reader = FromAssembly.GetPatchInfo();
        if (reader == null || reader.transpilers.Length != 1 || reader.transpilers[0].owner != Hooks.Id ||
            reader.prefixes.Length != 0 || reader.postfixes.Length != 0 || reader.finalizers.Length != 0 ||
            reader.ilmanipulators.Length != 0 || PatchOwners.HasAny(All))
            return AccessTools.AllTypes();
        return Search(scope, name, simple);
    }

    private static IEnumerable<Type> Search(Scope scope, string name, bool simple)
    {
        scope.Searching = true;
        try
        {
            string key = Leaf(name);
            // Re-enumerate in Harmony order on every pass, including after a previous miss.
            foreach (Assembly assembly in AccessTools.AllAssemblies())
            {
                if (!scope.Index.TryGetValue(assembly, out Names? names))
                {
                    try
                    {
                        if (Stable(assembly)) scope.Index.Add(assembly, names = new Names(scope.Read(assembly)));
                    }
                    catch (Exception) { names = null; } // Never retain partial type loads.
                }
                if (names == null)
                {
                    foreach (Type type in AccessTools.GetTypesFromAssembly(assembly))
                        if ((simple ? type.Name : type.FullName) == name) yield return type;
                }
                else if (names.Match(key, name, simple) is Type match)
                    yield return match;
            }
        }
        finally { scope.Searching = false; }
    }

    private static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions)
    {
        Scope? scope = _scope;
        // On a later Harmony rebuild, leave the body untouched for the new patch owner.
        if (scope == null || scope.Redirected || scope.Owner != Thread.CurrentThread) return instructions;
        var code = instructions.ToList();
        int[] calls = Enumerable.Range(0, code.Count).Where(i => code[i].Calls(All)).ToArray();
        if (calls.Length != 2 || !Matches(code, calls[0], typeof(Type), nameof(Type.FullName)) ||
            !Matches(code, calls[1], typeof(MemberInfo), nameof(MemberInfo.Name))) return code;

        for (int i = 1; i >= 0; i--)
        {
            int index = calls[i];
            var arg = new CodeInstruction(OpCodes.Ldarg_0);
            arg.labels.AddRange(code[index].labels);
            code[index] = arg;
            code.Insert(index + 1, new CodeInstruction(OpCodes.Call,
                AccessTools.DeclaredMethod(typeof(TypeLookupCache), i == 0 ? nameof(FindFull) : nameof(FindSimple))));
        }
        scope.Redirected = true;
        return code;
    }

    // Match the captured argument and exact ordinal predicate, including the order of the two passes.
    private static bool Matches(List<CodeInstruction> code, int i, Type owner, string property)
    {
        if (i < 5 || i + 4 >= code.Count || code[i].blocks.Count != 0 ||
            code[2].opcode != OpCodes.Ldloc_0 || !code[3].IsLdarg(0) || code[4].opcode != OpCodes.Stfld ||
            code[i + 1].opcode != OpCodes.Ldloc_0 || code[i + 2].opcode != OpCodes.Ldftn ||
            code[i + 2].operand is not MethodInfo predicate || code[i + 3].opcode != OpCodes.Newobj ||
            code[i + 3].operand is not ConstructorInfo ctor || ctor.DeclaringType != typeof(Func<Type, bool>) ||
            code[i + 4].operand is not MethodInfo first || first.DeclaringType != typeof(Enumerable) ||
            first.Name != nameof(Enumerable.FirstOrDefault) || first.ReturnType != typeof(Type)) return false;

        var body = PatchProcessor.GetOriginalInstructions(predicate);
        return body.Count == 6 && body[0].IsLdarg(1) && body[1].Calls(owner.GetProperty(property).GetGetMethod()) &&
            body[2].IsLdarg(0) && body[3].opcode == OpCodes.Ldfld && Equals(body[3].operand, code[4].operand) &&
            body[4].Calls(typeof(string).GetMethod("op_Equality")) && body[5].opcode == OpCodes.Ret;
    }
}
