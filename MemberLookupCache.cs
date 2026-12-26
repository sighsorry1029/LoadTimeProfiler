using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using Mono.Cecil;

namespace LoadTimeProfiler;

// Narrow only the candidate arrays in MonoMod's normal search. The resolver still
// chooses the module and runtime Type, checks every signature and owns its result cache.
internal static class MemberLookupCache
{
    private const string Owner = LoadTimeProfilerPatcher.ModGUID + ".members";
    private static readonly Harmony Hooks = new(Owner);
    private static volatile Scope? _scope;

    private sealed class Scope
    {
        internal readonly Thread Loader = Thread.CurrentThread;
        internal readonly MethodInfo Resolver, Matcher;
        internal readonly Dictionary<Type, Table<MethodInfo>> Methods = new();
        internal readonly Dictionary<Type, Table<FieldInfo>> Fields = new();
        internal MethodInfo? MatchMethod, MatchField;
        internal volatile bool Installed;
        internal int Requests;

        internal Scope(MethodInfo resolver, MethodInfo matcher)
        {
            Resolver = resolver;
            Matcher = matcher;
        }
    }

    internal static void Begin()
    {
        if (_scope != null) return;
        try
        {
            var dependency = typeof(Harmony).Assembly.GetReferencedAssemblies().Single(a => a.Name == "MonoMod.Utils");
            var utils = Assembly.Load(dependency);
            var resolver = AccessTools.DeclaredMethod(utils.GetType("MonoMod.Utils.ReflectionHelper", true),
                "_ResolveReflection", new[] { typeof(MemberReference), typeof(Module[]) });
            var matcher = AccessTools.DeclaredMethod(utils.GetType("MonoMod.Utils.Extensions", true),
                "Is", new[] { typeof(MemberReference), typeof(MemberInfo) });
            if (resolver?.ReturnType != typeof(MemberInfo) || !resolver.IsStatic ||
                matcher?.ReturnType != typeof(bool) || !matcher.IsStatic ||
                !Unmodified(resolver) || !Unmodified(matcher) || !RequiresNameMatch(matcher)) return;

            var scope = _scope = new Scope(resolver, matcher);
            Hooks.Patch(resolver, transpiler: new HarmonyMethod(typeof(MemberLookupCache), nameof(Redirect)));
            if (!scope.Installed)
            {
                End();
                LoadTimeProfilerPatcher.LogWarning("Member lookup index skipped because the MonoMod search pattern changed.");
            }
        }
        catch (Exception ex)
        {
            End();
            LoadTimeProfilerPatcher.LogWarning("Member lookup index unavailable. " + ex.GetBaseException().Message);
        }
    }

    internal static void End()
    {
        var scope = _scope;
        if (scope == null) return;
        _scope = null;
        try { Hooks.Unpatch(scope.Resolver, HarmonyPatchType.Transpiler, Owner); }
        catch (Exception ex) { LoadTimeProfilerPatcher.LogWarning("Member index cleanup failed. " + ex.GetBaseException().Message); }
        if (scope.Requests != 0)
        {
            int once = scope.Methods.Values.Count(t => t.Searches == 1) + scope.Fields.Values.Count(t => t.Searches == 1);
            int indexed = scope.Methods.Values.Count(t => t.Indexed) + scope.Fields.Values.Count(t => t.Indexed);
            LoadTimeProfilerPatcher.LogInfo($"Member index: {scope.Requests} searches, {scope.Methods.Count} method tables, {scope.Fields.Count} field tables. " +
                $"Single-use: {once}. Indexed: {indexed}.");
        }
    }

    private static bool Unmodified(MethodInfo method, bool own = false)
    {
        var info = method.GetPatchInfo();
        if (info == null) return !own;
        return info.prefixes.Length == 0 && info.postfixes.Length == 0 && info.finalizers.Length == 0 &&
               info.ilmanipulators.Length == 0 && (own ? info.transpilers.Length == 1 &&
               info.transpilers[0].owner == Owner : info.transpilers.Length == 0);
    }

    private static bool RequiresNameMatch(MethodInfo matcher)
    {
        var code = PatchProcessor.GetOriginalInstructions(matcher);
        var candidateName = typeof(MemberInfo).GetProperty("Name").GetMethod;
        var referenceName = typeof(MemberReference).GetProperty("Name").GetMethod;
        var different = typeof(string).GetMethod("op_Inequality");
        for (int i = 0; i + 7 < code.Count; i++)
            if (code[i].IsLdarg(0) && code[i + 1].Calls(referenceName) &&
                code[i + 2].IsLdarg(1) && code[i + 3].Calls(candidateName) && code[i + 4].Calls(different) &&
                (code[i + 5].opcode == OpCodes.Brfalse || code[i + 5].opcode == OpCodes.Brfalse_S) &&
                code[i + 6].opcode == OpCodes.Ldc_I4_0 && code[i + 7].opcode == OpCodes.Ret)
                return true;
        return false;
    }

    private static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions)
    {
        var scope = _scope;
        var code = instructions.ToList();
        if (scope == null) return code;
        scope.Installed = false;
        if (!Unmodified(scope.Resolver, true)) return code;
        var flags = new[] { typeof(BindingFlags) };
        var readMethods = typeof(Type).GetMethod(nameof(Type.GetMethods), flags);
        var readFields = typeof(Type).GetMethod(nameof(Type.GetFields), flags);
        int methods = code.FindLastIndex(c => c.Calls(readMethods));
        int fields = code.FindLastIndex(c => c.Calls(readFields));
        if (methods < 1 || fields <= methods + 9 || fields + 4 >= code.Count ||
            code[methods - 1].opcode != OpCodes.Ldc_I4_M1 || code[fields - 1].opcode != OpCodes.Ldc_I4_M1 ||
            !code[methods + 4].Calls(typeof(Type).GetMethod(nameof(Type.GetConstructors), flags)) ||
            !UsesMatcher(methods + 7, out scope.MatchMethod) || !UsesMatcher(fields + 2, out scope.MatchField))
            return code;

        // Leave the separate array and global-module paths untouched.
        Replace(fields, nameof(Fields));
        Replace(methods, nameof(Methods));
        scope.Installed = true;
        return code;

        bool UsesMatcher(int index, out MethodInfo? predicate)
        {
            predicate = code[index].operand as MethodInfo;
            if (code[index].opcode != OpCodes.Ldftn || predicate == null || !Unmodified(predicate) ||
                code[index + 2].operand is not MethodInfo first || first.DeclaringType != typeof(Enumerable) ||
                first.Name != nameof(Enumerable.FirstOrDefault)) return false;
            var body = PatchProcessor.GetOriginalInstructions(predicate);
            return body.Count == 5 && body[0].IsLdarg(0) && body[1].operand is FieldInfo field &&
                   field.FieldType == typeof(MemberReference) && body[2].IsLdarg(1) &&
                   body[3].Calls(scope.Matcher) && body[4].opcode == OpCodes.Ret;
        }

        void Replace(int index, string name)
        {
            code[index].opcode = OpCodes.Ldarg_0;
            code[index].operand = null;
            code.Insert(index + 1, new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(MemberLookupCache), name)));
        }
    }

    private static bool Eligible(Scope? scope, Type type, BindingFlags flags, MemberReference member, MethodInfo? predicate) =>
        scope != null && scope.Installed && scope.Loader == Thread.CurrentThread && predicate != null &&
        flags == (BindingFlags)(-1) && type != null && type.GetType() == typeof(object).GetType() &&
        !type.HasElementType && !type.IsGenericType && !type.Assembly.IsDynamic &&
        member.DeclaringType is not TypeSpecification && member.Name != null &&
        Unmodified(scope.Resolver, true) && Unmodified(scope.Matcher) && Unmodified(predicate);

    private static MethodInfo[] Methods(Type type, BindingFlags flags, MemberReference member)
    {
        var scope = _scope;
        if ((member.GetType() != typeof(MethodReference) && member.GetType() != typeof(MethodDefinition)) ||
            ((MethodReference)member).HasGenericParameters || !Eligible(scope, type, flags, member, scope?.MatchMethod))
            return type.GetMethods(flags);
        scope!.Requests++;
        return Candidates(scope.Methods, type, member.Name, static t => t.GetMethods((BindingFlags)(-1)));
    }

    private static FieldInfo[] Fields(Type type, BindingFlags flags, MemberReference member)
    {
        var scope = _scope;
        if ((member.GetType() != typeof(FieldReference) && member.GetType() != typeof(FieldDefinition)) ||
            !Eligible(scope, type, flags, member, scope?.MatchField)) return type.GetFields(flags);
        scope!.Requests++;
        return Candidates(scope.Fields, type, member.Name, static t => t.GetFields((BindingFlags)(-1)));
    }

    private static T[] Candidates<T>(Dictionary<Type, Table<T>> index, Type type, string name,
        Func<Type, T[]> enumerate) where T : MemberInfo
    {
        if (!index.TryGetValue(type, out var table))
            index[type] = table = new Table<T>(enumerate(type));
        return table.Find(name);
    }

    // MonoMod already caches successful resolutions. Many types only need one
    // search, so keep the original array and index only larger, reused tables.
    private sealed class Table<T> where T : MemberInfo
    {
        private readonly T[] _all;
        private Dictionary<string, int>? _first;
        private int[]? _next;
        internal int Searches;
        internal bool Indexed => _first != null;

        internal Table(T[] all) => _all = all;

        internal T[] Find(string name)
        {
            try
            {
                ++Searches;
                if (_all.Length < 2)
                    return _all.Length == 0 || _all[0].Name == name ? _all : Array.Empty<T>();
                if (Searches == 3 && _all.Length >= 32) BuildIndex();
                if (_first != null && _next is { } next)
                {
                    if (!_first.TryGetValue(name, out int start)) return Array.Empty<T>();
                    // Count just this overload chain. Allocate one exact-sized result,
                    // never a temporary List and its backing arrays for an indexed name.
                    int count = 1;
                    for (int i = next[start]; i < _all.Length; i = next[i]) ++count;
                    var result = new T[count];
                    for (int i = 0, j = start; i < count; ++i, j = next[j]) result[i] = _all[j];
                    return result;
                }

                T? first = null;
                List<T>? overloads = null;
                for (int i = 0; i < _all.Length; ++i)
                {
                    var member = _all[i];
                    if (member.Name != name) continue;
                    if (first is null) first = member;
                    else (overloads ??= new List<T> { first }).Add(member);
                }
                if (overloads != null) return overloads.ToArray();
                return first is null ? Array.Empty<T>() : new[] { first };
            }
            catch (Exception) { return _all; }
        }

        private void BuildIndex()
        {
            // Link equal names backwards so iteration keeps reflection order,
            // even for non-adjacent overloads. No wildcard or ignore-case lookup.
            var first = new Dictionary<string, int>(_all.Length, StringComparer.Ordinal);
            var next = new int[_all.Length];
            for (int i = _all.Length - 1; i >= 0; --i)
            {
                string name = _all[i].Name;
                next[i] = first.TryGetValue(name, out int previous) ? previous : _all.Length;
                first[name] = i;
            }
            _next = next;
            _first = first;
        }
    }
}
